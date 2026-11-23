namespace HsAuto.Core.Configuration;

public sealed record AccountRunStopDecision(bool ShouldStop, string Reason)
{
	public static AccountRunStopDecision Continue { get; } = new AccountRunStopDecision(ShouldStop: false, "");
}
