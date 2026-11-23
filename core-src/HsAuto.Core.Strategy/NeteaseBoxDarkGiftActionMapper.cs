using System;
using System.Collections.Generic;
using System.Text.Json;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

internal static class NeteaseBoxDarkGiftActionMapper
{
	internal const string CardId = "BG36_Button_DarkGift";

	public static bool IsDarkGiftRecommendation(NeteaseBoxRecommendedAction action)
	{
		string text = action.ActionName.Trim();
		if (!text.Equals("dark_gift", StringComparison.OrdinalIgnoreCase) && !text.Equals("buy_dark_gift", StringComparison.OrdinalIgnoreCase) && !ContainsDarkGiftIdentity(action.Card) && !ContainsDarkGiftIdentity(action.Target) && !ContainsDarkGiftIdentity(action.HyphenTarget) && !ContainsDarkGiftIdentity(action.TargetHero) && !ContainsDarkGiftIdentity(action.OppTarget) && !ContainsDarkGiftIdentity(action.HyphenOppTarget))
		{
			return ContainsDarkGiftIdentity(action.OppTargetHero);
		}
		return true;
	}

	public static bool TryBuildRecommendedAction(BattlegroundsGameState state, IReadOnlyDictionary<string, string> recommendationParameters, string reason, out BotAction action, out string error)
	{
		if (!CanUseCurrentControl(state))
		{
			action = new BotAction
			{
				Type = BotActionType.Wait,
				Reason = reason
			};
			error = "盒子已推荐黑暗发现，但当前原生按钮或金币尚未就绪";
			return false;
		}
		Dictionary<string, string> parameters = new Dictionary<string, string>(recommendationParameters, StringComparer.OrdinalIgnoreCase)
		{
			["hsauto.nativeBattlegroundsAction"] = "dark_gift",
			["unity.cardId"] = "BG36_Button_DarkGift"
		};
		CopyStateTag(state, parameters, "unity.darkGiftPath", "unity.path");
		CopyStateTag(state, parameters, "unity.darkGiftInstanceId", "unity.instanceId");
		CopyStateTag(state, parameters, "unity.darkGiftZonePos", "unity.zonePos");
		state.Tags.TryGetValue("unity.darkGiftEntityId", out string value);
		action = new BotAction
		{
			Type = BotActionType.BuyDarkGift,
			SourceEntityId = value,
			Confidence = 1.0,
			Parameters = parameters,
			Reason = reason
		};
		error = "";
		return true;
	}

	private static bool CanUseCurrentControl(BattlegroundsGameState state)
	{
		if (!state.Tags.TryGetValue("unity.darkGiftEntityId", out string value) || string.IsNullOrWhiteSpace(value))
		{
			return false;
		}
		if (HasNativeOptionSnapshot(state))
		{
			return ReadStateBool(state, "unity.darkGiftOptionAvailable");
		}
		if (state.CanBuyDarkGift && state.DarkGiftCost > 0)
		{
			return state.Gold >= state.DarkGiftCost;
		}
		return false;
	}

	private static bool HasNativeOptionSnapshot(BattlegroundsGameState state)
	{
		return ReadStateBool(state, "unity.nativeOptionSnapshotAvailable");
	}

	private static bool ReadStateBool(BattlegroundsGameState state, string key)
	{
		string value;
		bool result = default;
		return (state.Tags.TryGetValue(key, out value) && bool.TryParse(value, out result)) & result;
	}

	private static bool ContainsDarkGiftIdentity(JsonElement element)
	{
		JsonValueKind valueKind = element.ValueKind;
		if (valueKind != JsonValueKind.Undefined && valueKind != JsonValueKind.Null)
		{
			return element.GetRawText().Contains("BG36_Button_DarkGift", StringComparison.OrdinalIgnoreCase);
		}
		return false;
	}

	private static void CopyStateTag(BattlegroundsGameState state, IDictionary<string, string> parameters, string sourceKey, string targetKey)
	{
		if (state.Tags.TryGetValue(sourceKey, out string value) && !string.IsNullOrWhiteSpace(value))
		{
			parameters[targetKey] = value;
		}
	}
}
