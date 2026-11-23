using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace HsAuto.Core.Automation;

public static class NeteaseBoxArenaMemoryExtractor
{
	private static readonly byte[] ResponseMarker = Encoding.UTF8.GetBytes("onPickActionResponse RC4DecryptString:");

	public static IReadOnlyList<NeteaseBoxArenaRecommendation> Extract(byte[] bytes, int processId, ulong baseAddress, DateTimeOffset capturedAt)
	{
		List<NeteaseBoxArenaRecommendation> list = new List<NeteaseBoxArenaRecommendation>();
		int num = 0;
		while (num <= bytes.Length - ResponseMarker.Length)
		{
			int num2 = bytes.AsSpan(num).IndexOf(ResponseMarker);
			if (num2 < 0)
			{
				break;
			}
			int num3 = num + num2;
			int i;
			for (i = num3 + ResponseMarker.Length; i < bytes.Length && bytes[i] != 123; i++)
			{
			}
			if (i < bytes.Length && TryReadJsonObject(bytes, i, out var length) && TryParse(Encoding.UTF8.GetString(bytes, i, length), capturedAt, processId, baseAddress + (ulong)num3, out NeteaseBoxArenaRecommendation recommendation))
			{
				list.Add(recommendation);
			}
			num = num3 + ResponseMarker.Length;
		}
		ExtractUnmarkedResponses(bytes, processId, baseAddress, capturedAt, list);
		return (from @group in list.GroupBy((NeteaseBoxArenaRecommendation item) => string.Join(',', item.ChooseCardIds) + "|" + string.Join(',', item.DiscardCardIds) + "|" + item.DiscardType, StringComparer.Ordinal)
			select @group.OrderByDescending((NeteaseBoxArenaRecommendation item) => item.Address).First()).ToArray();
	}

	private static void ExtractUnmarkedResponses(byte[] bytes, int processId, ulong baseAddress, DateTimeOffset capturedAt, ICollection<NeteaseBoxArenaRecommendation> output)
	{
		byte[][] array = new byte[2][]
		{
			Encoding.UTF8.GetBytes("\"discard_recs\""),
			Encoding.UTF8.GetBytes("\"choose_recs\"")
		};
		foreach (byte[] array2 in array)
		{
			int num = 0;
			while (num <= bytes.Length - array2.Length)
			{
				int num2 = bytes.AsSpan(num).IndexOf(array2);
				if (num2 < 0)
				{
					break;
				}
				int num3 = num + num2;
				int num4 = Math.Max(0, num3 - 65536);
				for (int num5 = num3; num5 >= num4; num5--)
				{
					if (bytes[num5] == 123 && TryReadJsonObject(bytes, num5, out var length) && TryParse(Encoding.UTF8.GetString(bytes, num5, length), capturedAt, processId, baseAddress + (ulong)num5, out NeteaseBoxArenaRecommendation recommendation))
					{
						output.Add(recommendation);
						break;
					}
				}
				num = num3 + array2.Length;
			}
		}
	}

	public static bool TryParse(string json, DateTimeOffset capturedAt, int processId, ulong address, out NeteaseBoxArenaRecommendation recommendation)
	{
		recommendation = null;
		try
		{
			using JsonDocument jsonDocument = JsonDocument.Parse(json);
			JsonElement rootElement = jsonDocument.RootElement;
			JsonElement rec;
			if (rootElement.TryGetProperty("status", out var value) && value.ValueKind == JsonValueKind.True && rootElement.TryGetProperty("result", out var value2) && value2.TryGetProperty("rec", out var value3) && value3.ValueKind == JsonValueKind.Object)
			{
				rec = value3;
			}
			else
			{
				if (rootElement.ValueKind != JsonValueKind.Object || (!rootElement.TryGetProperty("discard_recs", out var value4) && !rootElement.TryGetProperty("choose_recs", out value4)))
				{
					return false;
				}
				rec = rootElement;
			}
			IReadOnlyList<string> readOnlyList = ReadFirstCardIds(rec, "choose_recs", out string _);
			IReadOnlyList<string> readOnlyList2 = ReadFirstCardIds(rec, "discard_recs", out string type2);
			if (readOnlyList.Count == 0 && readOnlyList2.Count == 0)
			{
				return false;
			}
			recommendation = new NeteaseBoxArenaRecommendation(readOnlyList, readOnlyList2, type2, capturedAt, processId, address);
			return true;
		}
		catch (JsonException)
		{
			return false;
		}
	}

	private static IReadOnlyList<string> ReadFirstCardIds(JsonElement rec, string propertyName, out string type)
	{
		type = "";
		if (!rec.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.Array)
		{
			return Array.Empty<string>();
		}
		foreach (JsonElement item in value.EnumerateArray())
		{
			if (item.ValueKind != JsonValueKind.Object)
			{
				continue;
			}
			if (item.TryGetProperty("type", out var value2) && value2.ValueKind == JsonValueKind.String)
			{
				type = value2.GetString() ?? "";
			}
			if (item.TryGetProperty("card_ids", out var value3) && value3.ValueKind == JsonValueKind.Array)
			{
				string[] array = (from jsonElement in value3.EnumerateArray()
					where jsonElement.ValueKind == JsonValueKind.String
					select jsonElement.GetString() ?? "" into value4
					where !string.IsNullOrWhiteSpace(value4)
					select value4).ToArray();
				if (array.Length != 0)
				{
					return array;
				}
			}
		}
		return Array.Empty<string>();
	}

	private static bool TryReadJsonObject(byte[] bytes, int start, out int length)
	{
		length = 0;
		int num = 0;
		bool flag = false;
		bool flag2 = false;
		for (int i = start; i < bytes.Length; i++)
		{
			byte b = bytes[i];
			if (flag)
			{
				if (flag2)
				{
					flag2 = false;
					continue;
				}
				switch (b)
				{
				case 92:
					flag2 = true;
					break;
				case 34:
					flag = false;
					break;
				}
				continue;
			}
			switch (b)
			{
			case 34:
				flag = true;
				break;
			case 123:
				num++;
				break;
			case 125:
				num--;
				if (num == 0)
				{
					length = i - start + 1;
					return true;
				}
				break;
			}
		}
		return false;
	}
}
