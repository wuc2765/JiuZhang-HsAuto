using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using HsAuto.Core.Configuration;

namespace HsAuto.Core.Automation;

public static class HearthstonePowerLogConfiguration
{
	public static bool RequiredFor(BotSettings settings)
	{
		bool constructedRequired;
		switch (settings.ConstructedStrategyName)
		{
		case "NeteaseNativeConstructed":
		case "NeteaseDirectConstructed":
		case "NeteaseFileConstructed":
			constructedRequired = true;
			break;
		default:
			constructedRequired = false;
			break;
		}
		bool required = constructedRequired;
		if (!required)
		{
			string arenaStrategyName = settings.ArenaStrategyName;
			required = arenaStrategyName == "NeteaseNativeArena" || arenaStrategyName == "NeteaseDirectArena";
		}
		if (!required)
		{
			switch (settings.StrategyName)
			{
			case "NeteaseNativeBattlegrounds":
			case "NeteaseDirectBattlegrounds":
			case "NeteaseNativeBattlegroundsDuos":
				required = true;
				break;
			default:
				required = false;
				break;
			}
		}
		return required;
	}

	public static void EnsureEnabled()
	{
		EnsureEnabled(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Blizzard", "Hearthstone", "log.config"));
	}

	internal static void EnsureEnabled(string path)
	{
		using Mutex mutex = new Mutex(initiallyOwned: false, "Local\\HsAuto.NativePowerLogConfiguration");
		bool flag;
		try
		{
			flag = mutex.WaitOne(TimeSpan.FromSeconds(5.0));
		}
		catch (AbandonedMutexException)
		{
			flag = true;
		}
		if (!flag)
		{
			throw new IOException("炉石日志配置正由其他进程更新。");
		}
		try
		{
			FileInfo fileInfo = new FileInfo(path);
			if (fileInfo.Exists && ((fileInfo.Attributes & FileAttributes.ReparsePoint) != 0 || fileInfo.Length > 65536))
			{
				throw new IOException("炉石日志配置是链接或超过大小限制。");
			}
			string text = (fileInfo.Exists ? AtomicSettingsFile.Read(path) : "");
			string separator = ((text.Contains("\r\n") || text.Length == 0) ? Environment.NewLine : "\n");
			List<string> list = ((text.Length == 0) ? new List<string>() : (from s in text.Split('\n')
				select s.TrimEnd('\r')).ToList());
			int num = list.FindIndex((string s) => s.Trim().Equals("[Power]", StringComparison.OrdinalIgnoreCase));
			if (num < 0)
			{
				num = list.Count;
				list.Add("[Power]");
			}
			int num2 = list.FindIndex(num + 1, (string s) => s.TrimStart().StartsWith('['));
			if (num2 < 0)
			{
				num2 = list.Count;
			}
			(string, string)[] array = new (string, string)[3]
			{
				("LogLevel", "1"),
				("FilePrinting", "True"),
				("Verbose", "True")
			};
			for (int num3 = 0; num3 < array.Length; num3++)
			{
				(string, string) setting = array[num3];
				int num4 = list.FindIndex(num + 1, num2 - num - 1, (string s) => s.Split('=', 2)[0].Trim().Equals(setting.Item1, StringComparison.OrdinalIgnoreCase));
				string text2 = setting.Item1 + "=" + setting.Item2;
				if (num4 < 0)
				{
					list.Insert(num2++, text2);
				}
				else if (!list[num4].Split('=', 2).Last().Trim()
					.Equals(setting.Item2, StringComparison.OrdinalIgnoreCase))
				{
					list[num4] = text2;
				}
			}
			string text3 = string.Join(separator, list);
			if (text3 != text)
			{
				AtomicSettingsFile.Write(path, text3);
			}
		}
		finally
		{
			mutex.ReleaseMutex();
		}
	}
}
