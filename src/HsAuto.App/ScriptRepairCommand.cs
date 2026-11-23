using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using HsAuto.Core.Maintenance;
using HsAuto.Runtime;

namespace HsAuto.App;

internal static class ScriptRepairCommand
{
	private const string Command = "--repair-script";

	internal static void Start(IEnumerable<string> gameRoots)
	{
		string[] array = gameRoots.Where((string root) => !string.IsNullOrWhiteSpace(root)).Select(ScriptRepairFiles.ValidateGameRoot).Distinct(StringComparer.OrdinalIgnoreCase)
			.ToArray();
		string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HsAuto");
		ScriptRepairFiles.EnsureNoRedirectedAncestors(path);
		if (Path.GetFullPath(AppContext.BaseDirectory).StartsWith(Path.GetFullPath(path) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
		{
			throw new InvalidOperationException("请将脚本客户端移出本地 HsAuto 缓存目录后再修复。");
		}
		using Process process = Process.GetCurrentProcess();
		ProcessStartInfo processStartInfo = new ProcessStartInfo(RuntimeImageLauncher.CanonicalExecutablePath)
		{
			UseShellExecute = false,
			CreateNoWindow = true,
			WindowStyle = ProcessWindowStyle.Hidden,
			WorkingDirectory = AppContext.BaseDirectory
		};
		processStartInfo.ArgumentList.Add("--repair-script");
		processStartInfo.ArgumentList.Add(process.Id.ToString(CultureInfo.InvariantCulture));
		processStartInfo.ArgumentList.Add(process.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture));
		string[] array2 = array;
		foreach (string item in array2)
		{
			processStartInfo.ArgumentList.Add(item);
		}
		using (Process.Start(processStartInfo) ?? throw new InvalidOperationException("无法启动修复进程。"))
		{
		}
	}

	internal static bool TryExecute(string[] args, out int exitCode)
	{
		exitCode = 0;
		if (args.Length == 0 || args[0] != "--repair-script")
		{
			return false;
		}
		try
		{
			if (args.Length < 3 || !int.TryParse(args[1], out var result) || result <= 0 || result == Environment.ProcessId || !long.TryParse(args[2], out var result2))
			{
				throw new InvalidOperationException("修复启动参数无效。");
			}
			HashSet<string> hashSet = args.Skip(3).Select(ScriptRepairFiles.ValidateGameRoot).ToHashSet(StringComparer.OrdinalIgnoreCase);
			try
			{
				using Process process = Process.GetProcessById(result);
				if (process.StartTime.ToUniversalTime().Ticks == result2 && !process.WaitForExit(120000))
				{
					throw new IOException("脚本客户端未能退出，已取消修复，请关闭后重试。");
				}
			}
			catch (ArgumentException)
			{
			}
			Process[] processesByName = Process.GetProcessesByName("Hearthstone");
			foreach (Process process2 in processesByName)
			{
				using (process2)
				{
					if (!process2.HasExited)
					{
						string text = process2.MainModule?.FileName;
						if (text == null || !Path.GetFileName(text).Equals("Hearthstone.exe", StringComparison.OrdinalIgnoreCase))
						{
							throw new IOException("无法确认炉石进程身份，已取消修复。");
						}
						hashSet.Add(ScriptRepairFiles.ValidateGameRoot(Path.GetDirectoryName(text)));
						process2.Kill();
						if (!process2.WaitForExit(15000))
						{
							throw new IOException("炉石客户端未能关闭，已取消修复。");
						}
					}
				}
			}
			processesByName = Process.GetProcessesByName("Hearthstone");
			foreach (Process process3 in processesByName)
			{
				using (process3)
				{
					if (!process3.HasExited)
					{
						throw new IOException("仍有炉石客户端运行，请关闭后重新修复。");
					}
				}
			}
			Retry(() =>
			{
				ScriptRepairFiles.CleanConcurrencyRecords(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
			});
			foreach (string root in hashSet)
			{
				Retry(() =>
				{
					ScriptRepairFiles.CleanGameRoot(root);
				});
			}
			RandomizedRuntimeImage.Cleanup(RuntimeImageLauncher.CanonicalExecutablePath, force: false);
			Retry(() =>
			{
				ScriptRepairFiles.CleanLocalData(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
			});
			File.Delete(Path.Combine(AppContext.BaseDirectory, "botsettings.json"));
			using (Process.Start(new ProcessStartInfo(RuntimeImageLauncher.CanonicalExecutablePath)
			{
				UseShellExecute = false,
				WorkingDirectory = AppContext.BaseDirectory,
				WindowStyle = ProcessWindowStyle.Hidden
			}) ?? throw new IOException("清理已完成，但客户端未能重新启动。"))
			{
			}
		}
		catch (Exception ex2)
		{
			exitCode = 1;
			MessageBox.Show("修复未完成：\n\n" + ex2.Message + "\n\n请处理后通过 HsAuto.exe 重新启动。", "一键修复脚本", MessageBoxButtons.OK, MessageBoxIcon.Hand);
		}
		return true;
	}

	private static void Retry(Action action)
	{
		int num = 0;
		while (true)
		{
			try
			{
				action();
				break;
			}
			catch (IOException) when (num < 9)
			{
				Thread.Sleep(500);
			}
			num++;
		}
	}
}
