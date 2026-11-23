using System;
using System.Linq;

namespace HsAuto.Decks;

public static class GoldStudioDeckPreset
{
	public const string Automatic = "自动";

	public static string[] Parse(string? text)
	{
		if (string.IsNullOrWhiteSpace(text))
		{
			return Array.Empty<string>();
		}
		if (text.Length > 32768)
		{
			throw new ArgumentException("预设卡组内容过长（最多 32768 字）。");
		}
		string[] array = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
		if (array.Length > 27)
		{
			throw new ArgumentException("最多填写 27 个卡组名称或代码，请用空格分隔。");
		}
		if (Enumerable.Contains(array, "自动") && array.Length != 1)
		{
			throw new ArgumentException("“自动”须单独填写，或改为用空格分隔的卡组名称／代码。");
		}
		string[] array2 = array;
		foreach (string text2 in array2)
		{
			if (!IsCode(text2) && text2.Length > 24)
			{
				throw new ArgumentException("卡组名称最多 24 字；多个名称请用空格分隔，代码请填写完整代码。");
			}
		}
		return array.Distinct(StringComparer.Ordinal).ToArray();
	}

	public static bool IsCode(string value)
	{
		int length = value.Length;
		if ((length < 16 || length > 4096) ? true : false)
		{
			return false;
		}
		Span<byte> bytes = stackalloc byte[4096];
		if (Convert.TryFromBase64String(value, bytes, out var bytesWritten) && bytesWritten >= 4 && bytes[0] == 0)
		{
			return bytes[1] == 1;
		}
		return false;
	}
}
