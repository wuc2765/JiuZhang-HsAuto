using System;
using System.Collections.Generic;
using System.Linq;
using HsAuto.Login;

namespace HsAuto.App;

internal static class DeckImportProfilePolicy
{
	public const string StandardStrategy = "NeteaseBoxConstructed";

	public const string PremiumStrategy = "NeteaseNativeConstructed";

	public static string ResolveStrategy(bool isPremium, bool hasAi30Permission)
	{
		if (isPremium && hasAi30Permission)
		{
			return "NeteaseNativeConstructed";
		}
		return "NeteaseBoxConstructed";
	}

	public static int Apply(LoginCredential account, string format, string name, string strategy)
	{
		if (strategy != "NeteaseBoxConstructed" && strategy != "NeteaseNativeConstructed" && strategy != "NeteaseDirectConstructed")
		{
			throw new ArgumentException("导入卡组策略无效。", "strategy");
		}
		List<LoginSchedulePeriod> list = LoginCredentialStore.GetSchedulePeriods(account).ToList();
		bool multiple = list.Count > 1;
		LoginSchedulePeriod[] array = list.Where((LoginSchedulePeriod p) => !multiple || (p.RunMode == "Constructed" && p.ConstructedFormat == format)).ToArray();
		if (array.Length == 0)
		{
			return 0;
		}
		LoginSchedulePeriod[] array2 = array;
		foreach (LoginSchedulePeriod obj in array2)
		{
			obj.RunMode = "Constructed";
			obj.ConstructedFormat = format;
			obj.ConstructedDeckName = name;
			obj.ConstructedDeckIndex = -1;
			obj.ConstructedStrategyName = strategy;
		}
		account.SchedulePeriods = list;
		if (!multiple)
		{
			account.RunMode = "Constructed";
			account.ConstructedFormat = format;
			account.ConstructedDeckName = name;
			account.ConstructedDeckIndex = -1;
			account.ConstructedStrategyName = strategy;
		}
		return array.Length;
	}
}
