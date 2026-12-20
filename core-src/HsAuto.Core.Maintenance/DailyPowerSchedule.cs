using System;
using System.Globalization;
using HsAuto.Core.Configuration;

namespace HsAuto.Core.Maintenance;

public sealed class DailyPowerSchedule
{
	private string? _configuration;

	private DateTime? _restart;

	private DateTime? _shutdown;

	private DayOfWeek? _weeklyRestartDay;

	public static bool TryTime(string? value, out TimeOnly time)
	{
		return TimeOnly.TryParseExact(value, new string[2] { "HH:mm", "HH:mm:ss" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
	}

	public static void Validate(BotSettings settings)
	{
		if (settings.EnableDailyRestart && settings.EnableWeeklyRestart)
		{
			throw new ArgumentException("每日重启与每周重启只能选择一项。");
		}
		if (settings.EnableWeeklyRestart && !Enum.IsDefined(settings.WeeklyRestartDay))
		{
			throw new ArgumentException("请选择有效的每周重启日期。");
		}
		if (settings.EnableDailyRestart && !TryTime(settings.DailyRestartTime, out var time))
		{
			throw new ArgumentException("开启每日重启电脑前，请设置有效时间（HH:mm）。");
		}
		if (settings.EnableDailyShutdown && !TryTime(settings.DailyShutdownTime, out time))
		{
			throw new ArgumentException("开启每日关机前，请设置有效时间（HH:mm）。");
		}
		if (settings.EnableDailyRestart && settings.EnableDailyShutdown && TimeOnly.Parse(settings.DailyRestartTime) == TimeOnly.Parse(settings.DailyShutdownTime))
		{
			throw new ArgumentException("每日重启与关机不能设置在同一时间。");
		}
		if (settings.EnableWeeklyRestart && settings.EnableDailyShutdown && TryTime(settings.DailyShutdownTime, out var time2) && time2 == TimeOnly.MinValue)
		{
			throw new ArgumentException("每周零点重启与每日关机不能设置在同一时间。");
		}
	}

	public bool Configure(BotSettings settings, DateTime now)
	{
		string text = $"{settings.EnableDailyRestart}|{settings.DailyRestartTime}|{settings.EnableWeeklyRestart}|{settings.WeeklyRestartDay}|{settings.EnableDailyShutdown}|{settings.DailyShutdownTime}";
		if (text == _configuration)
		{
			return false;
		}
		_configuration = text;
		_weeklyRestartDay = ((settings.EnableWeeklyRestart && Enum.IsDefined(settings.WeeklyRestartDay)) ? new DayOfWeek?(settings.WeeklyRestartDay) : ((DayOfWeek?)null));
		DayOfWeek? weeklyRestartDay = _weeklyRestartDay;
		_restart = (weeklyRestartDay.HasValue ? NextWeek(weeklyRestartDay.GetValueOrDefault(), now) : Next(settings.EnableDailyRestart, settings.DailyRestartTime, now));
		_shutdown = Next(settings.EnableDailyShutdown, settings.DailyShutdownTime, now);
		return true;
	}

	public DailyPowerAction? Poll(DateTime now)
	{
		bool flag = _restart.HasValue && now >= _restart.Value;
		bool flag2 = _shutdown.HasValue && now >= _shutdown.Value;
		if (!flag && !flag2)
		{
			return null;
		}
		if (flag)
		{
			DayOfWeek? weeklyRestartDay = _weeklyRestartDay;
			_restart = (weeklyRestartDay.HasValue ? NextWeek(weeklyRestartDay.GetValueOrDefault(), now) : (now.Date.AddDays(1.0) + _restart.Value.TimeOfDay));
		}
		if (flag2)
		{
			_shutdown = now.Date.AddDays(1.0) + _shutdown.Value.TimeOfDay;
		}
		return flag2 ? DailyPowerAction.Shutdown : DailyPowerAction.Restart;
	}

	private static DateTime? Next(bool enabled, string time, DateTime now)
	{
		if (!enabled || !TryTime(time, out var time2))
		{
			return null;
		}
		DateTime dateTime = now.Date + time2.ToTimeSpan();
		return (dateTime <= now) ? dateTime.AddDays(1.0) : dateTime;
	}

	private static DateTime NextWeek(DayOfWeek day, DateTime now)
	{
		DateTime dateTime = now.Date.AddDays((day - now.DayOfWeek + 7) % 7);
		if (!(dateTime <= now))
		{
			return dateTime;
		}
		return dateTime.AddDays(7.0);
	}
}
