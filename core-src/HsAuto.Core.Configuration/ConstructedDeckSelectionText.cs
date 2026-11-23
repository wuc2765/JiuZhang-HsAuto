using System;
using System.Globalization;

namespace HsAuto.Core.Configuration;

public static class ConstructedDeckSelectionText
{
	public static string Format(string? name, int index)
	{
		if (string.IsNullOrWhiteSpace(name))
		{
			if (index < 0)
			{
				return "";
			}
			return $"第 {(long)index + 1L} 副卡组";
		}
		return name.Trim();
	}

	public static int? ParseIndex(string? text)
	{
		string text2 = text?.Trim() ?? "";
		if (!text2.StartsWith("第 ", StringComparison.Ordinal) || !text2.EndsWith(" 副卡组", StringComparison.Ordinal))
		{
			return null;
		}
		string text3 = text2;
		if (!int.TryParse(text3.Substring(2, text3.Length - 4 - 2), NumberStyles.None, CultureInfo.InvariantCulture, out var result) || result <= 0)
		{
			return null;
		}
		return result - 1;
	}
}
