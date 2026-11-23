using System;

namespace HsAuto.Runtime;

public static class OpponentEmoteReplyPolicy
{
	public const double DefaultMinimumSeconds = 1.1;

	public const double DefaultMaximumSeconds = 2.6;

	public const double MaximumSeconds = 60.0;

	public static string NormalizeType(string value)
	{
		return (value ?? "").Trim().ToUpperInvariant() switch
		{
			"GREETINGS" => "GREETINGS", 
			"WELL_PLAYED" => "WELL_PLAYED", 
			"WOW" => "WOW", 
			"OOPS" => "OOPS", 
			"THREATEN" => "THREATEN", 
			_ => "THANKS", 
		};
	}

	public static double NormalizeSeconds(double value, double fallback)
	{
		if (!double.IsNaN(value) && !double.IsInfinity(value))
		{
			return Math.Max(0.0, Math.Min(60.0, value));
		}
		return fallback;
	}

	public static double NormalizeMaximum(double minimum, double maximum)
	{
		return Math.Max(NormalizeSeconds(minimum, 1.1), NormalizeSeconds(maximum, 2.6));
	}
}
