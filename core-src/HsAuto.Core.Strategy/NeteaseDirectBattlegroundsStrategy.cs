using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Automation;
using HsAuto.Core.Configuration;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public sealed class NeteaseDirectBattlegroundsStrategy : IBattlegroundsStrategy, IInitializableBattlegroundsStrategy, IExclusiveBattlegroundsStrategy, IDirectBattlegroundsStrategy, IDirectBattlegroundsStateRefreshAdvisor, ILatestStateBattlegroundsRefreshAdvisor, IBattlegroundsActionExecutionObserver, IBattlegroundsActionExecutionFailureObserver, INeteaseSharedAuthenticationPreparation
{
	public const string StrategyName = "NeteaseDirectBattlegrounds";

	public const string DisplayName = "超强AI2.0";

	private const int DirectFailuresBeforeRecapture = 3;

	private readonly NeteaseDirectBattlegroundsRecommendationSource _source;

	private readonly NeteaseBoxBattlegroundsStrategy _directInner;

	private readonly bool _sourceInjected;

	private readonly NeteaseDirectAuthenticationSession _authentication = new NeteaseDirectAuthenticationSession();

	private readonly object _actionSubmissionSync = new object();

	private INeteaseBoxBattlegroundsRecommendationSource? _sameSceneBoxSource;

	private NeteaseBoxBattlegroundsStrategy? _sameSceneBoxInner;

	private BattlegroundsStrategyRuntimeContext? _runtimeContext;

	private bool _directInitialized;

	private string _lastProbeFingerprint = "";

	private string _lastSameSceneBoxScanFingerprint = "";

	private string _discoverWaitFingerprint = "";

	private DateTimeOffset? _discoverWaitSince;

	private string _mappingWaitFingerprint = "";

	private DateTimeOffset? _mappingWaitSince;

	private int _consecutiveDirectFailures;

	private int _consecutiveNetworkFailures;

	private int _consecutiveStalledRecommendations;

	private bool _lastDecisionUsedSameSceneBoxFallback;

	private bool _actionSubmissionPaused;

	private int _submittedActionCount;

	private TaskCompletionSource<bool> _submittedActionsDrained = CreateCompletedDrainSource();

	public string Name => "NeteaseDirectBattlegrounds";

	public NeteaseBoxBattlegroundsMetrics Metrics => ActiveInner.Metrics;

	public IReadOnlyList<string> IncompleteActionDiagnostics => ActiveInner.IncompleteActionDiagnostics;

	public IReadOnlyList<string> IncompleteRearrangementDiagnostics => ActiveInner.IncompleteRearrangementDiagnostics;

	private NeteaseBoxBattlegroundsStrategy ActiveInner => _directInner;

	public event Action<string>? Log;

	public NeteaseDirectBattlegroundsStrategy(NeteaseDirectBattlegroundsRecommendationSource? source = null, bool requiresAuthentication = false)
	{
		_sourceInjected = source != null && !requiresAuthentication;
		_source = source ?? new NeteaseDirectBattlegroundsRecommendationSource();
		_directInner = new NeteaseBoxBattlegroundsStrategy(enableDiagnostics: false, _source, allowFirstRecruitHeroMissRecovery: true, directAi2AdapterMode: true);
		_directInner.Log += ForwardLog;
	}

	public Task RefreshSharedAuthenticationBeforeMatchAsync(CancellationToken cancellationToken)
	{
		if (!_sourceInjected)
		{
			return _authentication.RefreshBeforeMatchAsync(ResumeSharedAuthenticationAsync, cancellationToken);
		}
		return Task.CompletedTask;
	}

	internal void InvalidateAfterDuosCollaboration(BattlegroundsGameState? nativeState, BotAction action, bool succeeded)
	{
		if (succeeded && (object)nativeState != null)
		{
			_source.NotifyDuosCollaborationSucceeded(nativeState, action);
		}
		_source.AbandonPipeline("双人协作已改变手牌或铸币");
		_directInner.RetireUnexecutedActionsForDirectSnapshot(succeeded);
	}

	public async Task PauseActionSubmissionAsync(CancellationToken cancellationToken)
	{
		Task task;
		lock (_actionSubmissionSync)
		{
			_actionSubmissionPaused = true;
			task = _submittedActionsDrained.Task;
		}
		await task.WaitAsync(cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
	}

	public async Task InitializeAsync(BattlegroundsStrategyRuntimeContext context, CancellationToken cancellationToken)
	{
		_runtimeContext = context;
		_source.BindRuntimeContext(context);
		_authentication.Log += (string message) =>
		{
			Log?.Invoke("超强AI2.0 " + message);
		};
		bool flag = !_sourceInjected;
		if (flag)
		{
			flag = !(await _authentication.InitializeAsync(context.HearthstoneProcessId, cancellationToken).ConfigureAwait(continueOnCapturedContext: false));
		}
		if (!flag)
		{
			await _directInner.InitializeAsync(context, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			_directInitialized = true;
			if (!_source.UsesNativeAcquisition)
			{
				await TryInitializeSameSceneBoxFallbackAsync(context, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			}
			Log?.Invoke((_sameSceneBoxInner == null) ? "超强AI2.0 已就绪：每个战棋局面直发网易接口，只执行返回的方案A和站位；盒子备用=无。" : "超强AI2.0 已就绪：正常路径只走直连；三条长期会话同局面均失败时可读取同账号盒子备用结果。");
		}
	}

	public async Task<DirectBattlegroundsStateRefreshProbe> ProbeStateRefreshAsync(BattlegroundsGameState pulseState, CancellationToken cancellationToken)
	{
		if (!_sourceInjected && !_authentication.Ready && _authentication.NeedsAttention)
		{
			return new DirectBattlegroundsStateRefreshProbe(RecommendationChanged: true, "authentication-completed");
		}
		string fingerprint = _source.GetStateRefreshFingerprint(pulseState);
		NeteaseBoxBattlegroundsStrategy sameSceneBoxInner = _sameSceneBoxInner;
		if (_source.HasCurrentSameSceneBoxFallback && sameSceneBoxInner != null)
		{
			if (!string.Equals(_lastSameSceneBoxScanFingerprint, fingerprint, StringComparison.Ordinal))
			{
				_sameSceneBoxSource?.RequestAcceleratedScan();
				_lastSameSceneBoxScanFingerprint = fingerprint;
			}
			DirectBattlegroundsStateRefreshProbe directBattlegroundsStateRefreshProbe = await sameSceneBoxInner.ProbeStateRefreshAsync(pulseState, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			fingerprint = fingerprint + "\u001cbox:" + directBattlegroundsStateRefreshProbe.Fingerprint + "\u001cwire:" + _source.SameSceneBoxPredictorExchangeRevision;
		}
		else
		{
			_lastSameSceneBoxScanFingerprint = "";
		}
		bool recommendationChanged = !string.Equals(_lastProbeFingerprint, fingerprint, StringComparison.Ordinal);
		_lastProbeFingerprint = fingerprint;
		return new DirectBattlegroundsStateRefreshProbe(recommendationChanged, fingerprint);
	}

	public async Task<IReadOnlyList<BotAction>> DecideAsync(BattlegroundsGameState state, BotSettings settings, CancellationToken cancellationToken)
	{
		bool flag = !_sourceInjected && !_authentication.Ready;
		if (flag)
		{
			flag = !(await _authentication.TryResumeAsync(ResumeSharedAuthenticationAsync, cancellationToken).ConfigureAwait(continueOnCapturedContext: false));
		}
		if (flag)
		{
			return Wait("超强AI2.0 正在自动采集共享鉴权");
		}
		if (state.Phase == BattlegroundsPhase.Recruit && TryGetRecruitInputWaitReason(state, out string reason))
		{
			return new _003C_003Ez__ReadOnlySingleElementList<BotAction>(new BotAction
			{
				Type = BotActionType.Wait,
				Reason = reason
			});
		}
		if (state.Phase == BattlegroundsPhase.Recruit && state.Turn > 0 && state.Turn % 2 == 0)
		{
			return new _003C_003Ez__ReadOnlySingleElementList<BotAction>(new BotAction
			{
				Type = BotActionType.Wait,
				Reason = $"超强AI2.0 等待战斗转招募稳定：原生回合 {state.Turn} 尚未递增"
			});
		}
		if (state.Shop.Count > 7)
		{
			return new _003C_003Ez__ReadOnlySingleElementList<BotAction>(new BotAction
			{
				Type = BotActionType.Wait,
				Reason = $"超强AI2.0 等待酒馆动画稳定：当前检测到 {state.Shop.Count} 个过渡实体"
			});
		}
		if (!_directInitialized)
		{
			return Wait("超强AI2.0 正在等待直连参数恢复，不执行旧推荐");
		}
		_source.UpdateGameState(state);
		try
		{
			IReadOnlyList<BotAction> actions = await _directInner.DecideAsync(state, settings with
			{
				EnableNeteaseBoxBattlegroundsAutoRecovery = false
			}, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			_lastDecisionUsedSameSceneBoxFallback = false;
			if (_source.HasCurrentSameSceneBoxFallback && actions.All((BotAction action) =>
			{
				BotActionType type = action.Type;
				return (uint)type <= 1u;
			}))
			{
				IReadOnlyList<BotAction> readOnlyList = await TryReadSameSceneBoxPredictorFallbackAsync(state, settings, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
				if (readOnlyList == null)
				{
					readOnlyList = await TryReadSameSceneBoxFallbackAsync(state, settings, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
				}
				IReadOnlyList<BotAction> readOnlyList2 = readOnlyList;
				if (readOnlyList2 != null)
				{
					actions = readOnlyList2;
					_lastDecisionUsedSameSceneBoxFallback = true;
				}
			}
			if (_source.LastReadUsedPipelineContinuation && actions.All((BotAction action) =>
			{
				BotActionType type = action.Type;
				return (uint)type <= 1u;
			}))
			{
				_source.AbandonPipeline(actions.FirstOrDefault()?.Reason ?? "下一步无法映射到当前实体");
				_directInner.RetireUnexecutedActionsForDirectSnapshot();
				return Wait("超强AI2.0 连续方案前置条件不再成立，已停止旧操作并请求最新推荐");
			}
			BotAction[] array = actions.Where((BotAction action) =>
			{
				BotActionType type = action.Type;
				bool flag3 = (uint)type <= 1u;
				return !flag3;
			}).ToArray();
			bool flag2 = false;
			if (array.Length != 0 && !_source.TryValidateAcceptedRecommendation(state, out string error))
			{
				flag2 = array.Length == 1 && _source.TryValidateConfirmedRearrangementContinuation(state, array[0], out error);
				if (!flag2)
				{
					_source.AbandonPipeline(error);
					_directInner.RetireUnexecutedActionsForDirectSnapshot();
					return Wait("超强AI2.0 返回绑定已过期，等待最新账号局面推荐");
				}
			}
			if (flag2)
			{
				Log?.Invoke("超强AI2.0 上一步站位已由原生事件确认；同账号/局号/回合及实体顺序仍匹配，继续完成该站位。");
			}
			IReadOnlyList<BotAction> readOnlyList3 = await TryVetoConflictingRiskySellAsync(state, settings, actions, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			if (readOnlyList3 != null)
			{
				return readOnlyList3;
			}
			_consecutiveDirectFailures = 0;
			_consecutiveNetworkFailures = 0;
			return TrackSubmittedActionsOrPause(GuardDirectChoiceStall(state, LabelDirectActions(actions)));
		}
		catch (NeteaseDirectAuthenticationException)
		{
			_source.AbandonPipeline("鉴权已失效，重新采集后必须获取当前局面的新推荐");
			_directInner.RetireUnexecutedActionsForDirectSnapshot();
			_authentication.BeginRecovery();
			return Wait("超强AI2.0 鉴权已失效，已自动触发共享采集");
		}
		catch (HttpRequestException ex2)
		{
			_source.InvalidateRecommendationAfterFailure();
			_directInner.RetireUnexecutedActionsForDirectSnapshot();
			_consecutiveNetworkFailures++;
			_consecutiveDirectFailures = 0;
			Log?.Invoke($"超强AI2.0 本地网络请求失败；保留当前 UUID 与对局历史，下一脉冲读取最新稳定局面后重试 （网络失败 {_consecutiveNetworkFailures} 次）：{ex2.Message}");
			return Wait("超强AI2.0 本地网络暂不可用，保留长会话并等待下一局面重试");
		}
		catch (Exception ex3) when (!(ex3 is OperationCanceledException))
		{
			_source.InvalidateRecommendationAfterFailure();
			_directInner.RetireUnexecutedActionsForDirectSnapshot();
			_consecutiveDirectFailures++;
			_consecutiveNetworkFailures = 0;
			return Wait("超强AI2.0 推荐读取失败，等待下一次局面重试：" + ex3.Message);
		}
	}

	public void OnActionExecutionSucceeded(BattlegroundsGameState state, BotAction action)
	{
		try
		{
			NeteaseBoxBattlegroundsStrategy executionInner = ((_lastDecisionUsedSameSceneBoxFallback && _sameSceneBoxInner != null) ? _sameSceneBoxInner : ActiveInner);
			_source.NotifyActionExecutionSucceeded(state, action);
			NotifySuccessfulExecutionToLiveInners(state, action, executionInner);
			if (_lastDecisionUsedSameSceneBoxFallback)
			{
				_lastDecisionUsedSameSceneBoxFallback = false;
			}
			if (_sameSceneBoxInner != null)
			{
				_sameSceneBoxInner.RetireUnexecutedActionsForDirectSnapshot();
			}
			if (!_source.PipelineContinuationPending)
			{
				_directInner.RetireUnexecutedActionsForDirectSnapshot();
			}
		}
		finally
		{
			CompleteSubmittedAction(action);
		}
	}

	public void OnActionExecutionFailed(BattlegroundsGameState state, BotAction action, string reason)
	{
		try
		{
			NeteaseBoxBattlegroundsStrategy neteaseBoxBattlegroundsStrategy = ((_lastDecisionUsedSameSceneBoxFallback && _sameSceneBoxInner != null) ? _sameSceneBoxInner : ActiveInner);
			if (_source.TryConfirmBoxActionProgress(action, out string evidence))
			{
				Log?.Invoke("超强AI2.0 已用权威局面纠正 Unity 动画滞后，本次动作按成功推进：" + evidence);
				_source.NotifyActionExecutionSucceeded(state, action);
				NotifySuccessfulExecutionToLiveInners(state, action, neteaseBoxBattlegroundsStrategy);
				_sameSceneBoxInner?.RetireUnexecutedActionsForDirectSnapshot();
				_lastDecisionUsedSameSceneBoxFallback = false;
				return;
			}
			int retiredRearrangements = neteaseBoxBattlegroundsStrategy.Metrics.RetiredRearrangements;
			neteaseBoxBattlegroundsStrategy.OnActionExecutionFailed(state, action, reason);
			_lastDecisionUsedSameSceneBoxFallback = false;
			BotActionType type = action.Type;
			bool flag = (((uint)type <= 1u || type == BotActionType.Concede) ? true : false);
			if (!flag && (action.Type != BotActionType.ReorderBoard || neteaseBoxBattlegroundsStrategy.Metrics.RetiredRearrangements > retiredRearrangements))
			{
				_source.InvalidateRecommendationAfterFailure();
				_source.AbandonPipeline(reason);
				_directInner.RetireUnexecutedActionsForDirectSnapshot();
				Log?.Invoke($"超强AI2.0 动作执行失败，已撤回旧快照；保留当前对局并按最新局面重新请求：{action.Type}: {reason}");
			}
		}
		finally
		{
			CompleteSubmittedAction(action);
		}
	}

	private void NotifySuccessfulExecutionToLiveInners(BattlegroundsGameState state, BotAction action, NeteaseBoxBattlegroundsStrategy executionInner)
	{
		executionInner.OnActionExecutionSucceeded(state, action);
		if (executionInner != _directInner)
		{
			_directInner.OnActionExecutionSucceeded(state, action);
		}
		if (_sameSceneBoxInner != null && executionInner != _sameSceneBoxInner)
		{
			_sameSceneBoxInner.OnActionExecutionSucceeded(state, action);
		}
	}

	private async Task<IReadOnlyList<BotAction>?> TryReadSameSceneBoxFallbackAsync(BattlegroundsGameState state, BotSettings settings, CancellationToken cancellationToken)
	{
		NeteaseBoxBattlegroundsStrategy fallbackInner = _sameSceneBoxInner;
		if (fallbackInner == null)
		{
			return null;
		}
		try
		{
			IReadOnlyList<BotAction> readOnlyList = await fallbackInner.DecideAsync(state, settings with
			{
				EnableNeteaseBoxBattlegroundsAutoRecovery = false
			}, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			if (readOnlyList.All((BotAction action) =>
			{
				BotActionType type = action.Type;
				return (uint)type <= 1u;
			}))
			{
				return null;
			}
			if (!_source.TryAcceptSameSceneBoxFallback(out string error))
			{
				fallbackInner.RetireUnexecutedActionsForDirectSnapshot();
				Log?.Invoke("超强AI2.0 已丢弃盒子备用结果：" + error + "。");
				return null;
			}
			Log?.Invoke("超强AI2.0 直连三条长期会话均拒绝当前局面；已采用同一目标炉石进程的盒子结果，直连拒绝场景的账号/局号/回合/OptionsPacket/局面指纹仍未变化，且盒子目标实体与当前原生 OptionsPacket 前置条件均已校验。");
			return LabelDirectActions(readOnlyList);
		}
		catch (Exception ex) when (!(ex is OperationCanceledException))
		{
			Log?.Invoke("超强AI2.0 同指纹盒子备用暂不可用，保持安全等待：" + ex.Message);
			return null;
		}
	}

	private async Task<IReadOnlyList<BotAction>?> TryReadSameSceneBoxPredictorFallbackAsync(BattlegroundsGameState state, BotSettings settings, CancellationToken cancellationToken)
	{
		if (!_source.TryPublishSameSceneBoxPredictorFallback(state, out string _))
		{
			return null;
		}
		IReadOnlyList<BotAction> actions = await _directInner.DecideAsync(state, settings with
		{
			EnableNeteaseBoxBattlegroundsAutoRecovery = false
		}, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		Log?.Invoke("超强AI2.0 直连三条长期会话均 TypeError；已采用盒子同场景 zq_substep 原包，账号/局号/回合/OptionsPacket/局面指纹、盒子场景签名和目标实体均已校验。");
		return LabelDirectActions(actions);
	}

	private async Task<IReadOnlyList<BotAction>?> TryVetoConflictingRiskySellAsync(BattlegroundsGameState state, BotSettings settings, IReadOnlyList<BotAction> directActions, CancellationToken cancellationToken)
	{
		INeteaseBoxBattlegroundsRecommendationSource sameSceneBoxSource = _sameSceneBoxSource;
		NeteaseBoxBattlegroundsStrategy fallbackInner = _sameSceneBoxInner;
		if (sameSceneBoxSource == null || fallbackInner == null || !directActions.Any((BotAction action) => IsRiskySell(state, action)))
		{
			return null;
		}
		try
		{
			sameSceneBoxSource.RequestAcceleratedScan();
			IReadOnlyList<BotAction> boxActions = await fallbackInner.DecideAsync(state, settings with
			{
				EnableNeteaseBoxBattlegroundsAutoRecovery = false
			}, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			bool flag = TryDescribeRiskySellConflict(state, directActions, boxActions, out string conflict);
			fallbackInner.RetireUnexecutedActionsForDirectSnapshot();
			if (!flag)
			{
				return null;
			}
			_source.AbandonPipeline(conflict);
			_directInner.RetireUnexecutedActionsForDirectSnapshot();
			Log?.Invoke("超强AI2.0 高风险出售已拦截：" + conflict + "；盒子只用于否决，本次不盲执行盒子动作，立即按最新局面重发。");
			return Wait("超强AI2.0 直连与当前盒子建议对高风险出售不一致，已撤回旧操作并请求最新推荐");
		}
		catch (Exception ex) when (!(ex is OperationCanceledException))
		{
			fallbackInner.RetireUnexecutedActionsForDirectSnapshot();
			Log?.Invoke("超强AI2.0 高风险出售盒子复核暂不可用，保留直连完整绑定：" + ex.Message);
			return null;
		}
	}

	internal static bool TryDescribeRiskySellConflict(BattlegroundsGameState state, IReadOnlyList<BotAction> directActions, IReadOnlyList<BotAction> boxActions, out string conflict)
	{
		conflict = "";
		BotAction direct = directActions.FirstOrDefault((BotAction action) =>
		{
			BotActionType type = action.Type;
			bool flag = (uint)type <= 1u;
			return !flag;
		});
		if ((object)direct == null || !IsRiskySell(state, direct))
		{
			return false;
		}
		BotAction botAction = boxActions.FirstOrDefault((BotAction action) =>
		{
			BotActionType type = action.Type;
			return ((uint)(type - 2) <= 8u || type == BotActionType.UseHeroPower) ? true : false;
		});
		if ((object)botAction == null)
		{
			return false;
		}
		if (!TryReadCaptureTime(direct, out var capturedAt) || !TryReadCaptureTime(botAction, out var capturedAt2) || DateTimeOffset.UtcNow - capturedAt2 > TimeSpan.FromSeconds(5.0) || (capturedAt - capturedAt2).Duration() > TimeSpan.FromMilliseconds(2500.0))
		{
			return false;
		}
		if (botAction.Type == direct.Type && string.Equals(botAction.SourceEntityId, direct.SourceEntityId, StringComparison.Ordinal) && string.Equals(botAction.TargetEntityId, direct.TargetEntityId, StringComparison.Ordinal))
		{
			return false;
		}
		BattlegroundsEntity battlegroundsEntity = state.Board.First((BattlegroundsEntity item) => string.Equals(item.EntityId, direct.SourceEntityId, StringComparison.Ordinal));
		conflict = $"直连={DescribeAction(direct)}，盒子={DescribeAction(botAction)}，出售目标={battlegroundsEntity.Name}({battlegroundsEntity.Attack}/{battlegroundsEntity.Health}" + (battlegroundsEntity.IsGolden ? "，金色" : "") + ")";
		return true;
	}

	private static bool IsRiskySell(BattlegroundsGameState state, BotAction action)
	{
		if (action.Type != BotActionType.SellMinion)
		{
			return false;
		}
		BattlegroundsEntity battlegroundsEntity = state.Board.FirstOrDefault((BattlegroundsEntity item) => string.Equals(item.EntityId, action.SourceEntityId, StringComparison.Ordinal));
		if ((object)battlegroundsEntity != null)
		{
			if (!battlegroundsEntity.IsGolden && battlegroundsEntity.Attack + battlegroundsEntity.Health < 12)
			{
				return Math.Max(battlegroundsEntity.Attack, battlegroundsEntity.Health) >= 8;
			}
			return true;
		}
		return false;
	}

	private static string DescribeAction(BotAction action)
	{
		return $"{action.Type}:{action.SourceEntityId ?? "-"}->{action.TargetEntityId ?? "-"}";
	}

	private static bool TryReadCaptureTime(BotAction action, out DateTimeOffset capturedAt)
	{
		capturedAt = default;
		if (action.Parameters.TryGetValue("max1.capturedAtUtcTicks", out string value) && long.TryParse(value, out var result) && result > DateTimeOffset.MinValue.UtcTicks && result <= DateTimeOffset.MaxValue.UtcTicks)
		{
			return (capturedAt = new DateTimeOffset(result, TimeSpan.Zero)) != default(DateTimeOffset);
		}
		return false;
	}

	private async Task TryInitializeSameSceneBoxFallbackAsync(BattlegroundsStrategyRuntimeContext context, CancellationToken cancellationToken)
	{
		Process[] boxProcesses = Array.Empty<Process>();
		try
		{
			boxProcesses = (from process in Process.GetProcessesByName("HSAng")
				where !process.HasExited
				select process).ToArray();
			if (boxProcesses.Length == 1 && NeteaseBoxTargetBinding.IsTargetOverlayLoaded(context.HearthstoneProcessId))
			{
				_sameSceneBoxSource = new NeteaseBoxBattlegroundsRecommendationSource(enableDiagnostics: false, TimeSpan.FromSeconds(3.0));
				_sameSceneBoxInner = new NeteaseBoxBattlegroundsStrategy(enableDiagnostics: false, _sameSceneBoxSource, allowFirstRecruitHeroMissRecovery: true, directAi2AdapterMode: true);
				_sameSceneBoxInner.Log += (string message) =>
				{
					Log?.Invoke("超强AI2.0 盒子备用：" + message);
				};
				await _sameSceneBoxInner.InitializeAsync(context, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
				_source.AttachSameSceneBoxPredictorTap(boxProcesses[0].Id);
				Log?.Invoke("超强AI2.0 已识别同账号盒子：正常路径仍为直连；仅当三条长期会话对当前完整绑定局面均失败时读取盒子备用结果。");
			}
		}
		catch (Exception ex) when (!(ex is OperationCanceledException))
		{
			_sameSceneBoxSource = null;
			_sameSceneBoxInner = null;
			Log?.Invoke("超强AI2.0 未启用盒子备用通道，继续使用三条直连长期会话：" + ex.Message);
		}
		finally
		{
			Process[] array = boxProcesses;
			for (int num = 0; num < array.Length; num++)
			{
				array[num].Dispose();
			}
		}
	}

	private async Task ResumeSharedAuthenticationAsync(CancellationToken token)
	{
		if (_directInitialized)
		{
			await _source.ReloadProfileAsync(token).ConfigureAwait(continueOnCapturedContext: false);
		}
		else
		{
			await _directInner.InitializeAsync(_runtimeContext, token).ConfigureAwait(continueOnCapturedContext: false);
			_directInitialized = true;
		}
		_directInner.RetireUnexecutedActionsForDirectSnapshot();
		ResetRecoveryBackoff();
	}

	private void ResetRecoveryBackoff()
	{
		_consecutiveDirectFailures = 0;
		_consecutiveStalledRecommendations = 0;
	}

	private IReadOnlyList<BotAction> TrackSubmittedActionsOrPause(IReadOnlyList<BotAction> actions)
	{
		if (!actions.Any(IsExecutableAction))
		{
			return actions;
		}
		lock (_actionSubmissionSync)
		{
			if (_actionSubmissionPaused)
			{
				return Wait("超强AI2.0 已暂停提交新操作，等待验收安全结束当前对局");
			}
			if (_submittedActionCount == 0)
			{
				_submittedActionsDrained = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			}
			_submittedActionCount++;
			return actions;
		}
	}

	private void CompleteSubmittedAction(BotAction action)
	{
		if (!IsExecutableAction(action))
		{
			return;
		}
		lock (_actionSubmissionSync)
		{
			if (_submittedActionCount > 0)
			{
				_submittedActionCount--;
				if (_submittedActionCount == 0)
				{
					_submittedActionsDrained.TrySetResult(result: true);
				}
			}
		}
	}

	private static bool IsExecutableAction(BotAction action)
	{
		BotActionType type = action.Type;
		bool flag = (uint)type <= 1u;
		return !flag;
	}

	private static TaskCompletionSource<bool> CreateCompletedDrainSource()
	{
		TaskCompletionSource<bool> taskCompletionSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		taskCompletionSource.TrySetResult(result: true);
		return taskCompletionSource;
	}

	private static IReadOnlyList<BotAction> Wait(string reason)
	{
		return new _003C_003Ez__ReadOnlySingleElementList<BotAction>(new BotAction
		{
			Type = BotActionType.Wait,
			Reason = reason
		});
	}

	private void ForwardLog(string message)
	{
		Log?.Invoke(message.Replace("超强AI ", "超强AI2.0 ", StringComparison.Ordinal).Replace("网易盒子", "网易接口", StringComparison.Ordinal));
	}

	private static bool TryGetRecruitInputWaitReason(BattlegroundsGameState state, out string reason)
	{
		if (ReadBoolTag(state, "unity.turnStartBlockingInput"))
		{
			reason = "超强AI2.0 等待新回合输入解锁和对象就绪";
			return true;
		}
		if (ReadBoolTag(state, "unity.turnStartIndicatorShowing"))
		{
			reason = "超强AI2.0 等待新回合提示动画稳定";
			return true;
		}
		if (ReadBoolTag(state, "unity.turnTimerWaitingForTurnStartManager"))
		{
			reason = "超强AI2.0 等待回合开始管理器完成和对象就绪";
			return true;
		}
		reason = "";
		return false;
	}

	private static bool ReadBoolTag(BattlegroundsGameState state, string key)
	{
		string value;
		bool result = default;
		return (state.Tags.TryGetValue(key, out value) && bool.TryParse(value, out result)) & result;
	}

	private static IReadOnlyList<BotAction> LabelDirectActions(IReadOnlyList<BotAction> actions)
	{
		return actions.Select((BotAction action) =>
		{
			if (action.Reason.StartsWith("超强AI ", StringComparison.Ordinal))
			{
				BotAction botAction = action with { };
				string reason = action.Reason;
				int length = "超强AI ".Length;
				botAction.Reason = "超强AI2.0 " + reason.Substring(length, reason.Length - length);
				return botAction;
			}
			return action;
		}).ToArray();
	}

	private IReadOnlyList<BotAction> GuardDirectChoiceStall(BattlegroundsGameState state, IReadOnlyList<BotAction> actions)
	{
		if (state.Phase != BattlegroundsPhase.Discover || state.DiscoverOptions.Count == 0 || actions.Any((BotAction action) => action.Type != BotActionType.Wait))
		{
			_discoverWaitFingerprint = "";
			_discoverWaitSince = null;
			if (actions.Count != 1 || actions[0].Type != BotActionType.Wait || !actions[0].Reason.Contains("等待操作对象就绪", StringComparison.Ordinal))
			{
				_mappingWaitFingerprint = "";
				_mappingWaitSince = null;
				_consecutiveStalledRecommendations = 0;
				return actions;
			}
			string text = BuildStallFingerprint(state, actions[0].Reason);
			if (!string.Equals(_mappingWaitFingerprint, text, StringComparison.Ordinal))
			{
				_mappingWaitFingerprint = text;
				_mappingWaitSince = DateTimeOffset.UtcNow;
				return actions;
			}
			if (DateTimeOffset.UtcNow - _mappingWaitSince.GetValueOrDefault() < TimeSpan.FromSeconds(10.0))
			{
				return actions;
			}
			Log?.Invoke("超强AI2.0 推荐连续 10 秒无法映射到当前对象；已撤回旧推荐并重发最新局面：" + actions[0].Reason);
			RetryStalledRecommendation("推荐映射连续未落地");
			_mappingWaitSince = DateTimeOffset.UtcNow;
			return Wait("超强AI2.0 推荐映射未落地，保留当前对局并重新请求最新推荐");
		}
		string text2 = BuildStallFingerprint(state, "choice");
		if (!string.Equals(_discoverWaitFingerprint, text2, StringComparison.Ordinal))
		{
			_discoverWaitFingerprint = text2;
			_discoverWaitSince = DateTimeOffset.UtcNow;
			return actions;
		}
		if (DateTimeOffset.UtcNow - _discoverWaitSince.GetValueOrDefault() < TimeSpan.FromSeconds(10.0))
		{
			return actions;
		}
		string text3 = string.Join(",", state.DiscoverOptions.Select((BattlegroundsEntity option) => option.EntityId + "/" + option.CardId));
		Log?.Invoke("超强AI2.0 直连选择连续 10 秒未落地；当前候选 [" + text3 + "]。已撤回旧推荐并重新请求，不会投降。");
		RetryStalledRecommendation("选择推荐连续未落地");
		_discoverWaitSince = DateTimeOffset.UtcNow;
		return Wait("超强AI2.0 选择推荐未落地，保留当前对局并重新请求最新推荐");
	}

	private void RetryStalledRecommendation(string failure)
	{
		_source.InvalidateRecommendationAfterFailure();
		_directInner.RetireUnexecutedActionsForDirectSnapshot();
		_consecutiveStalledRecommendations++;
	}

	private static string BuildStallFingerprint(BattlegroundsGameState state, string reason)
	{
		return string.Join('|', state.MatchId, state.Turn, state.Phase, state.Tags.GetValueOrDefault("unity.optionsPacketId", ""), string.Join(',', state.DiscoverOptions.Select((BattlegroundsEntity entity) => entity.EntityId)), string.Join(',', state.Hand.Select((BattlegroundsEntity entity) => entity.EntityId)), string.Join(',', state.Board.Select((BattlegroundsEntity entity) => entity.EntityId)), string.Join(',', state.Shop.Select((BattlegroundsEntity entity) => entity.EntityId)), reason);
	}
}
