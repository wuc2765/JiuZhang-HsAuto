using System;
using HsAuto.Core.Models;

namespace HsAuto.Core.Configuration;

public sealed record ConstructedSettings
{
	public ConstructedFormat Format { get; set; }

	public string DeckName { get; set; } = "";

	public int? DeckIndex { get; set; }

	public string StrategyName { get; set; } = "BuiltInConstructedBasic";

	public bool DryRun { get; set; }

	public bool AutoQueue { get; set; } = true;

	public bool AutoClaimRewardTrack { get; set; } = true;

	public bool AutoClaimAchievements { get; set; } = true;

	public bool AutoContinueJourney { get; set; }

	public bool AutoConcede { get; set; }

	public bool WinThenConcede { get; set; }

	public int WinsBeforeConcede { get; set; } = 1;

	public int ConcedesAfterWins { get; set; } = 1;

	public bool RankControlConcedeNextMatch { get; set; }

	public bool EnableNeteaseBoxLowWinRateAutoConcede { get; set; }

	public bool EnableArenaAi2LowWinRateAutoConcede { get; set; }

	public int ArenaAi2LowWinRateConcedeThresholdPercent { get; set; } = 20;

	public int NeteaseBoxLowWinRateConcedeThresholdPercent { get; set; } = 10;

	public bool NewcomerTutorialEnabled { get; set; }

	public int PollIntervalMs { get; set; } = 800;

	public int MaxMatchMinutes { get; set; }

	public bool EnableNeteaseBoxAutoRecovery { get; set; }

	public bool EnableNeteaseStallConcedeProtection { get; set; }

	public bool EnableHumanizedAutomation { get; set; } = true;

	public bool EnableHumanizedVisuals { get; set; } = true;

	public bool EnableAi3BoxSamplingWait { get; set; } = true;

	public int Ai3BoxSamplingWaitMs { get; set; } = 1200;

	public bool EnableStrongAiHumanizedPacing => EnableHumanizedAutomation;

	public int NeteaseBoxRecoveryCooldownSeconds { get; set; } = 120;

	public int NeteaseBoxStallTimeoutSeconds { get; set; } = 15;

	public int NeteaseBoxMaxRecoveryAttempts { get; set; } = 3;

	public static ConstructedSettings FromBotSettings(BotSettings settings)
	{
		ConstructedSettings constructedSettings = new ConstructedSettings
		{
			Format = ParseFormat(settings.ConstructedFormat),
			DeckName = (settings.ConstructedDeckName?.Trim() ?? ""),
			DeckIndex = settings.ConstructedDeckIndex,
			StrategyName = (string.IsNullOrWhiteSpace(settings.ConstructedStrategyName) ? "BuiltInConstructedBasic" : settings.ConstructedStrategyName.Trim()),
			DryRun = settings.ConstructedDryRun,
			AutoQueue = settings.ConstructedAutoQueue,
			AutoClaimRewardTrack = settings.AutoClaimRewardTrack,
			AutoClaimAchievements = settings.AutoClaimAchievements,
			AutoContinueJourney = settings.AutoContinueJourney,
			AutoConcede = settings.ConstructedAutoConcede,
			WinThenConcede = settings.ConstructedWinThenConcede,
			WinsBeforeConcede = Math.Clamp((settings.ConstructedWinsBeforeConcede <= 0) ? 1 : settings.ConstructedWinsBeforeConcede, 1, 999),
			ConcedesAfterWins = Math.Clamp((settings.ConstructedConcedesAfterWins <= 0) ? 1 : settings.ConstructedConcedesAfterWins, 1, 999),
			EnableNeteaseBoxLowWinRateAutoConcede = settings.EnableNeteaseBoxLowWinRateAutoConcede
		};
		ConstructedSettings constructedSettings2 = constructedSettings;
		bool flag = ScriptRunMode.IsArena(settings.RunMode);
		if (flag)
		{
			string arenaStrategyName = settings.ArenaStrategyName;
			flag = arenaStrategyName == "NeteaseDirectArena" || arenaStrategyName == "NeteaseNativeArena";
		}
		constructedSettings2.EnableArenaAi2LowWinRateAutoConcede = flag && settings.EnableArenaAi2LowWinRateAutoConcede;
		constructedSettings.ArenaAi2LowWinRateConcedeThresholdPercent = Math.Clamp(settings.ArenaAi2LowWinRateConcedeThresholdPercent, 1, 100);
		constructedSettings.NeteaseBoxLowWinRateConcedeThresholdPercent = BotSettingsPolicy.NormalizeNeteaseBoxLowWinRateConcedeThresholdPercent(settings.NeteaseBoxLowWinRateConcedeThresholdPercent);
		constructedSettings.NewcomerTutorialEnabled = settings.NewcomerTutorialEnabled;
		constructedSettings.PollIntervalMs = settings.PollIntervalMs;
		constructedSettings.MaxMatchMinutes = (settings.EnableConstructedMatchTimeoutRestart ? Math.Clamp(settings.ConstructedMaxMatchMinutes, 1, 240) : 0);
		constructedSettings.EnableNeteaseBoxAutoRecovery = settings.EnableNeteaseBoxConstructedAutoRecovery;
		constructedSettings.EnableNeteaseStallConcedeProtection = settings.EnableNeteaseConstructedStallConcedeProtection;
		constructedSettings.EnableHumanizedAutomation = settings.HumanizedAutomationEnabled;
		constructedSettings.EnableHumanizedVisuals = settings.EnableHumanizedVisuals;
		constructedSettings.EnableAi3BoxSamplingWait = settings.EnableAi3BoxSamplingWait;
		constructedSettings.Ai3BoxSamplingWaitMs = BotSettingsPolicy.NormalizeAi3BoxSamplingWaitMs(settings.Ai3BoxSamplingWaitMs);
		constructedSettings.NeteaseBoxRecoveryCooldownSeconds = BotSettingsPolicy.NormalizeNeteaseBoxRecoveryCooldownSeconds(settings.NeteaseBoxConstructedRecoveryCooldownSeconds);
		constructedSettings.NeteaseBoxStallTimeoutSeconds = BotSettingsPolicy.NormalizeNeteaseBoxStallTimeoutSeconds(settings.NeteaseBoxConstructedStallTimeoutSeconds);
		constructedSettings.NeteaseBoxMaxRecoveryAttempts = BotSettingsPolicy.NormalizeNeteaseBoxConstructedMaxRecoveryAttempts(settings.NeteaseBoxConstructedMaxRecoveryAttempts);
		return constructedSettings;
	}

	public static ConstructedFormat ParseFormat(string? value)
	{
		switch (value?.Trim().ToLowerInvariant())
		{
		case "wild":
		case "狂野":
		case "狂野模式":
			return ConstructedFormat.Wild;
		case "casual":
		case "休闲":
		case "休闲模式":
			return ConstructedFormat.Casual;
		default:
			return ConstructedFormat.Standard;
		}
	}

	public static string FormatToSettingValue(ConstructedFormat format)
	{
		return format switch
		{
			ConstructedFormat.Wild => "Wild", 
			ConstructedFormat.Casual => "Casual", 
			_ => "Standard", 
		};
	}
}
