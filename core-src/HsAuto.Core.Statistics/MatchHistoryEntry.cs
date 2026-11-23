using System;
using System.Text.Json.Serialization;
using HsAuto.Core.Configuration;

namespace HsAuto.Core.Statistics;

public sealed record MatchHistoryEntry
{
	public string Id { get; set; } = Guid.NewGuid().ToString("N");

	public string AccountId { get; set; } = "";

	public string AccountName { get; set; } = "";

	public MatchHistoryMode Mode { get; set; }

	public string MatchKey { get; set; } = "";

	public DateTimeOffset StartedAt { get; set; }

	public DateTimeOffset CompletedAt { get; set; } = DateTimeOffset.Now;

	public long? ExperienceGained { get; set; }

	public double? PlayedSeconds { get; set; }

	public string ArenaRunId { get; set; } = "";

	[JsonIgnore]
	public bool IsArenaRound
	{
		get
		{
			if (Mode == MatchHistoryMode.Arena)
			{
				return ArenaWins >= 0;
			}
			return false;
		}
	}

	[JsonIgnore]
	public double? DurationSeconds
	{
		get
		{
			double? playedSeconds = PlayedSeconds;
			if (!playedSeconds.HasValue)
			{
				if (IsArenaRound || !(StartedAt != default(DateTimeOffset)) || !(CompletedAt > StartedAt))
				{
					return null;
				}
				return (CompletedAt - StartedAt).TotalSeconds;
			}
			return playedSeconds;
		}
	}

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

	public string Source { get; set; } = "LocalGameOver";

	public static MatchHistoryEntry FromSummary(string accountId, string accountName, CompletedGameSummary summary)
	{
		ArgumentNullException.ThrowIfNull(summary, "summary");
		return new MatchHistoryEntry
		{
			AccountId = (accountId?.Trim() ?? ""),
			AccountName = (accountName?.Trim() ?? ""),
			Mode = summary.Mode,
			MatchKey = summary.MatchKey,
			StartedAt = summary.StartedAt,
			CompletedAt = summary.CompletedAt,
			ExperienceGained = summary.ExperienceGained,
			PlayedSeconds = summary.PlayedSeconds,
			ArenaRunId = summary.ArenaRunId,
			Outcome = summary.Outcome,
			LocalClass = summary.LocalClass,
			OpponentClass = summary.OpponentClass,
			DeckName = summary.DeckName,
			HeroCardId = summary.HeroCardId,
			HeroName = summary.HeroName,
			Placement = summary.Placement,
			RatingBefore = summary.RatingBefore,
			RatingAfter = summary.RatingAfter,
			RatingAuthoritative = summary.RatingAuthoritative,
			ArenaVariant = summary.ArenaVariant,
			ArenaWins = summary.ArenaWins,
			ArenaLosses = summary.ArenaLosses,
			Source = ((summary.Mode == MatchHistoryMode.Arena && summary.ArenaWins >= 0) ? "ArenaTerminalReward" : "LocalGameOver")
		};
	}
}
