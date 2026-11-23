using System;
using System.IO;
using System.Linq;

namespace HsAuto.Core.Maintenance;

public static class RetiredPackageCleanup
{
	private static readonly string[] ProxyFiles = new string[12]
	{
		"proxychains_win32_x64.exe", "proxychains_helper_win32_x64.exe", "proxychains_helper_win32_x86.exe", "proxychains_hook_x64.dll", "proxychains_hook_x86.dll", "HsAuto.Studio.Native.dll", "proxychains-0.6.8-source.zip", "studio-native-source.zip", "COPYING", "MinHook-LICENSE.txt",
		"ORIGIN.md", "README.md"
	};

	public static void TryRemoveLegacyProxyRuntime(string installationDirectory)
	{
		try
		{
			DirectoryInfo directoryInfo = new DirectoryInfo(Path.GetFullPath(installationDirectory));
			if (!directoryInfo.Exists || IsLink(directoryInfo))
			{
				return;
			}
			DirectoryInfo directoryInfo2 = new DirectoryInfo(Path.Combine(directoryInfo.FullName, "ProxyRuntime"));
			if (!directoryInfo2.Exists || IsLink(directoryInfo2))
			{
				return;
			}
			string[] proxyFiles = ProxyFiles;
			foreach (string path in proxyFiles)
			{
				FileInfo fileInfo = new FileInfo(Path.Combine(directoryInfo2.FullName, path));
				if (fileInfo.Exists && !IsLink(fileInfo))
				{
					try
					{
						fileInfo.Delete();
					}
					catch (IOException)
					{
					}
					catch (UnauthorizedAccessException)
					{
					}
				}
			}
			if (!directoryInfo2.EnumerateFileSystemInfos().Any())
			{
				directoryInfo2.Delete();
			}
		}
		catch (IOException)
		{
		}
		catch (UnauthorizedAccessException)
		{
		}
	}

	private static bool IsLink(FileSystemInfo item)
	{
		return (item.Attributes & FileAttributes.ReparsePoint) != 0;
	}
}
