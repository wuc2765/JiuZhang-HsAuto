using System;

namespace HsAuto.Core.Automation;

internal sealed class QuestAutomationTaskState
{
	public int QuestId { get; set; }

	public string PoolType { get; set; } = "";

	public string Name { get; set; } = "";

	public string Description { get; set; } = "";

	public int LastProgress { get; set; }

	public int Quota { get; set; }

	public int GamesWithoutProgress { get; set; }

	public bool EverHadProgress { get; set; }

	public bool IsChainQuest { get; set; }

	public DateTimeOffset FirstSeenAtUtc { get; set; }

	public DateTimeOffset LastSeenAtUtc { get; set; }

	public bool Active { get; set; }
}
