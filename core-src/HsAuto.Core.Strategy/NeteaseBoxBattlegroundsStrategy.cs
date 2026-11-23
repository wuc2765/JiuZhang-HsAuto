using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Automation;
using HsAuto.Core.Configuration;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public sealed class NeteaseBoxBattlegroundsStrategy : IBattlegroundsStrategy, IInitializableBattlegroundsStrategy, IExclusiveBattlegroundsStrategy, IDirectBattlegroundsStrategy, IDirectBattlegroundsStateRefreshAdvisor, ILatestStateBattlegroundsRefreshAdvisor, IBattlegroundsActionExecutionObserver, IBattlegroundsActionExecutionFailureObserver
{
	private sealed record PendingRearrangement(NeteaseBoxBattlegroundsRearrangeObservation Observation, string Key, IReadOnlyList<int> DesiredOrder, int ConsecutiveFailures = 0, DateTimeOffset RetryAfterUtc = default(DateTimeOffset));

	private sealed record PendingRecruitBoundaryFailure(string ExecutionKey, int RecruitTurn, DateTimeOffset FailedAt);

	private sealed record ObservedAction(int TurnNum, int OptionId, int ChoiceId, int Index, string ActionName, string Card, string Target)
	{
		public string ToDiagnosticString()
		{
			return $"turn={TurnNum}, option={OptionId}, choice={ChoiceId}, index={Index}, action={ActionName}, card={Card}, target={Target}";
		}
	}

	public const string StrategyName = "NeteaseBoxBattlegroundsMax10";

	public const string DisplayName = "超强AI";

	public const string AccountRecoveryStatusParameter = "hsauto.accountRecoveryStatus";

	private const int MaxRearrangementFailures = 3;

	private static readonly TimeSpan UnsupportedChoiceFallbackDelay = TimeSpan.FromSeconds(5.0);

	private static readonly TimeSpan ReconnectStartupGrace = TimeSpan.FromSeconds(45.0);

	private static readonly TimeSpan RearrangementFailureRetryDelay = TimeSpan.FromSeconds(1.0);

	private readonly INeteaseBoxBattlegroundsRecommendationSource _source;

	private readonly bool _allowFirstRecruitHeroMissRecovery;

	private readonly bool _directAi2AdapterMode;

	private readonly HashSet<string> _observedActions = new HashSet<string>(StringComparer.Ordinal);

	private readonly HashSet<string> _mappedActions = new HashSet<string>(StringComparer.Ordinal);

	private readonly HashSet<string> _executedActions = new HashSet<string>(StringComparer.Ordinal);

	private readonly Dictionary<string, ObservedAction> _actionObservations = new Dictionary<string, ObservedAction>(StringComparer.Ordinal);

	private readonly HashSet<string> _observedRearrangements = new HashSet<string>(StringComparer.Ordinal);

	private readonly HashSet<string> _completedRearrangements = new HashSet<string>(StringComparer.Ordinal);

	private readonly HashSet<string> _retiredRearrangements = new HashSet<string>(StringComparer.Ordinal);

	private readonly HashSet<string> _matchEntryActionBaseline = new HashSet<string>(StringComparer.Ordinal);

	private readonly HashSet<string> _matchEntryRearrangementBaseline = new HashSet<string>(StringComparer.Ordinal);

	private bool _initialized;

	private string? _lastWaitReason;

	private int _successfulActionCount;

	private int _matchSequence;

	private bool _lastWasHeroChoice;

	private bool _awaitingHeroChoice = true;

	private bool _heroChoiceConfirmed;

	private int _lastSeenTurn;

	private DateTimeOffset? _matchHeroChoiceEnteredAt;

	private DateTimeOffset? _missingBoxSignalSince;

	private string _unsupportedChoicePromptKey = "";

	private DateTimeOffset? _unsupportedChoicePromptSince;

	private string _lastFallbackChoicePromptKey = "";

	private DateTimeOffset _lastBoxRecoveryAt = DateTimeOffset.MinValue;

	private DateTimeOffset _lastBoxReconnectAt = DateTimeOffset.MinValue;

	private int _hearthstoneProcessId;

	private bool _captureMatchEntryBaseline;

	private PendingRearrangement? _pendingRearrangement;

	private PendingRecruitBoundaryFailure? _pendingRecruitBoundaryFailure;

	private int _trackedRecruitTurn;

	private DateTimeOffset _trackedRecruitTurnObservedAt;

	private bool _trackedRecruitSawBoxActivity;

	private bool _trackedRecruitExecutedAction;

	private bool _openingHeroRecoveryAttempted;

	private int _successfulBoxRecoveryCount;

	private DateTimeOffset? _lastSuccessfulActionAt;

	private string _lastSuccessfulActionName = "";

	private int _lastSuccessfulActionTurn;

	private string? _lastStateRefreshProbeFingerprint;

	private bool _recoveryMonitoringEnabled;

	private bool _recoveryMonitoringConfigurationInitialized;

	private string? _pendingDarkGiftChoiceMatchId;

	private int _pendingDarkGiftChoiceTurn;

	public string Name => "NeteaseBoxBattlegroundsMax10";

	public NeteaseBoxBattlegroundsMetrics Metrics => new NeteaseBoxBattlegroundsMetrics(_observedActions.Count, _executedActions.Count, _observedRearrangements.Count, _completedRearrangements.Count, _retiredRearrangements.Count);

	public IReadOnlyList<string> IncompleteActionDiagnostics => (from key in _observedActions
		where !_executedActions.Contains(key)
		select (!_actionObservations.TryGetValue(key, out ObservedAction value)) ? key : value.ToDiagnosticString()).OrderBy((string value) => value, StringComparer.Ordinal).ToArray();

	public IReadOnlyList<string> IncompleteRearrangementDiagnostics => _observedRearrangements.Where((string key) => !_completedRearrangements.Contains(key)).OrderBy((string value) => value, StringComparer.Ordinal).ToArray();

	public event Action<string>? Log;

	public NeteaseBoxBattlegroundsStrategy(bool enableDiagnostics = false, INeteaseBoxBattlegroundsRecommendationSource? source = null, bool allowFirstRecruitHeroMissRecovery = false, bool directAi2AdapterMode = false)
	{
		_source = source ?? new NeteaseBoxBattlegroundsRecommendationSource(enableDiagnostics);
		_allowFirstRecruitHeroMissRecovery = allowFirstRecruitHeroMissRecovery;
		_directAi2AdapterMode = directAi2AdapterMode;
	}

	internal void RetireUnexecutedActionsForDirectSnapshot(bool retireRearrangement = false)
	{
		if (retireRearrangement)
		{
			PendingRearrangement pendingRearrangement = _pendingRearrangement;
			if ((object)pendingRearrangement != null)
			{
				_retiredRearrangements.Add(pendingRearrangement.Key);
				_pendingRearrangement = null;
			}
		}
		int num = 0;
		string[] array = _observedActions.ToArray();
		foreach (string text in array)
		{
			if (!_executedActions.Contains(text))
			{
				_observedActions.Remove(text);
				_mappedActions.Remove(text);
				_actionObservations.Remove(text);
				num++;
			}
		}
		if ((object)_pendingRecruitBoundaryFailure != null && !_executedActions.Contains(_pendingRecruitBoundaryFailure.ExecutionKey))
		{
			_pendingRecruitBoundaryFailure = null;
		}
		if (num > 0)
		{
			Log?.Invoke($"超强AI2.0 直连源已发布新局面，撤回 {num} 条未执行旧快照指令。");
		}
	}

	public async Task InitializeAsync(BattlegroundsStrategyRuntimeContext context, CancellationToken cancellationToken)
	{
		_source.Log += ForwardLog;
		_hearthstoneProcessId = context.HearthstoneProcessId;
		await _source.InitializeAsync(context.HearthstoneProcessId, cancellationToken);
		_lastBoxReconnectAt = DateTimeOffset.UtcNow;
		_initialized = true;
		Log?.Invoke("超强AI 已就绪：只执行网易盒子战棋方案A（主 data）操作，忽略方案B，不回退内置酒馆策略。");
	}

	public async Task<DirectBattlegroundsStateRefreshProbe> ProbeStateRefreshAsync(BattlegroundsGameState pulseState, CancellationToken cancellationToken)
	{
		if (!_initialized)
		{
			return new DirectBattlegroundsStateRefreshProbe(RecommendationChanged: true, "not-initialized");
		}
		int expectedTurn = Math.Max(1, (pulseState.Turn + 1) / 2);
		NeteaseBoxBattlegroundsReadResult neteaseBoxBattlegroundsReadResult = await _source.ReadAsync(expectedTurn, cancellationToken);
		string text = $"{expectedTurn}\u001c{neteaseBoxBattlegroundsReadResult.Revision}";
		bool recommendationChanged = !string.Equals(_lastStateRefreshProbeFingerprint, text, StringComparison.Ordinal);
		_lastStateRefreshProbeFingerprint = text;
		return new DirectBattlegroundsStateRefreshProbe(recommendationChanged, text);
	}

	public async Task<IReadOnlyList<BotAction>> DecideAsync(BattlegroundsGameState state, BotSettings settings, CancellationToken cancellationToken)
	{
		if (!_initialized)
		{
			throw new InvalidOperationException("超强AI 尚未连接网易盒子。");
		}
		if (settings.EnableNeteaseBoxBattlegroundsAutoRecovery)
		{
			_recoveryMonitoringEnabled = true;
			_recoveryMonitoringConfigurationInitialized = true;
		}
		else if (!_recoveryMonitoringConfigurationInitialized || _recoveryMonitoringEnabled)
		{
			DisableRecoveryMonitoring();
			_recoveryMonitoringEnabled = false;
			_recoveryMonitoringConfigurationInitialized = true;
		}
		bool isHeroChoice = IsHeroChoiceState(state);
		if ((_lastSeenTurn > 1 && state.Turn <= 1) || state.Phase == BattlegroundsPhase.GameOver)
		{
			_awaitingHeroChoice = true;
			_matchHeroChoiceEnteredAt = null;
			_missingBoxSignalSince = null;
			_matchEntryActionBaseline.Clear();
			_matchEntryRearrangementBaseline.Clear();
			_captureMatchEntryBaseline = false;
			_pendingRearrangement = null;
			_pendingRecruitBoundaryFailure = null;
			_pendingDarkGiftChoiceMatchId = null;
			_pendingDarkGiftChoiceTurn = 0;
			if (_directAi2AdapterMode)
			{
				_lastSuccessfulActionAt = null;
				_lastSuccessfulActionName = "";
				_lastSuccessfulActionTurn = 0;
			}
			_openingHeroRecoveryAttempted = false;
			ResetRecruitTurnActivity();
			ResetUnsupportedChoiceTracking();
		}
		_lastSeenTurn = state.Turn;
		if (isHeroChoice && !_lastWasHeroChoice)
		{
			_matchSequence++;
			_awaitingHeroChoice = false;
			_heroChoiceConfirmed = false;
			_matchHeroChoiceEnteredAt = DateTimeOffset.UtcNow;
			_missingBoxSignalSince = null;
			_matchEntryActionBaseline.Clear();
			_matchEntryRearrangementBaseline.Clear();
			_captureMatchEntryBaseline = true;
			_openingHeroRecoveryAttempted = false;
			ResetRecruitTurnActivity();
			Log?.Invoke($"超强AI 已进入第 {_matchSequence} 局英雄选择，只执行盒子 choice 建议。");
		}
		if (_awaitingHeroChoice && !isHeroChoice && state.Phase == BattlegroundsPhase.Discover && state.DiscoverOptions.Count > 0)
		{
			_matchSequence++;
			_awaitingHeroChoice = false;
			_heroChoiceConfirmed = true;
			_matchHeroChoiceEnteredAt = null;
			Log?.Invoke($"超强AI 重连后确认英雄已选择，进入第 {_matchSequence} 局普通发现，继续执行盒子方案A。");
		}
		if (_awaitingHeroChoice && !isHeroChoice && state.Phase == BattlegroundsPhase.Recruit && (state.Turn > 1 || (_allowFirstRecruitHeroMissRecovery && state.Shop.Count > 0 && state.Gold > 0)) && (state.Board.Count > 0 || state.Hand.Count > 0 || state.Shop.Count > 0))
		{
			_matchSequence++;
			_awaitingHeroChoice = false;
			_heroChoiceConfirmed = true;
			_matchHeroChoiceEnteredAt = null;
			Log?.Invoke($"超强AI 重连后确认当前为第 {_matchSequence} 局招募，继续执行盒子方案A。");
		}
		if (!_awaitingHeroChoice && !_heroChoiceConfirmed && _matchHeroChoiceEnteredAt.HasValue && !isHeroChoice && state.Phase == BattlegroundsPhase.Recruit && state.Shop.Count > 0)
		{
			_heroChoiceConfirmed = true;
			Log?.Invoke("超强AI 已确认英雄页超时关闭且商店就绪，继续执行盒子招募操作。");
		}
		_lastWasHeroChoice = isHeroChoice;
		if (state.Phase == BattlegroundsPhase.Combat)
		{
			ExcuseFinalRecruitBoundaryFailure(state);
			return new _003C_003Ez__ReadOnlySingleElementList<BotAction>(WaitOnce("超强AI 战斗阶段仅等待战斗结束，不执行盒子操作"));
		}
		BattlegroundsPhase phase = state.Phase;
		if (phase != BattlegroundsPhase.Recruit && phase != BattlegroundsPhase.Discover)
		{
			return new _003C_003Ez__ReadOnlySingleElementList<BotAction>(Wait($"等待招募阶段；当前 {state.Phase}"));
		}
		if (_awaitingHeroChoice && !isHeroChoice)
		{
			return new _003C_003Ez__ReadOnlySingleElementList<BotAction>(WaitOnce("超强AI 等待本局英雄选择，忽略盒子跨局缓存操作"));
		}
		if (!isHeroChoice && _matchHeroChoiceEnteredAt.HasValue && !_heroChoiceConfirmed)
		{
			return new _003C_003Ez__ReadOnlySingleElementList<BotAction>(WaitOnce("超强AI 等待英雄选择确认，未确认前不执行本局招募操作"));
		}
		if (!isHeroChoice && state.Phase == BattlegroundsPhase.Recruit && state.Board.Count > 7)
		{
			return new _003C_003Ez__ReadOnlySingleElementList<BotAction>(WaitOnce($"超强AI 等待场面动画稳定：当前检测到 {state.Board.Count} 个过渡实体"));
		}
		if (!isHeroChoice && state.Phase == BattlegroundsPhase.Recruit && TryBuildPendingRearrangeAction(state, out BotAction action))
		{
			_lastWaitReason = null;
			return new _003C_003Ez__ReadOnlySingleElementList<BotAction>(action);
		}
		int expectedTurn = Math.Max(1, (state.Turn + 1) / 2);
		NeteaseBoxBattlegroundsReadResult neteaseBoxBattlegroundsReadResult = ((!(_captureMatchEntryBaseline & isHeroChoice)) ? (await _source.ReadAsync(expectedTurn, cancellationToken)) : (await _source.ReadAllAsync(cancellationToken)));
		NeteaseBoxBattlegroundsReadResult neteaseBoxBattlegroundsReadResult2 = neteaseBoxBattlegroundsReadResult;
		if ((_captureMatchEntryBaseline & isHeroChoice) && neteaseBoxBattlegroundsReadResult2.Actions.Any((NeteaseBoxRecommendationObservation item) => IsCurrentOpeningHeroChoice(item.Payload, state)))
		{
			foreach (NeteaseBoxRecommendationObservation item in neteaseBoxBattlegroundsReadResult2.Actions.Where((NeteaseBoxRecommendationObservation item) => !IsCurrentOpeningHeroChoice(item.Payload, state)))
			{
				_matchEntryActionBaseline.Add(BuildPayloadFingerprint(item.Payload));
			}
			foreach (NeteaseBoxBattlegroundsRearrangeObservation rearrangement in neteaseBoxBattlegroundsReadResult2.Rearrangements)
			{
				_matchEntryRearrangementBaseline.Add(BuildRearrangementFingerprint(rearrangement));
			}
			_captureMatchEntryBaseline = false;
			Log?.Invoke($"超强AI 已隔离入场前盒子缓存：操作 {_matchEntryActionBaseline.Count}，站位 {_matchEntryRearrangementBaseline.Count}。");
		}
		NeteaseBoxRecommendationObservation[] array = neteaseBoxBattlegroundsReadResult2.Actions.Where((NeteaseBoxRecommendationObservation item) => !_matchEntryActionBaseline.Contains(BuildPayloadFingerprint(item.Payload))).ToArray();
		NeteaseBoxRecommendationObservation[] array2 = array.Where((NeteaseBoxRecommendationObservation item) =>
		{
			bool flag4 = item.Payload.TurnNum == expectedTurn;
			if (flag4)
			{
				int status = item.Payload.Status;
				bool flag5 = ((status == 0 || status == 2) ? true : false);
				flag4 = flag5;
			}
			return flag4 && (!_matchHeroChoiceEnteredAt.HasValue || item.CapturedAt >= _matchHeroChoiceEnteredAt.Value - TimeSpan.FromSeconds(1.0));
		}).ToArray();
		NeteaseBoxRecommendationObservation[] array3 = array2.Where((NeteaseBoxRecommendationObservation item) => item.Payload.Data.Any((NeteaseBoxRecommendedAction neteaseBoxRecommendedAction2) => !string.IsNullOrWhiteSpace(neteaseBoxRecommendedAction2.ActionName))).ToArray();
		bool hasEndTurnSignal = array3.Any((NeteaseBoxRecommendationObservation item) => item.Payload.Data.Any((NeteaseBoxRecommendedAction neteaseBoxRecommendedAction2) => IsIgnoredAction(neteaseBoxRecommendedAction2.ActionName)));
		NeteaseBoxRecommendationObservation recommendation = SelectRecommendation(array, state, isHeroChoice, _matchHeroChoiceEnteredAt);
		bool hasCurrentPhaseBoxSignal = ((state.DiscoverOptions.Count <= 0) ? (array3.Length != 0) : (recommendation?.Payload.Data.Any((NeteaseBoxRecommendedAction action5) => IsChoiceForCurrentPrompt(state, action5)) ?? false));
		NeteaseBoxBattlegroundsRearrangeObservation[] array4 = neteaseBoxBattlegroundsReadResult2.Rearrangements.Where((NeteaseBoxBattlegroundsRearrangeObservation item) => !_matchEntryRearrangementBaseline.Contains(BuildRearrangementFingerprint(item))).ToArray();
		NeteaseBoxBattlegroundsRearrangeObservation[] currentMatchRearrangements = (_matchHeroChoiceEnteredAt.HasValue ? array4.Where((NeteaseBoxBattlegroundsRearrangeObservation item) => item.CapturedAt >= _matchHeroChoiceEnteredAt.Value - TimeSpan.FromSeconds(1.0)).ToArray() : array4);
		bool flag = array2.Length != 0 || currentMatchRearrangements.Any((NeteaseBoxBattlegroundsRearrangeObservation item) => item.TurnNum == expectedTurn);
		RetireSupersededActionObservations(expectedTurn, state.DiscoverOptions.Count > 0, array3);
		RetireInvalidatedPendingRearrangement(state, expectedTurn, array3, currentMatchRearrangements);
		if (!isHeroChoice && state.Phase == BattlegroundsPhase.Recruit && ((state.Shop.Count > 0) | flag))
		{
			BotAction botAction = await TrackRecruitTurnActivityAndRecoverAsync(state, expectedTurn, flag, settings, cancellationToken);
			if ((object)botAction != null)
			{
				return new _003C_003Ez__ReadOnlySingleElementList<BotAction>(botAction);
			}
		}
		if ((settings.EnableNeteaseBoxBattlegroundsAutoRecovery & isHeroChoice) && !hasCurrentPhaseBoxSignal)
		{
			BotAction botAction2 = await TryRecoverMissingBoxSignalAsync(state, expectedTurn, settings, cancellationToken);
			if ((object)botAction2 != null)
			{
				return new _003C_003Ez__ReadOnlySingleElementList<BotAction>(botAction2);
			}
		}
		else
		{
			_missingBoxSignalSince = null;
		}
		if ((state.DiscoverOptions.Count == 0) | isHeroChoice | hasCurrentPhaseBoxSignal)
		{
			ResetUnsupportedChoiceTracking();
		}
		else
		{
			recommendation = null;
			if (TryBuildUnsupportedChoiceFallback(state, expectedTurn, out BotAction action2))
			{
				_lastWaitReason = null;
				return new _003C_003Ez__ReadOnlySingleElementList<BotAction>(action2);
			}
		}
		string waitReason = "";
		bool flag2 = false;
		if ((object)recommendation != null)
		{
			for (int num = 0; num < recommendation.Payload.Data.Count; num++)
			{
				NeteaseBoxRecommendedAction neteaseBoxRecommendedAction = recommendation.Payload.Data[num];
				string text = neteaseBoxRecommendedAction.ActionName.Trim().ToLowerInvariant();
				if (string.IsNullOrWhiteSpace(text))
				{
					continue;
				}
				bool flag3;
				switch (text)
				{
				case "end_turn":
				case "pass":
					flag3 = true;
					break;
				default:
					flag3 = false;
					break;
				case "replace":
					continue;
				}
				if (flag3)
				{
					break;
				}
				if (text == "choice" && state.DiscoverOptions.Count > 0 && !IsChoiceForCurrentPrompt(state, neteaseBoxRecommendedAction))
				{
					continue;
				}
				string matchKey = BuildMatchKey(state.MatchId, _matchSequence);
				string text2 = (_directAi2AdapterMode ? BuildExecutionKey(matchKey, state, recommendation.Payload, num, neteaseBoxRecommendedAction) : BuildLegacyExecutionKey(matchKey, recommendation.Payload, num, neteaseBoxRecommendedAction));
				if (_observedActions.Add(text2))
				{
					_actionObservations[text2] = new ObservedAction(recommendation.Payload.TurnNum, recommendation.Payload.OptionId, recommendation.Payload.ChoiceId, num, neteaseBoxRecommendedAction.ActionName, SafeRawText(neteaseBoxRecommendedAction.Card), SafeRawText(neteaseBoxRecommendedAction.Target));
					Log?.Invoke($"超强AI 收到盒子操作：盒子回合 {expectedTurn}，option={recommendation.Payload.OptionId}，choice={recommendation.Payload.ChoiceId}，步骤 {num + 1}/{recommendation.Payload.Data.Count}，{neteaseBoxRecommendedAction.ActionName}。");
					if (_lastSuccessfulActionAt.HasValue && (!_directAi2AdapterMode || _lastSuccessfulActionTurn == expectedTurn))
					{
						TimeSpan timeSpan = DateTimeOffset.UtcNow - _lastSuccessfulActionAt.Value;
						Log?.Invoke($"超强AI 下一指令等待 {timeSpan.TotalMilliseconds:0}ms：{_lastSuccessfulActionName} -> {neteaseBoxRecommendedAction.ActionName}。");
						_lastSuccessfulActionAt = null;
						_lastSuccessfulActionName = "";
					}
					else if (_directAi2AdapterMode && _lastSuccessfulActionAt.HasValue)
					{
						_lastSuccessfulActionAt = null;
						_lastSuccessfulActionName = "";
						_lastSuccessfulActionTurn = 0;
					}
				}
				if (_executedActions.Contains(text2))
				{
					continue;
				}
				if (TryMapAction(state, recommendation.Payload, recommendation.CapturedAt, _directAi2AdapterMode, neteaseBoxRecommendedAction, num, text2, out BotAction action3, out string error))
				{
					_lastWaitReason = null;
					if (_mappedActions.Add(text2))
					{
						Log?.Invoke($"超强AI 操作已映射：{neteaseBoxRecommendedAction.ActionName} -> {action3.Type}。");
					}
					return new _003C_003Ez__ReadOnlySingleElementList<BotAction>(action3);
				}
				return new _003C_003Ez__ReadOnlySingleElementList<BotAction>(WaitOnce($"超强AI 等待操作对象就绪：回合 {expectedTurn}，{neteaseBoxRecommendedAction.ActionName}，{error}"));
			}
			flag2 = true;
		}
		if ((hasEndTurnSignal | flag2) && state.DiscoverOptions.Count == 0 && TryBuildRearrangeAction(state, expectedTurn, currentMatchRearrangements, out BotAction action4, out waitReason))
		{
			_lastWaitReason = null;
			return new _003C_003Ez__ReadOnlySingleElementList<BotAction>(action4);
		}
		string reason;
		if (state.DiscoverOptions.Count > 0)
		{
			reason = $"超强AI 等待盒子选择：盒子回合 {expectedTurn}，候选 {state.DiscoverOptions.Count} 个";
		}
		else
		{
			reason = ((!string.IsNullOrWhiteSpace(waitReason)) ? waitReason : $"超强AI 等待盒子操作：盒子回合 {expectedTurn}");
		}
		return new _003C_003Ez__ReadOnlySingleElementList<BotAction>(WaitOnce(reason));
	}

	private bool TryBuildUnsupportedChoiceFallback(BattlegroundsGameState state, int expectedTurn, out BotAction action)
	{
		string text = BuildChoicePromptKey(state, expectedTurn);
		DateTimeOffset utcNow = DateTimeOffset.UtcNow;
		if (!string.Equals(_unsupportedChoicePromptKey, text, StringComparison.Ordinal))
		{
			_unsupportedChoicePromptKey = text;
			_unsupportedChoicePromptSince = utcNow;
			_lastFallbackChoicePromptKey = "";
			action = Wait("等待盒子处理新出现的选择界面");
			return false;
		}
		if (!_unsupportedChoicePromptSince.HasValue || utcNow - _unsupportedChoicePromptSince.Value < UnsupportedChoiceFallbackDelay)
		{
			action = Wait("等待盒子处理当前选择界面");
			return false;
		}
		var anon = (from item in state.DiscoverOptions.Select((BattlegroundsEntity entity2, int index) => new
			{
				Entity = entity2,
				Index = index,
				Score = ScoreUnsupportedChoice(entity2)
			})
			orderby item.Score descending, item.Index
			select item).First();
		Dictionary<string, string> parameters = new Dictionary<string, string>(anon.Entity.Tags, StringComparer.OrdinalIgnoreCase)
		{
			["max1.actionName"] = "choice_fallback",
			["max1.choiceFallback"] = "true",
			["max1.turnNum"] = expectedTurn.ToString(CultureInfo.InvariantCulture),
			["unity.choiceIndex"] = anon.Index.ToString(CultureInfo.InvariantCulture)
		};
		BattlegroundsEntity entity = anon.Entity;
		string reason = "超强AI 盒子未输出当前必选提示，保活选择 " + DescribeEntity(anon.Entity);
		int? optionIndex = anon.Index;
		action = Build(BotActionType.ChooseDiscover, entity, null, reason, parameters, null, optionIndex);
		if (!string.Equals(_lastFallbackChoicePromptKey, text, StringComparison.Ordinal))
		{
			_lastFallbackChoicePromptKey = text;
			Log?.Invoke($"超强AI 盒子连续 {UnsupportedChoiceFallbackDelay.TotalSeconds:0} 秒未输出当前必选提示；按独立实体选择第 {anon.Index + 1} 项 {DescribeEntity(anon.Entity)} (entity={anon.Entity.EntityId}, cardId={anon.Entity.CardId})。");
		}
		return true;
	}

	private void ResetUnsupportedChoiceTracking()
	{
		_unsupportedChoicePromptKey = "";
		_unsupportedChoicePromptSince = null;
		_lastFallbackChoicePromptKey = "";
	}

	private static string BuildChoicePromptKey(BattlegroundsGameState state, int expectedTurn)
	{
		return $"{state.MatchId}|{expectedTurn}|" + string.Join(',', state.DiscoverOptions.Select((BattlegroundsEntity entity, int index) => $"{index}:{entity.EntityId}:{entity.CardId}"));
	}

	private static int ScoreUnsupportedChoice(BattlegroundsEntity entity)
	{
		int num = entity.MinionTypes.Count * 4;
		int num2 = (entity.IsGolden ? 35 : 0);
		int num3 = (entity.IsSpell ? 12 : 0);
		return entity.TavernTier * 100 + entity.Attack * 3 + entity.Health * 2 + num2 + num3 + num;
	}

	private static string DescribeEntity(BattlegroundsEntity entity)
	{
		if (!string.IsNullOrWhiteSpace(entity.Name))
		{
			return entity.Name;
		}
		return entity.EntityId;
	}

	private async Task<BotAction?> TryRecoverMissingBoxSignalAsync(BattlegroundsGameState state, int expectedTurn, BotSettings settings, CancellationToken cancellationToken)
	{
		if (!settings.EnableNeteaseBoxBattlegroundsAutoRecovery)
		{
			return null;
		}
		DateTimeOffset utcNow = DateTimeOffset.UtcNow;
		TimeSpan timeSpan = TimeSpan.FromSeconds(BotSettingsPolicy.NormalizeNeteaseBoxStallTimeoutSeconds(settings.NeteaseBoxBattlegroundsStallTimeoutSeconds));
		if (!_missingBoxSignalSince.HasValue)
		{
			_missingBoxSignalSince = utcNow;
			return null;
		}
		if (_openingHeroRecoveryAttempted || utcNow - _missingBoxSignalSince.Value < timeSpan)
		{
			return null;
		}
		TimeSpan timeSpan2 = TimeSpan.FromSeconds(BotSettingsPolicy.NormalizeNeteaseBoxRecoveryCooldownSeconds(settings.NeteaseBoxBattlegroundsRecoveryCooldownSeconds));
		if (utcNow - _lastBoxRecoveryAt < timeSpan2)
		{
			TimeSpan timeSpan3 = timeSpan2 - (utcNow - _lastBoxRecoveryAt);
			return WaitOnce($"超强AI 两次盒子重启冷却中，至少再等待 {Math.Ceiling(timeSpan3.TotalSeconds):0} 秒");
		}
		_openingHeroRecoveryAttempted = true;
		_lastBoxRecoveryAt = utcNow;
		string reason = $"{state.Phase} 阶段连续 {timeSpan.TotalSeconds:0} 秒未收到盒子回合 {expectedTurn} 的有效推荐";
		bool flag = await _source.RestartAndReconnectAsync(_hearthstoneProcessId, reason, cancellationToken);
		_missingBoxSignalSince = DateTimeOffset.UtcNow;
		if (flag)
		{
			_successfulBoxRecoveryCount++;
			_lastBoxReconnectAt = _missingBoxSignalSince.Value;
		}
		return flag ? WaitOnce($"超强AI 已完成第 {_successfulBoxRecoveryCount} 次盒子恢复，" + "正在等待当前对局重新给出推荐；后续仍只重启盒子") : WaitOnce("超强AI 盒子自动恢复未完成，保持等待且不执行内置策略");
	}

	private async Task<BotAction?> TrackRecruitTurnActivityAndRecoverAsync(BattlegroundsGameState state, int expectedTurn, bool hasCurrentTurnBoxActivity, BotSettings settings, CancellationToken cancellationToken)
	{
		if (!settings.EnableNeteaseBoxBattlegroundsAutoRecovery)
		{
			return null;
		}
		DateTimeOffset utcNow = DateTimeOffset.UtcNow;
		TimeSpan timeSpan = TimeSpan.FromSeconds(BotSettingsPolicy.NormalizeNeteaseBoxStallTimeoutSeconds(settings.NeteaseBoxBattlegroundsStallTimeoutSeconds));
		if (_trackedRecruitTurn <= 0 || expectedTurn < _trackedRecruitTurn)
		{
			StartTrackingRecruitTurn(expectedTurn, hasCurrentTurnBoxActivity, utcNow);
		}
		else if (expectedTurn > _trackedRecruitTurn)
		{
			StartTrackingRecruitTurn(expectedTurn, hasCurrentTurnBoxActivity, utcNow);
		}
		else if (hasCurrentTurnBoxActivity)
		{
			_trackedRecruitSawBoxActivity = true;
		}
		if (hasCurrentTurnBoxActivity)
		{
			return null;
		}
		TimeSpan timeSpan2 = TimeSpan.FromSeconds(BotSettingsPolicy.NormalizeNeteaseBoxRecoveryCooldownSeconds(settings.NeteaseBoxBattlegroundsRecoveryCooldownSeconds));
		if (_trackedRecruitSawBoxActivity || _trackedRecruitExecutedAction || utcNow - _trackedRecruitTurnObservedAt < timeSpan || utcNow - _lastBoxReconnectAt < ReconnectStartupGrace || utcNow - _lastBoxRecoveryAt < timeSpan2)
		{
			return null;
		}
		_lastBoxRecoveryAt = utcNow;
		string reason = $"招募阶段盒子回合 {expectedTurn} 开始 {timeSpan.TotalSeconds:0} 秒后仍无推荐活动且无成功操作";
		bool flag = await _source.RestartAndReconnectAsync(_hearthstoneProcessId, reason, cancellationToken);
		if (flag)
		{
			_successfulBoxRecoveryCount++;
			_lastBoxReconnectAt = DateTimeOffset.UtcNow;
			_matchEntryActionBaseline.Clear();
			_matchEntryRearrangementBaseline.Clear();
			_captureMatchEntryBaseline = false;
			StartTrackingRecruitTurn(expectedTurn, hasCurrentTurnBoxActivity: false, _lastBoxReconnectAt);
		}
		return flag ? WaitOnce($"超强AI 已完成第 {_successfulBoxRecoveryCount} 次盒子恢复，正在等待盒子回合 {expectedTurn} 的新推荐；后续仍只重启盒子") : WaitOnce("超强AI 盒子推荐引擎恢复未完成，保持等待且不执行内置策略");
	}

	private void DisableRecoveryMonitoring()
	{
		_missingBoxSignalSince = null;
		_lastBoxRecoveryAt = DateTimeOffset.MinValue;
		_lastBoxReconnectAt = DateTimeOffset.UtcNow;
		_trackedRecruitTurn = 0;
		_trackedRecruitTurnObservedAt = default;
		_trackedRecruitSawBoxActivity = false;
		_trackedRecruitExecutedAction = false;
		_openingHeroRecoveryAttempted = false;
		_successfulBoxRecoveryCount = 0;
	}

	private void StartTrackingRecruitTurn(int expectedTurn, bool hasCurrentTurnBoxActivity, DateTimeOffset observedAt)
	{
		_trackedRecruitTurn = expectedTurn;
		_trackedRecruitTurnObservedAt = observedAt;
		_trackedRecruitSawBoxActivity = hasCurrentTurnBoxActivity;
		_trackedRecruitExecutedAction = false;
	}

	private void ResetRecruitTurnActivity()
	{
		_trackedRecruitTurn = 0;
		_trackedRecruitTurnObservedAt = DateTimeOffset.MinValue;
		_trackedRecruitSawBoxActivity = false;
		_trackedRecruitExecutedAction = false;
	}

	public void OnActionExecutionSucceeded(BattlegroundsGameState state, BotAction action)
	{
		int num = Math.Max(1, (state.Turn + 1) / 2);
		bool flag = action.Type == BotActionType.ChooseDiscover && string.Equals(action.Parameters.GetValueOrDefault("max1.actionName"), "choice", StringComparison.OrdinalIgnoreCase);
		if (((_directAi2AdapterMode && _awaitingHeroChoice) & flag) && state.Phase == BattlegroundsPhase.Discover && state.Turn <= 1)
		{
			_matchSequence++;
			_awaitingHeroChoice = false;
			_heroChoiceConfirmed = true;
			_matchHeroChoiceEnteredAt = DateTimeOffset.UtcNow;
			_captureMatchEntryBaseline = true;
			_lastWasHeroChoice = true;
			_lastSeenTurn = state.Turn;
			Log?.Invoke($"超强AI 已同步第 {_matchSequence} 局外部确认的英雄选择，解除招募操作闸门。");
		}
		if (action.Type == BotActionType.BuyDarkGift && action.Parameters.ContainsKey("max1.actionName"))
		{
			_pendingDarkGiftChoiceMatchId = state.MatchId;
			_pendingDarkGiftChoiceTurn = num;
			Log?.Invoke($"SUPER_AI_DARK_GIFT_OPENED matchId={state.MatchId} boxTurn={num} source=box-recommendation");
		}
		if (flag && string.Equals(_pendingDarkGiftChoiceMatchId, state.MatchId, StringComparison.Ordinal))
		{
			Log?.Invoke($"SUPER_AI_DARK_GIFT_ACCEPTED matchId={state.MatchId} boxTurn={_pendingDarkGiftChoiceTurn} choiceEntityId={action.SourceEntityId}");
			_pendingDarkGiftChoiceMatchId = null;
			_pendingDarkGiftChoiceTurn = 0;
		}
		if (string.Equals(action.Parameters.GetValueOrDefault("max1.actionName"), "activate", StringComparison.OrdinalIgnoreCase))
		{
			BattlegroundsEntity battlegroundsEntity = state.Board.FirstOrDefault((BattlegroundsEntity card) => string.Equals(card.EntityId, action.SourceEntityId, StringComparison.Ordinal));
			Log?.Invoke($"SUPER_AI_ACTIVATE_ACCEPTED matchId={state.MatchId} boxTurn={num} entityId={action.SourceEntityId} cardId={battlegroundsEntity?.CardId ?? action.Parameters.GetValueOrDefault("max1.sourceCardId", "")} targetEntityId={action.TargetEntityId}");
		}
		_lastSuccessfulActionAt = DateTimeOffset.UtcNow;
		_lastSuccessfulActionName = action.Parameters.GetValueOrDefault("max1.actionName", action.Type.ToString());
		_lastSuccessfulActionTurn = num;
		_source.RequestAcceleratedScan();
		if (state.Phase == BattlegroundsPhase.Recruit && int.TryParse(action.Parameters.GetValueOrDefault("max1.turnNum"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) && result == _trackedRecruitTurn)
		{
			_trackedRecruitExecutedAction = true;
		}
		if (action.Parameters.TryGetValue("max1.executionKey", out string value) && string.Equals(_pendingRecruitBoundaryFailure?.ExecutionKey, value, StringComparison.Ordinal))
		{
			_pendingRecruitBoundaryFailure = null;
		}
		if (flag && _matchHeroChoiceEnteredAt.HasValue && !_heroChoiceConfirmed)
		{
			_heroChoiceConfirmed = true;
			Log?.Invoke("超强AI 英雄选择已确认，解除本局招募操作闸门。");
		}
		if (action.Parameters.TryGetValue("max1.executionKey", out string value2) && !string.IsNullOrWhiteSpace(value2) && _executedActions.Add(value2))
		{
			_successfulActionCount++;
			Log?.Invoke($"超强AI 操作执行成功 #{_successfulActionCount}：{action.Parameters.GetValueOrDefault("max1.actionName", action.Type.ToString())} -> {action.Type}。");
		}
		if (action.Type != BotActionType.ReorderBoard)
		{
			return;
		}
		string valueOrDefault = action.Parameters.GetValueOrDefault("max1.rearrangementKey");
		PendingRearrangement pendingRearrangement = _pendingRearrangement;
		if ((object)pendingRearrangement != null && string.Equals(pendingRearrangement.Key, valueOrDefault, StringComparison.Ordinal))
		{
			_pendingRearrangement = pendingRearrangement with
			{
				ConsecutiveFailures = 0,
				RetryAfterUtc = DateTimeOffset.MinValue
			};
		}
		IReadOnlyList<int> readOnlyList = ParseEntityOrder(action.Parameters.GetValueOrDefault("max1.desiredOrder"));
		IReadOnlyList<int> first = ParseEntityOrder(action.Parameters.GetValueOrDefault("max1.expectedOrderAfterStep"));
		if (!string.IsNullOrWhiteSpace(valueOrDefault) && readOnlyList.Count > 0 && first.SequenceEqual(readOnlyList))
		{
			_completedRearrangements.Add(valueOrDefault);
			if (string.Equals(_pendingRearrangement?.Key, valueOrDefault, StringComparison.Ordinal))
			{
				_pendingRearrangement = null;
			}
			Log?.Invoke("超强AI 站位已完整确认：顺序 [" + string.Join(',', readOnlyList) + "]。");
		}
		else
		{
			Log?.Invoke($"超强AI 站位步骤已确认：{action.SourceEntityId} -> 第 {action.BoardPosition} 位，" + "继续核对盒子完整顺序。");
		}
	}

	public void OnActionExecutionFailed(BattlegroundsGameState state, BotAction action, string reason)
	{
		if (action.Type == BotActionType.ReorderBoard && action.Parameters.TryGetValue("max1.rearrangementKey", out string value) && !string.IsNullOrWhiteSpace(value))
		{
			PendingRearrangement pendingRearrangement = _pendingRearrangement;
			if ((object)pendingRearrangement != null && string.Equals(pendingRearrangement.Key, value, StringComparison.Ordinal))
			{
				int num = pendingRearrangement.ConsecutiveFailures + 1;
				if (num >= 3)
				{
					_retiredRearrangements.Add(value);
					_pendingRearrangement = null;
					Log?.Invoke($"超强AI 盒子站位连续 {num} 次未被客户端接受，已退役本条站位并继续处理后续操作：{reason}");
				}
				else
				{
					DateTimeOffset retryAfterUtc = DateTimeOffset.UtcNow + TimeSpan.FromTicks(RearrangementFailureRetryDelay.Ticks * num);
					_pendingRearrangement = pendingRearrangement with
					{
						ConsecutiveFailures = num,
						RetryAfterUtc = retryAfterUtc
					};
					Log?.Invoke($"超强AI 盒子站位第 {num} 次未被客户端接受，将在 {num} 秒后有界重试：{reason}");
				}
				return;
			}
		}
		if (state.Phase == BattlegroundsPhase.Recruit && reason.Contains("GameState.GetOptionsPacket().List was not available", StringComparison.OrdinalIgnoreCase) && action.Parameters.TryGetValue("max1.executionKey", out string value2) && !string.IsNullOrWhiteSpace(value2))
		{
			_pendingRecruitBoundaryFailure = new PendingRecruitBoundaryFailure(value2, state.Turn, DateTimeOffset.UtcNow);
		}
	}

	private void ExcuseFinalRecruitBoundaryFailure(BattlegroundsGameState state)
	{
		PendingRecruitBoundaryFailure pendingRecruitBoundaryFailure = _pendingRecruitBoundaryFailure;
		_pendingRecruitBoundaryFailure = null;
		if ((object)pendingRecruitBoundaryFailure != null && state.Turn >= pendingRecruitBoundaryFailure.RecruitTurn && !(DateTimeOffset.UtcNow - pendingRecruitBoundaryFailure.FailedAt > TimeSpan.FromSeconds(3.0)) && !_executedActions.Contains(pendingRecruitBoundaryFailure.ExecutionKey) && _observedActions.Remove(pendingRecruitBoundaryFailure.ExecutionKey))
		{
			_mappedActions.Remove(pendingRecruitBoundaryFailure.ExecutionKey);
			_actionObservations.Remove(pendingRecruitBoundaryFailure.ExecutionKey);
			Log?.Invoke("超强AI 已确认该操作发生在招募倒计时切战斗边界：炉石先清除原始 option，按验收规则不计为漏执行。");
		}
	}

	private bool TryBuildPendingRearrangeAction(BattlegroundsGameState state, out BotAction action)
	{
		action = Wait("没有待补站位操作");
		PendingRearrangement pending = _pendingRearrangement;
		if ((object)pending == null)
		{
			return false;
		}
		if (pending.RetryAfterUtc > DateTimeOffset.UtcNow)
		{
			return false;
		}
		int[] array = state.Board.Select((BattlegroundsEntity entity) => ParseEntityId(entity.EntityId)).ToArray();
		if (!pending.DesiredOrder.All(((IEnumerable<int>)array).Contains))
		{
			return false;
		}
		int[] array2 = pending.DesiredOrder.Concat(array.Where((int entityId) => !pending.DesiredOrder.Contains(entityId))).ToArray();
		_pendingRearrangement = pending with
		{
			DesiredOrder = array2
		};
		if (Enumerable.SequenceEqual(array, array2))
		{
			_completedRearrangements.Add(pending.Key);
			_pendingRearrangement = null;
			Log?.Invoke($"超强AI 已在招募阶段补确认盒子回合 {pending.Observation.TurnNum} 站位：[{string.Join(',', array2)}]。");
			return false;
		}
		action = BuildRearrangeStep(state, pending.Observation, pending.Key, array2, "补执行");
		return true;
	}

	private void RetireSupersededActionObservations(int expectedTurn, bool hasDiscoverOptions, IReadOnlyList<NeteaseBoxRecommendationObservation> currentTurnActions)
	{
		int num = (from item in currentTurnActions
			select (!hasDiscoverOptions) ? item.Payload.OptionId : item.Payload.ChoiceId into sequence
			where sequence > 0
			select sequence).DefaultIfEmpty(0).Max();
		if (num <= 0)
		{
			return;
		}
		KeyValuePair<string, ObservedAction>[] array = _actionObservations.ToArray();
		for (int num2 = 0; num2 < array.Length; num2++)
		{
			KeyValuePair<string, ObservedAction> keyValuePair = array[num2];
			if (!_executedActions.Contains(keyValuePair.Key) && keyValuePair.Value.TurnNum == expectedTurn)
			{
				int num3 = (hasDiscoverOptions ? keyValuePair.Value.ChoiceId : keyValuePair.Value.OptionId);
				if (num3 > 0 && num3 < num)
				{
					_observedActions.Remove(keyValuePair.Key);
					_mappedActions.Remove(keyValuePair.Key);
					_actionObservations.Remove(keyValuePair.Key);
					Log?.Invoke($"超强AI 盒子已用更高快照 {num} 撤回未完成指令：" + keyValuePair.Value.ToDiagnosticString());
				}
			}
		}
	}

	private void RetireInvalidatedPendingRearrangement(BattlegroundsGameState state, int expectedTurn, IReadOnlyList<NeteaseBoxRecommendationObservation> currentTurnActions, IReadOnlyList<NeteaseBoxBattlegroundsRearrangeObservation> currentTurnRearrangements)
	{
		PendingRearrangement pendingRearrangement = _pendingRearrangement;
		if ((object)pendingRearrangement == null)
		{
			return;
		}
		int[] array = state.Board.Select((BattlegroundsEntity entity) => ParseEntityId(entity.EntityId)).ToArray();
		if (!pendingRearrangement.DesiredOrder.All(((IEnumerable<int>)array).Contains))
		{
			int val = (from item in currentTurnActions
				where item.Payload.TurnNum == expectedTurn
				select item.Payload.OptionId).DefaultIfEmpty(0).Max();
			int val2 = (from item in currentTurnRearrangements
				where item.TurnNum == expectedTurn
				select item.OptionId).DefaultIfEmpty(0).Max();
			int num = Math.Max(val, val2);
			if (expectedTurn > pendingRearrangement.Observation.TurnNum || num > pendingRearrangement.Observation.OptionId)
			{
				_observedRearrangements.Remove(pendingRearrangement.Key);
				_completedRearrangements.Remove(pendingRearrangement.Key);
				_pendingRearrangement = null;
				Log?.Invoke($"超强AI 盒子已用更高快照 {num} 撤回不可再执行的旧站位：回合 {pendingRearrangement.Observation.TurnNum}，option={pendingRearrangement.Observation.OptionId}，顺序 [{string.Join(',', pendingRearrangement.DesiredOrder)}]。");
			}
		}
	}

	private static bool IsCurrentOpeningHeroChoice(NeteaseBoxRecommendation payload, BattlegroundsGameState state)
	{
		if (payload.TurnNum == -1)
		{
			return payload.Data.Any((NeteaseBoxRecommendedAction action) =>
			{
				if (string.Equals(action.ActionName, "choice", StringComparison.OrdinalIgnoreCase))
				{
					BattlegroundsEntity battlegroundsEntity = ResolveEntity(state, action.Card);
					if ((object)battlegroundsEntity != null)
					{
						return battlegroundsEntity.Zone == BattlegroundsZone.Discover;
					}
					return false;
				}
				return false;
			});
		}
		return false;
	}

	private static string BuildPayloadFingerprint(NeteaseBoxRecommendation payload)
	{
		IEnumerable<string> values = payload.Data.Select((NeteaseBoxRecommendedAction action) => string.Join('\u001f', action.ActionName, SafeRawText(action.Card), SafeRawText(action.Target), SafeRawText(action.OppTarget), SafeRawText(action.TargetHero), SafeRawText(action.OppTargetHero), SafeRawText(action.HyphenTarget), SafeRawText(action.HyphenOppTarget), SafeRawText(action.HyphenTargetHero), SafeRawText(action.HyphenOppTargetHero), SafeRawText(action.SubOption), action.Position.ToString(CultureInfo.InvariantCulture), action.UsingDisguised.ToString(CultureInfo.InvariantCulture), string.Join(',', from item in action.ExtensionData.OrderBy((KeyValuePair<string, JsonElement> item) => item.Key, StringComparer.OrdinalIgnoreCase)
			select item.Key + "=" + SafeRawText(item.Value))));
		return $"{payload.TurnNum}|{payload.OptionId}|{payload.ChoiceId}|{payload.Status}|{payload.Error}|{string.Join('\u001e', values)}";
	}

	private static string BuildRearrangementFingerprint(NeteaseBoxBattlegroundsRearrangeObservation observation)
	{
		return $"{observation.TurnNum}|{observation.OptionId}|{string.Join(',', observation.EntityOrder)}";
	}

	private static NeteaseBoxRecommendationObservation? SelectRecommendation(IEnumerable<NeteaseBoxRecommendationObservation> observations, BattlegroundsGameState state, bool isHeroChoice, DateTimeOffset? matchHeroChoiceEnteredAt)
	{
		bool hasDiscoverOptions = state.DiscoverOptions.Count > 0;
		IEnumerable<NeteaseBoxRecommendationObservation> source = observations.Where((NeteaseBoxRecommendationObservation item) =>
		{
			int status = item.Payload.Status;
			return ((status == 0 || status == 2) ? true : false) && ((!hasDiscoverOptions) ? (item.Payload.OptionId > 0) : (item.Payload.ChoiceId > 0));
		});
		if (hasDiscoverOptions)
		{
			source = source.Where((NeteaseBoxRecommendationObservation item) => item.Payload.Data.Any((NeteaseBoxRecommendedAction action) => IsChoiceForCurrentPrompt(state, action)));
		}
		if (!isHeroChoice && matchHeroChoiceEnteredAt.HasValue)
		{
			DateTimeOffset earliestCurrentMatchObservation = matchHeroChoiceEnteredAt.Value - TimeSpan.FromSeconds(1.0);
			source = source.Where((NeteaseBoxRecommendationObservation item) => item.CapturedAt >= earliestCurrentMatchObservation);
		}
		if (isHeroChoice)
		{
			source = source.Where((NeteaseBoxRecommendationObservation item) => item.Payload.TurnNum == -1 && item.Payload.Data.Any((NeteaseBoxRecommendedAction action) =>
			{
				if (string.Equals(action.ActionName, "choice", StringComparison.OrdinalIgnoreCase))
				{
					BattlegroundsEntity battlegroundsEntity = ResolveEntity(state, action.Card);
					if ((object)battlegroundsEntity != null)
					{
						return battlegroundsEntity.Zone == BattlegroundsZone.Discover;
					}
					return false;
				}
				return false;
			}));
		}
		int latestSequence = source.Select((NeteaseBoxRecommendationObservation item) => (!hasDiscoverOptions) ? item.Payload.OptionId : item.Payload.ChoiceId).DefaultIfEmpty(int.MinValue).Max();
		return (from item in source
			where (hasDiscoverOptions ? item.Payload.ChoiceId : item.Payload.OptionId) == latestSequence
			where item.Payload.Data.Any((NeteaseBoxRecommendedAction action) => !string.IsNullOrWhiteSpace(action.ActionName) && !string.Equals(action.ActionName, "replace", StringComparison.OrdinalIgnoreCase) && !IsIgnoredAction(action.ActionName))
			orderby (!hasDiscoverOptions) ? item.Payload.OptionId : item.Payload.ChoiceId descending, item.CapturedAt descending
			select item).FirstOrDefault();
	}

	private static bool IsIgnoredAction(string? actionName)
	{
		if (!string.Equals(actionName, "end_turn", StringComparison.OrdinalIgnoreCase))
		{
			return string.Equals(actionName, "pass", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private bool TryBuildRearrangeAction(BattlegroundsGameState state, int expectedTurn, IReadOnlyList<NeteaseBoxBattlegroundsRearrangeObservation> rearrangements, out BotAction action, out string waitReason)
	{
		action = Wait("没有站位操作");
		waitReason = "";
		int[] current = state.Board.Select((BattlegroundsEntity entity) => ParseEntityId(entity.EntityId)).ToArray();
		NeteaseBoxBattlegroundsRearrangeObservation[] array = (from item in rearrangements
			where item.EntityOrder.Count > 1
			where item.EntityOrder.All((int entityId) => Enumerable.Contains(current, entityId))
			orderby item.EntityOrder.Count == current.Length descending, item.OptionId descending, item.CapturedAt descending
			select item).ToArray();
		if (array.Length == 0)
		{
			return false;
		}
		NeteaseBoxBattlegroundsRearrangeObservation observation = array[0];
		int[] array2 = observation.EntityOrder.Concat(current.Where((int entityId) => !observation.EntityOrder.Contains(entityId))).ToArray();
		string text = $"{BuildMatchKey(state.MatchId, _matchSequence)}|{observation.TurnNum}|{observation.OptionId}|{string.Join(',', observation.EntityOrder)}";
		PendingRearrangement pendingRearrangement = _pendingRearrangement;
		if ((object)pendingRearrangement != null && !string.Equals(pendingRearrangement.Key, text, StringComparison.Ordinal) && (observation.TurnNum > pendingRearrangement.Observation.TurnNum || observation.OptionId >= pendingRearrangement.Observation.OptionId))
		{
			_observedRearrangements.Remove(pendingRearrangement.Key);
			_completedRearrangements.Remove(pendingRearrangement.Key);
			_pendingRearrangement = null;
			Log?.Invoke($"超强AI 盒子新站位已撤回旧站位：option={pendingRearrangement.Observation.OptionId} -> {observation.OptionId}。");
		}
		PendingRearrangement pendingRearrangement2 = _pendingRearrangement;
		if ((object)pendingRearrangement2 != null && string.Equals(pendingRearrangement2.Key, text, StringComparison.Ordinal) && pendingRearrangement2.RetryAfterUtc > DateTimeOffset.UtcNow)
		{
			waitReason = $"超强AI 等待盒子站位有界重试：option={observation.OptionId}，失败 {pendingRearrangement2.ConsecutiveFailures}/{3} 次";
			return false;
		}
		if (_completedRearrangements.Contains(text) || _retiredRearrangements.Contains(text))
		{
			return false;
		}
		if (Enumerable.SequenceEqual(current, array2))
		{
			_observedRearrangements.Add(text);
			_completedRearrangements.Add(text);
			if (string.Equals(_pendingRearrangement?.Key, text, StringComparison.Ordinal))
			{
				_pendingRearrangement = null;
			}
			Log?.Invoke($"超强AI 站位执行完成：盒子回合 {expectedTurn}，option={observation.OptionId}，顺序 [{string.Join(',', array2)}]。");
			return false;
		}
		_observedRearrangements.Add(text);
		_pendingRearrangement = new PendingRearrangement(observation, text, array2);
		action = BuildRearrangeStep(state, observation, text, array2, "收到");
		return true;
	}

	private BotAction BuildRearrangeStep(BattlegroundsGameState state, NeteaseBoxBattlegroundsRearrangeObservation observation, string observationKey, IReadOnlyList<int> desiredOrder, string logVerb)
	{
		int[] current = state.Board.Select((BattlegroundsEntity entity) => ParseEntityId(entity.EntityId)).ToArray();
		int num = Enumerable.Range(0, current.Length).First((int num2) => current[num2] != desiredOrder[num2]);
		string text = desiredOrder[num].ToString(CultureInfo.InvariantCulture);
		string entityId = state.Board[num].EntityId;
		List<int> list = current.ToList();
		int index = list.IndexOf(desiredOrder[num]);
		list.RemoveAt(index);
		list.Insert(num, desiredOrder[num]);
		BotAction result = new BotAction
		{
			Type = BotActionType.ReorderBoard,
			SourceEntityId = text,
			TargetEntityId = entityId,
			BoardPosition = num + 1,
			Reason = $"超强AI 按盒子站位 [{string.Join(',', desiredOrder)}] 将 {text} 移到第 {num + 1} 位",
			Parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
			{
				["max1.actionName"] = "rearrange",
				["max1.turnNum"] = observation.TurnNum.ToString(CultureInfo.InvariantCulture),
				["max1.optionId"] = observation.OptionId.ToString(CultureInfo.InvariantCulture),
				["max1.rearrangementKey"] = observationKey,
				["max1.desiredOrder"] = string.Join(',', desiredOrder),
				["max1.expectedOrderAfterStep"] = string.Join(',', list)
			}
		};
		Action<string>? action = Log;
		if (action != null)
		{
			action($"超强AI {logVerb}站位：盒子回合 {observation.TurnNum}，option={observation.OptionId}，{text} -> 第 {num + 1} 位。");
			return result;
		}
		return result;
	}

	private static IReadOnlyList<int> ParseEntityOrder(string? value)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			return Array.Empty<int>();
		}
		return (from item in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			select int.TryParse(item, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : 0 into item
			where item > 0
			select item).ToArray();
	}

	internal static bool TryMapAction(BattlegroundsGameState state, NeteaseBoxRecommendation payload, DateTimeOffset capturedAt, bool directAi2AdapterMode, NeteaseBoxRecommendedAction recommendation, int index, string executionKey, out BotAction action, out string error)
	{
		string text = recommendation.ActionName.Trim().ToLowerInvariant();
		JsonElement card = recommendation.Card;
		JsonElement spec = FirstDefined(recommendation.Target, recommendation.HyphenTarget, recommendation.TargetHero, recommendation.OppTarget, recommendation.HyphenOppTarget, recommendation.OppTargetHero);
		BattlegroundsEntity source = ResolveEntity(state, card);
		BattlegroundsEntity battlegroundsEntity = ResolveEntity(state, spec);
		Dictionary<string, string> dictionary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
		{
			["max1.executionKey"] = executionKey,
			["max1.actionName"] = text,
			["max1.turnNum"] = payload.TurnNum.ToString(CultureInfo.InvariantCulture),
			["max1.optionId"] = payload.OptionId.ToString(CultureInfo.InvariantCulture),
			["max1.choiceId"] = payload.ChoiceId.ToString(CultureInfo.InvariantCulture),
			["max1.capturedAtUtcTicks"] = capturedAt.UtcTicks.ToString(CultureInfo.InvariantCulture),
			["max1.actionIndex"] = index.ToString(CultureInfo.InvariantCulture),
			["max1.actionCount"] = payload.Data.Count.ToString(CultureInfo.InvariantCulture)
		};
		CopyRawIdentity(dictionary, "max1.source", card);
		CopyRawIdentity(dictionary, "max1.target", spec);
		CopyRawIdentity(dictionary, "max1.subOption", recommendation.SubOption);
		string text2 = "超强AI 执行盒子 " + text;
		if (NeteaseBoxDarkGiftActionMapper.IsDarkGiftRecommendation(recommendation))
		{
			return NeteaseBoxDarkGiftActionMapper.TryBuildRecommendedAction(state, dictionary, "超强AI 执行盒子原生黑暗发现推荐 " + text, out action, out error);
		}
		switch (text)
		{
		case "buy":
			if ((object)source == null)
			{
				if (!HasRawIdentity(card))
				{
					return Fail("购买对象缺少可核对的卡牌身份", out action, out error);
				}
				dictionary["max1.shopPurchase"] = bool.TrueString;
				action = Build(BotActionType.BuyMinion, null, battlegroundsEntity, text2, dictionary);
				return Success(out error);
			}
			if (source.Zone != BattlegroundsZone.Shop)
			{
				return Fail("购买对象不在当前商店", out action, out error);
			}
			dictionary["max1.shopPurchase"] = bool.TrueString;
			action = Build(source.IsSpell ? BotActionType.CastSpell : BotActionType.BuyMinion, source, battlegroundsEntity, text2, dictionary);
			error = "";
			return true;
		case "buy_special":
			if ((object)source == null)
			{
				if (!HasRawIdentity(card))
				{
					return Fail("特殊购买对象缺少可核对的卡牌身份", out action, out error);
				}
				dictionary["max1.shopPurchase"] = bool.TrueString;
				action = Build(BotActionType.CastSpell, null, battlegroundsEntity, text2, dictionary);
				return Success(out error);
			}
			if (source.Zone != BattlegroundsZone.Shop)
			{
				return Fail("特殊购买对象不在当前商店", out action, out error);
			}
			dictionary["max1.shopPurchase"] = bool.TrueString;
			action = Build(BotActionType.CastSpell, source, battlegroundsEntity, text2, dictionary);
			return Success(out error);
		case "sell":
			if ((object)source == null || source.Zone != BattlegroundsZone.Board)
			{
				return Fail("出售对象不在当前场面", out action, out error);
			}
			if (directAi2AdapterMode && IsKnownUnavailableStateControlOption(state, "dragSell"))
			{
				return Fail("当前原生 OptionsPacket 已不包含出售操作", out action, out error);
			}
			CopyStateControlParameters(state, dictionary, "dragSell", "sell");
			action = Build(BotActionType.SellMinion, source, battlegroundsEntity, text2, dictionary);
			return Success(out error);
		case "play":
			if ((object)source == null || source.Zone != BattlegroundsZone.Hand)
			{
				return Fail("打出对象不在当前手牌", out action, out error);
			}
			if (!source.IsSpell && state.Board.Count >= 7 && (object)battlegroundsEntity == null)
			{
				return Fail("场面已满，等待盒子更新下一步操作", out action, out error);
			}
			action = Build(source.IsSpell ? BotActionType.CastSpell : BotActionType.PlayCard, source, battlegroundsEntity, text2, dictionary, ReadInt(recommendation.ExtensionData, "boardPosition"));
			return Success(out error);
		case "special":
			if ((object)source == null || source.Zone != BattlegroundsZone.Hand)
			{
				return Fail("特殊操作对象不在当前手牌", out action, out error);
			}
			if (IsKnownUnavailableDirectOption(source))
			{
				return Fail("特殊操作精确对象尚未进入当前可执行选项", out action, out error);
			}
			action = Build(BotActionType.CastSpell, source, battlegroundsEntity, text2, dictionary);
			return Success(out error);
		case "activate":
		{
			if ((object)source == null || source.Zone != BattlegroundsZone.Board)
			{
				return Fail("发动来源不在当前场面", out action, out error);
			}
			bool flag = HasRawIdentity(spec);
			if (flag)
			{
				bool flag2 = (object)battlegroundsEntity == null;
				if (!flag2)
				{
					BattlegroundsZone zone = battlegroundsEntity.Zone;
					bool flag3 = (uint)(zone - 1) <= 2u;
					flag2 = !flag3;
				}
				flag = flag2;
			}
			if (flag)
			{
				return Fail("发动目标不在当前可用区域", out action, out error);
			}
			action = Build(BotActionType.CastSpell, source, battlegroundsEntity, text2, dictionary);
			return Success(out error);
		}
		case "refresh":
			if (directAi2AdapterMode && IsKnownUnavailableStateControlOption(state, "refresh"))
			{
				return Fail("当前原生 OptionsPacket 已不包含刷新操作", out action, out error);
			}
			CopyStateControlParameters(state, dictionary, "refresh");
			action = Build(BotActionType.RefreshTavern, null, null, text2, dictionary);
			return Success(out error);
		case "unfreeze":
		case "freeze":
			if (directAi2AdapterMode && IsKnownUnavailableStateControlOption(state, "freeze"))
			{
				return Fail("当前原生 OptionsPacket 已不包含冻结操作", out action, out error);
			}
			CopyStateControlParameters(state, dictionary, "freeze");
			dictionary["hsauto.nativeBattlegroundsAction"] = text;
			action = Build(BotActionType.FreezeShop, null, null, text2, dictionary);
			return Success(out error);
		case "upgrade":
			if (directAi2AdapterMode && IsKnownUnavailableStateControlOption(state, "upgrade"))
			{
				return Fail("当前原生 OptionsPacket 已不包含升级操作", out action, out error);
			}
			CopyStateControlParameters(state, dictionary, "upgrade");
			action = Build(BotActionType.UpgradeTavern, null, null, text2, dictionary);
			return Success(out error);
		case "choice":
		{
			source = ResolveEntity(state, spec) ?? source;
			if ((object)source == null || source.Zone != BattlegroundsZone.Discover)
			{
				string text3 = string.Join(',', state.DiscoverOptions.Select((BattlegroundsEntity item) => $"{item.EntityId}/{item.CardId}/{item.Name}"));
				return Fail("盒子选择项尚未出现在当前选择界面；当前候选 [" + text3 + "]", out action, out error);
			}
			IReadOnlyList<BattlegroundsEntity> readOnlyList = BattlegroundsHeroSelectionPolicy.Candidates(state, strongAi: true);
			if (!readOnlyList.Contains(source))
			{
				string value = (string.IsNullOrWhiteSpace(source.Name) ? source.CardId : source.Name);
				source = readOnlyList[0];
				text2 = $"避开禁选英雄 {value}，选择 {source.Name}（{source.CardId}）";
			}
			int? num = state.DiscoverOptions.Select((BattlegroundsEntity entity, int optionIndex2) => new
			{
				entity = entity,
				optionIndex = optionIndex2
			}).FirstOrDefault(item => item.entity.EntityId == source.EntityId)?.optionIndex;
			if (num.HasValue)
			{
				dictionary["unity.choiceIndex"] = num.Value.ToString(CultureInfo.InvariantCulture);
			}
			BattlegroundsEntity source2 = source;
			string reason = text2;
			int? optionIndex = num;
			action = Build(BotActionType.ChooseDiscover, source2, null, reason, dictionary, null, optionIndex);
			return Success(out error);
		}
		case "buddy_meter":
		case "hero_skill":
		case "hero_skill_1":
		{
			TryReadIdentity(card, out int entityId, out string cardId, out int _);
			if ((object)source == null && entityId <= 0 && string.IsNullOrWhiteSpace(cardId))
			{
				return Fail("英雄技能来源尚未就绪", out action, out error);
			}
			if (entityId > 0)
			{
				dictionary["max1.sourceEntityId"] = entityId.ToString(CultureInfo.InvariantCulture);
			}
			if (!string.IsNullOrWhiteSpace(cardId))
			{
				dictionary["max1.sourceCardId"] = cardId;
			}
			action = Build(BotActionType.UseHeroPower, source, battlegroundsEntity, text2, dictionary);
			return Success(out error);
		}
		case "pass":
		case "end_turn":
			action = Build(BotActionType.EndTurn, null, null, text2, dictionary);
			return Success(out error);
		case "conceded":
			action = Build(BotActionType.Concede, null, null, text2, dictionary);
			return Success(out error);
		case "rearrange":
		case "rearrange_baconshop":
			return Fail("等待盒子独立站位结果", out action, out error);
		default:
			return Fail("暂不认识盒子动作 " + recommendation.ActionName, out action, out error);
		}
	}

	private static BotAction Build(BotActionType type, BattlegroundsEntity? source, BattlegroundsEntity? target, string reason, IReadOnlyDictionary<string, string> parameters, int? boardPosition = null, int? optionIndex = null)
	{
		Dictionary<string, string> dictionary = new Dictionary<string, string>(parameters, StringComparer.OrdinalIgnoreCase);
		if ((object)source != null)
		{
			foreach (KeyValuePair<string, string> tag in source.Tags)
			{
				if (!string.IsNullOrWhiteSpace(tag.Value))
				{
					dictionary[tag.Key] = tag.Value;
				}
			}
			dictionary["unity.entityId"] = source.EntityId;
			dictionary["unity.cardId"] = source.CardId;
		}
		if ((object)target != null)
		{
			CopyEntityTag(target, dictionary, "unity.path", "unity.targetPath");
			CopyEntityTag(target, dictionary, "unity.instanceId", "unity.targetInstanceId");
			CopyEntityTag(target, dictionary, "unity.cardPath", "unity.targetCardPath");
			CopyEntityTag(target, dictionary, "unity.cardInstanceId", "unity.targetCardInstanceId");
			CopyEntityTag(target, dictionary, "unity.name", "unity.targetName");
		}
		return new BotAction
		{
			Type = type,
			SourceEntityId = source?.EntityId,
			TargetEntityId = target?.EntityId,
			BoardPosition = ((boardPosition.HasValue && boardPosition.GetValueOrDefault() > 0) ? boardPosition : ((int?)null)),
			OptionIndex = optionIndex,
			Reason = reason,
			Parameters = dictionary
		};
	}

	private static BattlegroundsEntity? ResolveEntity(BattlegroundsGameState state, JsonElement spec)
	{
		if (!TryReadIdentity(spec, out int entityId, out string cardId, out int position))
		{
			return null;
		}
		BattlegroundsEntity[] source = state.Board.Concat(state.Hand).Concat(state.Shop).Concat(state.DiscoverOptions)
			.ToArray();
		if (entityId > 0)
		{
			BattlegroundsEntity battlegroundsEntity = source.FirstOrDefault((BattlegroundsEntity item) => ParseEntityId(item.EntityId) == entityId);
			if ((object)battlegroundsEntity != null)
			{
				return battlegroundsEntity;
			}
		}
		BattlegroundsZone battlegroundsZone;
		switch (ReadString(spec, "zoneName")?.Trim().ToLowerInvariant())
		{
		case "play":
		case "board":
			battlegroundsZone = BattlegroundsZone.Board;
			break;
		case "hand":
			battlegroundsZone = BattlegroundsZone.Hand;
			break;
		case "shop":
		case "baconshop":
			battlegroundsZone = BattlegroundsZone.Shop;
			break;
		case "discover":
		case "setaside":
		case "choice":
		case "choice_popup":
		case "choicepopup":
			battlegroundsZone = BattlegroundsZone.Discover;
			break;
		default:
			battlegroundsZone = BattlegroundsZone.Unknown;
			break;
		}
		BattlegroundsZone zone = battlegroundsZone;
		IEnumerable<BattlegroundsEntity> source2 = ((zone == BattlegroundsZone.Unknown) ? source.AsEnumerable() : source.Where((BattlegroundsEntity item) => item.Zone == zone));
		if (!string.IsNullOrWhiteSpace(cardId))
		{
			BattlegroundsEntity[] array = source2.Where((BattlegroundsEntity item) => string.Equals(item.CardId, cardId, StringComparison.OrdinalIgnoreCase)).ToArray();
			if (array.Length == 1)
			{
				return array[0];
			}
			if (position > 0)
			{
				BattlegroundsEntity[] array2 = array.Where((BattlegroundsEntity item) => IsEntityAtRecommendedPosition(item, position)).ToArray();
				if (array2.Length == 1)
				{
					return array2[0];
				}
			}
			return null;
		}
		if (entityId > 0)
		{
			return null;
		}
		BattlegroundsEntity[] array3 = source2.ToArray();
		if (position <= 0 || position > array3.Length)
		{
			return null;
		}
		return array3[position - 1];
	}

	private static bool IsEntityAtRecommendedPosition(BattlegroundsEntity entity, int oneBasedPosition)
	{
		if (entity.Tags.TryGetValue("unity.zonePos", out string value) && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) && result == oneBasedPosition)
		{
			return true;
		}
		if (entity.Zone == BattlegroundsZone.Discover && entity.Tags.TryGetValue("unity.choiceIndex", out string value2) && int.TryParse(value2, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result2))
		{
			return result2 + 1 == oneBasedPosition;
		}
		return false;
	}

	private static bool HasRawIdentity(JsonElement spec)
	{
		if (TryReadIdentity(spec, out int entityId, out string cardId, out int _))
		{
			if (entityId <= 0)
			{
				return !string.IsNullOrWhiteSpace(cardId);
			}
			return true;
		}
		return false;
	}

	private static void CopyStateControlParameters(BattlegroundsGameState state, IDictionary<string, string> parameters, string sourceName, string targetName)
	{
		string text = "unity." + sourceName;
		string text2 = "unity." + targetName;
		string[] array = new string[4] { "Path", "HoverTargetPath", "InstanceId", "EntityId" };
		foreach (string text3 in array)
		{
			if (state.Tags.TryGetValue(text + text3, out string value) && !string.IsNullOrWhiteSpace(value))
			{
				parameters[text2 + text3] = value;
			}
		}
	}

	private static void CopyStateControlParameters(BattlegroundsGameState state, IDictionary<string, string> parameters, string sourceName)
	{
		parameters["hsauto.nativeBattlegroundsAction"] = sourceName;
		if (state.Tags.TryGetValue("unity." + sourceName + "Path", out string value) && !string.IsNullOrWhiteSpace(value))
		{
			parameters["unity.path"] = value;
		}
		if (state.Tags.TryGetValue("unity." + sourceName + "InstanceId", out string value2) && !string.IsNullOrWhiteSpace(value2))
		{
			parameters["unity.instanceId"] = value2;
		}
		(string, string)[] array = new (string, string)[3]
		{
			("EntityId", "unity.entityId"),
			("CardId", "unity.cardId"),
			("ZonePos", "unity.zonePos")
		};
		for (int i = 0; i < array.Length; i++)
		{
			var (text, key) = array[i];
			if (state.Tags.TryGetValue("unity." + sourceName + text, out string value3) && !string.IsNullOrWhiteSpace(value3))
			{
				parameters[key] = value3;
			}
		}
	}

	private static void CopyEntityTag(BattlegroundsEntity source, IDictionary<string, string> parameters, string sourceKey, string targetKey)
	{
		if (source.Tags.TryGetValue(sourceKey, out string value) && !string.IsNullOrWhiteSpace(value))
		{
			parameters[targetKey] = value;
		}
	}

	private static bool IsKnownUnavailableDirectOption(BattlegroundsEntity source)
	{
		if (TryReadBooleanTag(source, "unity.hasResponse", out var value) && TryReadBooleanTag(source, "unity.isValidOption", out var value2) && !value)
		{
			return !value2;
		}
		return false;
	}

	private static bool IsKnownUnavailableStateControlOption(BattlegroundsGameState state, string controlName)
	{
		bool result = default;
		if (((state.Tags.TryGetValue("unity.nativeOptionSnapshotAvailable", out string value) && bool.TryParse(value, out result)) & result) && state.Tags.TryGetValue("unity." + controlName + "OptionAvailable", out string value2) && bool.TryParse(value2, out var result2))
		{
			return !result2;
		}
		return false;
	}

	private static bool TryReadBooleanTag(BattlegroundsEntity source, string key, out bool value)
	{
		value = false;
		if (!source.Tags.TryGetValue(key, out string value2) || string.IsNullOrWhiteSpace(value2))
		{
			return false;
		}
		if (bool.TryParse(value2, out value))
		{
			return true;
		}
		if (int.TryParse(value2, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
		{
			value = result != 0;
			return true;
		}
		return false;
	}

	private static bool TryReadIdentity(JsonElement spec, out int entityId, out string cardId, out int position)
	{
		entityId = 0;
		cardId = "";
		position = 0;
		if (spec.ValueKind == JsonValueKind.Number)
		{
			return spec.TryGetInt32(out entityId);
		}
		if (spec.ValueKind == JsonValueKind.String)
		{
			string text = spec.GetString() ?? "";
			if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out entityId))
			{
				return true;
			}
			cardId = text;
			return cardId.Length > 0;
		}
		if (spec.ValueKind != JsonValueKind.Object)
		{
			return false;
		}
		entityId = ReadInt(spec, "entityId", "entityID", "id", "ENTITY_ID");
		cardId = ReadString(spec, "cardId", "CARD_ID") ?? "";
		position = ReadInt(spec, "position", "ZONE_POSITION", "zonePosition");
		if (entityId <= 0 && cardId.Length <= 0)
		{
			return position > 0;
		}
		return true;
	}

	private static bool IsChoiceForCurrentPrompt(BattlegroundsGameState state, NeteaseBoxRecommendedAction action)
	{
		if (!string.Equals(action.ActionName, "choice", StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}
		BattlegroundsEntity battlegroundsEntity = ResolveEntity(state, action.Card);
		if ((object)battlegroundsEntity == null || battlegroundsEntity.Zone != BattlegroundsZone.Discover)
		{
			battlegroundsEntity = ResolveEntity(state, FirstDefined(action.Target, action.HyphenTarget, action.TargetHero, action.OppTarget, action.HyphenOppTarget, action.OppTargetHero));
			if ((object)battlegroundsEntity != null)
			{
				return battlegroundsEntity.Zone == BattlegroundsZone.Discover;
			}
			return false;
		}
		return true;
	}

	private static void CopyRawIdentity(IDictionary<string, string> parameters, string prefix, JsonElement spec)
	{
		if (TryReadIdentity(spec, out int entityId, out string cardId, out int position))
		{
			if (entityId > 0)
			{
				parameters[prefix + "EntityId"] = entityId.ToString(CultureInfo.InvariantCulture);
			}
			if (!string.IsNullOrWhiteSpace(cardId))
			{
				parameters[prefix + "CardId"] = cardId;
			}
			if (position > 0)
			{
				parameters[prefix + "Position"] = position.ToString(CultureInfo.InvariantCulture);
			}
		}
	}

	private static JsonElement FirstDefined(params JsonElement[] elements)
	{
		return elements.FirstOrDefault((JsonElement element) =>
		{
			JsonValueKind valueKind = element.ValueKind;
			return valueKind != JsonValueKind.Undefined && valueKind != JsonValueKind.Null;
		});
	}

	private static int ReadInt(IReadOnlyDictionary<string, JsonElement> values, string property)
	{
		if (!values.TryGetValue(property, out var value) || !value.TryGetInt32(out var value2))
		{
			return 0;
		}
		return value2;
	}

	private static int ReadInt(JsonElement element, params string[] properties)
	{
		foreach (string property in properties)
		{
			if (TryGetProperty(element, property, out var value))
			{
				if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var value2))
				{
					return value2;
				}
				if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value2))
				{
					return value2;
				}
			}
		}
		return 0;
	}

	private static string? ReadString(JsonElement element, params string[] properties)
	{
		foreach (string property in properties)
		{
			if (TryGetProperty(element, property, out var value) && value.ValueKind == JsonValueKind.String)
			{
				return value.GetString();
			}
		}
		return null;
	}

	private static bool TryGetProperty(JsonElement element, string property, out JsonElement value)
	{
		value = default;
		if (element.ValueKind != JsonValueKind.Object)
		{
			return false;
		}
		foreach (JsonProperty item in element.EnumerateObject())
		{
			if (string.Equals(item.Name, property, StringComparison.OrdinalIgnoreCase))
			{
				value = item.Value;
				return true;
			}
		}
		return false;
	}

	private static int ParseEntityId(string? entityId)
	{
		if (!int.TryParse(entityId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
		{
			return 0;
		}
		return result;
	}

	private static string BuildExecutionKey(string matchKey, BattlegroundsGameState state, NeteaseBoxRecommendation payload, int index, NeteaseBoxRecommendedAction action)
	{
		string text = action.ActionName.Trim().ToLowerInvariant();
		string text2 = $"{matchKey}|{payload.TurnNum}|{payload.OptionId}|{index}|{text}";
		if (text == "choice")
		{
			text2 = text2 + $"|choice={payload.ChoiceId}|prompt=" + string.Join(',', state.DiscoverOptions.Select((BattlegroundsEntity entity) => entity.EntityId));
		}
		return text2;
	}

	private static string BuildLegacyExecutionKey(string matchKey, NeteaseBoxRecommendation payload, int index, NeteaseBoxRecommendedAction action)
	{
		string value = action.ActionName.Trim().ToLowerInvariant();
		return $"{matchKey}|{payload.TurnNum}|{payload.OptionId}|{payload.ChoiceId}|{index}|{value}";
	}

	private static string BuildMatchKey(string matchId, int matchSequence)
	{
		return $"{matchId}|session={matchSequence}";
	}

	private static bool IsHeroChoiceState(BattlegroundsGameState state)
	{
		if (state.Turn <= 1 && state.Phase == BattlegroundsPhase.Discover && state.DiscoverOptions.Count > 0)
		{
			return state.DiscoverOptions.All((BattlegroundsEntity entity) => IsHeroCardId(entity.CardId));
		}
		return false;
	}

	private static bool IsHeroCardId(string cardId)
	{
		if (cardId.StartsWith("BG31_HERO_811t", StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}
		if (HasHeroPowerSuffix(cardId))
		{
			return false;
		}
		if (!cardId.Contains("_HERO_", StringComparison.OrdinalIgnoreCase) && !cardId.StartsWith("HERO_", StringComparison.OrdinalIgnoreCase))
		{
			return cardId.Contains("BaconShop_HERO", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private static bool HasHeroPowerSuffix(string cardId)
	{
		int num = cardId.IndexOf("_HERO_", StringComparison.OrdinalIgnoreCase);
		if (num < 0)
		{
			return false;
		}
		string text = cardId;
		int num2 = num + "_HERO_".Length;
		string text2 = text.Substring(num2, text.Length - num2);
		int num3 = Math.Max(text2.LastIndexOf('p'), text2.LastIndexOf('P'));
		if (num3 < 0)
		{
			return false;
		}
		text = text2;
		num2 = num3 + 1;
		string text3 = text.Substring(num2, text.Length - num2);
		if (text3.Length != 0 && !text3.All(char.IsDigit))
		{
			return text3[0] == '_';
		}
		return true;
	}

	private static string SafeRawText(JsonElement element)
	{
		if (element.ValueKind != JsonValueKind.Undefined)
		{
			return JsonSerializer.Serialize(element);
		}
		return "";
	}

	private BotAction WaitOnce(string reason)
	{
		if (!string.Equals(_lastWaitReason, reason, StringComparison.Ordinal))
		{
			_lastWaitReason = reason;
			Log?.Invoke(reason);
		}
		return Wait(reason);
	}

	private static BotAction Wait(string reason)
	{
		return new BotAction
		{
			Type = BotActionType.Wait,
			Reason = reason
		};
	}

	private static bool Fail(string message, out BotAction action, out string error)
	{
		action = Wait(message);
		error = message;
		return false;
	}

	private static bool Success(out string error)
	{
		error = "";
		return true;
	}

	private void ForwardLog(string message)
	{
		Log?.Invoke(message);
	}
}
