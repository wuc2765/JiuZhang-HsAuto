using System;
using HsAuto.Core.Automation;
using HsAuto.Core.Models;
using HsAuto.Core.Monitoring;

namespace HsAuto.Core.Bot;

public sealed record BotRunSnapshot(DateTimeOffset StartedAt, DateTimeOffset UpdatedAt, string Status, long LastStateSequence, BattlegroundsGameState? LastState, BotDecisionEnvelope? LastDecision)
{
	public static BotRunSnapshot Empty { get; } = new BotRunSnapshot(DateTimeOffset.Now, DateTimeOffset.Now, "未启动", -1L, null, null);

	public TimeSpan Elapsed => UpdatedAt - StartedAt;

	public bool IsActiveGameplay { get; set; }

	public ClientConnectionState ConnectionState { get; set; }

	public MatchmakingActivityState MatchmakingActivityState { get; set; }
}
