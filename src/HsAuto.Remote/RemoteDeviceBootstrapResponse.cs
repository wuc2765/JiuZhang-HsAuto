using System;

namespace HsAuto.Remote;

public sealed class RemoteDeviceBootstrapResponse
{
	public bool Success { get; set; }

	public string Status { get; set; } = "";

	public string Message { get; set; } = "";

	public bool Approved { get; set; }

	public string DeviceId { get; set; } = "";

	public string DeviceToken { get; set; } = "";

	public string? SetupTicket { get; set; }

	public bool PasswordConfigured { get; set; }

	public string PortalUrl { get; set; } = "";

	public DateTime ServerTimeUtc { get; set; }
}
