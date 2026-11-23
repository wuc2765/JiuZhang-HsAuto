using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HsAuto.Core.Automation;

internal static class ArenaAssemblyCompatibility
{
	internal static bool TryBuildRequest(byte[] json, string? error, out byte[] compatible)
	{
		compatible = Array.Empty<byte>();
		if (error == null || !error.Contains("Invalid `others` entities num 6 > 5", StringComparison.Ordinal))
		{
			return false;
		}
		JsonObject jsonObject = JsonNode.Parse(json)?.AsObject();
		JsonNode jsonNode = jsonObject?["data"]?["turns"]?[0]?["processes"]?[0]?["state"];
		JsonNode jsonNode2 = jsonNode?["choices"];
		if (jsonNode2?["choice_type"]?.GetValue<string>() != "GENERAL" || !(jsonNode2["entities"] is JsonArray { Count: 4 } jsonArray) || !(jsonNode?["entities"]?["others"] is JsonArray { Count: 6 } jsonArray2))
		{
			return false;
		}
		HashSet<int> hashSet = jsonArray.Select((JsonNode jsonNode6) => jsonNode6.GetValue<int>()).ToHashSet();
		if (hashSet.Count != 4 || jsonArray2.Select((JsonNode e) => Number(e, "ENTITY_ID")).Distinct().Count() != 6)
		{
			return false;
		}
		int sourceId = Number(jsonNode2, "source_entity_id");
		JsonNode jsonNode3 = jsonArray2.SingleOrDefault((JsonNode e) => Number(e, "ENTITY_ID") == sourceId);
		int targetId = Number(jsonNode3, "ASSEMBLE_TARGET");
		JsonNode jsonNode4 = jsonArray2.SingleOrDefault((JsonNode e) => Number(e, "ENTITY_ID") == targetId);
		bool flag = jsonNode3 == null || jsonNode4 == null || sourceId <= 0 || targetId <= 0;
		if (!flag)
		{
			int num = Number(jsonNode3, "CONTROLLER");
			bool flag2 = (uint)(num - 1) <= 1u;
			flag = !flag2;
		}
		if (flag || jsonNode3["CARDTYPE"]?.GetValue<string>() != "SPELL" || jsonNode3["ZONE"]?.GetValue<string>() != "PLAY" || jsonNode4["CARDTYPE"]?.GetValue<string>() != "MINION" || jsonNode4["ZONE"]?.GetValue<string>() != "SETASIDE" || Number(jsonNode4, "CRAFTABLE_OUTPUT_POWER") != 1 || Number(jsonNode4, "CREATOR") != sourceId || Number(jsonNode3, "CONTROLLER") != Number(jsonNode4, "CONTROLLER") || hashSet.Contains(sourceId) || hashSet.Contains(targetId))
		{
			return false;
		}
		foreach (int id in hashSet)
		{
			JsonNode jsonNode5 = jsonArray2.SingleOrDefault((JsonNode e) => Number(e, "ENTITY_ID") == id);
			if (jsonNode5 == null || Number(jsonNode5, "CRAFTABLE_OUTPUT_POWER") != 1 || Number(jsonNode5, "CREATOR") != sourceId || Number(jsonNode5, "CONTROLLER") != Number(jsonNode3, "CONTROLLER") || (Number(jsonNode5, "CRAFTABLE_FIRST_HALF_DBID") != 1 && Number(jsonNode5, "CRAFTABLE_SECOND_HALF_DBID") != 1))
			{
				return false;
			}
		}
		jsonArray2.Remove(jsonNode3);
		compatible = JsonSerializer.SerializeToUtf8Bytes(jsonObject);
		return true;
	}

	private static int Number(JsonNode? node, string key)
	{
		if (!(node?[key] is JsonValue jsonValue) || !jsonValue.TryGetValue<int>(out var value))
		{
			return 0;
		}
		return value;
	}
}
