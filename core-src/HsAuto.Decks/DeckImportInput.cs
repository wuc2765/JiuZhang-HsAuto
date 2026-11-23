using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace HsAuto.Decks;

public sealed record DeckImportInput(string Code, string Name, string Format)
{
	public static DeckImportInput Parse(string text, string? name = null)
	{
		if (string.IsNullOrWhiteSpace(text) || text.Length > 32768)
		{
			throw new ArgumentException("请填写卡组代码或分享文本（最多32768字）。");
		}
		string[] array = (from m in Regex.Matches(text, "(?<![A-Za-z0-9+/])[A-Za-z0-9+/]{16,}={0,2}(?![A-Za-z0-9+/=])")
			select m.Value).Where(GoldStudioDeckPreset.IsCode).Distinct(StringComparer.Ordinal).ToArray();
		if (array.Length != 1)
		{
			throw new ArgumentException("每次请填写一套完整卡组代码；支持纯代码或带名称的分享文本。");
		}
		string format = Convert.FromBase64String(array[0])[2] switch
		{
			1 => "Wild", 
			2 => "Standard", 
			_ => throw new ArgumentException("只支持标准或狂野卡组代码。"), 
		};
		bool flag = !string.IsNullOrWhiteSpace(name);
		name = (flag ? name.Trim() : Regex.Match(text, "(?m)^\\s*\\\\?###\\s*(?<name>[^\\r\\n]+)").Groups["name"].Value.Trim().TrimEnd('\\').Trim());
		if (flag && name.Length > 24)
		{
			throw new ArgumentException("卡组名称最多24字。");
		}
		if (name.Any(char.IsControl))
		{
			throw new ArgumentException("卡组名称不能包含控制字符。");
		}
		return new DeckImportInput(array[0], Truncate(name, 24), format);
	}

	public static string UniqueName(string name, IEnumerable<string> existing)
	{
		HashSet<string> hashSet = existing.ToHashSet(StringComparer.OrdinalIgnoreCase);
		if (name.Length > 0 && !hashSet.Contains(name))
		{
			return name;
		}
		string text = ((name.Length == 0) ? "导入卡组" : Truncate(name, 17));
		string text2;
		do
		{
			text2 = text + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
		}
		while (hashSet.Contains(text2));
		return text2;
	}

	private static string Truncate(string value, int length)
	{
		if (value.Length > length)
		{
			return value.Substring(0, char.IsHighSurrogate(value[length - 1]) ? (length - 1) : length);
		}
		return value;
	}
}
