using System;

namespace HsAuto.Remote;

public sealed class LoginProxyEdit
{
	public string Id { get; set; } = "";

	public string Type { get; set; } = "socks5";

	public string Host { get; set; } = "";

	public int Port { get; set; }

	public string Username { get; set; } = "";

	public string? Password { get; set; }

	public DateTime? ExpiresAtUtc { get; set; }
}
