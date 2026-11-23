using System;
using System.Collections.Generic;

namespace HsAuto.Login;

public sealed record TokenAccountConfigLine
{
	public string Account { get; init; } = "";

	public string Token { get; init; } = "";

	public bool HasRegion { get; init; }

	public string? Region { get; init; }

	public bool UsesExtendedFormat { get; init; }

	public bool? AutoRunEnabled { get; init; }

	public string? RunStartTime { get; init; }

	public string? RunEndTime { get; init; }

	public string? RunMode { get; init; }

	public string? ConstructedFormat { get; init; }

	public bool HasConstructedDeck { get; init; }

	public string? ConstructedDeckName { get; init; }

	public int? ConstructedDeckIndex { get; init; }

	public bool? NewcomerTutorialEnabled { get; init; }

	public bool HasHearthstonePath { get; init; }

	public string? HearthstonePath { get; init; }

	public bool UsesCompleteFormat { get; init; }

	public string? Note { get; init; }

	public DateTime? AccountExpiresAtUtc { get; init; }

	public string? StrategyName { get; init; }

	public string? ConstructedStrategyName { get; init; }

	public string? ArenaStrategyName { get; init; }

	public bool? ConstructedAutoQueue { get; init; }

	public bool? ConstructedDryRun { get; init; }

	public List<LoginSchedulePeriod>? SchedulePeriods { get; init; }
}
