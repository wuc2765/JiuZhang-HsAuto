using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Automation;
using HsAuto.Core.Automation.Native;
using HsAuto.Core.Configuration;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public sealed class NeteaseNativeArenaStrategy : IConstructedStrategy, IInitializableConstructedStrategy, IConstructedActionExecutionObserver, IAsyncDisposable, INeteaseSharedAuthenticationPreparation, IConstructedTerminalStateProvider
{
	public const string StrategyName = "NeteaseNativeArena";

	public const string DisplayName = "更强AI3.0";

	private readonly NeteaseDirectRecommendationSource _source;

	private readonly NeteaseDirectConstructedStrategy _inner;

	private readonly object _disposeGate = new object();

	private Task? _disposeTask;

	private NeteaseDirectArenaDraftSource? _draftSource;

	private int _acceptanceConcedeRequested;

	public string Name => "NeteaseNativeArena";

	internal bool HasAuthoritativeGameOver => _source.HasAuthoritativeGameOver;

	PowerLogTerminalState? IConstructedTerminalStateProvider.AuthoritativeTerminalState => _source.AuthoritativeTerminalState;

	public event Action<string>? Log;

	public NeteaseNativeArenaStrategy(ArenaVariant variant)
	{
		_source = new NeteaseDirectRecommendationSource(new Ai3PredictStateSource(Ai3PredictStateSource.CreateArenaHistory()), null, variant);
		_inner = new NeteaseDirectConstructedStrategy(_source, null, requiresAuthentication: true, requireFirstInstruction: true);
		_inner.Log += (string message) =>
		{
			Log?.Invoke(Format(message));
		};
	}

	public Task RefreshSharedAuthenticationBeforeMatchAsync(CancellationToken cancellationToken)
	{
		return _inner.RefreshSharedAuthenticationBeforeMatchAsync(cancellationToken);
	}

	internal void RecordBridgeTiming(UnityBridgeCallTiming timing)
	{
		_source.RecordBridgeTiming(timing);
	}

	public void SetArenaVariant(ArenaVariant variant)
	{
		_source.SetArenaVariant(variant);
	}

	public void AttachDraftSource(NeteaseDirectArenaDraftSource source)
	{
		_draftSource = source;
	}

	public async Task InitializeAsync(ConstructedStrategyRuntimeContext context, CancellationToken cancellationToken)
	{
		try
		{
			await _inner.InitializeAsync(context, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		}
		catch
		{
			await DisposeAsync().ConfigureAwait(continueOnCapturedContext: false);
			throw;
		}
		DisposeWhenStoppedAsync(cancellationToken);
		string environmentVariable = Environment.GetEnvironmentVariable("HSAUTO_AI3_CAPTURE_DIRECTORY");
		if (!string.IsNullOrWhiteSpace(environmentVariable))
		{
			WatchAcceptanceStopAsync(Path.Combine(environmentVariable, "concede.request"), cancellationToken);
		}
	}

	private async Task WatchAcceptanceStopAsync(string path, CancellationToken token)
	{
		try
		{
			using PeriodicTimer timer = new PeriodicTimer(TimeSpan.FromSeconds(1.0));
			while (await timer.WaitForNextTickAsync(token).ConfigureAwait(continueOnCapturedContext: false))
			{
				if (File.Exists(path))
				{
					Interlocked.Exchange(ref _acceptanceConcedeRequested, 1);
					return;
				}
			}
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested)
		{
		}
	}

	private async Task DisposeWhenStoppedAsync(CancellationToken token)
	{
		try
		{
			await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(continueOnCapturedContext: false);
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested)
		{
		}
		try
		{
			await DisposeAsync().ConfigureAwait(continueOnCapturedContext: false);
		}
		catch (Exception ex2)
		{
			Log?.Invoke("更强AI3.0 关闭读取器失败：" + ex2.GetType().Name);
		}
	}

	public async Task<IReadOnlyList<ConstructedAction>> DecideAsync(ConstructedGameState state, ConstructedSettings settings, CancellationToken cancellationToken)
	{
		if (Volatile.Read(in _acceptanceConcedeRequested) != 0 && state.Phase == ConstructedPhase.LocalTurn)
		{
			return new _003C_003Ez__ReadOnlySingleElementList<ConstructedAction>(new ConstructedAction
			{
				Type = ConstructedActionType.Concede,
				Reason = "更强AI3.0 测试停止请求：先安全投降，确认终局后停止测试"
			});
		}
		return (await _inner.DecideAsync(state, NeteaseDirectArenaStrategy.ArenaWinRateSettings(settings) with
		{
			DeckName = ""
		}, cancellationToken).ConfigureAwait(continueOnCapturedContext: false)).Select((ConstructedAction action) =>
		{
			ConstructedAction constructedAction = action with
			{
				Reason = Format(action.Reason)
			};
			IReadOnlyDictionary<string, string> parameters;
			if (action.Type != ConstructedActionType.ConfirmMulligan)
			{
				parameters = action.Parameters;
			}
			else
			{
				IReadOnlyDictionary<string, string> readOnlyDictionary = new Dictionary<string, string>(action.Parameters) { ["hsauto.ai3.auditMulligan"] = "1" };
				parameters = readOnlyDictionary;
			}
			constructedAction.Parameters = parameters;
			return constructedAction;
		}).ToArray();
	}

	public void OnActionExecutionSucceeded(ConstructedGameState state, ConstructedAction action)
	{
		_inner.OnActionExecutionSucceeded(state, action);
	}

	private static string Format(string message)
	{
		return message.Replace("最强AI2.0", "更强AI3.0", StringComparison.Ordinal).Replace("最强AI3.0", "更强AI3.0", StringComparison.Ordinal);
	}

	public ValueTask DisposeAsync()
	{
		lock (_disposeGate)
		{
			return new ValueTask(_disposeTask ?? (_disposeTask = DisposeCoreAsync()));
		}
	}

	private async Task DisposeCoreAsync()
	{
		try
		{
			await _source.DisposeAsync().ConfigureAwait(continueOnCapturedContext: false);
		}
		finally
		{
			_draftSource?.Dispose();
		}
	}
}
