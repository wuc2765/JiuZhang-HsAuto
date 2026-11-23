using System;
using System.Collections.Generic;
using System.IO;

namespace HsAuto.Core.Maintenance;

public static class LogRetentionCleaner
{
	public static LogCleanupResult Cleanup(string? directoryPath, DateTime cutoffUtc, bool recursive)
	{
		if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
		{
			return default;
		}
		int num = 0;
		long num2 = 0L;
		int num3 = 0;
		Stack<string> stack = new Stack<string>();
		stack.Push(Path.GetFullPath(directoryPath));
		while (stack.Count > 0)
		{
			string path = stack.Pop();
			string[] files;
			try
			{
				files = Directory.GetFiles(path);
			}
			catch
			{
				num3++;
				continue;
			}
			string[] array = files;
			foreach (string text in array)
			{
				if (!IsLogFileName(Path.GetFileName(text)))
				{
					continue;
				}
				try
				{
					FileInfo fileInfo = new FileInfo(text);
					if (!(fileInfo.LastWriteTimeUtc >= cutoffUtc))
					{
						long length = fileInfo.Length;
						fileInfo.Delete();
						num++;
						num2 += length;
					}
				}
				catch
				{
					num3++;
				}
			}
			if (!recursive)
			{
				continue;
			}
			string[] directories;
			try
			{
				directories = Directory.GetDirectories(path);
			}
			catch
			{
				num3++;
				continue;
			}
			array = directories;
			foreach (string text2 in array)
			{
				try
				{
					if ((File.GetAttributes(text2) & FileAttributes.ReparsePoint) == 0)
					{
						stack.Push(text2);
					}
				}
				catch
				{
					num3++;
				}
			}
		}
		return new LogCleanupResult(num, num2, num3);
	}

	internal static bool IsLogFileName(string fileName)
	{
		int num = fileName.LastIndexOf(".log", StringComparison.OrdinalIgnoreCase);
		if (num < 0)
		{
			return false;
		}
		int num2 = num + 4;
		string text = fileName.Substring(num2, fileName.Length - num2);
		if (text.Length != 0)
		{
			if (text[0] == '.')
			{
				return text.Length > 1;
			}
			return false;
		}
		return true;
	}
}
