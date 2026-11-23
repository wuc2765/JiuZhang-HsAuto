using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HsAuto.Core.Automation;

public static class NeteaseBoxBattlegroundsMemoryExtractor
{
	private static readonly byte[] Utf8Marker = Encoding.UTF8.GetBytes("rearrange request result");

	private static readonly byte[] Utf16Marker = Encoding.Unicode.GetBytes("rearrange request result");

	private static readonly Regex PrefixPattern = new Regex("rearrange request result,\\s*turnNum:(?<turn>\\d+),\\s*optionId:(?<option>-?\\d+),\\s*result:", RegexOptions.Compiled | RegexOptions.CultureInvariant);

	public static IReadOnlyList<NeteaseBoxBattlegroundsRearrangeObservation> ExtractRearrangements(byte[] bytes, int processId, ulong baseAddress)
	{
		List<NeteaseBoxBattlegroundsRearrangeObservation> list = new List<NeteaseBoxBattlegroundsRearrangeObservation>();
		if (bytes.AsSpan().IndexOf(Utf8Marker) >= 0)
		{
			ExtractText(Encoding.UTF8.GetString(bytes), processId, baseAddress, 1, list);
		}
		if (bytes.AsSpan().IndexOf(Utf16Marker) >= 0)
		{
			ExtractText(Encoding.Unicode.GetString(bytes), processId, baseAddress, 2, list);
		}
		return (from item in list
			group item by $"{item.TurnNum}|{item.OptionId}|{string.Join(',', item.EntityOrder)}" into @group
			select @group.First()).ToArray();
	}

	private static void ExtractText(string text, int processId, ulong baseAddress, int byteWidth, ICollection<NeteaseBoxBattlegroundsRearrangeObservation> output)
	{
		foreach (Match item in PrefixPattern.Matches(text))
		{
			int num = text.IndexOf('{', item.Index + item.Length);
			if (num < 0 || !TryReadBalancedJson(text, num, out string json))
			{
				continue;
			}
			try
			{
				using JsonDocument jsonDocument = JsonDocument.Parse(json);
				if (!jsonDocument.RootElement.TryGetProperty("result", out var value) || !value.TryGetProperty("recommand", out var value2) || value2.ValueKind != JsonValueKind.Array)
				{
					continue;
				}
				JsonElement jsonElement = value2.EnumerateArray().FirstOrDefault();
				if (jsonElement.ValueKind == JsonValueKind.Array)
				{
					int[] array = (from node in jsonElement.EnumerateArray()
						where node.ValueKind == JsonValueKind.Number && node.TryGetInt32(out var _)
						select node.GetInt32() into value3
						where value3 > 0
						select value3).ToArray();
					if (array.Length != 0)
					{
						output.Add(new NeteaseBoxBattlegroundsRearrangeObservation(int.Parse(item.Groups["turn"].Value, CultureInfo.InvariantCulture), int.Parse(item.Groups["option"].Value, CultureInfo.InvariantCulture), array, DateTimeOffset.MinValue, processId, baseAddress + (ulong)(item.Index * byteWidth)));
					}
				}
			}
			catch (JsonException)
			{
			}
		}
	}

	private static bool TryReadBalancedJson(string text, int start, out string json)
	{
		json = "";
		int num = 0;
		bool flag = false;
		bool flag2 = false;
		for (int i = start; i < text.Length; i++)
		{
			char c = text[i];
			if (flag)
			{
				if (flag2)
				{
					flag2 = false;
					continue;
				}
				switch (c)
				{
				case '\\':
					flag2 = true;
					break;
				case '"':
					flag = false;
					break;
				}
				continue;
			}
			switch (c)
			{
			case '"':
				flag = true;
				break;
			case '{':
				num++;
				break;
			case '}':
				if (--num == 0)
				{
					json = text.Substring(start, i + 1 - start);
					return true;
				}
				break;
			}
		}
		return false;
	}
}
