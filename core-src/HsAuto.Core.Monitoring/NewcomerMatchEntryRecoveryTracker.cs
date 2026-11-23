using System;
using System.Threading;

namespace HsAuto.Core.Monitoring;

public sealed class NewcomerMatchEntryRecoveryTracker(DateTimeOffset startedAt)
{
	public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2.0);

	public const string RecoveryStatus = "新手进局超时请求恢复";

	private DateTimeOffset _lastGameplayAt = startedAt;

	public void ObserveGameplay(DateTimeOffset observedAt)
	{
		if (observedAt > _lastGameplayAt)
		{
			_lastGameplayAt = observedAt;
		}
	}

	public bool TryGetTimedOutElapsed(DateTimeOffset now, out TimeSpan elapsed)
	{
		elapsed = ((now > _lastGameplayAt) ? (now - _lastGameplayAt) : TimeSpan.Zero);
		return elapsed >= Timeout;
	}

	public CancellationTokenSource CreateNavigationDeadlineCancellation(DateTimeOffset now, CancellationToken cancellationToken)
	{
		TryGetTimedOutElapsed(now, out var elapsed);
		CancellationTokenSource cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		if (elapsed >= Timeout)
		{
			cancellationTokenSource.Cancel();
		}
		else
		{
			cancellationTokenSource.CancelAfter(Timeout - elapsed);
		}
		return cancellationTokenSource;
	}
}
