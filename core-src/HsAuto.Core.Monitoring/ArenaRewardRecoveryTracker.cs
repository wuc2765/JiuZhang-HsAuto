using System;
using HsAuto.Core.Automation;

namespace HsAuto.Core.Monitoring;

public sealed class ArenaRewardRecoveryTracker
{
	public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90.0);

	private DateTimeOffset? _startedAt;

	public bool Observe(ArenaNavigationState state, DateTimeOffset now)
	{
		if (state.RewardsVisible)
		{
			DateTimeOffset valueOrDefault = _startedAt.GetValueOrDefault();
			if (!_startedAt.HasValue)
			{
				valueOrDefault = now;
				_startedAt = valueOrDefault;
			}
		}
		else if (state.SceneReady && state.ArenaLandingVisible && !state.RewardListPopupVisible && !state.HasActiveRun)
		{
			_startedAt = null;
		}
		DateTimeOffset? startedAt = _startedAt;
		if (startedAt.HasValue)
		{
			DateTimeOffset valueOrDefault2 = startedAt.GetValueOrDefault();
			return now - valueOrDefault2 >= Timeout;
		}
		return false;
	}
}
