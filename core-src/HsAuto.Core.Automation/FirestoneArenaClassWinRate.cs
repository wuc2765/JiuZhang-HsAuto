namespace HsAuto.Core.Automation;

public sealed record FirestoneArenaClassWinRate(string PlayerClass, long TotalGames, long TotalWins)
{
	public double WinRatePercent => 100.0 * (double)TotalWins / (double)TotalGames;
}
