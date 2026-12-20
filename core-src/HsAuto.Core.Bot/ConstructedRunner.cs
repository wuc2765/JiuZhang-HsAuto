using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Automation;
using HsAuto.Core.Configuration;
using HsAuto.Core.Models;
using HsAuto.Core.Monitoring;
using HsAuto.Core.Statistics;
using HsAuto.Core.Strategy;

namespace HsAuto.Core.Bot;

public sealed class ConstructedRunner
{
	private sealed record PendingCoinResolution(string MatchId, int Turn, string SourceEntityId, int ManaBefore, DateTimeOffset Deadline, bool WaitLogged);

	private sealed record PendingLocationResolution(string MatchId, int Turn, string SourceEntityId, DateTimeOffset Deadline, bool WaitLogged);

	private sealed record PendingSpellburstResolution(string MatchId, int Turn, string SourceEntityId, int MinimumHandCount, DateTimeOffset Deadline, bool WaitLogged);

	private sealed record PendingChoiceResolution(string MatchId, int Turn, string SourceEntityId, DateTimeOffset Deadline, bool WaitLogged);

	private sealed record PendingCardPlayResolution(string MatchId, int Turn, ConstructedAction Action, ConstructedGameState BeforeState, DateTimeOffset Deadline, bool WaitLogged);

	private sealed record PendingAttackResolution(string MatchId, int Turn, ConstructedAction Action, ConstructedGameState BeforeState, DateTimeOffset Deadline, bool WaitLogged);

	private sealed record PendingEndTurnResolution(string MatchId, int Turn, DateTimeOffset Deadline, bool WaitLogged);

	private sealed record FailedSourceState(string SourceEntityId, int Count, bool Suppressed);

	private readonly TimeProvider _recoveryClock;

	private const int MaxFailedSourceAttemptsBeforeSuppression = 2;

	internal const int BuiltInBasicPollIntervalMs = 450;

	internal const int BuiltInBasicActionDelayMinimumMs = 260;

	internal const int BuiltInBasicActionDelayMaximumMs = 520;

	internal const int BuiltInBasicEndTurnDelayMinimumMs = 180;

	internal const int BuiltInBasicEndTurnDelayMaximumMs = 360;

	internal const int BuiltInBasicChoiceDelayMinimumMs = 900;

	internal const int BuiltInBasicChoiceDelayMaximumMs = 1500;

	internal const int DefaultChoicePromptWaitSeconds = 7;

	private bool _isActiveGameplay;

	private IConstructedNavigator? _navigator;

	private MatchmakingActivityState _matchmakingActivityState;

	public Func<CancellationToken, Task>? MainMenuStable { get; set; }

	public Func<Action<string>, CancellationToken, Task>? AnniversaryRewardClaim { get; set; }

	public Func<ConstructedFormat, string, CancellationToken, Task>? DefaultDeckSelected { get; set; }

	public bool AutomaticDeckSelectionEnabled { get; set; }

	public IReadOnlyList<ConstructedRotationDeck> PresetDecks { get; set; } = Array.Empty<ConstructedRotationDeck>();

	public Func<ConstructedFormat, string, CancellationToken, Task>? PresetDeckSelected { get; set; }

	public Func<CancellationToken, Task<ApprenticeGraduationResult>>? ApprenticeGraduationCheck { get; set; }

	public BotRunSnapshot Snapshot { get; private set; } = BotRunSnapshot.Empty;

	public event Action<string>? Log;

	public event Action<UnityBridgeCallTiming>? BridgeCallCompleted;

	public event Action<BotRunSnapshot>? SnapshotChanged;

	internal event Action<ConstructedGameState>? StateObserved;

	public event Action<string>? FatalError;

	public event Action<ConstructedGameResult>? GameCompleted;

	public event Action<CompletedGameSummary>? MatchCompleted;

	public event Action<CompletedGameSummary>? MatchExperienceUpdated;

	public event Action? ConstructedLobbyEntered;

	public event Action? NewcomerTutorialCompleted;

	public event Action<string>? TerminalRecoveryCompleted;

	public event Action<string>? AccountAutoRunDisableRequested;

	public ConstructedRunner()
		: this(TimeProvider.System)
	{
	}

	internal ConstructedRunner(TimeProvider recoveryClock)
	{
		_recoveryClock = recoveryClock;
	}

	public async Task RunAsync(BotSettings botSettings, IConstructedStrategy strategy, CancellationToken cancellationToken, Func<ConstructedSettings>? settingsProvider = null, Func<CancellationToken, Task<string?>>? postGameRunLimitCheck = null, Func<UnityBridgeClient, IConstructedNavigator?>? navigatorFactory = null, Func<ConstructedSettings, CancellationToken, Task<MatchStartPreflightResult>>? beforeMatchStartCheck = null, Func<MatchStartPreflightResult?>? beforeQueuePreparationCheck = null)
	{
		_isActiveGameplay = false;
		_matchmakingActivityState = MatchmakingActivityState.NotMatching;
		ConstructedSettings constructedSettings = ConstructedSettings.FromBotSettings(botSettings);
		bool isArenaStrategy = string.Equals(strategy.Name, "NeteaseBoxArena", StringComparison.OrdinalIgnoreCase) || string.Equals(strategy.Name, "NeteaseDirectArena", StringComparison.OrdinalIgnoreCase) || string.Equals(strategy.Name, "NeteaseNativeArena", StringComparison.OrdinalIgnoreCase);
		bool flag = strategy.Name == "NeteaseFileConstructed";
		bool isNeteaseConstructedStrategy = flag || string.Equals(strategy.Name, "NeteaseNativeConstructed", StringComparison.OrdinalIgnoreCase) || string.Equals(strategy.Name, "NeteaseBoxConstructed", StringComparison.OrdinalIgnoreCase) || string.Equals(strategy.Name, "NeteaseDirectConstructed", StringComparison.OrdinalIgnoreCase);
		bool isNeteaseBoxStrategy = isNeteaseConstructedStrategy | isArenaStrategy;
		bool isNativeArenaStrategy = strategy is NeteaseNativeArenaStrategy;
		bool supportsStallProtection = isNeteaseConstructedStrategy | isNativeArenaStrategy;
		bool isNeteaseDirectStrategy = (flag || string.Equals(strategy.Name, "NeteaseNativeConstructed", StringComparison.OrdinalIgnoreCase) || string.Equals(strategy.Name, "NeteaseDirectConstructed", StringComparison.OrdinalIgnoreCase) || string.Equals(strategy.Name, "NeteaseDirectArena", StringComparison.OrdinalIgnoreCase)) | isNativeArenaStrategy;
		bool isBuiltInBasicStrategy = string.Equals(strategy.Name, "BuiltInConstructedBasic", StringComparison.OrdinalIgnoreCase);
		constructedSettings = ApplyStrategyRuntimeProfile(constructedSettings, strategy.Name);
		Func<ConstructedSettings> runtimeSettingsProvider = ((settingsProvider != null) ? ((Func<ConstructedSettings>)(() => ApplyStrategyRuntimeProfile(settingsProvider(), strategy.Name))) : settingsProvider);
		bool newcomerControlBoardStrategyActive = false;
		DateTimeOffset startedAt = DateTimeOffset.Now;
		HumanizedDelayModel humanizedDelayModel = new HumanizedDelayModel();
		HumanizedPacingTelemetry humanizedTelemetry = new HumanizedPacingTelemetry();
		if (!botSettings.UseUnityBridgeState)
		{
			throw new InvalidOperationException("传统对战当前需要启用 UnityBridge。");
		}
		UnityBridgeClient unityClient = new UnityBridgeClient(botSettings.UnityBridgePipeName);
		UnityBridgeClient unityBridgeClient;
		if (!flag)
		{
			unityBridgeClient = unityClient;
		}
		else
		{
			unityBridgeClient = new UnityBridgeClient(botSettings.UnityBridgePipeName);
			UnityBridgeClient unityBridgeClient2 = unityBridgeClient;
			if (botSettings.UnityBridgeProcessId <= 0)
			{
				throw new InvalidOperationException("4.0 缺少绑定的炉石进程。");
			}
			unityBridgeClient2.MatchFileProcessId = botSettings.UnityBridgeProcessId;
		}
		UnityBridgeClient client = unityBridgeClient;
		UnityBridgeConstructedGameStateReader reader = new UnityBridgeConstructedGameStateReader(client, constructedSettings.Format, null, isNeteaseConstructedStrategy | isNativeArenaStrategy, strategy is NeteaseNativeConstructedStrategy);
		unityClient.CaptureStateReadDetails = ((strategy is NeteaseNativeConstructedStrategy) | isNativeArenaStrategy) && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HSAUTO_AI3_CAPTURE_DIRECTORY"));
		IConstructedNavigator navigator = null;
		bool flag2 = ((navigatorFactory != null) ? botSettings.AutoNavigateToArena : botSettings.AutoNavigateToConstructed);
		if (botSettings.ExecuteExternalAutomation & flag2)
		{
			IConstructedNavigator constructedNavigator = navigatorFactory?.Invoke(unityClient);
			if (constructedNavigator == null)
			{
				if (!botSettings.NewcomerTutorialEnabled)
				{
					IConstructedNavigator constructedNavigator2 = new HearthstoneConstructedNavigator(unityClient, (botSettings.UnityBridgeProcessId > 0) ? new int?(botSettings.UnityBridgeProcessId) : ((int?)null), TimeSpan.FromMinutes(Math.Clamp(botSettings.MatchmakingTimeoutMinutes, 1, 60)), IsMainlandRegion(botSettings.HearthstoneRegion), () => constructedSettings.EnableHumanizedAutomation);
					constructedNavigator = constructedNavigator2;
				}
				else
				{
					IConstructedNavigator constructedNavigator2 = new HearthstoneNewcomerTutorialNavigator(unityClient, (botSettings.UnityBridgeProcessId > 0) ? new int?(botSettings.UnityBridgeProcessId) : ((int?)null), TimeSpan.FromMinutes(2.0), IsMainlandRegion(botSettings.HearthstoneRegion));
					constructedNavigator = constructedNavigator2;
				}
			}
			navigator = constructedNavigator;
		}
		if (navigator is HearthstoneConstructedNavigator hearthstoneConstructedNavigator)
		{
			hearthstoneConstructedNavigator.MainMenuStable = MainMenuStable;
			hearthstoneConstructedNavigator.AnniversaryRewardClaim = AnniversaryRewardClaim;
			hearthstoneConstructedNavigator.DefaultDeckSelected = DefaultDeckSelected;
			hearthstoneConstructedNavigator.PresetDecks = PresetDecks;
			hearthstoneConstructedNavigator.PresetDeckSelected = PresetDeckSelected;
			hearthstoneConstructedNavigator.AutomaticDeckSelectionEnabled = AutomaticDeckSelectionEnabled && !botSettings.NewcomerTutorialEnabled;
		}
		if (navigator is HearthstoneNewcomerTutorialNavigator hearthstoneNewcomerTutorialNavigator)
		{
			hearthstoneNewcomerTutorialNavigator.ApprenticeGraduationCheck = ApprenticeGraduationCheck;
		}
		if (navigator is HearthstoneArenaNavigator hearthstoneArenaNavigator)
		{
			hearthstoneArenaNavigator.MainMenuStable = MainMenuStable;
			hearthstoneArenaNavigator.AnniversaryRewardClaim = AnniversaryRewardClaim;
		}
		_navigator = navigator;
		StartupMatchmakingRecoveryTracker startupMatchmakingRecoveryTracker = ((navigator == null) ? null : new StartupMatchmakingRecoveryTracker(startedAt));
		bool startupMatchmakingTimeoutLogged = false;
		NewcomerMatchEntryRecoveryTracker newcomerEntryRecovery = ((navigator != null && botSettings.NewcomerTutorialEnabled) ? new NewcomerMatchEntryRecoveryTracker(startedAt) : null);
		bool newcomerEntryTimeoutLogged = false;
		ArenaMatchEntryRecoveryTracker arenaEntryRecovery = (isArenaStrategy ? new ArenaMatchEntryRecoveryTracker(TimeSpan.FromMinutes(Math.Clamp(botSettings.MatchmakingTimeoutMinutes, 1, 60))) : null);
		bool arenaEntryTimeoutLogged = false;
		ConstructedFlowRecoveryTracker flowRecovery = new ConstructedFlowRecoveryTracker(!isArenaStrategy && !botSettings.NewcomerTutorialEnabled);
		flowRecovery.Log += LogMessage;
		IConstructedTerminalStateProvider terminalProvider = strategy as IConstructedTerminalStateProvider;
		string lastFlowRecoveryStatus = null;
		ConstructedActionExecutor executor = ((botSettings.ExecuteExternalAutomation && !constructedSettings.DryRun) ? new ConstructedActionExecutor(client, reader) : null);
		ConstructedConcedePolicy concedePolicy = new ConstructedConcedePolicy();
		NeteaseConstructedStallConcedeTracker stallConcedeTracker = new NeteaseConstructedStallConcedeTracker();
		stallConcedeTracker.SetEnabled(constructedSettings.EnableNeteaseStallConcedeProtection & supportsStallProtection);
		bool hasObservedActiveMatchThisRun = false;
		bool ignoredSettledResultLogged = false;
		ConstructedGameState lastActiveMatchState = null;
		ConstructedMatchEpochTracker matchEpoch = new ConstructedMatchEpochTracker();
		PostGameMatchmakingRecoveryTracker postGameRecoveryTracker = new PostGameMatchmakingRecoveryTracker(botSettings.NewcomerTutorialEnabled ? new TimeSpan?(TimeSpan.FromMinutes(2.0)) : ((TimeSpan?)null));
		bool postGameTimeoutLogged = false;
		MatchExperienceTracker experienceTracker;
		string pendingPostGameRunLimitKey;
		long lastSequence;
		string postGameRunLimitCheckedKey;
		using (HearthstoneForegroundGuard foregroundGuard = ((botSettings.ExecuteExternalAutomation && botSettings.UnityBridgeProcessId > 0) ? new HearthstoneForegroundGuard(botSettings.UnityBridgeProcessId) : null))
		{
			experienceTracker = new MatchExperienceTracker((CompletedGameSummary summary) =>
			{
				MatchCompleted?.Invoke(summary);
			}, (CompletedGameSummary summary) =>
			{
				MatchExperienceUpdated?.Invoke(summary);
			});
			unityClient.MatchExperienceReceived += experienceTracker.Observe;
			reader.Log += LogMessage;
			if (navigator != null)
			{
				navigator.Log += LogMessage;
				navigator.GameCompleted += (ConstructedGameResult result2) =>
				{
					RecordGameResult(result2, "结算导航");
				};
				if (navigator is HearthstoneConstructedNavigator hearthstoneConstructedNavigator2)
				{
					hearthstoneConstructedNavigator2.ConstructedLobbyEntered += () =>
					{
						ConstructedLobbyEntered?.Invoke();
					};
					hearthstoneConstructedNavigator2.BeforeMatchStartCheck = beforeMatchStartCheck;
					hearthstoneConstructedNavigator2.BeforeQueuePreparationCheck = beforeQueuePreparationCheck;
				}
			}
			if (executor != null)
			{
				executor.Log += LogMessage;
				executor.AllowLegacyEndTurnObjectFallback = UsesLegacyEndTurnObjectFallback(strategy.Name);
			}
			if (strategy is IInitializableConstructedStrategy initializableConstructedStrategy)
			{
				initializableConstructedStrategy.Log += LogMessage;
				try
				{
					await initializableConstructedStrategy.InitializeAsync(new ConstructedStrategyRuntimeContext(botSettings.UnityBridgeProcessId, botSettings.UnityBridgePipeName), cancellationToken);
				}
				catch (Exception ex) when (!(ex is OperationCanceledException) && !MemoryFailure.Is(ex))
				{
					LogMessage("传统策略初始化失败：" + ex.Message);
					PublishSnapshot(startedAt, -1L, "传统策略无法启动，脚本已停止");
					FatalError?.Invoke(ex.Message);
					return;
				}
			}
			if (foregroundGuard != null)
			{
				foregroundGuard.Log += (string text13) =>
				{
					LogMessage("前台守卫：" + text13);
				};
				foregroundGuard.Start(cancellationToken);
			}
			unityClient.CallCompleted += (UnityBridgeCallTiming timing) =>
			{
				if (_isActiveGameplay && timing.StateBuildMs.HasValue && timing.Elapsed.TotalMilliseconds >= 150.0 && strategy is NeteaseNativeConstructedStrategy neteaseNativeConstructedStrategy)
				{
					neteaseNativeConstructedStrategy.RecordBridgeTiming(timing);
				}
				if (_isActiveGameplay && timing.StateBuildMs.HasValue && timing.Elapsed.TotalMilliseconds >= 150.0 && strategy is NeteaseNativeArenaStrategy neteaseNativeArenaStrategy)
				{
					neteaseNativeArenaStrategy.RecordBridgeTiming(timing);
				}
				BridgeCallCompleted?.Invoke(timing);
				if (timing.Elapsed.TotalMilliseconds >= 150.0 || (!timing.Ok && !string.Equals(timing.Command, "ping", StringComparison.OrdinalIgnoreCase)))
				{
					LogMessage($"UnityBridge 请求 {timing.Command} 耗时 {timing.Elapsed.TotalMilliseconds:0}ms" + (timing.Ok ? "" : ("，错误：" + timing.Error)));
				}
			};
			DateTimeOffset nextNavigationAttempt = DateTimeOffset.MinValue;
			DateTimeOffset lastGameplayObserved = DateTimeOffset.MinValue;
			bool initialGameplayProbeCompleted = false;
			UnityBridgeConstructedObservedState pendingInitialStateRead = null;
			string lastStateLogKey = null;
			DateTimeOffset lastStateLogAt = DateTimeOffset.MinValue;
			string lastDecisionLogKey = null;
			DateTimeOffset lastDecisionLogAt = DateTimeOffset.MinValue;
			lastSequence = -1L;
			Dictionary<string, FailedSourceState> failedSourceStates = new Dictionary<string, FailedSourceState>(StringComparer.OrdinalIgnoreCase);
			ConstructedTurnPlanTracker planTracker = new ConstructedTurnPlanTracker();
			ConstructedHumanizedPacingScheduler humanizedPacing = new ConstructedHumanizedPacingScheduler(null, null, humanizedDelayModel, isNeteaseDirectStrategy);
			ConstructedTurnStartGate turnStartGate = new ConstructedTurnStartGate();
			PendingCoinResolution pendingCoinResolution = null;
			PendingLocationResolution pendingLocationResolution = null;
			PendingSpellburstResolution pendingSpellburstResolution = null;
			PendingCardPlayResolution pendingCardPlayResolution = null;
			PendingChoiceResolution pendingChoiceResolution = null;
			PendingAttackResolution pendingAttackResolution = null;
			PendingEndTurnResolution pendingEndTurnResolution = null;
			bool automaticConcedeSubmitted = false;
			AutomaticConcedeDelayGate automaticConcedeDelay = new AutomaticConcedeDelayGate();
			string strategyConcedeSubmittedMatchId = null;
			string usedLocationMatchId = null;
			int usedLocationTurn = int.MinValue;
			HashSet<string> usedLocationSourceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			string delayedChoicePromptKey = null;
			DateTimeOffset delayedChoicePromptSince = DateTimeOffset.MinValue;
			bool delayedChoicePromptLogged = false;
			int delayedBasicChoiceSettleDelayMs = 0;
			string turnStartWaitLogKey = null;
			postGameRunLimitCheckedKey = null;
			pendingPostGameRunLimitKey = null;
			LogMessage(isArenaStrategy ? ("当前运行模式：" + (string.Equals(botSettings.RunMode, "ArenaUnderground", StringComparison.OrdinalIgnoreCase) ? "地下竞技场" : "地上竞技场") + "，策略 " + ArenaStrategyCatalog.Display(strategy.Name)) : ("当前运行模式：传统对战，格式 " + FormatLabel(constructedSettings.Format) + "，策略 " + FormatStrategyName(strategy.Name)));
			LogMessage((reader.CardDatabaseCount > 0) ? $"HDT 卡牌数据库已加载：{reader.CardDatabaseCount} 张，来源 {reader.CardDatabaseSourcePath}" : ("HDT 卡牌数据库不可用，将仅使用客户端实时字段：" + reader.CardDatabaseLoadError));
			if (!isArenaStrategy)
			{
				LogMessage(string.IsNullOrWhiteSpace(constructedSettings.DeckName) ? $"传统套牌：按索引 {constructedSettings.DeckIndex.GetValueOrDefault() + 1} 选择" : ("传统套牌：" + constructedSettings.DeckName));
			}
			LogMessage(constructedSettings.DryRun ? ((isArenaStrategy ? "竞技场" : "传统") + "演练已启用，仅输出动作，不实际操作。") : ((isArenaStrategy ? "竞技场" : "传统") + "动作执行已启用。"));
			LogMessage(constructedSettings.AutoQueue ? "对局结束后会自动继续下一局。" : "对局结束后不会自动继续下一局。");
			LogMessage(constructedSettings.EnableHumanizedAutomation ? "最强AI拟人已开启，按可选动作和已用决策时间调整节奏。换牌和攻击不增加思考等待，烧绳立即放行。" : "最强AI拟人未生效：保持当前策略原动作执行路径。");
			if (isBuiltInBasicStrategy)
			{
				LogMessage($"传统基础已启用稳定随机节奏：思考层级固定为 1，仅做单步决策；动作后随机等待 {260}~{520}ms，结束回合等待 {180}~{360}ms，" + "烧绳时立即放行，且继续等待局面与客户端合法选项稳定后再执行下一步。");
			}
			if (!isArenaStrategy)
			{
				LogMessage(constructedSettings.AutoConcede ? "传统自动投降已启用：双方英雄出现后随机等待 1~3 秒投降。" : "传统自动投降未启用。");
				LogMessage(constructedSettings.WinThenConcede ? $"传统赢 {constructedSettings.WinsBeforeConcede} 投 {constructedSettings.ConcedesAfterWins} 已启用：累计获胜后，后续对应局数会在双方英雄出现后随机等待 1~3 秒投降。" : "传统赢N投M未启用。");
				ConstructedRunner constructedRunner = this;
				string message;
				if (constructedSettings.EnableNeteaseBoxLowWinRateAutoConcede)
				{
					message = (isNeteaseDirectStrategy ? $"最强AI2.0低胜率投降已启用：前3个我方回合不检查，从第4个我方回合抽牌完成起持续检查推荐附带胜率，低于 {constructedSettings.NeteaseBoxLowWinRateConcedeThresholdPercent}% 立即投降；缺失时最多重试两次，每个我方回合补充请求总计不超过1秒。" : $"最强AI低胜率投降已启用：我方达到 4 费后检查盒子最新胜率；低于 {constructedSettings.NeteaseBoxLowWinRateConcedeThresholdPercent}% 时立即投降，不额外随机等待；忽略过期结果。");
				}
				else
				{
					message = "最强AI低胜率投降未启用。";
				}
				constructedRunner.LogMessage(message);
				LogMessage((constructedSettings.EnableNeteaseStallConcedeProtection & isNeteaseConstructedStrategy) ? "最强AI卡住烧绳投降保护已启用：整回合无成功操作且推荐/鉴权故障持续到烧绳，或推荐动作执行失败未恢复且已烧绳时投降；正常连续操作自然烧绳不触发。连续 3 局因此投降会停止本账号脚本并关闭自动运行。" : "最强AI卡住烧绳投降保护未启用。");
			}
			string status = strategy.Name;
			if ((status == "NeteaseDirectArena" || status == "NeteaseNativeArena") ? true : false)
			{
				LogMessage(constructedSettings.EnableArenaAi2LowWinRateAutoConcede ? $"{ArenaStrategyCatalog.Display(strategy.Name)}竞技场低胜率投降已启用：前3个我方回合不检查，从第4回合抽牌完成后低于 {constructedSettings.ArenaAi2LowWinRateConcedeThresholdPercent}% 投降。" : (ArenaStrategyCatalog.Display(strategy.Name) + "竞技场低胜率投降未启用。"));
			}
			bool result = default;
			while (!cancellationToken.IsCancellationRequested)
			{
				constructedSettings = RefreshConstructedSettings(runtimeSettingsProvider, constructedSettings, reader, ref nextNavigationAttempt);
				constructedSettings = ApplyStrategyRuntimeProfile(constructedSettings, strategy.Name);
				bool humanizedPacingEnabled = constructedSettings.EnableHumanizedAutomation;
				stallConcedeTracker.SetEnabled(constructedSettings.EnableNeteaseStallConcedeProtection & supportsStallProtection);
				DateTimeOffset now = DateTimeOffset.Now;
				flowRecovery.ObserveNavigation(navigator?.MatchStartRequestSequence ?? 0, navigator?.MatchmakingActivityState ?? MatchmakingActivityState.NotMatching, navigator?.PostGamePending ?? false, _recoveryClock.GetUtcNow(), terminalProvider?.AuthoritativeTerminalState);
				if (PublishFlowRecoveryIfExpired())
				{
					await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
					continue;
				}
				if (navigator != null && constructedSettings.AutoQueue && navigator.PostGamePending)
				{
					postGameRecoveryTracker.ObserveGameOver(now, navigator.MatchmakingObservationSequence, navigator.PostGameTransitionProgressSequence);
				}
				if ((navigator != null) & isArenaStrategy)
				{
					postGameRecoveryTracker.ObservePostGameTransitionProgress(now, navigator.PostGameTransitionProgressSequence);
				}
				if (navigator != null && postGameRecoveryTracker.ObserveNextMatchProgress(enteredMatchmakingOrGameplay: false, navigator.MatchmakingObservationSequence))
				{
					postGameTimeoutLogged = false;
				}
				if (navigator != null && constructedSettings.AutoQueue && postGameRecoveryTracker.TryGetTimedOutElapsed(now, out var elapsed))
				{
					string text = "赛后卡死请求恢复：传统对战结算后 " + HearthstoneMatchmakingMonitor.FormatElapsed(elapsed) + " 仍未进入下一局匹配，重启炉石客户端和脚本";
					if (!postGameTimeoutLogged)
					{
						postGameTimeoutLogged = true;
						LogMessage(text);
					}
					PublishSnapshot(startedAt, lastSequence, text);
					await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
					continue;
				}
				if (startupMatchmakingRecoveryTracker != null)
				{
					if (isArenaStrategy && !startupMatchmakingRecoveryTracker.MatchmakingStarted)
					{
						startupMatchmakingRecoveryTracker.ObservePreMatchProgress(now, navigator.PostGameTransitionProgressSequence);
					}
					TimeSpan elapsed2;
					if (navigator.MatchStartRequestSequence > 0 || navigator.MatchmakingObservationSequence > 0)
					{
						startupMatchmakingRecoveryTracker.ObserveMatchmakingStarted();
					}
					else if (startupMatchmakingRecoveryTracker.TryGetTimedOutElapsed(now, out elapsed2))
					{
						string text2 = $"{"启动匹配超时请求恢复"}：传统对战脚本启动 {HearthstoneMatchmakingMonitor.FormatElapsed(elapsed2)} " + "后仍未提交进入对局匹配，重启炉石客户端和脚本";
						if (!startupMatchmakingTimeoutLogged)
						{
							startupMatchmakingTimeoutLogged = true;
							LogMessage(text2);
						}
						PublishSnapshot(startedAt, lastSequence, text2);
						await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
						continue;
					}
				}
				if (constructedSettings.AutoQueue && newcomerEntryRecovery != null && newcomerEntryRecovery.TryGetTimedOutElapsed(now, out var elapsed3))
				{
					string text3 = "新手进局超时请求恢复：新手流程已连续 " + HearthstoneMatchmakingMonitor.FormatElapsed(elapsed3) + " 未进入实际对局，重启本账号炉石客户端和脚本";
					if (!newcomerEntryTimeoutLogged)
					{
						newcomerEntryTimeoutLogged = true;
						LogMessage(text3);
					}
					PublishSnapshot(startedAt, lastSequence, text3);
					await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
					continue;
				}
				TimeSpan elapsed4;
				bool flag6;
				if (navigator != null && now >= nextNavigationAttempt)
				{
					bool skipNavigationForInitialGameplay = false;
					if (!initialGameplayProbeCompleted)
					{
						initialGameplayProbeCompleted = true;
						try
						{
							pendingInitialStateRead = await reader.ReadAsync(cancellationToken);
							if (ShouldTrackMatchTimer(pendingInitialStateRead.State) && !(navigator is HearthstoneNewcomerTutorialNavigator { InitialTutorialProbePending: not false }))
							{
								lastGameplayObserved = now;
								_isActiveGameplay = true;
								_matchmakingActivityState = MatchmakingActivityState.NotMatching;
								nextNavigationAttempt = now.AddSeconds(30.0);
								skipNavigationForInitialGameplay = true;
								LogMessage("启动接管检测到传统对战正在进行，已跳过全部菜单导航查找。");
							}
						}
						catch (Exception ex2) when (!(ex2 is OperationCanceledException) && !MemoryFailure.Is(ex2))
						{
							LogMessage("启动传统对局探测不可用，继续常规导航：" + ex2.Message);
						}
					}
					if (!skipNavigationForInitialGameplay)
					{
						bool flag3 = now - lastGameplayObserved < TimeSpan.FromSeconds(90.0);
						bool flag4 = navigator is HearthstoneNewcomerTutorialNavigator hearthstoneNewcomerTutorialNavigator3 && hearthstoneNewcomerTutorialNavigator3.RequiresFrequentActiveProbe;
						TimeSpan timeSpan;
						if (flag3)
						{
							timeSpan = (flag4 ? TimeSpan.FromSeconds(2.0) : TimeSpan.FromSeconds(30.0));
						}
						else
						{
							timeSpan = (botSettings.NewcomerTutorialEnabled ? TimeSpan.FromSeconds(2.0) : TimeSpan.FromSeconds(6.0));
						}
						nextNavigationAttempt = now.Add(timeSpan);
						try
						{
							using (CancellationTokenSource entryDeadline = ((!constructedSettings.AutoQueue) ? null : newcomerEntryRecovery?.CreateNavigationDeadlineCancellation(now, cancellationToken)))
							{
								CancellationToken cancellationToken2 = entryDeadline?.Token ?? cancellationToken;
								using CancellationTokenSource flowDeadline = flowRecovery.CreateDeadline(_recoveryClock.GetUtcNow(), constructedSettings.MaxMatchMinutes, cancellationToken2);
								using CancellationTokenSource navigationDeadline = postGameRecoveryTracker.CreateNavigationDeadlineCancellation(now, flowDeadline?.Token ?? cancellationToken2);
								CancellationToken cancellationToken3 = navigationDeadline?.Token ?? flowDeadline?.Token ?? cancellationToken2;
								bool flag5;
								if (flowRecovery.WaitingForTerminal)
								{
									flag5 = await navigator.TryAdvanceTerminalSettlementAsync(constructedSettings, cancellationToken3);
								}
								else
								{
									flag6 = ((!flag3) ? (await navigator.TryPrepareConstructedAsync(constructedSettings, cancellationToken3)) : (await navigator.TryRecoverDisconnectedClientOnlyAsync(cancellationToken3)));
									flag5 = flag6;
								}
								bool navigationChanged = flag5;
								string text4 = await CheckPendingPostGameRunLimitsAsync();
								if (!string.IsNullOrWhiteSpace(text4))
								{
									string text5 = "已按运行限制停止脚本：" + text4;
									LogMessage(text5);
									PublishSnapshot(startedAt, lastSequence, text5);
									break;
								}
								_matchmakingActivityState = navigator.MatchmakingActivityState;
								if (navigationChanged)
								{
									pendingInitialStateRead = null;
									PublishSnapshot(startedAt, lastSequence, navigator.BlockingStatus ?? "传统导航中");
									await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
									continue;
								}
								if (navigator is HearthstoneNewcomerTutorialNavigator { TutorialCompleted: not false })
								{
									PublishSnapshot(startedAt, lastSequence, "新手教程已完成，正在恢复账号原脚本模式");
									NewcomerTutorialCompleted?.Invoke();
									break;
								}
							}
							goto IL_22ce;
						}
						catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && (postGameRecoveryTracker.TryGetTimedOutElapsed(DateTimeOffset.Now, out elapsed4) || (newcomerEntryRecovery?.TryGetTimedOutElapsed(DateTimeOffset.Now, out elapsed4) ?? false) || flowRecovery.TryGetRecovery(_recoveryClock.GetUtcNow(), constructedSettings.MaxMatchMinutes, out status)))
						{
						}
						catch (Exception ex4) when ((ex4 is ConstructedDeckNotFoundException || ex4 is GoldStudioPresetUnavailableException) ? true : false)
						{
							LogMessage(ex4.Message);
							PublishSnapshot(startedAt, lastSequence, "传统套牌未找到，脚本已停止");
							FatalError?.Invoke(ex4.Message);
							break;
						}
						catch (ArenaNavigationException ex5)
						{
							LogMessage(ex5.Message);
							PublishSnapshot(startedAt, lastSequence, "竞技场门票不足，脚本已停止");
							FatalError?.Invoke(ex5.Message);
							break;
						}
						catch (Exception ex6) when (!(ex6 is OperationCanceledException) && !MemoryFailure.Is(ex6))
						{
							LogMessage("传统导航失败：" + ex6.Message);
							goto IL_22ce;
						}
						continue;
					}
				}
				goto IL_22ce;
				IL_22ce:
				UnityBridgeConstructedObservedState observed;
				try
				{
					UnityBridgeConstructedObservedState unityBridgeConstructedObservedState = pendingInitialStateRead;
					if ((object)unityBridgeConstructedObservedState == null)
					{
						unityBridgeConstructedObservedState = await reader.ReadAsync(cancellationToken);
					}
					observed = unityBridgeConstructedObservedState;
					pendingInitialStateRead = null;
				}
				catch (Exception ex7) when (!(ex7 is OperationCanceledException) && !MemoryFailure.Is(ex7))
				{
					LogMessage("传统局面读取失败：" + ex7.Message);
					PublishSnapshot(startedAt, lastSequence, "等待传统局面");
					await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
					continue;
				}
				lastSequence = observed.Sequence;
				ConstructedGameState state = observed.State;
				StateObserved?.Invoke(state);
				bool waitingForTerminal = flowRecovery.WaitingForTerminal;
				flowRecovery.ObserveState(state, terminalProvider?.AuthoritativeTerminalState, _recoveryClock.GetUtcNow());
				if (PublishFlowRecoveryIfExpired())
				{
					await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
					continue;
				}
				if (flowRecovery.WaitingForTerminal)
				{
					_isActiveGameplay = false;
					lastGameplayObserved = DateTimeOffset.MinValue;
					if (!waitingForTerminal)
					{
						nextNavigationAttempt = DateTimeOffset.Now.AddSeconds(2.0);
					}
					PublishSnapshot(startedAt, lastSequence, (isNativeArenaStrategy ? "更强AI3.0" : "最强AI3.0") + " 已确认权威终局，等待结算动画");
					await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
					continue;
				}
				if (arenaEntryRecovery != null && arenaEntryRecovery.Observe(navigator?.MatchStartRequestSequence ?? 0, state, DateTimeOffset.UtcNow, out var elapsed5))
				{
					string text6 = "匹配超时请求恢复：竞技场匹配或入场已等待 " + HearthstoneMatchmakingMonitor.FormatElapsed(elapsed5) + "，仍未完成起手进入对局，请求重启本账号客户端和脚本";
					if (!arenaEntryTimeoutLogged)
					{
						LogMessage(text6);
					}
					arenaEntryTimeoutLogged = true;
					PublishSnapshot(startedAt, lastSequence, text6);
					await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
					continue;
				}
				arenaEntryTimeoutLogged = false;
				stallConcedeTracker.ObserveState(state);
				_isActiveGameplay = IsUnsettledActiveMatchState(state);
				if (_isActiveGameplay)
				{
					_matchmakingActivityState = MatchmakingActivityState.NotMatching;
				}
				if (!string.Equals(usedLocationMatchId, state.MatchId, StringComparison.Ordinal) || usedLocationTurn != state.Turn)
				{
					usedLocationMatchId = state.MatchId;
					usedLocationTurn = state.Turn;
					usedLocationSourceIds.Clear();
				}
				executor?.ObservePhase(state.Phase);
				ConstructedPhase phase;
				if (IsUnsettledActiveMatchState(state))
				{
					if (state.Turn > 0 || state.Phase == ConstructedPhase.Mulligan)
					{
						newcomerEntryRecovery?.ObserveGameplay(DateTimeOffset.Now);
					}
					startupMatchmakingRecoveryTracker?.ObserveMatchmakingStarted();
					matchEpoch.ObserveActiveMatch(DateTimeOffset.Now);
					hasObservedActiveMatchThisRun = true;
					ignoredSettledResultLogged = false;
					lastGameplayObserved = DateTimeOffset.Now;
					lastActiveMatchState = state;
				}
				else
				{
					flag6 = state.Result != ConstructedGameResult.Unknown;
					if (!flag6)
					{
						phase = state.Phase;
						bool flag7 = ((phase == ConstructedPhase.Unknown || phase == ConstructedPhase.GameOver) ? true : false);
						flag6 = flag7;
					}
					if (flag6)
					{
						lastGameplayObserved = DateTimeOffset.MinValue;
						nextNavigationAttempt = DateTimeOffset.MinValue;
					}
				}
				if (state.Result == ConstructedGameResult.Unknown)
				{
					concedePolicy.ObservePhase(state.Phase);
				}
				phase = state.Phase;
				if ((phase == ConstructedPhase.Queue || phase == ConstructedPhase.GameOver) ? true : false)
				{
					automaticConcedeSubmitted = false;
					automaticConcedeDelay.Reset();
					strategyConcedeSubmittedMatchId = null;
					if (strategy is IConstructedWinRateProvider constructedWinRateProvider)
					{
						constructedWinRateProvider.ResetWinRate();
					}
				}
				RecordGameResult(state.Result, "实时局面");
				string text7 = await CheckPendingPostGameRunLimitsAsync();
				if (!string.IsNullOrWhiteSpace(text7))
				{
					string text8 = "已按运行限制停止脚本：" + text7;
					LogMessage(text8);
					PublishSnapshot(startedAt, lastSequence, text8);
					break;
				}
				if (navigator == null || !constructedSettings.AutoQueue)
				{
					postGameRecoveryTracker.Reset();
					postGameTimeoutLogged = false;
				}
				else
				{
					long matchmakingObservationSequence = navigator.MatchmakingObservationSequence;
					if (state.Result != ConstructedGameResult.Unknown || state.Phase == ConstructedPhase.GameOver)
					{
						postGameRecoveryTracker.ObserveGameOver(DateTimeOffset.Now, matchmakingObservationSequence, navigator.PostGameTransitionProgressSequence);
					}
					if (isArenaStrategy)
					{
						postGameRecoveryTracker.ObservePostGameTransitionProgress(DateTimeOffset.Now, navigator.PostGameTransitionProgressSequence);
					}
					if (postGameRecoveryTracker.ObserveNextMatchProgress(!navigator.PostGamePending && (state.Phase == ConstructedPhase.Queue || ShouldTrackMatchTimer(state)), matchmakingObservationSequence))
					{
						postGameTimeoutLogged = false;
					}
					if (postGameRecoveryTracker.TryGetTimedOutElapsed(DateTimeOffset.Now, out var elapsed6))
					{
						string text9 = "赛后卡死请求恢复：传统对战已确认 GameOver 后 " + HearthstoneMatchmakingMonitor.FormatElapsed(elapsed6) + " 仍未进入下一局匹配，重启炉石客户端和脚本";
						if (!postGameTimeoutLogged)
						{
							postGameTimeoutLogged = true;
							LogMessage(text9);
						}
						PublishSnapshot(startedAt, lastSequence, text9);
						await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
						continue;
					}
				}
				string stateLogKey = BuildStateLogKey(state);
				if (ShouldLogChange(stateLogKey, ref lastStateLogKey, ref lastStateLogAt, TimeSpan.FromSeconds(8.0)))
				{
					LogMessage($"读取{(isArenaStrategy ? "竞技场" : "传统")}局面 #{observed.Sequence}: 回合 {state.Turn}, 阶段 {FormatPhaseLabel(state.Phase)}, 费用 {state.ManaAvailable}/{state.ManaTotal}, 手牌 {state.Hand.Count}, 我方场面 {state.FriendlyBoard.Count}, 敌方场面 {state.EnemyBoard.Count}, 血量 {state.HeroHealth}+{state.HeroArmor} / {state.OpponentHealth}+{state.OpponentArmor}");
				}
				if (automaticConcedeSubmitted)
				{
					PublishSnapshot(startedAt, lastSequence, "传统自动投降已提交，等待 GameOver");
					await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
					continue;
				}
				if (!string.IsNullOrWhiteSpace(strategyConcedeSubmittedMatchId))
				{
					if (ShouldWaitForConcedeResolution(strategyConcedeSubmittedMatchId, state))
					{
						PublishSnapshot(startedAt, lastSequence, "传统策略认输已提交，等待 GameOver");
						await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
						continue;
					}
					strategyConcedeSubmittedMatchId = null;
				}
				bool hasConfiguredConcede = concedePolicy.TryGetConcedeReason(state.Phase, constructedSettings, out var automaticConcedeReason);
				if (!hasConfiguredConcede)
				{
					automaticConcedeDelay.Reset();
				}
				if ((state.Result == ConstructedGameResult.Unknown && !constructedSettings.DryRun && executor != null) & hasConfiguredConcede)
				{
					bool flag8 = (object)state.LocalHero != null && (object)state.OpponentHero != null && !string.IsNullOrWhiteSpace(state.LocalHero.EntityId) && !string.IsNullOrWhiteSpace(state.OpponentHero.EntityId);
					if (!automaticConcedeDelay.IsReady(state.MatchId, flag8, DateTimeOffset.UtcNow, out var delayMs, out var scheduledNow))
					{
						if (scheduledNow)
						{
							LogMessage($"检测到{FormatAutomaticConcedeReason(automaticConcedeReason, constructedSettings)}；双方英雄已出现，随机等待 {delayMs} 毫秒后投降。");
						}
						PublishSnapshot(startedAt, lastSequence, flag8 ? "双方英雄已出现，等待 1~3 秒随机投降延迟" : "等待双方英雄出现后再开始投降延迟");
						await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
						continue;
					}
					string reason = FormatAutomaticConcedeReason(automaticConcedeReason, constructedSettings) + "：本局双方英雄出现后已完成随机等待";
					ConstructedAction constructedAction = new ConstructedAction
					{
						Type = ConstructedActionType.Concede,
						Reason = reason,
						Parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
						{
							["hsauto.automaticConcede"] = "true",
							["hsauto.automaticConcedeReason"] = automaticConcedeReason.ToString()
						}
					};
					ConstructedDecisionEnvelope decision = new ConstructedDecisionEnvelope
					{
						MatchId = state.MatchId,
						ObservedStateSequence = observed.Sequence,
						StrategyName = "AutomaticConcedePolicy",
						DryRun = false,
						Actions = new _003C_003Ez__ReadOnlySingleElementList<ConstructedAction>(constructedAction),
						Summary = constructedAction.ToString()
					};
					LogMessage("传统投降随机等待结束，准备执行" + FormatAutomaticConcedeReason(automaticConcedeReason, constructedSettings) + "。");
					ConstructedActionExecutionResult constructedActionExecutionResult = await executor.ExecuteAsync(decision, cancellationToken);
					LogMessage(constructedActionExecutionResult.Succeeded ? ("传统自动投降执行成功：" + reason) : ("传统自动投降执行失败：" + constructedActionExecutionResult.Reason + "，将在安全阶段重试。"));
					if (constructedActionExecutionResult.Succeeded)
					{
						if (hasConfiguredConcede)
						{
							concedePolicy.MarkConcedeSucceeded(automaticConcedeReason);
						}
						automaticConcedeSubmitted = true;
						planTracker.Clear();
						PublishSnapshot(startedAt, lastSequence, "传统自动投降已提交");
						await Task.Delay(900, cancellationToken);
						continue;
					}
				}
				if ((object)pendingCardPlayResolution != null)
				{
					bool flag9 = string.Equals(pendingCardPlayResolution.MatchId, state.MatchId, StringComparison.Ordinal) && pendingCardPlayResolution.Turn == state.Turn;
					bool flag10 = CardPlayStateConfirmsSubmission(pendingCardPlayResolution.Action, pendingCardPlayResolution.BeforeState, state);
					if (flag9 && !flag10 && DateTimeOffset.Now < pendingCardPlayResolution.Deadline)
					{
						if (!pendingCardPlayResolution.WaitLogged)
						{
							LogMessage("出牌指令已提交，等待源牌离手、费用变化或选择弹窗确认，禁止把动画期的假成功当成已打出。");
							pendingCardPlayResolution = pendingCardPlayResolution with
							{
								WaitLogged = true
							};
						}
						PublishSnapshot(startedAt, lastSequence, "等待出牌结算确认");
						await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
						continue;
					}
					if (flag9 & flag10)
					{
						LogMessage("出牌离手/费用/场面变化已确认，按最新实时选项继续本回合。");
						pendingCardPlayResolution = null;
					}
					else
					{
						if (flag9)
						{
							LogMessage("出牌提交未从实时局面得到确认，清除假成功和待选状态，等待新选项后重试该牌；禁止直接过回合。");
							planTracker.Clear();
							pendingChoiceResolution = null;
							pendingCardPlayResolution = null;
							PublishSnapshot(startedAt, lastSequence, "出牌未确认，等待安全重试");
							await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
							continue;
						}
						pendingCardPlayResolution = null;
					}
				}
				if ((object)pendingChoiceResolution != null)
				{
					bool flag11 = string.Equals(pendingChoiceResolution.MatchId, state.MatchId, StringComparison.Ordinal) && pendingChoiceResolution.Turn == state.Turn;
					bool flag12 = isBuiltInBasicStrategy && ConstructedHumanizedPacingScheduler.IsRopeActive(state);
					flag6 = flag11;
					if (flag6)
					{
						phase = state.Phase;
						bool flag7 = (uint)(phase - 5) <= 1u;
						flag6 = flag7;
					}
					if (flag6)
					{
						LogMessage("发现/选择弹窗已稳定，继续执行选项策略。");
						pendingChoiceResolution = null;
					}
					else
					{
						if (flag11 && !flag12 && ShouldWaitForExpectedChoicePrompt(strategy.Name, state, pendingChoiceResolution.Deadline, DateTimeOffset.Now))
						{
							if (!pendingChoiceResolution.WaitLogged)
							{
								LogMessage("含发现/抉择的卡牌已打出，等待选择弹窗稳定，禁止提前结束回合。");
								pendingChoiceResolution = pendingChoiceResolution with
								{
									WaitLogged = true
								};
							}
							PublishSnapshot(startedAt, lastSequence, "等待发现/选择弹窗");
							await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
							continue;
						}
						if (flag11)
						{
							LogMessage(flag12 ? "传统基础检测到烧绳，立即结束发现弹窗等待并按实时合法动作继续。" : "发现/选择弹窗等待期结束，当前未出现可选项，按实时合法动作继续。");
						}
						pendingChoiceResolution = null;
					}
				}
				if ((object)pendingAttackResolution != null)
				{
					bool flag13 = state.Phase == ConstructedPhase.LocalTurn && string.Equals(pendingAttackResolution.MatchId, state.MatchId, StringComparison.Ordinal) && pendingAttackResolution.Turn == state.Turn;
					bool flag14 = flag13 && AttackStateConfirmsSubmission(pendingAttackResolution.Action, pendingAttackResolution.BeforeState, state);
					if (flag13 && !flag14 && DateTimeOffset.Now < pendingAttackResolution.Deadline)
					{
						if (!pendingAttackResolution.WaitLogged)
						{
							LogMessage("攻击指令已提交，等待攻击次数、生命、护盾或场面变化确认，禁止提前执行下一步或结束回合。");
							pendingAttackResolution = pendingAttackResolution with
							{
								WaitLogged = true
							};
						}
						PublishSnapshot(startedAt, lastSequence, "等待攻击结算确认");
						await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
						continue;
					}
					if (flag13 & flag14)
					{
						LogMessage("攻击局面变化已确认，按最新实时选项重新规划剩余动作。");
					}
					else if (flag13)
					{
						LogMessage("攻击提交未从实时局面得到确认，清除旧计划并按仍然合法的攻击选项重试，禁止直接过回合。");
					}
					planTracker.Clear();
					pendingAttackResolution = null;
				}
				if ((object)pendingEndTurnResolution != null)
				{
					if (ShouldWaitForEndTurnTransition(pendingEndTurnResolution.MatchId, pendingEndTurnResolution.Turn, pendingEndTurnResolution.Deadline, state, DateTimeOffset.Now))
					{
						if (!pendingEndTurnResolution.WaitLogged)
						{
							LogMessage("结束回合已提交，等待服务端切换到对手回合，禁止重复提交。");
							pendingEndTurnResolution = pendingEndTurnResolution with
							{
								WaitLogged = true
							};
						}
						PublishSnapshot(startedAt, lastSequence, "等待结束回合结算");
						await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
						continue;
					}
					bool flag15 = string.Equals(pendingEndTurnResolution.MatchId, state.MatchId, StringComparison.Ordinal) && pendingEndTurnResolution.Turn == state.Turn && state.Phase == ConstructedPhase.LocalTurn;
					LogMessage(flag15 ? "结束回合状态切换等待超时，按实时局面重新判断。" : "结束回合状态切换已确认。");
					pendingEndTurnResolution = null;
				}
				IReadOnlyList<ConstructedEntity> readOnlyList = ((state.DiscoverOptions.Count > 0) ? state.DiscoverOptions : state.ChoiceOptions);
				phase = state.Phase;
				flag6 = (uint)(phase - 5) <= 1u;
				if (flag6 && readOnlyList.Count > 0)
				{
					string text10 = $"{state.MatchId}|{state.Turn}|{state.Phase}|{string.Join(',', readOnlyList.Select((ConstructedEntity option) => option.EntityId))}";
					if (!string.Equals(delayedChoicePromptKey, text10, StringComparison.Ordinal))
					{
						delayedChoicePromptKey = text10;
						delayedChoicePromptSince = DateTimeOffset.Now;
						delayedChoicePromptLogged = false;
						delayedBasicChoiceSettleDelayMs = (isBuiltInBasicStrategy ? BuiltInBasicChoiceSettleDelayMs(ConstructedHumanizedPacingScheduler.IsRopeActive(state)) : 0);
					}
					TimeSpan timeSpan2 = DateTimeOffset.Now - delayedChoicePromptSince;
					TimeSpan timeSpan3;
					if (isBuiltInBasicStrategy)
					{
						timeSpan3 = TimeSpan.FromMilliseconds(delayedBasicChoiceSettleDelayMs);
					}
					else if (isNeteaseDirectStrategy)
					{
						timeSpan3 = TimeSpan.Zero;
					}
					else
					{
						timeSpan3 = (humanizedPacingEnabled ? TimeSpan.FromMilliseconds(250.0) : TimeSpan.FromMilliseconds(1500.0));
					}
					if (timeSpan2 < timeSpan3)
					{
						if (!delayedChoicePromptLogged)
						{
							ConstructedRunner constructedRunner2 = this;
							string message2;
							if (isBuiltInBasicStrategy)
							{
								message2 = $"发现/选择候选已读到，传统基础随机等待 {delayedBasicChoiceSettleDelayMs}ms 后再按评分提交。";
							}
							else
							{
								message2 = (humanizedPacingEnabled ? "发现/选择候选已读到，短暂确认候选稳定后交由仿真人思考层安排提交。" : "发现/选择候选已读到，等待至少 1.5 秒后再按评分提交，避免弹窗出现即秒选。");
							}
							constructedRunner2.LogMessage(message2);
							delayedChoicePromptLogged = true;
						}
						PublishSnapshot(startedAt, lastSequence, "评估发现/选择候选");
						elapsed4 = timeSpan3 - timeSpan2;
						int val = Math.Max(1, (int)Math.Ceiling(elapsed4.TotalMilliseconds));
						await Task.Delay(isBuiltInBasicStrategy ? Math.Min(constructedSettings.PollIntervalMs, val) : Math.Min(constructedSettings.PollIntervalMs, 500), cancellationToken);
						continue;
					}
				}
				else
				{
					delayedChoicePromptKey = null;
					delayedChoicePromptSince = DateTimeOffset.MinValue;
					delayedChoicePromptLogged = false;
					delayedBasicChoiceSettleDelayMs = 0;
				}
				if ((object)pendingCoinResolution != null)
				{
					bool flag16 = string.Equals(pendingCoinResolution.MatchId, state.MatchId, StringComparison.Ordinal) && pendingCoinResolution.Turn == state.Turn;
					bool flag17 = state.Hand.Any((ConstructedEntity card) => string.Equals(card.EntityId, pendingCoinResolution.SourceEntityId, StringComparison.OrdinalIgnoreCase));
					bool flag18 = state.ManaAvailable <= pendingCoinResolution.ManaBefore;
					bool flag19 = planTracker.TryGetNext(state, out ConstructedAction pendingFollowUp, out status) && state.CurrentPlayableActions.Any((ConstructedAction candidate) => SameLiveAction(candidate, pendingFollowUp));
					if (flag16 && (flag17 || (flag18 && !flag19)) && DateTimeOffset.Now < pendingCoinResolution.Deadline)
					{
						if (!pendingCoinResolution.WaitLogged)
						{
							LogMessage("幸运币已提交，等待手牌离场且额外法力到账后再执行铺场跟进。");
							pendingCoinResolution = pendingCoinResolution with
							{
								WaitLogged = true
							};
						}
						PublishSnapshot(startedAt, lastSequence, "等待幸运币结算");
						await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
						continue;
					}
					if (flag16 && !flag17 && (!flag18 | flag19))
					{
						LogMessage($"幸运币结算已确认：费用 {pendingCoinResolution.ManaBefore} -> {state.ManaAvailable}，跟进动作已进入实时选项，继续铺场计划。");
					}
					else if (flag16)
					{
						LogMessage("幸运币结算等待超时，取消锁定跟进并按实时费用安全重算。");
						planTracker.Clear();
					}
					pendingCoinResolution = null;
				}
				if ((object)pendingLocationResolution != null)
				{
					bool flag20 = string.Equals(pendingLocationResolution.MatchId, state.MatchId, StringComparison.Ordinal) && pendingLocationResolution.Turn == state.Turn;
					ConstructedEntity constructedEntity = state.FriendlyBoard.FirstOrDefault((ConstructedEntity card) => string.Equals(card.EntityId, pendingLocationResolution.SourceEntityId, StringComparison.OrdinalIgnoreCase));
					bool flag21 = (object)constructedEntity != null;
					HashSet<string> hashSet = (from card in state.FriendlyBoard
						where card.IsMinion && card.CanAttack
						select card.EntityId).ToHashSet(StringComparer.OrdinalIgnoreCase);
					bool flag22 = state.CurrentPlayableActions.Any((ConstructedAction constructedAction3) =>
					{
						ConstructedActionType type2 = constructedAction3.Type;
						return (uint)(type2 - 10) <= 1u && string.Equals(constructedAction3.SourceEntityId, pendingLocationResolution.SourceEntityId, StringComparison.OrdinalIgnoreCase);
					});
					bool flag23 = hashSet.Count > 0;
					bool flag24 = (object)constructedEntity != null && constructedEntity.LocationCooldown <= 0;
					if (flag20 && (!flag21 || ((flag24 & flag23) && !flag22)) && DateTimeOffset.Now < pendingLocationResolution.Deadline)
					{
						if (!pendingLocationResolution.WaitLogged)
						{
							LogMessage("地标已打出，等待场上激活选项稳定后再安排攻击，避免浪费本回合强化。");
							pendingLocationResolution = pendingLocationResolution with
							{
								WaitLogged = true
							};
						}
						PublishSnapshot(startedAt, lastSequence, "等待地标激活选项");
						await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
						continue;
					}
					if (flag20 & flag24 & flag22)
					{
						LogMessage("地标激活选项已确认，优先按评分强化可攻击随从后再攻击。");
					}
					else if (flag20 && (object)constructedEntity != null && constructedEntity.LocationCooldown > 0)
					{
						LogMessage("地标已入场但仍在冷却，本回合不读取残留激活选项。");
					}
					else if (flag20 & flag23)
					{
						LogMessage("地标激活选项等待超时，按当前合法动作继续，避免烧绳。");
					}
					pendingLocationResolution = null;
				}
				if ((object)pendingSpellburstResolution != null)
				{
					bool flag25 = state.Phase == ConstructedPhase.LocalTurn && string.Equals(pendingSpellburstResolution.MatchId, state.MatchId, StringComparison.Ordinal) && pendingSpellburstResolution.Turn == state.Turn;
					bool flag26 = !state.Hand.Any((ConstructedEntity card) => string.Equals(card.EntityId, pendingSpellburstResolution.SourceEntityId, StringComparison.OrdinalIgnoreCase)) && state.Hand.Count >= pendingSpellburstResolution.MinimumHandCount;
					if (flag25 && !flag26 && DateTimeOffset.Now < pendingSpellburstResolution.Deadline)
					{
						if (!pendingSpellburstResolution.WaitLogged)
						{
							LogMessage("神谕者法术迸发已触发，等待施放牌离手且抽两张结算完成，避免旧手牌实体误判后空过。");
							pendingSpellburstResolution = pendingSpellburstResolution with
							{
								WaitLogged = true
							};
						}
						PublishSnapshot(startedAt, lastSequence, "等待神谕者抽牌结算");
						await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
						continue;
					}
					if (flag25 & flag26)
					{
						LogMessage($"神谕者抽牌结算已确认：手牌达到 {state.Hand.Count} 张，按实时选项继续本回合。");
					}
					else if (flag25)
					{
						LogMessage("神谕者抽牌结算等待超时，清除旧回合计划并按当前手牌安全重算。");
						planTracker.Clear();
					}
					pendingSpellburstResolution = null;
				}
				if (state.Result != ConstructedGameResult.Unknown || state.Phase == ConstructedPhase.GameOver)
				{
					if (navigator != null)
					{
						try
						{
							LogMessage("检测到传统对局结束，立即处理结算界面。");
							nextNavigationAttempt = DateTimeOffset.MinValue;
							if (await navigator.TryHandleConfirmedGameOverAsync(constructedSettings, cancellationToken))
							{
								PublishSnapshot(startedAt, lastSequence, navigator.BlockingStatus ?? "传统结算处理中");
								await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
								continue;
							}
						}
						catch (Exception ex8) when (!(ex8 is OperationCanceledException) && !MemoryFailure.Is(ex8))
						{
							LogMessage("传统结算处理失败：" + ex8.Message);
						}
					}
					PublishSnapshot(startedAt, lastSequence, BuildStatus(state, navigator));
					await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
					continue;
				}
				ConstructedTurnStartGateCheck constructedTurnStartGateCheck = turnStartGate.Check(state, humanizedPacingEnabled);
				if (!constructedTurnStartGateCheck.CanProceed)
				{
					string text11 = $"{state.MatchId}|{state.Turn}";
					if (!string.Equals(turnStartWaitLogKey, text11, StringComparison.Ordinal))
					{
						turnStartWaitLogKey = text11;
						LogMessage("我方回合已开始，" + constructedTurnStartGateCheck.Reason + "，暂不请求策略动作。");
					}
					PublishSnapshot(startedAt, lastSequence, "等待本回合右侧抽牌进入手牌");
					await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
					continue;
				}
				if (turnStartWaitLogKey != null)
				{
					if (humanizedPacingEnabled)
					{
						LogMessage(constructedTurnStartGateCheck.RopeBypass ? "检测到烧绳，沿用现有规则跳过回合开始等待并立即按实时局面决策。" : "本回合抽牌与手牌快照已稳定，开始请求策略动作。");
					}
					turnStartWaitLogKey = null;
				}
				ConstructedDecisionEnvelope resumedHumanizedDecision = null;
				HumanizedPendingCheck humanizedPendingCheck = humanizedPacing.CheckPending(state, humanizedPacingEnabled);
				if (humanizedPendingCheck.Status == HumanizedPendingStatus.Canceled)
				{
					humanizedTelemetry.RecordStaleCanceled(state.MatchId);
					LogMessage(humanizedPendingCheck.Reason);
				}
				else
				{
					if (humanizedPendingCheck.Status == HumanizedPendingStatus.Waiting)
					{
						elapsed4 = humanizedPendingCheck.Remaining;
						int num = Math.Max(1, (int)Math.Ceiling(elapsed4.TotalMilliseconds));
						PublishSnapshot(startedAt, lastSequence, $"仿真人思考中，约 {num}ms 后执行");
						await Task.Delay(Math.Min(constructedSettings.PollIntervalMs, num), cancellationToken);
						continue;
					}
					if (humanizedPendingCheck.Status == HumanizedPendingStatus.Ready)
					{
						resumedHumanizedDecision = humanizedPendingCheck.Decision with
						{
							MatchId = state.MatchId,
							ObservedStateSequence = observed.Sequence,
							CreatedAt = DateTimeOffset.UtcNow
						};
						LogMessage(humanizedPendingCheck.RopeBypass ? "检测到烧绳，已取消剩余拟人等待并立即提交已锁定动作。" : $"仿真人思考完成（本次 {humanizedPendingCheck.DelayMs}ms），准备按实时局面二次校验后执行。");
						if (humanizedPendingCheck.RopeBypass)
						{
							humanizedTelemetry.RecordRopeBypassed(state.MatchId);
						}
					}
				}
				ConstructedGameState strategyState = (isNeteaseBoxStrategy ? state : SuppressUsedLocationActions(ApplyFailedSourceSuppression(state, failedSourceStates), usedLocationSourceIds));
				bool flag27 = navigator is HearthstoneNewcomerTutorialNavigator hearthstoneNewcomerTutorialNavigator5 && hearthstoneNewcomerTutorialNavigator5.ControlBoardQuestActive;
				if (flag27 != newcomerControlBoardStrategyActive)
				{
					newcomerControlBoardStrategyActive = flag27;
					planTracker.Clear();
					LogMessage(newcomerControlBoardStrategyActive ? "新手控制场面任务已启用专用策略：仅在闪电风暴可击杀至少三个敌方随从时抢先出牌，其余动作沿用内置基础策略。" : "新手控制场面任务已结束，恢复原传统策略。");
				}
				bool hasActivePlan = planTracker.HasActivePlan;
				string reason2 = "";
				long decisionStarted = (humanizedPacingEnabled ? Stopwatch.GetTimestamp() : 0);
				IReadOnlyList<ConstructedAction> readOnlyList2;
				ConstructedAction action;
				if ((object)resumedHumanizedDecision != null)
				{
					readOnlyList2 = resumedHumanizedDecision.Actions;
				}
				else if (!isNeteaseBoxStrategy && !constructedSettings.DryRun && planTracker.TryGetNext(strategyState, out action, out reason2))
				{
					readOnlyList2 = new _003C_003Ez__ReadOnlySingleElementList<ConstructedAction>(action);
				}
				else
				{
					try
					{
						if (hasActivePlan && !string.IsNullOrWhiteSpace(reason2))
						{
							LogMessage("传统回合计划失效并安全重算：" + reason2);
						}
						ConstructedAction constructedAction2 = (flag27 ? TryBuildNewcomerControlBoardAction(strategyState) : null);
						IConstructedStrategy constructedStrategy;
						ConstructedSettings settings;
						if ((object)constructedAction2 == null)
						{
							constructedStrategy = strategy;
							if (string.IsNullOrWhiteSpace(constructedSettings.DeckName) && navigator is HearthstoneConstructedNavigator hearthstoneConstructedNavigator3)
							{
								status = hearthstoneConstructedNavigator3.ConfirmedDeckName;
								if (status != null && status.Length > 0)
								{
									settings = constructedSettings with
									{
										DeckName = hearthstoneConstructedNavigator3.ConfirmedDeckName
									};
									goto IL_4e51;
								}
							}
							settings = constructedSettings;
							goto IL_4e51;
						}
						IReadOnlyList<ConstructedAction> readOnlyList3 = new _003C_003Ez__ReadOnlySingleElementList<ConstructedAction>(constructedAction2);
						goto IL_4e65;
						IL_4e65:
						readOnlyList2 = readOnlyList3;
						if (!isNeteaseBoxStrategy && !constructedSettings.DryRun && state.Phase == ConstructedPhase.LocalTurn && Enumerable.Count(readOnlyList2, (ConstructedAction action3) => IsExecutableAction(action3)) > 1)
						{
							planTracker.Lock(strategyState, readOnlyList2);
							if (planTracker.TryGetNext(strategyState, out ConstructedAction action2, out status))
							{
								LogMessage($"锁定传统回合计划：{readOnlyList2.Count} 步，首步 {FormatActionSummary(action2)}");
								readOnlyList2 = new _003C_003Ez__ReadOnlySingleElementList<ConstructedAction>(action2);
							}
						}
						goto end_IL_4d36;
						IL_4e51:
						readOnlyList3 = await constructedStrategy.DecideAsync(strategyState, settings, cancellationToken);
						goto IL_4e65;
						end_IL_4d36:;
					}
					catch (Ai3OpeningLogRecoveryException ex9) when (!cancellationToken.IsCancellationRequested)
					{
						LogMessage(ex9.Message);
						PublishSnapshot(startedAt, lastSequence, ex9.Message);
						await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
						continue;
					}
					catch (Exception ex10) when (!(ex10 is OperationCanceledException) && !MemoryFailure.Is(ex10))
					{
						LogMessage("传统策略异常：" + ex10.Message + "，本轮等待。");
						readOnlyList2 = new _003C_003Ez__ReadOnlySingleElementList<ConstructedAction>((supportsStallProtection && constructedSettings.EnableNeteaseStallConcedeProtection) ? NeteaseBoxConstructedStrategy.CreateStallWaitAction("传统最强AI策略异常，等待下一轮局面：" + ex10.Message, "Recommendation") : new ConstructedAction
						{
							Type = ConstructedActionType.Wait,
							Reason = "传统策略异常，等待下一轮局面"
						});
					}
				}
				ConstructedDecisionEnvelope decision2 = resumedHumanizedDecision ?? new ConstructedDecisionEnvelope
				{
					MatchId = state.MatchId,
					ObservedStateSequence = observed.Sequence,
					StrategyName = strategy.Name,
					DryRun = constructedSettings.DryRun,
					Actions = readOnlyList2,
					Summary = BuildSummary(readOnlyList2)
				};
				if (constructedSettings.EnableNeteaseStallConcedeProtection & supportsStallProtection)
				{
					ConstructedDecisionEnvelope constructedDecisionEnvelope = stallConcedeTracker.TryCreateConcedeDecision(state, decision2, supportedStrategy: true);
					if ((object)constructedDecisionEnvelope != null)
					{
						decision2 = constructedDecisionEnvelope;
						LogMessage(decision2.Summary);
					}
				}
				if (ShouldLogChange($"{stateLogKey}|{decision2.Summary}|dry={decision2.DryRun}", ref lastDecisionLogKey, ref lastDecisionLogAt, TimeSpan.FromSeconds(8.0)))
				{
					LogMessage(BuildDecisionLogPrefix(decision2.StrategyName, constructedSettings.DryRun, isArenaStrategy) + decision2.Summary);
				}
				string text12 = ((isNeteaseBoxStrategy && decision2.Actions.Count == 1 && decision2.Actions[0].Parameters.TryGetValue("hsauto.constructedBoxAccountRecoveryStatus", out string value)) ? value : null);
				if (!string.IsNullOrWhiteSpace(text12))
				{
					PublishSnapshot(startedAt, lastSequence, text12);
					await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
					continue;
				}
				if (constructedSettings.DryRun)
				{
					PublishSnapshot(startedAt, lastSequence, BuildStatus(state, navigator));
					await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
					continue;
				}
				if ((object)resumedHumanizedDecision == null)
				{
					TimeSpan decisionTime = humanizedPacingEnabled ? Stopwatch.GetElapsedTime(decisionStarted) : default(TimeSpan);
					HumanizedPacingSchedule humanizedPacingSchedule = humanizedPacing.TrySchedule(state, decision2, humanizedPacingEnabled, constructedSettings.EnableHumanizedVisuals, decisionTime);
					if ((object)humanizedPacingSchedule != null)
					{
						humanizedTelemetry.RecordScheduled(state.MatchId);
						LogMessage($"仿真人动作已锁定：{FormatActionSummary(humanizedPacingSchedule.Action)}；模拟思考 {humanizedPacingSchedule.DelayMs}ms 后再提交，期间不重复计算或提交相同动作。");
						PublishSnapshot(startedAt, lastSequence, $"仿真人思考中（{humanizedPacingSchedule.DelayMs}ms）");
						await Task.Delay(Math.Min(constructedSettings.PollIntervalMs, humanizedPacingSchedule.DelayMs), cancellationToken);
						continue;
					}
				}
				if (executor != null && decision2.Actions.Any(IsExecutableAction))
				{
					bool skipNavigationForInitialGameplay = false;
					try
					{
						ConstructedActionExecutionResult constructedActionExecutionResult2 = await executor.ExecuteAsync(decision2, cancellationToken);
						skipNavigationForInitialGameplay = true;
						if (!constructedActionExecutionResult2.Succeeded)
						{
							humanizedPacing.RecordFailedAction();
						}
						stallConcedeTracker.RecordExecution(state, constructedActionExecutionResult2);
						if (humanizedPacingEnabled)
						{
							humanizedTelemetry.RecordExecution(state.MatchId, constructedActionExecutionResult2.Attempted, constructedActionExecutionResult2.Succeeded);
						}
						if (constructedActionExecutionResult2.Attempted)
						{
							if (!isNeteaseBoxStrategy)
							{
								TrackActionResultForSourceSuppression(state, constructedActionExecutionResult2, failedSourceStates);
							}
							int num2 = (constructedActionExecutionResult2.Succeeded ? SuccessfulActionSettleDelayMs(strategy.Name, constructedActionExecutionResult2.Action.Type, ConstructedHumanizedPacingScheduler.IsRopeActive(state)) : 0);
							LogMessage(constructedActionExecutionResult2.Succeeded ? ("传统动作执行成功：" + FormatActionSummary(constructedActionExecutionResult2.Action) + ((num2 > 0) ? $"；传统基础下步随机间隔 {num2}ms" : "")) : ("传统动作执行失败：" + constructedActionExecutionResult2.Reason));
							if (constructedActionExecutionResult2.Succeeded)
							{
								if (strategy is IConstructedActionExecutionObserver constructedActionExecutionObserver)
								{
									constructedActionExecutionObserver.OnActionExecutionSucceeded(state, constructedActionExecutionResult2.Action);
								}
								humanizedPacing.RecordSuccessfulAction(state, constructedActionExecutionResult2.Action, constructedSettings.EnableHumanizedVisuals);
								if (constructedActionExecutionResult2.Action.Type == ConstructedActionType.Concede)
								{
									strategyConcedeSubmittedMatchId = state.MatchId;
									planTracker.Clear();
									LogMessage("传统策略认输已提交，本局结算确认前禁止重复发送认输请求。");
									NeteaseConstructedStallConcedeResult neteaseConstructedStallConcedeResult = stallConcedeTracker.RecordSuccessfulConcede(constructedActionExecutionResult2.Action);
									if (neteaseConstructedStallConcedeResult.Recorded)
									{
										LogMessage($"本局已因最强AI卡住烧绳投降；连续计数 {neteaseConstructedStallConcedeResult.ConsecutiveCount}/{3}。");
										if (neteaseConstructedStallConcedeResult.ShouldStop)
										{
											LogMessage("传统最强AI已连续 3 局因卡住烧绳投降，已停止本账号脚本并关闭自动运行");
											PublishSnapshot(startedAt, lastSequence, "传统最强AI已连续 3 局因卡住烧绳投降，已停止本账号脚本并关闭自动运行");
											AccountAutoRunDisableRequested?.Invoke("传统最强AI已连续 3 局因卡住烧绳投降，已停止本账号脚本并关闭自动运行");
											break;
										}
									}
								}
								if ((isNeteaseBoxStrategy && constructedActionExecutionResult2.Action.Type == ConstructedActionType.Concede && constructedActionExecutionResult2.Action.Parameters.TryGetValue("hsauto.stopAfterConstructedBoxRecoveryConcede", out string value2) && bool.TryParse(value2, out result)) & result)
								{
									LogMessage("传统最强AI在炉石和盒子联动重启后仍未恢复，已投降并结束本账号脚本");
									PublishSnapshot(startedAt, lastSequence, "传统最强AI在炉石和盒子联动重启后仍未恢复，已投降并结束本账号脚本");
									TerminalRecoveryCompleted?.Invoke("传统最强AI在炉石和盒子联动重启后仍未恢复，已投降并结束本账号脚本");
									break;
								}
								ConstructedActionType type = constructedActionExecutionResult2.Action.Type;
								flag6 = (uint)(type - 10) <= 1u;
								if (flag6 && !string.IsNullOrWhiteSpace(constructedActionExecutionResult2.Action.SourceEntityId) && usedLocationSourceIds.Add(constructedActionExecutionResult2.Action.SourceEntityId))
								{
									LogMessage("本回合已激活地标 " + constructedActionExecutionResult2.Action.SourceEntityId + "，忽略动画期间残留的重复地标选项。");
								}
								if (!isNeteaseBoxStrategy && IsCoinAction(constructedActionExecutionResult2.Action, state))
								{
									pendingCoinResolution = new PendingCoinResolution(state.MatchId, state.Turn, constructedActionExecutionResult2.Action.SourceEntityId ?? "", state.ManaAvailable, DateTimeOffset.Now.AddSeconds(5.0), WaitLogged: false);
								}
								flag6 = !isNeteaseBoxStrategy;
								if (flag6)
								{
									type = constructedActionExecutionResult2.Action.Type;
									bool flag7 = (uint)(type - 5) <= 1u;
									flag6 = flag7;
								}
								if (flag6)
								{
									pendingCardPlayResolution = new PendingCardPlayResolution(state.MatchId, state.Turn, constructedActionExecutionResult2.Action, state, DateTimeOffset.Now.AddSeconds(7.0), WaitLogged: false);
								}
								if (!isNeteaseBoxStrategy && IsLocationPlay(constructedActionExecutionResult2.Action, state))
								{
									pendingLocationResolution = new PendingLocationResolution(state.MatchId, state.Turn, constructedActionExecutionResult2.Action.SourceEntityId ?? "", DateTimeOffset.Now.AddSeconds(8.0), WaitLogged: false);
								}
								if (!isNeteaseBoxStrategy && ShouldWaitForSpellburstDraw(constructedActionExecutionResult2.Action))
								{
									pendingSpellburstResolution = new PendingSpellburstResolution(state.MatchId, state.Turn, constructedActionExecutionResult2.Action.SourceEntityId ?? "", Math.Min(10, state.Hand.Count + 1), DateTimeOffset.Now.AddSeconds(7.0), WaitLogged: false);
								}
								if (!isNeteaseBoxStrategy && ShouldWaitForChoicePrompt(constructedActionExecutionResult2.Action, state))
								{
									pendingChoiceResolution = new PendingChoiceResolution(state.MatchId, state.Turn, constructedActionExecutionResult2.Action.SourceEntityId ?? "", DateTimeOffset.Now.Add(ChoicePromptWaitDuration(constructedActionExecutionResult2.Action, state)), WaitLogged: false);
								}
								if (!isNeteaseBoxStrategy && constructedActionExecutionResult2.Action.Type == ConstructedActionType.Attack)
								{
									DateTimeOffset now2 = DateTimeOffset.Now;
									pendingAttackResolution = new PendingAttackResolution(state.MatchId, state.Turn, constructedActionExecutionResult2.Action, state, now2.AddSeconds(7.0), WaitLogged: false);
								}
								if (!isNeteaseBoxStrategy && constructedActionExecutionResult2.Action.Type == ConstructedActionType.EndTurn)
								{
									pendingEndTurnResolution = new PendingEndTurnResolution(state.MatchId, state.Turn, DateTimeOffset.Now.AddSeconds(12.0), WaitLogged: false);
								}
								if (ShouldReplanAfter(constructedActionExecutionResult2.Action))
								{
									planTracker.Clear();
								}
								else
								{
									planTracker.Complete(constructedActionExecutionResult2.Action);
								}
								if (num2 > 0)
								{
									await Task.Delay(num2, cancellationToken);
								}
							}
							else
							{
								planTracker.Clear();
							}
						}
					}
					catch (Exception ex10) when (!(ex10 is OperationCanceledException) && !MemoryFailure.Is(ex10))
					{
						humanizedPacing.RecordFailedAction();
						if (!skipNavigationForInitialGameplay)
						{
							stallConcedeTracker.RecordExecutionException(state, decision2, ex10.Message);
						}
						LogMessage("传统动作执行异常：" + ex10.Message);
					}
				}
				PublishSnapshot(startedAt, lastSequence, BuildStatus(state, navigator));
				await Task.Delay(constructedSettings.PollIntervalMs, cancellationToken);
			}
		}
		async Task<string?> CheckPendingPostGameRunLimitsAsync()
		{
			string text13 = pendingPostGameRunLimitKey;
			if (string.IsNullOrWhiteSpace(text13) || string.Equals(postGameRunLimitCheckedKey, text13, StringComparison.Ordinal))
			{
				return null;
			}
			pendingPostGameRunLimitKey = null;
			postGameRunLimitCheckedKey = text13;
			if (postGameRunLimitCheck == null)
			{
				return null;
			}
			try
			{
				return await postGameRunLimitCheck(CancellationToken.None);
			}
			catch (Exception ex11) when (!(ex11 is OperationCanceledException) && !MemoryFailure.Is(ex11))
			{
				LogMessage("传统赛后运行限制检查失败，本次继续运行：" + ex11.Message);
				return null;
			}
		}
		bool PublishFlowRecoveryIfExpired()
		{
			if (!flowRecovery.TryGetRecovery(_recoveryClock.GetUtcNow(), constructedSettings.MaxMatchMinutes, out string status2))
			{
				return false;
			}
			if (lastFlowRecoveryStatus != status2)
			{
				lastFlowRecoveryStatus = status2;
				LogMessage($"{status2}；目标PID={botSettings.UnityBridgeProcessId}。");
			}
			PublishSnapshot(startedAt, lastSequence, status2);
			return true;
		}
		void RecordGameResult(ConstructedGameResult constructedGameResult, string source)
		{
			if (constructedGameResult != ConstructedGameResult.Unknown)
			{
				flowRecovery.ObserveSettlement(terminalProvider?.AuthoritativeTerminalState);
			}
			if (constructedGameResult != ConstructedGameResult.Unknown && navigator != null && constructedSettings.AutoQueue)
			{
				postGameRecoveryTracker.ObserveGameOver(DateTimeOffset.Now, navigator.MatchmakingObservationSequence, navigator.PostGameTransitionProgressSequence);
			}
			if (!hasObservedActiveMatchThisRun)
			{
				if (constructedGameResult != ConstructedGameResult.Unknown && !ignoredSettledResultLogged)
				{
					LogMessage("忽略启动前遗留的传统对战" + FormatResultLabel(constructedGameResult) + "结算，不计入本次运行局数。");
					ignoredSettledResultLogged = true;
				}
				return;
			}
			if (!concedePolicy.RecordResult(constructedGameResult, constructedSettings))
			{
				return;
			}
			hasObservedActiveMatchThisRun = false;
			ignoredSettledResultLogged = true;
			stallConcedeTracker.ObserveGameCompleted();
			LogMessage($"已通过{source}确认传统对战结果：{FormatResultLabel(constructedGameResult)}。" + ((constructedGameResult == ConstructedGameResult.Win && constructedSettings.WinThenConcede) ? $" 已记录本次胜利；累计 {constructedSettings.WinsBeforeConcede} 胜后将连续投降 {constructedSettings.ConcedesAfterWins} 局。" : ""));
			DateTimeOffset now3 = DateTimeOffset.Now;
			ConstructedGameState constructedGameState = lastActiveMatchState;
			pendingPostGameRunLimitKey = matchEpoch.BuildPostGameKey(constructedGameState?.MatchId);
			MatchHistoryMode? matchHistoryMode = ((!isArenaStrategy) ? (constructedSettings.Format switch
			{
				ConstructedFormat.Standard => (MatchHistoryMode?)MatchHistoryMode.Standard, 
				ConstructedFormat.Wild => MatchHistoryMode.Wild, 
				_ => null, 
			}) : new MatchHistoryMode?(MatchHistoryMode.Arena));
			MatchHistoryMode? matchHistoryMode2 = matchHistoryMode;
			MatchExperienceTracker matchExperienceTracker;
			CompletedGameSummary completedGameSummary;
			string deckName;
			if (matchHistoryMode2.HasValue)
			{
				experienceTracker.BeginSettlement();
				try
				{
					unityClient.SendAsync("matchExperience", new
					{
						since = Math.Max(matchEpoch.MatchStartedAt.ToUnixTimeMilliseconds(), now3.AddSeconds(-20.0).ToUnixTimeMilliseconds())
					}, 15000, CancellationToken.None).GetAwaiter().GetResult();
				}
				catch (Exception ex11) when (!MemoryFailure.Is(ex11))
				{
					LogMessage("本局经验等待结算补充：" + ex11.Message);
				}
				matchExperienceTracker = experienceTracker;
				completedGameSummary = new CompletedGameSummary
				{
					Mode = matchHistoryMode2.Value,
					MatchKey = $"{constructedGameState?.MatchId ?? (isArenaStrategy ? "arena" : "constructed")}|{matchEpoch.MatchStartedAt.UtcTicks}",
					StartedAt = ((matchEpoch.MatchStartedAt == DateTimeOffset.MinValue) ? now3 : matchEpoch.MatchStartedAt),
					CompletedAt = now3
				};
				CompletedGameSummary completedGameSummary2 = completedGameSummary;
				completedGameSummary2.Outcome = constructedGameResult switch
				{
					ConstructedGameResult.Win => MatchHistoryOutcome.Win, 
					ConstructedGameResult.Loss => MatchHistoryOutcome.Loss, 
					ConstructedGameResult.Draw => MatchHistoryOutcome.Draw, 
					_ => MatchHistoryOutcome.Unknown, 
				};
				completedGameSummary.LocalClass = constructedGameState?.LocalPlayerClass ?? "";
				completedGameSummary.OpponentClass = constructedGameState?.OpponentClass ?? "";
				completedGameSummary.ArenaVariant = ((navigator is HearthstoneArenaNavigator hearthstoneArenaNavigator2) ? hearthstoneArenaNavigator2.EffectiveVariant : ArenaVariant.Normal);
				completedGameSummary.ArenaRunId = (navigator as HearthstoneArenaNavigator)?.CurrentRunId ?? "";
				if (navigator is HearthstoneConstructedNavigator hearthstoneConstructedNavigator4)
				{
					string confirmedDeckName = hearthstoneConstructedNavigator4.ConfirmedDeckName;
					if (confirmedDeckName != null && confirmedDeckName.Length > 0)
					{
						deckName = hearthstoneConstructedNavigator4.ConfirmedDeckName;
						goto IL_04dd;
					}
				}
				if (!isArenaStrategy)
				{
					if (!string.IsNullOrWhiteSpace(constructedSettings.DeckName))
					{
						deckName = constructedSettings.DeckName.Trim();
					}
					else
					{
						int? deckIndex = constructedSettings.DeckIndex;
						if (deckIndex.HasValue)
						{
							int valueOrDefault = deckIndex.GetValueOrDefault();
							deckName = $"卡组 {valueOrDefault + 1}";
						}
						else
						{
							deckName = "未命名卡组";
						}
					}
				}
				else
				{
					deckName = "";
				}
				goto IL_04dd;
			}
			goto IL_053b;
			IL_04dd:
			completedGameSummary.DeckName = deckName;
			completedGameSummary.HeroCardId = constructedGameState?.LocalHero?.CardId ?? "";
			completedGameSummary.HeroName = constructedGameState?.LocalHero?.Name ?? "";
			matchExperienceTracker.Record(completedGameSummary);
			goto IL_053b;
			IL_053b:
			HumanizedPacingTelemetrySnapshot humanizedPacingTelemetrySnapshot = humanizedTelemetry.Complete(constructedGameState?.MatchId ?? (isArenaStrategy ? "arena" : "constructed"));
			if (humanizedPacingTelemetrySnapshot.HasActivity)
			{
				LogMessage(humanizedPacingTelemetrySnapshot.ToLogMessage());
			}
			GameCompleted?.Invoke(constructedGameResult);
			lastActiveMatchState = null;
			matchEpoch.CompleteMatch();
		}
	}

	private static bool IsMainlandRegion(string? region)
	{
		if (!string.Equals(region, "CN", StringComparison.OrdinalIgnoreCase))
		{
			return string.Equals(region, "中国", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private static ConstructedSettings UseFastActiveTiming(ConstructedSettings settings)
	{
		return settings with
		{
			PollIntervalMs = Math.Min(settings.PollIntervalMs, 180)
		};
	}

	internal static ConstructedSettings ApplyStrategyRuntimeProfile(ConstructedSettings settings, string? strategyName)
	{
		if (string.Equals(strategyName, "BuiltInConstructedBasic", StringComparison.OrdinalIgnoreCase))
		{
			return settings with
			{
				PollIntervalMs = 450,
				EnableHumanizedAutomation = false
			};
		}
		ConstructedSettings constructedSettings = UseFastActiveTiming(settings);
		if (!SupportsHumanizedAutomation(strategyName))
		{
			return constructedSettings with
			{
				EnableHumanizedAutomation = false
			};
		}
		return constructedSettings;
	}

	internal static bool SupportsHumanizedAutomation(string? strategyName)
	{
		if (!(strategyName == "NeteaseFileConstructed") && !string.Equals(strategyName, "NeteaseNativeConstructed", StringComparison.OrdinalIgnoreCase) && !string.Equals(strategyName, "NeteaseNativeArena", StringComparison.OrdinalIgnoreCase) && !string.Equals(strategyName, "NeteaseBoxConstructed", StringComparison.OrdinalIgnoreCase) && !string.Equals(strategyName, "NeteaseDirectConstructed", StringComparison.OrdinalIgnoreCase) && !string.Equals(strategyName, "NeteaseBoxArena", StringComparison.OrdinalIgnoreCase))
		{
			return string.Equals(strategyName, "NeteaseDirectArena", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	internal static int SuccessfulActionSettleDelayMs(string? strategyName, ConstructedActionType actionType, bool ropeActive, Func<int, int, int>? nextDelayMs = null)
	{
		bool flag = !string.Equals(strategyName, "BuiltInConstructedBasic", StringComparison.OrdinalIgnoreCase) | ropeActive;
		if (!flag)
		{
			bool flag2 = (uint)(actionType - 16) <= 1u;
			flag = flag2;
		}
		if (flag)
		{
			return 0;
		}
		int num;
		int num2;
		if (actionType != ConstructedActionType.EndTurn)
		{
			num = 260;
			num2 = 520;
		}
		else
		{
			num = 180;
			num2 = 360;
		}
		return Math.Clamp((nextDelayMs ?? new Func<int, int, int>(Random.Shared.Next))(num, num2 + 1), num, num2);
	}

	internal static int BuiltInBasicChoiceSettleDelayMs(bool ropeActive, Func<int, int, int>? nextDelayMs = null)
	{
		if (ropeActive)
		{
			return 0;
		}
		return Math.Clamp((nextDelayMs ?? new Func<int, int, int>(Random.Shared.Next))(900, 1501), 900, 1500);
	}

	internal static bool UsesLegacyEndTurnObjectFallback(string? strategyName)
	{
		return !string.Equals(strategyName, "BuiltInConstructedBasic", StringComparison.OrdinalIgnoreCase);
	}

	private static bool ShouldWaitForConcedeResolution(string? submittedMatchId, ConstructedGameState state)
	{
		if (!string.IsNullOrWhiteSpace(submittedMatchId) && string.Equals(submittedMatchId, state.MatchId, StringComparison.Ordinal) && state.Result == ConstructedGameResult.Unknown)
		{
			return state.Phase != ConstructedPhase.GameOver;
		}
		return false;
	}

	private static bool IsCoinAction(ConstructedAction action, ConstructedGameState state)
	{
		if (action.Parameters.TryGetValue("plan.cardId", out string value) && string.Equals(value, "GAME_005", StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}
		ConstructedEntity constructedEntity = state.Hand.FirstOrDefault((ConstructedEntity card) => string.Equals(card.EntityId, action.SourceEntityId, StringComparison.OrdinalIgnoreCase));
		if ((object)constructedEntity != null)
		{
			if (!string.Equals(constructedEntity.CardId, "GAME_005", StringComparison.OrdinalIgnoreCase) && !constructedEntity.CardId.Contains("COIN", StringComparison.OrdinalIgnoreCase))
			{
				return constructedEntity.Name.Contains("幸运币", StringComparison.Ordinal);
			}
			return true;
		}
		return false;
	}

	private static bool SameLiveAction(ConstructedAction live, ConstructedAction planned)
	{
		if (live.Type == planned.Type && string.Equals(live.SourceEntityId, planned.SourceEntityId, StringComparison.OrdinalIgnoreCase))
		{
			if (!string.IsNullOrWhiteSpace(planned.TargetEntityId))
			{
				return string.Equals(live.TargetEntityId, planned.TargetEntityId, StringComparison.OrdinalIgnoreCase);
			}
			return true;
		}
		return false;
	}

	private static ConstructedGameState SuppressUsedLocationActions(ConstructedGameState state, IReadOnlySet<string> usedLocationSourceIds)
	{
		if (usedLocationSourceIds.Count == 0)
		{
			return state;
		}
		ConstructedAction[] array = state.CurrentPlayableActions.Where((ConstructedAction action) =>
		{
			ConstructedActionType type = action.Type;
			bool flag = (uint)(type - 10) <= 1u;
			return !flag || string.IsNullOrWhiteSpace(action.SourceEntityId) || !usedLocationSourceIds.Contains(action.SourceEntityId);
		}).ToArray();
		if (array.Length != state.CurrentPlayableActions.Count)
		{
			return state with
			{
				CurrentPlayableActions = array
			};
		}
		return state;
	}

	private static ConstructedAction? TryBuildNewcomerControlBoardAction(ConstructedGameState state)
	{
		if (state.Phase != ConstructedPhase.LocalTurn || Enumerable.Count(state.EnemyBoard, IsKilledByLightningStorm) < 3)
		{
			return null;
		}
		ConstructedEntity constructedEntity = (from card in (from card in state.Hand
				where IsLightningStorm(card.CardId)
				where card.Cost <= Math.Max(0, state.ManaAvailable)
				select card).Where(IsPlayableNewcomerCard)
			where state.CurrentPlayableActions.Any((ConstructedAction action) => action.Type == ConstructedActionType.PlayCard && string.Equals(action.SourceEntityId, card.EntityId, StringComparison.OrdinalIgnoreCase))
			orderby card.Cost
			select card).ThenBy((ConstructedEntity card) => card.EntityId, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
		if ((object)constructedEntity == null)
		{
			return null;
		}
		int value = Enumerable.Count(state.EnemyBoard, IsKilledByLightningStorm);
		Dictionary<string, string> parameters = new Dictionary<string, string>(constructedEntity.Tags, StringComparer.OrdinalIgnoreCase)
		{
			["cost"] = constructedEntity.Cost.ToString(),
			["hsauto.newcomerQuestId"] = "660",
			["hsauto.lightningStormKillableCount"] = value.ToString()
		};
		return new ConstructedAction
		{
			Type = ConstructedActionType.PlayCard,
			SourceEntityId = constructedEntity.EntityId,
			ExpectedCost = constructedEntity.Cost,
			Confidence = 1.0,
			Parameters = parameters,
			Reason = $"控制场面任务：闪电风暴可立即击杀 {value} 个敌方随从，优先打出"
		};
	}

	private static bool IsKilledByLightningStorm(ConstructedEntity entity)
	{
		if (entity.Zone == ConstructedZone.EnemyBoard && entity.IsMinion && !entity.IsLocation && !entity.HasDivineShield && !entity.HasImmune)
		{
			int health = entity.Health;
			if (health > 0)
			{
				return health <= 3;
			}
			return false;
		}
		return false;
	}

	private static bool IsLightningStorm(string cardId)
	{
		if (!string.Equals(cardId, "CORE_EX1_259", StringComparison.OrdinalIgnoreCase))
		{
			return string.Equals(cardId, "EX1_259", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private static bool IsPlayableNewcomerCard(ConstructedEntity card)
	{
		if (card.Tags.TryGetValue("unity.locked", out string value) && string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}
		string value2;
		bool result = default;
		return (!card.Tags.TryGetValue("unity.hasResponse", out value2) || !bool.TryParse(value2, out result)) | result;
	}

	private static bool IsLocationPlay(ConstructedAction action, ConstructedGameState state)
	{
		ConstructedActionType type = action.Type;
		if ((uint)(type - 5) > 1u)
		{
			return false;
		}
		return state.Hand.Any((ConstructedEntity card) => card.IsLocation && string.Equals(card.EntityId, action.SourceEntityId, StringComparison.OrdinalIgnoreCase));
	}

	private static bool ShouldWaitForSpellburstDraw(ConstructedAction action)
	{
		string value;
		bool result = default;
		return (action.Parameters.TryGetValue("plan.waitForSpellburstDraw", out value) && bool.TryParse(value, out result)) & result;
	}

	private static bool ShouldWaitForChoicePrompt(ConstructedAction action, ConstructedGameState state)
	{
		ConstructedActionType type = action.Type;
		bool flag = (uint)(type - 5) <= 1u;
		if (!flag || string.IsNullOrWhiteSpace(action.SourceEntityId))
		{
			return false;
		}
		ConstructedEntity constructedEntity = state.Hand.FirstOrDefault((ConstructedEntity card) => string.Equals(card.EntityId, action.SourceEntityId, StringComparison.OrdinalIgnoreCase));
		if ((object)constructedEntity == null)
		{
			return false;
		}
		if (constructedEntity.Mechanics.Any((string mechanic) => mechanic.Equals("DISCOVER", StringComparison.OrdinalIgnoreCase) || mechanic.Equals("CHOOSE_ONE", StringComparison.OrdinalIgnoreCase)))
		{
			return true;
		}
		string text = constructedEntity.RulesText + " " + constructedEntity.Tags.GetValueOrDefault("unity.cardText", "");
		if (!text.Contains("发现", StringComparison.Ordinal) && !text.Contains("Discover", StringComparison.OrdinalIgnoreCase) && !text.Contains("抉择", StringComparison.Ordinal) && !text.Contains("Choose One", StringComparison.OrdinalIgnoreCase) && !text.Contains("回溯", StringComparison.Ordinal))
		{
			return text.Contains("Rewind", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private static TimeSpan ChoicePromptWaitDuration(ConstructedAction action, ConstructedGameState state)
	{
		if (string.IsNullOrWhiteSpace(action.SourceEntityId))
		{
			return TimeSpan.FromSeconds(7.0);
		}
		ConstructedEntity constructedEntity = state.Hand.FirstOrDefault((ConstructedEntity card) => string.Equals(card.EntityId, action.SourceEntityId, StringComparison.OrdinalIgnoreCase));
		string text = (((object)constructedEntity == null) ? "" : (constructedEntity.RulesText + " " + constructedEntity.Tags.GetValueOrDefault("unity.cardText", "")));
		if (!text.Contains("回溯", StringComparison.Ordinal) && !text.Contains("Rewind", StringComparison.OrdinalIgnoreCase))
		{
			return TimeSpan.FromSeconds(7.0);
		}
		return TimeSpan.FromSeconds(22.0);
	}

	internal static bool ShouldWaitForExpectedChoicePrompt(string? strategyName, ConstructedGameState state, DateTimeOffset fallbackDeadline, DateTimeOffset now)
	{
		if (state.Phase != ConstructedPhase.LocalTurn)
		{
			return false;
		}
		if (now < fallbackDeadline)
		{
			return true;
		}
		if (string.Equals(strategyName, "BuiltInConstructedBasic", StringComparison.OrdinalIgnoreCase))
		{
			return ReadOptionsPacketId(state) <= 0;
		}
		return false;
	}

	private static bool ShouldReplanAfter(ConstructedAction action)
	{
		string value;
		bool result = default;
		if (action.Type != ConstructedActionType.Attack)
		{
			return (action.Parameters.TryGetValue("plan.replanAfter", out value) && bool.TryParse(value, out result)) & result;
		}
		return true;
	}

	private static bool AttackStateConfirmsSubmission(ConstructedAction action, ConstructedGameState before, ConstructedGameState after)
	{
		if (action.Type != ConstructedActionType.Attack)
		{
			return true;
		}
		if (!string.Equals(before.MatchId, after.MatchId, StringComparison.Ordinal) || before.Turn != after.Turn || after.Phase != ConstructedPhase.LocalTurn)
		{
			return true;
		}
		ConstructedEntity constructedEntity = FindEntity(before, action.SourceEntityId);
		ConstructedEntity constructedEntity2 = FindEntity(after, action.SourceEntityId);
		ConstructedEntity constructedEntity3 = FindEntity(before, action.TargetEntityId);
		ConstructedEntity constructedEntity4 = FindEntity(after, action.TargetEntityId);
		if (((object)constructedEntity != null && (object)constructedEntity2 == null) || ((object)constructedEntity3 != null && (object)constructedEntity4 == null))
		{
			return true;
		}
		if (EntityCombatStateChanged(constructedEntity, constructedEntity2) || EntityCombatStateChanged(constructedEntity3, constructedEntity4) || before.OpponentHealth != after.OpponentHealth || before.OpponentArmor != after.OpponentArmor || before.HeroHealth != after.HeroHealth || before.HeroArmor != after.HeroArmor)
		{
			return true;
		}
		bool flag = after.CurrentPlayableActions.Any((ConstructedAction candidate) => candidate.Type == ConstructedActionType.Attack && string.Equals(candidate.SourceEntityId, action.SourceEntityId, StringComparison.OrdinalIgnoreCase) && string.Equals(candidate.TargetEntityId, action.TargetEntityId, StringComparison.OrdinalIgnoreCase));
		bool flag2 = ((object)constructedEntity2 != null && constructedEntity2.CanAttack) || after.CurrentPlayableActions.Any((ConstructedAction candidate) => candidate.Type == ConstructedActionType.Attack && string.Equals(candidate.SourceEntityId, action.SourceEntityId, StringComparison.OrdinalIgnoreCase));
		if (!flag)
		{
			return !flag2;
		}
		return false;
	}

	private static bool CardPlayStateConfirmsSubmission(ConstructedAction action, ConstructedGameState before, ConstructedGameState after)
	{
		ConstructedActionType type = action.Type;
		if ((uint)(type - 5) > 1u)
		{
			return true;
		}
		bool flag = !string.Equals(before.MatchId, after.MatchId, StringComparison.Ordinal) || before.Turn != after.Turn;
		if (!flag)
		{
			ConstructedPhase phase = after.Phase;
			bool flag2 = (uint)(phase - 5) <= 1u;
			flag = flag2;
		}
		if (flag || after.Phase != ConstructedPhase.LocalTurn)
		{
			return true;
		}
		if (!after.Hand.Any((ConstructedEntity card) => string.Equals(card.EntityId, action.SourceEntityId, StringComparison.OrdinalIgnoreCase)))
		{
			return true;
		}
		if (!after.FriendlyBoard.Any((ConstructedEntity card) => string.Equals(card.EntityId, action.SourceEntityId, StringComparison.OrdinalIgnoreCase)))
		{
			return after.ManaAvailable < before.ManaAvailable;
		}
		return true;
	}

	private static bool EntityCombatStateChanged(ConstructedEntity? before, ConstructedEntity? after)
	{
		if ((object)before == null || (object)after == null)
		{
			return false;
		}
		if (before.Health == after.Health && before.Damage == after.Damage && before.HasDivineShield == after.HasDivineShield && before.CanAttack == after.CanAttack)
		{
			return ReadAttackCount(before) != ReadAttackCount(after);
		}
		return true;
	}

	private static int ReadAttackCount(ConstructedEntity entity)
	{
		string[] array = new string[3] { "NUM_ATTACKS_THIS_TURN", "numAttacksThisTurn", "unity.numAttacksThisTurn" };
		foreach (string key in array)
		{
			if (entity.Tags.TryGetValue(key, out string value) && int.TryParse(value, out var result))
			{
				return result;
			}
		}
		return 0;
	}

	private static ConstructedEntity? FindEntity(ConstructedGameState state, string? entityId)
	{
		if (string.IsNullOrWhiteSpace(entityId))
		{
			return null;
		}
		if (string.Equals(state.LocalHero?.EntityId, entityId, StringComparison.OrdinalIgnoreCase))
		{
			return state.LocalHero;
		}
		if (string.Equals(state.OpponentHero?.EntityId, entityId, StringComparison.OrdinalIgnoreCase))
		{
			return state.OpponentHero;
		}
		return state.FriendlyBoard.Concat(state.EnemyBoard).FirstOrDefault((ConstructedEntity card) => string.Equals(card.EntityId, entityId, StringComparison.OrdinalIgnoreCase));
	}

	private static int ReadOptionsPacketId(ConstructedGameState state)
	{
		if (!state.Tags.TryGetValue("unity.optionsPacketId", out string value) || !int.TryParse(value, out var result))
		{
			return 0;
		}
		return result;
	}

	private static bool ShouldWaitForEndTurnTransition(string matchId, int turn, DateTimeOffset deadline, ConstructedGameState state, DateTimeOffset now)
	{
		if (string.Equals(matchId, state.MatchId, StringComparison.Ordinal) && turn == state.Turn && state.Phase == ConstructedPhase.LocalTurn)
		{
			return now < deadline;
		}
		return false;
	}

	private ConstructedSettings RefreshConstructedSettings(Func<ConstructedSettings>? settingsProvider, ConstructedSettings currentSettings, UnityBridgeConstructedGameStateReader reader, ref DateTimeOffset nextNavigationAttempt)
	{
		if (settingsProvider == null)
		{
			return currentSettings;
		}
		ConstructedSettings constructedSettings;
		try
		{
			constructedSettings = settingsProvider();
		}
		catch (Exception ex) when (!MemoryFailure.Is(ex))
		{
			LogMessage("读取传统运行设置失败：" + ex.Message);
			return currentSettings;
		}
		if (constructedSettings == currentSettings)
		{
			return currentSettings;
		}
		reader.SetFormat(constructedSettings.Format);
		nextNavigationAttempt = DateTimeOffset.MinValue;
		LogMessage("传统运行设置已更新：格式 " + FormatLabel(constructedSettings.Format) + "，" + (string.IsNullOrWhiteSpace(constructedSettings.DeckName) ? $"套牌索引 {constructedSettings.DeckIndex.GetValueOrDefault() + 1}" : ("套牌 " + constructedSettings.DeckName)) + (constructedSettings.DryRun ? "，演练模式" : "，真实执行") + (constructedSettings.AutoQueue ? "，对局后继续" : "，对局后停止") + (constructedSettings.EnableHumanizedAutomation ? "，最强AI拟人开启" : "，最强AI拟人未生效") + (constructedSettings.AutoConcede ? "，自动投降" : "") + (constructedSettings.WinThenConcede ? $"，赢{constructedSettings.WinsBeforeConcede}投{constructedSettings.ConcedesAfterWins}" : "") + (constructedSettings.EnableNeteaseBoxLowWinRateAutoConcede ? $"，最强AI低于{constructedSettings.NeteaseBoxLowWinRateConcedeThresholdPercent}%投降" : "") + (constructedSettings.EnableNeteaseStallConcedeProtection ? "，最强AI卡住烧绳投降保护开启" : ""));
		return constructedSettings;
	}

	private ConstructedGameState ApplyFailedSourceSuppression(ConstructedGameState state, IDictionary<string, FailedSourceState> failedSourceStates)
	{
		PruneFailedSourceStates(state, failedSourceStates);
		HashSet<string> suppressedIds = (from item in failedSourceStates.Values
			where item.Suppressed
			select item.SourceEntityId).ToHashSet(StringComparer.OrdinalIgnoreCase);
		if (suppressedIds.Count == 0)
		{
			return state;
		}
		ConstructedEntity[] array = (from power in state.GetLocalHeroPowers()
			where !suppressedIds.Contains(power.EntityId)
			select power).ToArray();
		return state with
		{
			Hand = state.Hand.Where((ConstructedEntity card) => !suppressedIds.Contains(card.EntityId)).ToArray(),
			LocalHeroPower = array.FirstOrDefault(),
			LocalHeroPowers = array,
			CurrentPlayableActions = state.CurrentPlayableActions.Where((ConstructedAction action) => string.IsNullOrWhiteSpace(action.SourceEntityId) || !suppressedIds.Contains(action.SourceEntityId)).ToArray()
		};
	}

	private void TrackActionResultForSourceSuppression(ConstructedGameState state, ConstructedActionExecutionResult result, IDictionary<string, FailedSourceState> failedSourceStates)
	{
		string sourceEntityId = result.Action?.SourceEntityId;
		bool flag = !string.IsNullOrWhiteSpace(sourceEntityId) && state.Hand.Any((ConstructedEntity card) => string.Equals(card.EntityId, sourceEntityId, StringComparison.OrdinalIgnoreCase));
		bool flag2 = !string.IsNullOrWhiteSpace(sourceEntityId) && state.GetLocalHeroPowers().Any((ConstructedEntity power) => string.Equals(power.EntityId, sourceEntityId, StringComparison.OrdinalIgnoreCase));
		if (string.IsNullOrWhiteSpace(sourceEntityId) || (!flag && !flag2))
		{
			return;
		}
		string key = FailedSourceKey(state, sourceEntityId);
		if (result.Succeeded)
		{
			failedSourceStates.Remove(key);
			return;
		}
		failedSourceStates.TryGetValue(key, out FailedSourceState value);
		int num = (((object)value == null) ? 1 : (value.Count + 1));
		bool flag3 = num >= 2;
		failedSourceStates[key] = new FailedSourceState(sourceEntityId, num, flag3);
		if (flag3 && ((object)value == null || !value.Suppressed))
		{
			ConstructedEntity constructedEntity = state.Hand.FirstOrDefault((ConstructedEntity card) => string.Equals(card.EntityId, sourceEntityId, StringComparison.OrdinalIgnoreCase));
			ConstructedEntity constructedEntity2 = state.GetLocalHeroPowers().FirstOrDefault((ConstructedEntity power) => string.Equals(power.EntityId, sourceEntityId, StringComparison.OrdinalIgnoreCase));
			string value2;
			if (flag2)
			{
				value2 = constructedEntity2?.Name ?? "英雄技能";
			}
			else
			{
				value2 = (string.IsNullOrWhiteSpace(constructedEntity?.Name) ? sourceEntityId : constructedEntity.Name);
			}
			LogMessage($"传统动作连续失败 {num} 次，本回合放弃使用 {value2}，改尝试其他可用动作。");
		}
	}

	private static void PruneFailedSourceStates(ConstructedGameState state, IDictionary<string, FailedSourceState> failedSourceStates)
	{
		string value = $"{state.MatchId}|{state.Turn}|";
		HashSet<string> hashSet = state.Hand.Select((ConstructedEntity card) => card.EntityId).ToHashSet(StringComparer.OrdinalIgnoreCase);
		foreach (ConstructedEntity localHeroPower in state.GetLocalHeroPowers())
		{
			if (!string.IsNullOrWhiteSpace(localHeroPower.EntityId))
			{
				hashSet.Add(localHeroPower.EntityId);
			}
		}
		string[] array = failedSourceStates.Keys.ToArray();
		foreach (string text in array)
		{
			if (!text.StartsWith(value, StringComparison.Ordinal) || !hashSet.Contains(failedSourceStates[text].SourceEntityId))
			{
				failedSourceStates.Remove(text);
			}
		}
	}

	private static string FailedSourceKey(ConstructedGameState state, string sourceEntityId)
	{
		return $"{state.MatchId}|{state.Turn}|{sourceEntityId}";
	}

	private void PublishSnapshot(DateTimeOffset startedAt, long lastSequence, string status)
	{
		BotRunSnapshot botRunSnapshot = new BotRunSnapshot(startedAt, DateTimeOffset.Now, status, lastSequence, null, null);
		int isActiveGameplay;
		if (_isActiveGameplay)
		{
			IConstructedNavigator? navigator = _navigator;
			isActiveGameplay = ((navigator == null || navigator.ConnectionState != ClientConnectionState.Disconnected) ? 1 : 0);
		}
		else
		{
			isActiveGameplay = 0;
		}
		botRunSnapshot.IsActiveGameplay = (byte)isActiveGameplay != 0;
		botRunSnapshot.ConnectionState = _navigator?.ConnectionState ?? ClientConnectionState.Unknown;
		botRunSnapshot.MatchmakingActivityState = _matchmakingActivityState;
		Snapshot = botRunSnapshot;
		SnapshotChanged?.Invoke(Snapshot);
	}

	private static string BuildStatus(ConstructedGameState state, IConstructedNavigator? navigator)
	{
		if (state.Result != ConstructedGameResult.Unknown)
		{
			if (string.IsNullOrWhiteSpace(navigator?.BlockingStatus))
			{
				return "传统对局结束";
			}
			return navigator.BlockingStatus;
		}
		ConstructedPhase phase = state.Phase;
		bool flag = (((uint)phase <= 1u || phase == ConstructedPhase.GameOver) ? true : false);
		if (flag && !string.IsNullOrWhiteSpace(navigator?.BlockingStatus))
		{
			return navigator.BlockingStatus;
		}
		switch (state.Phase)
		{
		case ConstructedPhase.Queue:
			return "传统对战匹配中";
		case ConstructedPhase.Mulligan:
			return "传统起手换牌";
		case ConstructedPhase.LocalTurn:
			return "传统我方回合";
		case ConstructedPhase.OpponentTurn:
			return "传统对手回合";
		case ConstructedPhase.Discover:
		case ConstructedPhase.Choice:
			return "传统选择阶段";
		case ConstructedPhase.GameOver:
			return "传统对局结束";
		default:
			return "传统运行中";
		}
	}

	private static bool ShouldTrackMatchTimer(ConstructedGameState state)
	{
		bool flag = state.Result == ConstructedGameResult.Unknown;
		if (flag)
		{
			ConstructedPhase phase = state.Phase;
			bool flag2 = (uint)(phase - 2) <= 4u;
			flag = flag2;
		}
		return flag;
	}

	internal static bool IsUnsettledActiveMatchState(ConstructedGameState state)
	{
		if (state.Result == ConstructedGameResult.Unknown)
		{
			return ShouldTrackMatchTimer(state);
		}
		return false;
	}

	private static string BuildSummary(IReadOnlyList<ConstructedAction> actions)
	{
		if (actions.Count == 0)
		{
			return "无动作";
		}
		return string.Join("; ", from action in actions.Take(3)
			select action.ToString()) + ((actions.Count > 3) ? $" 等 {actions.Count} 个动作" : "");
	}

	private static string FormatActionSummary(ConstructedAction? action)
	{
		if ((object)action != null)
		{
			return action.ToString();
		}
		return "未知动作";
	}

	private static string BuildDecisionLogPrefix(string strategyName, bool dryRun, bool isArenaStrategy)
	{
		string text = (isArenaStrategy ? "竞技场" : "传统");
		string text2 = (dryRun ? (text + "演算动作") : (text + "决策动作"));
		string text3 = (isArenaStrategy ? ArenaStrategyCatalog.Display(strategyName) : FormatStrategyName(strategyName));
		return text2 + "[" + text3 + "]：";
	}

	private static string FormatStrategyName(string? strategyName)
	{
		HbConstructedStrategyDescriptor hbConstructedStrategyDescriptor = HbConstructedStrategyCatalog.Find(strategyName);
		if ((object)hbConstructedStrategyDescriptor != null)
		{
			return hbConstructedStrategyDescriptor.Label;
		}
		switch (strategyName)
		{
		default:
			if (strategyName.Length != 0)
			{
				goto case null;
			}
			goto IL_0075;
		case null:
			if (strategyName != null)
			{
				return strategyName;
			}
			goto IL_0075;
		case "BuiltInWildAggroShadowPriest":
			return "狂野暗牧";
		case "BuiltInConstructedBasic":
			return "传统基础";
		case "NeteaseBoxConstructed":
			return "最强AI";
		case "NeteaseBoxArena":
			{
				return "更强AI";
			}
			IL_0075:
			return "未知";
		}
	}

	private static string BuildStateLogKey(ConstructedGameState state)
	{
		return string.Join("|", state.MatchId, state.Turn, state.Phase, state.ManaAvailable, state.ManaTotal, state.Hand.Count, state.FriendlyBoard.Count, state.EnemyBoard.Count, state.HeroHealth, state.OpponentHealth);
	}

	private static bool ShouldLogChange(string key, ref string? previousKey, ref DateTimeOffset previousAt, TimeSpan repeatInterval)
	{
		DateTimeOffset now = DateTimeOffset.Now;
		if (!string.Equals(key, previousKey, StringComparison.Ordinal) || now - previousAt >= repeatInterval)
		{
			previousKey = key;
			previousAt = now;
			return true;
		}
		return false;
	}

	private static bool IsExecutableAction(ConstructedAction action)
	{
		ConstructedActionType type = action.Type;
		if (type != ConstructedActionType.NoOp)
		{
			return type != ConstructedActionType.Wait;
		}
		return false;
	}

	private static string FormatLabel(ConstructedFormat format)
	{
		return format switch
		{
			ConstructedFormat.Wild => "狂野模式", 
			ConstructedFormat.Casual => "休闲模式", 
			_ => "标准模式", 
		};
	}

	private static string FormatPhaseLabel(ConstructedPhase phase)
	{
		return phase switch
		{
			ConstructedPhase.Queue => "匹配中", 
			ConstructedPhase.Mulligan => "起手换牌", 
			ConstructedPhase.LocalTurn => "我方回合", 
			ConstructedPhase.OpponentTurn => "对手回合", 
			ConstructedPhase.Discover => "发现选择", 
			ConstructedPhase.Choice => "选择阶段", 
			ConstructedPhase.GameOver => "对局结束", 
			ConstructedPhase.Unknown => "未知阶段", 
			_ => phase.ToString(), 
		};
	}

	private static string FormatResultLabel(ConstructedGameResult result)
	{
		return result switch
		{
			ConstructedGameResult.Win => "胜利", 
			ConstructedGameResult.Loss => "失败", 
			ConstructedGameResult.Draw => "平局", 
			_ => "未知", 
		};
	}

	private static string FormatAutomaticConcedeReason(AutomaticConcedeReason reason, ConstructedSettings settings)
	{
		return reason switch
		{
			AutomaticConcedeReason.AfterWin => $"赢{settings.WinsBeforeConcede}投{settings.ConcedesAfterWins}", 
			AutomaticConcedeReason.RankControl => "控制分段", 
			_ => "传统自动投降", 
		};
	}

	private void LogMessage(string message)
	{
		Log?.Invoke($"[{DateTime.Now:HH:mm:ss}] {message}");
	}
}
