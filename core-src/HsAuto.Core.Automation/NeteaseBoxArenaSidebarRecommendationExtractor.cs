using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace HsAuto.Core.Automation;

public static class NeteaseBoxArenaSidebarRecommendationExtractor
{
	private static readonly string[] RecommendationPanelTitles = new string[2] { "推荐打法", "打法参考" };

	private const string ChoiceSectionTitle = "选择卡牌";

	private static readonly string[] DiscardSectionTitles = new string[3] { "舍弃卡牌", "弃掉卡牌", "弃牌推荐" };

	private const string PanelEndMarker = "切换内嵌";

	public static IReadOnlyList<NeteaseBoxArenaRecommendation> Extract(byte[] bytes, IReadOnlyDictionary<string, string> currentCardNames, bool expectDiscard, int processId, ulong baseAddress, DateTimeOffset capturedAt)
	{
		if (bytes.Length == 0 || currentCardNames.Count == 0)
		{
			return Array.Empty<NeteaseBoxArenaRecommendation>();
		}
		if (expectDiscard)
		{
			IReadOnlyList<(string, int)> readOnlyList = CollectDiscardMatches(bytes, currentCardNames, Encoding.Unicode);
			if (readOnlyList.Count != 5)
			{
				readOnlyList = CollectDiscardMatches(bytes, currentCardNames, Encoding.UTF8);
			}
			if (readOnlyList.Count != 5)
			{
				return Array.Empty<NeteaseBoxArenaRecommendation>();
			}
			return new _003C_003Ez__ReadOnlySingleElementList<NeteaseBoxArenaRecommendation>(new NeteaseBoxArenaRecommendation(Array.Empty<string>(), readOnlyList.Select(((string CardId, int Offset) item) => item.CardId).ToArray(), "visible-sidebar", capturedAt, processId, baseAddress + (ulong)readOnlyList[0].Item2));
		}
		Dictionary<string, int> dictionary = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
		CollectChoiceMatches(bytes, currentCardNames, Encoding.Unicode, dictionary);
		CollectChoiceMatches(bytes, currentCardNames, Encoding.UTF8, dictionary);
		if (dictionary.Count != 1)
		{
			return Array.Empty<NeteaseBoxArenaRecommendation>();
		}
		KeyValuePair<string, int> keyValuePair = dictionary.Single();
		return new _003C_003Ez__ReadOnlySingleElementList<NeteaseBoxArenaRecommendation>(new NeteaseBoxArenaRecommendation(new _003C_003Ez__ReadOnlySingleElementList<string>(keyValuePair.Key), Array.Empty<string>(), "", capturedAt, processId, baseAddress + (ulong)keyValuePair.Value));
	}

	private static void CollectChoiceMatches(byte[] bytes, IReadOnlyDictionary<string, string> currentCardNames, Encoding encoding, IDictionary<string, int> matches)
	{
		Span<byte> span = bytes.AsSpan();
		bool flag = false;
		string[] recommendationPanelTitles = RecommendationPanelTitles;
		foreach (string s in recommendationPanelTitles)
		{
			if (span.IndexOf(encoding.GetBytes(s)) >= 0)
			{
				flag = true;
				break;
			}
		}
		(int, int) tuple = (span.LastIndexOf(encoding.GetBytes("选择卡牌")), encoding.GetByteCount("选择卡牌"));
		if (!flag || tuple.Item1 < 0)
		{
			return;
		}
		int num = tuple.Item1 + tuple.Item2;
		int i = num;
		Span<byte> span2 = span.Slice(i, span.Length - i);
		int num2 = span2.IndexOf(encoding.GetBytes("切换内嵌"));
		if (num2 >= 0)
		{
			span2 = span2.Slice(0, num2);
		}
		foreach (KeyValuePair<string, string> currentCardName in currentCardNames)
		{
			if (!string.IsNullOrWhiteSpace(currentCardName.Key) && !string.IsNullOrWhiteSpace(currentCardName.Value))
			{
				int num3 = span2.IndexOf(encoding.GetBytes(currentCardName.Value));
				int num4 = ((num3 < 0) ? (-1) : (num + num3));
				if (num4 >= 0 && !matches.ContainsKey(currentCardName.Key))
				{
					matches[currentCardName.Key] = num4;
				}
			}
		}
	}

	private static IReadOnlyList<(string CardId, int Offset)> CollectDiscardMatches(byte[] bytes, IReadOnlyDictionary<string, string> currentCardNames, Encoding encoding)
	{
		Span<byte> span = bytes.AsSpan();
		bool flag = false;
		string[] recommendationPanelTitles = RecommendationPanelTitles;
		foreach (string s in recommendationPanelTitles)
		{
			if (span.IndexOf(encoding.GetBytes(s)) >= 0)
			{
				flag = true;
				break;
			}
		}
		(int, int) tuple = FindLastMarker(span, DiscardSectionTitles, encoding);
		if (!flag || tuple.Item1 < 0)
		{
			return Array.Empty<(string, int)>();
		}
		int num = tuple.Item1 + tuple.Item2;
		int i = num;
		Span<byte> span2 = span.Slice(i, span.Length - i);
		int num2 = span2.IndexOf(encoding.GetBytes("切换内嵌"));
		if (num2 >= 0)
		{
			span2 = span2.Slice(0, num2);
		}
		List<(string, int)> list = new List<(string, int)>();
		foreach (KeyValuePair<string, string> currentCardName in currentCardNames)
		{
			if (string.IsNullOrWhiteSpace(currentCardName.Key) || string.IsNullOrWhiteSpace(currentCardName.Value))
			{
				continue;
			}
			byte[] bytes2 = encoding.GetBytes(currentCardName.Value);
			int num3;
			for (int j = 0; j <= span2.Length - bytes2.Length; j += num3 + bytes2.Length)
			{
				i = j;
				num3 = span2.Slice(i, span2.Length - i).IndexOf(bytes2);
				if (num3 < 0)
				{
					break;
				}
				int item = num + j + num3;
				list.Add((currentCardName.Key, item));
			}
		}
		return list.OrderBy(((string CardId, int Offset) tuple2) => tuple2.Offset).ToArray();
	}

	private static (int Offset, int Length) FindLastMarker(ReadOnlySpan<byte> bytes, IReadOnlyCollection<string> titles, Encoding encoding)
	{
		int num = -1;
		int item = 0;
		foreach (string title in titles)
		{
			byte[] bytes2 = encoding.GetBytes(title);
			int num2 = bytes.LastIndexOf(bytes2);
			if (num2 > num)
			{
				num = num2;
				item = bytes2.Length;
			}
		}
		return (Offset: num, Length: item);
	}
}
