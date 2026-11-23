using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace HsAuto.Core.Automation;

public static class NeteaseBoxArenaCurrentScoreExtractor
{
	private sealed record MemoryToken(int Offset, string Value);

	private const int ContextBeforeBytes = 1024;

	private const int ContextAfterBytes = 8192;

	private static readonly byte[] VisibleScoreLabel = Encoding.Unicode.GetBytes("主播评分：");

	private static readonly byte[][] VisibleHeroAverageLabels = new byte[2][]
	{
		Encoding.Unicode.GetBytes("均胜场"),
		Encoding.Unicode.GetBytes("均胜")
	};

	public static bool TryExtract(byte[] bytes, IReadOnlyList<string> cardIds, out IReadOnlyDictionary<string, int> scores)
	{
		scores = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
		if (bytes.Length == 0 || cardIds.Count == 0)
		{
			return false;
		}
		string s = string.Join(',', cardIds);
		foreach (int anchor in from result2 in FindOffsets(bytes, Encoding.UTF8.GetBytes(s))
			orderby result2 descending
			select result2)
		{
			int num = Math.Max(0, anchor - 1024);
			if ((num & 1) != 0)
			{
				num--;
			}
			int end = Math.Min(bytes.Length, anchor + 8192);
			IReadOnlyList<MemoryToken> source = ReadUtf16Tokens(bytes, num, end);
			MemoryToken label = source.FirstOrDefault((MemoryToken token) => token.Offset >= anchor && string.Equals(token.Value, "评分", StringComparison.Ordinal));
			if (label == null)
			{
				continue;
			}
			List<(int, int)> list = new List<(int, int)>();
			foreach (MemoryToken item2 in source.Where((MemoryToken token) => token.Offset > label.Offset))
			{
				bool flag = !int.TryParse(item2.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result);
				if (!flag)
				{
					bool flag2 = ((result < 0 || result > 100) ? true : false);
					flag = flag2;
				}
				if (flag)
				{
					continue;
				}
				if (list.Count > 0)
				{
					if (item2.Offset - list[list.Count - 1].Item1 < 16)
					{
						continue;
					}
				}
				list.Add((item2.Offset, result));
				if (list.Count != cardIds.Count)
				{
					continue;
				}
				Dictionary<string, int> dictionary = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
				for (int num2 = 0; num2 < cardIds.Count; num2++)
				{
					string key = cardIds[num2];
					int item = list[num2].Item2;
					if (!dictionary.TryGetValue(key, out var value) || item > value)
					{
						dictionary[key] = item;
					}
				}
				scores = dictionary;
				return true;
			}
		}
		return false;
	}

	public static bool TryExtractVisibleScores(byte[] bytes, int count, out int[] scores)
	{
		scores = Array.Empty<int>();
		if (bytes.Length == 0 || count <= 0)
		{
			return false;
		}
		IReadOnlyList<int> readOnlyList = ReadVisibleScores(bytes);
		if (readOnlyList.Count < count)
		{
			return false;
		}
		Dictionary<string, (int, int, int[])> dictionary = new Dictionary<string, (int, int, int[])>(StringComparer.Ordinal);
		for (int i = 0; i <= readOnlyList.Count - count; i++)
		{
			int[] array = new int[count];
			for (int j = 0; j < count; j++)
			{
				array[j] = readOnlyList[i + j];
			}
			string key = string.Join(',', array);
			if (dictionary.TryGetValue(key, out var value))
			{
				dictionary[key] = (value.Item1 + 1, i, value.Item3);
			}
			else
			{
				dictionary[key] = (1, i, array);
			}
		}
		(int, int, int[]) tuple = dictionary.Values.OrderByDescending(((int Count, int LastIndex, int[] Values) candidate) => candidate.Count).ThenByDescending(((int Count, int LastIndex, int[] Values) candidate) => candidate.LastIndex).FirstOrDefault();
		if (tuple.Item3 == null || (tuple.Item1 < 2 && readOnlyList.Count > count))
		{
			return false;
		}
		scores = tuple.Item3;
		return true;
	}

	public static bool TryExtractVisibleHeroAverageWins(byte[] bytes, int count, out int[] scores)
	{
		scores = Array.Empty<int>();
		if (bytes.Length == 0 || count <= 0)
		{
			return false;
		}
		int[] array = (from result in VisibleHeroAverageLabels.SelectMany((byte[] label) => FindOffsets(bytes, label)).Distinct()
			orderby result
			select result).ToArray();
		if (array.Length == 0)
		{
			return false;
		}
		Dictionary<string, (int, int[])> dictionary = new Dictionary<string, (int, int[])>(StringComparer.Ordinal);
		int[] array2 = array;
		foreach (int num2 in array2)
		{
			int start = Math.Max(0, num2 - 256);
			int end = Math.Min(bytes.Length, num2 + 16384);
			IReadOnlyList<int> readOnlyList = ReadDecimalHundredths(bytes, start, end, num2);
			if (readOnlyList.Count < count)
			{
				continue;
			}
			IEnumerable<int> enumerable2;
			if (readOnlyList.Count < count * 3)
			{
				IEnumerable<int> enumerable = new int[1];
				enumerable2 = enumerable;
			}
			else
			{
				enumerable2 = Enumerable.Range(0, 3);
			}
			foreach (int item in enumerable2)
			{
				int[] array3 = readOnlyList.Skip(item).Where((int _, int index) => index % 3 == 0).Take(count)
					.ToArray();
				if (array3.Length == count && !array3.Any((int num3) => (num3 < 100 || num3 > 1200) ? true : false))
				{
					string key = string.Join(',', array3);
					if (dictionary.TryGetValue(key, out var value))
					{
						dictionary[key] = (value.Item1 + 1, value.Item2);
					}
					else
					{
						dictionary[key] = (1, array3);
					}
				}
			}
		}
		(int, int[]) tuple = dictionary.Values.OrderByDescending(((int Count, int[] Values) candidate) => candidate.Count).ThenBy(((int Count, int[] Values) candidate) => string.Join(',', candidate.Values), StringComparer.Ordinal).FirstOrDefault();
		if (tuple.Item2 == null)
		{
			return false;
		}
		scores = tuple.Item2;
		return true;
	}

	private static IReadOnlyList<int> ReadVisibleScores(byte[] bytes)
	{
		List<int> list = new List<int>();
		int num = 0;
		while (num <= bytes.Length - VisibleScoreLabel.Length)
		{
			int num2 = bytes.AsSpan(num).IndexOf(VisibleScoreLabel);
			if (num2 < 0)
			{
				break;
			}
			int num3 = num + num2;
			int i = num3 + VisibleScoreLabel.Length;
			int num4 = 0;
			int num5 = 0;
			for (; i + 1 < bytes.Length; i += 2)
			{
				if (num5 >= 3)
				{
					break;
				}
				byte b = bytes[i];
				if (b < 48 || b > 57 || bytes[i + 1] != 0)
				{
					break;
				}
				num4 = num4 * 10 + bytes[i] - 48;
				num5++;
			}
			if (num5 > 0 && num4 <= 100 && i + 1 < bytes.Length && bytes[i] == 6 && bytes[i + 1] == 82)
			{
				list.Add(num4);
			}
			num = num3 + VisibleScoreLabel.Length;
		}
		return list;
	}

	private static IReadOnlyList<int> ReadDecimalHundredths(byte[] bytes, int start, int end, int minimumOffset)
	{
		List<int> list = new List<int>();
		for (int i = Math.Max(start, minimumOffset); i + 3 < end; i += 2)
		{
			int j = i;
			int num = 0;
			int num2 = 0;
			for (; j + 1 < end; j += 2)
			{
				byte b = bytes[j];
				if (b < 48 || b > 57 || bytes[j + 1] != 0 || num2 >= 3)
				{
					break;
				}
				num = num * 10 + bytes[j] - 48;
				num2++;
			}
			if (num2 == 0 || j + 3 >= end || bytes[j] != 46 || bytes[j + 1] != 0)
			{
				continue;
			}
			j += 2;
			int num3 = 0;
			int num4 = 0;
			for (; j + 1 < end; j += 2)
			{
				byte b = bytes[j];
				if (b < 48 || b > 57 || bytes[j + 1] != 0 || num4 >= 2)
				{
					break;
				}
				num3 = num3 * 10 + bytes[j] - 48;
				num4++;
			}
			if (num4 != 0)
			{
				if (num4 == 1)
				{
					num3 *= 10;
				}
				list.Add(num * 100 + num3);
				i = j - 2;
			}
		}
		return list;
	}

	private static IReadOnlyList<MemoryToken> ReadUtf16Tokens(byte[] bytes, int start, int end)
	{
		List<MemoryToken> list = new List<MemoryToken>();
		int num = -1;
		StringBuilder stringBuilder = new StringBuilder();
		for (int i = start; i + 1 < end; i += 2)
		{
			char c = BitConverter.ToChar(bytes, i);
			if ((c >= ' ' && c <= '~') || (c >= '一' && c <= '鿿'))
			{
				if (num < 0)
				{
					num = i;
				}
				stringBuilder.Append(c);
			}
			else
			{
				AddToken(list, num, stringBuilder);
				num = -1;
				stringBuilder.Clear();
			}
		}
		AddToken(list, num, stringBuilder);
		return list;
	}

	private static void AddToken(ICollection<MemoryToken> output, int offset, StringBuilder builder)
	{
		if (offset >= 0 && builder.Length != 0)
		{
			string text = builder.ToString().Trim();
			if (text.Length > 0)
			{
				output.Add(new MemoryToken(offset, text));
			}
		}
	}

	private static IReadOnlyList<int> FindOffsets(byte[] bytes, byte[] needle)
	{
		List<int> list = new List<int>();
		int num = 0;
		while (num <= bytes.Length - needle.Length)
		{
			int num2 = bytes.AsSpan(num).IndexOf(needle);
			if (num2 < 0)
			{
				break;
			}
			int num3 = num + num2;
			list.Add(num3);
			num = num3 + needle.Length;
		}
		return list;
	}
}
