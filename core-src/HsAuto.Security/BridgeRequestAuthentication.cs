namespace HsAuto.Security;

public sealed class BridgeRequestAuthentication
{
	public string CapabilityToken { get; set; } = "";

	public long TimestampUnixMilliseconds { get; set; }

	public string Nonce { get; set; } = "";
}
