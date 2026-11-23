using System;
using System.Collections.Generic;

namespace HsAuto.Remote;

public sealed class RemoteDeviceSyncResponse
{
	public bool Success { get; set; }

	public string Message { get; set; } = "";

	public List<RemoteAccountMapping> AccountMappings { get; set; } = new List<RemoteAccountMapping>();

	public List<RemoteCommandEnvelope> PendingCommands { get; set; } = new List<RemoteCommandEnvelope>();

	public DateTime ServerTimeUtc { get; set; }
}
