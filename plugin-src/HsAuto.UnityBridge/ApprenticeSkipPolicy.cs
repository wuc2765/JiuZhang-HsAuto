namespace HsAuto.UnityBridge;

internal static class ApprenticeSkipPolicy
{
	public static bool CanRequest(bool completed, bool normalPassUnlocked, bool guideActive, bool trackReady, int level, bool rewardsClaimed, bool guideRewardsClaimed, bool canSkipApprentice)
	{
		if (!rewardsClaimed || !guideRewardsClaimed)
		{
			return false;
		}
		if (!completed)
		{
			return (trackReady && level >= 25) & canSkipApprentice;
		}
		return normalPassUnlocked & guideActive;
	}
}
