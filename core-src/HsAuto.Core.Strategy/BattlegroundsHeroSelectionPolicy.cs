using System;
using System.Collections.Generic;
using System.Linq;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

internal static class BattlegroundsHeroSelectionPolicy
{
	private static readonly string[] BuiltInExcluded = new string[2] { "BG31_HERO_801", "BG31_HERO_811" };

	private static readonly string[] StrongAiExcluded = new string[4] { "BG31_HERO_801", "BG31_HERO_811", "TB_BaconShop_HERO_72", "BG23_HERO_303" };

	public static IReadOnlyList<BattlegroundsEntity> Candidates(BattlegroundsGameState state, bool strongAi)
	{
		IReadOnlyList<BattlegroundsEntity> discoverOptions = state.DiscoverOptions;
		if (!IsOpeningHeroChoice(state))
		{
			return discoverOptions;
		}
		string[] exclusions = (strongAi ? StrongAiExcluded : BuiltInExcluded);
		BattlegroundsEntity[] array = discoverOptions.Where((BattlegroundsEntity entity) => !exclusions.Any((string cardId) => entity.CardId.Equals(cardId, StringComparison.OrdinalIgnoreCase) || entity.CardId.StartsWith(cardId + "_SKIN", StringComparison.OrdinalIgnoreCase))).ToArray();
		if (array.Length == 0)
		{
			return discoverOptions;
		}
		return array;
	}

	public static bool IsOpeningHeroChoice(BattlegroundsGameState state)
	{
		if (state.Turn <= 1 && state.Phase == BattlegroundsPhase.Discover && state.DiscoverOptions.Count > 0)
		{
			return state.DiscoverOptions.All((BattlegroundsEntity entity) => entity.Zone == BattlegroundsZone.Discover && entity.CardId.Contains("HERO", StringComparison.OrdinalIgnoreCase) && !entity.Tags.ContainsKey("unity.choiceKind") && !entity.CardId.StartsWith("BG31_HERO_811t", StringComparison.OrdinalIgnoreCase));
		}
		return false;
	}
}
