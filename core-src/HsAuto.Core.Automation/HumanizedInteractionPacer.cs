using System;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Automation;

internal sealed class HumanizedInteractionPacer
{
	private readonly HumanizedDelayModel _delayModel;

	private readonly Func<int, CancellationToken, Task> _delayAsync;

	private long _sequence;

	private long? _lastPacedMatchRequest;

	public HumanizedInteractionPacer(HumanizedDelayModel? delayModel = null, Func<int, CancellationToken, Task>? delayAsync = null)
	{
		_delayModel = delayModel ?? new HumanizedDelayModel();
		_delayAsync = delayAsync ?? ((Func<int, CancellationToken, Task>)((int milliseconds, CancellationToken token) => Task.Delay(milliseconds, token)));
	}

	public async Task<int> DelayAsync(HumanizedActionCategory category, bool enabled, CancellationToken cancellationToken, long? matchRequestSequence = null, TimeSpan preparationTime = default(TimeSpan))
	{
		if (!enabled)
		{
			return 0;
		}
		cancellationToken.ThrowIfCancellationRequested();
		bool queue = matchRequestSequence.HasValue && (category == HumanizedActionCategory.MatchStart || category == HumanizedActionCategory.PostGameQueue);
		if (queue && _lastPacedMatchRequest == matchRequestSequence)
		{
			return 0;
		}
		(int, int) tuple = category switch
		{
			HumanizedActionCategory.MatchStart => (1500, 5000),
			HumanizedActionCategory.PostGameQueue => (3000, 8000),
			HumanizedActionCategory.AccountMutation => (800, 2800),
			HumanizedActionCategory.Choice => (900, 3200),
			_ => (500, 1800),
		};
		int item = tuple.Item1;
		int item2 = tuple.Item2;
		long value = Interlocked.Increment(ref _sequence);
		double preparationFraction = queue ? Math.Clamp(preparationTime.TotalMilliseconds / (double)item, 0.0, 1.0) : 0.0;
		int delayMs = _delayModel.NextDelayMs(category, $"interaction-{value}", item, item2, preparationFraction < 0.5, -1.5 * preparationFraction);
		await _delayAsync(delayMs, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		if (queue)
		{
			_lastPacedMatchRequest = matchRequestSequence;
		}
		return delayMs;
	}
}
