using System;
using System.IO;

namespace HsAuto.Core.Exporting;

public static class DesktopAccountBackupWriter
{
	public static string DailyPath(string desktop)
	{
		return Path.Combine(desktop, "HsAuto-账号备份.json");
	}

	public static string Write(byte[] contents, string desktop, DateTime localTime, bool daily)
	{
		if (string.IsNullOrWhiteSpace(desktop) || !Directory.Exists(desktop))
		{
			throw new IOException("未找到用户桌面目录。");
		}
		string text = (daily ? DailyPath(desktop) : Path.Combine(desktop, $"HsAuto-账号信息-{localTime:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N").Substring(0, 6)}.json"));
		string text2 = text + "." + Guid.NewGuid().ToString("N") + ".tmp";
		try
		{
			using (FileStream fileStream = new FileStream(text2, FileMode.CreateNew, FileAccess.Write, FileShare.None))
			{
				fileStream.Write(contents);
				fileStream.Flush(flushToDisk: true);
			}
			File.Move(text2, text, daily);
			return text;
		}
		finally
		{
			if (File.Exists(text2))
			{
				File.Delete(text2);
			}
		}
	}
}
