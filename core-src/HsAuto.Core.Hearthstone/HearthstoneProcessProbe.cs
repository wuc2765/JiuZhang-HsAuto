using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace HsAuto.Core.Hearthstone;

public static class HearthstoneProcessProbe
{
	public static IReadOnlyList<HearthstoneProcessInfo> FindRunningClients()
	{
		return (from info in Process.GetProcessesByName("Hearthstone").Select(ToInfo)
			orderby info.ProcessId
			select info).ToArray();
	}

	private static HearthstoneProcessInfo ToInfo(Process process)
	{
		string text = null;
		try
		{
			text = process.MainModule?.FileName;
		}
		catch
		{
			text = null;
		}
		return new HearthstoneProcessInfo(process.Id, process.MainWindowTitle, text, !process.HasExited);
	}
}
