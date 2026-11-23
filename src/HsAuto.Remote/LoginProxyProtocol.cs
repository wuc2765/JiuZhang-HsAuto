namespace HsAuto.Remote;

public static class LoginProxyProtocol
{
	public static int ShadowsocksKeySize(string? cipher)
	{
		switch (cipher)
		{
		case "aes-128-gcm":
			return 16;
		case "aes-192-gcm":
			return 24;
		case "aes-256-gcm":
		case "chacha20-ietf-poly1305":
			return 32;
		default:
			return 0;
		}
	}
}
