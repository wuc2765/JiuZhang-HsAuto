namespace HsAuto.UnityBridge;

internal sealed class AttackInputMethodCorrectionSnapshot
{
	public long GameHandle { get; set; }

	public int PendingCandidates { get; set; }

	public long ConfirmedAttacks { get; set; }

	public long RegisteredCandidates { get; set; }

	public long MatchedCandidates { get; set; }

	public long CancelledCandidates { get; set; }

	public long ExpiredCandidates { get; set; }

	public long OverflowedCandidates { get; set; }

	public long AbandonedConfirmedAttacks { get; set; }

	public long ConsumedMatches { get; set; }

	public long LastConsumedAttackCount { get; set; }
}
