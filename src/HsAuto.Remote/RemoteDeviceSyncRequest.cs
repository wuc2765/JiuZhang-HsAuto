using System.Collections.Generic;

namespace HsAuto.Remote;

public sealed class RemoteDeviceSyncRequest
{
	public string DeviceId { get; set; } = "";

	public string DeviceName { get; set; } = "";

	public string AppVersion { get; set; } = "";

	public long Sequence { get; set; }

	public bool AccountsSnapshotComplete { get; set; }

	public RemoteClientSettings? ClientSettings { get; set; }

	public List<RemoteAccountSyncItem> Accounts { get; set; } = new List<RemoteAccountSyncItem>();

	public List<RemoteRuntimeState> States { get; set; } = new List<RemoteRuntimeState>();
}
