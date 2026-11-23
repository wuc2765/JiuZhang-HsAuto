using System.IO;
using System.Linq;
using System.Text.Json;
using HsAuto.Core.Maintenance;

namespace HsAuto.Core.Monitoring;

public static class WatchdogHeartbeatStore
{
	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
	{
		WriteIndented = false
	};

	public static string GetPath(string accountId)
	{
		string text = string.Concat((accountId ?? "").Where(char.IsLetterOrDigit));
		if (string.IsNullOrWhiteSpace(text))
		{
			text = "unknown";
		}
		string packageDataPath = ApplicationStoragePaths.GetPackageDataPath("runtime", "watchdog", text + ".json");
		ApplicationStoragePaths.MigrateFileIfNeeded(Path.Combine(ApplicationStoragePaths.LegacyLocalDataDirectory, "watchdog", text + ".json"), packageDataPath);
		return packageDataPath;
	}

	public static void Write(WatchdogHeartbeat heartbeat)
	{
		string path = GetPath(heartbeat.AccountId);
		string directoryName = Path.GetDirectoryName(path);
		if (!string.IsNullOrEmpty(directoryName))
		{
			Directory.CreateDirectory(directoryName);
		}
		string text = path + ".tmp";
		File.WriteAllText(text, JsonSerializer.Serialize(heartbeat, JsonOptions));
		File.Move(text, path, overwrite: true);
	}

	public static WatchdogHeartbeat? Read(string path)
	{
		try
		{
			return File.Exists(path) ? JsonSerializer.Deserialize<WatchdogHeartbeat>(File.ReadAllText(path), JsonOptions) : null;
		}
		catch
		{
			return null;
		}
	}

	public static void Delete(string accountId)
	{
		string path = GetPath(accountId);
		if (File.Exists(path))
		{
			File.Delete(path);
		}
		string path2 = path + ".tmp";
		if (File.Exists(path2))
		{
			File.Delete(path2);
		}
	}
}
