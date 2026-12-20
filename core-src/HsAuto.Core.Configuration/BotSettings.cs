using System;
using System.Collections.Generic;

namespace HsAuto.Core.Configuration;

public sealed record BotSettings
{
	public int SettingsMigrationVersion { get; set; }

	public string HearthstoneRoot { get; set; } = "";

	public bool UseGlobalHearthstonePath { get; set; }

	public string GlobalHearthstonePath { get; set; } = "";

	public bool ArrangeConcurrentHearthstoneWindows { get; set; } = true;

	public bool EnableAutoRunOnManualScriptStart { get; set; } = true;

	public bool CloseToTray { get; set; }

	public bool EnableDailyRestart { get; set; }

	public string DailyRestartTime { get; set; } = "";

	public bool EnableWeeklyRestart { get; set; }

	public DayOfWeek WeeklyRestartDay { get; set; } = DayOfWeek.Monday;

	public bool EnableDailyShutdown { get; set; }

	public string DailyShutdownTime { get; set; } = "";

	public bool UsePreferredLoanerDeck { get; set; }

	public string PreferredLoanerDeckName { get; set; } = "备阵萨满祭司";

	public bool PlaceRestrictedAccountsAtBottom { get; set; }

	public bool EnableMaxConcurrentClients { get; set; } = true;

	public int? MaxConcurrentClients { get; set; }

	public string HearthstoneRegion { get; set; } = "CN";

	public string RunMode { get; set; } = "Battlegrounds";

	public string ChannelPrefix { get; set; } = "HsAutoBattlegrounds";

	public int PollIntervalMs { get; set; } = 800;

	public bool EnableBattlegroundsMatchTimeoutRestart { get; set; }

	public bool EnableConstructedMatchTimeoutRestart { get; set; }

	public int MatchTimeoutSettingsVersion { get; set; }

	public int BattlegroundsMaxMatchMinutes { get; set; } = 50;

	public int ConstructedMaxMatchMinutes { get; set; } = 20;

	public bool EnableStopAfterArenaRounds { get; set; }

	public int StopAfterArenaRounds { get; set; } = 10;

	public bool DoNotPurchaseArenaTicketsWithGold { get; set; } = true;

	public bool StopAfterUndergroundArenaUnlocked { get; set; }

	public bool SpendAllGoldOnArenaTickets { get; set; }

	public long? ArenaTicketGoldBudget { get; set; }

	public bool EnableStopAtConstructedRank { get; set; }

	public string StopAtConstructedRank { get; set; } = "Legend";

	public bool EnableStopAtLegendRank { get; set; }

	public int StopAtLegendRank { get; set; } = 30000;

	public bool EnableStopAtGold { get; set; }

	public int StopAtGold { get; set; } = 1500;

	public bool EnableNeteaseBoxBattlegroundsAutoRecovery { get; set; }

	public bool EnableNeteaseBoxConstructedAutoRecovery { get; set; }

	public bool EnableNeteaseConstructedStallConcedeProtection { get; set; } = true;

	public bool? EnableHumanizedAutomation { get; set; }

	public bool EnableStrongAiHumanizedPacing { get; set; } = true;

	public bool EnableAi3BoxSamplingWait { get; set; } = true;

	public int Ai3BoxSamplingWaitMs { get; set; } = 1200;

	public bool HumanizedAutomationEnabled => EnableHumanizedAutomation ?? EnableStrongAiHumanizedPacing;

	public int NeteaseBoxBattlegroundsRecoveryCooldownSeconds { get; set; } = 120;

	public int NeteaseBoxConstructedRecoveryCooldownSeconds { get; set; } = 120;

	public int NeteaseBoxBattlegroundsStallTimeoutSeconds { get; set; } = 30;

	public int NeteaseBoxConstructedStallTimeoutSeconds { get; set; } = 15;

	public int NeteaseBoxConstructedMaxRecoveryAttempts { get; set; } = 3;

	public int MatchmakingTimeoutMinutes { get; set; } = 2;

	public bool EnableClientDisconnectAutoRecovery { get; set; } = true;

	public int ClientDisconnectRecoveryDelaySeconds { get; set; } = 30;

	public bool WriteActions { get; set; } = true;

	public bool DryRun { get; set; }

	public bool AllowBuy { get; set; } = true;

	public bool AllowSell { get; set; } = true;

	public bool AllowSpells { get; set; } = true;

	public bool AllowUpgrade { get; set; } = true;

	public bool PrioritizeTavernUpgrade { get; set; } = true;

	public bool AllowDiscover { get; set; } = true;

	public bool AutoEndTurn { get; set; }

	public bool SpendAllGold { get; set; } = true;

	public bool AutoNavigateToBattlegrounds { get; set; } = true;

	public bool AutoClaimRewardTrack { get; set; } = true;

	public bool AutoManageQuests { get; set; } = true;

	public bool KeepFriendlyChallengeQuest { get; set; }

	public bool TrackExpansionCollection { get; set; }

	public bool AutoClaimAchievements { get; set; } = true;

	public bool AutoContinueJourney { get; set; }

	public bool ShrinkHearthstoneWindowOnLaunch { get; set; }

	public bool EnableSoftwareAutoUpdate { get; set; } = false;

	public bool InstallSoftwareUpdatesAutomatically { get; set; }

	public bool EnableBattleNetMaintenance { get; set; } = true;

	public bool StartWithWindows { get; set; } = true;

	public bool DisableBepInExSharedDiskLogging { get; set; }

	public bool EnableProcessUserUiExecution { get; set; }

	public bool EnableHumanizedVisuals { get; set; } = true;

	public bool EnableOpponentEmoteReply { get; set; } = true;

	public string OpponentEmoteReplyType { get; set; } = "THANKS";

	public double OpponentEmoteReplyMinSeconds { get; set; } = 1.1;

	public double OpponentEmoteReplyMaxSeconds { get; set; } = 2.6;

	public bool CaptureHearthstoneTraffic
	{
		get
		{
			return false;
		}
		init
		{
		}
	}

	public string HearthstoneTrafficDatabasePath { get; set; } = "";

	public bool EnableReconnectDiagnostics { get; set; }

	public bool EnableStrongAiDiagnostics { get; set; }

	public bool EnableNeteaseBoxLegendRankPatch { get; set; }

	public bool EnableBattlegroundsQuickCombat { get; set; }

	public bool EnableBattlegroundsTimeGear { get; set; }

	public decimal BattlegroundsTimeGearMultiplier { get; set; } = 2.0m;

	public bool EnableBattlegroundsScoreControl { get; set; }

	public bool EnableBattlegroundsTopFourConcede { get; set; }

	public bool IncludeStandardDecksInWildDropdown { get; set; }

	public int BattlegroundsScoreTarget { get; set; } = 6000;

	public bool ExecuteExternalAutomation { get; set; } = true;

	public bool UseUnityBridgeState { get; set; } = true;

	public string UnityBridgePipeName { get; set; } = "HsAuto.UnityBridge";

	public int UnityBridgeProcessId { get; set; }

	public int TargetTavernTier { get; set; } = 6;

	public int MinimumGoldAfterUpgrade { get; set; }

	public int MinimumGoldAfterBuy { get; set; }

	public string StrategyName { get; set; } = "BuiltInHeuristic";

	public string? HttpStrategyEndpoint { get; set; }

	public bool ConstructedEnabled { get; set; }

	public string ConstructedFormat { get; set; } = "Standard";

	public string ConstructedDeckName { get; set; } = "";

	public int? ConstructedDeckIndex { get; set; }

	public string ConstructedStrategyName { get; set; } = "BuiltInConstructedBasic";

	public string ArenaStrategyName { get; set; } = "NeteaseBoxArena";

	public bool ConstructedDryRun { get; set; }

	public bool ConstructedAutoQueue { get; set; } = true;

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

	public Dictionary<string, AccountModeRuntimeSettings> AccountModeSettings { get; set; } = new Dictionary<string, AccountModeRuntimeSettings>(StringComparer.Ordinal);

	public bool NewcomerTutorialEnabled { get; set; }

	public bool AutoNavigateToConstructed { get; set; } = true;

	public bool AutoNavigateToArena { get; set; } = true;

	public string AutomationProfilePath { get; set; } = "automation-profile.json";

	public bool EnableRunSchedule { get; set; } = true;

	public bool AutoStartWithinSchedule { get; set; }

	public string[] ScheduleArmedAccountIds { get; set; } = Array.Empty<string>();

	public string[] AccountGridColumnOrder { get; set; } = Array.Empty<string>();

	public string RunStartTime { get; set; } = "08:00:00";

	public string RunEndTime { get; set; } = "23:00:00";

	public bool EnableWatchdog { get; set; } = true;

	public int WatchdogHeartbeatTimeoutSeconds { get; set; } = 240;

	public int WatchdogRepeatedLoopLimit { get; set; } = 60;

	public const int CurrentSettingsMigrationVersion = 2;

	public const int DefaultAi3BoxSamplingWaitMs = 1200;

	public const int MaximumAi3BoxSamplingWaitMs = 2000;

	public const int DefaultNeteaseBoxRecoveryCooldownSeconds = 120;

	public const int MinimumNeteaseBoxRecoveryCooldownSeconds = 15;

	public const int MaximumNeteaseBoxRecoveryCooldownSeconds = 3600;

	public const int DefaultNeteaseBoxBattlegroundsStallTimeoutSeconds = 30;

	public const int DefaultNeteaseBoxConstructedStallTimeoutSeconds = 15;

	public const int MinimumNeteaseBoxStallTimeoutSeconds = 5;

	public const int MaximumNeteaseBoxStallTimeoutSeconds = 300;

	public const int DefaultNeteaseBoxConstructedMaxRecoveryAttempts = 3;

	public const int MinimumNeteaseBoxConstructedMaxRecoveryAttempts = 1;

	public const int MaximumNeteaseBoxConstructedMaxRecoveryAttempts = 10;

	public const int DefaultNeteaseBoxLowWinRateConcedeThresholdPercent = 10;

	public const int MinimumNeteaseBoxLowWinRateConcedeThresholdPercent = 1;

	public const int MaximumNeteaseBoxLowWinRateConcedeThresholdPercent = 100;

	public const int DefaultClientDisconnectRecoveryDelaySeconds = 30;

	public const int MinimumClientDisconnectRecoveryDelaySeconds = 5;

	public const int MaximumClientDisconnectRecoveryDelaySeconds = 3600;

	public const int DefaultConstructedWinsBeforeConcede = 1;

	public const int DefaultConstructedConcedesAfterWins = 1;

	public const int MinimumConstructedWinConcedeCount = 1;

	public const int MaximumConstructedWinConcedeCount = 999;

	public const string DefaultChannelPrefix = "HsAutoBattlegrounds";

	public const int DefaultBattlegroundsMaxMatchMinutes = 50;

	public const int DefaultConstructedMaxMatchMinutes = 20;
}
