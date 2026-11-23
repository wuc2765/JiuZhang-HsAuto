using System;
using System.Security.Cryptography;

namespace HsAuto.App.Local;

public sealed record LocalRuntimeSession(
	string ServerUrl,
	string SyncKey,
	string SessionToken,
	string ClientInstanceId,
	string BridgeToken,
	string BridgeSecret,
	bool GoldStudioEnabled = false,
	int MaxConcurrentClients = 99,
	int ConcurrencyLicenseId = 1,
	long ConcurrencyPolicyIssuedAt = 0L,
	DateOnly? RewardTrackEndDate = null)
{
	public static LocalRuntimeSession Create()
	{
		return new LocalRuntimeSession(
			"http://127.0.0.1:18899",
			"local-runtime",
			RandomToken(32),
			"local-client-" + RandomToken(8),
			RandomToken(16),
			RandomToken(32));
	}

	private static string RandomToken(int byteCount)
	{
		return Convert.ToHexString(RandomNumberGenerator.GetBytes(byteCount)).ToLowerInvariant();
	}

	public bool IsOnline => true;

	public bool Valid => true;
}
