using System;

namespace HsAuto.Core.Strategy;

public static class BattlegroundsDuosStrategyCatalog
{
	public const string BuiltIn = "BuiltInBattlegroundsDuos";

	public const string Native = "NeteaseNativeBattlegroundsDuos";

	public const string BuiltInLabel = "内置双人";

	public const string NativeLabel = "AI3.0 双人";

	public static bool IsDuos(string? value)
	{
		switch (value)
		{
		case "BuiltInBattlegroundsDuos":
		case "NeteaseNativeBattlegroundsDuos":
		case "内置双人":
		case "AI3.0 双人":
			return true;
		default:
			return false;
		}
	}

	public static string Normalize(string? value)
	{
		if (string.Equals(value, "NeteaseNativeBattlegroundsDuos", StringComparison.OrdinalIgnoreCase) || string.Equals(value, "AI3.0 双人", StringComparison.OrdinalIgnoreCase) || string.Equals(value, "NeteaseNativeBattlegrounds", StringComparison.OrdinalIgnoreCase) || string.Equals(value, "超强AI3.0", StringComparison.OrdinalIgnoreCase))
		{
			return "NeteaseNativeBattlegroundsDuos";
		}
		return "BuiltInBattlegroundsDuos";
	}

	public static string Display(string? value)
	{
		if (Normalize(value) == "NeteaseNativeBattlegroundsDuos")
		{
			return "AI3.0 双人";
		}
		return "内置双人";
	}
}
