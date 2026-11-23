using System;
using System.Globalization;

namespace HsAuto.App;

internal static class ScheduleRangeValue
{
	public static bool TryParse(string? value, out string start, out string end)
	{
		string[] array = (value ?? "").Split('|', StringSplitOptions.TrimEntries);
		if (array.Length != 2)
		{
			array = (value ?? "").Split('—', StringSplitOptions.TrimEntries);
		}
		start = ((array.Length != 0) ? Normalize(array[0]) : "00:00:00");
		end = ((array.Length > 1) ? Normalize(array[1]) : "00:00:00");
		if (array.Length == 2 && IsValid(array[0]))
		{
			return IsValid(array[1]);
		}
		return false;
	}

	public static string Normalize(string? value)
	{
		if (!TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var result) || !(result >= TimeSpan.Zero) || !(result < TimeSpan.FromDays(1.0)))
		{
			return "00:00:00";
		}
		return result.ToString("hh\\:mm\\:ss", CultureInfo.InvariantCulture);
	}

	private static bool IsValid(string? value)
	{
		if (TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var result) && result >= TimeSpan.Zero)
		{
			return result < TimeSpan.FromDays(1.0);
		}
		return false;
	}
}
