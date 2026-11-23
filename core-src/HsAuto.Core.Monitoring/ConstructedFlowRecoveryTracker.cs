using System;
using System.Threading;
using HsAuto.Core.Automation;
using HsAuto.Core.Models;

namespace HsAuto.Core.Monitoring;

internal sealed class ConstructedFlowRecoveryTracker(bool monitorEntry = true)
{
	internal static readonly TimeSpan EntryTimeout = TimeSpan.FromSeconds(180.0);

	internal static readonly TimeSpan TerminalTimeout = TimeSpan.FromSeconds(60.0);

	private long _startSequence;

	private bool _expectingEntry;

	private bool _entryCompleted;

	private int _gameplayObservations;

	private DateTimeOffset? _entrySince;

	private DateTimeOffset? _matchSince;

	private bool _activeMatchObserved;

	private DateTimeOffset? _terminalSince;

	private PowerLogTerminalState? _terminal;

	private bool _terminalHandled;

	private DateTimeOffset _lastDiagnosticAt;

	private ConstructedPhase _phase;

	private int _turn;

	private string? _recoveryStatus;

	public bool WaitingForTerminal => _terminalSince.HasValue;

	public event Action<string>? Log;

	public void ObserveNavigation(long startSequence, MatchmakingActivityState activity, bool settlementPending, DateTimeOffset now, PowerLogTerminalState? terminal = null)
	{
		if (startSequence != _startSequence)
		{
			_startSequence = startSequence;
			_expectingEntry = startSequence > 0;
			_entryCompleted = false;
			_gameplayObservations = 0;
			_entrySince = (_matchSince = (_terminalSince = null));
			_activeMatchObserved = false;
			_recoveryStatus = null;
			_terminal = terminal ?? _terminal;
			_terminalHandled = true;
		}
		if (settlementPending)
		{
			ObserveSettlement(terminal);
		}
		else if (_expectingEntry && activity == MatchmakingActivityState.TransitioningToGame)
		{
			StartEntry(now);
		}
	}

	public void ObserveState(ConstructedGameState state, PowerLogTerminalState? terminal, DateTimeOffset now)
	{
		_phase = state.Phase;
		_turn = state.Turn;
		ConstructedPhase phase = state.Phase;
		bool flag = (uint)(phase - 2) <= 4u;
		bool flag2 = flag;
		_activeMatchObserved |= flag2;
		if ((object)terminal != null && terminal != _terminal)
		{
			_terminal = terminal;
			_terminalHandled = false;
		}
		if (state.Result != ConstructedGameResult.Unknown || state.Phase == ConstructedPhase.GameOver)
		{
			ObserveSettlement();
			return;
		}
		if ((object)terminal != null && !_terminalHandled)
		{
			if (!_activeMatchObserved && !_entrySince.HasValue && !_terminalSince.HasValue)
			{
				ObserveSettlement(terminal);
				return;
			}
			if (!_terminalSince.HasValue)
			{
				_terminalSince = now;
				_entrySince = null;
				_lastDiagnosticAt = now;
				Log?.Invoke($"权威终局等待开始：日志回合={terminal.Turn}，客户端回合={_turn}，阶段={_phase}，上限60秒。");
			}
			LogWaiting(now);
			return;
		}
		if ((object)terminal == null && _terminalSince.HasValue)
		{
			_terminalSince = (_matchSince = null);
			_terminalHandled = true;
			_entryCompleted = false;
			_gameplayObservations = 0;
			_recoveryStatus = null;
		}
		if (state.Phase == ConstructedPhase.Mulligan)
		{
			DateTimeOffset valueOrDefault = _matchSince.GetValueOrDefault();
			if (!_matchSince.HasValue)
			{
				valueOrDefault = now;
				_matchSince = valueOrDefault;
			}
		}
		flag = !_entryCompleted;
		if (flag)
		{
			bool flag3 = state.Phase == ConstructedPhase.Mulligan;
			if (!flag3)
			{
				bool flag4 = state.Turn == 0;
				if (flag4)
				{
					phase = state.Phase;
					bool flag5 = (uint)(phase - 3) <= 1u;
					flag4 = flag5;
				}
				flag3 = flag4;
			}
			flag = flag3;
		}
		if (flag)
		{
			StartEntry(now);
		}
		flag = state.Turn > 0;
		if (flag)
		{
			phase = state.Phase;
			bool flag3 = (uint)(phase - 3) <= 3u;
			flag = flag3;
		}
		bool flag6 = flag && !TagTrue(state, "unity.hasMulliganConfirmButton") && !TagTrue(state, "unity.isMulliganWaitingForUserInput") && (state.Turn > 1 || state.ManaTotal > 0 || state.CurrentPlayableActions.Count > 0 || state.ChoiceOptions.Count > 0 || state.DiscoverOptions.Count > 0 || HasNativeGameplayStep(state));
		_gameplayObservations = (flag6 ? Math.Min(2, _gameplayObservations + 1) : 0);
		if (!_entryCompleted && _gameplayObservations == 2)
		{
			if (_entrySince.HasValue)
			{
				Log?.Invoke($"入场等待解除：已连续确认有效对局阶段，耗时{Elapsed(now, _entrySince).TotalSeconds:0}秒，客户端回合={_turn}。");
			}
			_entryCompleted = true;
			_expectingEntry = false;
			_entrySince = null;
		}
		LogWaiting(now);
	}

	public void ObserveSettlement(PowerLogTerminalState? terminal = null)
	{
		if (_terminalSince.HasValue)
		{
			Log?.Invoke("权威终局等待解除：客户端已确认结算，交回赛后续局流程。");
		}
		_terminal = terminal ?? _terminal;
		_terminalHandled = true;
		_entryCompleted = true;
		_expectingEntry = false;
		_entrySince = (_matchSince = (_terminalSince = null));
		_activeMatchObserved = false;
		_recoveryStatus = null;
	}

	public bool TryGetRecovery(DateTimeOffset now, int maxMatchMinutes, out string status)
	{
		if (_recoveryStatus == null)
		{
			if (_terminalSince.HasValue && Elapsed(now, _terminalSince) >= TerminalTimeout)
			{
				_recoveryStatus = $"{"权威终局等待超时请求恢复"}：权威终局后已等待60秒，客户端仍为{_phase}/回合{_turn}，日志终局回合={_terminal?.Turn}，重启本账号客户端和脚本";
			}
			else if (_entrySince.HasValue && Elapsed(now, _entrySince) >= EntryTimeout)
			{
				_recoveryStatus = $"{"传统入场超时请求恢复"}：加载或起手已等待{EntryTimeout.TotalSeconds:0}秒，客户端仍为{_phase}/回合{_turn}，重启本账号客户端和脚本";
			}
			else if (!_terminalSince.HasValue && maxMatchMinutes > 0 && _matchSince.HasValue && Elapsed(now, _matchSince) >= TimeSpan.FromMinutes(maxMatchMinutes))
			{
				_recoveryStatus = $"对局超时请求恢复：传统对战从起手换牌已运行 {Elapsed(now, _matchSince).TotalMinutes:0.0} 分钟，达到设置的 {maxMatchMinutes} 分钟";
			}
		}
		status = _recoveryStatus ?? "";
		return _recoveryStatus != null;
	}

	public CancellationTokenSource? CreateDeadline(DateTimeOffset now, int maxMatchMinutes, CancellationToken token)
	{
		DateTimeOffset? dateTimeOffset = _terminalSince?.Add(TerminalTimeout);
		if (_entrySince.HasValue)
		{
			dateTimeOffset = Earlier(dateTimeOffset, _entrySince.Value.Add(EntryTimeout));
		}
		if (!_terminalSince.HasValue && _matchSince.HasValue && maxMatchMinutes > 0)
		{
			dateTimeOffset = Earlier(dateTimeOffset, _matchSince.Value.AddMinutes(maxMatchMinutes));
		}
		if (!dateTimeOffset.HasValue)
		{
			return null;
		}
		CancellationTokenSource cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(token);
		if (dateTimeOffset <= now)
		{
			cancellationTokenSource.Cancel();
		}
		else
		{
			cancellationTokenSource.CancelAfter(dateTimeOffset.Value - now);
		}
		return cancellationTokenSource;
	}

	private void StartEntry(DateTimeOffset now)
	{
		if (monitorEntry && !_entryCompleted && !_entrySince.HasValue && !WaitingForTerminal)
		{
			_entrySince = now;
			_lastDiagnosticAt = now;
			Log?.Invoke($"入场等待开始：客户端阶段={_phase}，回合={_turn}，上限{EntryTimeout.TotalSeconds:0}秒；局面读取与心跳不延长时限。");
		}
	}

	private void LogWaiting(DateTimeOffset now)
	{
		DateTimeOffset? since = _terminalSince ?? _entrySince;
		if (since.HasValue && !(now - _lastDiagnosticAt < TimeSpan.FromSeconds(30.0)))
		{
			_lastDiagnosticAt = now;
			Log?.Invoke($"恢复观察：{(WaitingForTerminal ? "终局动画" : "入场起手")}已等待{Elapsed(now, since).TotalSeconds:0}秒，客户端={_phase}/回合{_turn}，日志终局回合={_terminal?.Turn}。");
		}
	}

	private static bool TagTrue(ConstructedGameState state, string key)
	{
		string value;
		bool result = default;
		return (state.Tags.TryGetValue(key, out value) && bool.TryParse(value, out result)) & result;
	}

	private static bool HasNativeGameplayStep(ConstructedGameState state)
	{
		bool flag = state.Tags.TryGetValue("unity.gameStep", out string value);
		if (flag)
		{
			bool flag2;
			switch (value)
			{
			case "MAIN_BEGIN":
			case "MAIN_READY":
			case "MAIN_START":
			case "MAIN_DRAW":
			case "MAIN_NEXT":
			case "MAIN_ACTION":
			case "MAIN_COMBAT":
			case "MAIN_RESOURCE":
			case "MAIN_START_TRIGGERS":
			case "MAIN_END":
			case "MAIN_CLEANUP":
			case "MAIN_SET_ACTION_STEP_TYPE":
			case "MAIN_PRE_ACTION":
			case "MAIN_POST_ACTION":
				flag2 = true;
				break;
			default:
				flag2 = false;
				break;
			}
			flag = flag2;
		}
		return flag;
	}

	private static TimeSpan Elapsed(DateTimeOffset now, DateTimeOffset? since)
	{
		if (!since.HasValue || !(now > since.Value))
		{
			return TimeSpan.Zero;
		}
		return now - since.Value;
	}

	private static DateTimeOffset Earlier(DateTimeOffset? current, DateTimeOffset next)
	{
		if (!current.HasValue || !(current < next))
		{
			return next;
		}
		return current.Value;
	}
}
