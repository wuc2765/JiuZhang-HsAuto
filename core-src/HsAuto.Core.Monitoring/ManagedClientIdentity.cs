using System;
using System.ComponentModel;
using System.Diagnostics;

namespace HsAuto.Core.Monitoring;

public sealed record ManagedClientIdentity(int ProcessId, long StartedAtUtcTicks)
{
	public static ManagedClientIdentity Capture(int processId)
	{
		try
		{
			using Process process = Process.GetProcessById(processId);
			if (!process.HasExited && process.ProcessName.Equals("Hearthstone", StringComparison.OrdinalIgnoreCase))
			{
				return new ManagedClientIdentity(processId, process.StartTime.ToUniversalTime().Ticks);
			}
		}
		catch (ArgumentException)
		{
		}
		catch (InvalidOperationException)
		{
		}
		return new ManagedClientIdentity(processId, 0L);
	}

	public bool Matches(Process process)
	{
		if (ProcessId > 0 && process.Id == ProcessId && !process.HasExited && process.ProcessName.Equals("Hearthstone", StringComparison.OrdinalIgnoreCase) && StartedAtUtcTicks > 0)
		{
			return process.StartTime.ToUniversalTime().Ticks == StartedAtUtcTicks;
		}
		return false;
	}

	public bool IsRunning()
	{
		try
		{
			using Process process = Process.GetProcessById(ProcessId);
			return Matches(process);
		}
		catch (ArgumentException)
		{
			return false;
		}
		catch (InvalidOperationException)
		{
			return false;
		}
		catch (Win32Exception)
		{
			return false;
		}
	}
}
