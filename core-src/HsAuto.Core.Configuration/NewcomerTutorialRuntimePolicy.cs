using System;

namespace HsAuto.Core.Configuration;

public static class NewcomerTutorialRuntimePolicy
{
	public static BotSettings Apply(BotSettings settings, bool enabled)
	{
		ArgumentNullException.ThrowIfNull(settings, "settings");
		if (!enabled)
		{
			return settings;
		}
		return settings with
		{
			RunMode = "Constructed",
			ConstructedEnabled = true,
			ConstructedFormat = "Standard",
			ConstructedDeckName = "",
			ConstructedDeckIndex = 0,
			ConstructedStrategyName = "BuiltInConstructedBasic",
			ConstructedAutoQueue = true,
			ConstructedDryRun = false,
			ConstructedAutoConcede = false,
			ConstructedWinThenConcede = false,
			EnableNeteaseBoxLowWinRateAutoConcede = false,
			AutoClaimRewardTrack = false,
			NewcomerTutorialEnabled = true,
			AutoNavigateToConstructed = true
		};
	}
}
