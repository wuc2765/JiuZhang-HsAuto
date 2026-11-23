namespace HsAuto.UnityBridge;

internal static class AcceptanceConcedeScope
{
	internal static bool Matches(string expectedFormat, string gameType, string nativeFormat, bool spectator)
	{
		bool flag = spectator;
		if (!flag)
		{
			bool flag2 = ((nativeFormat == "FT_STANDARD" || nativeFormat == "FT_WILD") ? true : false);
			flag = !flag2;
		}
		if (flag)
		{
			return false;
		}
		return expectedFormat switch
		{
			"Standard" => gameType == "GT_RANKED" && nativeFormat == "FT_STANDARD", 
			"Wild" => gameType == "GT_RANKED" && nativeFormat == "FT_WILD", 
			"Casual" => gameType == "GT_CASUAL", 
			"Constructed" => (gameType == "GT_RANKED" || gameType == "GT_CASUAL") ? true : false, 
			_ => false, 
		};
	}
}
