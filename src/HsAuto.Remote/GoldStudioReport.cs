namespace HsAuto.Remote;

public sealed class GoldStudioReport
{
	public GoldStudioCompletionSnapshot? CompletionSnapshot { get; set; }

	public string AccountId { get; set; } = "";

	public string ClaimId { get; set; } = "";

	public string LocalAccountId { get; set; } = "";

	public bool LocalPresent { get; set; }

	public string State { get; set; } = "assigned";

	public long? Gold { get; set; }

	public string Error { get; set; } = "";

	public int RestrictionCode { get; set; }

	public string RestrictionName { get; set; } = "";

	public string FailureKind { get; set; } = "";
}
