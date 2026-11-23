using System;
using System.Globalization;
using System.IO;

namespace HsAuto.Core.Exporting;

public static class ScheduledAccountBackupWriter
{
	public static string DailyPath(string directory, DateTime localTime)
	{
		return Path.Combine(directory, $"HsAuto-账号备份-{localTime:yyyy-MM-dd}.json");
	}

	public static string Write(byte[] contents, string directory, DateTime localTime)
	{
		Directory.CreateDirectory(directory);
		if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
		{
			throw new IOException("账号备份目录不能是目录链接。");
		}
		string text = DailyPath(directory, localTime);
		string text2 = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
		try
		{
			if (!File.Exists(text))
			{
				using (FileStream fileStream = new FileStream(text2, FileMode.CreateNew, FileAccess.Write, FileShare.None))
				{
					fileStream.Write(contents);
					fileStream.Flush(flushToDisk: true);
				}
				try
				{
					File.Move(text2, text, overwrite: false);
				}
				catch (IOException) when (File.Exists(text))
				{
				}
			}
			DateOnly dateOnly = DateOnly.FromDateTime(localTime).AddDays(-7);
			foreach (string item in Directory.EnumerateFiles(directory, "HsAuto-账号备份-*.json", SearchOption.TopDirectoryOnly))
			{
				string fileNameWithoutExtension = Path.GetFileNameWithoutExtension(item);
				int length = "HsAuto-账号备份-".Length;
				if (DateOnly.TryParseExact(fileNameWithoutExtension.Substring(length, fileNameWithoutExtension.Length - length), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var result) && result < dateOnly && (File.GetAttributes(item) & FileAttributes.ReparsePoint) == 0)
				{
					File.Delete(item);
				}
			}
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
