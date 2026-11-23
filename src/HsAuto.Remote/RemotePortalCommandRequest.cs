namespace HsAuto.Remote;

public sealed class RemotePortalCommandRequest
{
	public string Type { get; set; } = "";

	public string? RemoteAccountId { get; set; }

	public string? DeviceId { get; set; }

	public string PayloadJson { get; set; } = "{}";

	public long? ExpectedRevision { get; set; }
}
