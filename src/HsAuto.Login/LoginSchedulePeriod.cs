namespace HsAuto.Login;

public sealed class LoginSchedulePeriod
{
	public string StartTime { get; set; } = "00:00:00";

	public string EndTime { get; set; } = "00:00:00";

	public string RunMode { get; set; } = "";

	public string StrategyName { get; set; } = "";

	public string ConstructedFormat { get; set; } = "";

	public string ConstructedDeckName { get; set; } = "";

	public int ConstructedDeckIndex { get; set; } = -1;

	public string ConstructedStrategyName { get; set; } = "";

	public string ArenaStrategyName { get; set; } = "";
}
