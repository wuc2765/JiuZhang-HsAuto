using System;
using System.Text.Json.Serialization;

namespace HsAuto.Remote;

public sealed class RemoteRuntimeState
{
	public string LocalAccountId { get; set; } = "";

	public string? RemoteAccountId { get; set; }

	public string RuntimeStatus { get; set; } = "未运行";

	public bool ScriptRunning { get; set; }

	public bool ClientRunning { get; set; }

	public long RuntimeSeconds { get; set; }

	public long StateSequence { get; set; }

	public string Phase { get; set; } = "";

	public string LastError { get; set; } = "";

	public string ProgressJson { get; set; } = "{}";

	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? MatchStatisticsJson { get; set; }

	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? MatchStatisticsRevision { get; set; }

	public DateTime CapturedAtUtc { get; set; }

	public RemoteRuntimeState WithoutMatchStatistics()
	{
		RemoteRuntimeState remoteRuntimeState = (RemoteRuntimeState)MemberwiseClone();
		remoteRuntimeState.MatchStatisticsJson = null;
		remoteRuntimeState.MatchStatisticsRevision = null;
		return remoteRuntimeState;
	}
}
