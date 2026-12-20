using System;
using System.Linq;
using HsAuto.Runtime;

namespace HsAuto.Core.Configuration;

public sealed record AccountModeRuntimeSettings
{
	public bool? EnableOpponentEmoteReply { get; set; }

	public string? OpponentEmoteReplyType { get; set; }

	public double? OpponentEmoteReplyMinSeconds { get; set; }

	public double? OpponentEmoteReplyMaxSeconds { get; set; }

	public bool? AutoClaimRewardTrack { get; set; }

	public bool? AutoClaimAchievements { get; set; }

	public bool? KeepFriendlyChallengeQuest { get; set; }

	public bool? TrackExpansionCollection { get; set; }

	public bool ConstructedAutoConcede { get; set; }

	public bool ConstructedWinThenConcede { get; set; }

	public int ConstructedWinsBeforeConcede { get; set; } = 1;

	public int ConstructedConcedesAfterWins { get; set; } = 1;

	public bool EnableConstructedRankControl { get; set; }

	public string ConstructedRankControlTarget { get; set; } = "Diamond5";

	public bool EnableNeteaseBoxLowWinRateAutoConcede { get; set; } = true;

	public bool EnableArenaAi2LowWinRateAutoConcede { get; set; }

	public int ArenaAi2LowWinRateConcedeThresholdPercent { get; set; } = 20;

	public int NeteaseBoxLowWinRateConcedeThresholdPercent { get; set; } = 10;

	public bool EnableConstructedDeckRotation { get; set; }

	public int ConstructedDeckRotationInterval { get; set; }

	public string ConstructedDeckRotationDeckNames { get; set; } = "";

	public bool EnableStopAtConstructedRank { get; set; }

	public string StopAtConstructedRank { get; set; } = "Legend";

	public bool EnableStopAtLegendRank { get; set; }

	public int StopAtLegendRank { get; set; } = 30000;

	public bool EnableNeteaseBoxConstructedAutoRecovery { get; set; }

	public bool EnableNeteaseConstructedStallConcedeProtection { get; set; } = true;

	public bool? EnableHumanizedAutomation { get; set; }

	public bool EnableStrongAiHumanizedPacing { get; set; } = true;

	public bool? EnableAi3BoxSamplingWait { get; set; }

	public int? Ai3BoxSamplingWaitMs { get; set; }

	public bool HumanizedAutomationEnabled => EnableHumanizedAutomation ?? EnableStrongAiHumanizedPacing;

	public int NeteaseBoxConstructedRecoveryCooldownSeconds { get; set; } = 120;

	public int NeteaseBoxConstructedStallTimeoutSeconds { get; set; } = 15;

	public bool EnableBattlegroundsQuickCombat { get; set; }

	public bool EnableBattlegroundsTimeGear { get; set; }

	public decimal BattlegroundsTimeGearMultiplier { get; set; } = 2.0m;

	public bool EnableBattlegroundsScoreControl { get; set; }

	public bool EnableBattlegroundsTopFourConcede { get; set; }

	public int BattlegroundsScoreTarget { get; set; } = 6000;

	public bool EnableNeteaseBoxBattlegroundsAutoRecovery { get; set; }

	public int NeteaseBoxBattlegroundsRecoveryCooldownSeconds { get; set; } = 120;

	public int NeteaseBoxBattlegroundsStallTimeoutSeconds { get; set; } = 30;

	public bool EnableStopAfterArenaRounds { get; set; }

	public int StopAfterArenaRounds { get; set; } = 10;

	public bool DoNotPurchaseArenaTicketsWithGold { get; set; } = true;

	public bool StopAfterUndergroundArenaUnlocked { get; set; }

	public bool SpendAllGoldOnArenaTickets { get; set; }

	public long? ArenaTicketGoldBudget { get; set; }

	public static AccountModeRuntimeSettings FromBotSettings(BotSettings settings, AccountModeRuntimeSettings? existingOverrides = null)
	{
		ArgumentNullException.ThrowIfNull(settings, "settings");
		return Normalize(new AccountModeRuntimeSettings
		{
			EnableOpponentEmoteReply = settings.EnableOpponentEmoteReply,
			OpponentEmoteReplyType = settings.OpponentEmoteReplyType,
			OpponentEmoteReplyMinSeconds = settings.OpponentEmoteReplyMinSeconds,
			OpponentEmoteReplyMaxSeconds = settings.OpponentEmoteReplyMaxSeconds,
			AutoClaimRewardTrack = existingOverrides?.AutoClaimRewardTrack,
			AutoClaimAchievements = existingOverrides?.AutoClaimAchievements,
			KeepFriendlyChallengeQuest = existingOverrides?.KeepFriendlyChallengeQuest,
			TrackExpansionCollection = existingOverrides?.TrackExpansionCollection,
			ConstructedAutoConcede = settings.ConstructedAutoConcede,
			ConstructedWinThenConcede = settings.ConstructedWinThenConcede,
			ConstructedWinsBeforeConcede = settings.ConstructedWinsBeforeConcede,
			ConstructedConcedesAfterWins = settings.ConstructedConcedesAfterWins,
			EnableConstructedRankControl = settings.EnableConstructedRankControl,
			ConstructedRankControlTarget = settings.ConstructedRankControlTarget,
			EnableNeteaseBoxLowWinRateAutoConcede = settings.EnableNeteaseBoxLowWinRateAutoConcede,
			EnableArenaAi2LowWinRateAutoConcede = settings.EnableArenaAi2LowWinRateAutoConcede,
			ArenaAi2LowWinRateConcedeThresholdPercent = settings.ArenaAi2LowWinRateConcedeThresholdPercent,
			NeteaseBoxLowWinRateConcedeThresholdPercent = settings.NeteaseBoxLowWinRateConcedeThresholdPercent,
			EnableConstructedDeckRotation = settings.EnableConstructedDeckRotation,
			ConstructedDeckRotationInterval = settings.ConstructedDeckRotationInterval,
			ConstructedDeckRotationDeckNames = settings.ConstructedDeckRotationDeckNames,
			EnableStopAtConstructedRank = settings.EnableStopAtConstructedRank,
			StopAtConstructedRank = settings.StopAtConstructedRank,
			EnableStopAtLegendRank = settings.EnableStopAtLegendRank,
			StopAtLegendRank = settings.StopAtLegendRank,
			EnableNeteaseBoxConstructedAutoRecovery = settings.EnableNeteaseBoxConstructedAutoRecovery,
			EnableNeteaseConstructedStallConcedeProtection = settings.EnableNeteaseConstructedStallConcedeProtection,
			EnableHumanizedAutomation = settings.HumanizedAutomationEnabled,
			EnableStrongAiHumanizedPacing = settings.EnableStrongAiHumanizedPacing,
			EnableAi3BoxSamplingWait = settings.EnableAi3BoxSamplingWait,
			Ai3BoxSamplingWaitMs = settings.Ai3BoxSamplingWaitMs,
			NeteaseBoxConstructedRecoveryCooldownSeconds = settings.NeteaseBoxConstructedRecoveryCooldownSeconds,
			NeteaseBoxConstructedStallTimeoutSeconds = settings.NeteaseBoxConstructedStallTimeoutSeconds,
			EnableBattlegroundsQuickCombat = settings.EnableBattlegroundsQuickCombat,
			EnableBattlegroundsTimeGear = settings.EnableBattlegroundsTimeGear,
			BattlegroundsTimeGearMultiplier = settings.BattlegroundsTimeGearMultiplier,
			EnableBattlegroundsScoreControl = settings.EnableBattlegroundsScoreControl,
			EnableBattlegroundsTopFourConcede = settings.EnableBattlegroundsTopFourConcede,
			BattlegroundsScoreTarget = settings.BattlegroundsScoreTarget,
			EnableNeteaseBoxBattlegroundsAutoRecovery = settings.EnableNeteaseBoxBattlegroundsAutoRecovery,
			NeteaseBoxBattlegroundsRecoveryCooldownSeconds = settings.NeteaseBoxBattlegroundsRecoveryCooldownSeconds,
			NeteaseBoxBattlegroundsStallTimeoutSeconds = settings.NeteaseBoxBattlegroundsStallTimeoutSeconds,
			EnableStopAfterArenaRounds = settings.EnableStopAfterArenaRounds,
			StopAfterArenaRounds = settings.StopAfterArenaRounds,
			DoNotPurchaseArenaTicketsWithGold = settings.DoNotPurchaseArenaTicketsWithGold,
			StopAfterUndergroundArenaUnlocked = settings.StopAfterUndergroundArenaUnlocked,
			SpendAllGoldOnArenaTickets = settings.SpendAllGoldOnArenaTickets,
			ArenaTicketGoldBudget = settings.ArenaTicketGoldBudget
		});
	}

	public BotSettings ApplyTo(BotSettings settings)
	{
		ArgumentNullException.ThrowIfNull(settings, "settings");
		AccountModeRuntimeSettings accountModeRuntimeSettings = Normalize(this);
		return settings with
		{
			EnableOpponentEmoteReply = (accountModeRuntimeSettings.EnableOpponentEmoteReply ?? settings.EnableOpponentEmoteReply),
			OpponentEmoteReplyType = (accountModeRuntimeSettings.OpponentEmoteReplyType ?? settings.OpponentEmoteReplyType),
			OpponentEmoteReplyMinSeconds = (accountModeRuntimeSettings.OpponentEmoteReplyMinSeconds ?? settings.OpponentEmoteReplyMinSeconds),
			OpponentEmoteReplyMaxSeconds = OpponentEmoteReplyPolicy.NormalizeMaximum(accountModeRuntimeSettings.OpponentEmoteReplyMinSeconds ?? settings.OpponentEmoteReplyMinSeconds, accountModeRuntimeSettings.OpponentEmoteReplyMaxSeconds ?? settings.OpponentEmoteReplyMaxSeconds),
			AutoClaimRewardTrack = (accountModeRuntimeSettings.AutoClaimRewardTrack ?? settings.AutoClaimRewardTrack),
			AutoClaimAchievements = (accountModeRuntimeSettings.AutoClaimAchievements ?? settings.AutoClaimAchievements),
			KeepFriendlyChallengeQuest = (accountModeRuntimeSettings.KeepFriendlyChallengeQuest ?? settings.KeepFriendlyChallengeQuest),
			TrackExpansionCollection = (accountModeRuntimeSettings.TrackExpansionCollection ?? settings.TrackExpansionCollection),
			ConstructedAutoConcede = accountModeRuntimeSettings.ConstructedAutoConcede,
			ConstructedWinThenConcede = accountModeRuntimeSettings.ConstructedWinThenConcede,
			ConstructedWinsBeforeConcede = accountModeRuntimeSettings.ConstructedWinsBeforeConcede,
			ConstructedConcedesAfterWins = accountModeRuntimeSettings.ConstructedConcedesAfterWins,
			EnableConstructedRankControl = accountModeRuntimeSettings.EnableConstructedRankControl,
			ConstructedRankControlTarget = accountModeRuntimeSettings.ConstructedRankControlTarget,
			EnableNeteaseBoxLowWinRateAutoConcede = accountModeRuntimeSettings.EnableNeteaseBoxLowWinRateAutoConcede,
			EnableArenaAi2LowWinRateAutoConcede = accountModeRuntimeSettings.EnableArenaAi2LowWinRateAutoConcede,
			ArenaAi2LowWinRateConcedeThresholdPercent = accountModeRuntimeSettings.ArenaAi2LowWinRateConcedeThresholdPercent,
			NeteaseBoxLowWinRateConcedeThresholdPercent = accountModeRuntimeSettings.NeteaseBoxLowWinRateConcedeThresholdPercent,
			EnableConstructedDeckRotation = accountModeRuntimeSettings.EnableConstructedDeckRotation,
			ConstructedDeckRotationInterval = accountModeRuntimeSettings.ConstructedDeckRotationInterval,
			ConstructedDeckRotationDeckNames = accountModeRuntimeSettings.ConstructedDeckRotationDeckNames,
			EnableStopAtConstructedRank = accountModeRuntimeSettings.EnableStopAtConstructedRank,
			StopAtConstructedRank = accountModeRuntimeSettings.StopAtConstructedRank,
			EnableStopAtLegendRank = accountModeRuntimeSettings.EnableStopAtLegendRank,
			StopAtLegendRank = accountModeRuntimeSettings.StopAtLegendRank,
			EnableNeteaseBoxConstructedAutoRecovery = accountModeRuntimeSettings.EnableNeteaseBoxConstructedAutoRecovery,
			EnableNeteaseConstructedStallConcedeProtection = accountModeRuntimeSettings.EnableNeteaseConstructedStallConcedeProtection,
			EnableHumanizedAutomation = accountModeRuntimeSettings.HumanizedAutomationEnabled,
			EnableStrongAiHumanizedPacing = accountModeRuntimeSettings.EnableStrongAiHumanizedPacing,
			EnableAi3BoxSamplingWait = (accountModeRuntimeSettings.EnableAi3BoxSamplingWait ?? settings.EnableAi3BoxSamplingWait),
			Ai3BoxSamplingWaitMs = (accountModeRuntimeSettings.Ai3BoxSamplingWaitMs ?? settings.Ai3BoxSamplingWaitMs),
			NeteaseBoxConstructedRecoveryCooldownSeconds = accountModeRuntimeSettings.NeteaseBoxConstructedRecoveryCooldownSeconds,
			NeteaseBoxConstructedStallTimeoutSeconds = accountModeRuntimeSettings.NeteaseBoxConstructedStallTimeoutSeconds,
			EnableBattlegroundsQuickCombat = accountModeRuntimeSettings.EnableBattlegroundsQuickCombat,
			EnableBattlegroundsTimeGear = accountModeRuntimeSettings.EnableBattlegroundsTimeGear,
			BattlegroundsTimeGearMultiplier = accountModeRuntimeSettings.BattlegroundsTimeGearMultiplier,
			EnableBattlegroundsScoreControl = accountModeRuntimeSettings.EnableBattlegroundsScoreControl,
			EnableBattlegroundsTopFourConcede = accountModeRuntimeSettings.EnableBattlegroundsTopFourConcede,
			BattlegroundsScoreTarget = accountModeRuntimeSettings.BattlegroundsScoreTarget,
			EnableNeteaseBoxBattlegroundsAutoRecovery = accountModeRuntimeSettings.EnableNeteaseBoxBattlegroundsAutoRecovery,
			NeteaseBoxBattlegroundsRecoveryCooldownSeconds = accountModeRuntimeSettings.NeteaseBoxBattlegroundsRecoveryCooldownSeconds,
			NeteaseBoxBattlegroundsStallTimeoutSeconds = accountModeRuntimeSettings.NeteaseBoxBattlegroundsStallTimeoutSeconds,
			EnableStopAfterArenaRounds = accountModeRuntimeSettings.EnableStopAfterArenaRounds,
			StopAfterArenaRounds = accountModeRuntimeSettings.StopAfterArenaRounds,
			DoNotPurchaseArenaTicketsWithGold = accountModeRuntimeSettings.DoNotPurchaseArenaTicketsWithGold,
			StopAfterUndergroundArenaUnlocked = accountModeRuntimeSettings.StopAfterUndergroundArenaUnlocked,
			SpendAllGoldOnArenaTickets = accountModeRuntimeSettings.SpendAllGoldOnArenaTickets,
			ArenaTicketGoldBudget = accountModeRuntimeSettings.ArenaTicketGoldBudget
		};
	}

	public static AccountModeRuntimeSettings Normalize(AccountModeRuntimeSettings settings)
	{
		ArgumentNullException.ThrowIfNull(settings, "settings");
		int num = Math.Clamp(settings.ConstructedDeckRotationInterval, 0, 999);
		AccountModeRuntimeSettings accountModeRuntimeSettings = settings with
		{
			OpponentEmoteReplyType = ((settings.OpponentEmoteReplyType == null) ? null : OpponentEmoteReplyPolicy.NormalizeType(settings.OpponentEmoteReplyType))
		};
		double? opponentEmoteReplyMinSeconds = settings.OpponentEmoteReplyMinSeconds;
		double? opponentEmoteReplyMinSeconds2;
		if (opponentEmoteReplyMinSeconds.HasValue)
		{
			double valueOrDefault = opponentEmoteReplyMinSeconds.GetValueOrDefault();
			opponentEmoteReplyMinSeconds2 = OpponentEmoteReplyPolicy.NormalizeSeconds(valueOrDefault, 1.1);
		}
		else
		{
			opponentEmoteReplyMinSeconds2 = null;
		}
		accountModeRuntimeSettings.OpponentEmoteReplyMinSeconds = opponentEmoteReplyMinSeconds2;
		opponentEmoteReplyMinSeconds = settings.OpponentEmoteReplyMaxSeconds;
		accountModeRuntimeSettings.OpponentEmoteReplyMaxSeconds = ((!opponentEmoteReplyMinSeconds.HasValue) ? ((double?)null) : new double?(OpponentEmoteReplyPolicy.NormalizeMaximum(maximum: opponentEmoteReplyMinSeconds.GetValueOrDefault(), minimum: settings.OpponentEmoteReplyMinSeconds.GetValueOrDefault())));
		accountModeRuntimeSettings.EnableHumanizedAutomation = settings.HumanizedAutomationEnabled;
		accountModeRuntimeSettings.EnableStrongAiHumanizedPacing = settings.HumanizedAutomationEnabled;
		int? ai3BoxSamplingWaitMs = settings.Ai3BoxSamplingWaitMs;
		int? ai3BoxSamplingWaitMs2;
		if (ai3BoxSamplingWaitMs.HasValue)
		{
			int valueOrDefault2 = ai3BoxSamplingWaitMs.GetValueOrDefault();
			ai3BoxSamplingWaitMs2 = BotSettingsPolicy.NormalizeAi3BoxSamplingWaitMs(valueOrDefault2);
		}
		else
		{
			ai3BoxSamplingWaitMs2 = null;
		}
		accountModeRuntimeSettings.Ai3BoxSamplingWaitMs = ai3BoxSamplingWaitMs2;
		accountModeRuntimeSettings.ArenaAi2LowWinRateConcedeThresholdPercent = Math.Clamp(settings.ArenaAi2LowWinRateConcedeThresholdPercent, 1, 100);
		accountModeRuntimeSettings.ConstructedWinsBeforeConcede = Math.Clamp((settings.ConstructedWinsBeforeConcede <= 0) ? 1 : settings.ConstructedWinsBeforeConcede, 1, 999);
		accountModeRuntimeSettings.ConstructedConcedesAfterWins = Math.Clamp((settings.ConstructedConcedesAfterWins <= 0) ? 1 : settings.ConstructedConcedesAfterWins, 1, 999);
		accountModeRuntimeSettings.ConstructedRankControlTarget = ConstructedRankControlPolicy.NormalizeTarget(settings.ConstructedRankControlTarget);
		accountModeRuntimeSettings.EnableConstructedDeckRotation = settings.EnableConstructedDeckRotation && num > 0;
		accountModeRuntimeSettings.ConstructedDeckRotationInterval = num;
		accountModeRuntimeSettings.ConstructedDeckRotationDeckNames = NormalizeRotationDeckNames(settings.ConstructedDeckRotationDeckNames);
		accountModeRuntimeSettings.NeteaseBoxLowWinRateConcedeThresholdPercent = BotSettingsPolicy.NormalizeNeteaseBoxLowWinRateConcedeThresholdPercent(settings.NeteaseBoxLowWinRateConcedeThresholdPercent);
		accountModeRuntimeSettings.StopAtConstructedRank = AccountRunStopPolicy.NormalizeConstructedRankTarget(settings.StopAtConstructedRank);
		accountModeRuntimeSettings.StopAtLegendRank = Math.Clamp(settings.StopAtLegendRank, 1, 1000000);
		accountModeRuntimeSettings.NeteaseBoxConstructedRecoveryCooldownSeconds = BotSettingsPolicy.NormalizeNeteaseBoxRecoveryCooldownSeconds(settings.NeteaseBoxConstructedRecoveryCooldownSeconds);
		accountModeRuntimeSettings.NeteaseBoxConstructedStallTimeoutSeconds = BotSettingsPolicy.NormalizeNeteaseBoxStallTimeoutSeconds(settings.NeteaseBoxConstructedStallTimeoutSeconds);
		accountModeRuntimeSettings.BattlegroundsTimeGearMultiplier = Math.Clamp(settings.BattlegroundsTimeGearMultiplier, 1.0m, 8.0m);
		accountModeRuntimeSettings.BattlegroundsScoreTarget = Math.Clamp(settings.BattlegroundsScoreTarget, 0, 50000);
		accountModeRuntimeSettings.NeteaseBoxBattlegroundsRecoveryCooldownSeconds = BotSettingsPolicy.NormalizeNeteaseBoxRecoveryCooldownSeconds(settings.NeteaseBoxBattlegroundsRecoveryCooldownSeconds);
		accountModeRuntimeSettings.NeteaseBoxBattlegroundsStallTimeoutSeconds = BotSettingsPolicy.NormalizeNeteaseBoxStallTimeoutSeconds(settings.NeteaseBoxBattlegroundsStallTimeoutSeconds);
		accountModeRuntimeSettings.StopAfterArenaRounds = Math.Clamp(settings.StopAfterArenaRounds, 1, 999);
		return accountModeRuntimeSettings;
	}

	public static string[] ParseRotationDeckNames(string? value)
	{
		return (from name in (value ?? "").Split(new char[7] { '\r', '\n', ',', '，', ';', '；', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			where name.Length > 0
			select name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
	}

	private static string NormalizeRotationDeckNames(string? value)
	{
		return string.Join("，", ParseRotationDeckNames(value));
	}
}
