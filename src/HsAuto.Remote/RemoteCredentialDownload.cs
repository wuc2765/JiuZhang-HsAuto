namespace HsAuto.Remote;

public sealed class RemoteCredentialDownload
{
	public bool Success { get; set; }

	public string Message { get; set; } = "";

	public string RemoteAccountId { get; set; } = "";

	public RemoteAccountSyncItem? Account { get; set; }
}
