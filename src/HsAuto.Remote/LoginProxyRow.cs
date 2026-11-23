using System;

namespace HsAuto.Remote;

public sealed class LoginProxyRow
{
	public string Id { get; set; } = "";

	public string Type { get; set; } = "socks5";

	public string Host { get; set; } = "";

	public int Port { get; set; }

	public string Username { get; set; } = "";

	public string Status { get; set; } = "available";

	public int SuccessCount { get; set; }

	public int CycleSuccessCount { get; set; }

	public int ConsecutiveFailures { get; set; }

	public DateTime? ExpiresAtUtc { get; set; }

	public DateTime? CooldownUntilUtc { get; set; }
}
