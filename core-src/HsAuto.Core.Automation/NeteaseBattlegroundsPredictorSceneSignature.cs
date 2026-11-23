using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using HsAuto.Core.Models;

namespace HsAuto.Core.Automation;

internal static class NeteaseBattlegroundsPredictorSceneSignature
{
	public static string Build(string endpointPath, string requestJson)
	{
		if (!endpointPath.EndsWith("zq_substep", StringComparison.Ordinal))
		{
			return "";
		}
		try
		{
			using JsonDocument jsonDocument = JsonDocument.Parse(requestJson);
			if (!jsonDocument.RootElement.TryGetProperty("turns", out var value) || value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0)
			{
				return "";
			}
			JsonElement jsonElement = value[value.GetArrayLength() - 1];
			JsonElement property = jsonElement.GetProperty("turn");
			JsonElement property2 = jsonElement.GetProperty("actions");
			if (property2.ValueKind != JsonValueKind.Array || property2.GetArrayLength() == 0)
			{
				return "";
			}
			JsonElement jsonElement2 = property2[property2.GetArrayLength() - 1];
			JsonElement property3 = jsonElement2.GetProperty("state");
			JsonElement value2;
			JsonElement value3;
			return Join(ReadInt(property, "TURN", ReadInt(property, "TURN_NUM", 0)), ReadInt(property3, "RESOURCE", ReadInt(property3, "RESOURCES", -1)), ReadInt(property3, "PLAYER_TECH_LEVEL", -1), JoinPositioned(property3, "MINIONS_LINEUP"), JoinCombinedPositioned(property3, "MINIONS_IN_HAND", "SPECIAL_CARDS_IN_HAND"), JoinCombinedPositioned(property3, "MINIONS_OF_BACONSHOP", "SPECIAL_CARDS_OF_BACONSHOP"), (jsonElement2.TryGetProperty("choices", out value2) && value2.ValueKind == JsonValueKind.Object && value2.TryGetProperty("entities", out value3) && value3.ValueKind == JsonValueKind.Array) ? JoinPositioned(value3) : "");
		}
		catch (Exception ex) when ((ex is JsonException || ex is InvalidOperationException) ? true : false)
		{
			return "";
		}
	}

	public static string Build(BattlegroundsGameState state, int expectedTurn)
	{
		return Join(expectedTurn, state.Gold, state.TavernTier, JoinStateEntities(state.Board), JoinStateEntities(state.Hand), JoinStateEntities(state.Shop), JoinStateEntities(state.DiscoverOptions));
	}

	private static string Join(int turn, int gold, int tier, string board, string hand, string shop, string choices)
	{
		return string.Join('|', turn, gold, tier, board, hand, shop, choices);
	}

	private static string JoinCombinedPositioned(JsonElement parent, string first, string second)
	{
		List<(int, int)> list = new List<(int, int)>();
		AddPositioned(parent, first, list);
		AddPositioned(parent, second, list);
		return JoinPositioned(list);
	}

	private static string JoinPositioned(JsonElement parent, string property)
	{
		if (!parent.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Array)
		{
			return "";
		}
		return JoinPositioned(value);
	}

	private static string JoinPositioned(JsonElement entities)
	{
		List<(int, int)> list = new List<(int, int)>();
		foreach (JsonElement item in entities.EnumerateArray())
		{
			int num = ReadEntityId(item);
			if (num > 0)
			{
				list.Add((ReadInt(item, "ZONE_POSITION", int.MaxValue), num));
			}
		}
		return JoinPositioned(list);
	}

	private static void AddPositioned(JsonElement parent, string property, ICollection<(int Position, int Id)> output)
	{
		if (!parent.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Array)
		{
			return;
		}
		foreach (JsonElement item in value.EnumerateArray())
		{
			int num = ReadEntityId(item);
			if (num > 0)
			{
				output.Add((ReadInt(item, "ZONE_POSITION", int.MaxValue), num));
			}
		}
	}

	private static string JoinStateEntities(IReadOnlyList<BattlegroundsEntity> entities)
	{
		return JoinPositioned(entities.Select((BattlegroundsEntity entity, int index) => (position: (entity.Tags.TryGetValue("unity.zonePos", out string value) && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) && result > 0) ? result : (index + 1), ReadEntityId(entity.EntityId))));
	}

	private static string JoinPositioned(IEnumerable<(int Position, int Id)> entities)
	{
		return string.Join(',', from entity in entities
			where entity.Id > 0
			orderby entity.Position, entity.Id
			select $"{entity.Position}:{entity.Id}");
	}

	private static int ReadInt(JsonElement parent, string property, int fallback)
	{
		if (!parent.TryGetProperty(property, out var value))
		{
			return fallback;
		}
		if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var value2))
		{
			return value2;
		}
		if (value.ValueKind != JsonValueKind.String || !int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value2))
		{
			return fallback;
		}
		return value2;
	}

	private static int ReadEntityId(JsonElement value)
	{
		if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var value2))
		{
			return value2;
		}
		if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value2))
		{
			return value2;
		}
		if (value.ValueKind == JsonValueKind.Object)
		{
			string[] array = new string[3] { "ENTITY_ID", "entity_id", "id" };
			foreach (string propertyName in array)
			{
				if (value.TryGetProperty(propertyName, out var value3))
				{
					return ReadEntityId(value3);
				}
			}
		}
		return 0;
	}

	private static int ReadEntityId(string? value)
	{
		if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
		{
			return 0;
		}
		return result;
	}
}
