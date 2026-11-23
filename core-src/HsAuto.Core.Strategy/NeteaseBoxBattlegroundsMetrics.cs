namespace HsAuto.Core.Strategy;

public sealed record NeteaseBoxBattlegroundsMetrics(int ObservedActions, int ExecutedActions, int ObservedRearrangements, int CompletedRearrangements, int RetiredRearrangements)
{
	public bool AllObservedOperationsCompleted
	{
		get
		{
			if (ObservedActions == ExecutedActions && ObservedRearrangements == CompletedRearrangements)
			{
				return RetiredRearrangements == 0;
			}
			return false;
		}
	}
}
