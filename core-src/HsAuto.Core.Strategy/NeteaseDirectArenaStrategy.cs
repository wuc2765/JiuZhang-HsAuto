using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Automation;
using HsAuto.Core.Configuration;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public sealed class NeteaseDirectArenaStrategy : IConstructedStrategy, IInitializableConstructedStrategy, IConstructedActionExecutionObserver, IAsyncDisposable, INeteaseSharedAuthenticationPreparation
{
	public const string StrategyName = "NeteaseDirectArena";

	public const string DisplayName = "更强AI2.0";

	private readonly NeteaseDirectArenaRecommendationSource _source;

	private readonly NeteaseDirectArenaPlanner _planner;

	private readonly ConstructedMissingOptionsPacketRecovery _missingOptions = new ConstructedMissingOptionsPacketRecovery(TimeProvider.System, "更强AI2.0");

	private readonly ConstructedMulliganSubmissionLatch _mulliganLatch = new ConstructedMulliganSubmissionLatch();

	private readonly NeteaseDirectTurnWinRateCheck _turnWinRateCheck = new NeteaseDirectTurnWinRateCheck();

	private IReadOnlyList<ConstructedAction>? _mulliganPlan;

	private readonly NeteaseDirectAuthenticationSession _authentication = new NeteaseDirectAuthenticationSession();

	private ConstructedStrategyRuntimeContext? _runtimeContext;

	private bool _initialized;

	private NeteaseDirectArenaDraftSource? _draftSource;

	private int _disposed;

	public string Name => "NeteaseDirectArena";

	public event Action<string>? Log;

	public NeteaseDirectArenaStrategy(ArenaVariant variant, NeteaseDirectArenaRecommendationSource? source = null)
	{
		_source = source ?? new NeteaseDirectArenaRecommendationSource(variant);
		_planner = new NeteaseDirectArenaPlanner(_source, enableDiagnostics: false, null, null, requireManaSync: false, enableMissingOptionsRecovery: false);
		_planner.Log += (string message) =>
		{
			Log?.Invoke(message);
		};
		_authentication.Log += (string message) =>
		{
			Log?.Invoke("更强AI2.0 " + message);
		};
	}

	public Task RefreshSharedAuthenticationBeforeMatchAsync(CancellationToken cancellationToken)
	{
		return _authentication.RefreshBeforeMatchAsync(InitializeOrReloadAsync, cancellationToken);
	}

	public void SetArenaVariant(ArenaVariant variant)
	{
		_source.SetArenaVariant(variant);
	}

	public void AttachDraftSource(NeteaseDirectArenaDraftSource source)
	{
		_draftSource = source;
	}

	public async ValueTask DisposeAsync()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0)
		{
			return;
		}
		try
		{
			await _source.DisposeAsync().ConfigureAwait(continueOnCapturedContext: false);
		}
		finally
		{
			_draftSource?.Dispose();
		}
	}

	public async Task InitializeAsync(ConstructedStrategyRuntimeContext context, CancellationToken cancellationToken)
	{
		_runtimeContext = context;
		_source.ConfigureUnityBridge(context.UnityBridgePipeName);
		if (await _authentication.InitializeAsync(context.HearthstoneProcessId, cancellationToken).ConfigureAwait(continueOnCapturedContext: false))
		{
			await InitializeOrReloadAsync(cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		}
	}

	private async Task InitializeOrReloadAsync(CancellationToken token)
	{
		if (_initialized)
		{
			await _source.ReloadProfileAsync(token).ConfigureAwait(continueOnCapturedContext: false);
		}
		else
		{
			await _planner.InitializeAsync(_runtimeContext, token).ConfigureAwait(continueOnCapturedContext: false);
			_initialized = true;
		}
		_mulliganPlan = null;
	}

	public async Task<IReadOnlyList<ConstructedAction>> DecideAsync(ConstructedGameState state, ConstructedSettings settings, CancellationToken cancellationToken)
	{
		bool flag = !_authentication.Ready;
		if (flag)
		{
			flag = !(await _authentication.TryResumeAsync(InitializeOrReloadAsync, cancellationToken).ConfigureAwait(continueOnCapturedContext: false));
		}
		if (flag)
		{
			return Wait("正在自动采集共享鉴权，等待恢复");
		}
		ConstructedSettings winRateSettings = ArenaWinRateSettings(settings);
		_source.SetTurnWinRateCaptureEnabled(NeteaseDirectTurnWinRateCheck.IsEligible(state, winRateSettings));
		_source.UpdateGameState(state);
		ConstructedAction constructedAction = _turnWinRateCheck.ObserveDraw(state, winRateSettings);
		if ((object)constructedAction != null)
		{
			return DecorateFastTiming(new _003C_003Ez__ReadOnlySingleElementList<ConstructedAction>(FormatWinRateAction(constructedAction)));
		}
		if (_mulliganLatch.ObservePhase(state.Phase))
		{
			_mulliganPlan = null;
		}
		if (state.Phase == ConstructedPhase.Mulligan)
		{
			_missingOptions.Reset();
			if (_mulliganLatch.IsSubmitted)
			{
				return Wait("已提交本局起手选择，等待换牌结束");
			}
			if (_mulliganPlan != null)
			{
				return _mulliganPlan;
			}
			if (!ConstructedActionExecutor.IsMulliganStableForExecution(state, fastTiming: true))
			{
				return Wait("等待起手动画、完整卡牌及输入状态稳定");
			}
		}
		if (_missingOptions.LastSuccessfulActionType == ConstructedActionType.ChooseOption && !IsPostChoiceStableForRequest(state))
		{
			return Wait("等待选择结果和新合法选项稳定");
		}
		if (!IsChoiceStableForExecution(state))
		{
			return Wait("等待发现和选择界面稳定");
		}
		int optionsPacketId = ((state.Tags.TryGetValue("unity.optionsPacketId", out string value) && int.TryParse(value, out var result)) ? result : 0);
		ConstructedAction constructedAction2 = _missingOptions.TryCreateRecoveryAction(state, optionsPacketId);
		if ((object)constructedAction2 != null)
		{
			return DecorateFastTiming(new _003C_003Ez__ReadOnlySingleElementList<ConstructedAction>(constructedAction2));
		}
		try
		{
			IReadOnlyList<ConstructedAction> actions = await _planner.DecideAsync(state, settings with
			{
				EnableNeteaseBoxAutoRecovery = false,
				EnableNeteaseStallConcedeProtection = false,
				EnableNeteaseBoxLowWinRateAutoConcede = false
			}, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			if (NeteaseDirectTurnWinRateCheck.IsEligible(state, winRateSettings))
			{
				double? recommendedPercent = _source.ReadAttachedWinRate(state);
				if (recommendedPercent.HasValue || actions.Any((ConstructedAction action) => action.Type != ConstructedActionType.Wait))
				{
					ConstructedAction constructedAction3 = await _turnWinRateCheck.CheckAsync(state, winRateSettings, recommendedPercent, (CancellationToken token) => _source.ReadTurnStartWinRateAsync(state, token), (string message) =>
					{
						Log?.Invoke(message.Replace("最强AI2.0", "更强AI2.0", StringComparison.Ordinal));
					}, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
					if ((object)constructedAction3 != null)
					{
						return DecorateFastTiming(new _003C_003Ez__ReadOnlySingleElementList<ConstructedAction>(FormatWinRateAction(constructedAction3)));
					}
				}
			}
			IReadOnlyList<ConstructedAction> readOnlyList = DecorateFastTiming(actions);
			if (state.Phase == ConstructedPhase.Mulligan && readOnlyList.Any((ConstructedAction a) => a.Type == ConstructedActionType.ConfirmMulligan))
			{
				_mulliganPlan = readOnlyList;
			}
			return readOnlyList;
		}
		catch (NeteaseDirectAuthenticationException)
		{
			_source.SuspendForAuthenticationRecovery();
			_authentication.BeginRecovery();
			return Wait("共享鉴权暂不可用，已自动触发采集");
		}
	}

	public void OnActionExecutionSucceeded(ConstructedGameState state, ConstructedAction action)
	{
		_missingOptions.NotifyActionExecutionSucceeded(state, action);
		if (action.Type == ConstructedActionType.ConfirmMulligan)
		{
			_mulliganLatch.MarkSubmitted();
		}
		_source.NotifyActionExecutionSucceeded(state, action);
		_planner.OnActionExecutionSucceeded(state, action);
	}

	internal static ConstructedSettings ArenaWinRateSettings(ConstructedSettings settings)
	{
		return settings with
		{
			EnableNeteaseBoxLowWinRateAutoConcede = settings.EnableArenaAi2LowWinRateAutoConcede,
			NeteaseBoxLowWinRateConcedeThresholdPercent = Math.Clamp(settings.ArenaAi2LowWinRateConcedeThresholdPercent, 1, 100)
		};
	}

	private static ConstructedAction FormatWinRateAction(ConstructedAction action)
	{
		return action with
		{
			Reason = action.Reason.Replace("最强AI2.0", "更强AI2.0", StringComparison.Ordinal)
		};
	}

	private static IReadOnlyList<ConstructedAction> Wait(string reason)
	{
		return new _003C_003Ez__ReadOnlySingleElementList<ConstructedAction>(new ConstructedAction
		{
			Type = ConstructedActionType.Wait,
			Reason = "更强AI2.0 " + reason
		});
	}

	private static bool IsPostChoiceStableForRequest(ConstructedGameState state)
	{
		ConstructedPhase phase = state.Phase;
		if ((uint)(phase - 5) <= 1u)
		{
			return true;
		}
		if (state.Phase != ConstructedPhase.LocalTurn)
		{
			return false;
		}
		if (ReadStabilityMs(state, "constructed.phaseStableMs") >= 900 && ReadStabilityMs(state, "constructed.handStableMs") >= 900)
		{
			return ReadStabilityMs(state, "constructed.actionStableMs") >= 900;
		}
		return false;
	}

	private static bool IsChoiceStableForExecution(ConstructedGameState state)
	{
		ConstructedPhase phase = state.Phase;
		if ((uint)(phase - 5) > 1u)
		{
			return true;
		}
		if (state.Tags.ContainsKey("constructed.choiceStableMs"))
		{
			return ReadStabilityMs(state, "constructed.choiceStableMs") >= 500;
		}
		return true;
	}

	private static int ReadStabilityMs(ConstructedGameState state, string tag)
	{
		if (!state.Tags.TryGetValue(tag, out string value) || !int.TryParse(value, out var result))
		{
			return 0;
		}
		return result;
	}

	private static IReadOnlyList<ConstructedAction> DecorateFastTiming(IReadOnlyList<ConstructedAction> actions)
	{
		return actions.Select((ConstructedAction action) => action with
		{
			Parameters = new Dictionary<string, string>(action.Parameters, StringComparer.Ordinal) { ["hsauto.ai2.fastTiming"] = "1" }
		}).ToArray();
	}
}
