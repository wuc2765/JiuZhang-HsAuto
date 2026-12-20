using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using HsAuto.Runtime;

namespace HsAuto.App;

internal static class RuntimeImageLauncher
{
	private const string RuntimeMarkerArgument = "--hsauto-runtime-image";

	private const string WaitForProcessArgument = "--hsauto-wait-for-pid";

	private const string CleanupWatcherArgument = "--hsauto-cleanup-runtime-image";

	internal static string WindowTitle { get; } = CreateWindowTitle();

	internal static string CanonicalExecutablePath => Path.Combine(AppContext.BaseDirectory, "HsAuto.exe");

	internal static string CreateWindowTitle(string? processPath = null)
	{
		string? fileName = Path.GetFileName(processPath ?? Environment.ProcessPath);
		string text = Path.GetFileNameWithoutExtension(fileName) ?? "";
		if (!RandomizedRuntimeImage.IsRuntimeImageFileName(fileName) || !text.Any(char.IsAsciiDigit))
		{
			return RandomizedRuntimeImage.GenerateCode();
		}
		return text;
	}

	internal static RuntimeImageLaunchPreparation Prepare(string[] args)
	{
		if (!OperatingSystem.IsWindows())
		{
			return new RuntimeImageLaunchPreparation(ShouldExit: false, args, null, null);
		}
		string processPath = Environment.ProcessPath;
		if (string.IsNullOrWhiteSpace(processPath))
		{
			return ExitWithError("无法识别当前客户端进程路径。");
		}
		processPath = Path.GetFullPath(processPath);
		string fullPath = Path.GetFullPath(CanonicalExecutablePath);
		List<string> list = args.ToList();
		int num = list.FindIndex((string argument) => string.Equals(argument, "--hsauto-runtime-image", StringComparison.OrdinalIgnoreCase));
		if (num >= 0)
		{
			if (num + 1 >= list.Count)
			{
				return ExitWithError("随机运行文件缺少启动凭据。");
			}
			string launchToken = list[num + 1];
			list.RemoveRange(num, 2);
			if (!RandomizedRuntimeImage.Validate(fullPath, processPath, launchToken))
			{
				return ExitWithError("随机运行文件身份校验失败，已拒绝启动。");
			}
			if (!TryStartCleanupWatcher(processPath, launchToken, out string error))
			{
				return ExitWithError(error ?? "无法启动随机运行文件退出清理器。");
			}
			return new RuntimeImageLaunchPreparation(ShouldExit: false, list.ToArray(), null, Path.GetFileNameWithoutExtension(processPath));
		}
		if (!string.Equals(processPath, fullPath, StringComparison.OrdinalIgnoreCase))
		{
			return ExitWithError("请通过客户端目录中的 HsAuto.exe 启动程序。");
		}
		if (!TryConsumeWaitForProcessArgument(list, out int processId, out string error2))
		{
			return ExitWithError(error2 ?? "重启等待参数无效。");
		}
		if (processId > 0 && !WaitForProcessExit(processId, TimeSpan.FromMinutes(2.0)))
		{
			return ExitWithError("旧客户端未能在两分钟内退出，已取消重新启动。");
		}
		RandomizedRuntimeImage.Cleanup(fullPath, force: false);
		RuntimeImageCreation runtimeImageCreation;
		try
		{
			runtimeImageCreation = RandomizedRuntimeImage.Create(fullPath);
		}
		catch (Exception ex)
		{
			return ExitWithError("创建随机进程名失败：" + ex.Message);
		}
		try
		{
			ProcessStartInfo processStartInfo = new ProcessStartInfo
			{
				FileName = runtimeImageCreation.RuntimePath,
				WorkingDirectory = AppContext.BaseDirectory,
				UseShellExecute = false
			};
			processStartInfo.ArgumentList.Add("--hsauto-runtime-image");
			processStartInfo.ArgumentList.Add(runtimeImageCreation.LaunchToken);
			foreach (string item in list)
			{
				processStartInfo.ArgumentList.Add(item);
			}
			Process.Start(processStartInfo)?.Dispose();
			return new RuntimeImageLaunchPreparation(ShouldExit: true, Array.Empty<string>(), null, runtimeImageCreation.Code);
		}
		catch (Exception ex2)
		{
			RandomizedRuntimeImage.Cleanup(fullPath, force: true);
			return ExitWithError("启动随机进程失败：" + ex2.Message);
		}
	}

	internal static void StartCanonicalAfterProcessExit(int processId)
	{
		Process.Start(new ProcessStartInfo
		{
			FileName = CanonicalExecutablePath,
			WorkingDirectory = AppContext.BaseDirectory,
			UseShellExecute = true,
			WindowStyle = ProcessWindowStyle.Hidden,
			ArgumentList = 
			{
				"--hsauto-wait-for-pid",
				processId.ToString(CultureInfo.InvariantCulture)
			}
		})?.Dispose();
	}

	private static bool TryStartCleanupWatcher(string runtimePath, string launchToken, out string? error)
	{
		// 自动更新器已移除；随机运行文件由下次启动时的
		// RandomizedRuntimeImage.Cleanup(...) 统一清理。
		_ = runtimePath;
		_ = launchToken;
		error = null;
		return true;
	}

	private static bool TryConsumeWaitForProcessArgument(List<string> arguments, out int processId, out string? error)
	{
		processId = 0;
		error = null;
		int num = arguments.FindIndex((string argument) => string.Equals(argument, "--hsauto-wait-for-pid", StringComparison.OrdinalIgnoreCase));
		if (num < 0)
		{
			return true;
		}
		if (num + 1 >= arguments.Count || !int.TryParse(arguments[num + 1], out processId) || processId <= 0 || processId == Environment.ProcessId)
		{
			error = "重启等待进程参数无效。";
			return false;
		}
		arguments.RemoveRange(num, 2);
		return true;
	}

	private static bool WaitForProcessExit(int processId, TimeSpan timeout)
	{
		try
		{
			using Process process = Process.GetProcessById(processId);
			return process.WaitForExit((int)timeout.TotalMilliseconds);
		}
		catch (ArgumentException)
		{
			return true;
		}
		catch
		{
			return false;
		}
	}

	private static RuntimeImageLaunchPreparation ExitWithError(string message)
	{
		return new RuntimeImageLaunchPreparation(ShouldExit: true, Array.Empty<string>(), message, null);
	}
}
