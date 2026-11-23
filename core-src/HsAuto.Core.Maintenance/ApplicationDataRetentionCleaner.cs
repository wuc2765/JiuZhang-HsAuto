using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace HsAuto.Core.Maintenance;

public static class ApplicationDataRetentionCleaner
{
	private static readonly TimeSpan UpdateCacheRetention = TimeSpan.FromDays(1.0);

	private static readonly TimeSpan LastBackupRetention = TimeSpan.FromDays(7.0);

	public static LogCleanupResult Cleanup(string? hsAutoLocalDataRoot, DateTime utcNow)
	{
		if (string.IsNullOrWhiteSpace(hsAutoLocalDataRoot) || !Directory.Exists(hsAutoLocalDataRoot))
		{
			return default;
		}
		string fullPath = Path.GetFullPath(hsAutoLocalDataRoot);
		return CleanupAgedChildren(Path.Combine(fullPath, "UpdateWork"), utcNow - UpdateCacheRetention) + CleanupAgedChildren(Path.Combine(fullPath, "Updater"), utcNow - UpdateCacheRetention) + CleanupBackups(Path.Combine(fullPath, "Backups"), utcNow);
	}

	private static LogCleanupResult CleanupAgedChildren(string parentPath, DateTime cutoffUtc)
	{
		LogCleanupResult result = default;
		foreach (DirectoryInfo item in EnumerateSafeChildDirectories(parentPath, ref result))
		{
			try
			{
				if (item.LastWriteTimeUtc < cutoffUtc)
				{
					result += DeleteDirectory(item, parentPath);
				}
			}
			catch
			{
				result += new LogCleanupResult(0, 0L, 1);
			}
		}
		return result;
	}

	private static LogCleanupResult CleanupBackups(string parentPath, DateTime utcNow)
	{
		LogCleanupResult result = default;
		DirectoryInfo[] array = (from directory in EnumerateSafeChildDirectories(parentPath, ref result)
			orderby directory.LastWriteTimeUtc descending
			select directory).ToArray();
		for (int num = 0; num < array.Length; num++)
		{
			try
			{
				if (num != 0 || !(array[num].LastWriteTimeUtc >= utcNow - LastBackupRetention))
				{
					result += DeleteDirectory(array[num], parentPath);
				}
			}
			catch
			{
				result += new LogCleanupResult(0, 0L, 1);
			}
		}
		return result;
	}

	private static IReadOnlyList<DirectoryInfo> EnumerateSafeChildDirectories(string parentPath, ref LogCleanupResult result)
	{
		if (!Directory.Exists(parentPath))
		{
			return Array.Empty<DirectoryInfo>();
		}
		try
		{
			return (from directory in new DirectoryInfo(parentPath).EnumerateDirectories()
				where (directory.Attributes & FileAttributes.ReparsePoint) == 0
				select directory).ToArray();
		}
		catch
		{
			result += new LogCleanupResult(0, 0L, 1);
			return Array.Empty<DirectoryInfo>();
		}
	}

	private static LogCleanupResult DeleteDirectory(DirectoryInfo directory, string parentPath)
	{
		string a = Path.GetFullPath(parentPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		string text = Path.GetFullPath(directory.FullName).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		string b = Directory.GetParent(text)?.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		if (!string.Equals(a, b, StringComparison.OrdinalIgnoreCase) || string.Equals(a, text, StringComparison.OrdinalIgnoreCase))
		{
			return new LogCleanupResult(0, 0L, 1);
		}
		int num = 0;
		long num2 = 0L;
		try
		{
			foreach (string item in Directory.EnumerateFiles(text, "*", SearchOption.AllDirectories))
			{
				try
				{
					FileInfo fileInfo = new FileInfo(item);
					num++;
					num2 += fileInfo.Length;
				}
				catch
				{
				}
			}
			Directory.Delete(text, recursive: true);
			return new LogCleanupResult(num, num2, 0);
		}
		catch
		{
			return new LogCleanupResult(0, 0L, 1);
		}
	}
}
