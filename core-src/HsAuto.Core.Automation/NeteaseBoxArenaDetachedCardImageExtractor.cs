using System;
using System.Collections.Generic;
using System.Text;

namespace HsAuto.Core.Automation;

public static class NeteaseBoxArenaDetachedCardImageExtractor
{
	public static IReadOnlyList<NeteaseBoxArenaRecommendation> Extract(byte[] bytes, IReadOnlySet<string> currentCardIds, int processId, ulong baseAddress, DateTimeOffset capturedAt)
	{
		if (bytes.Length == 0 || currentCardIds.Count == 0)
		{
			return Array.Empty<NeteaseBoxArenaRecommendation>();
		}
		List<NeteaseBoxArenaRecommendation> list = new List<NeteaseBoxArenaRecommendation>();
		foreach (string currentCardId in currentCardIds)
		{
			if (!string.IsNullOrWhiteSpace(currentCardId))
			{
				int num = FindImageOffset(bytes, currentCardId);
				if (num >= 0)
				{
					list.Add(new NeteaseBoxArenaRecommendation(new _003C_003Ez__ReadOnlySingleElementList<string>(currentCardId), Array.Empty<string>(), "", capturedAt, processId, baseAddress + (ulong)num));
				}
			}
		}
		return list;
	}

	private static int FindImageOffset(byte[] bytes, string cardId)
	{
		string[] array = new string[2] { "cropcard/", "cropcard\\/" };
		for (int i = 0; i < array.Length; i++)
		{
			string s = array[i] + cardId + ".png";
			int num = bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(s));
			if (num >= 0)
			{
				return num;
			}
			num = bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(s));
			if (num >= 0)
			{
				return num;
			}
		}
		return -1;
	}
}
