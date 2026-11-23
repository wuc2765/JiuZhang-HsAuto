using System;

namespace HsAuto.Core.Strategy;

public static class ArenaStrategyCatalog
{
	public static string Normalize(string? name)
	{
		string text = name?.Trim();
		if (string.Equals(text, "NeteaseNativeArena", StringComparison.OrdinalIgnoreCase) || string.Equals(text, "更强AI3.0", StringComparison.OrdinalIgnoreCase))
		{
			return "NeteaseNativeArena";
		}
		if (string.Equals(text, "NeteaseDirectArena", StringComparison.OrdinalIgnoreCase) || string.Equals(text, "更强AI2.0", StringComparison.OrdinalIgnoreCase))
		{
			return "NeteaseDirectArena";
		}
		return "NeteaseBoxArena";
	}

	public static string Display(string? name)
	{
		string text = Normalize(name);
		if (text == "NeteaseNativeArena")
		{
			return "更强AI3.0";
		}
		if (text == "NeteaseDirectArena")
		{
			return "更强AI2.0";
		}
		return "更强AI";
	}
}
