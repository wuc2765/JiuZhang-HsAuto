using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.App;

internal static class BepInExMultiClientLoggingPolicy
{
	internal const string RelativeConfigPath = "BepInEx\\config\\BepInEx.cfg";

	private const string DiskLoggingSection = "Logging.Disk";

	private const string EnabledKey = "Enabled";

	public static BepInExMultiClientLoggingPlan CreatePlan(string hearthstoneRoot, bool disableSharedDiskLogging)
	{
		if (string.IsNullOrWhiteSpace(hearthstoneRoot))
		{
			throw new ArgumentException("The Hearthstone root is required.", "hearthstoneRoot");
		}
		string text = Path.Combine(hearthstoneRoot, "BepInEx\\config\\BepInEx.cfg");
		byte[] array = (File.Exists(text) ? File.ReadAllBytes(text) : Array.Empty<byte>());
		bool hasUtf8Bom = array.AsSpan().StartsWith(Encoding.UTF8.Preamble);
		string text2 = DecodeUtf8(array, hasUtf8Bom);
		bool flag = !disableSharedDiskLogging;
		if ((array.Length == 0) & flag)
		{
			return new BepInExMultiClientLoggingPlan(RequiresUpdate: false, text, text2, hasUtf8Bom, flag);
		}
		string updatedText = SetSharedDiskLoggingEnabled(text2, flag, out var changed);
		return new BepInExMultiClientLoggingPlan(changed, text, updatedText, hasUtf8Bom, flag);
	}

	public static async Task ApplyAsync(BepInExMultiClientLoggingPlan plan, CancellationToken cancellationToken)
	{
		if (!plan.RequiresUpdate)
		{
			return;
		}
		cancellationToken.ThrowIfCancellationRequested();
		string text = Path.GetDirectoryName(plan.ConfigPath) ?? throw new InvalidOperationException("BepInEx config directory is unavailable.");
		Directory.CreateDirectory(text);
		string temporaryPath = Path.Combine(text, $".{Path.GetFileName(plan.ConfigPath)}.{Guid.NewGuid():N}.tmp");
		try
		{
			UTF8Encoding encoding = new UTF8Encoding(plan.HasUtf8Bom);
			await File.WriteAllTextAsync(temporaryPath, plan.UpdatedText, encoding, cancellationToken);
			cancellationToken.ThrowIfCancellationRequested();
			File.Move(temporaryPath, plan.ConfigPath, overwrite: true);
		}
		finally
		{
			try
			{
				File.Delete(temporaryPath);
			}
			catch
			{
			}
		}
	}

	internal static string SetSharedDiskLoggingEnabled(string text, bool enabled, out bool changed)
	{
		if (text == null)
		{
			text = "";
		}
		string text2 = (enabled ? "true" : "false");
		string text3 = (text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n");
		bool flag = text.EndsWith("\r\n", StringComparison.Ordinal) || text.EndsWith("\n", StringComparison.Ordinal);
		List<string> list = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
		if (flag && list.Count > 0)
		{
			if (list[list.Count - 1].Length == 0)
			{
				list.RemoveAt(list.Count - 1);
			}
		}
		int num = -1;
		int num2 = list.Count;
		for (int i = 0; i < list.Count; i++)
		{
			if (TryGetSectionName(list[i], out string sectionName))
			{
				if (num >= 0)
				{
					num2 = i;
					break;
				}
				if (string.Equals(sectionName, "Logging.Disk", StringComparison.OrdinalIgnoreCase))
				{
					num = i;
				}
			}
		}
		if (num < 0)
		{
			if (list.Count > 0)
			{
				if (list[list.Count - 1].Length > 0)
				{
					list.Add("");
				}
			}
			list.Add("[Logging.Disk]");
			list.Add("Enabled = " + text2);
			changed = true;
			return string.Join(text3, list) + text3;
		}
		for (int j = num + 1; j < num2; j++)
		{
			if (!TryGetSetting(list[j], out string key, out int valueStart) || !string.Equals(key, "Enabled", StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}
			string text4 = list[j];
			int num3 = valueStart;
			if (string.Equals(StripInlineComment(text4.Substring(num3, text4.Length - num3)).Trim(), text2, StringComparison.OrdinalIgnoreCase))
			{
				changed = false;
				return text;
			}
			int k;
			for (k = valueStart; k < list[j].Length && !char.IsWhiteSpace(list[j][k]); k++)
			{
				char c = list[j][k];
				if (c == '#' || c == ';')
				{
					break;
				}
			}
			int index = j;
			string text5 = list[j].Substring(0, valueStart);
			text4 = list[j];
			num3 = k;
			list[index] = text5 + text2 + text4.Substring(num3, text4.Length - num3);
			changed = true;
			return string.Join(text3, list) + (flag ? text3 : "");
		}
		list.Insert(num2, "Enabled = " + text2);
		changed = true;
		return string.Join(text3, list) + (flag ? text3 : "");
	}

	private static string DecodeUtf8(byte[] bytes, bool hasUtf8Bom)
	{
		if (bytes.Length == 0)
		{
			return "";
		}
		int num = (hasUtf8Bom ? Encoding.UTF8.Preamble.Length : 0);
		return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes, num, bytes.Length - num);
	}

	private static bool TryGetSectionName(string line, out string sectionName)
	{
		string text = line.Trim();
		if (text.Length >= 3 && text[0] == '[')
		{
			if (text[text.Length - 1] == ']')
			{
				string text2 = text;
				sectionName = text2.Substring(1, text2.Length - 1 - 1).Trim();
				return sectionName.Length > 0;
			}
		}
		sectionName = "";
		return false;
	}

	private static bool TryGetSetting(string line, out string key, out int valueStart)
	{
		key = "";
		valueStart = -1;
		string text = line.TrimStart();
		bool flag = text.Length == 0;
		if (!flag)
		{
			char c = text[0];
			bool flag2 = ((c == '#' || c == ';') ? true : false);
			flag = flag2;
		}
		if (flag)
		{
			return false;
		}
		int num = line.IndexOf('=');
		if (num <= 0)
		{
			return false;
		}
		key = line.Substring(0, num).Trim();
		valueStart = num + 1;
		while (valueStart < line.Length && char.IsWhiteSpace(line[valueStart]))
		{
			valueStart++;
		}
		return key.Length > 0;
	}

	private static string StripInlineComment(string value)
	{
		int num = FindInlineCommentStart(value, 0);
		if (num >= value.Length)
		{
			return value;
		}
		return value.Substring(0, num);
	}

	private static int FindInlineCommentStart(string value, int startIndex)
	{
		for (int i = Math.Max(0, startIndex); i < value.Length; i++)
		{
			char c = value[i];
			bool flag = ((c == '#' || c == ';') ? true : false);
			if (flag && (i == 0 || char.IsWhiteSpace(value[i - 1])))
			{
				return i;
			}
		}
		return value.Length;
	}
}
