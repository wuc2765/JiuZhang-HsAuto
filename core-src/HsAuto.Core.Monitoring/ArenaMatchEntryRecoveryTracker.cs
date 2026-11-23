using System;
using HsAuto.Core.Models;

namespace HsAuto.Core.Monitoring;

public sealed class ArenaMatchEntryRecoveryTracker(TimeSpan timeout)
{
	private long _requestSequence;

	private DateTimeOffset _waitingSince;

	public bool Observe(long requestSequence, ConstructedGameState state, DateTimeOffset now, out TimeSpan elapsed)
	{
		if (requestSequence != _requestSequence)
		{
			_requestSequence = requestSequence;
			_waitingSince = ((requestSequence > 0) ? now : default(DateTimeOffset));
		}
		ConstructedPhase phase = state.Phase;
		bool flag = (uint)(phase - 3) <= 1u;
		bool flag2 = flag;
		flag = state.Result != ConstructedGameResult.Unknown || state.Phase == ConstructedPhase.GameOver || (flag2 && state.Turn > 0);
		if (!flag)
		{
			phase = state.Phase;
			bool flag3 = (uint)(phase - 5) <= 1u;
			flag = flag3;
		}
		if (flag)
		{
			_waitingSince = default;
		}
		else if (((state.Phase == ConstructedPhase.Mulligan) | flag2) && _waitingSince == default(DateTimeOffset))
		{
			_waitingSince = now;
		}
		elapsed = ((_waitingSince == default(DateTimeOffset)) ? TimeSpan.Zero : (now - _waitingSince));
		if (_waitingSince != default(DateTimeOffset))
		{
			return elapsed >= timeout;
		}
		return false;
	}
}
