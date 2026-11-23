using System;

namespace HsAuto.Remote;

public sealed class EmailLoginLeaseRequest
{
	public string[] ShadowsocksCiphers { get; set; } = Array.Empty<string>();

	public string LocalOperationId { get; set; } = "";

	public string OriginalLine { get; set; } = "";

	public string PreviousProxyId { get; set; } = "";
}
