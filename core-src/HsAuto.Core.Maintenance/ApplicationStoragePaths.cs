using System;
using System.IO;
using System.Linq;

namespace HsAuto.Core.Maintenance;

public static class ApplicationStoragePaths
{
	public static string PackageDataDirectory
	{
		get
		{
			string environmentVariable = Environment.GetEnvironmentVariable("HSAUTO_DATA_ROOT");
			return Path.GetFullPath(string.IsNullOrWhiteSpace(environmentVariable) ? Path.Combine(AppContext.BaseDirectory, "Data") : environmentVariable);
		}
	}

	public static string LegacyLocalDataDirectory { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HsAuto");

	public static string GetPackageDataPath(params string[] relativeParts)
	{
		ArgumentNullException.ThrowIfNull(relativeParts, "relativeParts");
		return Path.GetFullPath(relativeParts.Aggregate(PackageDataDirectory, (string current, string part) => Path.Combine(current, part)));
	}

	public static void MigrateFileIfNeeded(string legacyPath, string destinationPath)
	{
		if (string.IsNullOrWhiteSpace(legacyPath) || string.IsNullOrWhiteSpace(destinationPath) || File.Exists(destinationPath) || !File.Exists(legacyPath))
		{
			return;
		}
		try
		{
			string directoryName = Path.GetDirectoryName(destinationPath);
			if (!string.IsNullOrWhiteSpace(directoryName))
			{
				Directory.CreateDirectory(directoryName);
				File.Copy(legacyPath, destinationPath, overwrite: false);
			}
		}
		catch
		{
		}
	}

	public static void MigrateDirectoryIfNeeded(string legacyPath, string destinationPath)
	{
		if (string.IsNullOrWhiteSpace(legacyPath) || string.IsNullOrWhiteSpace(destinationPath) || !Directory.Exists(legacyPath))
		{
			return;
		}
		try
		{
			Directory.CreateDirectory(destinationPath);
			foreach (string item in Directory.EnumerateFiles(legacyPath, "*", SearchOption.AllDirectories))
			{
				string relativePath = Path.GetRelativePath(legacyPath, item);
				string text = Path.Combine(destinationPath, relativePath);
				Directory.CreateDirectory(Path.GetDirectoryName(text));
				if (!File.Exists(text))
				{
					File.Copy(item, text, overwrite: false);
				}
			}
		}
		catch
		{
		}
	}
}
