namespace HsAuto.UnityBridge;

internal readonly struct AttackInputTelemetryValues
{
	public long TotalNumAttacks { get; }

	public long TotalClickAttacks { get; }

	public int PercentClickAttacks { get; }

	public long TotalDragAttacks { get; }

	public int PercentDragAttacks { get; }

	public AttackInputTelemetryValues(long totalNumAttacks, long totalClickAttacks, int percentClickAttacks, long totalDragAttacks, int percentDragAttacks)
	{
		TotalNumAttacks = totalNumAttacks;
		TotalClickAttacks = totalClickAttacks;
		PercentClickAttacks = percentClickAttacks;
		TotalDragAttacks = totalDragAttacks;
		PercentDragAttacks = percentDragAttacks;
	}
}
