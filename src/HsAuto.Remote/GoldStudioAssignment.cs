namespace HsAuto.Remote;

public sealed class GoldStudioAssignment
{
	public string AccountId { get; set; } = "";

	public string ClaimId { get; set; } = "";

	public int TargetGold { get; set; }

	public string StopCondition { get; set; } = "Gold";

	public string TargetRank { get; set; } = "Gold10";

	public string DeckPreset { get; set; } = "";

	public int StartMinute { get; set; }

	public int EndMinute { get; set; }

	public bool Completed { get; set; }

	public bool Banned { get; set; }

	public bool Abnormal { get; set; }

	public bool DeleteRequested { get; set; }

	public string LocalAccountId { get; set; } = "";

	public long ConfigurationRevision { get; set; }

	public RemoteAccountSyncItem Configuration { get; set; } = new RemoteAccountSyncItem();
}
