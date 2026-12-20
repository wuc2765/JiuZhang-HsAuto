using System;

namespace HsAuto.Remote;

public sealed class EmailLoginLease
{
	public string LeaseId { get; set; } = "";

	public string AccountId { get; set; } = "";

	public string OriginalLine { get; set; } = "";

	public int Attempt { get; set; }

	public bool RetryAfterCredentialRejection { get; set; }

	public bool ManualVerification { get; set; }

	public DateTime ExpiresAtUtc { get; set; }

	public LoginProxyConnection? Proxy { get; set; }
}
