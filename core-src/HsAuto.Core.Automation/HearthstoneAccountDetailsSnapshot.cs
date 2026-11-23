using System;
using System.Collections.Generic;

namespace HsAuto.Core.Automation;

public sealed record HearthstoneAccountDetailsSnapshot(bool Ready, bool LoggedIn, bool RewardTracksReady, bool GoldAvailable, bool InGame, string Error, long ElapsedMilliseconds, int TrackId, string TrackName, int Season, int CurrentLevel, long CurrentLevelExperience, long NextLevelExperience, long TotalExperience, long MaximumExperience, int LevelSoftCap, int LevelHardCap, long Gold, bool QuestsReady, IReadOnlyList<HearthstoneAccountQuestSnapshot> Quests)
{
	public DateOnly? TrackEndDate { get; set; }

	public string GoldError { get; set; } = "";

	public string BattleTag { get; set; } = "";

	public bool DustAvailable { get; set; }

	public long SpendableDust { get; set; }

	public long MassDisenchantDust { get; set; }

	public long TotalDust { get; set; }

	public bool RankedPlayAvailable { get; set; }

	public HearthstoneConstructedRankSnapshot StandardRank { get; set; } = HearthstoneConstructedRankSnapshot.Unavailable("Standard");

	public HearthstoneConstructedRankSnapshot WildRank { get; set; } = HearthstoneConstructedRankSnapshot.Unavailable("Wild");

	public bool ArenaTicketsAvailable { get; set; }

	public long ArenaTickets { get; set; }

	public long? CardPackCount { get; set; }

	public bool? UndergroundArenaUnlocked { get; set; }

	public bool BattlegroundsRatingAvailable { get; set; }

	public int BattlegroundsRating { get; set; }

	public static HearthstoneAccountDetailsSnapshot Unavailable(string error)
	{
		return new HearthstoneAccountDetailsSnapshot(Ready: false, LoggedIn: false, RewardTracksReady: false, GoldAvailable: false, InGame: false, error, 0L, 0, "", 0, 0, 0L, 0L, 0L, 0L, 0, 0, 0L, QuestsReady: false, Array.Empty<HearthstoneAccountQuestSnapshot>());
	}
}
