using System.Collections.Generic;

namespace HsAuto.Remote;

public sealed class GoldStudioDeviceRequest
{
	public int Protocol { get; set; } = 2;

	public List<GoldStudioReport> Reports { get; set; } = new List<GoldStudioReport>();

	public List<RemoteAccountSyncItem> LocalAccounts { get; set; } = new List<RemoteAccountSyncItem>();
}
