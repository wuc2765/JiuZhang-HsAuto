namespace HsAuto.Core.Automation;

internal sealed record HumanizedPacingTelemetrySnapshot(string MatchId, int Scheduled, int StaleCanceled, int RopeBypassed, int ExecutionSucceeded, int ExecutionUnconfirmed)
{
	public bool HasActivity
	{
		get
		{
			if (Scheduled <= 0 && StaleCanceled <= 0 && RopeBypassed <= 0 && ExecutionSucceeded <= 0)
			{
				return ExecutionUnconfirmed > 0;
			}
			return true;
		}
	}

	public string ToLogMessage()
	{
		return $"拟人节奏本局统计：排队 {Scheduled}，局面变化取消 {StaleCanceled}，烧绳放行 {RopeBypassed}，执行成功 {ExecutionSucceeded}，本地未确认 {ExecutionUnconfirmed}。" + "“本地未确认”不等同于服务端明确拒绝。";
	}
}
