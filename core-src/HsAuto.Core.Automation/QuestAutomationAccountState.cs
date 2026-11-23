using System;
using System.Collections.Generic;

namespace HsAuto.Core.Automation;

internal sealed class QuestAutomationAccountState
{
	public int SchemaVersion { get; set; } = 1;

	public string AccountId { get; set; } = "";

	public DateTimeOffset LastUpdatedAtUtc { get; set; }

	public List<QuestAutomationTaskState> Tasks { get; set; } = new List<QuestAutomationTaskState>();

	public List<QuestAutomationPoolState> Pools { get; set; } = new List<QuestAutomationPoolState>();
}
