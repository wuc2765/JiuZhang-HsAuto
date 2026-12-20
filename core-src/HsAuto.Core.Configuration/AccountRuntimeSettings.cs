using System;

namespace HsAuto.Core.Configuration;

public static class AccountRuntimeSettings
{
	public static BotSettings Build(BotSettings baseSettings, BotSettings accountSettings, string channelPrefix, string unityBridgePipeName, int unityBridgeProcessId)
	{
		ArgumentNullException.ThrowIfNull(baseSettings, "baseSettings");
		ArgumentNullException.ThrowIfNull(accountSettings, "accountSettings");
		return baseSettings with
		{
			HearthstoneRegion = accountSettings.HearthstoneRegion,
			RunMode = accountSettings.RunMode,
			ConstructedEnabled = accountSettings.ConstructedEnabled,
			StrategyName = accountSettings.StrategyName,
			ConstructedFormat = accountSettings.ConstructedFormat,
			ConstructedDeckName = accountSettings.ConstructedDeckName,
			ConstructedDeckIndex = accountSettings.ConstructedDeckIndex,
			ConstructedStrategyName = accountSettings.ConstructedStrategyName,
			ArenaStrategyName = accountSettings.ArenaStrategyName,
			ConstructedDryRun = accountSettings.ConstructedDryRun,
			ConstructedAutoQueue = accountSettings.ConstructedAutoQueue,
			ConstructedAutoConcede = accountSettings.ConstructedAutoConcede,
			ConstructedWinThenConcede = accountSettings.ConstructedWinThenConcede,
			ConstructedWinsBeforeConcede = accountSettings.ConstructedWinsBeforeConcede,
			ConstructedConcedesAfterWins = accountSettings.ConstructedConcedesAfterWins,
			EnableConstructedRankControl = accountSettings.EnableConstructedRankControl,
			ConstructedRankControlTarget = accountSettings.ConstructedRankControlTarget,
			EnableNeteaseBoxLowWinRateAutoConcede = accountSettings.EnableNeteaseBoxLowWinRateAutoConcede,
			EnableArenaAi2LowWinRateAutoConcede = accountSettings.EnableArenaAi2LowWinRateAutoConcede,
			ArenaAi2LowWinRateConcedeThresholdPercent = accountSettings.ArenaAi2LowWinRateConcedeThresholdPercent,
			EnableNeteaseConstructedStallConcedeProtection = accountSettings.EnableNeteaseConstructedStallConcedeProtection,
			NeteaseBoxLowWinRateConcedeThresholdPercent = accountSettings.NeteaseBoxLowWinRateConcedeThresholdPercent,
			AutoClaimRewardTrack = accountSettings.AutoClaimRewardTrack,
			AutoClaimAchievements = accountSettings.AutoClaimAchievements,
			KeepFriendlyChallengeQuest = accountSettings.KeepFriendlyChallengeQuest,
			TrackExpansionCollection = accountSettings.TrackExpansionCollection,
			NewcomerTutorialEnabled = accountSettings.NewcomerTutorialEnabled,
			AutoNavigateToConstructed = accountSettings.AutoNavigateToConstructed,
			AutoNavigateToArena = accountSettings.AutoNavigateToArena,
			ChannelPrefix = channelPrefix,
			UnityBridgePipeName = unityBridgePipeName,
			UnityBridgeProcessId = unityBridgeProcessId
		};
	}
}
