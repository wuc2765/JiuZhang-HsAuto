using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Configuration;
using HsAuto.Core.Models;
using HsAuto.Core.Monitoring;
using HsAuto.Core.Statistics;

namespace HsAuto.Core.Automation;

public sealed class HearthstoneArenaNavigator : IConstructedNavigator
{
	private sealed record RecommendationReadResult(NeteaseBoxArenaRecommendation? Recommendation, bool AllowScoreFallback, bool Restarted);

	private readonly UnityBridgeClient _client;

	private readonly MainMenuStartupCoordinator _mainMenuStartup;

	private ArenaVariant _variant;

	private readonly ArenaVariant _requestedVariant;

	private bool _undergroundPending;

	private bool _undergroundUnlockObserved;

	private readonly int _processId;

	private readonly bool _enableStartScreenDismissal;

	private readonly bool _allowTicketPurchasesWithGold;

	private readonly bool _stopAfterUndergroundUnlocked;

	private readonly bool _spendAllGoldOnTickets;

	private readonly ArenaEntryOptionsPolicy _entryOptions;

	private readonly ArenaTicketBudget? _ticketBudget;

	private bool _entryOptionsStopped;

	private string _entryBalanceSignature = "";

	private bool _ticketConversionChecked;

	private readonly INeteaseBoxArenaRecommendationSource _arenaRecommendationSource;

	private readonly INeteaseBoxArenaScoreSource _arenaScoreSource;

	private readonly IFirestoneArenaClassStatsSource _firestoneClassStatsSource;

	private string _firestoneHeroChoiceSignature = "";

	private DateTimeOffset _firestoneHeroReadAt = DateTimeOffset.MinValue;

	private FirestoneArenaHeroRecommendation? _firestoneHeroRecommendation;

	private readonly HearthstoneMatchmakingMonitor _matchmakingMonitor;

	private readonly HearthstoneConstructedNavigator _settlementNavigator;

	private readonly HumanizedInteractionPacer? _humanizedInteractionPacer;

	private readonly Func<bool>? _humanizedAutomationEnabled;

	private readonly SemaphoreSlim _navigationGate = new SemaphoreSlim(1, 1);

	private DateTimeOffset _suppressPlayUntil = DateTimeOffset.MinValue;

	private readonly ArenaLandingReadyGate _landingReadyGate = new ArenaLandingReadyGate();

	private DateTimeOffset _purchasePendingUntil = DateTimeOffset.MinValue;

	private int _purchasePendingTicketBalance = -1;

	private DateTimeOffset _nextRewardAdvanceAt = DateTimeOffset.MinValue;

	private bool _rewardFlowObserved;

	private readonly ArenaRewardRecoveryTracker _rewardRecovery = new ArenaRewardRecoveryTracker();

	private string _lastRewardAdvanceStage = "";

	private DateTimeOffset _arenaRoundObservedAt = DateTimeOffset.MinValue;

	private int _lastArenaWins = -1;

	private int _lastArenaLosses = -1;

	private CompletedGameSummary? _pendingCompletedArenaRound;

	private bool _arenaRecommendationSourceInitialized;

	private DateTimeOffset _nextArenaRecommendationInitializationAt = DateTimeOffset.MinValue;

	private DateTimeOffset _suppressDraftMutationUntil = DateTimeOffset.MinValue;

	private int _lastDirectDraftChoiceSetId;

	private string _lastDirectDraftDeckId = "";

	private DateTimeOffset _draftChoiceDisplayStuckSince = DateTimeOffset.MinValue;

	private DateTimeOffset _draftChoiceActorsStuckSince = DateTimeOffset.MinValue;

	private DateTimeOffset _missingDraftChoicesSince = DateTimeOffset.MinValue;

	private DateTimeOffset _nextDraftChoicesReloadAt = DateTimeOffset.MinValue;

	private DateTimeOffset _completedDraftExitStuckSince = DateTimeOffset.MinValue;

	private DateTimeOffset _nextDraftDiagnosticAt = DateTimeOffset.MinValue;

	private DateTimeOffset _missingArenaRecommendationSince = DateTimeOffset.MinValue;

	private string _missingArenaRecommendationSignature = "";

	private bool _arenaRecommendationRestartAttempted;

	private bool _initialDraftResumeRequested;

	private IReadOnlyList<string> _activeDiscardRecommendation = Array.Empty<string>();

	private readonly Dictionary<string, int> _redraftRemovedCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

	private string? _blockingStatus;

	private int _matchmakingActivityState;

	private long _postGameTransitionProgressSequence;

	public Func<CancellationToken, Task>? MainMenuStable
	{
		get
		{
			return _mainMenuStartup.MainMenuStable;
		}
		set
		{
			_mainMenuStartup.MainMenuStable = value;
		}
	}

	public Func<Action<string>, CancellationToken, Task>? AnniversaryRewardClaim
	{
		get
		{
			return _mainMenuStartup.AnniversaryRewardClaim;
		}
		set
		{
			_mainMenuStartup.AnniversaryRewardClaim = value;
		}
	}

	public Func<CancellationToken, Task<MatchStartPreflightResult>>? BeforeMatchStartCheck { get; set; }

	public Func<MatchStartPreflightResult?>? BeforeQueuePreparationCheck { get; set; }

	public ArenaVariant EffectiveVariant => _variant;

	public string CurrentRunId { get; private set; } = "";

	private string RecommendationLabel
	{
		get
		{
			if (!(_arenaRecommendationSource is NeteaseDirectArenaDraftSource))
			{
				return "盒子";
			}
			return "直连";
		}
	}

	private object ArenaPlayArguments => new
	{
		dryRun = false,
		stopAfterUndergroundUnlocked = _stopAfterUndergroundUnlocked,
		spendAllGold = (_spendAllGoldOnTickets && (_ticketBudget == null || _ticketBudget.Remaining >= 150))
	};

	public string? BlockingStatus => Volatile.Read(in _blockingStatus);

	public ClientConnectionState ConnectionState => _settlementNavigator.ConnectionState;

	public long MatchmakingObservationSequence => _matchmakingMonitor.MatchingObservationSequence;

	public long MatchStartRequestSequence => _matchmakingMonitor.MatchStartRequestSequence;

	public long PostGameTransitionProgressSequence => Interlocked.Read(in _postGameTransitionProgressSequence);

	public MatchmakingActivityState MatchmakingActivityState => (MatchmakingActivityState)Volatile.Read(in _matchmakingActivityState);

	public event Action<string>? Log;

	public event Action<ConstructedGameResult>? GameCompleted;

	public event Action<CompletedGameSummary>? ArenaRoundCompleted;

	public event Action<CompletedGameSummary>? ArenaRoundSettled;

	public event Action<ArenaVariant, bool>? AutomaticModeChanged;

	public event Action<string>? RunLimitReached;

	public HearthstoneArenaNavigator(UnityBridgeClient client, ArenaVariant variant, int? processId = null, TimeSpan? matchmakingTimeout = null, bool enableStartScreenDismissal = true, INeteaseBoxArenaRecommendationSource? arenaRecommendationSource = null, INeteaseBoxArenaScoreSource? arenaScoreSource = null, bool allowTicketPurchasesWithGold = true, Func<bool>? humanizedAutomationEnabled = null, bool resumePendingUnderground = false, bool stopAfterUndergroundUnlocked = false, bool spendAllGoldOnTickets = false, IFirestoneArenaClassStatsSource? firestoneClassStatsSource = null, ArenaTicketBudget? ticketBudget = null)
	{
		_client = client;
		_mainMenuStartup = new MainMenuStartupCoordinator(client);
		_variant = variant;
		_requestedVariant = variant;
		_undergroundPending = (variant == ArenaVariant.Underground) & resumePendingUnderground;
		if (_undergroundPending)
		{
			_variant = ArenaVariant.Normal;
		}
		_processId = processId.GetValueOrDefault();
		_enableStartScreenDismissal = enableStartScreenDismissal;
		_allowTicketPurchasesWithGold = allowTicketPurchasesWithGold;
		_stopAfterUndergroundUnlocked = stopAfterUndergroundUnlocked;
		_spendAllGoldOnTickets = spendAllGoldOnTickets;
		_ticketBudget = (spendAllGoldOnTickets ? ticketBudget : null);
		_entryOptions = new ArenaEntryOptionsPolicy(stopAfterUndergroundUnlocked, spendAllGoldOnTickets, _ticketBudget);
		_humanizedAutomationEnabled = humanizedAutomationEnabled;
		_humanizedInteractionPacer = ((humanizedAutomationEnabled == null) ? null : new HumanizedInteractionPacer());
		_arenaRecommendationSource = arenaRecommendationSource ?? new NeteaseBoxArenaRecommendationSource();
		_arenaScoreSource = arenaScoreSource ?? new NeteaseBoxArenaScoreSource();
		_firestoneClassStatsSource = firestoneClassStatsSource ?? new FirestoneArenaClassStatsSource();
		_matchmakingMonitor = new HearthstoneMatchmakingMonitor(client, matchmakingTimeout);
		_settlementNavigator = new HearthstoneConstructedNavigator(client, processId, matchmakingTimeout, enableStartScreenDismissal, humanizedAutomationEnabled);
		_matchmakingMonitor.Log += LogMessage;
		_settlementNavigator.Log += LogMessage;
		_arenaRecommendationSource.Log += LogMessage;
		if (_arenaRecommendationSource != _arenaScoreSource)
		{
			_arenaScoreSource.Log += LogMessage;
		}
		_settlementNavigator.GameCompleted += (ConstructedGameResult result) =>
		{
			GameCompleted?.Invoke(result);
		};
	}

	public Task<bool> TryAdvanceTerminalSettlementAsync(ConstructedSettings settings, CancellationToken cancellationToken)
	{
		return _settlementNavigator.TryAdvanceTerminalSettlementAsync(settings, cancellationToken);
	}

	public Task<bool> TryPrepareConstructedAsync(ConstructedSettings settings, CancellationToken cancellationToken)
	{
		return TryPrepareArenaCoreAsync(settings, confirmedGameOver: false, cancellationToken);
	}

	public Task<bool> TryHandleConfirmedGameOverAsync(ConstructedSettings settings, CancellationToken cancellationToken)
	{
		return TryPrepareArenaCoreAsync(settings, confirmedGameOver: true, cancellationToken);
	}

	public async Task<bool> TryRecoverDisconnectedClientOnlyAsync(CancellationToken cancellationToken)
	{
		bool flag = await _settlementNavigator.TryRecoverDisconnectedClientOnlyAsync(cancellationToken);
		if (flag)
		{
			SetBlockingStatus(_settlementNavigator.BlockingStatus ?? "客户端离线，等待自动重启");
		}
		return flag;
	}

	private async Task<bool> TryPrepareArenaCoreAsync(ConstructedSettings settings, bool confirmedGameOver, CancellationToken cancellationToken)
	{
		await _navigationGate.WaitAsync(cancellationToken);
		try
		{
			if (_entryOptionsStopped)
			{
				return false;
			}
			if (await TryRecoverDisconnectedClientOnlyAsync(cancellationToken))
			{
				return true;
			}
			if (confirmedGameOver)
			{
				_matchmakingMonitor.ResetForConfirmedGameOver();
				SetMatchmakingActivityState(MatchmakingActivityState.NotMatching);
			}
			else
			{
				MatchmakingMonitorResult matchmakingMonitorResult = await _matchmakingMonitor.CheckAndRecoverAsync(cancellationToken);
				if (matchmakingMonitorResult.IsMatching)
				{
					SetMatchmakingActivityState(MatchmakingActivityState.Matching);
					SetBlockingStatus(matchmakingMonitorResult.RestartRequested ? ("匹配超时请求恢复：竞技场已连续匹配 " + HearthstoneMatchmakingMonitor.FormatElapsed(matchmakingMonitorResult.Elapsed) + "，请求重启客户端和脚本") : ("竞技场匹配中 " + HearthstoneMatchmakingMonitor.FormatElapsed(matchmakingMonitorResult.Elapsed)));
					return matchmakingMonitorResult.RecoveryTriggered;
				}
				if (matchmakingMonitorResult.IsTransitioningToGame)
				{
					SetMatchmakingActivityState(MatchmakingActivityState.TransitioningToGame);
					SetBlockingStatus("竞技场已匹配到对手，等待进入对局");
					return false;
				}
				SetMatchmakingActivityState(MatchmakingActivityState.NotMatching);
			}
			ArenaNavigationState state = await ReadStateAsync(cancellationToken);
			if (state.BattlegroundsLobbyVisible)
			{
				await _settlementNavigator.TryLeaveBattlegroundsLobbyAsync(cancellationToken);
				SetBlockingStatus("正在从酒馆大厅返回主界面，准备进入竞技场");
				return true;
			}
			if (_rewardRecovery.Observe(state, DateTimeOffset.UtcNow))
			{
				SetBlockingStatus("竞技场终极奖励超时请求恢复：终极奖励超过 90 秒仍未退出，请求重启本账号客户端和脚本");
				return false;
			}
			bool landingStable = _landingReadyGate.Observe(state, DateTimeOffset.UtcNow);
			if (landingStable && !state.RewardsVisible && !state.RewardListPopupVisible && !_rewardFlowObserved)
			{
				MatchStartPreflightResult matchStartPreflightResult = BeforeQueuePreparationCheck?.Invoke();
				if ((object)matchStartPreflightResult != null)
				{
					SetBlockingStatus(matchStartPreflightResult.Message);
					return true;
				}
			}
			if ((_stopAfterUndergroundUnlocked || _spendAllGoldOnTickets) && state.SceneReady && state.ArenaLandingVisible)
			{
				string text = $"金币={state.Gold}，通票={state.TicketsOwned}，地下已解锁={state.UndergroundUnlocked}";
				if (text != _entryBalanceSignature)
				{
					_entryBalanceSignature = text;
					LogMessage("竞技场入场检查：" + text);
				}
			}
			ArenaEntryOptionAction arenaEntryOptionAction = _entryOptions.Evaluate(state, DateTimeOffset.UtcNow);
			bool flag = _spendAllGoldOnTickets && state.SceneReady && state.ArenaLandingVisible && state.GoldAvailable && (state.Gold < state.TicketGoldCost || (_ticketBudget != null && !_ticketBudget.CanPurchase(state.TicketGoldCost)));
			if (flag)
			{
				bool flag2 = ((arenaEntryOptionAction == ArenaEntryOptionAction.Continue || arenaEntryOptionAction == ArenaEntryOptionAction.Stop) ? true : false);
				flag = flag2;
			}
			if (flag)
			{
				_ticketConversionChecked = true;
			}
			if ((uint)(arenaEntryOptionAction - 3) <= 1u)
			{
				_entryOptionsStopped = true;
				string text2 = ((arenaEntryOptionAction == ArenaEntryOptionAction.Stop) ? "地下竞技场已解锁（地上7胜），已达到解锁停止条件。" : "竞技场门票购买45秒未确认到账，停止本账号以避免重复购买；请核对金币和通票余额。");
				SetBlockingStatus(text2);
				LogMessage(text2);
				RunLimitReached?.Invoke(text2);
				return false;
			}
			switch (arenaEntryOptionAction)
			{
			case ArenaEntryOptionAction.Wait:
				SetBlockingStatus("等待竞技场解锁状态或金币、通票余额确认");
				return false;
			case ArenaEntryOptionAction.PurchaseOneTicket:
				if (!landingStable)
				{
					SetBlockingStatus("等待竞技场页面稳定后将金币购买门票");
					return false;
				}
				_entryOptions.MarkPurchaseSubmitted(state, DateTimeOffset.UtcNow);
				await TryCommandAsync("arenaPurchaseTickets", new
				{
					quantity = 1,
					spendAllGold = true,
					maximumGold = state.TicketGoldCost
				}, cancellationToken);
				SetBlockingStatus($"将金币购买门票：已请求购买1张（{state.TicketGoldCost}金币），等待扣款和到账确认");
				return true;
			default:
			{
				if (_requestedVariant == ArenaVariant.Underground && state.SceneReady)
				{
					if (!state.UndergroundUnlocked.HasValue)
					{
						SetBlockingStatus("等待读取地下竞技场解锁状态");
						return false;
					}
					bool? undergroundUnlocked = state.UndergroundUnlocked;
					if (undergroundUnlocked.HasValue && undergroundUnlocked != true && !_undergroundPending)
					{
						_undergroundPending = true;
						_variant = ArenaVariant.Normal;
						AutomaticModeChanged?.Invoke(_variant, arg2: true);
						LogMessage("地下竞技场尚未解锁，自动改为地上竞技场；解锁并领完本轮终局奖励后再转地下");
					}
					if (_undergroundPending)
					{
						undergroundUnlocked = state.UndergroundUnlocked;
						if (undergroundUnlocked.HasValue && undergroundUnlocked == true && !_undergroundUnlockObserved)
						{
							_undergroundUnlockObserved = true;
							LogMessage("已读取到地下竞技场解锁标志；确认地上本轮结束和终局奖励领取完毕后再切换");
						}
					}
					if (_undergroundPending)
					{
						undergroundUnlocked = state.UndergroundUnlocked;
						if (undergroundUnlocked.HasValue && undergroundUnlocked == true && state.SelectedVariant == ArenaVariant.Normal && state.ArenaLandingVisible && !state.HasActiveRun && !state.RewardsVisible && !state.RewardListPopupVisible && !_rewardFlowObserved)
						{
							_undergroundPending = false;
							_variant = ArenaVariant.Underground;
							AutomaticModeChanged?.Invoke(_variant, arg2: false);
							LogMessage("已确认地下竞技场解锁且地上本轮奖励领取完毕，开始转入地下竞技场");
						}
					}
				}
				if (!state.Ready)
				{
					if (await _mainMenuStartup.TryHandleAsync(claimRewards: false, LogMessage, cancellationToken, settings.AutoClaimAchievements))
					{
						SetBlockingStatus(_mainMenuStartup.Status);
						return true;
					}
					if (_mainMenuStartup.StartScreenVisible)
					{
						if (_enableStartScreenDismissal)
						{
							await TryCommandAsync("dismissStartScreen", new
							{
								dryRun = false
							}, cancellationToken);
						}
						SetBlockingStatus("等待关闭启动页");
						return true;
					}
					flag = _enableStartScreenDismissal;
					if (flag)
					{
						flag = await TryCommandAsync("dismissStartScreen", new
						{
							dryRun = false
						}, cancellationToken);
					}
					if (flag)
					{
						SetBlockingStatus("等待关闭启动页");
						await Task.Delay(1000, cancellationToken);
						return true;
					}
					if (await TryDismissCommonPopupAsync(cancellationToken))
					{
						SetBlockingStatus("关闭竞技场外弹窗");
						await Task.Delay(600, cancellationToken);
						return true;
					}
					if (await TryCommandAsync("arenaOpen", new
					{
						dryRun = false
					}, cancellationToken))
					{
						SetBlockingStatus("进入竞技场");
						await Task.Delay(1600, cancellationToken);
						return true;
					}
					if (await _settlementNavigator.TryDismissPostGameLayerOnlyAsync(settings, cancellationToken, includeGenericRewardPopups: false))
					{
						SetBlockingStatus("关闭竞技场对局结算");
						await Task.Delay(700, cancellationToken);
						return true;
					}
					SetBlockingStatus("等待主界面竞技场入口");
					return false;
				}
				if (state.RewardListPopupVisible)
				{
					if (await TryCommandAsync("arenaDismissRewardListPopup", new { }, cancellationToken))
					{
						SetBlockingStatus("关闭竞技场奖励一览");
						await Task.Delay(600, cancellationToken);
						return true;
					}
					SetBlockingStatus("等待关闭竞技场奖励一览");
					return false;
				}
				ArenaDraftNavigationState draftState = await ReadDraftStateAsync(cancellationToken);
				if (long.TryParse(draftState.DeckId, out var result) && result > 0)
				{
					CurrentRunId = draftState.DeckId;
				}
				if (_spendAllGoldOnTickets && !_ticketConversionChecked && !state.ArenaLandingVisible && draftState.IsDraftFlow)
				{
					if (DateTimeOffset.UtcNow < _suppressDraftMutationUntil)
					{
						return false;
					}
					bool result2 = await TryCommandAsync("arenaReturnToLanding", new { }, cancellationToken);
					_suppressDraftMutationUntil = DateTimeOffset.UtcNow.AddSeconds(3.0);
					SetBlockingStatus("返回竞技场主界面，先用金币购买门票");
					return result2;
				}
				if (_arenaRecommendationSource is NeteaseDirectArenaDraftSource neteaseDirectArenaDraftSource)
				{
					await neteaseDirectArenaDraftSource.UpdateDraftStateAsync(draftState, cancellationToken);
				}
				if (state.HasActiveRun)
				{
					if (_arenaRoundObservedAt == DateTimeOffset.MinValue)
					{
						_arenaRoundObservedAt = DateTimeOffset.Now;
					}
					if (state.Wins >= 0)
					{
						_lastArenaWins = state.Wins;
					}
					if (state.Losses >= 0)
					{
						_lastArenaLosses = state.Losses;
					}
				}
				if (state.RewardsVisible)
				{
					_rewardFlowObserved = true;
					DateTimeOffset startedAt = ((_arenaRoundObservedAt == DateTimeOffset.MinValue) ? DateTimeOffset.Now : _arenaRoundObservedAt);
					bool flag3 = (object)_pendingCompletedArenaRound == null;
					if ((object)_pendingCompletedArenaRound == null)
					{
						_pendingCompletedArenaRound = new CompletedGameSummary
						{
							Mode = MatchHistoryMode.Arena,
							MatchKey = $"arena-{_variant}-{(string.IsNullOrEmpty(CurrentRunId) ? startedAt.UtcTicks.ToString() : CurrentRunId)}",
							ArenaRunId = CurrentRunId,
							StartedAt = startedAt,
							CompletedAt = DateTimeOffset.Now,
							ArenaVariant = _variant,
							ArenaWins = ((state.Wins >= 0) ? state.Wins : _lastArenaWins),
							ArenaLosses = ((state.Losses >= 0) ? state.Losses : _lastArenaLosses)
						};
					}
					if (flag3)
					{
						ArenaRoundSettled?.Invoke(_pendingCompletedArenaRound);
					}
					if (DateTimeOffset.UtcNow < _nextRewardAdvanceAt)
					{
						SetBlockingStatus("领取竞技场终极奖励中");
						return false;
					}
					bool flag4 = await TryCommandAsync("arenaAdvanceRewards", new { }, cancellationToken);
					_nextRewardAdvanceAt = DateTimeOffset.UtcNow.AddSeconds(1.5);
					SetBlockingStatus(flag4 ? "已内部推进竞技场终极奖励" : "等待竞技场终极奖励动画");
					return flag4;
				}
				if (_rewardFlowObserved && !state.HasActiveRun)
				{
					_rewardFlowObserved = false;
					_lastRewardAdvanceStage = "";
					_nextRewardAdvanceAt = DateTimeOffset.MinValue;
					CompletedGameSummary obj = _pendingCompletedArenaRound ?? new CompletedGameSummary
					{
						Mode = MatchHistoryMode.Arena,
						MatchKey = $"arena-{_variant}-{DateTimeOffset.Now.UtcTicks}",
						ArenaRunId = CurrentRunId,
						StartedAt = ((_arenaRoundObservedAt == DateTimeOffset.MinValue) ? DateTimeOffset.Now : _arenaRoundObservedAt),
						CompletedAt = DateTimeOffset.Now,
						ArenaVariant = _variant,
						ArenaWins = _lastArenaWins,
						ArenaLosses = _lastArenaLosses
					};
					ArenaRoundCompleted?.Invoke(obj);
					_pendingCompletedArenaRound = null;
					CurrentRunId = "";
					_arenaRoundObservedAt = DateTimeOffset.MinValue;
					_lastArenaWins = -1;
					_lastArenaLosses = -1;
					SetBlockingStatus("竞技场本轮终极奖励已领取");
					return true;
				}
				if (draftState.CompletedDraftAwaitingExit && !state.ArenaLandingVisible)
				{
					if (_completedDraftExitStuckSince == DateTimeOffset.MinValue)
					{
						_completedDraftExitStuckSince = DateTimeOffset.UtcNow;
					}
					if (DateTimeOffset.UtcNow - _completedDraftExitStuckSince < TimeSpan.FromSeconds(3.0))
					{
						SetBlockingStatus("30 张选牌已完成，等待返回竞技场主界面");
						return false;
					}
					if (await TryCommandAsync("arenaReturnToLanding", new { }, cancellationToken))
					{
						_completedDraftExitStuckSince = DateTimeOffset.MinValue;
						_suppressDraftMutationUntil = DateTimeOffset.UtcNow.AddSeconds(3.0);
						SetBlockingStatus("30 张选牌已完成，已内部返回竞技场主界面");
						await Task.Delay(1000, cancellationToken);
						return true;
					}
					SetBlockingStatus("等待 30 张选牌完成页返回竞技场主界面");
					return false;
				}
				_completedDraftExitStuckSince = DateTimeOffset.MinValue;
				if (draftState.MissingActiveDraftChoices)
				{
					DateTimeOffset now = DateTimeOffset.UtcNow;
					if (_missingDraftChoicesSince == DateTimeOffset.MinValue)
					{
						_missingDraftChoicesSince = now;
					}
					if (now - _missingDraftChoicesSince < TimeSpan.FromSeconds(8.0) || now < _nextDraftChoicesReloadAt)
					{
						SetBlockingStatus(draftState.IsRedrafting ? "等待地下竞技场优化候选牌显示" : "等待英雄选择后的第一组选牌显示");
						return false;
					}
					bool flag5 = await TryCommandAsync("arenaRecoverDraftStart", new { }, cancellationToken);
					_missingDraftChoicesSince = now;
					_nextDraftChoicesReloadAt = now.AddSeconds(12.0);
					if (flag5)
					{
						_suppressDraftMutationUntil = now.AddSeconds(3.0);
						SetBlockingStatus(draftState.IsRedrafting ? "优化候选牌未显示，已重新请求当前组选牌" : "英雄后候选牌未显示，已重新请求第一组选牌");
						return true;
					}
					SetBlockingStatus(draftState.IsRedrafting ? "等待重新加载地下竞技场优化候选牌" : "等待重新加载英雄后的第一组选牌");
					return false;
				}
				_missingDraftChoicesSince = DateTimeOffset.MinValue;
				_nextDraftChoicesReloadAt = DateTimeOffset.MinValue;
				bool flag6 = draftState.Ready && draftState.ArenaState.Equals("DRAFTING", StringComparison.OrdinalIgnoreCase) && draftState.DeckCardCount >= 0 && draftState.DeckMaxCardCount > 0 && draftState.DeckCardCount < draftState.DeckMaxCardCount;
				if (flag6 && _initialDraftResumeRequested)
				{
					if (DateTimeOffset.UtcNow < _suppressDraftMutationUntil)
					{
						SetBlockingStatus($"等待恢复后的竞技场选牌稳定（{draftState.DeckCardCount}/{draftState.DeckMaxCardCount}）");
						return false;
					}
					return await TryHandleDraftAsync(draftState, cancellationToken);
				}
				if (flag6 && state.ArenaLandingVisible)
				{
					if (DateTimeOffset.UtcNow < _suppressDraftMutationUntil)
					{
						SetBlockingStatus($"等待恢复竞技场选牌（{draftState.DeckCardCount}/{draftState.DeckMaxCardCount}）");
						return false;
					}
					if (await TryCommandAsync("arenaClickPlay", ArenaPlayArguments, cancellationToken))
					{
						_initialDraftResumeRequested = true;
						_suppressDraftMutationUntil = DateTimeOffset.UtcNow.AddSeconds(5.0);
						SetBlockingStatus($"已内部继续竞技场选牌（{draftState.DeckCardCount}/{draftState.DeckMaxCardCount}）");
						await Task.Delay(1200, cancellationToken);
						return true;
					}
					SetBlockingStatus($"等待竞技场继续选牌按钮（{draftState.DeckCardCount}/{draftState.DeckMaxCardCount}）");
					return false;
				}
				if (!flag6)
				{
					_initialDraftResumeRequested = false;
				}
				if (state.HasVisibleUndergroundRedraftAction)
				{
					if (DateTimeOffset.UtcNow < _suppressDraftMutationUntil)
					{
						SetBlockingStatus("等待进入地下竞技场优化选牌");
						return false;
					}
					if (await TryCommandAsync("arenaClickPlay", ArenaPlayArguments, cancellationToken))
					{
						ResetRedraftTracking();
						_suppressDraftMutationUntil = DateTimeOffset.UtcNow.AddSeconds(3.0);
						SetBlockingStatus("已内部点击选择新卡牌，等待地下竞技场优化选牌");
						await Task.Delay(1200, cancellationToken);
						return true;
					}
					SetBlockingStatus("等待地下竞技场选择新卡牌按钮");
					return false;
				}
				if (draftState.Ready && draftState.IsDraftFlow)
				{
					return await TryHandleDraftAsync(draftState, cancellationToken);
				}
				if (flag6)
				{
					SetBlockingStatus($"等待竞技场下一组选牌完整显示（{draftState.DeckCardCount}/{draftState.DeckMaxCardCount}）");
					return false;
				}
				if (state.Redrafting && draftState.Ready && !draftState.IsDraftFlow)
				{
					if (DateTimeOffset.UtcNow < _suppressDraftMutationUntil)
					{
						SetBlockingStatus("等待进入地下竞技场优化选牌");
						return false;
					}
					bool pendingRedraft = draftState.ArenaState.Equals("MIDRUN_REDRAFT_PENDING", StringComparison.OrdinalIgnoreCase);
					if ((!pendingRedraft) ? (await TryCommandAsync("arenaClickPlay", ArenaPlayArguments, cancellationToken)) : (await TryCommandAsync("arenaStartRedraft", new { }, cancellationToken)))
					{
						_suppressDraftMutationUntil = DateTimeOffset.UtcNow.AddSeconds(3.0);
						SetBlockingStatus(pendingRedraft ? "已内部启动地下竞技场败局优化" : "已内部点击选择新卡牌，等待地下竞技场优化选牌");
						await Task.Delay(1200, cancellationToken);
						return true;
					}
					SetBlockingStatus(pendingRedraft ? "等待内部启动地下竞技场败局优化" : "等待地下竞技场选择新卡牌按钮");
					return false;
				}
				if (draftState.Ready && (state.DraftingVisible || state.ShouldBeDrafting) && !draftState.IsDraftFlow)
				{
					SetBlockingStatus(state.Redrafting ? "等待地下竞技场优化选牌动画" : "等待竞技场下一组选牌完整显示");
					return false;
				}
				if (!draftState.Ready && (state.Redrafting || state.DraftingVisible || state.ShouldBeDrafting))
				{
					SetBlockingStatus(state.Redrafting ? "等待地下竞技场优化选牌状态" : "等待竞技场选牌状态");
					return false;
				}
				ResetRedraftTracking();
				if (!state.ArenaLandingVisible)
				{
					if (await TryDismissCommonPopupAsync(cancellationToken))
					{
						SetBlockingStatus("关闭竞技场外弹窗");
						await Task.Delay(600, cancellationToken);
						return true;
					}
					if (await TryCommandAsync("arenaOpen", new
					{
						dryRun = false
					}, cancellationToken))
					{
						SetBlockingStatus("进入竞技场");
						await Task.Delay(1600, cancellationToken);
						return true;
					}
					SetBlockingStatus("等待竞技场主界面过渡完成");
					return false;
				}
				if (state.SelectedVariant != _variant)
				{
					if (await TryCommandAsync("arenaSwitchMode", new
					{
						mode = ((_variant == ArenaVariant.Underground) ? "Underground" : "Normal")
					}, cancellationToken))
					{
						SetBlockingStatus((_variant == ArenaVariant.Underground) ? "切换到地下竞技场" : "切换到地上竞技场");
						await Task.Delay(1000, cancellationToken);
						return true;
					}
					SetBlockingStatus("等待竞技场模式切换");
					return false;
				}
				if (!settings.AutoQueue)
				{
					SetBlockingStatus("竞技场自动匹配已关闭");
					return false;
				}
				if (!state.PlayButtonEnabled || DateTimeOffset.UtcNow < _suppressPlayUntil)
				{
					SetBlockingStatus(state.HasActiveRun ? "等待竞技场开始按钮" : "等待进入竞技场");
					return false;
				}
				int num = ValidateEntryResources(state);
				if (!landingStable)
				{
					SetBlockingStatus("等待竞技场界面加载完成、过场结束及开始按钮稳定");
					return false;
				}
				if (!state.HasActiveRun && num > 0)
				{
					if (!state.GoldAvailable)
					{
						SetBlockingStatus("等待读取金币后购买竞技场门票");
						return false;
					}
					if (_purchasePendingTicketBalance >= 0 && state.TicketsOwned > _purchasePendingTicketBalance)
					{
						_purchasePendingUntil = DateTimeOffset.MinValue;
						_purchasePendingTicketBalance = -1;
					}
					if (DateTimeOffset.UtcNow < _purchasePendingUntil)
					{
						SetBlockingStatus($"等待竞技场通票到账（当前 {state.TicketsOwned}/{state.TicketsRequired}）");
						return false;
					}
					await DelayHumanizedInteractionAsync(HumanizedActionCategory.AccountMutation, cancellationToken);
					if (_ticketBudget != null)
					{
						_entryOptions.MarkPurchaseSubmitted(state, DateTimeOffset.UtcNow);
					}
					if (!(await TryCommandAsync("arenaPurchaseTickets", new
					{
						quantity = 1,
						maximumGold = state.TicketGoldCost
					}, cancellationToken)))
					{
						SetBlockingStatus("购买竞技场门票请求未完成");
						return false;
					}
					_purchasePendingUntil = DateTimeOffset.UtcNow.AddSeconds(45.0);
					_purchasePendingTicketBalance = state.TicketsOwned;
					SetBlockingStatus($"已提交购买 1 张竞技场通票（{state.TicketGoldCost} 金币），等待余额确认");
					return true;
				}
				_purchasePendingUntil = DateTimeOffset.MinValue;
				_purchasePendingTicketBalance = -1;
				long preparationStarted = Stopwatch.GetTimestamp();
				if (state.HasActiveRun)
				{
					if (settings.AutoClaimRewardTrack)
					{
						AchievementClaimResult achievementClaimResult = await new PreMatchRewardCoordinator(_client).ClaimBeforeMatchAsync(LogMessage, cancellationToken);
						if (achievementClaimResult != AchievementClaimResult.Ready)
						{
							SetBlockingStatus((achievementClaimResult == AchievementClaimResult.Recover) ? "通行证奖励收尾超时请求恢复" : "等待竞技场匹配界面稳定");
							return true;
						}
					}
					if (settings.AutoClaimAchievements)
					{
						AchievementClaimResult achievementClaimResult2 = await new AchievementClaimCoordinator(_client).ClaimBeforeMatchAsync(LogMessage, cancellationToken);
						if (achievementClaimResult2 != AchievementClaimResult.Ready)
						{
							SetBlockingStatus((achievementClaimResult2 == AchievementClaimResult.Recover) ? "成就奖励收尾超时请求恢复" : "等待竞技场匹配界面稳定");
							return true;
						}
						if (!(await new SeasonalRewardCoordinator(_client, AnniversaryRewardClaim).ClaimBeforeMatchAsync(enabled: true, LogMessage, cancellationToken)))
						{
							SetBlockingStatus("等待竞技场匹配界面稳定");
							return true;
						}
					}
					if (!(await new JourneyProgressionCoordinator(_client).CheckBeforeMatchAsync(settings.AutoContinueJourney, LogMessage, cancellationToken)))
					{
						SetBlockingStatus("等待竞技场匹配界面稳定");
						return true;
					}
				}
				await DelayHumanizedInteractionAsync((state.HasActiveRun && _matchmakingMonitor.MatchStartRequestSequence > 0) ? HumanizedActionCategory.PostGameQueue : HumanizedActionCategory.MatchStart, cancellationToken, state.HasActiveRun ? new long?(_matchmakingMonitor.MatchStartRequestSequence) : ((long?)null), Stopwatch.GetElapsedTime(preparationStarted));
				if (state.HasActiveRun && BeforeMatchStartCheck != null)
				{
					MatchStartPreflightResult matchStartPreflightResult2 = await BeforeMatchStartCheck(cancellationToken);
					if (matchStartPreflightResult2.Decision != MatchStartPreflightDecision.Allow)
					{
						SetBlockingStatus(matchStartPreflightResult2.Message);
						if (matchStartPreflightResult2.ShouldLog)
						{
							LogMessage(matchStartPreflightResult2.Message + (string.IsNullOrEmpty(matchStartPreflightResult2.Diagnostic) ? "" : ("；" + matchStartPreflightResult2.Diagnostic)));
						}
						return true;
					}
				}
				if (!(await TryCommandAsync("arenaClickPlay", ArenaPlayArguments, cancellationToken)))
				{
					SetBlockingStatus("等待竞技场开始按钮");
					return false;
				}
				_suppressPlayUntil = DateTimeOffset.UtcNow.AddSeconds(8.0);
				if (state.HasActiveRun)
				{
					_matchmakingMonitor.MarkMatchStartRequested();
					SetBlockingStatus("已点击竞技场开始，等待匹配");
				}
				else
				{
					SetBlockingStatus("已使用竞技场通票，等待进入选牌");
				}
				await Task.Delay(1200, cancellationToken);
				return true;
			}
			}
		}
		finally
		{
			_navigationGate.Release();
		}
	}

	private int ValidateEntryResources(ArenaNavigationState state)
	{
		if (state.HasActiveRun || state.TicketsOwned < 0)
		{
			return 0;
		}
		int num = Math.Max(0, state.TicketsRequired - state.TicketsOwned);
		if (num == 0)
		{
			return 0;
		}
		if (!_allowTicketPurchasesWithGold)
		{
			throw new ArenaNavigationException($"竞技场通票不足：当前 {state.TicketsOwned}/{state.TicketsRequired}；已启用“不用金币主动购买通票”，脚本已停止。");
		}
		long num2 = (long)num * (long)state.TicketGoldCost;
		if (_ticketBudget != null && _ticketBudget.Remaining < num2)
		{
			throw new ArenaNavigationException($"竞技场通票不足，购票累计剩余额度为{_ticketBudget.Remaining}金币；请在运行设置中手动重设本账号额度后继续。");
		}
		if (state.GoldAvailable && state.Gold < num2)
		{
			throw new ArenaNavigationException($"金币不够买竞技场门票：还缺 {num} 张通票，需要 {num2} 金币，当前只有 {state.Gold} 金币。");
		}
		return num;
	}

	private async Task<bool> TryHandleDraftAsync(ArenaDraftNavigationState state, CancellationToken cancellationToken)
	{
		if (_arenaRecommendationSource is NeteaseDirectArenaDraftSource && !state.ArenaState.Equals("EDITING_DECK", StringComparison.OrdinalIgnoreCase) && state.ChoiceSetId != 0 && state.ChoiceSetId == _lastDirectDraftChoiceSetId && state.DeckId == _lastDirectDraftDeckId)
		{
			SetBlockingStatus("已提交本组选牌，等待服务器下发下一组选项");
			return false;
		}
		DateTimeOffset utcNow = DateTimeOffset.UtcNow;
		if (utcNow >= _nextDraftDiagnosticAt)
		{
			_nextDraftDiagnosticAt = utcNow.AddSeconds(15.0);
			LogMessage($"竞技场选牌状态：{state.ArenaState}，牌组 {state.DeckCardCount}/{state.DeckMaxCardCount}，候选 {state.Choices.Count}（有效 {Enumerable.Count(state.Choices, (ArenaDraftChoice choice) => choice.Valid)}，实例 {Enumerable.Count(state.Choices, (ArenaDraftChoice choice) => choice.ActorReady)}），动画完成={state.AnimationComplete}，展示中={state.CardsBeingShown}，处理展示={state.HandlingChoiceDisplay}，可选择={state.ReadyToPick}");
		}
		if (DateTimeOffset.UtcNow < _suppressDraftMutationUntil)
		{
			SetBlockingStatus(state.ArenaState.Equals("EDITING_DECK", StringComparison.OrdinalIgnoreCase) ? "等待竞技场弃牌动画" : "等待竞技场选牌动画");
			return false;
		}
		ArenaDraftChoice[] array = state.Choices.Where((ArenaDraftChoice choice) => choice.Valid).ToArray();
		bool flag = array.Length != 0 && array.All((ArenaDraftChoice choice) => choice.ActorReady);
		bool flag2 = state.ArenaState.Equals("DRAFTING", StringComparison.OrdinalIgnoreCase) || state.ArenaState.Equals("REDRAFTING", StringComparison.OrdinalIgnoreCase);
		bool flag3 = array.Length != 0 && !flag && state.AnimationComplete && ((state.HandlingChoiceDisplay && state.CardsBeingShown) | flag2);
		if ((flag2 & flag) && state.AnimationComplete && !state.CardsBeingShown)
		{
			if (_draftChoiceDisplayStuckSince == DateTimeOffset.MinValue)
			{
				_draftChoiceDisplayStuckSince = DateTimeOffset.UtcNow;
			}
			bool flag4 = DateTimeOffset.UtcNow - _draftChoiceDisplayStuckSince >= TimeSpan.FromSeconds(3.0);
			if (flag4)
			{
				flag4 = await TryCommandAsync("arenaRecoverDraftChoices", new { }, cancellationToken);
			}
			if (flag4)
			{
				_draftChoiceDisplayStuckSince = DateTimeOffset.MinValue;
				_suppressDraftMutationUntil = DateTimeOffset.UtcNow.AddSeconds(3.0);
				SetBlockingStatus("竞技场候选牌在重连后隐藏，已重新展示当前三张牌");
				return true;
			}
			SetBlockingStatus("等待重新展示竞技场当前三张候选牌");
			return false;
		}
		if ((state.HandlingChoiceDisplay && state.AnimationComplete && state.CardsBeingShown) & flag)
		{
			if (_draftChoiceDisplayStuckSince == DateTimeOffset.MinValue)
			{
				_draftChoiceDisplayStuckSince = DateTimeOffset.UtcNow;
			}
			TimeSpan timeSpan = TimeSpan.FromSeconds(3.0);
			if (DateTimeOffset.UtcNow - _draftChoiceDisplayStuckSince < timeSpan)
			{
				SetBlockingStatus("等待竞技场三张候选牌显示动画完成");
				return false;
			}
			if (await TryCommandAsync(state.IsRedrafting ? "arenaRecoverDraftStart" : "arenaRecoverDraftChoices", new
			{
				force = state.IsRedrafting
			}, cancellationToken))
			{
				_draftChoiceDisplayStuckSince = DateTimeOffset.MinValue;
				_suppressDraftMutationUntil = DateTimeOffset.UtcNow.AddSeconds(3.0);
				SetBlockingStatus(state.IsRedrafting ? "优化候选牌显示卡住，已重新请求服务器当前三张牌" : "已恢复卡住的竞技场选牌显示");
				return true;
			}
			SetBlockingStatus("等待恢复卡住的竞技场选牌显示");
			return false;
		}
		if (flag3)
		{
			if (_draftChoiceActorsStuckSince == DateTimeOffset.MinValue)
			{
				_draftChoiceActorsStuckSince = DateTimeOffset.UtcNow;
			}
			bool flag4 = !state.IsRedrafting && DateTimeOffset.UtcNow - _draftChoiceActorsStuckSince >= TimeSpan.FromSeconds(15.0);
			if (flag4)
			{
				flag4 = await TryCommandAsync("arenaReturnToLanding", new { }, cancellationToken);
			}
			if (flag4)
			{
				_draftChoiceActorsStuckSince = DateTimeOffset.MinValue;
				_suppressDraftMutationUntil = DateTimeOffset.UtcNow.AddSeconds(4.0);
				SetBlockingStatus("候选牌实例化卡住，已返回竞技场主界面，准备内部继续选牌");
				return true;
			}
			TimeSpan timeSpan2 = (state.IsRedrafting ? TimeSpan.FromSeconds(12.0) : TimeSpan.FromSeconds(20.0));
			flag4 = DateTimeOffset.UtcNow - _draftChoiceActorsStuckSince >= timeSpan2;
			if (flag4)
			{
				flag4 = await TryCommandAsync(state.IsRedrafting ? "arenaRecoverDraftStart" : "arenaRecoverDraftChoices", new
				{
					force = state.IsRedrafting
				}, cancellationToken);
			}
			if (flag4)
			{
				_draftChoiceActorsStuckSince = DateTimeOffset.MinValue;
				_suppressDraftMutationUntil = DateTimeOffset.UtcNow.AddSeconds(3.0);
				SetBlockingStatus(state.IsRedrafting ? "优化候选牌实例化卡住，已重新请求服务器当前三张牌" : "已恢复竞技场候选牌数据，重新创建三张牌实例");
				return true;
			}
			SetBlockingStatus("等待竞技场候选牌实例化");
			return false;
		}
		_draftChoiceDisplayStuckSince = DateTimeOffset.MinValue;
		bool flag5 = state.ArenaState.Equals("EDITING_DECK", StringComparison.OrdinalIgnoreCase);
		if (state.ReadyToPick && !flag5)
		{
			ResetRedraftTracking();
			ArenaDraftChoice[] choices = state.Choices.Where((ArenaDraftChoice choice) => choice.Valid && choice.ActorReady).ToArray();
			if (choices.Length != Enumerable.Count(state.Choices, (ArenaDraftChoice choice) => choice.Valid))
			{
				if (_draftChoiceActorsStuckSince == DateTimeOffset.MinValue)
				{
					_draftChoiceActorsStuckSince = DateTimeOffset.UtcNow;
				}
				bool flag4 = DateTimeOffset.UtcNow - _draftChoiceActorsStuckSince >= TimeSpan.FromSeconds(15.0);
				if (flag4)
				{
					flag4 = await TryCommandAsync("arenaRecoverDraftChoices", new { }, cancellationToken);
				}
				if (flag4)
				{
					_draftChoiceActorsStuckSince = DateTimeOffset.MinValue;
					_suppressDraftMutationUntil = DateTimeOffset.UtcNow.AddSeconds(3.0);
					SetBlockingStatus("已恢复竞技场候选牌显示，等待三张牌实例化");
					return true;
				}
				SetBlockingStatus("等待竞技场三张候选牌完整显示");
				return false;
			}
			_draftChoiceActorsStuckSince = DateTimeOffset.MinValue;
			string[] choiceCardIds = choices.Select((ArenaDraftChoice choice) => choice.CardId).ToArray();
			FirestoneArenaHeroRecommendation firestoneHero = await TryReadFirestoneHeroAsync(state, choices, cancellationToken);
			ArenaDraftChoice selected = firestoneHero?.Selected.Choice;
			bool selectedByScore = false;
			int selectedScore = 0;
			if ((object)selected == null)
			{
				RecommendationReadResult recommendationReadResult = await TryReadRecommendationWithRecoveryAsync(choiceCardIds, expectDiscard: false, cancellationToken);
				selected = recommendationReadResult.Recommendation?.ChooseCardIds.Select((string b) => choices.FirstOrDefault((ArenaDraftChoice choice) => string.Equals(choice.CardId, b, StringComparison.OrdinalIgnoreCase))).FirstOrDefault((ArenaDraftChoice choice) => choice != null);
				if (selected == null && !recommendationReadResult.AllowScoreFallback)
				{
					SetBlockingStatus(recommendationReadResult.Restarted ? "盒子已重启，等待当前组选牌推荐恢复" : "等待盒子竞技场选牌推荐");
					return recommendationReadResult.Restarted;
				}
				if (selected == null)
				{
					IReadOnlyDictionary<string, int> scores = await TryReadScoresAsync(choiceCardIds, cancellationToken);
					if (!choices.All((ArenaDraftChoice choice) => scores.ContainsKey(choice.CardId)))
					{
						SetBlockingStatus(state.IsRedrafting ? "盒子重启后仍无推荐，等待读取地下竞技场三张牌完整评分" : "盒子重启后仍无推荐，等待读取三张牌完整评分");
						return false;
					}
					selected = (from choice in choices
						orderby scores[choice.CardId] descending, choice.Index descending
						select choice).First();
					selectedByScore = true;
					selectedScore = scores[selected.CardId];
				}
			}
			await DelayHumanizedInteractionAsync(HumanizedActionCategory.Choice, cancellationToken);
			if (!(await TryCommandAsync("arenaDraftPick", (_arenaRecommendationSource is NeteaseDirectArenaDraftSource || (object)firestoneHero != null) ? ((object)new
			{
				index = selected.Index,
				expectedChoiceSetId = state.ChoiceSetId,
				expectedCardId = selected.CardId
			}) : ((object)new
			{
				index = selected.Index
			}), cancellationToken)))
			{
				SetBlockingStatus("等待内部选中" + RecommendationLabel + "推荐卡牌 " + selected.CardId);
				return false;
			}
			_suppressDraftMutationUntil = DateTimeOffset.UtcNow.AddSeconds(1.2);
			if (_arenaRecommendationSource is NeteaseDirectArenaDraftSource neteaseDirectArenaDraftSource)
			{
				neteaseDirectArenaDraftSource.NotifyChoiceSelected(selected);
				_lastDirectDraftChoiceSetId = state.ChoiceSetId;
				_lastDirectDraftDeckId = state.DeckId;
			}
			bool flag6 = selectedByScore && choiceCardIds.All((string text) => text.StartsWith("HERO_", StringComparison.OrdinalIgnoreCase));
			HearthstoneArenaNavigator hearthstoneArenaNavigator = this;
			string blockingStatus;
			if ((object)firestoneHero != null)
			{
				blockingStatus = $"已按火石最新职业胜率选英雄 {selected.CardId}（{firestoneHero.Selected.Stats.PlayerClass}，{firestoneHero.Selected.Stats.WinRatePercent:0.00}%，第 {selected.Index} 张）；后续选牌恢复{RecommendationLabel}推荐";
			}
			else if (flag6)
			{
				blockingStatus = $"{RecommendationLabel}无英雄推荐，已按最高均胜选择 {selected.CardId}（{(double)selectedScore / 100.0:0.00}，第 {selected.Index} 张）";
			}
			else
			{
				blockingStatus = (selectedByScore ? $"已按{RecommendationLabel}最高评分选择 {selected.CardId}（{selectedScore} 分，第 {selected.Index} 张）" : $"已按{RecommendationLabel}推荐选择 {selected.CardId}（第 {selected.Index} 张）");
			}
			hearthstoneArenaNavigator.SetBlockingStatus(blockingStatus);
			return true;
		}
		if (flag5)
		{
			if (state.DeckCardCount > state.DeckMaxCardCount)
			{
				if (_activeDiscardRecommendation.Count == 0)
				{
					RecommendationReadResult recommendationReadResult2 = await TryReadRecommendationWithRecoveryAsync(state.DeckCards.Select((ArenaDraftDeckCard card) => card.CardId).ToArray(), expectDiscard: true, cancellationToken);
					NeteaseBoxArenaRecommendation? recommendation = recommendationReadResult2.Recommendation;
					int num = Math.Max(0, state.DeckCardCount - state.DeckMaxCardCount);
					IReadOnlyList<string> readOnlyList = recommendation?.DiscardCardIds ?? Array.Empty<string>();
					if (readOnlyList.Count == num && CanDiscardAll(state, readOnlyList))
					{
						_activeDiscardRecommendation = readOnlyList;
					}
					if (_activeDiscardRecommendation.Count == 0 && recommendationReadResult2.Restarted)
					{
						SetBlockingStatus("盒子已重启，等待地下竞技场 5 张弃牌推荐");
						return true;
					}
				}
				string cardId = FindNextDiscardCard(state);
				if (string.IsNullOrWhiteSpace(cardId))
				{
					SetBlockingStatus("等待" + RecommendationLabel + "给出地下竞技场 5 张弃牌推荐");
					return false;
				}
				await DelayHumanizedInteractionAsync(HumanizedActionCategory.Choice, cancellationToken);
				if (!(await TryCommandAsync("arenaRedraftRemove", new { cardId }, cancellationToken)))
				{
					SetBlockingStatus("等待内部弃掉" + RecommendationLabel + "推荐卡牌 " + cardId);
					return false;
				}
				_redraftRemovedCounts[cardId] = _redraftRemovedCounts.GetValueOrDefault(cardId) + 1;
				_suppressDraftMutationUntil = DateTimeOffset.UtcNow.AddMilliseconds(650.0);
				SetBlockingStatus($"已按{RecommendationLabel}推荐弃掉 {cardId}，牌组剩余 {state.DeckCardCount - 1}/{state.DeckMaxCardCount}");
				return true;
			}
			if (state.DeckCardCount == state.DeckMaxCardCount)
			{
				await DelayHumanizedInteractionAsync(HumanizedActionCategory.Choice, cancellationToken);
				if (await TryCommandAsync("arenaRedraftFinish", new { }, cancellationToken))
				{
					_suppressDraftMutationUntil = DateTimeOffset.UtcNow.AddSeconds(2.0);
					SetBlockingStatus("地下竞技场优化已按" + RecommendationLabel + "推荐提交");
					return true;
				}
			}
			SetBlockingStatus($"等待地下竞技场牌组达到 {state.DeckMaxCardCount} 张");
			return false;
		}
		SetBlockingStatus(state.IsRedrafting ? "地下竞技场优化选牌动画中" : "竞技场选牌动画中");
		return false;
	}

	private async Task DelayHumanizedInteractionAsync(HumanizedActionCategory category, CancellationToken cancellationToken, long? matchRequestSequence = null, TimeSpan preparationTime = default(TimeSpan))
	{
		if (_humanizedInteractionPacer == null)
		{
			return;
		}
		Func<bool>? humanizedAutomationEnabled = _humanizedAutomationEnabled;
		if (humanizedAutomationEnabled != null && humanizedAutomationEnabled())
		{
			int num = await _humanizedInteractionPacer.DelayAsync(category, enabled: true, cancellationToken, matchRequestSequence, preparationTime);
			if (num != 0)
			{
				LogMessage($"全模式仿真人在竞技场 {category} 操作前动态等待 {num} 毫秒");
			}
		}
	}

	private string FindNextDiscardCard(ArenaDraftNavigationState state)
	{
		Dictionary<string, int> dictionary = state.DeckCards.ToDictionary((ArenaDraftDeckCard card) => card.CardId, (ArenaDraftDeckCard card) => card.Count, StringComparer.OrdinalIgnoreCase);
		Dictionary<string, int> dictionary2 = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
		foreach (string item in _activeDiscardRecommendation)
		{
			int num = (dictionary2[item] = dictionary2.GetValueOrDefault(item) + 1);
			if (_redraftRemovedCounts.GetValueOrDefault(item) < num && dictionary.GetValueOrDefault(item) > 0)
			{
				return item;
			}
		}
		return "";
	}

	private static bool CanDiscardAll(ArenaDraftNavigationState state, IReadOnlyList<string> recommendation)
	{
		Dictionary<string, int> dictionary = state.DeckCards.ToDictionary((ArenaDraftDeckCard card) => card.CardId, (ArenaDraftDeckCard card) => card.Count, StringComparer.OrdinalIgnoreCase);
		foreach (string item in recommendation)
		{
			int valueOrDefault = dictionary.GetValueOrDefault(item);
			if (valueOrDefault <= 0)
			{
				return false;
			}
			dictionary[item] = valueOrDefault - 1;
		}
		return true;
	}

	private async Task<NeteaseBoxArenaRecommendation?> TryReadRecommendationAsync(IReadOnlyCollection<string> currentCardIds, bool expectDiscard, CancellationToken cancellationToken)
	{
		if (!(await EnsureArenaRecommendationSourceInitializedAsync(cancellationToken)))
		{
			return null;
		}
		using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		CancellationTokenSource cancellationTokenSource = timeout;
		TimeSpan delay;
		if (_arenaRecommendationSource is NeteaseDirectArenaDraftSource)
		{
			delay = TimeSpan.FromSeconds(10.0);
		}
		else
		{
			delay = (expectDiscard ? TimeSpan.FromSeconds(5.0) : TimeSpan.FromMilliseconds(900.0));
		}
		cancellationTokenSource.CancelAfter(delay);
		try
		{
			return await _arenaRecommendationSource.ReadAsync(currentCardIds, expectDiscard, timeout.Token);
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			return null;
		}
	}

	private async Task<RecommendationReadResult> TryReadRecommendationWithRecoveryAsync(IReadOnlyCollection<string> currentCardIds, bool expectDiscard, CancellationToken cancellationToken)
	{
		if (_arenaRecommendationSource is NeteaseDirectArenaDraftSource)
		{
			try
			{
				return new RecommendationReadResult(await TryReadRecommendationAsync(currentCardIds, expectDiscard, cancellationToken), !expectDiscard, Restarted: false);
			}
			catch (Exception ex) when (!(ex is OperationCanceledException) && !MemoryFailure.Is(ex))
			{
				LogMessage("更强AI2.0 选牌直连暂不可用：" + ex.Message);
				return new RecommendationReadResult(null, !expectDiscard, Restarted: false);
			}
		}
		NeteaseBoxArenaRecommendation neteaseBoxArenaRecommendation = await TryReadRecommendationAsync(currentCardIds, expectDiscard, cancellationToken);
		if (neteaseBoxArenaRecommendation != null)
		{
			ResetArenaRecommendationRecovery();
			return new RecommendationReadResult(neteaseBoxArenaRecommendation, AllowScoreFallback: true, Restarted: false);
		}
		string text = (expectDiscard ? "discard:" : "choose:") + string.Join(',', currentCardIds.OrderBy((string cardId) => cardId, StringComparer.OrdinalIgnoreCase));
		DateTimeOffset utcNow = DateTimeOffset.UtcNow;
		if (!string.Equals(text, _missingArenaRecommendationSignature, StringComparison.Ordinal))
		{
			_missingArenaRecommendationSignature = text;
			_missingArenaRecommendationSince = utcNow;
			_arenaRecommendationRestartAttempted = false;
			return new RecommendationReadResult(null, AllowScoreFallback: false, Restarted: false);
		}
		if (utcNow - _missingArenaRecommendationSince < TimeSpan.FromSeconds(10.0))
		{
			return new RecommendationReadResult(null, AllowScoreFallback: false, Restarted: false);
		}
		if (!_arenaRecommendationRestartAttempted)
		{
			NeteaseBoxArenaRecommendation neteaseBoxArenaRecommendation2 = await ConfirmFreshArenaRecommendationAsync(currentCardIds, expectDiscard, cancellationToken);
			if (neteaseBoxArenaRecommendation2 != null)
			{
				ResetArenaRecommendationRecovery();
				return new RecommendationReadResult(neteaseBoxArenaRecommendation2, AllowScoreFallback: true, Restarted: false);
			}
			_arenaRecommendationRestartAttempted = true;
			if (!expectDiscard)
			{
				SetBlockingStatus("竞技场选牌未读取到当前组推荐，正在重启盒子恢复推荐");
				if (await _arenaRecommendationSource.RestartAndReconnectAsync(_processId, "竞技场选牌连续未读取到当前组推荐", cancellationToken))
				{
					_missingArenaRecommendationSince = DateTimeOffset.UtcNow;
					return new RecommendationReadResult(null, AllowScoreFallback: false, Restarted: true);
				}
				LogMessage("竞技场盒子重启未完成，改读当前三张牌完整评分。");
				return new RecommendationReadResult(null, AllowScoreFallback: true, Restarted: false);
			}
			LogMessage("竞技场弃牌未读取到当前组明确推荐；保留当前 35 张编辑页和盒子进程，继续新鲜重扫，禁止通过重启回滚优化。");
			return new RecommendationReadResult(null, AllowScoreFallback: false, Restarted: false);
		}
		return new RecommendationReadResult(null, !expectDiscard, Restarted: false);
	}

	private async Task<NeteaseBoxArenaRecommendation?> ConfirmFreshArenaRecommendationAsync(IReadOnlyCollection<string> currentCardIds, bool expectDiscard, CancellationToken cancellationToken)
	{
		int maxAttempts = 1;
		SetBlockingStatus(expectDiscard ? "竞技场弃牌推荐 10 秒未更新，正在重扫盒子内存确认" : "竞技场选牌推荐 10 秒未更新，正在执行一次新鲜重扫");
		for (int attempt = 0; attempt < maxAttempts; attempt++)
		{
			try
			{
				using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
				timeout.CancelAfter(TimeSpan.FromSeconds(5.0));
				NeteaseBoxArenaRecommendation neteaseBoxArenaRecommendation = await _arenaRecommendationSource.RefreshAsync(currentCardIds, expectDiscard, timeout.Token);
				if (neteaseBoxArenaRecommendation != null)
				{
					return neteaseBoxArenaRecommendation;
				}
			}
			catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
			{
			}
			catch (Exception ex2) when (!(ex2 is OperationCanceledException) && !MemoryFailure.Is(ex2))
			{
				LogMessage($"竞技场盒子确认重扫失败（第 {attempt + 1}/{maxAttempts} 次）：{ex2.Message}");
			}
			if (attempt + 1 < maxAttempts)
			{
				await Task.Delay(500, cancellationToken);
			}
		}
		LogMessage("竞技场推荐确认重扫未读取到当前组的明确推荐。");
		return null;
	}

	private async Task<FirestoneArenaHeroRecommendation?> TryReadFirestoneHeroAsync(ArenaDraftNavigationState state, IReadOnlyList<ArenaDraftChoice> choices, CancellationToken cancellationToken)
	{
		if (state.IsRedrafting || choices.Count == 0 || choices.Any((ArenaDraftChoice c) => !c.CardId.StartsWith("HERO_", StringComparison.OrdinalIgnoreCase)))
		{
			_firestoneHeroChoiceSignature = "";
			_firestoneHeroRecommendation = null;
			return null;
		}
		ArenaVariant variant = (state.IsUnderground ? ArenaVariant.Underground : ArenaVariant.Normal);
		string text = $"{variant}:{state.DeckId}:{state.ChoiceSetId}:" + string.Join(',', choices.Select((ArenaDraftChoice c) => $"{c.Index}:{c.CardId}"));
		DateTimeOffset utcNow = DateTimeOffset.UtcNow;
		if (_firestoneHeroChoiceSignature == text && utcNow - _firestoneHeroReadAt < TimeSpan.FromSeconds(30.0))
		{
			return _firestoneHeroRecommendation;
		}
		_firestoneHeroChoiceSignature = text;
		_firestoneHeroReadAt = utcNow;
		_firestoneHeroRecommendation = null;
		try
		{
			FirestoneArenaClassStats firestoneArenaClassStats = await _firestoneClassStatsSource.GetLatestAsync(variant, cancellationToken);
			cancellationToken.ThrowIfCancellationRequested();
			FirestoneArenaHeroRecommendation firestoneArenaHeroRecommendation = (_firestoneHeroRecommendation = firestoneArenaClassStats.SelectHero(choices) ?? throw new InvalidDataException("当前候选英雄职业或胜率不完整"));
			ResetArenaRecommendationRecovery();
			LogMessage($"火石选英雄：模式={variant}，数据时间={firestoneArenaClassStats.LastUpdated:O}，" + string.Join("；", firestoneArenaHeroRecommendation.Candidates.Select((FirestoneArenaHeroCandidate c) => $"{c.Choice.CardId}/{c.Stats.PlayerClass}={c.Stats.WinRatePercent:0.00}%（{c.Stats.TotalGames}场）")) + "；优先选择 " + firestoneArenaHeroRecommendation.Selected.Choice.CardId);
			return firestoneArenaHeroRecommendation;
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			_firestoneHeroChoiceSignature = "";
			throw;
		}
		catch (Exception ex2) when (!MemoryFailure.Is(ex2))
		{
			LogMessage($"火石最新职业胜率获取失败：{ex2.Message}；选英雄回退{RecommendationLabel}推荐。");
			return null;
		}
	}

	private async Task<IReadOnlyDictionary<string, int>> TryReadScoresAsync(IReadOnlyCollection<string> currentCardIds, CancellationToken cancellationToken)
	{
		using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(TimeSpan.FromSeconds((_arenaScoreSource is NeteaseDirectArenaDraftSource) ? 10 : 3));
		try
		{
			return await _arenaScoreSource.ReadScoresAsync(currentCardIds, timeout.Token);
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			return new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
		}
		catch (Exception ex2) when (!(ex2 is OperationCanceledException) && !MemoryFailure.Is(ex2))
		{
			LogMessage("竞技场" + RecommendationLabel + "评分读取失败：" + ex2.Message);
			return new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
		}
	}

	private async Task<bool> EnsureArenaRecommendationSourceInitializedAsync(CancellationToken cancellationToken)
	{
		if (_arenaRecommendationSourceInitialized)
		{
			return true;
		}
		if (DateTimeOffset.UtcNow < _nextArenaRecommendationInitializationAt)
		{
			return false;
		}
		if (_processId <= 0)
		{
			LogMessage("竞技场盒子推荐初始化失败：缺少目标炉石进程 ID。");
			return false;
		}
		using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(TimeSpan.FromSeconds(5.0));
		try
		{
			await _arenaRecommendationSource.InitializeAsync(_processId, timeout.Token);
			_arenaRecommendationSourceInitialized = true;
			_nextArenaRecommendationInitializationAt = DateTimeOffset.MinValue;
			return true;
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			_nextArenaRecommendationInitializationAt = DateTimeOffset.UtcNow.AddSeconds(30.0);
			LogMessage("竞技场盒子推荐初始化超时，稍后重试。");
			return false;
		}
		catch (Exception ex2) when (!(ex2 is OperationCanceledException))
		{
			_nextArenaRecommendationInitializationAt = DateTimeOffset.UtcNow.AddSeconds(30.0);
			LogMessage("竞技场盒子推荐初始化失败：" + ex2.Message);
			return false;
		}
	}

	private void ResetRedraftTracking()
	{
		_activeDiscardRecommendation = Array.Empty<string>();
		_redraftRemovedCounts.Clear();
	}

	private void ResetArenaRecommendationRecovery()
	{
		_missingArenaRecommendationSignature = "";
		_missingArenaRecommendationSince = DateTimeOffset.MinValue;
		_arenaRecommendationRestartAttempted = false;
	}

	private async Task<ArenaNavigationState> ReadStateAsync(CancellationToken cancellationToken)
	{
		BridgeResponse bridgeResponse = await _client.SendAsync("arenaState", new
		{
			includeDiagnostics = false
		}, 8000, cancellationToken);
		if (!bridgeResponse.Ok)
		{
			LogMessage("竞技场状态读取失败：" + bridgeResponse.Error);
			return new ArenaNavigationState();
		}
		return ArenaNavigationState.FromBridge(bridgeResponse.Data);
	}

	private async Task<ArenaDraftNavigationState> ReadDraftStateAsync(CancellationToken cancellationToken)
	{
		try
		{
			BridgeResponse bridgeResponse = await _client.SendAsync("arenaDraftState", new { }, 8000, cancellationToken);
			if (!bridgeResponse.Ok)
			{
				LogMessage("竞技场选牌状态读取失败：" + bridgeResponse.Error);
				return new ArenaDraftNavigationState();
			}
			return ArenaDraftNavigationState.FromBridge(bridgeResponse.Data);
		}
		catch (Exception ex) when (!(ex is OperationCanceledException))
		{
			LogMessage("竞技场选牌状态读取失败：" + ex.Message);
			return new ArenaDraftNavigationState();
		}
	}

	private async Task<bool> TryDismissCommonPopupAsync(CancellationToken cancellationToken)
	{
		string[] array = new string[4] { "dismissNavigationPopup", "dismissInGameMessageModal", "dismissRewardPopup", "dismissRewardScrollPopup" };
		foreach (string text in array)
		{
			object arguments = (string.Equals(text, "dismissRewardPopup", StringComparison.Ordinal) ? ((object)new
			{
				includeEndOfGameXp = false
			}) : ((object)new { }));
			if (await TryCommandAsync(text, arguments, cancellationToken))
			{
				return true;
			}
		}
		return false;
	}

	private async Task<bool> TryCommandAsync(string command, object arguments, CancellationToken cancellationToken)
	{
		try
		{
			BridgeResponse bridgeResponse = await _client.SendAsync(command, arguments, 8000, cancellationToken);
			if (command == "arenaAdvanceRewards" && bridgeResponse.Ok && bridgeResponse.Data.TryGetProperty("stage", out var value))
			{
				string text = value.GetString() ?? "";
				if (text != _lastRewardAdvanceStage)
				{
					_lastRewardAdvanceStage = text;
					LogMessage("竞技场终极奖励阶段：" + text);
				}
			}
			bool num = bridgeResponse.Ok && IndicatesMutation(bridgeResponse.Data);
			if (num)
			{
				Interlocked.Increment(ref _postGameTransitionProgressSequence);
			}
			return num;
		}
		catch (Exception ex) when (!(ex is OperationCanceledException))
		{
			LogMessage("竞技场内部命令 " + command + " 失败：" + ex.Message);
			return false;
		}
	}

	private static bool IndicatesMutation(JsonElement data)
	{
		if (data.ValueKind != JsonValueKind.Object)
		{
			return false;
		}
		string[] array = new string[12]
		{
			"clicked", "opened", "switched", "dismissed", "invoked", "changed", "purchased", "picked", "advanced", "removed",
			"finished", "recovered"
		};
		foreach (string propertyName in array)
		{
			if (data.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.True)
			{
				return true;
			}
		}
		return false;
	}

	private void SetBlockingStatus(string status)
	{
		string? a = Volatile.Read(in _blockingStatus);
		Volatile.Write(ref _blockingStatus, status);
		if (!string.Equals(a, status, StringComparison.Ordinal))
		{
			LogMessage(status);
		}
	}

	private void SetMatchmakingActivityState(MatchmakingActivityState state)
	{
		Volatile.Write(ref _matchmakingActivityState, (int)state);
	}

	private void LogMessage(string message)
	{
		Log?.Invoke(message);
	}
}
