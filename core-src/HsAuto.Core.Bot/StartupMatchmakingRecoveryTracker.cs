using System;

namespace HsAuto.Core.Bot;

public sealed class StartupMatchmakingRecoveryTracker
{
	public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5.0);

	private readonly TimeSpan _timeout;

	private DateTimeOffset _lastProgressAt;

	private long _progressSequence;

	private bool _matchmakingStarted;

	public bool MatchmakingStarted => _matchmakingStarted;

	public StartupMatchmakingRecoveryTracker(DateTimeOffset startedAt, TimeSpan? timeout = null)
	{
		_lastProgressAt = startedAt;
		_timeout = timeout ?? DefaultTimeout;
		if (_timeout <= TimeSpan.Zero)
		{
			throw new ArgumentOutOfRangeException("timeout");
		}
	}

	public void ObserveMatchmakingStarted()
	{
		_matchmakingStarted = true;
	}

	public void ObservePreMatchProgress(DateTimeOffset observedAt, long progressSequence)
	{
		if (!_matchmakingStarted && progressSequence > _progressSequence)
		{
			_progressSequence = progressSequence;
			if (observedAt > _lastProgressAt)
			{
				_lastProgressAt = observedAt;
			}
		}
	}

	public bool TryGetTimedOutElapsed(DateTimeOffset now, out TimeSpan elapsed)
	{
		elapsed = ((now > _lastProgressAt) ? (now - _lastProgressAt) : TimeSpan.Zero);
		if (!_matchmakingStarted)
		{
			return elapsed >= _timeout;
		}
		return false;
	}
}
