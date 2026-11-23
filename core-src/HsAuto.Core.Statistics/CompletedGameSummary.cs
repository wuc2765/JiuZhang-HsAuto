using System;
using HsAuto.Core.Configuration;

namespace HsAuto.Core.Statistics;

public sealed record CompletedGameSummary
{
	public MatchHistoryMode Mode { get; set; }

	public string MatchKey { get; set; } = "";

	public DateTimeOffset StartedAt { get; set; }

	public DateTimeOffset CompletedAt { get; set; } = DateTimeOffset.Now;

	public long? ExperienceGained { get; set; }

	public double? PlayedSeconds { get; set; }

	public string ArenaRunId { get; set; } = "";

	public MatchHistoryOutcome Outcome { get; set; }

	public string LocalClass { get; set; } = "";

	public string OpponentClass { get; set; } = "";

	public string DeckName { get; set; } = "";

	public string HeroCardId { get; set; } = "";

	public string HeroName { get; set; } = "";

	public int Placement { get; set; }

	public int RatingBefore { get; set; } = -1;

	public int RatingAfter { get; set; } = -1;

	public bool RatingAuthoritative { get; set; }

	public ArenaVariant ArenaVariant { get; set; }

	public int ArenaWins { get; set; } = -1;

	public int ArenaLosses { get; set; } = -1;
}
