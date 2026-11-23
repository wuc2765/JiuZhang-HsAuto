using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace HsAuto.Core.Automation.Native;

internal static class Ai3PayloadParity
{
	public static IReadOnlyList<Ai3ParityDifference> Requests(JsonElement box, JsonElement native)
	{
		List<Ai3ParityDifference> list = new List<Ai3ParityDifference>();
		Compare(box, native, "$", list, ignoreRootUuid: true);
		return list;
	}

	public static IReadOnlyList<Ai3ParityDifference> Recommendations(JsonElement box, JsonElement native)
	{
		List<Ai3ParityDifference> list = new List<Ai3ParityDifference>();
		if (!TryReadRecommendation(box, out var recommendation))
		{
			list.Add(new Ai3ParityDifference("$.box.response", "successful response with rec array", "invalid or missing recommendation"));
		}
		if (!TryReadRecommendation(native, out var recommendation2))
		{
			list.Add(new Ai3ParityDifference("$.native.response", "successful response with rec array", "invalid or missing recommendation"));
		}
		if (list.Count == 0)
		{
			Compare(recommendation, recommendation2, "$.result.rec", list, ignoreRootUuid: false);
		}
		return list;
	}

	private static bool TryReadRecommendation(JsonElement response, out JsonElement recommendation)
	{
		recommendation = default;
		if (response.ValueKind == JsonValueKind.Object && response.TryGetProperty("ret", out var value) && value.TryGetInt32(out var value2) && value2 == 0 && response.TryGetProperty("result", out var value3) && value3.ValueKind == JsonValueKind.Object && value3.TryGetProperty("status", out var value4) && value4.TryGetInt32(out var value5) && value5 == 200 && value3.TryGetProperty("rec", out recommendation))
		{
			return recommendation.ValueKind == JsonValueKind.Array;
		}
		return false;
	}

	private static void Compare(JsonElement expected, JsonElement actual, string path, List<Ai3ParityDifference> differences, bool ignoreRootUuid)
	{
		if (differences.Count >= 1000)
		{
			return;
		}
		if (expected.ValueKind != actual.ValueKind)
		{
			Difference();
			return;
		}
		switch (expected.ValueKind)
		{
		case JsonValueKind.Object:
		{
			Dictionary<string, JsonElement> dictionary = UniqueProperties(expected);
			Dictionary<string, JsonElement> dictionary2 = UniqueProperties(actual);
			{
				foreach (string item in dictionary.Keys.Union(dictionary2.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
				{
					if (!ignoreRootUuid || !(path == "$") || !(item == "uuid"))
					{
						bool flag = dictionary.TryGetValue(item, out var value);
						bool flag2 = dictionary2.TryGetValue(item, out var value2);
						string path2 = path + "." + item;
						if (!flag || !flag2)
						{
							differences.Add(new Ai3ParityDifference(path2, flag ? value.GetRawText() : "<missing>", flag2 ? value2.GetRawText() : "<missing>"));
						}
						else
						{
							Compare(value, value2, path2, differences, ignoreRootUuid);
						}
					}
				}
				break;
			}
		}
		case JsonValueKind.Array:
		{
			int arrayLength = expected.GetArrayLength();
			int arrayLength2 = actual.GetArrayLength();
			if (arrayLength != arrayLength2)
			{
				differences.Add(new Ai3ParityDifference(path + ".length", arrayLength.ToString(), arrayLength2.ToString()));
			}
			for (int i = 0; i < Math.Min(arrayLength, arrayLength2); i++)
			{
				Compare(expected[i], actual[i], $"{path}[{i}]", differences, ignoreRootUuid);
			}
			break;
		}
		case JsonValueKind.Number:
		{
			if (expected.TryGetDecimal(out var value3) && actual.TryGetDecimal(out var value4))
			{
				if (value3 != value4)
				{
					Difference();
				}
			}
			else if (expected.GetRawText() != actual.GetRawText())
			{
				Difference();
			}
			break;
		}
		case JsonValueKind.String:
			if (!string.Equals(expected.GetString(), actual.GetString(), StringComparison.Ordinal))
			{
				Difference();
			}
			break;
		default:
			Difference();
			break;
		case JsonValueKind.True:
		case JsonValueKind.False:
		case JsonValueKind.Null:
			break;
		}
		void Difference()
		{
			differences.Add(new Ai3ParityDifference(path, expected.GetRawText(), actual.GetRawText()));
		}
	}

	private static Dictionary<string, JsonElement> UniqueProperties(JsonElement element)
	{
		Dictionary<string, JsonElement> dictionary = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
		foreach (JsonProperty item in element.EnumerateObject())
		{
			if (!dictionary.TryAdd(item.Name, item.Value))
			{
				throw new InvalidDataException("Duplicate JSON property cannot be accepted: " + item.Name);
			}
		}
		return dictionary;
	}
}
