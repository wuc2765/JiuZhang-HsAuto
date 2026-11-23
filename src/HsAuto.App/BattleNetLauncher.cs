using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace HsAuto.App;

[SupportedOSPlatform("windows")]
internal static class BattleNetLauncher
{
	private static readonly string[] ProcessNames = new string[2] { "Battle.net", "Battle.net Launcher" };

	private static readonly string[] ExecutableNames = new string[2] { "Battle.net.exe", "Battle.net Launcher.exe" };

	public static BattleNetLaunchResult Launch()
	{
		string[] processNames = ProcessNames;
		foreach (string text in processNames)
		{
			Process[] processesByName = Process.GetProcessesByName(text);
			foreach (Process process in processesByName)
			{
				using (process)
				{
					if (!process.HasExited)
					{
						return new BattleNetLaunchResult(Started: false, AlreadyRunning: true, TryGetProcessPath(process) ?? text);
					}
				}
			}
		}
		string text2 = FindExecutable();
		if (text2 != null)
		{
			Process.Start(new ProcessStartInfo
			{
				FileName = text2,
				WorkingDirectory = Path.GetDirectoryName(text2),
				UseShellExecute = true
			})?.Dispose();
			return new BattleNetLaunchResult(Started: true, AlreadyRunning: false, text2);
		}
		try
		{
			Process.Start(new ProcessStartInfo
			{
				FileName = "battlenet://",
				UseShellExecute = true
			})?.Dispose();
			return new BattleNetLaunchResult(Started: true, AlreadyRunning: false, "battlenet://");
		}
		catch (Exception ex) when ((ex is InvalidOperationException || ex is Win32Exception) ? true : false)
		{
			throw new FileNotFoundException("未找到 Battle.net 启动程序或已注册的 battlenet:// 协议。请确认暴雪战网客户端已安装。", ex);
		}
	}

	internal static string? FindExecutable()
	{
		foreach (string item in EnumerateCandidates())
		{
			try
			{
				string fullPath = Path.GetFullPath(item.Trim().Trim('"'));
				if (File.Exists(fullPath) && string.Equals(Path.GetExtension(fullPath), ".exe", StringComparison.OrdinalIgnoreCase))
				{
					return fullPath;
				}
			}
			catch
			{
			}
		}
		return null;
	}

	private static IEnumerable<string> EnumerateCandidates()
	{
		RegistryHive[] array = new RegistryHive[2]
		{
			RegistryHive.LocalMachine,
			RegistryHive.CurrentUser
		};
		RegistryView[] array2;
		foreach (RegistryHive hive in array)
		{
			array2 = new RegistryView[2]
			{
				RegistryView.Registry64,
				RegistryView.Registry32
			};
			foreach (RegistryView view in array2)
			{
				using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view);
				string[] executableNames = ExecutableNames;
				foreach (string text in executableNames)
				{
					using RegistryKey appPath = baseKey.OpenSubKey("SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\App Paths\\" + text);
					foreach (string item in ExpandRegisteredPath(appPath?.GetValue(null)?.ToString()))
					{
						yield return item;
					}
					foreach (string item2 in ExpandRegisteredPath(appPath?.GetValue("Path")?.ToString()))
					{
						yield return item2;
					}
				}
				executableNames = new string[2] { "SOFTWARE\\Blizzard Entertainment\\Battle.net", "SOFTWARE\\Blizzard Entertainment\\Launcher" };
				foreach (string name in executableNames)
				{
					using RegistryKey appPath = baseKey.OpenSubKey(name);
					string[] array3 = new string[4] { "InstallPath", "InstallLocation", "Path", "LauncherPath" };
					foreach (string name2 in array3)
					{
						foreach (string item3 in ExpandRegisteredPath(appPath?.GetValue(name2)?.ToString()))
						{
							yield return item3;
						}
					}
				}
				using (RegistryKey uninstall = baseKey.OpenSubKey("SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall"))
				{
					if (uninstall == null)
					{
						continue;
					}
					executableNames = uninstall.GetSubKeyNames();
					int k = 0;
					while (true)
					{
						if (k < executableNames.Length)
						{
							string name3 = executableNames[k];
							using (RegistryKey appPath = uninstall.OpenSubKey(name3))
							{
								string? text2 = appPath?.GetValue("DisplayName")?.ToString();
								if (text2 != null && text2.Contains("Battle.net", StringComparison.OrdinalIgnoreCase))
								{
									string value = NormalizeDisplayIcon(appPath?.GetValue("DisplayIcon")?.ToString());
									if (!string.IsNullOrWhiteSpace(value))
									{
										foreach (string item4 in ExpandRegisteredPath(value))
										{
											yield return item4;
										}
									}
									foreach (string item5 in ExpandRegisteredPath(appPath?.GetValue("InstallLocation")?.ToString()))
									{
										yield return item5;
									}
								}
							}
							k++;
							continue;
						}
						goto end_IL_00cb;
					}
				}
				end_IL_00cb:;
			}
		}
		array2 = new RegistryView[2]
		{
			RegistryView.Registry64,
			RegistryView.Registry32
		};
		foreach (RegistryView view2 in array2)
		{
			using RegistryKey uninstall = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, view2);
			using RegistryKey baseKey = uninstall.OpenSubKey("battlenet\\shell\\open\\command");
			string text3 = ExtractExecutableFromCommand(baseKey?.GetValue(null)?.ToString());
			if (!string.IsNullOrWhiteSpace(text3))
			{
				yield return text3;
			}
		}
		string folderPath = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
		string folderPath2 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
		foreach (string root in new string[2] { folderPath, folderPath2 }.Distinct(StringComparer.OrdinalIgnoreCase))
		{
			if (!string.IsNullOrWhiteSpace(root))
			{
				yield return Path.Combine(root, "Battle.net", "Battle.net.exe");
				yield return Path.Combine(root, "Battle.net", "Battle.net Launcher.exe");
			}
		}
		DriveInfo[] drives = DriveInfo.GetDrives();
		foreach (DriveInfo drive in drives)
		{
			if (drive.DriveType != DriveType.Fixed || !drive.IsReady)
			{
				continue;
			}
			string[] executableNames = new string[7]
			{
				"Battle.net",
				Path.Combine("Blizzard", "Battle.net"),
				Path.Combine("Games", "Battle.net"),
				Path.Combine("Game", "Battle.net"),
				Path.Combine("GameData", "Battle.net"),
				Path.Combine("Program Files", "Battle.net"),
				Path.Combine("Program Files (x86)", "Battle.net")
			};
			foreach (string root in executableNames)
			{
				string[] array3 = ExecutableNames;
				foreach (string path in array3)
				{
					yield return Path.Combine(drive.RootDirectory.FullName, root, path);
				}
			}
		}
	}

	private static IEnumerable<string> ExpandRegisteredPath(string? value)
	{
		string normalized = Environment.ExpandEnvironmentVariables(NormalizeDisplayIcon(value));
		if (string.IsNullOrWhiteSpace(normalized))
		{
			yield break;
		}
		if (string.Equals(Path.GetExtension(normalized), ".exe", StringComparison.OrdinalIgnoreCase))
		{
			yield return normalized;
			yield break;
		}
		string[] executableNames = ExecutableNames;
		foreach (string path in executableNames)
		{
			yield return Path.Combine(normalized, path);
		}
	}

	internal static string? ExtractExecutableFromCommand(string? command)
	{
		string text = (command ?? "").Trim();
		if (text.Length == 0)
		{
			return null;
		}
		if (text[0] == '"')
		{
			int num = text.IndexOf('"', 1);
			if (num <= 1)
			{
				return null;
			}
			return text.Substring(1, num - 1);
		}
		int num2 = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
		if (num2 < 0)
		{
			return null;
		}
		return text.Substring(0, num2 + 4).Trim();
	}

	private static string NormalizeDisplayIcon(string? value)
	{
		string text = (value ?? "").Trim().Trim('"');
		int num = text.LastIndexOf(',');
		if (num > 0)
		{
			string text2 = text;
			int num2 = num + 1;
			if (int.TryParse(text2.Substring(num2, text2.Length - num2), out var _))
			{
				return text.Substring(0, num).Trim().Trim('"');
			}
		}
		return text;
	}

	private static string? TryGetProcessPath(Process process)
	{
		try
		{
			return process.MainModule?.FileName;
		}
		catch
		{
			return null;
		}
	}
}
