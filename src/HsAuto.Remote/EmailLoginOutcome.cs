namespace HsAuto.Remote;

public sealed class EmailLoginOutcome
{
	public string LeaseId { get; set; } = "";

	public string Token { get; set; } = "";

	public string FailureCode { get; set; } = "";
}
