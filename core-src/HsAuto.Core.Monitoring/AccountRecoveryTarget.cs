namespace HsAuto.Core.Monitoring;

public sealed record AccountRecoveryTarget(string AccountId, string SessionId, int HearthstoneProcessId)
{
	public long ProcessStartedAtUtcTicks { get; set; }
}
