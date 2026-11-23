using HsAuto.Core.Automation;

namespace HsAuto.Core.Monitoring;

public static class GoldStudioCompletionPolicy
{
	public static bool IsComplete(HearthstoneAccountDetailsSnapshot s)
	{
		if (s.Ready && s.LoggedIn && !s.InGame && s.GoldAvailable && s.Gold >= 0 && s.RewardTracksReady && s.CurrentLevel > 0 && s.DustAvailable && s.TotalDust >= 0 && s.ArenaTicketsAvailable && s.ArenaTickets >= 0 && s.CardPackCount >= 0 && s.UndergroundArenaUnlocked.HasValue && s.StandardRank.Available && s.WildRank.Available && s.BattlegroundsRatingAvailable)
		{
			return s.BattlegroundsRating >= 0;
		}
		return false;
	}

	public static bool IsStable(HearthstoneAccountDetailsSnapshot? previous, HearthstoneAccountDetailsSnapshot current)
	{
		if (previous != null && IsComplete(previous) && IsComplete(current) && previous.Gold == current.Gold && previous.TotalDust == current.TotalDust && previous.ArenaTickets == current.ArenaTickets && previous.CardPackCount == current.CardPackCount && previous.UndergroundArenaUnlocked == current.UndergroundArenaUnlocked && previous.CurrentLevel == current.CurrentLevel && previous.TotalExperience == current.TotalExperience && previous.StandardRank == current.StandardRank && previous.WildRank == current.WildRank)
		{
			return previous.BattlegroundsRating == current.BattlegroundsRating;
		}
		return false;
	}
}
