using System;
using System.Threading;

namespace HsAuto.Core.Bot;

public sealed class PostGameMatchmakingRecoveryTracker
{
	public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5.0);

	private readonly TimeSpan _timeout;

	private DateTimeOffset _gameOverObservedAt = DateTimeOffset.MinValue;

	private long _matchmakingObservationBaseline;

	private long _postGameTransitionProgressBaseline;

	public bool IsWaitingForNextMatch => _gameOverObservedAt != DateTimeOffset.MinValue;

	public DateTimeOffset GameOverObservedAt => _gameOverObservedAt;

	public PostGameMatchmakingRecoveryTracker(TimeSpan? timeout = null)
	{
		_timeout = timeout ?? DefaultTimeout;
		if (_timeout <= TimeSpan.Zero)
		{
			throw new ArgumentOutOfRangeException("timeout");
		}
	}

	public void ObserveGameOver(DateTimeOffset observedAt, long matchmakingObservationSequence, long postGameTransitionProgressSequence = 0L)
	{
		if (!IsWaitingForNextMatch)
		{
			_gameOverObservedAt = observedAt;
			_matchmakingObservationBaseline = matchmakingObservationSequence;
			_postGameTransitionProgressBaseline = postGameTransitionProgressSequence;
		}
	}

	public bool ObservePostGameTransitionProgress(DateTimeOffset observedAt, long postGameTransitionProgressSequence)
	{
		if (!IsWaitingForNextMatch || postGameTransitionProgressSequence <= _postGameTransitionProgressBaseline)
		{
			return false;
		}
		_postGameTransitionProgressBaseline = postGameTransitionProgressSequence;
		_gameOverObservedAt = observedAt;
		return true;
	}

	public bool ObserveNextMatchProgress(bool enteredMatchmakingOrGameplay, long matchmakingObservationSequence)
	{
		if (!IsWaitingForNextMatch || (!enteredMatchmakingOrGameplay && matchmakingObservationSequence <= _matchmakingObservationBaseline))
		{
			return false;
		}
		Reset();
		return true;
	}

	public bool TryGetTimedOutElapsed(DateTimeOffset now, out TimeSpan elapsed)
	{
		elapsed = (IsWaitingForNextMatch ? (now - _gameOverObservedAt) : TimeSpan.Zero);
		if (elapsed < TimeSpan.Zero)
		{
			elapsed = TimeSpan.Zero;
		}
		if (IsWaitingForNextMatch)
		{
			return elapsed >= _timeout;
		}
		return false;
	}

	public bool TryGetRemainingUntilTimeout(DateTimeOffset now, out TimeSpan remaining)
	{
		if (!IsWaitingForNextMatch)
		{
			remaining = TimeSpan.Zero;
			return false;
		}
		TimeSpan timeSpan = now - _gameOverObservedAt;
		if (timeSpan < TimeSpan.Zero)
		{
			timeSpan = TimeSpan.Zero;
		}
		remaining = _timeout - timeSpan;
		if (remaining < TimeSpan.Zero)
		{
			remaining = TimeSpan.Zero;
		}
		return true;
	}

	public CancellationTokenSource? CreateNavigationDeadlineCancellation(DateTimeOffset now, CancellationToken cancellationToken)
	{
		if (!TryGetRemainingUntilTimeout(now, out var remaining))
		{
			return null;
		}
		CancellationTokenSource cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		if (remaining == TimeSpan.Zero)
		{
			cancellationTokenSource.Cancel();
		}
		else
		{
			cancellationTokenSource.CancelAfter(remaining);
		}
		return cancellationTokenSource;
	}

	public void Reset()
	{
		_gameOverObservedAt = DateTimeOffset.MinValue;
		_matchmakingObservationBaseline = 0L;
		_postGameTransitionProgressBaseline = 0L;
	}
}
