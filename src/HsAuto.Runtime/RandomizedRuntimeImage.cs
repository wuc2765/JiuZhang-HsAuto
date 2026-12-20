using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace HsAuto.Runtime;

internal static class RandomizedRuntimeImage
{
	private struct ByHandleFileInformation
	{
		public uint FileAttributes;

		public FILETIME CreationTime;

		public FILETIME LastAccessTime;

		public FILETIME LastWriteTime;

		public uint VolumeSerialNumber;

		public uint FileSizeHigh;

		public uint FileSizeLow;

		public uint NumberOfLinks;

		public uint FileIndexHigh;

		public uint FileIndexLow;
	}

	private sealed record RuntimeImageRecord
	{
		public int Schema { get; init; }

		public string CanonicalPath { get; init; } = "";

		public string RuntimePath { get; init; } = "";

		public string LaunchToken { get; init; } = "";

		public string StorageKind { get; init; } = "";

		public DateTimeOffset CreatedAtUtc { get; init; }
	}

	internal const string CanonicalExecutableName = "HsAuto.exe";

	internal const int MinimumCodeLength = 6;

	internal const int MaximumCodeLength = 13;

	private const int CurrentRecordSchema = 1;

	private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
	{
		PropertyNameCaseInsensitive = true,
		WriteIndented = true
	};

	internal static string GenerateCode()
	{
		char[] array = new char[RandomNumberGenerator.GetInt32(MinimumCodeLength, MaximumCodeLength + 1)];
		for (int i = 0; i < array.Length; i++)
		{
			array[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
		}
		if (!array.Any(char.IsAsciiDigit))
		{
			array[RandomNumberGenerator.GetInt32(array.Length)] = Alphabet[RandomNumberGenerator.GetInt32(52, 62)];
		}
		if (!array.Any(char.IsAsciiLetter))
		{
			array[RandomNumberGenerator.GetInt32(array.Length)] = Alphabet[RandomNumberGenerator.GetInt32(52)];
		}
		return new string(array);
	}

	internal static bool IsRuntimeImageFileName(string? fileName)
	{
		if (string.IsNullOrWhiteSpace(fileName) || !string.Equals(fileName, Path.GetFileName(fileName), StringComparison.Ordinal) || !fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}
		string fileNameWithoutExtension = Path.GetFileNameWithoutExtension(fileName);
		int length = fileNameWithoutExtension.Length;
		if (length >= MinimumCodeLength && length <= MaximumCodeLength)
		{
			return fileNameWithoutExtension.All((char character) => Alphabet.IndexOf(character) >= 0);
		}
		return false;
	}

	internal static RuntimeImageCreation Create(string canonicalExecutablePath, string? recordRoot = null)
	{
		string text = NormalizeExistingFile(canonicalExecutablePath);
		string path = Path.GetDirectoryName(text) ?? throw new InvalidOperationException("无法解析 HsAuto 固定入口所在目录。");
		string recordDirectory = GetRecordDirectory(text, recordRoot);
		Directory.CreateDirectory(recordDirectory);
		for (int i = 0; i < 64; i++)
		{
			string text2 = GenerateCode();
			string text3 = Path.Combine(path, text2 + ".exe");
			string text4 = Path.Combine(recordDirectory, text2 + ".json");
			if (File.Exists(text3) || File.Exists(text4))
			{
				continue;
			}
			string storageKind;
			if (OperatingSystem.IsWindows() && CreateHardLink(text3, text, IntPtr.Zero))
			{
				storageKind = "hardlink";
			}
			else
			{
				int error = (OperatingSystem.IsWindows() ? Marshal.GetLastWin32Error() : 0);
				try
				{
					File.Copy(text, text3, overwrite: false);
					storageKind = "copy";
				}
				catch (IOException) when (File.Exists(text3))
				{
					continue;
				}
				catch (Exception ex2)
				{
					throw new Win32Exception(error, "无法创建随机运行文件：" + ex2.Message);
				}
			}
			string launchToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
			RuntimeImageRecord value = new RuntimeImageRecord
			{
				Schema = 1,
				CanonicalPath = text,
				RuntimePath = text3,
				LaunchToken = launchToken,
				StorageKind = storageKind,
				CreatedAtUtc = DateTimeOffset.UtcNow
			};
			string text5 = text4 + "." + Guid.NewGuid().ToString("N") + ".tmp";
			try
			{
				File.WriteAllText(text5, JsonSerializer.Serialize(value, JsonOptions), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
				File.Move(text5, text4);
			}
			catch
			{
				TryDelete(text5);
				TryDelete(text3);
				throw;
			}
			return new RuntimeImageCreation(text2, text3, launchToken, storageKind);
		}
		throw new IOException("连续生成随机运行文件名失败，请清理客户端目录后重试。");
	}

	internal static bool Validate(string canonicalExecutablePath, string runtimeExecutablePath, string launchToken, string? recordRoot = null)
	{
		try
		{
			string canonicalPath = NormalizeExistingFile(canonicalExecutablePath);
			string runtimePath = NormalizeExistingFile(runtimeExecutablePath);
			if (!IsSafeRuntimePath(canonicalPath, runtimePath))
			{
				return false;
			}
			RuntimeImageRecord runtimeImageRecord = ReadRecord(GetRecordPath(canonicalPath, runtimePath, recordRoot));
			return runtimeImageRecord != null && TokensEqual(runtimeImageRecord.LaunchToken, launchToken) && IsRecordForPaths(runtimeImageRecord, canonicalPath, runtimePath) && IsRecordedArtifactIntact(runtimeImageRecord);
		}
		catch
		{
			return false;
		}
	}

	internal static IReadOnlyList<string> GetRegisteredRuntimePaths(string canonicalExecutablePath, string? recordRoot = null)
	{
		string fullPath = Path.GetFullPath(canonicalExecutablePath);
		string recordDirectory = GetRecordDirectory(fullPath, recordRoot);
		if (!Directory.Exists(recordDirectory))
		{
			return Array.Empty<string>();
		}
		List<string> list = new List<string>();
		foreach (string item in Directory.EnumerateFiles(recordDirectory, "*.json"))
		{
			RuntimeImageRecord runtimeImageRecord = ReadRecord(item);
			if (!(runtimeImageRecord == null) && IsRecordForCanonical(runtimeImageRecord, fullPath) && IsSafeRuntimePath(fullPath, runtimeImageRecord.RuntimePath) && IsRecordedArtifactIntact(runtimeImageRecord))
			{
				list.Add(Path.GetFullPath(runtimeImageRecord.RuntimePath));
			}
		}
		return list.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
	}

	internal static RuntimeImageCleanupResult Cleanup(string canonicalExecutablePath, bool force, string? recordRoot = null)
	{
		string fullPath = Path.GetFullPath(canonicalExecutablePath);
		string recordDirectory = GetRecordDirectory(fullPath, recordRoot);
		if (!Directory.Exists(recordDirectory))
		{
			return new RuntimeImageCleanupResult(0, 0, 0);
		}
		int num = 0;
		int num2 = 0;
		int num3 = 0;
		string[] array = Directory.EnumerateFiles(recordDirectory, "*.json").ToArray();
		foreach (string text in array)
		{
			RuntimeImageRecord runtimeImageRecord = ReadRecord(text);
			if (runtimeImageRecord == null || !IsRecordForCanonical(runtimeImageRecord, fullPath))
			{
				if (TryDelete(text))
				{
					num2++;
				}
			}
			else if (!File.Exists(runtimeImageRecord.RuntimePath))
			{
				if (TryDelete(text))
				{
					num2++;
				}
			}
			else if (!force && DateTimeOffset.UtcNow - runtimeImageRecord.CreatedAtUtc < TimeSpan.FromMinutes(5.0))
			{
				num3++;
			}
			else if (!IsSafeRuntimePath(fullPath, runtimeImageRecord.RuntimePath) || !IsRecordedArtifactIntact(runtimeImageRecord))
			{
				num3++;
				if (TryDelete(text))
				{
					num2++;
				}
			}
			else if (!TryDelete(runtimeImageRecord.RuntimePath))
			{
				num3++;
			}
			else
			{
				num++;
				if (TryDelete(text))
				{
					num2++;
				}
			}
		}
		try
		{
			if (!Directory.EnumerateFileSystemEntries(recordDirectory).Any())
			{
				Directory.Delete(recordDirectory);
			}
		}
		catch
		{
		}
		return new RuntimeImageCleanupResult(num, num2, num3);
	}

	internal static bool TryCleanupRegisteredRuntime(string canonicalExecutablePath, string runtimeExecutablePath, string launchToken, string? recordRoot = null)
	{
		try
		{
			string canonicalPath = NormalizeExistingFile(canonicalExecutablePath);
			string fullPath = Path.GetFullPath(runtimeExecutablePath);
			if (!IsSafeRuntimePath(canonicalPath, fullPath))
			{
				return false;
			}
			string recordPath = GetRecordPath(canonicalPath, fullPath, recordRoot);
			RuntimeImageRecord runtimeImageRecord = ReadRecord(recordPath);
			if (runtimeImageRecord == null || !TokensEqual(runtimeImageRecord.LaunchToken, launchToken) || !IsRecordForPaths(runtimeImageRecord, canonicalPath, fullPath))
			{
				return false;
			}
			if (!File.Exists(fullPath))
			{
				TryDelete(recordPath);
				TryDeleteEmptyRecordDirectory(recordPath);
				return true;
			}
			if (!IsRecordedArtifactIntact(runtimeImageRecord) || !TryDelete(fullPath))
			{
				return false;
			}
			TryDelete(recordPath);
			TryDeleteEmptyRecordDirectory(recordPath);
			return true;
		}
		catch
		{
			return false;
		}
	}

	private static string NormalizeExistingFile(string path)
	{
		string fullPath = Path.GetFullPath(path);
		if (!File.Exists(fullPath))
		{
			throw new FileNotFoundException("运行文件不存在。", fullPath);
		}
		return fullPath;
	}

	private static bool IsSafeRuntimePath(string canonicalPath, string runtimePath)
	{
		try
		{
			string fullPath = Path.GetFullPath(canonicalPath);
			string fullPath2 = Path.GetFullPath(runtimePath);
			return !string.Equals(fullPath, fullPath2, StringComparison.OrdinalIgnoreCase) && string.Equals(Path.GetDirectoryName(fullPath), Path.GetDirectoryName(fullPath2), StringComparison.OrdinalIgnoreCase) && IsRuntimeImageFileName(Path.GetFileName(fullPath2));
		}
		catch
		{
			return false;
		}
	}

	private static string GetRecordDirectory(string canonicalPath, string? recordRoot)
	{
		string s = (Path.GetDirectoryName(Path.GetFullPath(canonicalPath)) ?? "").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();
		string path = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).Substring(0, 20);
		return Path.Combine(string.IsNullOrWhiteSpace(recordRoot) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HsAuto", "RuntimeImages") : Path.GetFullPath(recordRoot), path);
	}

	private static string GetRecordPath(string canonicalPath, string runtimePath, string? recordRoot)
	{
		return Path.Combine(GetRecordDirectory(canonicalPath, recordRoot), Path.GetFileNameWithoutExtension(runtimePath) + ".json");
	}

	private static RuntimeImageRecord? ReadRecord(string recordPath)
	{
		try
		{
			if (!File.Exists(recordPath))
			{
				return null;
			}
			long length = new FileInfo(recordPath).Length;
			if ((length <= 0 || length > 65536) ? true : false)
			{
				return null;
			}
			RuntimeImageRecord runtimeImageRecord = JsonSerializer.Deserialize<RuntimeImageRecord>(File.ReadAllText(recordPath, Encoding.UTF8), JsonOptions);
			return ((object)runtimeImageRecord != null && runtimeImageRecord.Schema == 1 && !string.IsNullOrWhiteSpace(runtimeImageRecord.CanonicalPath) && !string.IsNullOrWhiteSpace(runtimeImageRecord.RuntimePath) && !string.IsNullOrWhiteSpace(runtimeImageRecord.LaunchToken) && runtimeImageRecord.LaunchToken.Length == 48) ? runtimeImageRecord : null;
		}
		catch
		{
			return null;
		}
	}

	private static bool IsRecordForCanonical(RuntimeImageRecord record, string canonicalPath)
	{
		try
		{
			return string.Equals(Path.GetFullPath(record.CanonicalPath), Path.GetFullPath(canonicalPath), StringComparison.OrdinalIgnoreCase);
		}
		catch
		{
			return false;
		}
	}

	private static bool IsRecordForPaths(RuntimeImageRecord record, string canonicalPath, string runtimePath)
	{
		try
		{
			return IsRecordForCanonical(record, canonicalPath) && string.Equals(Path.GetFullPath(record.RuntimePath), Path.GetFullPath(runtimePath), StringComparison.OrdinalIgnoreCase);
		}
		catch
		{
			return false;
		}
	}

	private static bool IsRecordedArtifactIntact(RuntimeImageRecord record)
	{
		if (!File.Exists(record.CanonicalPath) || !File.Exists(record.RuntimePath))
		{
			return false;
		}
		if (string.Equals(record.StorageKind, "hardlink", StringComparison.OrdinalIgnoreCase))
		{
			return AreSameFile(record.CanonicalPath, record.RuntimePath);
		}
		if (!string.Equals(record.StorageKind, "copy", StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}
		FileInfo fileInfo = new FileInfo(record.CanonicalPath);
		FileInfo fileInfo2 = new FileInfo(record.RuntimePath);
		if (fileInfo.Length == fileInfo2.Length)
		{
			return string.Equals(ComputeSha256(record.CanonicalPath), ComputeSha256(record.RuntimePath), StringComparison.OrdinalIgnoreCase);
		}
		return false;
	}

	private static bool AreSameFile(string firstPath, string secondPath)
	{
		if (!OperatingSystem.IsWindows())
		{
			return false;
		}
		try
		{
			using SafeFileHandle fileHandle = File.OpenHandle(firstPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.None, 0L);
			using SafeFileHandle fileHandle2 = File.OpenHandle(secondPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.None, 0L);
			ByHandleFileInformation fileInformation;
			ByHandleFileInformation fileInformation2;
			return GetFileInformationByHandle(fileHandle, out fileInformation) && GetFileInformationByHandle(fileHandle2, out fileInformation2) && fileInformation.VolumeSerialNumber == fileInformation2.VolumeSerialNumber && fileInformation.FileIndexHigh == fileInformation2.FileIndexHigh && fileInformation.FileIndexLow == fileInformation2.FileIndexLow;
		}
		catch
		{
			return false;
		}
	}

	private static string ComputeSha256(string path)
	{
		using FileStream source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
		return Convert.ToHexString(SHA256.HashData(source));
	}

	private static bool TokensEqual(string first, string second)
	{
		if (first.Length != second.Length)
		{
			return false;
		}
		return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(first), Encoding.ASCII.GetBytes(second));
	}

	private static bool TryDelete(string path)
	{
		try
		{
			if (File.Exists(path))
			{
				File.Delete(path);
			}
			return !File.Exists(path);
		}
		catch
		{
			return false;
		}
	}

	private static void TryDeleteEmptyRecordDirectory(string recordPath)
	{
		try
		{
			string directoryName = Path.GetDirectoryName(recordPath);
			if (!string.IsNullOrWhiteSpace(directoryName) && Directory.Exists(directoryName) && !Directory.EnumerateFileSystemEntries(directoryName).Any())
			{
				Directory.Delete(directoryName);
			}
		}
		catch
		{
		}
	}

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool CreateHardLink(string newFileName, string existingFileName, nint securityAttributes);

	[DllImport("kernel32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool GetFileInformationByHandle(SafeFileHandle fileHandle, out ByHandleFileInformation fileInformation);
}
