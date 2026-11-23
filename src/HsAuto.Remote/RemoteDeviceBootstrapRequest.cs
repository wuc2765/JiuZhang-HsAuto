namespace HsAuto.Remote;

public sealed class RemoteDeviceBootstrapRequest
{
	public string LicenseKey { get; set; } = "";

	public string SessionToken { get; set; } = "";

	public string ClientInstanceId { get; set; } = "";

	public string DeviceId { get; set; } = "";

	public string DeviceName { get; set; } = "";

	public string AppVersion { get; set; } = "";

	public bool Enabled { get; set; }
}
