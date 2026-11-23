using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace HsAuto.Core.Automation;

public static class NeteaseBoxArenaVisibleRecommendationExtractor
{
	private static readonly byte[] RecommendationMarker = Encoding.UTF8.GetBytes("recommend-playstyle-action-card");

	private static readonly Regex CardImagePattern = new Regex("cropcard/(?<cardId>[A-Za-z0-9_]+)\\.png", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

	public static IReadOnlyList<NeteaseBoxArenaRecommendation> Extract(byte[] bytes, int processId, ulong baseAddress, DateTimeOffset capturedAt)
	{
		List<NeteaseBoxArenaRecommendation> list = new List<NeteaseBoxArenaRecommendation>();
		int num = 0;
		while (num <= bytes.Length - RecommendationMarker.Length)
		{
			int num2 = bytes.AsSpan(num).IndexOf(RecommendationMarker);
			if (num2 < 0)
			{
				break;
			}
			int num3 = num + num2;
			int count = Math.Min(2048, bytes.Length - num3);
			string input = Encoding.UTF8.GetString(bytes, num3, count);
			Match match = CardImagePattern.Match(input);
			if (match.Success)
			{
				string value = match.Groups["cardId"].Value;
				list.Add(new NeteaseBoxArenaRecommendation(new _003C_003Ez__ReadOnlySingleElementList<string>(value), Array.Empty<string>(), "", capturedAt, processId, baseAddress + (ulong)num3));
			}
			num = num3 + RecommendationMarker.Length;
		}
		return (from @group in list.GroupBy((NeteaseBoxArenaRecommendation item) => item.ChooseCardIds[0], StringComparer.OrdinalIgnoreCase)
			select @group.OrderByDescending((NeteaseBoxArenaRecommendation item) => item.Address).First()).ToArray();
	}
}
