using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using HsAuto.Core.Models;

namespace HsAuto.Core.Automation.Native;

internal sealed class HearthstoneNativeReader : IDisposable
{
	internal readonly record struct NativeEntityName(string Name, string CardId, int Override);

	private ulong _battlegroundsNetCache;

	private Dictionary<ulong, int> _battlegroundsEntityIds = new Dictionary<ulong, int>();

	private ulong _battlegroundsCardIndex;

	private readonly Dictionary<string, ulong> _battlegroundsCardRecords = new Dictionary<string, ulong>(StringComparer.Ordinal);

	internal const string LogSessionChanged = "Native logging session changed during copy.";

	private readonly RemoteMonoRuntime _mono;

	private ulong _game;

	private int _lastNextTask;

	private ulong _lastOptionsPointer;

	private int _lastChoiceGeneration;

	private long _lastBoardAt;

	private readonly HashSet<int> _observedTaskIds = new HashSet<int>();

	public RemoteMonoRuntime Runtime => _mono;

	public NativeBattlegroundsFrame? ReadBattlegrounds(bool includeDuos = false)
	{
		long timestamp = Stopwatch.GetTimestamp();
		long readCalls = _mono.ReadCalls;
		NativeInputs nativeInputs = ReadInputs();
		if ((object)nativeInputs == null)
		{
			return null;
		}
		ulong num = _mono.Singleton(".GameState");
		ulong num2 = _mono.FieldPointer(num, "m_gameEntity");
		if (nativeInputs.Epoch != num2.ToString("x"))
		{
			throw new IOException("Native game changed.");
		}
		Dictionary<int, ulong> dictionary = _mono.IntKeyDictionary(_mono.FieldPointer(num, "m_entityMap"), referenceValues: true).ToDictionary(((int Key, ulong Value) p) => p.Key, ((int Key, ulong Value) p) => p.Value);
		_battlegroundsEntityIds = dictionary.Where((KeyValuePair<int, ulong> p) => p.Value != 0).ToDictionary((KeyValuePair<int, ulong> p) => p.Value, (KeyValuePair<int, ulong> p) => p.Key);
		HashSet<ulong> hashSet = new HashSet<ulong> { num2 };
		List<NativeBattlegroundsZone> list = new List<NativeBattlegroundsZone>();
		ulong num3 = _mono.Singleton(".ZoneMgr");
		if (num3 != 0L)
		{
			ulong[] array = _mono.ReferenceList(_mono.FieldPointer(num3, "m_zones"), 128);
			foreach (ulong num5 in array)
			{
				int side = _mono.FieldInt32(num5, "m_Side");
				if (includeDuos && IsTeammateBattlegroundsZone(side, _mono.ClassName(_mono.ObjectClass(num5))))
				{
					continue;
				}
				int num6 = _mono.FieldInt32(num5, "m_ServerTag");
				if ((num6 != 1 && num6 != 3 && num6 != 7) || 1 == 0)
				{
					continue;
				}
				List<int> list2 = new List<int>();
				ulong[] array2 = _mono.ReferenceList(_mono.FieldPointer(num5, "m_cards"), 128);
				foreach (ulong num8 in array2)
				{
					if (num8 != 0L)
					{
						ulong num9 = _mono.FieldPointer(num8, "m_entity");
						if (num9 != 0L)
						{
							hashSet.Add(num9);
							list2.Add(ReadEntityId(num9));
						}
					}
				}
				list.Add(new NativeBattlegroundsZone(num6, side, list2.ToArray()));
			}
		}
		foreach (var item3 in _mono.IntKeyDictionary(_mono.FieldPointer(num, "m_playerMap"), referenceValues: true))
		{
			hashSet.Add(item3.Value);
		}
		NativeChoice[] choices = nativeInputs.Choices;
		foreach (NativeChoice nativeChoice in choices)
		{
			foreach (int item4 in nativeChoice.Entities.Append(nativeChoice.Source))
			{
				if (dictionary.TryGetValue(item4, out var value))
				{
					hashSet.Add(value);
				}
			}
		}
		NativeOption[] array3 = nativeInputs.Options?.Options ?? Array.Empty<NativeOption>();
		foreach (NativeOption nativeOption in array3)
		{
			foreach (NativeSubOption item5 in nativeOption.Subs.Prepend(nativeOption.Main))
			{
				foreach (int item6 in item5.Targets.Select((NativeTarget t) => t.Id).Append(item5.EntityId))
				{
					if (dictionary.TryGetValue(item6, out var value2))
					{
						hashSet.Add(value2);
					}
				}
			}
		}
		List<NativeBattlegroundsIdentity> list3 = new List<NativeBattlegroundsIdentity>();
		foreach (var item7 in _mono.IntKeyDictionary(_mono.FieldPointer(num, "m_playerInfoMap"), referenceValues: true, 16))
		{
			(int Key, ulong Value) info = item7;
			list3.Add(new NativeBattlegroundsIdentity(info.Key, ReadAccount("m_gameAccountId"), ReadAccount("m_accountId")));
			ulong ReadAccount(string field)
			{
				ulong num12 = _mono.FieldPointer(info.Value, field);
				ulong num13 = ((num12 == 0L) ? 0 : _mono.FieldPointer(num12, "<EntityId>k__BackingField"));
				ulong result = 0uL;
				if (num13 != 0L)
				{
					IReadOnlyDictionary<string, RemoteMonoRuntime.NativeField> readOnlyDictionary = _mono.Fields(_mono.ObjectClass(num13));
					string name;
					if (readOnlyDictionary.ContainsKey("Low"))
					{
						name = "Low";
					}
					else
					{
						name = (readOnlyDictionary.ContainsKey("low_") ? "low_" : "<Low>k__BackingField");
					}
					result = _mono.Pointer(_mono.FieldAddress(num13, name));
				}
				return result;
			}
		}
		NativeBattlegroundsLeaderboard[] leaderboard = ReadBattlegroundsLeaderboard(hashSet);
		NativeEntity[] entities = (from p in hashSet
			where p != 0
			select ReadEntity(ReadEntityId(p), p)).ToArray();
		Dictionary<int, string> dictionary2 = new Dictionary<int, string>();
		foreach (ulong item8 in hashSet.Where((ulong p) => p != 0))
		{
			if (_mono.Fields(_mono.ObjectClass(item8)).ContainsKey("m_staticEntityDef"))
			{
				string cardId = _mono.String(_mono.FieldPointer(item8, "m_cardIdInternal"));
				string value3 = ReadBattlegroundsEntityName(item8, cardId);
				if (!string.IsNullOrWhiteSpace(value3))
				{
					dictionary2[ReadEntityId(item8)] = value3;
				}
			}
		}
		NativeBattlegroundsTeammate recommendation = null;
		BattlegroundsDuosState battlegroundsDuosState = (includeDuos ? ReadBattlegroundsDuos(nativeInputs, entities, dictionary, out recommendation) : null);
		(int Rating, long Balance) tuple = ReadBattlegroundsAccountMetadata(includeDuos);
		int item = tuple.Rating;
		long item2 = tuple.Balance;
		int[] races = _mono.IntList(_mono.FieldPointer(num, "m_availableRacesInBattlegroundsExcludingAmalgam"), 32);
		if (num == _mono.Singleton(".GameState") && num2 == _mono.FieldPointer(num, "m_gameEntity"))
		{
			int? num10 = nativeInputs.Options?.Id;
			ulong num11 = _mono.FieldPointer(num, "m_options");
			if (num10 == ((num11 != 0L) ? new int?(Int(num11, "ID")) : ((int?)null)))
			{
				NativeBattlegroundsZone[] zones = list.ToArray();
				NativeBattlegroundsIdentity[] identities = list3.ToArray();
				double totalMilliseconds = Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds;
				long readCalls2 = _mono.ReadCalls - readCalls;
				BattlegroundsDuosState duos = battlegroundsDuosState;
				NativeBattlegroundsTeammate teammate = recommendation;
				return new NativeBattlegroundsFrame(nativeInputs, entities, zones, dictionary2, identities, races, item, item2, leaderboard, totalMilliseconds, readCalls2, null, null, duos, teammate);
			}
		}
		throw new IOException("Native battlegrounds frame changed during copy.");
	}

	internal static bool IsTeammateBattlegroundsZone(int side, string className)
	{
		if (((uint)(side - 3) > 1u && side != 6) || 1 == 0)
		{
			return className.StartsWith(".ZoneTeammate", StringComparison.Ordinal);
		}
		return true;
	}

	internal string ReadBattlegroundsEntityName(ulong entity, string cardId)
	{
		IReadOnlyDictionary<string, RemoteMonoRuntime.NativeField> cacheFields = _mono.Fields(_mono.FindClass(".CachedEntityName"));
		NativeEntityName nativeEntityName = ReadDefinition("m_staticEntityDef");
		if (IsCurrentBaseName(cardId, nativeEntityName))
		{
			return nativeEntityName.Name;
		}
		string text = SelectBattlegroundsEntityName(cardId, nativeEntityName, ReadDefinition("m_dynamicEntityDef"));
		if (text.Length == 0)
		{
			return ReadBattlegroundsUncachedMinionName(entity, cardId);
		}
		return text;
		NativeEntityName ReadDefinition(string field)
		{
			ulong num = _mono.FieldPointer(entity, field);
			if (num == 0L || _mono.String(_mono.FieldPointer(num, "m_cardIdInternal")) != cardId)
			{
				return default;
			}
			ulong cache = _mono.FieldAddress(num, "m_cachedEntityName");
			return new NativeEntityName(_mono.String(_mono.Pointer(Address("Name"))), _mono.String(_mono.Pointer(Address("CardId"))), _mono.Int32(Address("OverrideCardNameValue")));
			ulong Address(string name)
			{
				return cache + (uint)(cacheFields[name].Offset - 16);
			}
		}
	}

	private string ReadBattlegroundsUncachedMinionName(ulong entity, string cardId)
	{
		if (cardId.Length == 0)
		{
			return "";
		}
		string name = "m_staticEntityDef";
		ulong num = _mono.FieldPointer(entity, name);
		if (num == 0L || _mono.String(_mono.FieldPointer(num, "m_cardIdInternal")) != cardId)
		{
			name = "m_dynamicEntityDef";
			num = _mono.FieldPointer(entity, name);
		}
		if (num == 0L || _mono.String(_mono.FieldPointer(num, "m_cardIdInternal")) != cardId)
		{
			return "";
		}
		Dictionary<int, int> dictionary = _mono.IntKeyDictionary(_mono.FieldPointer(num, "m_tags"), referenceValues: false, 512).ToDictionary(((int Key, ulong Value) p) => p.Key, ((int Key, ulong Value) p) => (int)p.Value);
		bool flag = dictionary.GetValueOrDefault(202) != 4 || dictionary.GetValueOrDefault(781) != 0;
		if (!flag)
		{
			int valueOrDefault = dictionary.GetValueOrDefault(782);
			bool flag2 = ((valueOrDefault == 0 || valueOrDefault == 28) ? true : false);
			flag = !flag2;
		}
		if (flag)
		{
			return "";
		}
		ulong num2 = _mono.FieldPointer(num, "m_cardTextBuilder");
		flag = num2 != 0;
		if (flag)
		{
			string text = _mono.ClassName(_mono.ObjectClass(num2));
			bool flag2 = ((text == ".CardTextBuilder" || text == ".MultiAltTextScriptDataNumsCardTextBuilder") ? true : false);
			flag = !flag2;
		}
		if (flag)
		{
			return "";
		}
		ulong num3 = _mono.Singleton(".GameDbf", "s_index");
		if (num3 == 0L)
		{
			return "";
		}
		if (num3 != _battlegroundsCardIndex)
		{
			_battlegroundsCardRecords.Clear();
			_battlegroundsCardIndex = num3;
		}
		if (!_battlegroundsCardRecords.TryGetValue(cardId, out var value))
		{
			value = _mono.StringKeyMapValue(_mono.FieldPointer(num3, "m_cardsByCardId"), cardId);
			if (value == 0L)
			{
				return "";
			}
			if (_battlegroundsCardRecords.Count >= 128)
			{
				_battlegroundsCardRecords.Clear();
			}
			_battlegroundsCardRecords[cardId] = value;
		}
		ulong num4 = _mono.FieldPointer(value, "m_name");
		if (num4 == 0L)
		{
			return "";
		}
		string result = SelectBattlegroundsRecordName(cardId, _mono.String(_mono.FieldPointer(value, "m_noteMiniGuid")), _mono.FieldInt32(value, "m_cardTextBuilderType"), _mono.Byte(_mono.FieldAddress(num4, "m_stripped")) != 0, _mono.String(_mono.FieldPointer(num4, "m_currentLocaleValue")));
		if (num3 != _mono.Singleton(".GameDbf", "s_index") || num != _mono.FieldPointer(entity, name) || cardId != _mono.String(_mono.FieldPointer(entity, "m_cardIdInternal")) || cardId != _mono.String(_mono.FieldPointer(num, "m_cardIdInternal")))
		{
			throw new IOException("Native minion definition changed during name copy.");
		}
		return result;
	}

	internal static string SelectBattlegroundsRecordName(string cardId, string recordCardId, int builderType, bool currentLocaleOnly, string name)
	{
		bool flag = cardId.Length != 0 && cardId == recordCardId;
		if (flag)
		{
			bool flag2 = ((builderType == 0 || builderType == 28) ? true : false);
			flag = flag2;
		}
		if (!(flag & currentLocaleOnly) || string.IsNullOrWhiteSpace(name) || name.Length > 128 || name.StartsWith("UNKNOWN ENTITY", StringComparison.Ordinal) || !name.All((char c) =>
		{
			bool flag3 = char.IsLetterOrDigit(c);
			if (!flag3)
			{
				bool flag4;
				switch (c)
				{
				case ' ':
				case '\'':
				case '-':
				case '·':
				case '！':
				case '，':
				case '：':
				case '？':
					flag4 = true;
					break;
				default:
					flag4 = false;
					break;
				}
				flag3 = flag4;
			}
			return flag3;
		}))
		{
			return "";
		}
		return name;
	}

	private static bool IsCurrentBaseName(string cardId, NativeEntityName value)
	{
		if (value.CardId == cardId && value.Override == 0 && !string.IsNullOrWhiteSpace(value.Name))
		{
			return !value.Name.StartsWith("UNKNOWN ENTITY", StringComparison.Ordinal);
		}
		return false;
	}

	internal static string SelectBattlegroundsEntityName(string cardId, NativeEntityName staticName, NativeEntityName dynamicName)
	{
		if (!IsCurrentBaseName(cardId, staticName))
		{
			if (!IsCurrentBaseName(cardId, dynamicName))
			{
				return "";
			}
			return dynamicName.Name;
		}
		return staticName.Name;
	}

	private int ReadEntityId(ulong entity)
	{
		if (!_battlegroundsEntityIds.TryGetValue(entity, out var value))
		{
			throw new IOException("Native zone entity is not published in GameState.");
		}
		return value;
	}

	private NativeBattlegroundsLeaderboard[] ReadBattlegroundsLeaderboard(HashSet<ulong> selected)
	{
		ulong num = _mono.Singleton(".PlayerLeaderboardManager");
		if (num == 0L)
		{
			return Array.Empty<NativeBattlegroundsLeaderboard>();
		}
		Dictionary<int, ulong> dictionary = _mono.IntKeyDictionary(_mono.FieldPointer(num, "m_combatHistory"), referenceValues: true, 16).ToDictionary(((int Key, ulong Value) p) => p.Key, ((int Key, ulong Value) p) => p.Value);
		Dictionary<int, int> dictionary2 = _mono.IntKeyDictionary(_mono.FieldPointer(num, "m_currentWinStreak"), referenceValues: false, 16).ToDictionary(((int Key, ulong Value) p) => p.Key, ((int Key, ulong Value) p) => (int)p.Value);
		List<NativeBattlegroundsLeaderboard> list = new List<NativeBattlegroundsLeaderboard>();
		ulong[] array = _mono.ReferenceList(_mono.FieldPointer(num, "m_teams"), 16);
		foreach (ulong obj in array)
		{
			ulong[] array2 = _mono.ReferenceList(_mono.FieldPointer(obj, "m_teamMembers"), 2);
			foreach (ulong obj2 in array2)
			{
				ulong num4 = _mono.FieldPointer(obj2, "<Entry>k__BackingField");
				if (num4 == 0L)
				{
					continue;
				}
				ulong num5 = _mono.FieldPointer(num4, "m_playerHeroEntity");
				if (num5 != 0L)
				{
					selected.Add(num5);
					int valueOrDefault = _mono.IntKeyDictionary(_mono.FieldPointer(num5, "m_tags"), referenceValues: false).ToDictionary(((int Key, ulong Value) p) => p.Key, ((int Key, ulong Value) p) => (int)p.Value).GetValueOrDefault(30);
					ulong num6 = _mono.FieldPointer(num4, "m_overlay");
					Dictionary<int, int> races = ((num6 == 0L) ? new Dictionary<int, int>() : _mono.IntKeyDictionary(_mono.FieldPointer(num6, "m_raceCounts"), referenceValues: false, 32).ToDictionary(((int Key, ulong Value) p) => p.Key, ((int Key, ulong Value) p) => (int)p.Value));
					int[] damageHistory = (dictionary.TryGetValue(valueOrDefault, out var value) ? (from h in _mono.IntFieldsFromValueList(value, ".RecentCombatInfo", "ownerId", "damageTarget", "damage").TakeLast(2)
						select (h["damageTarget"] != h["ownerId"]) ? h["damage"] : (-h["damage"])).ToArray() : Array.Empty<int>());
					list.Add(new NativeBattlegroundsLeaderboard(valueOrDefault, races, damageHistory, dictionary2.GetValueOrDefault(valueOrDefault)));
				}
			}
		}
		return list.ToArray();
	}

	private (int Rating, long Balance) ReadBattlegroundsAccountMetadata(bool duos = false)
	{
		ulong[] array;
		if (_battlegroundsNetCache == 0L)
		{
			ulong num = _mono.Singleton("Blizzard.T5.Services.ServiceManager", "s_runtimeServices");
			if (num == 0L)
			{
				return (Rating: -1, Balance: -1L);
			}
			array = _mono.ReferenceDictionaryValues(_mono.FieldPointer(num, "m_services"));
			foreach (ulong num2 in array)
			{
				if (num2 != 0L)
				{
					ulong num3 = _mono.FieldPointer(num2, "<Service>k__BackingField");
					if (num3 != 0L && _mono.ClassName(_mono.ObjectClass(num3)) == ".NetCache")
					{
						_battlegroundsNetCache = num3;
						break;
					}
				}
			}
		}
		if (_battlegroundsNetCache == 0L)
		{
			return (Rating: -1, Balance: -1L);
		}
		int item = -1;
		long item2 = -1L;
		array = _mono.ReferenceDictionaryValues(_mono.FieldPointer(_battlegroundsNetCache, "m_netCache"));
		foreach (ulong num4 in array)
		{
			if (num4 != 0L)
			{
				string text = _mono.ClassName(_mono.ObjectClass(num4));
				if (text == ".NetCacheBaconRatingInfo")
				{
					item = _mono.FieldInt32(num4, duos ? "<DuosRating>k__BackingField" : "<Rating>k__BackingField");
				}
				if (text == ".NetCacheBattlegroundsTokenBalance")
				{
					item2 = (long)_mono.Pointer(_mono.FieldAddress(num4, "<Balance>k__BackingField"));
				}
			}
		}
		return (Rating: item, Balance: item2);
	}

	public HearthstoneNativeReader(int processId, bool battlegrounds = false)
	{
		_mono = new RemoteMonoRuntime(processId, battlegrounds);
	}

	public string? ReadLogSessionDirectory()
	{
		_mono.BeginSnapshot();
		ulong num = _mono.Singleton("Blizzard.T5.Logging.LogSystem", "s_logSystem");
		if (num == 0L)
		{
			return null;
		}
		ulong num2 = _mono.FieldPointer(num, "m_configuration");
		if (num2 == 0L)
		{
			return null;
		}
		ulong num3 = _mono.FieldPointer(num2, "<SessionConfig>k__BackingField");
		if (num3 == 0L)
		{
			return null;
		}
		string text = _mono.String(_mono.FieldPointer(num3, "<LogSessionDirectory>k__BackingField"));
		if (num != _mono.Singleton("Blizzard.T5.Logging.LogSystem", "s_logSystem") || num2 != _mono.FieldPointer(num, "m_configuration") || num3 != _mono.FieldPointer(num2, "<SessionConfig>k__BackingField"))
		{
			throw new IOException("Native logging session changed during copy.");
		}
		if (!string.IsNullOrWhiteSpace(text))
		{
			return text;
		}
		return null;
	}

	internal static string BindPowerLogPath(string installationDirectory, string sessionDirectory)
	{
		string fullPath = Path.GetFullPath(Path.Combine(installationDirectory, "Logs"));
		string text = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sessionDirectory, installationDirectory));
		if (!string.Equals(Path.GetDirectoryName(text), fullPath, StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(text).StartsWith("Hearthstone_", StringComparison.Ordinal))
		{
			throw new InvalidDataException("最强AI3.0 原生日志目录不属于目标客户端，已停止读取。");
		}
		return Path.Combine(text, "Power.log");
	}

	public NativeInputs? ReadInputs()
	{
		_mono.BeginSnapshot();
		ulong num = _mono.Singleton(".GameState");
		if (num == 0L)
		{
			return null;
		}
		ulong num2 = _mono.FieldPointer(num, "m_gameEntity");
		if (num2 == 0L)
		{
			return null;
		}
		ulong num3 = _mono.FieldPointer(num, "m_options");
		ulong num4 = _mono.FieldPointer(num, "m_choicesMap");
		if (num4 == 0L)
		{
			return null;
		}
		int num5 = _mono.FieldInt32(num4, "generation");
		NativePlayer[] players = (from p in _mono.IntKeyDictionary(_mono.FieldPointer(num, "m_playerMap"), referenceValues: true)
			where p.Value != 0
			select new NativePlayer(p.Key, _mono.FieldInt32(p.Value, "m_side"), _mono.Byte(_mono.FieldAddress(p.Value, "m_local")) != 0, _mono.String(_mono.FieldPointer(p.Value, "m_name")))).ToArray();
		NativeOptions nativeOptions = ((num3 == 0L) ? null : ReadOptions(num3));
		NativeChoice[] choices = (from p in _mono.IntKeyDictionary(num4, referenceValues: true)
			where p.Value != 0
			select ReadChoice(p.Value)).ToArray();
		HashSet<int> required = nativeOptions?.Options.SelectMany((NativeOption o) => o.Subs.Select((NativeSubOption s) => s.EntityId).Append(o.Main.EntityId)).ToHashSet() ?? new HashSet<int>();
		NativeEntity[] optionEntities = ((required.Count == 0) ? Array.Empty<NativeEntity>() : (from p in _mono.IntKeyDictionary(_mono.FieldPointer(num, "m_entityMap"), referenceValues: true)
			where p.Value != 0L && required.Contains(p.Key)
			select ReadEntity(p.Key, p.Value)).ToArray());
		if (num != _mono.Singleton(".GameState") || num2 != _mono.FieldPointer(num, "m_gameEntity") || num4 != _mono.FieldPointer(num, "m_choicesMap") || num3 != _mono.FieldPointer(num, "m_options") || num5 != _mono.FieldInt32(num4, "generation"))
		{
			throw new IOException("Native input changed during copy.");
		}
		return new NativeInputs(num2.ToString("x"), DateTimeOffset.UtcNow, players, nativeOptions, choices, optionEntities);
	}

	public NativeBoard? ReadBoard()
	{
		long timestamp = Stopwatch.GetTimestamp();
		_mono.BeginSnapshot();
		ulong num = _mono.Singleton(".GameState");
		if (num == 0L)
		{
			return null;
		}
		ulong num2 = _mono.FieldPointer(num, "m_powerProcessor");
		if (_mono.Byte(_mono.FieldAddress(num2, "m_buildingTaskList")) != 0)
		{
			throw new IOException("Native event batch is being built.");
		}
		int num3 = _mono.FieldInt32(num2, "m_nextTaskListId");
		ulong num4 = _mono.FieldPointer(num, "m_options");
		ulong num5 = _mono.FieldPointer(num, "m_choicesMap");
		int num6 = _mono.FieldInt32(num5, "generation");
		if (num == _game && num3 == _lastNextTask && num4 == _lastOptionsPointer && num6 == _lastChoiceGeneration && Stopwatch.GetElapsedTime(_lastBoardAt).TotalMilliseconds < 500.0)
		{
			return null;
		}
		NativeTask[] array = ReadTaskBatch(num, num2, num3);
		NativeEntity[] entities = (from p in _mono.IntKeyDictionary(_mono.FieldPointer(num, "m_entityMap"), referenceValues: true)
			where p.Value != 0
			select ReadEntity(p.Key, p.Value)).ToArray();
		NativePlayer[] players = (from p in _mono.IntKeyDictionary(_mono.FieldPointer(num, "m_playerMap"), referenceValues: true)
			where p.Value != 0
			select new NativePlayer(p.Key, _mono.FieldInt32(p.Value, "m_side"), _mono.Byte(_mono.FieldAddress(p.Value, "m_local")) != 0, _mono.String(_mono.FieldPointer(p.Value, "m_name")))).ToArray();
		NativeOptions options = ((num4 == 0L) ? null : ReadOptions(num4));
		NativeChoice[] choices = (from p in _mono.IntKeyDictionary(num5, referenceValues: true)
			where p.Value != 0
			select ReadChoice(p.Value)).ToArray();
		if (num != _mono.Singleton(".GameState") || num3 != _mono.FieldInt32(num2, "m_nextTaskListId") || num4 != _mono.FieldPointer(num, "m_options") || _mono.Byte(_mono.FieldAddress(num2, "m_buildingTaskList")) != 0)
		{
			throw new IOException("Game changed during native snapshot.");
		}
		if (num != _game)
		{
			_observedTaskIds.Clear();
			_lastNextTask = 0;
			_game = num;
		}
		NativeTask[] array2 = array;
		foreach (NativeTask nativeTask in array2)
		{
			_observedTaskIds.Add(nativeTask.Id);
		}
		_lastNextTask = num3;
		_lastOptionsPointer = num4;
		_lastChoiceGeneration = num6;
		_lastBoardAt = Stopwatch.GetTimestamp();
		return new NativeBoard(num.ToString("x"), num3, DateTimeOffset.UtcNow, entities, players, options, choices, array, (from id in Enumerable.Range(1, Math.Max(0, num3 - 1))
			where !_observedTaskIds.Contains(id)
			select id).ToArray(), Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds);
	}

	private NativeEntity ReadEntity(int id, ulong pointer)
	{
		return new NativeEntity(id, _mono.String(_mono.FieldPointer(pointer, "m_cardIdInternal")), _mono.IntKeyDictionary(_mono.FieldPointer(pointer, "m_tags"), referenceValues: false).ToDictionary(((int Key, ulong Value) p) => p.Key, ((int Key, ulong Value) p) => (int)p.Value));
	}

	private NativeOptions ReadOptions(ulong pointer)
	{
		return new NativeOptions(Int(pointer, "ID"), _mono.ReferenceList(Ref(pointer, "List"), 4096).Select((ulong p, int index) => new NativeOption(index, Int(p, "Type"), ReadSubOption(Ref(p, "Main")), _mono.ReferenceList(Ref(p, "Subs"), 256).Select(ReadSubOption).ToArray())).ToArray());
	}

	private NativeSubOption ReadSubOption(ulong pointer)
	{
		return new NativeSubOption(Int(pointer, "ID"), Int(Ref(pointer, "PlayErrorInfo"), "PlayError"), Int(pointer, "PowerKeyword"), (from p in _mono.ReferenceList(Ref(pointer, "Targets"), 4096)
			select new NativeTarget(Int(p, "ID"), Int(Ref(p, "PlayErrorInfo"), "PlayError"))).ToArray());
	}

	private NativeChoice ReadChoice(ulong pointer)
	{
		return new NativeChoice(Int(pointer, "ID"), Int(pointer, "PlayerId"), Int(pointer, "Source"), Int(pointer, "ChoiceType"), Int(pointer, "CountMin"), Int(pointer, "CountMax"), _mono.IntList(Ref(pointer, "Entities")));
	}

	private NativeTask[] ReadTaskBatch(ulong game, ulong processor, int sequence)
	{
		if ((sequence < 1 || sequence > 100000) ? true : false)
		{
			throw new InvalidDataException("Invalid native task sequence.");
		}
		if (_game == game && _lastNextTask == sequence)
		{
			return Array.Empty<NativeTask>();
		}
		Dictionary<int, NativeTask> dictionary = new Dictionary<int, NativeTask>();
		HashSet<ulong> hashSet = new HashSet<ulong>();
		Stack<ulong> stack = new Stack<ulong>();
		string[] array = new string[4] { "m_powerHistoryFirstTaskList", "m_powerHistoryLastTaskList", "m_currentTaskList", "m_previousTaskList" };
		foreach (string name in array)
		{
			stack.Push(_mono.FieldPointer(processor, name));
		}
		ulong obj = _mono.FieldPointer(processor, "m_powerQueue");
		ulong[] array2 = _mono.ReferenceList(_mono.FieldPointer(obj, "m_list"));
		foreach (ulong item in array2)
		{
			stack.Push(item);
		}
		ulong result;
		while (stack.TryPop(out result))
		{
			if (result == 0L || !hashSet.Add(result))
			{
				continue;
			}
			if (hashSet.Count > 20000)
			{
				throw new InvalidDataException("Native task traversal exceeded bound.");
			}
			int num = _mono.FieldInt32(result, "m_id");
			array = new string[3] { "m_previous", "m_next", "m_parent" };
			foreach (string name2 in array)
			{
				stack.Push(_mono.FieldPointer(result, name2));
			}
			if (num > 0 && (_game != game || !_observedTaskIds.Contains(num)))
			{
				List<NativePower> list = new List<NativePower>();
				ulong num2 = _mono.FieldPointer(result, "m_blockStart");
				if (num2 != 0L)
				{
					list.Add(ReadPower(num2));
				}
				array2 = _mono.ReferenceList(_mono.FieldPointer(result, "m_tasks"));
				foreach (ulong obj2 in array2)
				{
					list.Add(ReadPower(_mono.FieldPointer(obj2, "m_power")));
				}
				ulong num3 = _mono.FieldPointer(result, "m_blockEnd");
				if (num3 != 0L)
				{
					list.Add(ReadPower(num3));
				}
				dictionary[num] = new NativeTask(num, list.ToArray());
			}
		}
		return dictionary.Values.OrderBy((NativeTask t) => t.Id).ToArray();
	}

	private NativePower ReadPower(ulong pointer)
	{
		int num = Int(pointer, "Type");
		Dictionary<string, object> dictionary = new Dictionary<string, object>();
		switch (num)
		{
		case 1:
		case 2:
		case 9:
			dictionary["entity"] = ReadWireEntity(Ref(pointer, "Entity"));
			break;
		case 3:
			dictionary["entity"] = Int(pointer, "Entity");
			dictionary["zone"] = Int(pointer, "Zone");
			break;
		case 4:
			dictionary["entity"] = Int(pointer, "Entity");
			dictionary["tag"] = Int(pointer, "Tag");
			dictionary["value"] = Int(pointer, "Value");
			break;
		case 5:
			dictionary["blockType"] = Int(pointer, "BlockType");
			dictionary["entities"] = _mono.IntList(Ref(pointer, "Entities"));
			dictionary["target"] = Int(pointer, "Target");
			break;
		case 7:
			dictionary["game"] = ReadWireEntity(Ref(pointer, "Game"));
			dictionary["players"] = (from p in _mono.ReferenceList(Ref(pointer, "Players"), 16)
				select ReadWireEntity(Ref(p, "Player"))).ToArray();
			break;
		case 8:
			dictionary["metaType"] = Int(pointer, "MetaType");
			dictionary["data"] = Int(pointer, "Data");
			dictionary["info"] = _mono.IntList(Ref(pointer, "Info"));
			break;
		}
		return new NativePower(num, dictionary);
	}

	private NativeEntity ReadWireEntity(ulong pointer)
	{
		return new NativeEntity(Int(pointer, "ID"), _mono.String(Ref(pointer, "CardID")), _mono.ReferenceList(Ref(pointer, "Tags"), 4096).ToDictionary((ulong p) => Int(p, "Name"), (ulong p) => Int(p, "Value")));
	}

	private int Int(ulong obj, string property)
	{
		if (obj != 0L)
		{
			return _mono.FieldInt32(obj, "<" + property + ">k__BackingField");
		}
		return 0;
	}

	private ulong Ref(ulong obj, string property)
	{
		if (obj != 0L)
		{
			return _mono.FieldPointer(obj, "<" + property + ">k__BackingField");
		}
		return 0uL;
	}

	public void Dispose()
	{
		_mono.Dispose();
	}

	private BattlegroundsDuosState? ReadBattlegroundsDuos(NativeInputs inputs, NativeEntity[] entities, IReadOnlyDictionary<int, ulong> pointers, out NativeBattlegroundsTeammate? recommendation)
	{
		recommendation = null;
		NativePlayer local = inputs.Players.SingleOrDefault((NativePlayer p) => p.Local);
		if ((object)local == null)
		{
			return null;
		}
		NativeEntity? nativeEntity = entities.FirstOrDefault((NativeEntity e) => e.Tags.GetValueOrDefault(202) == 2 && e.Tags.GetValueOrDefault(30) == local.Id);
		NativeEntity nativeEntity2 = entities.FirstOrDefault((NativeEntity e) => e.Tags.GetValueOrDefault(202) == 3 && e.Tags.GetValueOrDefault(30) == local.Id);
		int num = nativeEntity?.Tags.GetValueOrDefault(2939) ?? 0;
		if (num == 0)
		{
			num = nativeEntity2?.Tags.GetValueOrDefault(2939) ?? 0;
		}
		int num2 = nativeEntity?.Tags.GetValueOrDefault(3095) ?? 0;
		if (num2 == 0)
		{
			num2 = nativeEntity2?.Tags.GetValueOrDefault(3095) ?? 0;
		}
		int num3 = entities.FirstOrDefault((NativeEntity e) => e.Tags.GetValueOrDefault(202) == 1)?.Tags.GetValueOrDefault(20) ?? 0;
		BattlegroundsDuosState battlegroundsDuosState = new BattlegroundsDuosState
		{
			TeammatePlayerId = num,
			TeamId = num2,
			OptionsPacketId = (inputs.Options?.Id ?? 0)
		};
		if (num3 < 1 || num3 % 2 == 0)
		{
			return battlegroundsDuosState;
		}
		ulong num4 = _mono.Singleton(".TeammateBoardViewer");
		if (num4 == 0L || _mono.Byte(_mono.FieldAddress(num4, "m_initialized")) == 0)
		{
			return battlegroundsDuosState;
		}
		ulong num5 = _mono.FieldPointer(num4, "m_teammateHandViewer");
		ulong num6 = _mono.FieldPointer(num4, "m_teammateMinionViewer");
		ulong num7 = _mono.FieldPointer(num4, "m_teammateHeroViewer");
		ulong num8 = _mono.FieldPointer(num4, "m_teammateGameModeButtonViewer");
		if (num5 == 0L || num6 == 0L || num7 == 0L || num8 == 0L)
		{
			return battlegroundsDuosState;
		}
		NativeEntity[] array = ReadFriendly(num5);
		NativeEntity[] array2 = ReadFriendly(num6);
		NativeEntity[] source = ReadFriendly(num7);
		ulong num9 = _mono.FieldPointer(num7, "m_teammateHero");
		if (num9 == 0L)
		{
			return battlegroundsDuosState;
		}
		NativeEntity nativeEntity3 = ReadEntity(0, num9);
		nativeEntity3 = nativeEntity3 with
		{
			Id = nativeEntity3.Tags.GetValueOrDefault(53)
		};
		if (nativeEntity3.Id <= 0 || nativeEntity3.Tags.GetValueOrDefault(50) != local.Id)
		{
			return battlegroundsDuosState;
		}
		ulong obj = _mono.FieldPointer(num4, "m_teammatePlayerTags");
		recommendation = new NativeBattlegroundsTeammate(_mono.FieldInt32(num8, "m_teammateGold"), _mono.FieldInt32(num8, "m_teammateMaxGold"), _mono.FieldInt32(num8, "m_teammateRefreshCost"), _mono.FieldInt32(num8, "m_teammateTavernTierCost"), _mono.IntKeyDictionary(_mono.FieldPointer(obj, "m_values"), referenceValues: false, 512).ToDictionary(((int Key, ulong Value) p) => p.Key, ((int Key, ulong Value) p) => (int)p.Value), nativeEntity3, source.Where((NativeEntity e) => e.Tags.GetValueOrDefault(202) == 10).ToArray(), array, array2);
		List<BattlegroundsDuosPassOption> list = new List<BattlegroundsDuosPassOption>();
		NativeOption[] array3 = inputs.Options?.Options ?? Array.Empty<NativeOption>();
		foreach (NativeOption option in array3)
		{
			if (option.Main.PowerKeyword == 3178 && option.Main.Error == 0)
			{
				NativeEntity nativeEntity4 = entities.FirstOrDefault((NativeEntity e) => e.Id == option.Main.EntityId);
				if ((object)nativeEntity4 != null && nativeEntity4.Tags.GetValueOrDefault(50) == local.Id && nativeEntity4.Tags.GetValueOrDefault(49) == 3 && pointers.TryGetValue(nativeEntity4.Id, out var value))
				{
					list.Add(new BattlegroundsDuosPassOption(nativeEntity4.Id, nativeEntity4.CardId, _mono.FieldInt32(value, "m_realTimeDeckActionCost")));
				}
			}
		}
		return battlegroundsDuosState with
		{
			Ready = true,
			TeammateHandCount = _mono.FieldInt32(num5, "m_friendlyCardsInHand"),
			Board = Cards(array2, BattlegroundsZone.Board),
			Hand = Cards(array, BattlegroundsZone.Hand),
			PassOptions = list
		};
		static BattlegroundsEntity[] Cards(NativeEntity[] raw, BattlegroundsZone zone)
		{
			return raw.Select((NativeEntity entity) =>
			{
				BattlegroundsEntity battlegroundsEntity = new BattlegroundsEntity
				{
					EntityId = entity.Id.ToString(CultureInfo.InvariantCulture),
					CardId = entity.CardId,
					Zone = zone,
					Attack = entity.Tags.GetValueOrDefault(47),
					Health = entity.Tags.GetValueOrDefault(45) - entity.Tags.GetValueOrDefault(44),
					TavernTier = entity.Tags.GetValueOrDefault(1440),
					IsGolden = (entity.Tags.GetValueOrDefault(12) != 0)
				};
				BattlegroundsEntity battlegroundsEntity2 = battlegroundsEntity;
				int valueOrDefault = entity.Tags.GetValueOrDefault(202);
				bool flag = ((valueOrDefault == 4 || valueOrDefault == 39) ? true : false);
				battlegroundsEntity2.IsSpell = !flag;
				battlegroundsEntity.Tags = new Dictionary<string, string> { ["duos.race"] = entity.Tags.GetValueOrDefault(200).ToString(CultureInfo.InvariantCulture) };
				return battlegroundsEntity;
			}).ToArray();
		}
		NativeEntity[] ReadFriendly(ulong part)
		{
			List<NativeEntity> list2 = new List<NativeEntity>();
			foreach (var item in _mono.IntKeyDictionary(_mono.FieldPointer(part, "m_entityActors"), referenceValues: true, 32))
			{
				if (item.Value != 0L)
				{
					ulong num11 = _mono.FieldPointer(item.Value, "m_entity");
					if (num11 != 0L)
					{
						NativeEntity nativeEntity5 = ReadEntity(item.Key, num11);
						if (nativeEntity5.Tags.GetValueOrDefault(50) == local.Id && !string.IsNullOrWhiteSpace(nativeEntity5.CardId))
						{
							list2.Add(nativeEntity5);
						}
					}
				}
			}
			return list2.ToArray();
		}
	}
}
