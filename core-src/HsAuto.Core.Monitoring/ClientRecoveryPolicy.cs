using System;

namespace HsAuto.Core.Monitoring;

public static class ClientRecoveryPolicy
{
	public const string DelayedClientDisconnectStatus = "客户端离线，等待自动重启";

	public static bool IsDelayedClientDisconnectStatus(string? status)
	{
		if (!string.IsNullOrWhiteSpace(status))
		{
			return status.Contains("客户端离线，等待自动重启", StringComparison.Ordinal);
		}
		return false;
	}
}
