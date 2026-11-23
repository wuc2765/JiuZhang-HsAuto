namespace HsAuto.UnityBridge;

internal static class BattlegroundsDuosDisplayPolicy
{
	internal static bool Exclude(bool duos, int side, bool teammateZone)
	{
		bool flag = duos;
		if (flag)
		{
			bool flag2 = (((uint)(side - 3) <= 1u || side == 6) ? true : false);
			flag = flag2 | teammateZone;
		}
		return flag;
	}
}
