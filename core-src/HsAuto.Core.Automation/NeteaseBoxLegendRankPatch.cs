using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Microsoft.Win32;

namespace HsAuto.Core.Automation;

public static class NeteaseBoxLegendRankPatch
{
	private sealed record PeImage(string Path, byte[] Bytes, long ImageBase, int ExportRva, IReadOnlyList<PeSection> Sections);

	private sealed record PeSection(string Name, int HeaderOffset, int VirtualSize, int VirtualAddress, int RawSize, int RawPointer);

	private sealed record ExportInfo(int Rva, int Ordinal);

	private sealed class ProcessCollection : IDisposable
	{
		public Process[] Processes { get; }

		public ProcessCollection(Process[] processes)
		{
			Processes = processes;
		}

		public void Dispose()
		{
			Process[] processes = Processes;
			for (int i = 0; i < processes.Length; i++)
			{
				processes[i].Dispose();
			}
		}
	}

	private const string HsboxExecutableName = "HSAng.exe";

	private const string TargetFileName = "ssleay32.dll";

	private const string OriginalFileName = "ssleay32_original.dll";

	private const int PatchSiteOffset = 44;

	private const uint ProcessQueryLimitedInformation = 4096u;

	private static readonly byte[] ExpectedEntry = Convert.FromHexString("8b44240483782000");

	private static readonly byte[] ExpectedPatchSite = Convert.FromHexString("b901000000");

	private static readonly byte[] HookPrefix = Convert.FromHexString("9c608b74242c8b4c243085f6746685c97e6289f789ca83fa0c7259803f2f751a813f2f68732f7512817f04707265647509817f086963742f7404474aebd889f789ca83fa05722d813f72616e6b7506807f043d7404474aebe983c70583ea0585d274118a073c30720b3c397707c60730474aebeb619db901000000e9");

	private static readonly byte[] HookMarker = Convert.FromHexString("9c608b74242c8b4c2430");

	private static readonly string[] BoxProcessNames = new string[4] { "HSAng", "HSAExternal", "heart_helper", "heart_helper_x64" };

	public static bool IsAdministrator()
	{
		if (!OperatingSystem.IsWindows())
		{
			return false;
		}
		using WindowsIdentity ntIdentity = WindowsIdentity.GetCurrent();
		return new WindowsPrincipal(ntIdentity).IsInRole(WindowsBuiltInRole.Administrator);
	}

	public static string FindInstallationDirectory(string? providedPath = null)
	{
		if (!OperatingSystem.IsWindows())
		{
			throw new PlatformNotSupportedException("最强AI传说排名补丁仅支持 Windows。");
		}
		string text = ResolveInstallationDirectory(providedPath);
		if (!string.IsNullOrWhiteSpace(text))
		{
			return text;
		}
		Process[] processesByName = Process.GetProcessesByName("HSAng");
		foreach (Process process in processesByName)
		{
			using (process)
			{
				string text2 = ResolveInstallationDirectory(TryGetProcessPath(process));
				if (!string.IsNullOrWhiteSpace(text2))
				{
					return text2;
				}
			}
		}
		try
		{
			using RegistryKey registryKey = Registry.ClassesRoot.OpenSubKey("HSAng\\shell\\open\\command");
			string text3 = ExtractExecutable(registryKey?.GetValue(null)?.ToString());
			string text4 = ResolveInstallationDirectory(string.IsNullOrWhiteSpace(text3) ? null : Path.GetDirectoryName(text3));
			if (!string.IsNullOrWhiteSpace(text4))
			{
				return text4;
			}
		}
		catch
		{
		}
		foreach (string item in FindOfficialDirectoryCandidates())
		{
			string text5 = ResolveInstallationDirectory(item);
			if (!string.IsNullOrWhiteSpace(text5))
			{
				return text5;
			}
		}
		throw new DirectoryNotFoundException("未找到炉石传说盒子目录。请确认目录名为“炉石传说盒子”或“HSBox”，并位于盘符根目录或根目录下一层。");
	}

	public static NeteaseBoxLegendRankPatchState InspectInstallation(string installationDirectory)
	{
		string path = Path.Combine(RequireInstallationDirectory(installationDirectory), "ssleay32.dll");
		if (!File.Exists(path))
		{
			return NeteaseBoxLegendRankPatchState.Missing;
		}
		return InspectFile(path);
	}

	public static NeteaseBoxLegendRankPatchResult ApplyAndRestart(bool enabled, string? installationDirectory = null, bool requireOriginal = false)
	{
		if (!OperatingSystem.IsWindows())
		{
			throw new PlatformNotSupportedException("最强AI传说排名补丁仅支持 Windows。");
		}
		if (!IsAdministrator())
		{
			throw new UnauthorizedAccessException("安装或还原最强AI传说排名补丁需要管理员权限。");
		}
		using Mutex mutex = new Mutex(initiallyOwned: false, "Local\\HsAuto.NeteaseBoxLegendRankPatch");
		bool flag = false;
		try
		{
			try
			{
				flag = mutex.WaitOne(TimeSpan.FromMinutes(1.0));
			}
			catch (AbandonedMutexException)
			{
				flag = true;
			}
			if (!flag)
			{
				throw new TimeoutException("另一个盒子补丁操作尚未结束，请稍后重试。");
			}
			return ApplyAndRestartCore(enabled, installationDirectory, requireOriginal);
		}
		finally
		{
			if (flag)
			{
				mutex.ReleaseMutex();
			}
		}
	}

	private static NeteaseBoxLegendRankPatchResult ApplyAndRestartCore(bool enabled, string? installationDirectory, bool requireOriginal)
	{
		string text = (string.IsNullOrWhiteSpace(installationDirectory) ? FindInstallationDirectory() : RequireInstallationDirectory(installationDirectory));
		if (requireOriginal)
		{
			if (!enabled)
			{
				throw new InvalidOperationException("自动补丁只允许安装。");
			}
			NeteaseBoxLegendRankPatchState neteaseBoxLegendRankPatchState = InspectInstallation(text);
			switch (neteaseBoxLegendRankPatchState)
			{
			case NeteaseBoxLegendRankPatchState.CompatiblePatched:
				return BuildResult(text, neteaseBoxLegendRankPatchState, changed: false, "最强AI传说排名补丁已经安装");
			default:
				throw new InvalidDataException("盒子文件状态已变化，未确认支持的原版，已取消自动补丁。");
			case NeteaseBoxLegendRankPatchState.Original:
				break;
			}
		}
		ValidateOperation(text, enabled);
		StopBoxProcesses(text);
		NeteaseBoxLegendRankPatchResult neteaseBoxLegendRankPatchResult;
		try
		{
			neteaseBoxLegendRankPatchResult = (enabled ? InstallPatch(text) : RestorePatch(text));
		}
		catch
		{
			TryStartBox(text, out string _);
			throw;
		}
		bool flag = TryStartBox(text, out string error2);
		return neteaseBoxLegendRankPatchResult with
		{
			BoxRestarted = flag,
			Message = (flag ? (neteaseBoxLegendRankPatchResult.Message + "；炉石传说盒子已重新启动。") : (neteaseBoxLegendRankPatchResult.Message + "；补丁文件已处理，但盒子自动启动失败：" + error2))
		};
	}

	public static NeteaseBoxLegendRankPatchResult InstallPatch(string installationDirectory)
	{
		string text = RequireInstallationDirectory(installationDirectory);
		string text2 = Path.Combine(text, "ssleay32.dll");
		string text3 = Path.Combine(text, "ssleay32_original.dll");
		if (!File.Exists(text2))
		{
			throw new FileNotFoundException("盒子目录中缺少 ssleay32.dll。", text2);
		}
		PeImage pe = ReadPe(text2);
		ExportInfo exportRva = GetExportRva(pe, "SSL_write");
		if (IsCompatiblePatched(pe, exportRva.Rva))
		{
			UpdateHashCache(text);
			return BuildResult(text, NeteaseBoxLegendRankPatchState.CompatiblePatched, changed: false, "最强AI传说排名补丁已经安装");
		}
		string text4 = (HasExpectedOriginalBytes(pe, exportRva.Rva) ? text2 : null);
		if (text4 == null && File.Exists(text3))
		{
			PeImage pe2 = ReadPe(text3);
			ExportInfo exportRva2 = GetExportRva(pe2, "SSL_write");
			if (HasExpectedOriginalBytes(pe2, exportRva2.Rva))
			{
				text4 = text3;
			}
		}
		if (text4 == null)
		{
			throw new InvalidDataException("不支持当前 ssleay32.dll 版本：SSL_write 指令与官方补丁支持的盒子版本不一致。");
		}
		if (!File.Exists(text3))
		{
			File.Copy(text4, text3);
		}
		PeImage pe3 = ReadPe(text4);
		ExportInfo exportRva3 = GetExportRva(pe3, "SSL_write");
		byte[] bytes = BuildPatchedImage(pe3, exportRva3.Rva);
		string text5 = text2 + $".hsauto-{Environment.ProcessId}.tmp";
		try
		{
			File.WriteAllBytes(text5, bytes);
			File.Move(text5, text2, overwrite: true);
		}
		finally
		{
			if (File.Exists(text5))
			{
				File.Delete(text5);
			}
		}
		UpdateHashCache(text);
		NeteaseBoxLegendRankPatchState neteaseBoxLegendRankPatchState = InspectFile(text2);
		if (neteaseBoxLegendRankPatchState != NeteaseBoxLegendRankPatchState.CompatiblePatched)
		{
			throw new InvalidDataException("补丁写入后校验失败，未检测到桥接兼容钩子。");
		}
		return BuildResult(text, neteaseBoxLegendRankPatchState, changed: true, "最强AI传说排名补丁安装完成");
	}

	public static NeteaseBoxLegendRankPatchResult RestorePatch(string installationDirectory)
	{
		string text = RequireInstallationDirectory(installationDirectory);
		string text2 = Path.Combine(text, "ssleay32.dll");
		string text3 = Path.Combine(text, "ssleay32_original.dll");
		if (!File.Exists(text3))
		{
			throw new FileNotFoundException("缺少 ssleay32_original.dll，无法自动还原。", text3);
		}
		bool flag = !File.Exists(text2) || !FilesHaveSameContent(text2, text3);
		File.Copy(text3, text2, overwrite: true);
		UpdateHashCache(text);
		return BuildResult(text, InspectFile(text2), flag, flag ? "最强AI传说排名补丁已还原" : "盒子 DLL 已经是原版");
	}

	private static void ValidateOperation(string directory, bool enabled)
	{
		string text = Path.Combine(directory, "ssleay32.dll");
		string text2 = Path.Combine(directory, "ssleay32_original.dll");
		if (!File.Exists(text))
		{
			throw new FileNotFoundException("盒子目录中缺少 ssleay32.dll。", text);
		}
		if (!enabled)
		{
			if (!File.Exists(text2))
			{
				throw new FileNotFoundException("缺少 ssleay32_original.dll，无法自动还原。", text2);
			}
			return;
		}
		NeteaseBoxLegendRankPatchState neteaseBoxLegendRankPatchState = InspectFile(text);
		bool flag = (uint)(neteaseBoxLegendRankPatchState - 1) <= 1u;
		if (flag || (File.Exists(text2) && InspectFile(text2) == NeteaseBoxLegendRankPatchState.Original))
		{
			return;
		}
		throw new InvalidDataException("不支持当前 ssleay32.dll 版本：SSL_write 指令与官方补丁支持的盒子版本不一致。");
	}

	private static NeteaseBoxLegendRankPatchResult BuildResult(string directory, NeteaseBoxLegendRankPatchState state, bool changed, string message)
	{
		string path = Path.Combine(directory, "ssleay32.dll");
		return new NeteaseBoxLegendRankPatchResult(directory, state, changed, BoxRestarted: false, File.Exists(path) ? ComputeMd5(path) : "", message);
	}

	private static NeteaseBoxLegendRankPatchState InspectFile(string path)
	{
		PeImage pe = ReadPe(path);
		ExportInfo exportRva = GetExportRva(pe, "SSL_write");
		if (IsCompatiblePatched(pe, exportRva.Rva))
		{
			return NeteaseBoxLegendRankPatchState.CompatiblePatched;
		}
		if (IsLegacyPatched(pe, exportRva.Rva))
		{
			return NeteaseBoxLegendRankPatchState.LegacyPatched;
		}
		if (!HasExpectedOriginalBytes(pe, exportRva.Rva))
		{
			return NeteaseBoxLegendRankPatchState.Unsupported;
		}
		return NeteaseBoxLegendRankPatchState.Original;
	}

	private static bool HasExpectedOriginalBytes(PeImage pe, int entryRva)
	{
		int offset = RvaToOffset(pe, entryRva);
		int offset2 = RvaToOffset(pe, entryRva + 44);
		if (BytesEqual(pe.Bytes, offset, ExpectedEntry))
		{
			return BytesEqual(pe.Bytes, offset2, ExpectedPatchSite);
		}
		return false;
	}

	private static byte[] BuildPatchedImage(PeImage pe, int entryRva)
	{
		if (!HasExpectedOriginalBytes(pe, entryRva))
		{
			throw new InvalidDataException("补丁源文件没有预期的 SSL_write 指令。");
		}
		PeSection peSection = pe.Sections.FirstOrDefault((PeSection section) => section.Name == ".text") ?? throw new InvalidDataException("未找到 .text 节。");
		int num;
		int num2;
		int num3;
		checked
		{
			num = peSection.VirtualAddress + peSection.VirtualSize;
			num2 = peSection.RawPointer + peSection.VirtualSize;
			num3 = peSection.RawSize - peSection.VirtualSize;
		}
		int num4 = HookPrefix.Length + 4;
		if (num3 < num4)
		{
			throw new InvalidDataException($".text 尾部空间不足：需要 {num4} 字节，实际 {num3} 字节。");
		}
		if (num2 < 0 || num3 < 0 || num2 > pe.Bytes.Length - num3 || pe.Bytes.AsSpan(num2, num3).IndexOfAnyExcept<byte>(0) >= 0)
		{
			throw new InvalidDataException(".text 尾部空间不是空白区域，已拒绝写入。");
		}
		checked
		{
			int num5 = entryRva + 44;
			int index = RvaToOffset(pe, num5);
			long num6 = pe.ImageBase + num;
			long num7 = pe.ImageBase + num5;
			byte[] array = new byte[num4];
			HookPrefix.CopyTo(array, 0);
			BitConverter.GetBytes((int)(num7 + ExpectedPatchSite.Length - (num6 + num4))).CopyTo(array, HookPrefix.Length);
			byte[] array2 = new byte[ExpectedPatchSite.Length];
			array2[0] = 233;
			BitConverter.GetBytes((int)(num6 - (num7 + array2.Length))).CopyTo(array2, 1);
			byte[] array3 = pe.Bytes.ToArray();
			array.CopyTo(array3, num2);
			array2.CopyTo(array3, index);
			BitConverter.GetBytes((uint)(peSection.VirtualSize + array.Length)).CopyTo(array3, unchecked(peSection.HeaderOffset + 8));
			return array3;
		}
	}

	private static bool IsLegacyPatched(PeImage pe, int entryRva)
	{
		int jumpOffset = RvaToOffset(pe, entryRva);
		return IsJumpToHookMarker(pe, entryRva, jumpOffset);
	}

	private static bool IsCompatiblePatched(PeImage pe, int entryRva)
	{
		int offset = RvaToOffset(pe, entryRva);
		if (!BytesEqual(pe.Bytes, offset, ExpectedEntry))
		{
			return false;
		}
		int num = checked(entryRva + 44);
		int jumpOffset = RvaToOffset(pe, num);
		return IsJumpToHookMarker(pe, num, jumpOffset);
	}

	private static bool IsJumpToHookMarker(PeImage pe, int jumpRva, int jumpOffset)
	{
		if (jumpOffset < 0 || jumpOffset > pe.Bytes.Length - 5 || pe.Bytes[jumpOffset] != 233)
		{
			return false;
		}
		int num = BitConverter.ToInt32(pe.Bytes, jumpOffset + 1);
		checked
		{
			int rva = (int)(unchecked((long)jumpRva) + 5L + num);
			try
			{
				int offset = RvaToOffset(pe, rva);
				return BytesEqual(pe.Bytes, offset, HookMarker);
			}
			catch (InvalidDataException)
			{
				return false;
			}
		}
	}

	private static PeImage ReadPe(string path)
	{
		byte[] array = File.ReadAllBytes(path);
		if (array.Length < 256 || ReadUInt16(array, 0) != 23117)
		{
			throw new InvalidDataException("不是有效的 MZ 文件：" + path);
		}
		int num = checked((int)ReadUInt32(array, 60));
		if (num < 0 || num > array.Length - 24 || ReadUInt32(array, num) != 17744)
		{
			throw new InvalidDataException("不是有效的 PE 文件：" + path);
		}
		ushort num2 = ReadUInt16(array, num + 4);
		if (num2 != 332)
		{
			throw new InvalidDataException($"仅支持 32 位 x86 {"ssleay32.dll"}，当前 Machine=0x{num2:x}。");
		}
		ushort num3 = ReadUInt16(array, num + 6);
		ushort num4 = ReadUInt16(array, num + 20);
		int num5 = checked(num + 24);
		if (ReadUInt16(array, num5) != 267)
		{
			throw new InvalidDataException("仅支持 PE32 格式的盒子 DLL。");
		}
		uint num6 = ReadUInt32(array, num5 + 28);
		uint num7 = ReadUInt32(array, num5 + 96);
		uint num8 = ReadUInt32(array, num5 + 100);
		if (num7 == 0 || num8 == 0)
		{
			throw new InvalidDataException("未找到导出目录：" + path);
		}
		checked
		{
			int num9 = num5 + num4;
			List<PeSection> list = new List<PeSection>(num3);
			for (int i = 0; i < num3; i = unchecked(i + 1))
			{
				int num10 = num9 + i * 40;
				EnsureAvailable(array, num10, 40);
				list.Add(new PeSection(ReadAscii(array, num10, 8), num10, (int)ReadUInt32(array, num10 + 8), (int)ReadUInt32(array, num10 + 12), (int)ReadUInt32(array, num10 + 16), (int)ReadUInt32(array, num10 + 20)));
			}
			return new PeImage(path, array, num6, (int)num7, list);
		}
	}

	private static ExportInfo GetExportRva(PeImage pe, string exportName)
	{
		int num = RvaToOffset(pe, pe.ExportRva);
		uint num2 = ReadUInt32(pe.Bytes, num + 16);
		uint num3 = ReadUInt32(pe.Bytes, num + 24);
		int num4;
		int num5;
		int num6;
		checked
		{
			num4 = RvaToOffset(pe, (int)ReadUInt32(pe.Bytes, num + 28));
			num5 = RvaToOffset(pe, (int)ReadUInt32(pe.Bytes, num + 32));
			num6 = RvaToOffset(pe, (int)ReadUInt32(pe.Bytes, num + 36));
		}
		for (int i = 0; i < num3; i++)
		{
			int rva = checked((int)ReadUInt32(pe.Bytes, num5 + i * 4));
			if (string.Equals(ReadAsciiZeroTerminated(pe.Bytes, RvaToOffset(pe, rva)), exportName, StringComparison.Ordinal))
			{
				ushort num7 = ReadUInt16(pe.Bytes, num6 + checked(i * 2));
				return checked(new ExportInfo((int)ReadUInt32(pe.Bytes, num4 + num7 * 4), (int)(num2 + num7)));
			}
		}
		throw new InvalidDataException("未找到导出函数：" + exportName);
	}

	private static int RvaToOffset(PeImage pe, int rva)
	{
		checked
		{
			foreach (PeSection section in pe.Sections)
			{
				int num = Math.Max(section.VirtualSize, section.RawSize);
				if (rva >= section.VirtualAddress && rva < section.VirtualAddress + num)
				{
					int num2 = section.RawPointer + (rva - section.VirtualAddress);
					if (num2 < 0 || num2 >= pe.Bytes.Length)
					{
						break;
					}
					return num2;
				}
			}
			throw new InvalidDataException($"RVA 0x{rva:x} 未映射到文件：{pe.Path}");
		}
	}

	private static void UpdateHashCache(string directory)
	{
		string path = Path.Combine(directory, "hash_cache.json");
		if (!File.Exists(path))
		{
			return;
		}
		try
		{
			string text = Path.Combine(directory, "ssleay32.dll");
			JsonObject jsonObject = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
			if (jsonObject?["ssleay32.dll"] is JsonObject jsonObject2)
			{
				FileInfo fileInfo = new FileInfo(text);
				jsonObject2["hash"] = ComputeMd5(text);
				jsonObject2["size"] = fileInfo.Length;
				jsonObject2["mtime"] = new DateTimeOffset(fileInfo.LastWriteTimeUtc).ToUnixTimeMilliseconds();
				File.WriteAllText(path, jsonObject.ToJsonString(new JsonSerializerOptions
				{
					WriteIndented = true
				}), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
			}
		}
		catch
		{
		}
	}

	private static void StopBoxProcesses(string directory)
	{
		string value = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
		List<Process> list = new List<Process>();
		Process[] processes = Process.GetProcesses();
		foreach (Process process in processes)
		{
			bool flag = BoxProcessNames.Contains(process.ProcessName, StringComparer.OrdinalIgnoreCase);
			string text = TryGetProcessPath(process);
			bool flag2 = !string.IsNullOrWhiteSpace(text) && Path.GetFullPath(text).StartsWith(value, StringComparison.OrdinalIgnoreCase);
			if (process.Id != Environment.ProcessId && (flag | flag2))
			{
				list.Add(process);
			}
			else
			{
				process.Dispose();
			}
		}
		foreach (Process item in list.OrderBy((Process process2) => string.Equals(process2.ProcessName, "HSAng", StringComparison.OrdinalIgnoreCase) ? 1 : 0))
		{
			using (item)
			{
				try
				{
					if (!item.HasExited)
					{
						item.Kill(entireProcessTree: true);
						if (!item.WaitForExit(8000))
						{
							throw new InvalidOperationException($"无法关闭盒子进程：{item.ProcessName} PID={item.Id}");
						}
					}
				}
				catch (InvalidOperationException) when (SafeHasExited(item))
				{
				}
			}
		}
		Thread.Sleep(700);
		using ProcessCollection processCollection = new ProcessCollection(Process.GetProcessesByName("HSAng"));
		if (processCollection.Processes.Any((Process process2) => !SafeHasExited(process2)))
		{
			throw new InvalidOperationException("关闭后仍检测到 HSAng.exe，已取消补丁操作。");
		}
	}

	private static bool TryStartBox(string directory, out string error)
	{
		string fileName = Path.Combine(directory, "HSAng.exe");
		try
		{
			using Process process = Process.Start(new ProcessStartInfo
			{
				FileName = fileName,
				WorkingDirectory = directory,
				UseShellExecute = true
			});
			if (process == null)
			{
				error = "HSAng.exe 未能启动。";
				return false;
			}
			DateTimeOffset dateTimeOffset = DateTimeOffset.UtcNow.AddSeconds(20.0);
			while (DateTimeOffset.UtcNow < dateTimeOffset)
			{
				if (!SafeHasExited(process))
				{
					error = "";
					return true;
				}
				Thread.Sleep(250);
			}
			error = "20 秒内未检测到运行中的 HSAng.exe。";
			return false;
		}
		catch (Exception ex)
		{
			error = ex.Message;
			return false;
		}
	}

	private static bool SafeHasExited(Process process)
	{
		try
		{
			return process.HasExited;
		}
		catch
		{
			return true;
		}
	}

	private static string RequireInstallationDirectory(string installationDirectory)
	{
		string text = ResolveInstallationDirectory(installationDirectory);
		if (string.IsNullOrWhiteSpace(text))
		{
			throw new DirectoryNotFoundException("不是有效的炉石传说盒子目录：" + installationDirectory);
		}
		return text;
	}

	private static string? ResolveInstallationDirectory(string? path)
	{
		if (string.IsNullOrWhiteSpace(path))
		{
			return null;
		}
		string text = path.Trim().Trim('"');
		if (File.Exists(text))
		{
			if (!string.Equals(Path.GetFileName(text), "HSAng.exe", StringComparison.OrdinalIgnoreCase))
			{
				string directoryName = Path.GetDirectoryName(text);
				if (string.IsNullOrWhiteSpace(directoryName) || !File.Exists(Path.Combine(directoryName, "HSAng.exe")))
				{
					return null;
				}
				return Path.GetFullPath(directoryName);
			}
			return Path.GetFullPath(Path.GetDirectoryName(text) ?? throw new InvalidDataException("无法确定 HSAng.exe 所在目录。"));
		}
		if (!Directory.Exists(text) || !File.Exists(Path.Combine(text, "HSAng.exe")))
		{
			return null;
		}
		return Path.GetFullPath(text);
	}

	private static IEnumerable<string> FindOfficialDirectoryCandidates()
	{
		string[] directoryNames = new string[2] { "炉石传说盒子", "HSBox" };
		DriveInfo[] drives = DriveInfo.GetDrives();
		foreach (DriveInfo driveInfo in drives)
		{
			if (!driveInfo.IsReady || driveInfo.DriveType != DriveType.Fixed)
			{
				continue;
			}
			string root = driveInfo.RootDirectory.FullName;
			string[] array = directoryNames;
			foreach (string path in array)
			{
				yield return Path.Combine(root, path);
			}
			DirectoryInfo[] directories;
			try
			{
				directories = new DirectoryInfo(root).GetDirectories();
			}
			catch
			{
				continue;
			}
			DirectoryInfo[] array2 = directories;
			foreach (DirectoryInfo child in array2)
			{
				array = directoryNames;
				foreach (string path2 in array)
				{
					yield return Path.Combine(child.FullName, path2);
				}
			}
		}
	}

	private static string? ExtractExecutable(string? command)
	{
		if (string.IsNullOrWhiteSpace(command))
		{
			return null;
		}
		string text = command.Trim();
		if (text.StartsWith('"'))
		{
			int num = text.IndexOf('"', 1);
			if (num <= 1)
			{
				return null;
			}
			return text.Substring(1, num - 1);
		}
		int num2 = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
		if (num2 < 0)
		{
			return null;
		}
		return text.Substring(0, num2 + 4).Trim();
	}

	private static string? TryGetProcessPath(Process process)
	{
		try
		{
			string text = process.MainModule?.FileName;
			if (!string.IsNullOrWhiteSpace(text))
			{
				return text;
			}
		}
		catch
		{
		}
		if (!OperatingSystem.IsWindows())
		{
			return null;
		}
		nint num = OpenProcess(4096u, inheritHandle: false, process.Id);
		if (num == IntPtr.Zero)
		{
			return null;
		}
		try
		{
			int size = 32768;
			StringBuilder stringBuilder = new StringBuilder(size);
			return (QueryFullProcessImageName(num, 0, stringBuilder, ref size) && stringBuilder.Length > 0) ? stringBuilder.ToString() : null;
		}
		finally
		{
			CloseHandle(num);
		}
	}

	private static bool FilesHaveSameContent(string leftPath, string rightPath)
	{
		FileInfo fileInfo = new FileInfo(leftPath);
		FileInfo fileInfo2 = new FileInfo(rightPath);
		if (fileInfo.Length != fileInfo2.Length)
		{
			return false;
		}
		return SHA256.HashData(File.ReadAllBytes(leftPath)).AsSpan().SequenceEqual(SHA256.HashData(File.ReadAllBytes(rightPath)));
	}

	private static string ComputeMd5(string path)
	{
		return Convert.ToHexString(MD5.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
	}

	private static ushort ReadUInt16(byte[] bytes, int offset)
	{
		EnsureAvailable(bytes, offset, 2);
		return BitConverter.ToUInt16(bytes, offset);
	}

	private static uint ReadUInt32(byte[] bytes, int offset)
	{
		EnsureAvailable(bytes, offset, 4);
		return BitConverter.ToUInt32(bytes, offset);
	}

	private static void EnsureAvailable(byte[] bytes, int offset, int count)
	{
		if (offset < 0 || count < 0 || offset > bytes.Length - count)
		{
			throw new InvalidDataException("PE 文件结构越界。");
		}
	}

	private static string ReadAscii(byte[] bytes, int offset, int length)
	{
		EnsureAvailable(bytes, offset, length);
		int i = offset;
		for (int num = offset + length; i < num && bytes[i] != 0; i++)
		{
		}
		return Encoding.ASCII.GetString(bytes, offset, i - offset);
	}

	private static string ReadAsciiZeroTerminated(byte[] bytes, int offset)
	{
		EnsureAvailable(bytes, offset, 1);
		int i;
		for (i = offset; i < bytes.Length && bytes[i] != 0; i++)
		{
		}
		return Encoding.ASCII.GetString(bytes, offset, i - offset);
	}

	private static bool BytesEqual(byte[] bytes, int offset, byte[] expected)
	{
		if (offset >= 0 && offset <= bytes.Length - expected.Length)
		{
			return bytes.AsSpan(offset, expected.Length).SequenceEqual(expected);
		}
		return false;
	}

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern nint OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool QueryFullProcessImageName(nint processHandle, int flags, StringBuilder executablePath, ref int size);

	[DllImport("kernel32.dll")]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool CloseHandle(nint handle);
}
