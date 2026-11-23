namespace HsAuto.Remote;

public sealed class GoldStudioSettings
{
	public bool Enabled { get; set; }

	public bool RunningEnabled { get; set; }

	public bool LocalAdoptionPaused { get; set; }

	public long Revision { get; set; }

	public string Mode { get; set; } = "Constructed:Standard";

	public string StrategyName { get; set; } = "";

	public string StopCondition { get; set; } = "Gold";

	public string TargetRank { get; set; } = "Gold10";

	public string DeckPreset { get; set; } = "";

	public int PerSlotCapacity { get; set; } = 5;

	public int PeriodCount { get; set; } = 1;

	public int TargetGold { get; set; } = 2000;
}
