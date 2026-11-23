using System;
using HsAuto.Core.Configuration;

namespace HsAuto.Core.Automation;

public sealed class ArenaLandingReadyGate
{
	private int _instanceId;

	private ArenaVariant _variant;

	private DateTimeOffset _readySince;

	public bool Observe(ArenaNavigationState state, DateTimeOffset now)
	{
		if (!state.Ready || !state.SceneReady || !state.ArenaLandingVisible || !state.PlayButtonEnabled || state.MatchmakingVisible || state.RewardsVisible || state.RewardListPopupVisible || state.LandingInstanceId == 0)
		{
			_readySince = default;
			return false;
		}
		if (_readySince == default(DateTimeOffset) || _instanceId != state.LandingInstanceId || _variant != state.SelectedVariant)
		{
			_instanceId = state.LandingInstanceId;
			_variant = state.SelectedVariant;
			_readySince = now;
			return false;
		}
		return now - _readySince >= TimeSpan.FromSeconds(2.0);
	}
}
