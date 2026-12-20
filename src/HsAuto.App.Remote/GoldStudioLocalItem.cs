using System;
using System.Text.Json.Serialization;
using HsAuto.Core.Monitoring;
using HsAuto.Remote;

namespace HsAuto.App.Remote;

internal sealed class GoldStudioLocalItem
{
	[JsonIgnore]
	public int LastLoggedRunState = -1;

	public string AccountId { get; set; } = "";

	public string ClaimId { get; set; } = "";

	public string LocalAccountId { get; set; } = "";

	public string LicenseHash { get; set; } = "";

	public int TargetGold { get; set; }

	public string StopCondition { get; set; } = "Gold";

	public string TargetRank { get; set; } = "Gold10";

	public string DeckPreset { get; set; } = "";

	public string Mode { get; set; } = "Constructed:Standard";

	public int StartMinute { get; set; }

	public int EndMinute { get; set; }

	public string State { get; set; } = "assigned";

	public long? Gold { get; set; }

	public int RestrictionCode { get; set; }

	public string RestrictionName { get; set; } = "";

	public string Error { get; set; } = "";

	public string FailureKind { get; set; } = "";

	public long ConfigurationRevision { get; set; } = -1L;

	public int ReviewFailures { get; set; }

	public bool ReviewDeferred { get; set; }

	public DateTime ReviewDeferredAtUtc { get; set; }

	[JsonIgnore]
	public ManagedClientIdentity? IdleReviewClient { get; set; }

	public GoldStudioCompletionSnapshot? CompletionSnapshot { get; set; }
}
