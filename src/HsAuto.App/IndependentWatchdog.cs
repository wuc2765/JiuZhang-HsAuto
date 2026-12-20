using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Threading;
using HsAuto.Core.Monitoring;

namespace HsAuto.App;

internal static class IndependentWatchdog
{
	internal static string? Reason(WatchdogHeartbeat h, DateTime now, int timeout, int limit, double hungSeconds)
	{
		if (now - h.UpdatedAtUtc >= TimeSpan.FromSeconds(timeout))
			return "脚本心跳超时";
		if (h.MonitorRepeatedProgress && h.RepeatedProgressCount >= limit)
			return "脚本重复执行同一进度";
		return hungSeconds >= 60 ? "炉石窗口持续无响应" : null;
	}

	internal static void Run(string account, string session, int pid, int timeout, int limit)
	{
		string path = WatchdogHeartbeatStore.GetPath(account);
		using var owner = Process.GetProcessById(pid);
		var started = owner.StartTime.ToUniversalTime();
		var hung = new Stopwatch();
		while (true)
		{
			bool exited = owner.WaitForExit(5000);
			var h = WatchdogHeartbeatStore.Read(path);
			if (h == null || !h.BotRunning || h.AppProcessId != pid || h.SessionId != session || h.AccountId != account || h.UpdatedAtUtc < started)
				return;
			if (exited)
			{
				// Only one monitor relaunches the controller for all active accounts.
				using var gate = new Mutex(true, $"Local\\HsAuto.Restart.{pid}.{started.Ticks}", out bool elected);
				if (!elected)
					return;
				var accounts = Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.json")
					.Select(WatchdogHeartbeatStore.Read)
					.Where(x => x != null && x.BotRunning && x.AppProcessId == pid && x.UpdatedAtUtc >= started)
					.Select(x => x!.AccountId).Distinct().ToArray();
				if (accounts.Length > 0)
				{
					using var launch = Process.Start(new ProcessStartInfo(RuntimeImageLauncher.CanonicalExecutablePath)
					{
						UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory,
						ArgumentList = { "--recover-account", string.Join(",", accounts) }
					});
					Thread.Sleep(10000);
				}
				return;
			}

			var identity = new ManagedClientIdentity(h.HearthstoneProcessId, h.ProcessStartedAtUtcTicks);
			string? reason = null;
			try
			{
				using var game = Process.GetProcessById(identity.ProcessId);
				if (!identity.Matches(game))
					reason = "受管炉石进程已退出";
				else if (game.MainWindowHandle != IntPtr.Zero && !game.Responding)
					hung.Start();
				else
					hung.Reset();
			}
			catch (ArgumentException) { reason = "受管炉石进程已退出"; }
			catch (InvalidOperationException) { reason = "受管炉石进程已退出"; }
			reason ??= Reason(h, DateTime.UtcNow, timeout, limit, hung.Elapsed.TotalSeconds);
			if (reason == null)
				continue;

			var request = new AccountRecoveryRequest(new AccountRecoveryTarget(account, session, identity.ProcessId)
				{ ProcessStartedAtUtcTicks = identity.StartedAtUtcTicks }, reason);
			try
			{
				using var pipe = new NamedPipeClientStream(".", $"HsAuto.Recovery.{pid}", PipeDirection.InOut, PipeOptions.Asynchronous);
				pipe.Connect(5000);
				using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
				using var reader = new StreamReader(pipe, leaveOpen: true);
				writer.WriteLine(request.Serialize());
				string? reply;
				do
				{
					reply = reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(25)).GetAwaiter().GetResult();
				} while (reply == "working");
				if (reply == "ok")
					return;
				File.AppendAllText(Path.ChangeExtension(path, ".log"), $"{DateTime.UtcNow:O} recovery: {reply ?? "disconnected"}\n");
			}
			catch (Exception ex) when (ex is IOException or TimeoutException)
			{
				File.AppendAllText(Path.ChangeExtension(path, ".log"), $"{DateTime.UtcNow:O} {ex.Message}\n");
			}
		}
	}
}
