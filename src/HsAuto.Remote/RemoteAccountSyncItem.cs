using System;
using System.Collections.Generic;

namespace HsAuto.Remote;

public sealed class RemoteAccountSyncItem
{
	public string GoldStudioAccountId { get; set; } = "";

	public string LocalAccountId { get; set; } = "";

	public string? RemoteAccountId { get; set; }

	public string Account { get; set; } = "";

	public string Region { get; set; } = "CN";

	public string Token { get; set; } = "";

	public string TokenOwnerKey { get; set; } = "";

	public string Note { get; set; } = "";

	public string HearthstonePath { get; set; } = "";

	public bool AutoRunEnabled { get; set; }

	public string RunStartTime { get; set; } = "00:00:00";

	public string RunEndTime { get; set; } = "00:00:00";

	public string SchedulePeriodsJson { get; set; } = "[]";

	public int? ScheduleUtcOffsetMinutes { get; set; }

	public string RunMode { get; set; } = "Battlegrounds";

	public string StrategyName { get; set; } = "";

	public string ConstructedFormat { get; set; } = "";

	public string ConstructedDeckName { get; set; } = "";

	public int ConstructedDeckIndex { get; set; } = -1;

	public List<string> StandardDeckNames { get; set; } = new List<string>();

	public List<string> WildDeckNames { get; set; } = new List<string>();

	public List<RemoteSelectOption> BattlegroundsStrategies { get; set; } = new List<RemoteSelectOption>();

	public List<RemoteSelectOption> ConstructedStrategies { get; set; } = new List<RemoteSelectOption>();

	public List<RemoteSelectOption> ArenaStrategies { get; set; } = new List<RemoteSelectOption>();

	public string ConstructedStrategyName { get; set; } = "";

	public string ArenaStrategyName { get; set; } = "";

	public bool? ConstructedAutoQueue { get; set; }

	public bool? ConstructedDryRun { get; set; }

	public bool? NewcomerTutorialEnabled { get; set; }

	public DateTime? AccountExpiresAtUtc { get; set; }

	public long UpdatedAtUtcTicks { get; set; }

	public string ConfigurationStamp { get; set; } = "";
}
