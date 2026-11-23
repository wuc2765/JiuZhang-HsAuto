using System.Collections.Generic;

namespace HsAuto.Login;

public sealed class LoginCredential
{
	public string Id { get; set; } = "";

	public string RemoteAccountId { get; set; } = "";

	public string GoldStudioMetadata { get; set; } = "";

	public string Account { get; set; } = "";

	public string Region { get; set; } = "CN";

	public string Token { get; set; } = "";

	public long UpdatedAtUtcTicks { get; set; }

	public long TokenUpdatedAtUtcTicks { get; set; }

	public long AccountExpiresAtUtcTicks { get; set; }

	public string Note { get; set; } = "";

	public string HearthstonePath { get; set; } = "";

	public bool AutoRunEnabled { get; set; } = true;

	public string RunStartTime { get; set; } = "00:00:00";

	public string RunEndTime { get; set; } = "00:00:00";

	public List<LoginSchedulePeriod> SchedulePeriods { get; set; } = new List<LoginSchedulePeriod>();

	public string RunMode { get; set; } = "Battlegrounds";

	public string StrategyName { get; set; } = "";

	public string ConstructedFormat { get; set; } = "";

	public string ConstructedDeckName { get; set; } = "";

	public int ConstructedDeckIndex { get; set; } = -1;

	public string ConstructedStrategyName { get; set; } = "";

	public string ArenaStrategyName { get; set; } = "";

	public bool ArenaUndergroundPending { get; set; }

	public bool? ConstructedAutoQueue { get; set; }

	public bool? ConstructedDryRun { get; set; }

	public bool NewcomerTutorialEnabled { get; set; }

	public string GameAccountRestrictionState { get; set; } = "";

	public int GameAccountRestrictionErrorCode { get; set; }

	public string GameAccountRestrictionErrorName { get; set; } = "";

	public long GameAccountRestrictionDetectedAtUtcTicks { get; set; }

	public bool HasToken => !string.IsNullOrWhiteSpace(Token);
}
