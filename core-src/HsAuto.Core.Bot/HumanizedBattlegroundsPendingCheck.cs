using System;
using HsAuto.Core.Models;

namespace HsAuto.Core.Bot;

internal sealed record HumanizedBattlegroundsPendingCheck(HumanizedBattlegroundsPendingStatus Status, BotDecisionEnvelope? Decision, int DelayMs, TimeSpan Remaining, bool RopeBypass, string Reason)
{
	public static HumanizedBattlegroundsPendingCheck None { get; } = new HumanizedBattlegroundsPendingCheck(HumanizedBattlegroundsPendingStatus.None, null, 0, TimeSpan.Zero, RopeBypass: false, "");

	public static HumanizedBattlegroundsPendingCheck Waiting(BotDecisionEnvelope decision, int delayMs, TimeSpan remaining)
	{
		return new HumanizedBattlegroundsPendingCheck(HumanizedBattlegroundsPendingStatus.Waiting, decision, delayMs, remaining, RopeBypass: false, "");
	}

	public static HumanizedBattlegroundsPendingCheck Ready(BotDecisionEnvelope decision, int delayMs, bool ropeBypass)
	{
		return new HumanizedBattlegroundsPendingCheck(HumanizedBattlegroundsPendingStatus.Ready, decision, delayMs, TimeSpan.Zero, ropeBypass, "");
	}

	public static HumanizedBattlegroundsPendingCheck Canceled(string reason)
	{
		return new HumanizedBattlegroundsPendingCheck(HumanizedBattlegroundsPendingStatus.Canceled, null, 0, TimeSpan.Zero, RopeBypass: false, reason);
	}
}
