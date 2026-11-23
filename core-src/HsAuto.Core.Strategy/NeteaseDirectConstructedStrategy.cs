using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Automation;
using HsAuto.Core.Configuration;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public sealed class NeteaseDirectConstructedStrategy : IConstructedStrategy, IInitializableConstructedStrategy, IConstructedActionExecutionObserver, INeteaseSharedAuthenticationPreparation
{
	public const string StrategyName = "NeteaseDirectConstructed";

	public const string DisplayName = "最强AI2.0";

	public const string FileStrategyName = "NeteaseFileConstructed";

	public const string FileDisplayName = "最强AI2.1";

	private readonly bool _fileMatch;

	internal const int ChoiceStabilityMs = 500;

	private readonly NeteaseDirectRecommendationSource _source;

	private readonly NeteaseBoxConstructedStrategy _inner;

	private readonly bool _sourceInjected;

	private readonly NeteaseDirectAuthenticationSession _authentication = new NeteaseDirectAuthenticationSession();

	private readonly TimeProvider _timeProvider;

	private readonly ConstructedMissingOptionsPacketRecovery _missingOptionsRecovery;

	private readonly ConstructedMulliganSubmissionLatch _mulliganLatch = new ConstructedMulliganSubmissionLatch();

	private readonly NeteaseDirectTurnWinRateCheck _turnWinRateCheck = new NeteaseDirectTurnWinRateCheck();

	private ConstructedStrategyRuntimeContext? _runtimeContext;

	private bool _directInitialized;

	private IReadOnlyList<ConstructedAction>? _lockedMulliganPlan;

	private string ActiveLabel
	{
		get
		{
			if (!_fileMatch)
			{
				return "最强AI2.0";
			}
			return "最强AI2.1";
		}
	}

	public string Name
	{
		get
		{
			if (!_fileMatch)
			{
				return "NeteaseDirectConstructed";
			}
			return "NeteaseFileConstructed";
		}
	}

	public event Action<string>? Log;

	public static NeteaseDirectConstructedStrategy ForMatchFiles()
	{
		return new NeteaseDirectConstructedStrategy(null, null, requiresAuthentication: true, requireFirstInstruction: true, fileMatch: true);
	}

	public NeteaseDirectConstructedStrategy(NeteaseDirectRecommendationSource? source = null, TimeProvider? timeProvider = null)
		: this(source, timeProvider, source == null)
	{
	}

	internal NeteaseDirectConstructedStrategy(NeteaseDirectRecommendationSource? source, TimeProvider? timeProvider, bool requiresAuthentication, bool requireFirstInstruction = false, bool fileMatch = false)
	{
		_fileMatch = fileMatch;
		_sourceInjected = !requiresAuthentication;
		_source = source ?? new NeteaseDirectRecommendationSource();
		_timeProvider = timeProvider ?? TimeProvider.System;
		_missingOptionsRecovery = new ConstructedMissingOptionsPacketRecovery(_timeProvider, ActiveLabel);
		_inner = new NeteaseBoxConstructedStrategy(_source, enableDiagnostics: false, null, timeProvider, requireManaSync: false, enableMissingOptionsRecovery: false, requireFirstInstruction);
		_inner.Log += (string message) =>
		{
			Log?.Invoke(FormatLog(message));
		};
	}

	public Task RefreshSharedAuthenticationBeforeMatchAsync(CancellationToken cancellationToken)
	{
		if (!_sourceInjected)
		{
			return _authentication.RefreshBeforeMatchAsync(ResumeSharedAuthenticationAsync, cancellationToken);
		}
		return Task.CompletedTask;
	}

	public async Task InitializeAsync(ConstructedStrategyRuntimeContext context, CancellationToken cancellationToken)
	{
		_runtimeContext = context;
		_source.ConfigureUnityBridge(context.UnityBridgePipeName, _fileMatch ? context.HearthstoneProcessId : 0);
		_authentication.Log += (string message) =>
		{
			Log?.Invoke(ActiveLabel + " " + message);
		};
		bool flag = !_sourceInjected;
		if (flag)
		{
			flag = !(await _authentication.InitializeAsync(context.HearthstoneProcessId, cancellationToken).ConfigureAwait(continueOnCapturedContext: false));
		}
		if (!flag)
		{
			await _inner.InitializeAsync(context, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			_directInitialized = true;
		}
	}

	public async Task<IReadOnlyList<ConstructedAction>> DecideAsync(ConstructedGameState state, ConstructedSettings settings, CancellationToken cancellationToken)
	{
		bool flag = !_sourceInjected && !_authentication.Ready;
		if (flag)
		{
			flag = !(await _authentication.TryResumeAsync(ResumeSharedAuthenticationAsync, cancellationToken).ConfigureAwait(continueOnCapturedContext: false));
		}
		if (flag)
		{
			return BuildAuthenticationRecoveryWaitAction(ActiveLabel + " 正在取得共享鉴权", settings.EnableNeteaseStallConcedeProtection);
		}
		try
		{
			return await DecideDirectAsync(state, settings, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		}
		catch (NeteaseDirectAuthenticationException)
		{
			_source.SuspendForAuthenticationRecovery();
			_authentication.BeginRecovery();
			return BuildAuthenticationRecoveryWaitAction(ActiveLabel + " 鉴权已失效，已开始恢复共享会话", settings.EnableNeteaseStallConcedeProtection);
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
			await _inner.InitializeAsync(_runtimeContext, token).ConfigureAwait(continueOnCapturedContext: false);
			_directInitialized = true;
		}
		ResetAfterAuthenticationReload();
	}

	private static IReadOnlyList<ConstructedAction> BuildAuthenticationRecoveryWaitAction(string reason, bool markForRopeProtection)
	{
		return DecorateFastTiming(new _003C_003Ez__ReadOnlySingleElementList<ConstructedAction>(markForRopeProtection ? NeteaseBoxConstructedStrategy.CreateStallWaitAction(reason, "Authentication") : new ConstructedAction
		{
			Type = ConstructedActionType.Wait,
			Reason = reason
		}));
	}

	private async Task<IReadOnlyList<ConstructedAction>> DecideDirectAsync(ConstructedGameState state, ConstructedSettings settings, CancellationToken cancellationToken)
	{
		_source.UpdateDeckName(settings.DeckName);
		_source.SetHumanizedVisualsEnabled(settings.EnableHumanizedVisuals);
		_source.SetAi3BoxSamplingWait(settings.EnableAi3BoxSamplingWait, settings.Ai3BoxSamplingWaitMs);
		_source.SetTurnWinRateCaptureEnabled(NeteaseDirectTurnWinRateCheck.IsEligible(state, settings));
		_source.UpdateGameState(state);
		ConstructedAction constructedAction = _turnWinRateCheck.ObserveDraw(state, settings);
		if ((object)constructedAction != null)
		{
			return DecorateFastTiming(new _003C_003Ez__ReadOnlySingleElementList<ConstructedAction>(constructedAction));
		}
		if (_mulliganLatch.ObservePhase(state.Phase))
		{
			_lockedMulliganPlan = null;
		}
		if (state.Phase == ConstructedPhase.Mulligan)
		{
			_missingOptionsRecovery.Reset();
			if (_mulliganLatch.IsSubmitted)
			{
				return DecorateFastTiming(new _003C_003Ez__ReadOnlySingleElementList<ConstructedAction>(new ConstructedAction
				{
					Type = ConstructedActionType.Wait,
					Reason = ActiveLabel + " 已提交本局起手选择，等待客户端完成换牌"
				}));
			}
			if (_lockedMulliganPlan != null)
			{
				return _lockedMulliganPlan;
			}
			if (!ConstructedActionExecutor.IsMulliganStableForExecution(state, fastTiming: true))
			{
				return DecorateFastTiming(new _003C_003Ez__ReadOnlySingleElementList<ConstructedAction>(new ConstructedAction
				{
					Type = ConstructedActionType.Wait,
					Reason = ActiveLabel + " 等待起手动画、完整卡牌身份、确认按钮和输入状态稳定后再请求换牌"
				}));
			}
		}
		if (_missingOptionsRecovery.LastSuccessfulActionType == ConstructedActionType.ChooseOption && !IsPostChoiceStableForRequest(state))
		{
			return DecorateFastTiming(new _003C_003Ez__ReadOnlySingleElementList<ConstructedAction>(new ConstructedAction
			{
				Type = ConstructedActionType.Wait,
				Reason = ActiveLabel + " 等待选择结果、生成卡牌和新 OptionsPacket 动画稳定后再请求下一步"
			}));
		}
		if (!IsChoiceStableForExecution(state))
		{
			return DecorateFastTiming(new _003C_003Ez__ReadOnlySingleElementList<ConstructedAction>(new ConstructedAction
			{
				Type = ConstructedActionType.Wait,
				Reason = ActiveLabel + " 等待发现候选和选择界面稳定后再执行推荐"
			}));
		}
		int optionsPacketId = ((state.Tags.TryGetValue("unity.optionsPacketId", out string value) && int.TryParse(value, out var result)) ? result : 0);
		ConstructedAction constructedAction2 = _missingOptionsRecovery.TryCreateRecoveryAction(state, optionsPacketId);
		if ((object)constructedAction2 != null)
		{
			return DecorateFastTiming(new _003C_003Ez__ReadOnlySingleElementList<ConstructedAction>(constructedAction2));
		}
		IReadOnlyList<ConstructedAction> actions = await _inner.DecideAsync(state, settings with
		{
			EnableNeteaseBoxAutoRecovery = false
		}, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		double? recommendedPercent = (NeteaseDirectTurnWinRateCheck.IsEligible(state, settings) ? _source.ReadAttachedWinRate(state) : ((double?)null));
		if (NeteaseDirectTurnWinRateCheck.IsEligible(state, settings) && (recommendedPercent.HasValue || actions.Any((ConstructedAction action) => action.Type != ConstructedActionType.Wait)))
		{
			ConstructedAction constructedAction3 = await _turnWinRateCheck.CheckAsync(state, settings, recommendedPercent, (CancellationToken token) => _source.ReadTurnStartWinRateAsync(state, token), (string message) =>
			{
				Log?.Invoke(message);
			}, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			if ((object)constructedAction3 != null)
			{
				return DecorateFastTiming(new _003C_003Ez__ReadOnlySingleElementList<ConstructedAction>(constructedAction3));
			}
		}
		IReadOnlyList<ConstructedAction> readOnlyList = DecorateFastTiming(actions);
		if (state.Phase == ConstructedPhase.Mulligan && readOnlyList.Any((ConstructedAction action) => action.Type == ConstructedActionType.ConfirmMulligan))
		{
			_lockedMulliganPlan = readOnlyList;
		}
		return readOnlyList;
	}

	public void OnActionExecutionSucceeded(ConstructedGameState state, ConstructedAction action)
	{
		_missingOptionsRecovery.NotifyActionExecutionSucceeded(state, action);
		if (action.Type == ConstructedActionType.ConfirmMulligan)
		{
			_mulliganLatch.MarkSubmitted();
		}
		_source.NotifyActionExecutionSucceeded(state, action);
		_inner.OnActionExecutionSucceeded(state, action);
	}

	internal static bool CanDriveExistingBoxForCurrentClient(int targetHearthstoneProcessId)
	{
		if (NeteaseBoxTargetBinding.IsTargetOverlayLoaded(targetHearthstoneProcessId))
		{
			return true;
		}
		Process[] processesByName = Process.GetProcessesByName("Hearthstone");
		try
		{
			int[] array = (from process in processesByName.Where((Process process) =>
				{
					try
					{
						return !process.HasExited;
					}
					catch
					{
						return false;
					}
				})
				select process.Id).ToArray();
			return array.Length == 1 && array[0] == targetHearthstoneProcessId;
		}
		finally
		{
			Process[] array2 = processesByName;
			for (int num = 0; num < array2.Length; num++)
			{
				array2[num].Dispose();
			}
		}
	}

	internal static int? FindSingleRunningBoxProcessId(string expectedExecutablePath)
	{
		string expectedPath = Path.GetFullPath(expectedExecutablePath);
		Process[] processesByName = Process.GetProcessesByName("HSAng");
		try
		{
			Process[] array = processesByName.Where((Process process) =>
			{
				try
				{
					return !process.HasExited && string.Equals(Path.GetFullPath(process.MainModule?.FileName ?? ""), expectedPath, StringComparison.OrdinalIgnoreCase);
				}
				catch
				{
					return false;
				}
			}).ToArray();
			return array.Length switch
			{
				1 => (int?)array[0].Id, 
				0 => null, 
				_ => throw new InvalidOperationException($"最强AI2.0 检测到 {array.Length} 个同路径盒子进程，无法安全采集当前账号参数。"), 
			};
		}
		finally
		{
			Process[] array2 = processesByName;
			for (int num = 0; num < array2.Length; num++)
			{
				array2[num].Dispose();
			}
		}
	}

	private void ResetAfterAuthenticationReload()
	{
		_lockedMulliganPlan = null;
		_missingOptionsRecovery.Reset();
	}

	internal static bool IsPostChoiceStableForRequest(ConstructedGameState state)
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

	internal static bool IsChoiceStableForExecution(ConstructedGameState state)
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

	private string FormatLog(string message)
	{
		return (message ?? "").Replace("最强AI3.0", "__HSAUTO_AI3_NAME__", StringComparison.Ordinal).Replace("最强AI2.0", "__HSAUTO_AI2_NAME__", StringComparison.Ordinal).Replace("最强AI", ActiveLabel, StringComparison.Ordinal)
			.Replace("__HSAUTO_AI2_NAME__", ActiveLabel, StringComparison.Ordinal)
			.Replace("__HSAUTO_AI3_NAME__", "最强AI3.0", StringComparison.Ordinal)
			.Replace("盒子重启", "直连接口重试", StringComparison.Ordinal);
	}
}
