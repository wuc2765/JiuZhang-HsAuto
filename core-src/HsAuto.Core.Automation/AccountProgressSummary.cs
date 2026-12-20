using System;
using System.Collections.Generic;

namespace HsAuto.Core.Automation;

public sealed record AccountProgressSummary(string AccountId, int TrackId, string TrackName, int Season, int CurrentLevel, long CurrentLevelExperience, long NextLevelExperience, long TotalExperience, long MaximumExperience, int LevelSoftCap, int LevelHardCap, long Gold, DateOnly ActiveDate, long TodayExperienceGained, long TodayGoldGained, DateOnly? YesterdayDate, long? YesterdayExperienceGained, DateTimeOffset LastOnlineAt, long TodayRuntimeSeconds, long TotalRuntimeSeconds, long LastSessionRuntimeSeconds, double AverageDailyRuntimeSeconds, double AverageDailyExperience, int TrackedDayCount, IReadOnlyList<AccountQuestProgress> Quests, DateTimeOffset QuestsLastUpdatedAt)
{
	public string BattleTag { get; set; } = "";

	public int ExperienceTrackedDayCount { get; set; }

	public DateOnly? ExperienceAverageStartDate { get; set; }

	public long ExperienceAverageStartDayBaseline { get; set; }

	public bool DustAvailable { get; set; }

	public DateOnly? TrackEndDate { get; set; }

	public long SpendableDust { get; set; }

	public long MassDisenchantDust { get; set; }

	public long TotalDust { get; set; }

	public bool ArenaTicketsAvailable { get; set; }

	public long ArenaTickets { get; set; }

	public long? CardPackCount { get; set; }

	public ExpansionCollectionProgress? ExpansionCollection { get; set; }

	public bool? UndergroundArenaUnlocked { get; set; }

	public HearthstoneConstructedRankSnapshot StandardRank { get; set; } = HearthstoneConstructedRankSnapshot.Unavailable("Standard");

	public HearthstoneConstructedRankSnapshot WildRank { get; set; } = HearthstoneConstructedRankSnapshot.Unavailable("Wild");

	public bool BattlegroundsRatingAvailable { get; set; }

	public int BattlegroundsRating { get; set; }
}
