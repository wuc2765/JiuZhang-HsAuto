using System;

namespace HsAuto.App.Remote;

internal sealed class StudioSyncSettings
{
	public bool Enabled { get; set; }

	public string DeviceId { get; set; } = "";

	public string DeviceName { get; set; } = Environment.MachineName;

	public string DeviceToken { get; set; } = "";

	public string LicenseKeyHash { get; set; } = "";
}
