namespace HsAuto.Remote;

public sealed class RemoteCommandAck
{
	public string CommandId { get; set; } = "";

	public bool Success { get; set; }

	public string Message { get; set; } = "";

	public long? AppliedRevision { get; set; }
}
