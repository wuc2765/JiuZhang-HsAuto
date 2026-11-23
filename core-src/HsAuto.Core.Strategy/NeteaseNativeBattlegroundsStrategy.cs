using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Automation;
using HsAuto.Core.Automation.Native;
using HsAuto.Core.Configuration;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public sealed class NeteaseNativeBattlegroundsStrategy : IBattlegroundsStrategy, IInitializableBattlegroundsStrategy, IExclusiveBattlegroundsStrategy, IDirectBattlegroundsStrategy, IDirectBattlegroundsStateRefreshAdvisor, ILatestStateBattlegroundsRefreshAdvisor, IBattlegroundsActionExecutionObserver, IBattlegroundsActionExecutionFailureObserver, IAsyncDisposable, INeteaseSharedAuthenticationPreparation
{
	public const string StrategyName = "NeteaseNativeBattlegrounds";

	public const string DisplayName = "超强AI3.0";

	private readonly NeteaseDirectBattlegroundsRecommendationSource _source;

	private readonly NeteaseDirectBattlegroundsStrategy _inner;

	private readonly Ai3BattlegroundsStateSource _native;

	private readonly Ai3ExchangeJournal? _journal;

	private readonly object _disposeGate = new object();

	private Task? _disposeTask;

	private int _lastPacket;

	private string _lastChoices = "";

	private DateTimeOffset _lastFrameAt;

	public string Name => "NeteaseNativeBattlegrounds";

	public event Action<string>? Log;

	public NeteaseNativeBattlegroundsStrategy()
		: this(null)
	{
	}

	public NeteaseNativeBattlegroundsStrategy(string? acceptanceDirectory)
		: this(acceptanceDirectory, duos: false)
	{
	}

	internal NeteaseNativeBattlegroundsStrategy(string? acceptanceDirectory, bool duos)
	{
		_journal = Ai3ExchangeJournal.OpenForAcceptance(acceptanceDirectory);
		Ai3BattlegroundsStateSource ai3BattlegroundsStateSource = (_native = new Ai3BattlegroundsStateSource(duos));
		_source = new NeteaseDirectBattlegroundsRecommendationSource(ai3BattlegroundsStateSource)
		{
			NativeJournal = _journal
		};
		ai3BattlegroundsStateSource.FrameObserved += (NativeBattlegroundsFrame frame) =>
		{
			if (_journal != null)
			{
				_journal.NativeRead(new Ai3NativeReadTiming(frame.Inputs.CapturedAt, frame.ReadMs, frame.ReadCalls, frame.Inputs.Options?.Id ?? 0));
				int num = frame.Inputs.Options?.Id ?? 0;
				string text = string.Join(',', frame.Inputs.Choices.Select((NativeChoice c) => c.Id));
				if (num != _lastPacket || !(text == _lastChoices) || !(frame.Inputs.CapturedAt - _lastFrameAt < TimeSpan.FromMilliseconds(500.0)))
				{
					_lastPacket = num;
					_lastChoices = text;
					_lastFrameAt = frame.Inputs.CapturedAt;
					_journal.Battlegrounds("bg-native", frame);
				}
			}
		};
		_inner = new NeteaseDirectBattlegroundsStrategy(_source, requiresAuthentication: true);
		_inner.Log += ForwardLog;
	}

	internal BattlegroundsGameState ReadNativeCollaborationState()
	{
		return _native.GetSnapshot().State;
	}

	internal (BattlegroundsGameState State, NeteaseBattlegroundsPowerSnapshot Power) ReadNativeCollaborationSnapshot()
	{
		(BattlegroundsGameState, NeteaseBattlegroundsPowerSnapshot, NativeBattlegroundsFrame) snapshot = _native.GetSnapshot();
		return (State: snapshot.Item1, Power: snapshot.Item2);
	}

	internal void RecordCollaboration(string kind, BattlegroundsGameState state, BotAction action, string? reason = null)
	{
		_journal?.Battlegrounds(kind, new
		{
			State = state,
			Action = action,
			Reason = reason
		});
	}

	internal void InvalidateAfterCollaboration(BattlegroundsGameState? nativeState, BotAction action, bool succeeded)
	{
		_inner.InvalidateAfterDuosCollaboration(nativeState, action, succeeded);
	}

	public Task RefreshSharedAuthenticationBeforeMatchAsync(CancellationToken cancellationToken)
	{
		return _inner.RefreshSharedAuthenticationBeforeMatchAsync(cancellationToken);
	}

	private void ForwardLog(string message)
	{
		Log?.Invoke(message.Replace("超强AI2.0", "超强AI3.0", StringComparison.Ordinal));
	}

	public async Task InitializeAsync(BattlegroundsStrategyRuntimeContext context, CancellationToken cancellationToken)
	{
		_journal?.Battlegrounds("bg-bound", context);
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
	}

	public Task<DirectBattlegroundsStateRefreshProbe> ProbeStateRefreshAsync(BattlegroundsGameState state, CancellationToken token)
	{
		return _inner.ProbeStateRefreshAsync(NativeExecutionState(state), token);
	}

	public async Task<IReadOnlyList<BotAction>> DecideAsync(BattlegroundsGameState state, BotSettings settings, CancellationToken token)
	{
		BotAction[] array = (await _inner.DecideAsync(NativeExecutionState(state), settings, token).ConfigureAwait(continueOnCapturedContext: false)).Select((BotAction a) => a with
		{
			Reason = a.Reason.Replace("超强AI2.0", "超强AI3.0", StringComparison.Ordinal)
		}).ToArray();
		if (array.Any((BotAction a) =>
		{
			BotActionType type = a.Type;
			bool flag = (uint)type <= 1u;
			return !flag;
		}))
		{
			_journal?.Battlegrounds("bg-decided", new
			{
				State = state,
				Actions = array
			});
		}
		return array;
	}

	public void OnActionExecutionSucceeded(BattlegroundsGameState state, BotAction action)
	{
		_journal?.Battlegrounds("bg-executed", new
		{
			State = state,
			Action = action
		});
		_inner.OnActionExecutionSucceeded(NativeExecutionState(state), action);
	}

	public void OnActionExecutionFailed(BattlegroundsGameState state, BotAction action, string reason)
	{
		_journal?.Battlegrounds("bg-execution-failed", new
		{
			State = state,
			Action = action,
			Reason = reason
		});
		_inner.OnActionExecutionFailed(NativeExecutionState(state), action, reason);
	}

	private static BattlegroundsGameState NativeExecutionState(BattlegroundsGameState state)
	{
		return state with
		{
			Tags = new Dictionary<string, string>(state.Tags) { ["hsauto.ai3"] = "True" }
		};
	}

	public Task PauseActionSubmissionAsync(CancellationToken token)
	{
		return _inner.PauseActionSubmissionAsync(token);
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
			Log?.Invoke("超强AI3.0 关闭采集器失败：" + ex2.GetType().Name);
		}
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
		await _source.DisposeAsync().ConfigureAwait(continueOnCapturedContext: false);
		if (_journal != null)
		{
			await _journal.DisposeAsync().ConfigureAwait(continueOnCapturedContext: false);
		}
	}
}
