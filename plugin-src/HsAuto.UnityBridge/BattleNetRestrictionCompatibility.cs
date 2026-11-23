using System;
using HsAuto.Login;

namespace HsAuto.UnityBridge;

internal static class BattleNetRestrictionCompatibility
{
	internal const string Namespace = "Blizzard.GameService.SDK.Client.Integration.";

	internal static bool TryClassify(object feature, object featureEvent, object error, out string state, out int code, out string name)
	{
		state = "";
		code = 0;
		name = "";
		if (!IsNativeEnum(feature, "BnetFeature") || feature.ToString() != "Auth" || !IsNativeEnum(featureEvent, "BnetFeatureEvent") || featureEvent.ToString() != "Auth_Logon" || !IsNativeEnum(error, "BattleNetErrors"))
		{
			return false;
		}
		long num = Convert.ToInt64(error);
		if (num < 0 || num > int.MaxValue)
		{
			return false;
		}
		code = (int)num;
		name = error.ToString();
		return GameAccountRestrictionClassifier.TryClassify(code, name, out state);
	}

	private static bool IsNativeEnum(object value, string typeName)
	{
		if (value != null && value.GetType().IsEnum)
		{
			return value.GetType().FullName == "Blizzard.GameService.SDK.Client.Integration." + typeName;
		}
		return false;
	}
}
