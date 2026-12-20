using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Automation;
using HsAuto.Core.Configuration;
using HsAuto.Core.Ipc;
using HsAuto.Core.Models;
using HsAuto.Core.Monitoring;
using HsAuto.Core.Statistics;
using HsAuto.Core.Strategy;

namespace HsAuto.Core.Bot;

public sealed class BotRunner
{
	private sealed record BattlegroundsAccelerationConfiguration(bool QuickCombatEnabled, bool TimeGearEnabled, decimal Multiplier);

	private sealed record BattlegroundsScoreControlConfiguration(bool Enabled, int TargetRating);

	private sealed record NeteaseBoxRecoveryConfiguration(bool Enabled, int StallTimeoutSeconds, int CooldownSeconds);

	private sealed class TurnPlan
	{
		public long PlanId { get; set; }

		public string MatchId { get; set; } = "";

		public int Turn { get; set; }

		public string StrategyName { get; set; } = "";

		public IReadOnlyList<BotAction> Actions { get; set; } = Array.Empty<BotAction>();

		public DateTimeOffset CreatedAt { get; set; }

		public int NextIndex { get; set; }
	}

	private const int DirectStrategyPostActionDelayMs = 25;

	private const int DirectStrategyFailureDelayMs = 750;

	private static readonly TimeSpan DirectStrategyFullStateHeartbeat = TimeSpan.FromSeconds(3.0);

	private static readonly TimeSpan DirectStrategyChoiceStateHeartbeat = TimeSpan.FromMilliseconds(500.0);

	private static readonly TimeSpan DirectStrategyPulseRetryDelay = TimeSpan.FromSeconds(5.0);

	private readonly IBattlegroundsStrategy _fallbackStrategy = new HeuristicBattlegroundsStrategy();

	private readonly object _accelerationConfigurationLock = new object();

	private readonly object _scoreControlConfigurationLock = new object();

	private readonly object _neteaseBoxRecoveryConfigurationLock = new object();

	private BattlegroundsAccelerationConfiguration? _pendingAccelerationConfiguration;

	private BattlegroundsScoreControlConfiguration? _pendingScoreControlConfiguration;

	private NeteaseBoxRecoveryConfiguration? _pendingNeteaseBoxRecoveryConfiguration;

	private bool _isActiveGameplay;

	private HearthstoneClientNavigator? _clientNavigator;

	private bool _autoClaimAchievementsEnabled;

	private bool _autoClaimRewardTrackEnabled;

	private bool _autoContinueJourneyEnabled;

	private MatchmakingActivityState _matchmakingActivityState;

	public Func<CancellationToken, Task>? MainMenuStable { get; set; }

	public Func<Action<string>, CancellationToken, Task>? AnniversaryRewardClaim { get; set; }

	public BotRunSnapshot Snapshot { get; private set; } = BotRunSnapshot.Empty;

	public event Action<string>? Log;

	public event Action<BotRunSnapshot>? SnapshotChanged;

	public event Action? GameCompleted;

	public event Action<CompletedGameSummary>? MatchCompleted;

	public event Action<CompletedGameSummary>? MatchExperienceUpdated;

	public event Action<string>? FatalError;

	public event Action<BridgeResponse>? AccelerationConfigurationChanged;

	public event Action<int, int>? ScoreControlTargetAdjusted;

	public event Action<UnityBridgeCallTiming>? BridgeCallCompleted;

	public void SetAutoContinueJourneyEnabled(bool enabled)
	{
		Volatile.Write(ref _autoContinueJourneyEnabled, enabled);
	}

	public void SetAutoClaimRewardTrackEnabled(bool enabled)
	{
		Volatile.Write(ref _autoClaimRewardTrackEnabled, enabled);
	}

	public void SetAutoClaimAchievementsEnabled(bool enabled)
	{
		Volatile.Write(ref _autoClaimAchievementsEnabled, enabled);
	}

	public void QueueBattlegroundsAcceleration(BotSettings settings)
	{
		ArgumentNullException.ThrowIfNull(settings, "settings");
		lock (_accelerationConfigurationLock)
		{
			_pendingAccelerationConfiguration = new BattlegroundsAccelerationConfiguration(settings.EnableBattlegroundsQuickCombat, settings.EnableBattlegroundsTimeGear, settings.BattlegroundsTimeGearMultiplier);
		}
	}

	public void QueueBattlegroundsScoreControl(BotSettings settings)
	{
		ArgumentNullException.ThrowIfNull(settings, "settings");
		lock (_scoreControlConfigurationLock)
		{
			_pendingScoreControlConfiguration = new BattlegroundsScoreControlConfiguration(settings.EnableBattlegroundsScoreControl, settings.BattlegroundsScoreTarget);
		}
	}

	public void QueueNeteaseBoxRecoverySettings(BotSettings settings)
	{
		ArgumentNullException.ThrowIfNull(settings, "settings");
		lock (_neteaseBoxRecoveryConfigurationLock)
		{
			_pendingNeteaseBoxRecoveryConfiguration = new NeteaseBoxRecoveryConfiguration(settings.EnableNeteaseBoxBattlegroundsAutoRecovery, BotSettingsPolicy.NormalizeNeteaseBoxStallTimeoutSeconds(settings.NeteaseBoxBattlegroundsStallTimeoutSeconds), BotSettingsPolicy.NormalizeNeteaseBoxRecoveryCooldownSeconds(settings.NeteaseBoxBattlegroundsRecoveryCooldownSeconds));
		}
	}

	public async Task RunAsync(BotSettings settings, IBattlegroundsStrategy strategy, IActionExecutor? actionExecutor, CancellationToken cancellationToken, Func<CancellationToken, Task<string?>>? postGameRunLimitCheck = null, Func<CancellationToken, Task<MatchStartPreflightResult>>? beforeMatchStartCheck = null, Func<MatchStartPreflightResult?>? beforeQueuePreparationCheck = null)
	{
		_isActiveGameplay = false;
		_clientNavigator = null;
		SetAutoClaimAchievementsEnabled(settings.AutoClaimAchievements);
		SetAutoContinueJourneyEnabled(settings.AutoContinueJourney);
		SetAutoClaimRewardTrackEnabled(settings.AutoClaimRewardTrack);
		_matchmakingActivityState = MatchmakingActivityState.NotMatching;
		IBattlegroundsStrategy activeStrategy = strategy;
		int pollIntervalMs = (UsesLatestStateExecution(activeStrategy) ? Math.Min(settings.PollIntervalMs, 200) : settings.PollIntervalMs);
		HearthstoneClientNavigator clientNavigator;
		long lastStateSequence;
		DateTimeOffset startedAt;
		PostGameMatchmakingRecoveryTracker postGameRecoveryTracker;
		bool postGameTimeoutLogged;
		using (SharedMemoryGameBridge bridge = new SharedMemoryGameBridge(settings.ChannelPrefix))
		{
			UnityBridgeClient unityClient = (settings.UseUnityBridgeState ? new UnityBridgeClient(settings.UnityBridgePipeName) : null);
			UnityBridgeGameStateReader unityStateReader = (settings.UseUnityBridgeState ? new UnityBridgeGameStateReader(unityClient, strategy is NeteaseDirectBattlegroundsStrategy, settings.EnableBattlegroundsTopFourConcede, strategy is HeuristicBattlegroundsDuosStrategy) : null);
			clientNavigator = ((settings.UseUnityBridgeState && settings.ExecuteExternalAutomation && settings.AutoNavigateToBattlegrounds && unityClient != null) ? new HearthstoneClientNavigator(unityClient, (settings.UnityBridgeProcessId > 0) ? new int?(settings.UnityBridgeProcessId) : ((int?)null), settings.EnableReconnectDiagnostics, settings.AutoClaimRewardTrack, TimeSpan.FromMinutes(Math.Clamp(settings.MatchmakingTimeoutMinutes, 1, 60)), IsMainlandRegion(settings.HearthstoneRegion), null, strategy is NeteaseDirectBattlegroundsStrategy)
			{
				BattlegroundsDuosEnabled = ScriptRunMode.IsBattlegroundsDuos(settings.RunMode)
			} : null);
			if (clientNavigator != null)
			{
				clientNavigator.MainMenuStable = MainMenuStable;
				clientNavigator.AnniversaryRewardClaim = AnniversaryRewardClaim;
			}
			using HearthstoneForegroundGuard foregroundGuard = ((settings.ExecuteExternalAutomation && settings.UnityBridgeProcessId > 0) ? new HearthstoneForegroundGuard(settings.UnityBridgeProcessId) : null);
			lastStateSequence = -1L;
			startedAt = DateTimeOffset.Now;
			bool humanizedPacingEnabled = false;
			HumanizedDelayModel delayModel = new HumanizedDelayModel();
			BattlegroundsHumanizedPacingScheduler humanizedPacingScheduler = new BattlegroundsHumanizedPacingScheduler(null, null, delayModel);
			HumanizedPacingTelemetry humanizedTelemetry = new HumanizedPacingTelemetry();
			BattlegroundsOpeningHeroSelectionGate openingHeroSelectionGate = new BattlegroundsOpeningHeroSelectionGate();
			BattlegroundsTutorialStartupCoordinator tutorialStartup = ((clientNavigator != null && unityClient != null) ? new BattlegroundsTutorialStartupCoordinator(unityClient) : null);
			StartupMatchmakingRecoveryTracker startupMatchmakingRecoveryTracker = ((clientNavigator == null) ? null : new StartupMatchmakingRecoveryTracker(startedAt));
			bool startupMatchmakingTimeoutLogged = false;
			DateTimeOffset nextNavigationAttempt = DateTimeOffset.MinValue;
			DateTimeOffset lastGameplayObserved = DateTimeOffset.MinValue;
			string lastStateLogKey = null;
			DateTimeOffset lastStateLogAt = DateTimeOffset.MinValue;
			string lastDecisionLogKey = null;
			DateTimeOffset lastDecisionLogAt = DateTimeOffset.MinValue;
			DateTimeOffset lastBridgePerformanceLogAt = DateTimeOffset.MinValue;
			TurnPlan activeTurnPlan = null;
			int? activeRecruitTurn = null;
			bool currentRecruitTurnHadPlan = false;
			long nextTurnPlanId = 1L;
			BattlegroundsMatchTimeoutTracker matchTimeout = new BattlegroundsMatchTimeoutTracker();
			bool timeoutStatusPublished = false;
			postGameRecoveryTracker = new PostGameMatchmakingRecoveryTracker();
			postGameTimeoutLogged = false;
			bool hasObservedActiveMatchThisRun = false;
			bool navigationResetForConfirmedGameOver = false;
			BattlegroundsScoreControlConfiguration scoreControlConfiguration = new BattlegroundsScoreControlConfiguration(settings.EnableBattlegroundsScoreControl, settings.BattlegroundsScoreTarget);
			bool scoreControlConcedeIssued = false;
			UnityBridgeObservedState lastDirectFullStateRead = null;
			DateTimeOffset lastDirectFullStateAt = DateTimeOffset.MinValue;
			string lastDirectPulseRevision = null;
			bool directCanIdleOnPulse = false;
			DateTimeOffset directPulseRetryAt = DateTimeOffset.MinValue;
			BattlegroundsGameState lastActiveMatchState = null;
			BattlegroundsGameState lastObservedState = null;
			DateTimeOffset activeMatchStartedAt = DateTimeOffset.MinValue;
			int activeMatchRatingBefore = -1;
			DateTimeOffset pendingPlacementSince = DateTimeOffset.MinValue;
			bool initialGameplayProbeCompleted = false;
			UnityBridgeObservedState pendingInitialPulseRead = null;
			bool preserveSettlementForPlacement = clientNavigator != null;
			bool settlementMayNavigate = true;
			bool confirmedGameOverNavigationPending = false;
			long confirmedGameOverMatchmakingSequenceBaseline = 0L;
			bool staleCompletedGameplayLogged = false;
			if (clientNavigator != null)
			{
				_clientNavigator = clientNavigator;
				clientNavigator.Log += LogMessage;
				clientNavigator.BeforeMatchStartCheck = beforeMatchStartCheck;
				clientNavigator.BeforeQueuePreparationCheck = beforeQueuePreparationCheck;
				clientNavigator.AutoClaimAchievementsEnabled = () => Volatile.Read(in _autoClaimAchievementsEnabled);
				clientNavigator.AutoContinueJourneyEnabled = () => Volatile.Read(in _autoContinueJourneyEnabled);
				clientNavigator.AutoClaimRewardTrackEnabled = () => Volatile.Read(in _autoClaimRewardTrackEnabled);
				if (settings.EnableReconnectDiagnostics)
				{
					LogMessage("离线诊断日志已启用：检测到 ReconnectHelperDialog 时会输出最近 3 分钟页面状态。");
				}
			}
			if (foregroundGuard != null)
			{
				foregroundGuard.Log += (string text5) =>
				{
					LogMessage("前台守卫：" + text5);
				};
				foregroundGuard.Start(cancellationToken);
				LogMessage("前台守卫已启动；启动页前台点击放行，其余炉石自行激活将恢复用户窗口。");
			}
			MatchExperienceTracker experienceTracker = new MatchExperienceTracker((CompletedGameSummary summary) =>
			{
				MatchCompleted?.Invoke(summary);
			}, (CompletedGameSummary summary) =>
			{
				MatchExperienceUpdated?.Invoke(summary);
			});
			if (unityClient != null)
			{
				unityClient.MatchExperienceReceived += experienceTracker.Observe;
				unityClient.CallCompleted += (UnityBridgeCallTiming timing) =>
				{
					BridgeCallCompleted?.Invoke(timing);
					if (timing.Elapsed.TotalMilliseconds >= 150.0 || (!timing.Ok && !string.Equals(timing.Command, "ping", StringComparison.OrdinalIgnoreCase)))
					{
						LogMessage($"UnityBridge 请求 {timing.Command} 耗时 {timing.Elapsed.TotalMilliseconds:0}ms，返回 {timing.ResponseBytes} 字符" + (timing.Ok ? "" : ("，错误：" + timing.Error)));
					}
				};
			}
			if (unityStateReader != null)
			{
				unityStateReader.Log += LogMessage;
			}
			using PostGameScreenMonitor postGameMonitor = ((clientNavigator == null) ? null : new PostGameScreenMonitor(clientNavigator, cancellationToken, () => !preserveSettlementForPlacement || Volatile.Read(in settlementMayNavigate)));
			if (postGameMonitor != null)
			{
				postGameMonitor.Log += LogMessage;
				postGameMonitor.Start();
				LogMessage("结算检测已并入局面读取（精确组件且最多每 2 秒一次）；独立监视器每 30 秒兜底。");
			}
			LogMessage("共享内存通道已打开：" + settings.ChannelPrefix);
			LogMessage((unityStateReader == null) ? "局面来源：共享内存 State 槽。" : "局面来源：Hearthstone.exe UnityBridge 对象树。");
			LogMessage(settings.WriteActions ? "动作写入已启用，客户端可读取 Decision 槽。" : "动作写入未启用，仅做策略演算和日志输出。");
			if (activeStrategy is IInitializableBattlegroundsStrategy initializableBattlegroundsStrategy)
			{
				initializableBattlegroundsStrategy.Log += LogMessage;
				try
				{
					await initializableBattlegroundsStrategy.InitializeAsync(new BattlegroundsStrategyRuntimeContext(settings.UnityBridgeProcessId, settings.UnityBridgePipeName), cancellationToken);
				}
				catch (Exception ex) when (!(ex is OperationCanceledException) && !MemoryFailure.Is(ex))
				{
					string text = activeStrategy.Name + " 初始化失败：" + ex.Message;
					LogMessage(text);
					FatalError?.Invoke(text);
					throw new InvalidOperationException(text, ex);
				}
			}
			bool accelerationConfigured = false;
			if (unityClient != null)
			{
				try
				{
					BridgeResponse bridgeResponse = await ApplyBattlegroundsAccelerationAsync(unityClient, new BattlegroundsAccelerationConfiguration(settings.EnableBattlegroundsQuickCombat, settings.EnableBattlegroundsTimeGear, settings.BattlegroundsTimeGearMultiplier), cancellationToken);
					accelerationConfigured = bridgeResponse.Ok;
					LogMessage(bridgeResponse.Ok ? $"战棋加速配置：快速战斗={(settings.EnableBattlegroundsQuickCombat ? "开" : "关")}，齿轮={(settings.EnableBattlegroundsTimeGear ? $"{settings.BattlegroundsTimeGearMultiplier:0.0}x" : "关")}。" : ("战棋加速配置未生效：" + bridgeResponse.Error));
				}
				catch (Exception ex2) when (!(ex2 is OperationCanceledException) && !MemoryFailure.Is(ex2))
				{
					LogMessage("战棋加速配置失败，继续使用正常速度：" + ex2.Message);
				}
			}
			try
			{
				bool skipNavigationForInitialGameplay = default;
				while (!cancellationToken.IsCancellationRequested)
				{
					int nextLoopDelayMs = pollIntervalMs;
					if (TryPublishPostGameRecoveryTimeout(lastObservedState))
					{
						await Task.Delay(pollIntervalMs, cancellationToken);
						continue;
					}
					if (startupMatchmakingRecoveryTracker != null)
					{
						TimeSpan elapsed;
						if (clientNavigator.MatchStartRequestSequence > 0 || clientNavigator.MatchmakingObservationSequence > 0)
						{
							startupMatchmakingRecoveryTracker.ObserveMatchmakingStarted();
						}
						else if (startupMatchmakingRecoveryTracker.TryGetTimedOutElapsed(DateTimeOffset.Now, out elapsed))
						{
							string text2 = $"{"启动匹配超时请求恢复"}：酒馆战棋脚本启动 {HearthstoneMatchmakingMonitor.FormatElapsed(elapsed)} " + "后仍未提交进入对局匹配，重启炉石客户端和脚本";
							if (!startupMatchmakingTimeoutLogged)
							{
								startupMatchmakingTimeoutLogged = true;
								LogMessage(text2);
							}
							PublishSnapshot(startedAt, lastStateSequence, null, null, text2);
							await Task.Delay(pollIntervalMs, cancellationToken);
							continue;
						}
					}
					BattlegroundsAccelerationConfiguration pendingAcceleration = TakePendingAccelerationConfiguration();
					if ((object)pendingAcceleration != null && unityClient != null)
					{
						try
						{
							BridgeResponse bridgeResponse2 = await ApplyBattlegroundsAccelerationAsync(unityClient, pendingAcceleration, cancellationToken);
							accelerationConfigured |= bridgeResponse2.Ok;
							LogMessage(bridgeResponse2.Ok ? $"战棋加速已实时应用：快速战斗={(pendingAcceleration.QuickCombatEnabled ? "开" : "关")}，齿轮={(pendingAcceleration.TimeGearEnabled ? $"{pendingAcceleration.Multiplier:0.0}x" : "关")}。" : ("战棋加速实时应用失败：" + bridgeResponse2.Error));
						}
						catch (Exception ex3) when (!(ex3 is OperationCanceledException) && !MemoryFailure.Is(ex3))
						{
							LogMessage("战棋加速实时应用失败：" + ex3.Message);
						}
					}
					BattlegroundsScoreControlConfiguration battlegroundsScoreControlConfiguration = TakePendingScoreControlConfiguration();
					if ((object)battlegroundsScoreControlConfiguration != null)
					{
						scoreControlConfiguration = battlegroundsScoreControlConfiguration;
						scoreControlConcedeIssued = false;
						LogMessage("战棋控分已实时应用：" + (battlegroundsScoreControlConfiguration.Enabled ? $"目标 {battlegroundsScoreControlConfiguration.TargetRating} 分" : "关闭") + "。");
					}
					NeteaseBoxRecoveryConfiguration neteaseBoxRecoveryConfiguration = TakePendingNeteaseBoxRecoveryConfiguration();
					if ((object)neteaseBoxRecoveryConfiguration != null)
					{
						settings = settings with
						{
							EnableNeteaseBoxBattlegroundsAutoRecovery = neteaseBoxRecoveryConfiguration.Enabled,
							NeteaseBoxBattlegroundsStallTimeoutSeconds = neteaseBoxRecoveryConfiguration.StallTimeoutSeconds,
							NeteaseBoxBattlegroundsRecoveryCooldownSeconds = neteaseBoxRecoveryConfiguration.CooldownSeconds
						};
						if (activeStrategy is NeteaseBoxBattlegroundsStrategy)
						{
							LogMessage("超强AI 自动卡死重启" + (neteaseBoxRecoveryConfiguration.Enabled ? $"已开启：卡住无动作等待 {neteaseBoxRecoveryConfiguration.StallTimeoutSeconds} 秒，两次重启间隔 {neteaseBoxRecoveryConfiguration.CooldownSeconds} 秒。" : "已关闭：不启动30秒检测，不自动重启盒子。"));
						}
					}
					DateTimeOffset now = DateTimeOffset.Now;
					int num;
					if (preserveSettlementForPlacement && !Volatile.Read(in settlementMayNavigate))
					{
						BattlegroundsGameState battlegroundsGameState = lastObservedState;
						num = (((object)battlegroundsGameState != null && battlegroundsGameState.Phase == BattlegroundsPhase.GameOver) ? 1 : 0);
					}
					else
					{
						num = 0;
					}
					bool flag = (byte)num != 0;
					bool flag2;
					if (clientNavigator != null && now >= nextNavigationAttempt && !flag)
					{
						skipNavigationForInitialGameplay = false;
						if (!initialGameplayProbeCompleted && unityStateReader != null)
						{
							initialGameplayProbeCompleted = true;
							try
							{
								pendingInitialPulseRead = await unityStateReader.ReadPulseAsync(cancellationToken);
								if (IsGameplayPulseState(pendingInitialPulseRead.State))
								{
									lastGameplayObserved = now;
									_isActiveGameplay = true;
									_matchmakingActivityState = MatchmakingActivityState.NotMatching;
									nextNavigationAttempt = now.AddSeconds(30.0);
									skipNavigationForInitialGameplay = true;
									LogMessage("启动接管检测到已在对局中，已跳过全部大厅导航查找。");
								}
							}
							catch (Exception ex4) when (!(ex4 is OperationCanceledException) && !MemoryFailure.Is(ex4))
							{
								LogMessage("启动对局轻量探测不可用，继续常规导航：" + ex4.Message);
							}
						}
						if (!skipNavigationForInitialGameplay)
						{
							bool recentlyInGame = now - lastGameplayObserved < TimeSpan.FromSeconds(90.0);
							nextNavigationAttempt = now.Add(recentlyInGame ? TimeSpan.FromSeconds(30.0) : TimeSpan.FromSeconds(6.0));
							CancellationTokenSource postGameNavigationDeadline = postGameRecoveryTracker.CreateNavigationDeadlineCancellation(now, cancellationToken);
							CancellationToken navigationCancellationToken = postGameNavigationDeadline?.Token ?? cancellationToken;
							try
							{
								flag2 = confirmedGameOverNavigationPending;
								if (flag2)
								{
									flag2 = await clientNavigator.TryHandleConfirmedGameOverAsync(navigationCancellationToken);
								}
								flag2 = flag2;
								if (!flag2)
								{
									bool flag3 = ((!recentlyInGame || confirmedGameOverNavigationPending) ? (await clientNavigator.TryPrepareBattlegroundsAsync(navigationCancellationToken)) : (await clientNavigator.TryRecoverDisconnectedClientOnlyAsync(navigationCancellationToken)));
									flag2 = flag3;
								}
								bool flag4 = flag2;
								_matchmakingActivityState = clientNavigator.MatchmakingActivityState;
								if (confirmedGameOverNavigationPending && clientNavigator.MatchmakingObservationSequence > confirmedGameOverMatchmakingSequenceBaseline)
								{
									confirmedGameOverNavigationPending = false;
									staleCompletedGameplayLogged = false;
									LogMessage("已确认结算后的新一局匹配，解除上一局 GameOver 导航保护。");
								}
								if (flag4)
								{
									PublishSnapshot(startedAt, lastStateSequence, null, null, clientNavigator.BlockingStatus ?? "导航客户端");
									await Task.Delay(pollIntervalMs, cancellationToken);
									continue;
								}
							}
							catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && (postGameNavigationDeadline?.IsCancellationRequested ?? false))
							{
								if (TryPublishPostGameRecoveryTimeout(lastObservedState))
								{
									await Task.Delay(pollIntervalMs, cancellationToken);
									continue;
								}
							}
							catch (Exception ex6) when (!(ex6 is OperationCanceledException) && !MemoryFailure.Is(ex6))
							{
								LogMessage("客户端导航失败：" + ex6.Message);
							}
							finally
							{
								postGameNavigationDeadline?.Dispose();
							}
						}
					}
					UnityBridgeObservedState unityStateRead = null;
					SlotReadResult<BattlegroundsGameState> sharedStateRead = null;
					bool usedDirectPulseOnly = false;
					if (unityStateReader != null)
					{
						try
						{
							if (DateTimeOffset.UtcNow >= directPulseRetryAt && activeStrategy is ILatestStateBattlegroundsRefreshAdvisor refreshAdvisor)
							{
								UnityBridgeObservedState pulseRead;
								try
								{
									UnityBridgeObservedState unityBridgeObservedState = pendingInitialPulseRead;
									if ((object)unityBridgeObservedState == null)
									{
										unityBridgeObservedState = await unityStateReader.ReadPulseAsync(cancellationToken);
									}
									pulseRead = unityBridgeObservedState;
									pendingInitialPulseRead = null;
									directPulseRetryAt = DateTimeOffset.MinValue;
								}
								catch (Exception ex7) when (!(ex7 is OperationCanceledException) && !MemoryFailure.Is(ex7))
								{
									directPulseRetryAt = DateTimeOffset.UtcNow.Add(DirectStrategyPulseRetryDelay);
									LogMessage(activeStrategy.Name + " 轻量脉冲暂时不可用，5 秒后重试；当前仅回退一次完整局面读取：" + ex7.Message);
									pulseRead = null;
								}
								if ((object)pulseRead != null)
								{
									bool flag5 = false;
									BattlegroundsPhase phase = pulseRead.State.Phase;
									if ((phase == BattlegroundsPhase.Recruit || phase == BattlegroundsPhase.Discover) ? true : false)
									{
										flag5 = (await refreshAdvisor.ProbeStateRefreshAsync(pulseRead.State, cancellationToken)).RecommendationChanged;
									}
									string valueOrDefault = pulseRead.State.Tags.GetValueOrDefault("unity.pulseRevision", "");
									bool flag6 = !string.Equals(lastDirectPulseRevision, valueOrDefault, StringComparison.Ordinal);
									TimeSpan timeSpan = ((pulseRead.State.Phase == BattlegroundsPhase.Discover) ? DirectStrategyChoiceStateHeartbeat : DirectStrategyFullStateHeartbeat);
									bool num2 = (((object)lastDirectFullStateRead == null || !directCanIdleOnPulse) | flag5 | flag6) || DateTimeOffset.UtcNow - lastDirectFullStateAt >= timeSpan;
									lastDirectPulseRevision = valueOrDefault;
									if (num2)
									{
										unityStateRead = await unityStateReader.ReadAsync(cancellationToken);
										lastDirectFullStateRead = unityStateRead;
										lastDirectFullStateAt = DateTimeOffset.UtcNow;
									}
									else
									{
										unityStateRead = MergeDirectPulseState(lastDirectFullStateRead, pulseRead);
										usedDirectPulseOnly = true;
									}
								}
							}
							if ((object)unityStateRead == null)
							{
								unityStateRead = await unityStateReader.ReadAsync(cancellationToken);
								if (UsesLatestStateExecution(activeStrategy))
								{
									lastDirectFullStateRead = unityStateRead;
									lastDirectFullStateAt = DateTimeOffset.UtcNow;
								}
							}
						}
						catch (Exception ex8) when (!(ex8 is OperationCanceledException) && !MemoryFailure.Is(ex8))
						{
							LogMessage("UnityBridge 局面读取失败：" + ex8.Message);
							PublishSnapshot(startedAt, lastStateSequence, null, null, "等待 UnityBridge");
							await Task.Delay(pollIntervalMs, cancellationToken);
							continue;
						}
					}
					else
					{
						sharedStateRead = bridge.TryReadState(lastStateSequence);
					}
					if ((object)unityStateRead == null && (object)sharedStateRead == null)
					{
						PublishSnapshot(startedAt, lastStateSequence, null, null, "等待局面");
						await Task.Delay(pollIntervalMs, cancellationToken);
						continue;
					}
					lastStateSequence = unityStateRead?.Sequence ?? sharedStateRead.Sequence;
					BattlegroundsGameState state = unityStateRead?.State ?? sharedStateRead.Payload;
					flag2 = tutorialStartup != null;
					if (flag2)
					{
						flag2 = await tutorialStartup.TryHandleAsync(state, LogMessage, cancellationToken);
					}
					if (flag2)
					{
						_isActiveGameplay = true;
						lastGameplayObserved = DateTimeOffset.Now;
						startupMatchmakingRecoveryTracker?.ObserveMatchmakingStarted();
						PublishSnapshot(startedAt, lastStateSequence, state, null, "退出首次酒馆战棋教程");
						await Task.Delay(pollIntervalMs, cancellationToken);
						continue;
					}
					if (confirmedGameOverNavigationPending && IsActiveGameplayState(state))
					{
						flag2 = state.Turn <= 1;
						if (flag2)
						{
							BattlegroundsPhase phase = state.Phase;
							bool flag3 = ((phase == BattlegroundsPhase.Recruit || phase == BattlegroundsPhase.Discover) ? true : false);
							flag2 = flag3;
						}
						if (flag2)
						{
							confirmedGameOverNavigationPending = false;
							staleCompletedGameplayLogged = false;
							LogMessage("已确认结算后的新局英雄选择/首轮招募，解除上一局 GameOver 导航保护。");
						}
						else
						{
							state = state with
							{
								Phase = BattlegroundsPhase.GameOver
							};
							if (!staleCompletedGameplayLogged)
							{
								staleCompletedGameplayLogged = true;
								LogMessage("赛后仍检测到上一局残留对局对象，保持 GameOver 导航保护并继续处理奖励/结算层。");
							}
						}
					}
					lastObservedState = state;
					matchTimeout.ObserveNavigation(clientNavigator?.MatchStartRequestSequence ?? 0);
					matchTimeout.ObserveState(state, DateTimeOffset.UtcNow);
					openingHeroSelectionGate.Observe(state);
					_isActiveGameplay = IsActiveGameplayState(state);
					if (_isActiveGameplay)
					{
						_matchmakingActivityState = MatchmakingActivityState.NotMatching;
					}
					if (!_isActiveGameplay)
					{
						scoreControlConcedeIssued = false;
					}
					if (scoreControlConfiguration.Enabled && state.BattlegroundsRating >= 0)
					{
						int protectedTarget = BattlegroundsScoreControlPolicy.GetProtectedTarget(scoreControlConfiguration.TargetRating, state.BattlegroundsRating);
						if (protectedTarget != scoreControlConfiguration.TargetRating)
						{
							int targetRating = scoreControlConfiguration.TargetRating;
							scoreControlConfiguration = scoreControlConfiguration with
							{
								TargetRating = protectedTarget
							};
							LogMessage($"当前战棋分数 {state.BattlegroundsRating} 受每 500 分保护，控分目标已从 {targetRating} 智能调整为 {protectedTarget} 分。");
							ScoreControlTargetAdjusted?.Invoke(state.BattlegroundsRating, protectedTarget);
						}
					}
					if (IsActiveGameplayState(state))
					{
						if (preserveSettlementForPlacement)
						{
							Volatile.Write(ref settlementMayNavigate, value: false);
						}
						navigationResetForConfirmedGameOver = false;
						startupMatchmakingRecoveryTracker?.ObserveMatchmakingStarted();
						if (!hasObservedActiveMatchThisRun)
						{
							activeMatchStartedAt = DateTimeOffset.Now;
							activeMatchRatingBefore = state.BattlegroundsRating;
						}
						hasObservedActiveMatchThisRun = true;
						lastActiveMatchState = state;
					}
					else if ((state.Phase == BattlegroundsPhase.GameOver) & hasObservedActiveMatchThisRun)
					{
						DateTimeOffset now2 = DateTimeOffset.Now;
						BattlegroundsGameState completedState = lastActiveMatchState ?? state;
						int placement = state.Placement;
						bool flag7 = state.SettlementRatingAfter >= 0 && state.SettlementRatingBefore >= 0;
						if ((placement <= 0 || !flag7) && pendingPlacementSince == DateTimeOffset.MinValue)
						{
							pendingPlacementSince = now2;
							LogMessage("已确认酒馆战棋结算，等待原生结算名次和分数变化后写入战绩。");
						}
						if ((placement > 0 && flag7) || !(now2 - pendingPlacementSince < TimeSpan.FromSeconds(20.0)))
						{
							hasObservedActiveMatchThisRun = false;
							CompletedGameSummary completedGame = new CompletedGameSummary
							{
								Mode = (ScriptRunMode.IsBattlegroundsDuos(settings.RunMode) ? MatchHistoryMode.BattlegroundsDuos : MatchHistoryMode.Battlegrounds),
								MatchKey = $"{completedState.MatchId}|{activeMatchStartedAt.UtcTicks}",
								StartedAt = ((activeMatchStartedAt == DateTimeOffset.MinValue) ? now2 : activeMatchStartedAt),
								CompletedAt = ((pendingPlacementSince != DateTimeOffset.MinValue) ? pendingPlacementSince : now2),
								Outcome = ((placement > 0 && placement <= (ScriptRunMode.IsBattlegroundsDuos(settings.RunMode) ? 2 : 4)) ? MatchHistoryOutcome.Win : ((placement > 0) ? MatchHistoryOutcome.Loss : MatchHistoryOutcome.Unknown)),
								HeroCardId = (string.IsNullOrWhiteSpace(state.HeroCardId) ? completedState.HeroCardId : state.HeroCardId),
								HeroName = (string.IsNullOrWhiteSpace(state.HeroName) ? completedState.HeroName : state.HeroName),
								Placement = placement,
								RatingBefore = (flag7 ? state.SettlementRatingBefore : activeMatchRatingBefore),
								RatingAfter = (flag7 ? state.SettlementRatingAfter : (-1)),
								RatingAuthoritative = flag7
							};
							LogMessage((placement > 0) ? $"已确认酒馆战棋结算：第 {placement} 名。" : "酒馆战棋结算后 20 秒仍未读到最终名次，本局不写入排名统计。");
							if (placement > 0)
							{
								experienceTracker.BeginSettlement();
								if (unityClient != null)
								{
									try
									{
										await unityClient.SendAsync("matchExperience", new
										{
											since = completedGame.StartedAt.ToUnixTimeMilliseconds()
										}, 15000, CancellationToken.None);
									}
									catch (Exception ex9) when (!MemoryFailure.Is(ex9))
									{
										LogMessage("本局经验等待结算补充：" + ex9.Message);
									}
								}
								experienceTracker.Record(completedGame);
							}
							HumanizedPacingTelemetrySnapshot humanizedPacingTelemetrySnapshot = humanizedTelemetry.Complete(completedState.MatchId);
							if (humanizedPacingTelemetrySnapshot.HasActivity)
							{
								LogMessage(humanizedPacingTelemetrySnapshot.ToLogMessage());
							}
							if (preserveSettlementForPlacement)
							{
								Volatile.Write(ref settlementMayNavigate, value: true);
							}
							confirmedGameOverNavigationPending = clientNavigator != null;
							confirmedGameOverMatchmakingSequenceBaseline = clientNavigator?.MatchmakingObservationSequence ?? 0;
							staleCompletedGameplayLogged = false;
							GameCompleted?.Invoke();
							lastActiveMatchState = null;
							activeMatchStartedAt = DateTimeOffset.MinValue;
							activeMatchRatingBefore = -1;
							pendingPlacementSince = DateTimeOffset.MinValue;
							if (postGameRunLimitCheck != null)
							{
								try
								{
									string text3 = await postGameRunLimitCheck(CancellationToken.None);
									if (!string.IsNullOrWhiteSpace(text3))
									{
										string text4 = "已按运行限制停止脚本：" + text3;
										LogMessage(text4);
										PublishSnapshot(startedAt, lastStateSequence, state, null, text4);
										return;
									}
								}
								catch (Exception ex10) when (!(ex10 is OperationCanceledException) && !MemoryFailure.Is(ex10))
								{
									LogMessage("酒馆赛后运行限制检查失败，本次继续运行：" + ex10.Message);
								}
							}
						}
					}
					if (clientNavigator != null && state.Phase == BattlegroundsPhase.GameOver && !navigationResetForConfirmedGameOver)
					{
						await clientNavigator.ResetForConfirmedGameOverAsync(cancellationToken);
						navigationResetForConfirmedGameOver = true;
						_matchmakingActivityState = MatchmakingActivityState.NotMatching;
					}
					if (clientNavigator != null && ShouldRetryNavigationImmediately(state))
					{
						nextNavigationAttempt = DateTimeOffset.MinValue;
						lastGameplayObserved = DateTimeOffset.MinValue;
					}
					else if (IsActiveGameplayState(state))
					{
						lastGameplayObserved = DateTimeOffset.Now;
					}
					if (clientNavigator == null)
					{
						postGameRecoveryTracker.Reset();
						postGameTimeoutLogged = false;
					}
					else
					{
						long matchmakingObservationSequence = clientNavigator.MatchmakingObservationSequence;
						if (state.Phase == BattlegroundsPhase.GameOver)
						{
							postGameRecoveryTracker.ObserveGameOver(DateTimeOffset.Now, matchmakingObservationSequence, 0L);
						}
						if (postGameRecoveryTracker.ObserveNextMatchProgress(ShouldTrackMatchTimer(state), matchmakingObservationSequence))
						{
							postGameTimeoutLogged = false;
						}
						if (TryPublishPostGameRecoveryTimeout(state))
						{
							await Task.Delay(pollIntervalMs, cancellationToken);
							continue;
						}
					}
					bool flag8 = timeoutStatusPublished;
					string status;
					if (state.Phase == BattlegroundsPhase.GameOver)
					{
						timeoutStatusPublished = false;
					}
					else if (matchTimeout.TryGetRecovery(DateTimeOffset.UtcNow, settings.EnableBattlegroundsMatchTimeoutRestart ? settings.BattlegroundsMaxMatchMinutes : 0, out status))
					{
						timeoutStatusPublished = true;
						if (!flag8)
						{
							LogMessage(status);
						}
						PublishSnapshot(startedAt, lastStateSequence, state, null, status);
						await Task.Delay(pollIntervalMs, cancellationToken);
						continue;
					}
					string stateLogKey = BuildStateLogKey(state);
					if (ShouldLogChange(stateLogKey, ref lastStateLogKey, ref lastStateLogAt, TimeSpan.FromSeconds(8.0)))
					{
						LogMessage($"读取局面 #{lastStateSequence}: 回合 {state.Turn}, 阶段 {state.Phase}, 金币 {state.Gold}, 本 {state.TavernTier}, 商店 {state.Shop.Count}, 手牌 {state.Hand.Count}, 场面 {state.Board.Count}");
					}
					if (TryBuildBridgePerformanceLog(state, out string message) && ShouldLogBridgePerformance(state, ref lastBridgePerformanceLogAt))
					{
						LogMessage(message);
					}
					BotDecisionEnvelope resumedHumanizedDecision = null;
					HumanizedBattlegroundsPendingCheck humanizedBattlegroundsPendingCheck = humanizedPacingScheduler.CheckPending(state, humanizedPacingEnabled);
					if (humanizedBattlegroundsPendingCheck.Status == HumanizedBattlegroundsPendingStatus.Waiting)
					{
						int num3 = Math.Max(1, (int)Math.Min(2147483647.0, Math.Ceiling(humanizedBattlegroundsPendingCheck.Remaining.TotalMilliseconds)));
						PublishSnapshot(startedAt, lastStateSequence, state, humanizedBattlegroundsPendingCheck.Decision, $"仿真人思考中…剩余约 {num3} 毫秒");
						await Task.Delay(Math.Min(pollIntervalMs, num3), cancellationToken);
						continue;
					}
					if (humanizedBattlegroundsPendingCheck.Status == HumanizedBattlegroundsPendingStatus.Canceled)
					{
						humanizedTelemetry.RecordStaleCanceled(state.MatchId);
						LogMessage("全模式仿真人取消待执行战棋动作：" + humanizedBattlegroundsPendingCheck.Reason);
					}
					else if (humanizedBattlegroundsPendingCheck.Status == HumanizedBattlegroundsPendingStatus.Ready)
					{
						resumedHumanizedDecision = humanizedBattlegroundsPendingCheck.Decision;
						if (humanizedBattlegroundsPendingCheck.RopeBypass)
						{
							humanizedTelemetry.RecordRopeBypassed(state.MatchId);
							LogMessage("战棋回合计时器进入绳索阶段，跳过剩余拟人等待并立即执行已验证动作。");
						}
					}
					_ = activeStrategy.Name;
					string turnPlanDecisionLabel = null;
					bool decisionUsesTurnPlan = false;
					IReadOnlyList<BotAction> readOnlyList;
					string strategyName;
					int effectiveTarget;
					if ((object)resumedHumanizedDecision != null)
					{
						readOnlyList = resumedHumanizedDecision.Actions;
						strategyName = resumedHumanizedDecision.StrategyName;
						if (activeTurnPlan != null && activeTurnPlan.NextIndex < activeTurnPlan.Actions.Count && readOnlyList.Count == 1 && object.Equals(readOnlyList[0], activeTurnPlan.Actions[activeTurnPlan.NextIndex]))
						{
							decisionUsesTurnPlan = true;
							turnPlanDecisionLabel = $"TurnPlan #{activeTurnPlan.PlanId} {activeTurnPlan.NextIndex + 1}/{activeTurnPlan.Actions.Count}";
						}
					}
					else if (BattlegroundsTopFourConcedePolicy.ShouldConcede(settings.EnableBattlegroundsTopFourConcede, matchTimeout.HasExceededThirtyMinutes(DateTimeOffset.UtcNow), matchTimeout.TopFourConcedeIssued, state))
					{
						activeTurnPlan = null;
						activeRecruitTurn = null;
						currentRecruitTurnHadPlan = false;
						readOnlyList = new _003C_003Ez__ReadOnlySingleElementList<BotAction>(new BotAction
						{
							Type = BotActionType.Concede,
							Reason = $"本局已超过30分钟，剩余{state.LivingPlayerCount}人，已保前四",
							Parameters = new Dictionary<string, string>
							{
								["hsauto.topFour"] = "true",
								["hsauto.expectedTurn"] = state.Turn.ToString(),
								["hsauto.expectedHero"] = state.FriendlyHeroEntityId.ToString()
							}
						});
						strategyName = "BattlegroundsTopFourConcede";
					}
					else if (!scoreControlConcedeIssued && BattlegroundsScoreControlPolicy.ShouldConcede(scoreControlConfiguration.Enabled, scoreControlConfiguration.TargetRating, state, out effectiveTarget))
					{
						activeTurnPlan = null;
						activeRecruitTurn = null;
						currentRecruitTurnHadPlan = false;
						readOnlyList = new _003C_003Ez__ReadOnlySingleElementList<BotAction>(new BotAction
						{
							Type = BotActionType.Concede,
							Reason = $"当前战棋分数 {state.BattlegroundsRating} 超过控分目标 {effectiveTarget}",
							Parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
							{
								["hsauto.scoreControl"] = "true",
								["hsauto.currentRating"] = state.BattlegroundsRating.ToString(),
								["hsauto.targetRating"] = effectiveTarget.ToString()
							}
						});
						strategyName = "BattlegroundsScoreControl";
						LogMessage($"战棋控分触发：当前 {state.BattlegroundsRating} 分，目标 {effectiveTarget} 分；英雄与首轮酒馆已就绪，立即投降。");
					}
					else if (UsesLatestStateExecution(activeStrategy))
					{
						activeTurnPlan = null;
						activeRecruitTurn = null;
						currentRecruitTurnHadPlan = false;
						IReadOnlyList<BotAction> readOnlyList2;
						if (usedDirectPulseOnly)
						{
							readOnlyList2 = new _003C_003Ez__ReadOnlySingleElementList<BotAction>(CreateWaitAction(activeStrategy.Name + " 轻量脉冲：局面未变化"));
						}
						else
						{
							BattlegroundsGameState completedState = state;
							IReadOnlyList<BotAction> actions = await DecideActionsAsync(state);
							flag2 = ((activeStrategy is NeteaseDirectBattlegroundsStrategy || activeStrategy is NeteaseNativeBattlegroundsStrategy || activeStrategy is NeteaseNativeBattlegroundsDuosStrategy) ? true : false);
							readOnlyList2 = AttachLatestStateExecutionContext(completedState, actions, flag2);
						}
						readOnlyList = readOnlyList2;
						strategyName = activeStrategy.Name;
					}
					else if (state.DiscoverOptions.Count > 0)
					{
						if (activeTurnPlan != null)
						{
							LogMessage($"回合计划 #{activeTurnPlan.PlanId} 中止：出现发现/抉择/三连选择。");
							activeTurnPlan = null;
						}
						readOnlyList = await DecideActionsAsync(state with
						{
							Phase = BattlegroundsPhase.Discover
						});
						strategyName = activeStrategy.Name;
					}
					else if (state.Phase == BattlegroundsPhase.Recruit)
					{
						if (activeRecruitTurn != state.Turn)
						{
							activeRecruitTurn = state.Turn;
							currentRecruitTurnHadPlan = false;
							if (activeTurnPlan != null)
							{
								LogMessage($"进入招募回合 {state.Turn}，清空上一回合计划 #{activeTurnPlan.PlanId}。");
							}
							activeTurnPlan = null;
						}
						if (!IsRecruitReadyForPlanning(state, currentRecruitTurnHadPlan, out string reason))
						{
							activeTurnPlan = null;
							readOnlyList = new BotAction[1] { CreateWaitAction(reason) };
							strategyName = "TurnPlan";
						}
						else
						{
							if (activeTurnPlan != null && !IsTurnPlanCompatible(activeTurnPlan, state, out string reason2))
							{
								LogMessage($"回合计划 #{activeTurnPlan.PlanId} 失效：{reason2}，重新规划。");
								activeTurnPlan = null;
							}
							skipNavigationForInitialGameplay = false;
							while (true)
							{
								if (activeTurnPlan == null || activeTurnPlan.NextIndex >= activeTurnPlan.Actions.Count)
								{
									IReadOnlyList<BotAction> actions2 = await DecideActionsAsync(state);
									activeTurnPlan = CreateTurnPlan(nextTurnPlanId++, state, activeStrategy.Name, actions2);
									currentRecruitTurnHadPlan = true;
									LogMessage($"生成回合计划 #{activeTurnPlan.PlanId}: 回合 {state.Turn}, 动作 {activeTurnPlan.Actions.Count} 个，{BuildSummary(activeTurnPlan.Actions)}");
								}
								if (TrySelectNextPlannedAction(activeTurnPlan, state, out BotAction action, out string reason3))
								{
									readOnlyList = new BotAction[1] { action };
									strategyName = activeTurnPlan.StrategyName;
									turnPlanDecisionLabel = $"TurnPlan #{activeTurnPlan.PlanId} {activeTurnPlan.NextIndex + 1}/{activeTurnPlan.Actions.Count}";
									decisionUsesTurnPlan = true;
									break;
								}
								LogMessage($"回合计划 #{activeTurnPlan.PlanId} 下一步不可执行：{reason3}，重新规划。");
								activeTurnPlan = null;
								if (skipNavigationForInitialGameplay)
								{
									readOnlyList = new BotAction[1] { CreateWaitAction("当前计划无法找到可执行动作，等待下一次局面刷新") };
									strategyName = "TurnPlan";
									break;
								}
								skipNavigationForInitialGameplay = true;
							}
						}
					}
					else
					{
						activeRecruitTurn = null;
						currentRecruitTurnHadPlan = false;
						if (activeTurnPlan != null)
						{
							string value = ((state.Phase == BattlegroundsPhase.Discover) ? "出现发现/三连/饰品选择" : $"阶段切换为 {state.Phase}");
							LogMessage($"回合计划 #{activeTurnPlan.PlanId} 中止：{value}。");
							activeTurnPlan = null;
						}
						readOnlyList = await DecideActionsAsync(state);
						strategyName = activeStrategy.Name;
					}
					BotDecisionEnvelope decision = resumedHumanizedDecision ?? new BotDecisionEnvelope
					{
						MatchId = state.MatchId,
						ObservedStateSequence = lastStateSequence,
						StrategyName = strategyName,
						DryRun = settings.DryRun,
						Actions = readOnlyList,
						Summary = ((turnPlanDecisionLabel == null) ? BuildSummary(readOnlyList) : (turnPlanDecisionLabel + ": " + BuildSummary(readOnlyList)))
					};
					if (openingHeroSelectionGate.ShouldSuppress(state, decision.Actions, out string reason4))
					{
						activeTurnPlan = null;
						decisionUsesTurnPlan = false;
						BotAction botAction = CreateWaitAction(reason4);
						decision = decision with
						{
							StrategyName = "OpeningHeroSelectionGate",
							Actions = new BotAction[1] { botAction },
							Summary = botAction.Reason
						};
						readOnlyList = decision.Actions;
						LogMessage(reason4 + "，等待招募局面稳定。");
					}
					string accountRecoveryStatus = ((activeStrategy is NeteaseBoxBattlegroundsStrategy && decision.Actions.Count == 1 && decision.Actions[0].Parameters.TryGetValue("hsauto.accountRecoveryStatus", out string value2)) ? value2 : null);
					if ((object)resumedHumanizedDecision == null && settings.ExecuteExternalAutomation && !settings.DryRun && actionExecutor != null && decision.Actions.Any(IsExecutableAction))
					{
						HumanizedBattlegroundsSchedule humanizedBattlegroundsSchedule = humanizedPacingScheduler.TrySchedule(state, decision, humanizedPacingEnabled);
						if ((object)humanizedBattlegroundsSchedule != null)
						{
							humanizedTelemetry.RecordScheduled(state.MatchId);
							LogMessage($"全模式仿真人排队：{humanizedBattlegroundsSchedule.Action.Type}，动态等待 {humanizedBattlegroundsSchedule.DelayMs} 毫秒，" + "期间继续读取现有局面快照并在变化时取消旧动作。");
							PublishSnapshot(startedAt, lastStateSequence, state, decision, $"仿真人思考中…{humanizedBattlegroundsSchedule.DelayMs} 毫秒");
							await Task.Delay(Math.Min(pollIntervalMs, humanizedBattlegroundsSchedule.DelayMs), cancellationToken);
							continue;
						}
					}
					if (UsesLatestStateExecution(activeStrategy) && !usedDirectPulseOnly)
					{
						directCanIdleOnPulse = CanDirectStrategyIdleOnPulse(readOnlyList);
					}
					if (settings.WriteActions)
					{
						long? value3 = bridge.PublishDecision(decision);
						if (ShouldLogChange(stateLogKey + "|" + decision.Summary, ref lastDecisionLogKey, ref lastDecisionLogAt, TimeSpan.FromSeconds(8.0)))
						{
							LogMessage($"写入动作 #{value3}: {decision.Summary}");
						}
					}
					else if (ShouldLogChange(stateLogKey + "|dry|" + decision.Summary, ref lastDecisionLogKey, ref lastDecisionLogAt, TimeSpan.FromSeconds(8.0)))
					{
						LogMessage("演算动作：" + decision.Summary);
					}
					if (settings.ExecuteExternalAutomation && !settings.DryRun && actionExecutor != null && decision.Actions.Any(IsExecutableAction))
					{
						try
						{
							ActionExecutionResult actionExecutionResult = await actionExecutor.ExecuteAsync(decision, cancellationToken);
							if (actionExecutionResult.Succeeded)
							{
								BotAction? action2 = actionExecutionResult.Action;
								if ((object)action2 != null && action2.Type == BotActionType.Concede && actionExecutionResult.Action.Parameters.ContainsKey("hsauto.topFour"))
								{
									matchTimeout.MarkTopFourConcedeIssued();
									LogMessage("战棋超过30分钟且已保前四，已自动投降。");
								}
							}
							if (humanizedPacingEnabled)
							{
								humanizedTelemetry.RecordExecution(state.MatchId, actionExecutionResult.Attempted, actionExecutionResult.Succeeded);
							}
							int num4;
							if (actionExecutionResult.Succeeded)
							{
								BotAction? action3 = actionExecutionResult.Action;
								if ((object)action3 != null && action3.Type == BotActionType.Concede && actionExecutionResult.Action.Parameters.TryGetValue("hsauto.scoreControl", out string value4))
								{
									num4 = (bool.TryParse(value4, out skipNavigationForInitialGameplay) ? 1 : 0);
									goto IL_4094;
								}
							}
							num4 = 0;
							goto IL_4094;
							IL_4094:
							if (((uint)num4 & (skipNavigationForInitialGameplay ? 1u : 0u)) != 0)
							{
								scoreControlConcedeIssued = true;
							}
							if (actionExecutionResult.Succeeded && (object)actionExecutionResult.Action != null)
							{
								openingHeroSelectionGate.RecordSuccessful(state, actionExecutionResult.Action);
								humanizedPacingScheduler.RecordSuccessfulAction(state, actionExecutionResult.Action);
								if (activeStrategy is IBattlegroundsActionExecutionObserver battlegroundsActionExecutionObserver)
								{
									battlegroundsActionExecutionObserver.OnActionExecutionSucceeded(state, actionExecutionResult.Action);
								}
								if (UsesLatestStateExecution(activeStrategy))
								{
									nextLoopDelayMs = 25;
									directCanIdleOnPulse = false;
								}
							}
							else if (actionExecutionResult.Attempted && !actionExecutionResult.Succeeded && (object)actionExecutionResult.Action != null)
							{
								if (activeStrategy is IBattlegroundsActionExecutionFailureObserver battlegroundsActionExecutionFailureObserver)
								{
									battlegroundsActionExecutionFailureObserver.OnActionExecutionFailed(state, actionExecutionResult.Action, actionExecutionResult.Reason);
								}
								if (UsesLatestStateExecution(activeStrategy))
								{
									nextLoopDelayMs = Math.Max(nextLoopDelayMs, 750);
									directCanIdleOnPulse = false;
								}
							}
							if (decisionUsesTurnPlan && actionExecutionResult.Attempted)
							{
								if (actionExecutionResult.Succeeded && (object)actionExecutionResult.Action != null)
								{
									if (activeTurnPlan != null)
									{
										activeTurnPlan.NextIndex++;
										if (ShouldReplanAfterSuccessfulAction(actionExecutionResult.Action, state))
										{
											LogMessage($"回合计划 #{activeTurnPlan.PlanId} 执行 {actionExecutionResult.Action.Type} 后触发重读重规划。");
											activeTurnPlan = null;
										}
										else if (activeTurnPlan.NextIndex >= activeTurnPlan.Actions.Count)
										{
											LogMessage($"回合计划 #{activeTurnPlan.PlanId} 已执行完。");
											activeTurnPlan = null;
										}
									}
								}
								else
								{
									LogMessage("回合计划执行失败：" + actionExecutionResult.Reason + "，清空计划并等待重新读局面。");
									activeTurnPlan = null;
								}
							}
						}
						catch (Exception ex11) when (!(ex11 is OperationCanceledException) && !MemoryFailure.Is(ex11))
						{
							LogMessage("动作执行失败：" + ex11.Message);
							if (decisionUsesTurnPlan)
							{
								activeTurnPlan = null;
							}
						}
					}
					PublishSnapshot(startedAt, lastStateSequence, state, decision, accountRecoveryStatus ?? clientNavigator?.BlockingStatus ?? "运行中");
					await Task.Delay(nextLoopDelayMs, cancellationToken);
				}
			}
			finally
			{
				if (accelerationConfigured && unityClient != null)
				{
					try
					{
						await unityClient.SendAsync("configureBattlegroundsAcceleration", new
						{
							quickCombatEnabled = false,
							timeGearEnabled = false,
							multiplier = 1.0m
						}, 3000, CancellationToken.None);
					}
					catch (Exception ex12) when (!MemoryFailure.Is(ex12))
					{
						LogMessage("停止脚本时恢复正常战棋速度失败：" + ex12.Message);
					}
				}
			}
		}
		async Task<IReadOnlyList<BotAction>> DecideActionsAsync(BattlegroundsGameState decisionState)
		{
			try
			{
				IReadOnlyList<BotAction> readOnlyList3 = await activeStrategy.DecideAsync(decisionState, settings, cancellationToken);
				if (readOnlyList3.Count == 0)
				{
					if (activeStrategy is IExclusiveBattlegroundsStrategy)
					{
						return new _003C_003Ez__ReadOnlySingleElementList<BotAction>(CreateWaitAction(activeStrategy.Name + " 尚未返回当前操作"));
					}
					readOnlyList3 = await _fallbackStrategy.DecideAsync(decisionState, settings, cancellationToken);
				}
				return readOnlyList3;
			}
			catch (Exception ex13) when (!(ex13 is OperationCanceledException) && !MemoryFailure.Is(ex13))
			{
				if (activeStrategy is IExclusiveBattlegroundsStrategy)
				{
					string text5 = activeStrategy.Name + " 策略异常，已停止且不会回退内置策略：" + ex13.Message;
					LogMessage(text5);
					FatalError?.Invoke(text5);
					throw new InvalidOperationException(text5, ex13);
				}
				LogMessage("策略异常，回退到内置策略：" + ex13.Message);
				activeStrategy = _fallbackStrategy;
				return await _fallbackStrategy.DecideAsync(decisionState, settings, cancellationToken);
			}
		}
		bool TryPublishPostGameRecoveryTimeout(BattlegroundsGameState? recoveryState)
		{
			if (clientNavigator == null || !postGameRecoveryTracker.TryGetTimedOutElapsed(DateTimeOffset.Now, out var elapsed2))
			{
				return false;
			}
			string text5 = "赛后卡死请求恢复：酒馆战棋已确认 GameOver 后 " + HearthstoneMatchmakingMonitor.FormatElapsed(elapsed2) + " 仍未进入下一局匹配，重启炉石客户端和脚本";
			if (!postGameTimeoutLogged)
			{
				postGameTimeoutLogged = true;
				LogMessage(text5);
			}
			PublishSnapshot(startedAt, lastStateSequence, recoveryState, null, text5);
			return true;
		}
	}

	private static UnityBridgeObservedState MergeDirectPulseState(UnityBridgeObservedState fullStateRead, UnityBridgeObservedState pulseRead)
	{
		Dictionary<string, string> dictionary = new Dictionary<string, string>(fullStateRead.State.Tags, StringComparer.OrdinalIgnoreCase);
		foreach (KeyValuePair<string, string> tag in pulseRead.State.Tags)
		{
			bool flag = tag.Key.StartsWith("unity.pulse", StringComparison.OrdinalIgnoreCase);
			if (!flag)
			{
				bool flag2;
				switch (tag.Key)
				{
				case "unity.hasChoicePrompt":
				case "unity.optionsPacketId":
				case "unity.manaReady":
				case "unity.manaTotal":
				case "unity.isBattlegroundsCombatPhase":
				case "unity.isBattlegroundsShopPhase":
				case "unity.battlegroundsTutorialGameId":
				case "unity.hasBattlegroundsEndGameScreen":
				case "unity.hasHeroChoicePrompt":
				case "unity.optionsPacketAvailable":
				case "unity.optionsPacketCount":
				case "unity.gameTurn":
					flag2 = true;
					break;
				default:
					flag2 = false;
					break;
				}
				flag = flag2;
			}
			if (flag)
			{
				dictionary[tag.Key] = tag.Value;
			}
		}
		return new UnityBridgeObservedState(pulseRead.Sequence, fullStateRead.State with
		{
			Turn = pulseRead.State.Turn,
			Phase = pulseRead.State.Phase,
			Gold = pulseRead.State.Gold,
			BattlegroundsRating = pulseRead.State.BattlegroundsRating,
			Placement = pulseRead.State.Placement,
			SettlementRatingBefore = pulseRead.State.SettlementRatingBefore,
			SettlementRatingAfter = pulseRead.State.SettlementRatingAfter,
			Tags = dictionary
		});
	}

	private static bool UsesLatestStateExecution(IBattlegroundsStrategy strategy)
	{
		if (strategy is IDirectBattlegroundsStrategy || strategy is ILatestStateBattlegroundsStrategy)
		{
			return true;
		}
		return false;
	}

	private static bool CanDirectStrategyIdleOnPulse(IReadOnlyList<BotAction> actions)
	{
		if (actions.Count != 1 || actions[0].Type != BotActionType.Wait)
		{
			return false;
		}
		string text = actions[0].Reason ?? "";
		if (!text.Contains("对象就绪", StringComparison.OrdinalIgnoreCase) && !text.Contains("动画稳定", StringComparison.OrdinalIgnoreCase))
		{
			return !text.Contains("站位", StringComparison.OrdinalIgnoreCase);
		}
		return false;
	}

	private BattlegroundsAccelerationConfiguration? TakePendingAccelerationConfiguration()
	{
		lock (_accelerationConfigurationLock)
		{
			BattlegroundsAccelerationConfiguration? pendingAccelerationConfiguration = _pendingAccelerationConfiguration;
			_pendingAccelerationConfiguration = null;
			return pendingAccelerationConfiguration;
		}
	}

	private BattlegroundsScoreControlConfiguration? TakePendingScoreControlConfiguration()
	{
		lock (_scoreControlConfigurationLock)
		{
			BattlegroundsScoreControlConfiguration? pendingScoreControlConfiguration = _pendingScoreControlConfiguration;
			_pendingScoreControlConfiguration = null;
			return pendingScoreControlConfiguration;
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

	private NeteaseBoxRecoveryConfiguration? TakePendingNeteaseBoxRecoveryConfiguration()
	{
		lock (_neteaseBoxRecoveryConfigurationLock)
		{
			NeteaseBoxRecoveryConfiguration? pendingNeteaseBoxRecoveryConfiguration = _pendingNeteaseBoxRecoveryConfiguration;
			_pendingNeteaseBoxRecoveryConfiguration = null;
			return pendingNeteaseBoxRecoveryConfiguration;
		}
	}

	private async Task<BridgeResponse> ApplyBattlegroundsAccelerationAsync(UnityBridgeClient unityClient, BattlegroundsAccelerationConfiguration configuration, CancellationToken cancellationToken)
	{
		BridgeResponse bridgeResponse = await unityClient.SendAsync("configureBattlegroundsAcceleration", new
		{
			quickCombatEnabled = configuration.QuickCombatEnabled,
			timeGearEnabled = configuration.TimeGearEnabled,
			multiplier = configuration.Multiplier
		}, 5000, cancellationToken);
		AccelerationConfigurationChanged?.Invoke(bridgeResponse);
		return bridgeResponse;
	}

	private void PublishSnapshot(DateTimeOffset startedAt, long lastStateSequence, BattlegroundsGameState? state, BotDecisionEnvelope? decision, string status)
	{
		BotRunSnapshot botRunSnapshot = new BotRunSnapshot(startedAt, DateTimeOffset.Now, status, lastStateSequence, state, decision);
		int isActiveGameplay;
		if (_isActiveGameplay)
		{
			HearthstoneClientNavigator? clientNavigator = _clientNavigator;
			isActiveGameplay = ((clientNavigator == null || clientNavigator.ConnectionState != ClientConnectionState.Disconnected) ? 1 : 0);
		}
		else
		{
			isActiveGameplay = 0;
		}
		botRunSnapshot.IsActiveGameplay = (byte)isActiveGameplay != 0;
		botRunSnapshot.ConnectionState = _clientNavigator?.ConnectionState ?? ClientConnectionState.Unknown;
		botRunSnapshot.MatchmakingActivityState = _matchmakingActivityState;
		Snapshot = botRunSnapshot;
		SnapshotChanged?.Invoke(Snapshot);
	}

	private void LogMessage(string message)
	{
		Log?.Invoke($"[{DateTime.Now:HH:mm:ss}] {message}");
	}

	private static bool IsActiveGameplayState(BattlegroundsGameState state)
	{
		BattlegroundsPhase phase = state.Phase;
		if ((phase == BattlegroundsPhase.Unknown || phase == BattlegroundsPhase.GameOver) ? true : false)
		{
			return false;
		}
		phase = state.Phase;
		bool flag = (uint)(phase - 1) <= 1u;
		if (!flag && (state.Phase != BattlegroundsPhase.Discover || state.DiscoverOptions.Count <= 0) && state.Shop.Count <= 0 && state.Hand.Count <= 0 && state.Board.Count <= 0)
		{
			return state.DiscoverOptions.Count > 0;
		}
		return true;
	}

	private static bool IsGameplayPulseState(BattlegroundsGameState state)
	{
		BattlegroundsPhase phase = state.Phase;
		if ((uint)(phase - 1) <= 2u)
		{
			return true;
		}
		return false;
	}

	private static bool ShouldRetryNavigationImmediately(BattlegroundsGameState state)
	{
		BattlegroundsPhase phase = state.Phase;
		if (phase == BattlegroundsPhase.Unknown || phase == BattlegroundsPhase.GameOver)
		{
			return true;
		}
		return false;
	}

	private static bool ShouldTrackMatchTimer(BattlegroundsGameState state)
	{
		BattlegroundsPhase phase = state.Phase;
		if ((uint)(phase - 1) > 1u)
		{
			if (state.Phase == BattlegroundsPhase.Discover)
			{
				return state.DiscoverOptions.Count > 0;
			}
			return false;
		}
		return true;
	}

	private static string BuildStateLogKey(BattlegroundsGameState state)
	{
		return string.Join("|", state.MatchId, state.Turn, state.Phase, state.Gold, state.TavernTier, state.CanBuyDarkGift, state.DarkGiftCost, state.Shop.Count, state.Hand.Count, state.Board.Count, state.DiscoverOptions.Count);
	}

	private static bool ShouldLogChange(string key, ref string? lastKey, ref DateTimeOffset lastAt, TimeSpan repeatInterval)
	{
		DateTimeOffset now = DateTimeOffset.Now;
		if (!string.Equals(key, lastKey, StringComparison.Ordinal) || now - lastAt >= repeatInterval)
		{
			lastKey = key;
			lastAt = now;
			return true;
		}
		return false;
	}

	private static string BuildSummary(IReadOnlyList<BotAction> actions)
	{
		if (actions.Count == 0)
		{
			return "无动作";
		}
		return string.Join("；", actions.Select((BotAction action) => action.ToString()));
	}

	private static TurnPlan CreateTurnPlan(long planId, BattlegroundsGameState state, string strategyName, IReadOnlyList<BotAction> actions)
	{
		List<BotAction> list = new List<BotAction>(actions.Count);
		int currentGold = state.Gold;
		foreach (BotAction action in actions)
		{
			Dictionary<string, string> parameters = new Dictionary<string, string>(action.Parameters, StringComparer.OrdinalIgnoreCase)
			{
				["hsauto.plan.id"] = planId.ToString(),
				["hsauto.plan.turn"] = state.Turn.ToString(),
				["hsauto.plan.matchId"] = state.MatchId,
				["hsauto.plan.goldBefore"] = currentGold.ToString(),
				["hsauto.plan.tavernTierBefore"] = state.TavernTier.ToString()
			};
			list.Add(action with
			{
				Parameters = parameters
			});
			currentGold = EstimateGoldAfterPlannedAction(state, action, currentGold);
		}
		return new TurnPlan
		{
			PlanId = planId,
			MatchId = state.MatchId,
			Turn = state.Turn,
			StrategyName = strategyName,
			Actions = list,
			CreatedAt = DateTimeOffset.Now
		};
	}

	internal static IReadOnlyList<BotAction> AttachLatestStateExecutionContext(BattlegroundsGameState state, IReadOnlyList<BotAction> actions, bool enableDirectAi2EventConfirmation = false)
	{
		return actions.Select((BotAction action) =>
		{
			Dictionary<string, string> dictionary = new Dictionary<string, string>(action.Parameters, StringComparer.OrdinalIgnoreCase)
			{
				["hsauto.plan.turn"] = state.Turn.ToString(),
				["hsauto.plan.matchId"] = state.MatchId,
				["hsauto.plan.goldBefore"] = state.Gold.ToString(),
				["hsauto.plan.tavernTierBefore"] = state.TavernTier.ToString(),
				["hsauto.plan.optionsPacketId"] = state.Tags.GetValueOrDefault("unity.optionsPacketId", "0")
			};
			if (enableDirectAi2EventConfirmation)
			{
				dictionary["hsauto.directAi2"] = "true";
			}
			return action with
			{
				Parameters = dictionary
			};
		}).ToArray();
	}

	private static BotAction CreateWaitAction(string reason)
	{
		return new BotAction
		{
			Type = BotActionType.Wait,
			Reason = reason
		};
	}

	private static bool IsRecruitReadyForPlanning(BattlegroundsGameState state, bool currentRecruitTurnHadPlan, out string reason)
	{
		if (state.Phase != BattlegroundsPhase.Recruit)
		{
			reason = $"当前阶段为 {state.Phase}，等待招募阶段";
			return false;
		}
		if (state.DiscoverOptions.Count > 0)
		{
			reason = "检测到选择项，等待选择阶段稳定后重新规划";
			return false;
		}
		if (TryReadBoolTag(state, "unity.turnStartBlockingInput", out var value) & value)
		{
			reason = "等待新回合输入解锁";
			return false;
		}
		if (TryReadBoolTag(state, "unity.turnStartIndicatorShowing", out var value2) & value2)
		{
			reason = "等待新回合提示动画结束";
			return false;
		}
		if (TryReadBoolTag(state, "unity.turnTimerWaitingForTurnStartManager", out var value3) & value3)
		{
			reason = "等待回合开始管理器完成";
			return false;
		}
		if (!currentRecruitTurnHadPlan && TryReadIntTag(state, "unity.manaTotal", out var value4) && TryReadIntTag(state, "unity.manaReady", out var value5) && TryReadIntTag(state, "unity.manaUsed", out var value6) && value4 > 0 && value5 <= 0 && value6 >= value4)
		{
			reason = "等待新回合金币重置";
			return false;
		}
		reason = "";
		return true;
	}

	private static bool IsTurnPlanCompatible(TurnPlan plan, BattlegroundsGameState state, out string reason)
	{
		if (!string.Equals(plan.MatchId, state.MatchId, StringComparison.Ordinal))
		{
			reason = "对局已变化";
			return false;
		}
		if (plan.Turn != state.Turn)
		{
			reason = $"回合已从 {plan.Turn} 变为 {state.Turn}";
			return false;
		}
		if (plan.Actions.Count == 0 || plan.Actions.All((BotAction action) => !IsExecutableAction(action)))
		{
			reason = "等待计划随局面刷新重新判断";
			return false;
		}
		if (!IsRecruitReadyForPlanning(state, currentRecruitTurnHadPlan: true, out reason))
		{
			return false;
		}
		reason = "";
		return true;
	}

	private static bool TrySelectNextPlannedAction(TurnPlan plan, BattlegroundsGameState state, out BotAction action, out string reason)
	{
		action = CreateWaitAction("无可执行计划动作");
		if (plan.NextIndex >= plan.Actions.Count)
		{
			reason = "计划已执行完";
			return false;
		}
		BotAction action2 = plan.Actions[plan.NextIndex];
		if (!TryValidateAndBindAction(state, action2, out action, out reason))
		{
			return false;
		}
		reason = "";
		return true;
	}

	private static bool TryValidateAndBindAction(BattlegroundsGameState state, BotAction action, out BotAction boundAction, out string reason)
	{
		boundAction = action;
		reason = "";
		if (!IsExecutableAction(action))
		{
			return true;
		}
		if (state.Phase != BattlegroundsPhase.Recruit)
		{
			reason = $"当前阶段为 {state.Phase}";
			return false;
		}
		if (state.DiscoverOptions.Count > 0)
		{
			reason = "出现发现/三连/饰品选择";
			return false;
		}
		if (TryReadActionInt(action, "hsauto.plan.goldBefore", out var value) && value != state.Gold)
		{
			reason = $"金币不符：计划 {value}，当前 {state.Gold}";
			return false;
		}
		Dictionary<string, string> dictionary = new Dictionary<string, string>(action.Parameters, StringComparer.OrdinalIgnoreCase);
		BattlegroundsEntity battlegroundsEntity = null;
		BattlegroundsEntity battlegroundsEntity2 = null;
		bool flag = false;
		bool flag2 = false;
		switch (action.Type)
		{
		case BotActionType.BuyDarkGift:
		{
			bool flag3 = ReadStateBooleanTag(state, "unity.nativeOptionSnapshotAvailable");
			bool flag4 = flag3 && ReadStateBooleanTag(state, "unity.darkGiftOptionAvailable");
			if (!flag3 && state.TavernTier < 4)
			{
				reason = $"酒馆等级 {state.TavernTier} 未达到黑暗发现的 4 级门槛";
				return false;
			}
			bool num;
			if (!flag3)
			{
				if (!state.CanBuyDarkGift)
				{
					goto IL_01ac;
				}
				num = state.DarkGiftCost <= 0;
			}
			else
			{
				num = !flag4;
			}
			if (!num)
			{
				if (!flag3 && !HasEnoughGold(state, state.DarkGiftCost, out reason))
				{
					return false;
				}
				if (!state.Tags.TryGetValue("unity.darkGiftEntityId", out string value2) || string.IsNullOrWhiteSpace(value2) || (!string.IsNullOrWhiteSpace(action.SourceEntityId) && !string.Equals(action.SourceEntityId, value2, StringComparison.OrdinalIgnoreCase)))
				{
					reason = "黑暗发现按钮实体已经变化";
					return false;
				}
				if (!ApplyControlParameters(dictionary, state, "darkGift", "unity.path", "unity.instanceId"))
				{
					reason = "黑暗发现按钮不可用";
					return false;
				}
				dictionary["unity.cardId"] = state.Tags.GetValueOrDefault("unity.darkGiftCardId", "BG36_Button_DarkGift");
				dictionary["unity.zonePos"] = state.Tags.GetValueOrDefault("unity.darkGiftZonePos", "0");
				break;
			}
			goto IL_01ac;
		}
		case BotActionType.BuyMinion:
			battlegroundsEntity = FindEntityById(state.Shop, action.SourceEntityId);
			if ((object)battlegroundsEntity == null)
			{
				reason = "购买目标已不在商店";
				return false;
			}
			if (!HasEnoughGold(state, battlegroundsEntity.Cost, out reason))
			{
				return false;
			}
			flag = true;
			break;
		case BotActionType.CastSpell:
			battlegroundsEntity = FindEntityById(state.Shop, action.SourceEntityId);
			if ((object)battlegroundsEntity != null)
			{
				flag = true;
				if (!HasEnoughGold(state, battlegroundsEntity.Cost, out reason))
				{
					return false;
				}
			}
			else
			{
				battlegroundsEntity = FindEntityById(state.Hand, action.SourceEntityId);
				flag2 = (object)battlegroundsEntity != null;
			}
			if ((object)battlegroundsEntity == null)
			{
				reason = "施法源对象已消失";
				return false;
			}
			if (flag2 && IsLocked(battlegroundsEntity))
			{
				reason = "手牌法术当前不可用";
				return false;
			}
			break;
		case BotActionType.PlayCard:
			battlegroundsEntity = FindEntityById(state.Hand, action.SourceEntityId);
			flag2 = (object)battlegroundsEntity != null;
			if ((object)battlegroundsEntity == null)
			{
				reason = "手牌目标已消失";
				return false;
			}
			if (IsLocked(battlegroundsEntity))
			{
				reason = "手牌当前不可用";
				return false;
			}
			if (!battlegroundsEntity.IsSpell && state.Board.Count >= 7)
			{
				reason = "场面已满";
				return false;
			}
			break;
		case BotActionType.SellMinion:
			battlegroundsEntity = FindEntityById(state.Board, action.SourceEntityId);
			if ((object)battlegroundsEntity == null)
			{
				reason = "出售目标已不在场面";
				return false;
			}
			ApplyControlParameters(dictionary, state, "dragSell", "unity.sellPath", "unity.sellInstanceId");
			break;
		case BotActionType.UpgradeTavern:
			if (!state.CanUpgradeTavern)
			{
				reason = "当前不可升级酒馆";
				return false;
			}
			if (state.TavernUpgradeCost <= 0)
			{
				reason = "升级费用未就绪";
				return false;
			}
			if (!HasEnoughGold(state, state.TavernUpgradeCost, out reason))
			{
				return false;
			}
			if (!ApplyControlParameters(dictionary, state, "upgrade", "unity.path", "unity.instanceId"))
			{
				reason = "升级按钮不可用";
				return false;
			}
			break;
		case BotActionType.RefreshTavern:
			if (!HasEnoughGold(state, 1, out reason))
			{
				return false;
			}
			if (!ApplyControlParameters(dictionary, state, "refresh", "unity.path", "unity.instanceId"))
			{
				reason = "刷新按钮不可用";
				return false;
			}
			break;
		case BotActionType.FreezeShop:
			if (!ApplyControlParameters(dictionary, state, "freeze", "unity.path", "unity.instanceId"))
			{
				reason = "冻结按钮不可用";
				return false;
			}
			break;
		case BotActionType.ChooseDiscover:
			battlegroundsEntity = FindEntityById(state.DiscoverOptions, action.SourceEntityId);
			if ((object)battlegroundsEntity == null)
			{
				reason = "选择目标已消失";
				return false;
			}
			break;
		case BotActionType.ReorderBoard:
		{
			battlegroundsEntity = FindEntityById(state.Board, action.SourceEntityId);
			battlegroundsEntity2 = FindEntityById(state.Board, action.TargetEntityId);
			if ((object)battlegroundsEntity == null || (object)battlegroundsEntity2 == null)
			{
				reason = "站位调整对象已不在当前场面";
				return false;
			}
			int? boardPosition = action.BoardPosition;
			bool flag5 = ((!boardPosition.HasValue || boardPosition.GetValueOrDefault() <= 0) ? true : false);
			if (flag5 || action.BoardPosition > state.Board.Count)
			{
				reason = "站位目标位置无效";
				return false;
			}
			ApplyCardSelector(dictionary, battlegroundsEntity);
			ApplyTargetParameters(dictionary, battlegroundsEntity2);
			break;
		}
		case BotActionType.UseHeroPower:
			if (!string.IsNullOrWhiteSpace(action.SourceEntityId))
			{
				battlegroundsEntity = FindAnyEntityById(state, action.SourceEntityId);
			}
			if ((object)battlegroundsEntity == null && !dictionary.ContainsKey("max1.sourceEntityId") && !dictionary.ContainsKey("max1.sourceCardId"))
			{
				reason = "英雄技能来源不可用";
				return false;
			}
			break;
		default:
			reason = $"未知动作 {action.Type}";
			return false;
		case BotActionType.EndTurn:
		case BotActionType.Concede:
			break;
			IL_01ac:
			reason = "黑暗发现当前不可购买";
			return false;
		}
		if (!string.IsNullOrWhiteSpace(action.TargetEntityId))
		{
			battlegroundsEntity2 = FindAnyEntityById(state, action.TargetEntityId);
			if ((object)battlegroundsEntity2 == null)
			{
				reason = "目标对象已消失";
				return false;
			}
		}
		if ((object)battlegroundsEntity != null)
		{
			dictionary["hsauto.plan.sourceCost"] = battlegroundsEntity.Cost.ToString();
			CopyEntityTags(dictionary, battlegroundsEntity);
			if ((action.Type == BotActionType.BuyMinion || action.Type == BotActionType.CastSpell) & flag)
			{
				ApplyShopBuySelector(dictionary, battlegroundsEntity);
			}
			else if (flag2)
			{
				ApplyCardSelector(dictionary, battlegroundsEntity);
			}
		}
		if ((object)battlegroundsEntity2 != null)
		{
			ApplyTargetParameters(dictionary, battlegroundsEntity2);
		}
		boundAction = action with
		{
			Parameters = dictionary
		};
		return true;
	}

	private static bool ReadStateBooleanTag(BattlegroundsGameState state, string key)
	{
		string value;
		bool result = default;
		return (state.Tags.TryGetValue(key, out value) && bool.TryParse(value, out result)) & result;
	}

	private static bool ShouldReplanAfterSuccessfulAction(BotAction action, BattlegroundsGameState state)
	{
		switch (action.Type)
		{
		case BotActionType.BuyDarkGift:
		case BotActionType.BuyMinion:
		case BotActionType.PlayCard:
		case BotActionType.CastSpell:
		case BotActionType.RefreshTavern:
		case BotActionType.ChooseDiscover:
		case BotActionType.ReorderBoard:
		case BotActionType.UseHeroPower:
			return true;
		default:
			return false;
		}
	}

	private static int EstimateGoldAfterPlannedAction(BattlegroundsGameState state, BotAction action, int currentGold)
	{
		return action.Type switch
		{
			BotActionType.BuyDarkGift => currentGold - Math.Max(0, state.DarkGiftCost), 
			BotActionType.BuyMinion => currentGold - (FindEntityById(state.Shop, action.SourceEntityId)?.Cost ?? 0), 
			BotActionType.CastSpell => currentGold - (FindEntityById(state.Shop, action.SourceEntityId)?.Cost ?? 0), 
			BotActionType.SellMinion => currentGold + 1, 
			BotActionType.UpgradeTavern => currentGold - Math.Max(0, state.TavernUpgradeCost), 
			BotActionType.RefreshTavern => currentGold - 1, 
			_ => currentGold, 
		};
	}

	private static bool HasEnoughGold(BattlegroundsGameState state, int cost, out string reason)
	{
		if (state.Gold < cost)
		{
			reason = $"金币不足：需要 {cost}，当前 {state.Gold}";
			return false;
		}
		reason = "";
		return true;
	}

	private static bool IsExecutableAction(BotAction action)
	{
		BotActionType type = action.Type;
		if (type != BotActionType.NoOp)
		{
			return type != BotActionType.Wait;
		}
		return false;
	}

	private static BattlegroundsEntity? FindEntityById(IEnumerable<BattlegroundsEntity> entities, string? entityId)
	{
		if (string.IsNullOrWhiteSpace(entityId))
		{
			return null;
		}
		return entities.FirstOrDefault((BattlegroundsEntity entity) => string.Equals(entity.EntityId, entityId, StringComparison.OrdinalIgnoreCase));
	}

	private static BattlegroundsEntity? FindAnyEntityById(BattlegroundsGameState state, string? entityId)
	{
		return FindEntityById(state.Board, entityId) ?? FindEntityById(state.Hand, entityId) ?? FindEntityById(state.Shop, entityId) ?? FindEntityById(state.DiscoverOptions, entityId);
	}

	private static bool IsLocked(BattlegroundsEntity entity)
	{
		if (entity.Tags.TryGetValue("unity.locked", out string value) && string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}
		if (entity.Tags.TryGetValue("unity.hasResponse", out string value2) && bool.TryParse(value2, out var result) && !result)
		{
			return !IsBoardSpaceOnlyPlayError(entity);
		}
		return false;
	}

	private static bool IsBoardSpaceOnlyPlayError(BattlegroundsEntity entity)
	{
		if (entity.Tags.TryGetValue("unity.playError", out string value))
		{
			return value.Contains("MINION_CAP", StringComparison.OrdinalIgnoreCase);
		}
		return false;
	}

	private static void CopyEntityTags(IDictionary<string, string> parameters, BattlegroundsEntity entity)
	{
		foreach (KeyValuePair<string, string> tag in entity.Tags)
		{
			if (!string.IsNullOrWhiteSpace(tag.Value))
			{
				parameters[tag.Key] = tag.Value;
			}
		}
	}

	private static void ApplyCardSelector(IDictionary<string, string> parameters, BattlegroundsEntity entity)
	{
		CopyTag(entity, parameters, "unity.path", "unity.cardPath");
		CopyTag(entity, parameters, "unity.instanceId", "unity.cardInstanceId");
	}

	private static void ApplyShopBuySelector(IDictionary<string, string> parameters, BattlegroundsEntity entity)
	{
		ApplyCardSelector(parameters, entity);
		if (CopyTag(entity, parameters, "unity.buyPath", "unity.path"))
		{
			CopyTag(entity, parameters, "unity.buyPath", "unity.buyPath");
		}
		if (CopyTag(entity, parameters, "unity.buyInstanceId", "unity.instanceId"))
		{
			CopyTag(entity, parameters, "unity.buyInstanceId", "unity.buyInstanceId");
		}
	}

	private static void ApplyTargetParameters(IDictionary<string, string> parameters, BattlegroundsEntity target)
	{
		CopyTag(target, parameters, "unity.path", "unity.targetPath");
		CopyTag(target, parameters, "unity.instanceId", "unity.targetInstanceId");
		CopyTag(target, parameters, "unity.cardPath", "unity.targetCardPath");
		CopyTag(target, parameters, "unity.cardInstanceId", "unity.targetCardInstanceId");
		CopyTag(target, parameters, "unity.name", "unity.targetName");
	}

	private static bool ApplyControlParameters(IDictionary<string, string> parameters, BattlegroundsGameState state, string controlName, string pathTargetKey, string instanceTargetKey)
	{
		bool result = false;
		if (state.Tags.TryGetValue("unity." + controlName + "Path", out string value) && !string.IsNullOrWhiteSpace(value))
		{
			parameters[pathTargetKey] = value;
			result = true;
		}
		if (state.Tags.TryGetValue("unity." + controlName + "InstanceId", out string value2) && !string.IsNullOrWhiteSpace(value2))
		{
			parameters[instanceTargetKey] = value2;
			result = true;
		}
		return result;
	}

	private static bool CopyTag(BattlegroundsEntity source, IDictionary<string, string> parameters, string sourceKey, string targetKey)
	{
		if (!source.Tags.TryGetValue(sourceKey, out string value) || string.IsNullOrWhiteSpace(value))
		{
			return false;
		}
		parameters[targetKey] = value;
		return true;
	}

	private static bool TryReadActionInt(BotAction action, string key, out int value)
	{
		value = 0;
		if (action.Parameters.TryGetValue(key, out string value2))
		{
			return int.TryParse(value2, out value);
		}
		return false;
	}

	private static bool TryBuildBridgePerformanceLog(BattlegroundsGameState state, out string message)
	{
		message = "";
		if (!TryReadIntTag(state, "unity.liteElapsedMs", out var value))
		{
			return false;
		}
		TryReadIntTag(state, "unity.liteObjectCount", out var value2);
		TryReadIntTag(state, "unity.liteTextScanCount", out var value3);
		TryReadIntTag(state, "unity.liteCardCount", out var value4);
		TryReadIntTag(state, "unity.liteChoiceCardCount", out var value5);
		message = $"UnityBridge 性能: lite={value}ms, objects={value2}, cards={value4}, choice={value5}, text={value3}";
		return true;
	}

	private static bool ShouldLogBridgePerformance(BattlegroundsGameState state, ref DateTimeOffset lastLogAt)
	{
		DateTimeOffset now = DateTimeOffset.Now;
		if (!TryReadIntTag(state, "unity.liteElapsedMs", out var value))
		{
			return false;
		}
		if (value >= 300 || now - lastLogAt >= TimeSpan.FromSeconds(20.0))
		{
			lastLogAt = now;
			return true;
		}
		return false;
	}

	private static bool TryReadIntTag(BattlegroundsGameState state, string key, out int value)
	{
		value = 0;
		if (state.Tags.TryGetValue(key, out string value2))
		{
			return int.TryParse(value2, out value);
		}
		return false;
	}

	private static bool TryReadBoolTag(BattlegroundsGameState state, string key, out bool value)
	{
		value = false;
		if (!state.Tags.TryGetValue(key, out string value2))
		{
			return false;
		}
		if (bool.TryParse(value2, out value))
		{
			return true;
		}
		if (int.TryParse(value2, out var result))
		{
			value = result != 0;
			return true;
		}
		return false;
	}
}
