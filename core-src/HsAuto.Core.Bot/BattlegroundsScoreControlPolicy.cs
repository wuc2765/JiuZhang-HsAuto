using System;
using HsAuto.Core.Models;

namespace HsAuto.Core.Bot;

public static class BattlegroundsScoreControlPolicy
{
	public const int RatingProtectionInterval = 500;

	public static int GetProtectedTarget(int configuredTarget, int currentRating)
	{
		int num = Math.Clamp(configuredTarget, 0, 50000);
		if (currentRating < 0)
		{
			return num;
		}
		int val = currentRating / 500 * 500;
		return Math.Max(num, val);
	}

	public static bool ShouldConcede(bool enabled, int configuredTarget, BattlegroundsGameState state, out int effectiveTarget)
	{
		ArgumentNullException.ThrowIfNull(state, "state");
		effectiveTarget = GetProtectedTarget(configuredTarget, state.BattlegroundsRating);
		if (enabled && state.BattlegroundsRating > effectiveTarget && state.BothHeroesVisible && !string.IsNullOrWhiteSpace(state.HeroCardId) && state.Phase == BattlegroundsPhase.Recruit && state.Gold > 0)
		{
			return state.Shop.Count > 0;
		}
		return false;
	}
}
