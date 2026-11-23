using System;

namespace HsAuto.Core.Automation;

internal sealed class QuestAutomationPoolState
{
	public string PoolType { get; set; } = "";

	public int PendingQuestId { get; set; }

	public int PendingRerollCountBefore { get; set; }

	public DateTimeOffset PendingSinceUtc { get; set; }

	public DateTimeOffset LastConfirmedRerollAtUtc { get; set; }
}
