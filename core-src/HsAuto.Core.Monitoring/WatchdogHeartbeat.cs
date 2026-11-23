using System;

namespace HsAuto.Core.Monitoring;

public sealed record WatchdogHeartbeat
{
	public string AccountId { get; set; } = "";

	public string AccountName { get; set; } = "";

	public string SessionId { get; set; } = "";

	public int AppProcessId { get; set; }

	public int HearthstoneProcessId { get; set; }

	public long ProcessStartedAtUtcTicks { get; set; }

	public bool BotRunning { get; set; }

	public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

	public string Status { get; set; } = "";

	public string ProgressKey { get; set; } = "";

	public int RepeatedProgressCount { get; set; }

	public bool MonitorRepeatedProgress { get; set; }
}
