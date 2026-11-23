using System;

namespace HsAuto.Core.Bot;

internal sealed class ConstructedMatchEpochTracker
{
	public DateTimeOffset MatchStartedAt { get; private set; } = DateTimeOffset.MinValue;

	public bool MatchActive { get; private set; }

	public void ObserveActiveMatch(DateTimeOffset observedAt)
	{
		if (!MatchActive)
		{
			MatchStartedAt = observedAt;
			MatchActive = true;
		}
	}

	public string BuildPostGameKey(string? matchId)
	{
		return $"{matchId ?? ""}|{MatchStartedAt.UtcTicks}";
	}

	public void CompleteMatch()
	{
		MatchActive = false;
	}
}
