using System;

namespace HsAuto.Remote;

public sealed class GoldStudioAccountRow
{
	public string Id { get; set; } = "";

	public long Sequence { get; set; }

	public string Account { get; set; } = "";

	public string Region { get; set; } = "";

	public string Mode { get; set; } = "";

	public string StrategyName { get; set; } = "";

	public string StopCondition { get; set; } = "Gold";

	public string TargetRank { get; set; } = "Gold10";

	public string DeckPreset { get; set; } = "";

	public string CurrentRank { get; set; } = "";

	public string RuntimeStatus { get; set; } = "";

	public long? TotalRuntimeSeconds { get; set; }

	public string Status { get; set; } = "pending";

	public int TargetGold { get; set; }

	public long? Gold { get; set; }

	public long? CardPackCount { get; set; }

	public bool? UndergroundArenaUnlocked { get; set; }

	public DateTime? ClaimedAtUtc { get; set; }

	public string? DeviceId { get; set; }

	public string DeviceName { get; set; } = "";

	public int? StartMinute { get; set; }

	public int? EndMinute { get; set; }

	public DateTime? CompletedAtUtc { get; set; }

	public DateTime? LastExportedAtUtc { get; set; }

	public int ExportCount { get; set; }

	public string Error { get; set; } = "";

	public int EmailLoginAttempts { get; set; }

	public int EmailCredentialFailures { get; set; }

	public int EmailVerificationCount { get; set; }

	public string ManualLoginDeviceName { get; set; } = "";

	public DateTime? NextEmailLoginAtUtc { get; set; }
}
