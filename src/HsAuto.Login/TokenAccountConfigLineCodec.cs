using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace HsAuto.Login;

public static class TokenAccountConfigLineCodec
{
	public const string CompletePrefix = "HsAutoToken/v2 ";

	private static readonly JsonSerializerOptions CompleteOptions = new JsonSerializerOptions
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		PropertyNameCaseInsensitive = true,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
	};

	private static readonly char[] KeySeparators = new char[3] { ':', '：', '=' };

	private static readonly string[] HearthstonePathKeys = new string[5] { "炉石路径", "客户端路径", "启动路径", "HearthstonePath", "Path" };

	private static readonly string[] DeckKeys = new string[5] { "卡组选择", "卡组", "套牌选择", "套牌", "Deck" };

	private static readonly string[] ModeKeys = new string[4] { "脚本模式", "模式", "RunMode", "Format" };

	private static readonly string[] ScheduleKeys = new string[4] { "启停时间", "运行时间", "定时", "Schedule" };

	private static readonly string[] AutoRunKeys = new string[3] { "自动运行", "自动", "Auto" };

	private static readonly string[] NewcomerKeys = new string[3] { "新手教程", "新手", "Newcomer" };

	private static readonly string[] RegionKeys = new string[3] { "区服", "区域", "Region" };

	public static string FormatSimple(TokenAccountConfigLine entry)
	{
		string text = entry.Account.Trim();
		if (text.StartsWith('{') || text.StartsWith('[') || text == "HsAutoToken/v2 " || string.Equals(text, "HsAutoToken/v2", StringComparison.Ordinal) || text.Any((char c) =>
		{
			bool flag = char.IsWhiteSpace(c);
			if (!flag)
			{
				bool flag2;
				switch (c)
				{
				case '"':
				case '\'':
				case ',':
				case ';':
				case '|':
				case '‘':
				case '“':
				case '，':
				case '；':
					flag2 = true;
					break;
				default:
					flag2 = false;
					break;
				}
				flag = flag2;
			}
			return flag;
		}))
		{
			text = "\"" + text.Replace("\"", "\"'\"'\"") + "\"";
		}
		return text + " " + entry.Token.Trim();
	}

	public static string FormatComplete(TokenAccountConfigLine c)
	{
		return "HsAutoToken/v2 " + JsonSerializer.Serialize(new
		{
			c.Account, c.Token, c.Region, c.AutoRunEnabled, c.RunStartTime, c.RunEndTime, c.RunMode, c.StrategyName, c.ConstructedFormat, c.ConstructedDeckName,
			c.ConstructedDeckIndex, c.ConstructedStrategyName, c.ArenaStrategyName, c.ConstructedAutoQueue, c.ConstructedDryRun, c.NewcomerTutorialEnabled, c.Note, c.AccountExpiresAtUtc, c.HearthstonePath, c.SchedulePeriods
		}, CompleteOptions);
	}

	private static bool TryParseComplete(string line, out TokenAccountConfigLine configuration, out string error)
	{
		configuration = new TokenAccountConfigLine();
		error = "完整账号配置格式无效，请重新复制整行。";
		try
		{
			int length = "HsAutoToken/v2 ".Length;
			using JsonDocument jsonDocument = JsonDocument.Parse(line.Substring(length, line.Length - length));
			if (jsonDocument.RootElement.ValueKind != JsonValueKind.Object)
			{
				return false;
			}
			string[] fields = (from p in jsonDocument.RootElement.EnumerateObject()
				select p.Name).ToArray();
			if (fields.Distinct(StringComparer.OrdinalIgnoreCase).Count() != fields.Length)
			{
				return false;
			}
			if (new string[20]
			{
				"account", "token", "region", "autoRunEnabled", "runStartTime", "runEndTime", "runMode", "strategyName", "constructedFormat", "constructedDeckName",
				"constructedDeckIndex", "constructedStrategyName", "arenaStrategyName", "constructedAutoQueue", "constructedDryRun", "newcomerTutorialEnabled", "note", "accountExpiresAtUtc", "hearthstonePath", "schedulePeriods"
			}.Any((string key) => !fields.Contains(key, StringComparer.OrdinalIgnoreCase)))
			{
				return false;
			}
			TokenAccountConfigLine tokenAccountConfigLine = jsonDocument.RootElement.Deserialize<TokenAccountConfigLine>(CompleteOptions);
			bool flag = (object)tokenAccountConfigLine == null || string.IsNullOrWhiteSpace(tokenAccountConfigLine.Account) || string.IsNullOrWhiteSpace(tokenAccountConfigLine.Token) || !tokenAccountConfigLine.AutoRunEnabled.HasValue || !tokenAccountConfigLine.NewcomerTutorialEnabled.HasValue;
			if (!flag)
			{
				bool flag2;
				switch (tokenAccountConfigLine.Region)
				{
				case "CN":
				case "US":
				case "EU":
				case "KR":
				case "TW":
				case "ASIA":
					flag2 = true;
					break;
				default:
					flag2 = false;
					break;
				}
				flag = !flag2;
			}
			if (flag || NormalizeTime(tokenAccountConfigLine.RunStartTime) == null || NormalizeTime(tokenAccountConfigLine.RunEndTime) == null || string.IsNullOrEmpty(tokenAccountConfigLine.RunMode) || tokenAccountConfigLine.SchedulePeriods == null || tokenAccountConfigLine.SchedulePeriods.Any((LoginSchedulePeriod p) => p == null) || tokenAccountConfigLine.Note == null || tokenAccountConfigLine.HearthstonePath == null || tokenAccountConfigLine.StrategyName == null || tokenAccountConfigLine.ConstructedStrategyName == null || tokenAccountConfigLine.ArenaStrategyName == null)
			{
				return false;
			}
			if (tokenAccountConfigLine.SchedulePeriods.Count > 0)
			{
				LoginCredentialStore.ValidateSchedulePeriods(tokenAccountConfigLine.SchedulePeriods);
			}
			configuration = tokenAccountConfigLine with
			{
				UsesCompleteFormat = true,
				UsesExtendedFormat = true,
				HasRegion = true,
				HasConstructedDeck = true,
				HasHearthstonePath = true
			};
			error = "";
			return true;
		}
		catch (Exception ex) when ((ex is JsonException || ex is ArgumentException || ex is InvalidOperationException || ex is NotSupportedException) ? true : false)
		{
			return false;
		}
	}

	public static bool TryParse(string? line, out TokenAccountConfigLine configuration, out string error)
	{
		configuration = new TokenAccountConfigLine();
		error = "";
		if (line != null && line.TrimStart().StartsWith("HsAutoToken/v2 ", StringComparison.Ordinal))
		{
			return TryParseComplete(line.Trim(), out configuration, out error);
		}
		IReadOnlyList<string> readOnlyList = Tokenize(line);
		if (readOnlyList.Count < 2)
		{
			error = "缺少账号或 Token";
			return false;
		}
		string text = readOnlyList[0].Trim();
		string text2 = readOnlyList[1].Trim();
		if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(text2))
		{
			error = "账号或 Token 不能为空";
			return false;
		}
		bool? autoRunEnabled = null;
		string runStartTime = null;
		string runEndTime = null;
		string text3 = null;
		string constructedFormat = null;
		string text4 = null;
		bool flag = false;
		bool? newcomerTutorialEnabled = null;
		string hearthstonePath = null;
		bool flag2 = false;
		bool flag3 = false;
		string region = null;
		bool hasRegion = false;
		List<(int, string)> list = new List<(int, string)>();
		for (int i = 2; i < readOnlyList.Count; i++)
		{
			string text5 = readOnlyList[i].Trim();
			if (string.IsNullOrWhiteSpace(text5))
			{
				continue;
			}
			if (TryReadKeyValue(text5, RegionKeys, out string value))
			{
				region = LoginCredentialStore.ResolveRegion(value, null);
				hasRegion = true;
				flag3 = true;
				continue;
			}
			if (IsStandaloneKey(text5, RegionKeys) && i + 1 < readOnlyList.Count)
			{
				region = LoginCredentialStore.ResolveRegion(readOnlyList[++i], null);
				hasRegion = true;
				flag3 = true;
				continue;
			}
			if (TryReadKeyValue(text5, HearthstonePathKeys, out string value2))
			{
				hearthstonePath = JoinRemainingValue(value2, readOnlyList, i + 1);
				flag2 = true;
				flag3 = true;
				break;
			}
			if (IsStandaloneKey(text5, HearthstonePathKeys))
			{
				hearthstonePath = JoinRemainingValue("", readOnlyList, i + 1);
				flag2 = true;
				flag3 = true;
				break;
			}
			string value4;
			string runMode;
			string constructedFormat2;
			string runMode2;
			string constructedFormat3;
			string value5;
			string startTime;
			string endTime;
			string startTime2;
			string endTime2;
			string value6;
			bool enabled;
			bool enabled2;
			string value7;
			bool enabled3;
			bool enabled4;
			bool enabled5;
			string startTime3;
			string endTime3;
			string startTime4;
			string endTime4;
			string runMode3;
			string constructedFormat4;
			bool enabled6;
			if (TryReadKeyValue(text5, DeckKeys, out string value3))
			{
				text4 = NormalizeOptionalValue(value3);
				flag = true;
				flag3 = true;
			}
			else if (IsStandaloneKey(text5, DeckKeys))
			{
				text4 = ((i + 1 < readOnlyList.Count) ? NormalizeOptionalValue(readOnlyList[++i]) : "");
				flag = true;
				flag3 = true;
			}
			else if (TryReadKeyValue(text5, ModeKeys, out value4) && TryParseMode(value4, out runMode, out constructedFormat2))
			{
				text3 = runMode;
				constructedFormat = constructedFormat2;
				flag3 = true;
			}
			else if (IsStandaloneKey(text5, ModeKeys) && i + 1 < readOnlyList.Count && TryParseMode(readOnlyList[i + 1], out runMode2, out constructedFormat3))
			{
				i++;
				text3 = runMode2;
				constructedFormat = constructedFormat3;
				flag3 = true;
			}
			else if (TryReadKeyValue(text5, ScheduleKeys, out value5) && TryParseSchedule(value5, out startTime, out endTime))
			{
				runStartTime = startTime;
				runEndTime = endTime;
				flag3 = true;
			}
			else if (IsStandaloneKey(text5, ScheduleKeys) && i + 1 < readOnlyList.Count && TryParseSchedule(readOnlyList[i + 1], out startTime2, out endTime2))
			{
				i++;
				runStartTime = startTime2;
				runEndTime = endTime2;
				flag3 = true;
			}
			else if (TryReadKeyValue(text5, AutoRunKeys, out value6) && (TryParseBooleanLabel(value6, out enabled) || TryParseAutoRun(value6, out enabled)))
			{
				autoRunEnabled = enabled;
				flag3 = true;
			}
			else if (IsStandaloneKey(text5, AutoRunKeys) && i + 1 < readOnlyList.Count && (TryParseBooleanLabel(readOnlyList[i + 1], out enabled2) || TryParseAutoRun(readOnlyList[i + 1], out enabled2)))
			{
				i++;
				autoRunEnabled = enabled2;
				flag3 = true;
			}
			else if (TryReadKeyValue(text5, NewcomerKeys, out value7) && (TryParseBooleanLabel(value7, out enabled3) || TryParseNewcomer(value7, out enabled3)))
			{
				newcomerTutorialEnabled = enabled3;
				flag3 = true;
			}
			else if (IsStandaloneKey(text5, NewcomerKeys) && i + 1 < readOnlyList.Count && (TryParseBooleanLabel(readOnlyList[i + 1], out enabled4) || TryParseNewcomer(readOnlyList[i + 1], out enabled4)))
			{
				i++;
				newcomerTutorialEnabled = enabled4;
				flag3 = true;
			}
			else if (TryParseAutoRun(text5, out enabled5))
			{
				autoRunEnabled = enabled5;
				flag3 = true;
			}
			else if (TryParseSchedule(text5, out startTime3, out endTime3))
			{
				runStartTime = startTime3;
				runEndTime = endTime3;
				flag3 = true;
			}
			else if (TryParseSpacedSchedule(readOnlyList, ref i, out startTime4, out endTime4))
			{
				runStartTime = startTime4;
				runEndTime = endTime4;
				flag3 = true;
			}
			else if (TryParseMode(text5, out runMode3, out constructedFormat4))
			{
				text3 = runMode3;
				constructedFormat = constructedFormat4;
				flag3 = true;
			}
			else if (TryParseNewcomer(text5, out enabled6))
			{
				newcomerTutorialEnabled = enabled6;
				flag3 = true;
			}
			else if (!IsLegacyDate(text5) && !IsLegacyStandaloneTime(text5))
			{
				list.Add((i, text5));
			}
		}
		if (!flag2 && list.Count > 0)
		{
			(int, string) tuple = list[0];
			if (LooksLikePath(tuple.Item2))
			{
				hearthstonePath = JoinUnknownFields(list, 0);
				flag2 = true;
				flag3 = true;
			}
			else if (string.Equals(text3, "Constructed", StringComparison.OrdinalIgnoreCase))
			{
				text4 = NormalizeOptionalValue(tuple.Item2);
				flag = true;
				flag3 = true;
				if (list.Count > 1)
				{
					hearthstonePath = JoinUnknownFields(list, 1);
					flag2 = true;
				}
			}
			else if (flag3)
			{
				hearthstonePath = JoinUnknownFields(list, 0);
				flag2 = true;
			}
		}
		int? constructedDeckIndex = null;
		if (flag && int.TryParse(text4, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) && result > 0)
		{
			constructedDeckIndex = result - 1;
			text4 = "";
		}
		configuration = new TokenAccountConfigLine
		{
			Account = text,
			Token = text2,
			HasRegion = hasRegion,
			Region = region,
			UsesExtendedFormat = flag3,
			AutoRunEnabled = autoRunEnabled,
			RunStartTime = runStartTime,
			RunEndTime = runEndTime,
			RunMode = text3,
			ConstructedFormat = constructedFormat,
			HasConstructedDeck = flag,
			ConstructedDeckName = text4,
			ConstructedDeckIndex = constructedDeckIndex,
			NewcomerTutorialEnabled = newcomerTutorialEnabled,
			HasHearthstonePath = flag2,
			HearthstonePath = hearthstonePath
		};
		return true;
	}

	public static string Format(TokenAccountConfigLine configuration)
	{
		ArgumentNullException.ThrowIfNull(configuration, "configuration");
		string text = NormalizeTime(configuration.RunStartTime) ?? "00:00:00";
		string text2 = NormalizeTime(configuration.RunEndTime) ?? "00:00:00";
		List<string> list = new List<string>
		{
			Quote(configuration.Account),
			configuration.Token.Trim(),
			"区服=" + LoginCredentialStore.ResolveRegion(configuration.Region, configuration.Token),
			(configuration.AutoRunEnabled == false) ? "不自动" : "自动",
			text + "-" + text2,
			FormatMode(configuration.RunMode, configuration.ConstructedFormat)
		};
		if (string.Equals(configuration.RunMode, "Constructed", StringComparison.OrdinalIgnoreCase))
		{
			object obj;
			if (string.IsNullOrWhiteSpace(configuration.ConstructedDeckName))
			{
				int? constructedDeckIndex = configuration.ConstructedDeckIndex;
				obj = ((constructedDeckIndex.HasValue && constructedDeckIndex.GetValueOrDefault() >= 0) ? (configuration.ConstructedDeckIndex.Value + 1).ToString(CultureInfo.InvariantCulture) : "");
			}
			else
			{
				obj = configuration.ConstructedDeckName;
			}
			string value = (string)obj;
			list.Add("卡组选择=" + QuoteValue(value));
		}
		list.Add((configuration.NewcomerTutorialEnabled == true) ? "新手" : "非新手");
		if (!string.IsNullOrWhiteSpace(configuration.HearthstonePath))
		{
			list.Add("炉石路径=" + QuoteValue(configuration.HearthstonePath));
		}
		return string.Join(" ", list.Where((string field) => !string.IsNullOrWhiteSpace(field)));
	}

	private static IReadOnlyList<string> Tokenize(string? line)
	{
		List<string> result = new List<string>();
		if (string.IsNullOrWhiteSpace(line))
		{
			return result;
		}
		StringBuilder stringBuilder = new StringBuilder();
		bool flag = false;
		char c = '\0';
		string text = line.Trim();
		foreach (char c2 in text)
		{
			bool flag2 = !flag;
			if (flag2)
			{
				bool flag3;
				switch (c2)
				{
				case '"':
				case '\'':
				case '‘':
				case '“':
					flag3 = true;
					break;
				default:
					flag3 = false;
					break;
				}
				flag2 = flag3;
			}
			if (flag2)
			{
				flag = true;
				c = c2 switch
				{
					'“' => '”', 
					'‘' => '’', 
					_ => c2, 
				};
				continue;
			}
			if (flag && c2 == c)
			{
				flag = false;
				c = '\0';
				continue;
			}
			flag2 = !flag;
			if (flag2)
			{
				bool flag3 = char.IsWhiteSpace(c2);
				if (!flag3)
				{
					bool flag4;
					switch (c2)
					{
					case ',':
					case ';':
					case '|':
					case '，':
					case '；':
						flag4 = true;
						break;
					default:
						flag4 = false;
						break;
					}
					flag3 = flag4;
				}
				flag2 = flag3;
			}
			if (flag2)
			{
				AddField(result, stringBuilder);
			}
			else
			{
				stringBuilder.Append(c2);
			}
		}
		AddField(result, stringBuilder);
		return result;
	}

	private static void AddField(ICollection<string> result, StringBuilder current)
	{
		if (current.Length != 0)
		{
			string text = current.ToString().Trim();
			if (!string.IsNullOrWhiteSpace(text))
			{
				result.Add(text);
			}
			current.Clear();
		}
	}

	private static bool TryReadKeyValue(string field, IEnumerable<string> keys, out string value)
	{
		foreach (string key in keys)
		{
			if (field.StartsWith(key, StringComparison.OrdinalIgnoreCase))
			{
				string text = field;
				int length = key.Length;
				string text2 = text.Substring(length, text.Length - length).TrimStart();
				if (text2.Length != 0 && Enumerable.Contains(KeySeparators, text2[0]))
				{
					text = text2;
					value = text.Substring(1, text.Length - 1).Trim();
					return true;
				}
			}
		}
		value = "";
		return false;
	}

	private static bool IsStandaloneKey(string field, IEnumerable<string> keys)
	{
		return keys.Any((string key) => string.Equals(field, key, StringComparison.OrdinalIgnoreCase));
	}

	private static bool TryParseAutoRun(string value, out bool enabled)
	{
		string text = NormalizeLabel(value);
		bool flag;
		switch (text)
		{
		case "不自动":
		case "不启用自动":
		case "关闭自动":
		case "手动":
		case "仅手动":
			flag = true;
			break;
		default:
			flag = false;
			break;
		}
		if (flag)
		{
			enabled = false;
			return true;
		}
		switch (text)
		{
		case "自动":
		case "启用自动":
		case "自动运行":
			flag = true;
			break;
		default:
			flag = false;
			break;
		}
		if (flag)
		{
			enabled = true;
			return true;
		}
		enabled = false;
		return false;
	}

	private static bool TryParseNewcomer(string value, out bool enabled)
	{
		string text = NormalizeLabel(value);
		bool flag;
		switch (text)
		{
		case "非新手":
		case "不新手":
		case "关闭新手":
		case "关闭新手教程":
			flag = true;
			break;
		default:
			flag = false;
			break;
		}
		if (flag)
		{
			enabled = false;
			return true;
		}
		switch (text)
		{
		case "新手":
		case "新手教程":
		case "启用新手":
		case "启用新手教程":
			flag = true;
			break;
		default:
			flag = false;
			break;
		}
		if (flag)
		{
			enabled = true;
			return true;
		}
		enabled = false;
		return false;
	}

	private static bool TryParseBooleanLabel(string value, out bool enabled)
	{
		string text = NormalizeLabel(value);
		bool flag;
		switch (text)
		{
		case "是":
		case "开":
		case "开启":
		case "启用":
		case "true":
		case "1":
			flag = true;
			break;
		default:
			flag = false;
			break;
		}
		if (flag)
		{
			enabled = true;
			return true;
		}
		switch (text)
		{
		case "否":
		case "关":
		case "关闭":
		case "禁用":
		case "false":
		case "0":
			flag = true;
			break;
		default:
			flag = false;
			break;
		}
		if (flag)
		{
			enabled = false;
			return true;
		}
		enabled = false;
		return false;
	}

	private static bool TryParseMode(string value, out string? runMode, out string? constructedFormat)
	{
		switch (NormalizeLabel(value))
		{
		case "酒馆双人":
		case "酒馆战棋（双人）":
		case "battlegroundsduos":
			runMode = "BattlegroundsDuos";
			constructedFormat = null;
			return true;
		case "酒馆战棋":
		case "战棋":
		case "battlegrounds":
			runMode = "Battlegrounds";
			constructedFormat = null;
			return true;
		case "标准模式":
		case "standard":
		case "标准":
			runMode = "Constructed";
			constructedFormat = "Standard";
			return true;
		case "狂野模式":
		case "wild":
		case "狂野":
			runMode = "Constructed";
			constructedFormat = "Wild";
			return true;
		case "休闲模式":
		case "休闲":
		case "casual":
			runMode = "Constructed";
			constructedFormat = "Casual";
			return true;
		case "传统对战":
		case "constructed":
			runMode = "Constructed";
			constructedFormat = "Standard";
			return true;
		case "arenanormal":
		case "normalarena":
		case "arena":
		case "地上竞技场":
		case "竞技场":
			runMode = "ArenaNormal";
			constructedFormat = null;
			return true;
		case "地下竞技场":
		case "arenaunderground":
		case "undergroundarena":
			runMode = "ArenaUnderground";
			constructedFormat = null;
			return true;
		default:
			runMode = null;
			constructedFormat = null;
			return false;
		}
	}

	private static bool TryParseSchedule(string value, out string? startTime, out string? endTime)
	{
		string text = value.Trim().Replace('—', '-').Replace('–', '-')
			.Replace('~', '-')
			.Replace('～', '-')
			.Replace("至", "-", StringComparison.Ordinal);
		int num = text.IndexOf('-');
		if (num <= 0 || num >= text.Length - 1)
		{
			startTime = null;
			endTime = null;
			return false;
		}
		startTime = NormalizeTime(text.Substring(0, num));
		string text2 = text;
		int num2 = num + 1;
		endTime = NormalizeTime(text2.Substring(num2, text2.Length - num2));
		if (startTime != null && endTime != null)
		{
			return true;
		}
		startTime = null;
		endTime = null;
		return false;
	}

	private static bool TryParseSpacedSchedule(IReadOnlyList<string> fields, ref int index, out string? startTime, out string? endTime)
	{
		startTime = null;
		endTime = null;
		string text = default;
		int num;
		if (index + 2 < fields.Count)
		{
			text = NormalizeTime(fields[index]);
			num = ((text == null) ? 1 : 0);
		}
		else
		{
			num = 1;
		}
		bool flag = (byte)num != 0;
		if (!flag)
		{
			bool flag2;
			switch (fields[index + 1])
			{
			case "-":
			case "—":
			case "–":
			case "~":
			case "～":
			case "至":
				flag2 = true;
				break;
			default:
				flag2 = false;
				break;
			}
			flag = !flag2;
		}
		if (!flag)
		{
			string text2 = NormalizeTime(fields[index + 2]);
			if (text2 != null)
			{
				startTime = text;
				endTime = text2;
				index += 2;
				return true;
			}
		}
		return false;
	}

	private static string? NormalizeTime(string? value)
	{
		if (!TimeSpan.TryParse(value?.Trim(), CultureInfo.InvariantCulture, out var result) || result < TimeSpan.Zero || result >= TimeSpan.FromDays(1.0))
		{
			return null;
		}
		return result.ToString("hh\\:mm\\:ss", CultureInfo.InvariantCulture);
	}

	private static bool IsLegacyDate(string value)
	{
		DateTime result;
		return DateTime.TryParseExact(value, new string[4] { "yyyy/M/d", "yyyy/MM/dd", "yyyy-M-d", "yyyy-MM-dd" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out result);
	}

	private static bool IsLegacyStandaloneTime(string value)
	{
		int num = value.Count((char character) => character == ':');
		if ((uint)(num - 1) <= 1u)
		{
			return NormalizeTime(value) != null;
		}
		return false;
	}

	private static bool LooksLikePath(string value)
	{
		string text = value.Trim();
		if (!text.Contains(":\\", StringComparison.Ordinal) && !text.Contains(":/", StringComparison.Ordinal) && !text.StartsWith("\\\\", StringComparison.Ordinal))
		{
			return text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private static string JoinRemainingValue(string firstValue, IReadOnlyList<string> fields, int nextIndex)
	{
		List<string> list = new List<string>();
		if (!string.IsNullOrWhiteSpace(firstValue))
		{
			list.Add(firstValue.Trim());
		}
		for (int i = nextIndex; i < fields.Count; i++)
		{
			if (!string.IsNullOrWhiteSpace(fields[i]))
			{
				list.Add(fields[i].Trim());
			}
		}
		return NormalizeOptionalValue(string.Join(" ", list));
	}

	private static string JoinUnknownFields(IReadOnlyList<(int Index, string Value)> fields, int startIndex)
	{
		return NormalizeOptionalValue(string.Join(" ", from item in fields.Skip(startIndex)
			select item.Value));
	}

	private static string NormalizeOptionalValue(string? value)
	{
		string text = value?.Trim().Trim('"') ?? "";
		bool flag;
		switch (text)
		{
		case "-":
		case "无":
		case "空":
			flag = true;
			break;
		default:
			flag = false;
			break;
		}
		if (!flag)
		{
			return text;
		}
		return "";
	}

	private static string NormalizeLabel(string? value)
	{
		return (value ?? "").Trim().Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant();
	}

	private static string FormatMode(string? runMode, string? constructedFormat)
	{
		if (string.Equals(runMode, "ArenaUnderground", StringComparison.OrdinalIgnoreCase))
		{
			return "地下竞技场";
		}
		if (string.Equals(runMode, "ArenaNormal", StringComparison.OrdinalIgnoreCase))
		{
			return "地上竞技场";
		}
		if (!string.Equals(runMode, "Constructed", StringComparison.OrdinalIgnoreCase))
		{
			if (!string.Equals(runMode, "BattlegroundsDuos", StringComparison.OrdinalIgnoreCase))
			{
				return "酒馆战棋";
			}
			return "酒馆双人";
		}
		string text = constructedFormat?.Trim().ToUpperInvariant();
		if (!(text == "WILD"))
		{
			if (text == "CASUAL")
			{
				return "休闲模式";
			}
			return "标准模式";
		}
		return "狂野模式";
	}

	private static string QuoteValue(string? value)
	{
		string value2 = NormalizeOptionalValue(value);
		if (!string.IsNullOrWhiteSpace(value2))
		{
			return Quote(value2);
		}
		return "-";
	}

	private static string Quote(string? value)
	{
		string text = (value ?? "").Trim().Replace("\"", "", StringComparison.Ordinal);
		if (!text.Any((char character) =>
		{
			bool flag = char.IsWhiteSpace(character);
			if (!flag)
			{
				bool flag2;
				switch (character)
				{
				case ',':
				case ';':
				case '|':
				case '，':
				case '；':
					flag2 = true;
					break;
				default:
					flag2 = false;
					break;
				}
				flag = flag2;
			}
			return flag;
		}))
		{
			return text;
		}
		return "\"" + text + "\"";
	}
}
