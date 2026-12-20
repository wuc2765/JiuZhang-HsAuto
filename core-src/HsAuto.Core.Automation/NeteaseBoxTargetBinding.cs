using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Automation;

public static class NeteaseBoxTargetBinding
{
	private static readonly TimeSpan TargetOverlayTimeout = TimeSpan.FromMinutes(3.0);

	private static readonly TimeSpan ConfirmedHelperTargetTimeout = TimeSpan.FromMinutes(3.0);

	private static readonly string[] OverlayModuleNames = new string[2] { "heart_overlay_x64.dll", "heart_overlay.dll" };

	public static NeteaseBoxTargetBindingState Evaluate(int targetProcessId, IReadOnlyCollection<NeteaseBoxHearthstoneProcess> clients)
	{
		NeteaseBoxHearthstoneProcess neteaseBoxHearthstoneProcess = clients.FirstOrDefault((NeteaseBoxHearthstoneProcess client) => client.ProcessId == targetProcessId);
		if ((object)neteaseBoxHearthstoneProcess == null)
		{
			return NeteaseBoxTargetBindingState.TargetMissing;
		}
		if (neteaseBoxHearthstoneProcess.HasOverlay)
		{
			return NeteaseBoxTargetBindingState.AlreadyBound;
		}
		if (clients.Count == 1)
		{
			return NeteaseBoxTargetBindingState.CanBindAsNewestClient;
		}
		long num = clients.Max((NeteaseBoxHearthstoneProcess client) => client.StartTimeUtcTicks);
		if (neteaseBoxHearthstoneProcess.StartTimeUtcTicks <= 0 || num <= 0 || neteaseBoxHearthstoneProcess.StartTimeUtcTicks != num)
		{
			return NeteaseBoxTargetBindingState.TargetIsNotNewestClient;
		}
		return NeteaseBoxTargetBindingState.CanBindAsNewestClient;
	}

	public static NeteaseBoxTargetBindingState Inspect(int targetProcessId)
	{
		IReadOnlyList<NeteaseBoxHearthstoneProcess> clients = SnapshotLiveClients();
		return Evaluate(targetProcessId, clients);
	}

	public static bool CanRestartBoxWithoutClientRestart(NeteaseBoxTargetBindingState state)
	{
		if ((uint)(state - 1) <= 1u)
		{
			return true;
		}
		return false;
	}

	public static bool IsNewestLiveClient(int targetProcessId)
	{
		IReadOnlyList<NeteaseBoxHearthstoneProcess> readOnlyList = SnapshotLiveClients();
		NeteaseBoxHearthstoneProcess neteaseBoxHearthstoneProcess = readOnlyList.FirstOrDefault((NeteaseBoxHearthstoneProcess client) => client.ProcessId == targetProcessId);
		if ((object)neteaseBoxHearthstoneProcess != null && (readOnlyList.Count == 1 || (neteaseBoxHearthstoneProcess.StartTimeUtcTicks > 0 && readOnlyList.Max((NeteaseBoxHearthstoneProcess client) => client.StartTimeUtcTicks) > 0)))
		{
			return neteaseBoxHearthstoneProcess.StartTimeUtcTicks == readOnlyList.Max((NeteaseBoxHearthstoneProcess client) => client.StartTimeUtcTicks);
		}
		return false;
	}

	public static void ValidateTargetClient(int targetProcessId, string strategyLabel)
	{
		switch (Inspect(targetProcessId))
		{
		case NeteaseBoxTargetBindingState.AlreadyBound:
		case NeteaseBoxTargetBindingState.CanBindAsNewestClient:
			break;
		case NeteaseBoxTargetBindingState.TargetIsNotNewestClient:
			throw new InvalidOperationException($"{strategyLabel}尚未绑定目标炉石 PID={targetProcessId}，且该客户端不是最近启动的炉石。" + "为避免盒子误绑其他账号，已停止初始化；请只重启需要使用盒子策略的目标账号客户端后重试，其他账号无需关闭。");
		default:
			throw new InvalidOperationException($"{strategyLabel}找不到当前账号的目标炉石 PID={targetProcessId}。");
		}
	}

	public static bool IsTargetOverlayLoaded(int targetProcessId)
	{
		try
		{
			using Process process = Process.GetProcessById(targetProcessId);
			return IsHearthstone(process) && HasOverlay(process);
		}
		catch
		{
			return false;
		}
	}

	public static async Task<int?> WaitForRecentHelperTargetAsync(string boxExecutablePath, DateTime boxStartedAtLocal, CancellationToken cancellationToken)
	{
		if (string.IsNullOrWhiteSpace(boxExecutablePath))
		{
			return null;
		}
		string directoryName = Path.GetDirectoryName(boxExecutablePath);
		if (string.IsNullOrWhiteSpace(directoryName))
		{
			return null;
		}
		string helperLogPath = Path.Combine(directoryName, "heart_helper.log");
		if (!File.Exists(helperLogPath))
		{
			return null;
		}
		DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(15.0);
		while (DateTimeOffset.UtcNow < deadline)
		{
			cancellationToken.ThrowIfCancellationRequested();
			int? result = TryReadRecentHelperTarget(helperLogPath, boxStartedAtLocal.AddSeconds(-5.0));
			if (result.HasValue)
			{
				return result;
			}
			await Task.Delay(500, cancellationToken);
		}
		return null;
	}

	public static async Task WaitForTargetOverlayAsync(int targetProcessId, string strategyLabel, CancellationToken cancellationToken)
	{
		await WaitForTargetOverlayAsync(targetProcessId, strategyLabel, TargetOverlayTimeout, cancellationToken);
	}

	public static async Task WaitForTargetOverlayAsync(int targetProcessId, string strategyLabel, TimeSpan timeout, CancellationToken cancellationToken)
	{
		if (timeout <= TimeSpan.Zero)
		{
			throw new ArgumentOutOfRangeException("timeout");
		}
		DateTimeOffset deadline = DateTimeOffset.UtcNow + timeout;
		while (DateTimeOffset.UtcNow < deadline)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (IsTargetOverlayLoaded(targetProcessId))
			{
				return;
			}
			await Task.Delay(1000, cancellationToken);
		}
		throw new TimeoutException($"{strategyLabel}在 {timeout.TotalSeconds:0} 秒内未绑定当前账号炉石 PID={targetProcessId}。" + "为避免读取其他账号的盒子推荐，已停止该账号的盒子策略。");
	}

	public static async Task WaitForConfirmedHelperTargetAsync(string installationDirectory, int targetProcessId, CancellationToken cancellationToken)
	{
		string expectedExecutable = Path.GetFullPath(Path.Combine(installationDirectory, "HSAng.exe"));
		DateTimeOffset deadline = DateTimeOffset.UtcNow + ConfirmedHelperTargetTimeout;
		while (DateTimeOffset.UtcNow < deadline)
		{
			cancellationToken.ThrowIfCancellationRequested();
			Process[] processesByName = Process.GetProcessesByName("HSAng");
			try
			{
				Process[] array = processesByName.Where((Process p) => !SafeHasExited(p)).ToArray();
				if (array.Length > 1)
				{
					throw new InvalidOperationException("检测到多个盒子进程，已取消传说补丁后的匹配。");
				}
				if (array.Length == 1)
				{
					Process process = array[0];
					if (!string.Equals(process.MainModule?.FileName, expectedExecutable, StringComparison.OrdinalIgnoreCase))
					{
						throw new InvalidOperationException("运行中的盒子目录与补丁目录不一致，已取消匹配。");
					}
					int? num = TryReadRecentHelperTarget(Path.Combine(installationDirectory, "heart_helper.log"), process.StartTime.AddSeconds(-1.0));
					if (num.HasValue && num != targetProcessId)
					{
						throw new InvalidOperationException($"盒子实际绑定 PID={num}，与本账号 PID={targetProcessId} 不一致。");
					}
					if (num == targetProcessId && IsTargetOverlayLoaded(targetProcessId))
					{
						return;
					}
				}
			}
			finally
			{
				Process[] array2 = processesByName;
				for (int num2 = 0; num2 < array2.Length; num2++)
				{
					array2[num2].Dispose();
				}
			}
			await Task.Delay(1000, cancellationToken);
		}
		throw new TimeoutException("传说补丁安装后未能确认盒子重新绑定本账号，已停止匹配，请检查盒子后重试。");
	}

	private static IReadOnlyList<NeteaseBoxHearthstoneProcess> SnapshotLiveClients()
	{
		Process[] processesByName = Process.GetProcessesByName("Hearthstone");
		try
		{
			return (from process in processesByName
				where !SafeHasExited(process)
				select new NeteaseBoxHearthstoneProcess(process.Id, SafeStartTimeUtcTicks(process), HasOverlay(process))).ToArray();
		}
		finally
		{
			Process[] array = processesByName;
			for (int num = 0; num < array.Length; num++)
			{
				array[num].Dispose();
			}
		}
	}

	private static bool HasOverlay(Process process)
	{
		try
		{
			return ((IEnumerable)process.Modules).Cast<ProcessModule>().Any((ProcessModule module) => OverlayModuleNames.Contains(module.ModuleName, StringComparer.OrdinalIgnoreCase));
		}
		catch
		{
			return false;
		}
	}

	internal static int? TryReadRecentHelperTarget(string helperLogPath, DateTime notBeforeLocal, int? expectedTargetProcessId = null)
	{
		try
		{
			using FileStream fileStream = new FileStream(helperLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			int num = (int)Math.Min(fileStream.Length, 262144L);
			if (num <= 0)
			{
				return null;
			}
			fileStream.Seek(-num, SeekOrigin.End);
			byte[] array = new byte[num];
			fileStream.ReadExactly(array);
			string[] array2 = Encoding.UTF8.GetString(array).Split(new char[2] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
			for (int num2 = array2.Length - 1; num2 >= 0; num2--)
			{
				string text = array2[num2];
				int num3 = text.IndexOf("start inject, target pid ", StringComparison.OrdinalIgnoreCase);
				if (num3 >= 0)
				{
					int num4 = text.IndexOf(']');
					if (text.Length < 3 || text[0] != '[' || num4 <= 1 || !DateTime.TryParse(text.Substring(1, num4 - 1), out var result) || result < notBeforeLocal)
					{
						return null;
					}
					string text2 = text;
					int num5 = num3 + "start inject, target pid ".Length;
					if (!int.TryParse(text2.Substring(num5, text2.Length - num5).Trim().TrimEnd('.'), out var result2) || result2 <= 0)
					{
						return null;
					}
					if (!expectedTargetProcessId.HasValue || expectedTargetProcessId.Value == result2)
					{
						return result2;
					}
				}
			}
		}
		catch
		{
		}
		return null;
	}

	private static bool IsHearthstone(Process process)
	{
		try
		{
			return !process.HasExited && string.Equals(process.ProcessName, "Hearthstone", StringComparison.OrdinalIgnoreCase);
		}
		catch
		{
			return false;
		}
	}

	private static bool SafeHasExited(Process process)
	{
		try
		{
			return process.HasExited;
		}
		catch
		{
			return true;
		}
	}

	private static long SafeStartTimeUtcTicks(Process process)
	{
		try
		{
			return process.StartTime.ToUniversalTime().Ticks;
		}
		catch
		{
			return 0L;
		}
	}
}
