using System;
using System.IO;
using System.Linq;

namespace HsAuto.Core.Maintenance;

public static class LegacyRuntimeDirectoryCleanup
{
	private static readonly int[] LegacyPatches = new int[11]
	{
		51, 56, 59, 60, 61, 62, 63, 64, 65, 66,
		67
	};

	public static LegacyRuntimeCleanupResult Cleanup(string gameRoot)
	{
		string text = ScriptRepairFiles.ValidateGameRoot(gameRoot);
		int num = 0;
		int num2 = 0;
		int num3 = 0;
		foreach (int value in LegacyPatches)
		{
			string fullPath = Path.GetFullPath(Path.Combine(text, $".hsauto-runtime-0.9.{value}"));
			if (!string.Equals(Path.GetDirectoryName(fullPath), text, StringComparison.OrdinalIgnoreCase))
			{
				throw new InvalidOperationException("旧运行目录不在已验证的炉石目录内。");
			}
			try
			{
				if (Directory.Exists(fullPath))
				{
					ScriptRepairFiles.EnsureNoRedirectedAncestors(fullPath);
					if (TryDeleteJournal(fullPath))
					{
						num++;
					}
					else
					{
						num2++;
					}
				}
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
			{
				num3++;
			}
		}
		return new LegacyRuntimeCleanupResult(num, num2, num3);
	}

	private static bool TryDeleteJournal(string path)
	{
		if (!Directory.EnumerateFileSystemEntries(path).Any())
		{
			Directory.Delete(path, recursive: false);
			return true;
		}
		string path2 = Path.Combine(path, "lock");
		if (!IsRegularFile(path2))
		{
			return false;
		}
		using (new FileStream(path2, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete))
		{
			string[] fileSystemEntries = Directory.GetFileSystemEntries(path);
			foreach (string path3 in fileSystemEntries)
			{
				string fileName = Path.GetFileName(path3);
				FileAttributes attributes = File.GetAttributes(path3);
				if ((attributes & FileAttributes.ReparsePoint) != 0)
				{
					return false;
				}
				if (fileName != "previous" || (attributes & FileAttributes.Directory) == 0)
				{
					if ((fileName != "lock" && fileName != "complete") || (attributes & FileAttributes.Directory) != 0)
					{
						return false;
					}
				}
			}
			string path4 = Path.Combine(path, "complete");
			string path5 = Path.Combine(path, "previous");
			if (File.Exists(path4))
			{
				using FileStream fileStream = new FileStream(path4, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
				if (fileStream.Length > 8)
				{
					return false;
				}
				using StreamReader streamReader = new StreamReader(fileStream);
				string text = streamReader.ReadToEnd();
				if (text != "existing" && text != "new")
				{
					return false;
				}
				ScriptRepairFiles.EnsureNoRedirectedAncestors(path5);
				ScriptRepairFiles.DeleteEntry(path5);
				File.Delete(path4);
			}
			else if (Directory.Exists(path5))
			{
				return false;
			}
			File.Delete(path2);
			Directory.Delete(path, recursive: false);
			return true;
		}
	}

	private static bool IsRegularFile(string path)
	{
		if (File.Exists(path))
		{
			return (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
		}
		return false;
	}
}
