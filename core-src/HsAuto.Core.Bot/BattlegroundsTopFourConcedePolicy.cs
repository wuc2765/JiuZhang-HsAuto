using HsAuto.Core.Models;

namespace HsAuto.Core.Bot;

public static class BattlegroundsTopFourConcedePolicy
{
	public static bool ShouldConcede(bool enabled, bool exceededThirtyMinutes, bool alreadyIssued, BattlegroundsGameState state)
	{
		if ((enabled & exceededThirtyMinutes) && !alreadyIssued && state.Phase == BattlegroundsPhase.Recruit && state.Turn > 1)
		{
			int livingPlayerCount = state.LivingPlayerCount;
			if (livingPlayerCount >= 1 && livingPlayerCount <= 4)
			{
				return state.FriendlyHeroEntityId > 0;
			}
		}
		return false;
	}
}
