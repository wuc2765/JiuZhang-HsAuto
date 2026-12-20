using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using HsAuto.Core.Configuration;

namespace HsAuto.Core.Maintenance;

public static class ScriptRepairFiles
{
	private static readonly HashSet<string> PreservedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "login-credential.bin", "studio-sync.bin", "gold-studio.bin" };

	private static readonly HashSet<string> PreservedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "email-login-receipts", "studio", "HeiSha", "VeilMind", "arena-ticket-budgets" };

	public static string ValidateGameRoot(string root)
	{
		string text = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
		EnsureNoRedirectedAncestors(text);
		if (!File.Exists(Path.Combine(text, "Hearthstone.exe")))
		{
			throw new InvalidOperationException("炉石目录无效，未找到 Hearthstone.exe，已取消清理。");
		}
		return text;
	}

	public static void CleanGameRoot(string root)
	{
		string path = ValidateGameRoot(root);
		DeleteEntry(Path.Combine(path, "BepInEx"));
		DeleteEntry(Path.Combine(path, "winhttp.dll"));
	}

	public static void CleanLocalData(string localApplicationData)
	{
		string text = Path.Combine(Path.GetFullPath(localApplicationData), "HsAuto");
		EnsureNoRedirectedAncestors(text);
		if (!Directory.Exists(text))
		{
			return;
		}
		HashSet<string> hashSet = HistoricalArchiveRoots(text, out var archivesInRoot);
		bool preserveSettings = PreserveSettings(Path.Combine(text, "botsettings.json"));
		foreach (string item in Directory.EnumerateFileSystemEntries(text))
		{
			string fileName = Path.GetFileName(item);
			if ((!preserveSettings || !fileName.Equals("botsettings.json", StringComparison.OrdinalIgnoreCase)) && ((File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0 || !(Directory.Exists(item) ? hashSet : PreservedFiles).Contains(fileName)) && (!archivesInRoot || (!fileName.StartsWith("hs-", StringComparison.OrdinalIgnoreCase) && !fileName.StartsWith("vm-", StringComparison.OrdinalIgnoreCase)) || !fileName.Contains(".jsonl.gz", StringComparison.OrdinalIgnoreCase)))
			{
				DeleteEntry(item);
			}
		}
	}

	private static bool PreserveSettings(string path)
	{
		if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
		{
			return false;
		}
		JsonObject jsonObject;
		try
		{
			jsonObject = (JsonNode.Parse(AtomicSettingsFile.Read(path)) as JsonObject) ?? new JsonObject();
		}
		catch (JsonException)
		{
			return false;
		}
		JsonObject jsonObject2 = new JsonObject();
		HashSet<string> hashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "DisableBepInExSharedDiskLogging", "AutoClaimRewardTrack", "AutoClaimAchievements", "ShrinkHearthstoneWindowOnLaunch", "EnableDailyRestart", "DailyRestartTime", "EnableWeeklyRestart", "WeeklyRestartDay" };
		foreach (KeyValuePair<string, JsonNode> item in jsonObject)
		{
			if (hashSet.Contains(item.Key))
			{
				jsonObject2[item.Key] = item.Value?.DeepClone();
			}
			if (!item.Key.Equals("AccountModeSettings", StringComparison.OrdinalIgnoreCase) || !(item.Value is JsonObject jsonObject3))
			{
				continue;
			}
			JsonObject jsonObject4 = new JsonObject();
			foreach (KeyValuePair<string, JsonNode> item2 in jsonObject3)
			{
				if (!(item2.Value is JsonObject jsonObject5))
				{
					continue;
				}
				JsonObject jsonObject6 = new JsonObject();
				foreach (KeyValuePair<string, JsonNode> item3 in jsonObject5)
				{
					if (item3.Key.Equals("AutoClaimRewardTrack", StringComparison.OrdinalIgnoreCase) || item3.Key.Equals("AutoClaimAchievements", StringComparison.OrdinalIgnoreCase))
					{
						jsonObject6[item3.Key] = item3.Value?.DeepClone();
					}
				}
				if (jsonObject6.Count > 0)
				{
					jsonObject4[item2.Key] = jsonObject6;
				}
			}
			if (jsonObject4.Count > 0)
			{
				jsonObject2[item.Key] = jsonObject4;
			}
		}
		AtomicSettingsFile.Write(path, jsonObject2.ToJsonString(new JsonSerializerOptions
		{
			WriteIndented = true
		}));
		return true;
	}

	private static HashSet<string> HistoricalArchiveRoots(string root, out bool archivesInRoot)
	{
		archivesInRoot = false;
		HashSet<string> hashSet = new HashSet<string>(PreservedDirectories, StringComparer.OrdinalIgnoreCase);
		string[] array = new string[2] { "HeiSha", "VeilMind" };
		foreach (string path in array)
		{
			string text = Path.Combine(root, path);
			string path2 = Path.Combine(text, "collector.json");
			if (!File.Exists(path2) || (File.GetAttributes(text) & FileAttributes.ReparsePoint) != 0 || (File.GetAttributes(path2) & FileAttributes.ReparsePoint) != 0)
			{
				continue;
			}
			try
			{
				using JsonDocument jsonDocument = JsonDocument.Parse(File.ReadAllBytes(path2));
				if (jsonDocument.RootElement.ValueKind != JsonValueKind.Object)
				{
					continue;
				}
				foreach (JsonProperty item in jsonDocument.RootElement.EnumerateObject())
				{
					if (!item.Name.Equals("OutputDirectory", StringComparison.OrdinalIgnoreCase) || item.Value.ValueKind != JsonValueKind.String)
					{
						continue;
					}
					string text2 = item.Value.GetString();
					if (text2 == null || text2.Length <= 0 || !Path.IsPathFullyQualified(text2))
					{
						continue;
					}
					string relativePath = Path.GetRelativePath(root, text2);
					if (relativePath == ".")
					{
						archivesInRoot = true;
						hashSet.Add("Arena");
						hashSet.Add("carddb");
					}
					else if (!Path.IsPathRooted(relativePath))
					{
						string text3 = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
						if (text3 != "..")
						{
							hashSet.Add(text3);
						}
					}
				}
			}
			catch (JsonException)
			{
			}
			catch (ArgumentException)
			{
			}
		}
		return hashSet;
	}

	public static void CleanConcurrencyRecords(string commonApplicationData)
	{
		string path = Path.Combine(Path.GetFullPath(commonApplicationData), "HsAuto", "Concurrency");
		EnsureNoRedirectedAncestors(path);
		if (!Directory.Exists(path))
		{
			return;
		}
		foreach (FileInfo item in new DirectoryInfo(path).EnumerateFiles())
		{
			if (item.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
			{
				if ((item.Attributes & FileAttributes.ReparsePoint) == 0 && item.IsReadOnly)
				{
					item.IsReadOnly = false;
				}
				item.Delete();
			}
		}
	}

	public static void EnsureNoRedirectedAncestors(string path)
	{
		for (DirectoryInfo directoryInfo = new DirectoryInfo(Path.GetFullPath(path)); directoryInfo != null; directoryInfo = directoryInfo.Parent)
		{
			if (directoryInfo.Exists && (directoryInfo.Attributes & FileAttributes.ReparsePoint) != 0)
			{
				throw new InvalidOperationException("修复目录包含链接或重定向，已取消清理。");
			}
		}
	}

	internal static void DeleteEntry(string path)
	{
		FileAttributes attributes;
		try
		{
			attributes = File.GetAttributes(path);
		}
		catch (FileNotFoundException)
		{
			return;
		}
		catch (DirectoryNotFoundException)
		{
			return;
		}
		if ((attributes & FileAttributes.Directory) != 0)
		{
			if ((attributes & FileAttributes.ReparsePoint) == 0)
			{
				foreach (string item in Directory.EnumerateFileSystemEntries(path))
				{
					DeleteEntry(item);
				}
			}
			Directory.Delete(path, recursive: false);
		}
		else
		{
			if ((attributes & FileAttributes.ReparsePoint) == 0 && (attributes & FileAttributes.ReadOnly) != 0)
			{
				File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
			}
			File.Delete(path);
		}
	}
}
