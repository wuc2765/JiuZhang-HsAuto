using System;
using System.IO;
using HsAuto.Core.Maintenance;

namespace HsAuto.App;

internal static class StartupLogMaintenance
{
	internal static readonly TimeSpan Retention = TimeSpan.FromDays(1.0);

	public static LogCleanupResult CleanupApplicationLogs(DateTime utcNow)
	{
		string text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HsAuto");
		return LogRetentionCleaner.Cleanup(text, utcNow - Retention, recursive: false) + ApplicationDataRetentionCleaner.Cleanup(text, utcNow) + LogRetentionCleaner.Cleanup(ApplicationStoragePaths.GetPackageDataPath("logs"), utcNow - Retention, recursive: true);
	}

	public static LogCleanupResult CleanupHearthstoneLogs(string? hearthstoneRoot, DateTime utcNow)
	{
		if (string.IsNullOrWhiteSpace(hearthstoneRoot) || !Directory.Exists(hearthstoneRoot))
		{
			return default;
		}
		DateTime cutoffUtc = utcNow - Retention;
		LogCleanupResult result = LogRetentionCleaner.Cleanup(hearthstoneRoot, cutoffUtc, recursive: false);
		result += LogRetentionCleaner.Cleanup(Path.Combine(hearthstoneRoot, "Logs"), cutoffUtc, recursive: true);
		result += LogRetentionCleaner.Cleanup(Path.Combine(hearthstoneRoot, "BepInEx"), cutoffUtc, recursive: true);
		try
		{
			string[] directories = Directory.GetDirectories(hearthstoneRoot, "webviewsupport.*", SearchOption.TopDirectoryOnly);
			foreach (string directoryPath in directories)
			{
				result += LogRetentionCleaner.Cleanup(directoryPath, cutoffUtc, recursive: true);
			}
		}
		catch
		{
			result += new LogCleanupResult(0, 0L, 1);
		}
		return result;
	}
}
