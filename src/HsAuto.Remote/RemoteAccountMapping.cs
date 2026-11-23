namespace HsAuto.Remote;

public sealed class RemoteAccountMapping
{
	public string LocalAccountId { get; set; } = "";

	public string RemoteAccountId { get; set; } = "";

	public long Revision { get; set; }
}
