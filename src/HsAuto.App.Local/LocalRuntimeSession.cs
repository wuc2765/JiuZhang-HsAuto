using System;

namespace HsAuto.App.Local;

public sealed record LocalRuntimeSession(
	string ServerUrl = "http://127.0.0.1:18899",
	string SyncKey = "local-runtime",
	string SessionToken = "local-session",
	string ClientInstanceId = "local-client",
	string BridgeToken = "local-bridge",
	string BridgeSecret = "local-bridge-secret",
	bool GoldStudioEnabled = false,
	int MaxConcurrentClients = 99,
	int ConcurrencyLicenseId = 1,
	long ConcurrencyPolicyIssuedAt = 0L,
	DateOnly? RewardTrackEndDate = null)
{
	public bool IsOnline => true;

	public bool Valid => true;
}
