using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Maintenance;

namespace HsAuto.App;

internal static class BepInExRuntimeInstaller
{
	private enum PeMachine
	{
		Unknown,
		I386,
		Amd64,
		Arm64
	}

	public const string BundleDirectoryName = "BepInEx.Runtime";

	public const string WebViewPatcherFileName = "hdt_v3.dll";

	private const string WebViewPatcherRelativePath = "BepInEx\\patchers\\hdt_v3.dll";

	private const string LegacyWebViewPatcherRelativePath = "BepInEx\\patchers\\hswebcompat.dll";

	private const string CoreLibraryOverrideDirectory = "BepInEx\\corelib_override_full";

	private static readonly Version MinimumSupportedBepInExVersion = new Version(5, 4, 23, 5);

	private static readonly Version MinimumSupportedDoorstopVersion = new Version(4, 5, 0, 0);

	private static readonly string[] RequiredRuntimeFiles = new string[12]
	{
		"winhttp.dll", "doorstop_config.ini", "BepInEx\\core\\0Harmony.dll", "BepInEx\\core\\BepInEx.dll", "BepInEx\\core\\BepInEx.Preloader.dll", "BepInEx\\hsreplay\\hdt_v2.dll", "BepInEx\\corelib_override_full\\mscorlib.dll", "BepInEx\\corelib_override_full\\System.dll", "BepInEx\\corelib_override_full\\System.Core.dll", "BepInEx\\corelib_override_full\\System.Security.dll",
		"BepInEx\\corelib_override_full\\System.Net.Http.dll", "BepInEx\\corelib_override_full\\Mono.Security.dll"
	};

	public static BepInExInstallPlan CreateInstallPlan(string hearthstoneRoot)
	{
		return CreateInstallPlan(hearthstoneRoot, ResolveBundleRoot(), Path.Combine(AppContext.BaseDirectory, "hdt_v3.dll"));
	}

	internal static BepInExInstallPlan CreateInstallPlan(string hearthstoneRoot, string? bundleRoot, string webViewPatcherSource)
	{
		bool flag = IsRuntimeReady(hearthstoneRoot, out string status);
		if (!File.Exists(webViewPatcherSource))
		{
			throw new FileNotFoundException("发布包中缺少网页兼容组件 hdt_v3.dll，请重新解压完整发布包。", webViewPatcherSource);
		}
		if (!TryReadWebViewPatcherVersion(webViewPatcherSource, out Version version))
		{
			throw new InvalidDataException("发布包中的网页兼容组件无效，请重新解压完整发布包。");
		}
		string text = Path.Combine(hearthstoneRoot, "BepInEx\\patchers\\hdt_v3.dll");
		bool flag2 = FilesHaveSameContent(webViewPatcherSource, text) || (TryReadWebViewPatcherVersion(text, out Version version2) && version2 == version);
		if (bundleRoot != null)
		{
			ValidateBundle(bundleRoot, hearthstoneRoot);
		}
		string mismatchedRelativePath = "";
		bool flag3 = bundleRoot == null || IsBundleSynchronizedAtTarget(bundleRoot, hearthstoneRoot, out mismatchedRelativePath);
		string path = Path.Combine(hearthstoneRoot, "BepInEx\\patchers\\hswebcompat.dll");
		ScriptRepairFiles.EnsureNoRedirectedAncestors(path);
		if ((flag & flag3 & flag2) && !IsLegacyWebViewPatcher(path))
		{
			return new BepInExInstallPlan(RequiresInstall: false, status, Array.Empty<BepInExFileCopy>());
		}
		if (!flag && bundleRoot == null)
		{
			throw new DirectoryNotFoundException("发布包中缺少 BepInEx.Runtime，无法自动安装 BepInEx。请重新解压完整发布包。当前状态：" + status);
		}
		if (flag && !flag3)
		{
			status = "BepInEx 运行文件与发布包不一致，需要修复 " + mismatchedRelativePath;
		}
		else if (flag && !flag2)
		{
			status = "内置活动网页兼容组件需要安装或更新";
		}
		List<BepInExFileCopy> list = (from copy in ((bundleRoot == null) ? Enumerable.Empty<string>() : Directory.EnumerateFiles(bundleRoot, "*", SearchOption.AllDirectories)).Select((string sourcePath) =>
			{
				string relativePath = Path.GetRelativePath(bundleRoot, sourcePath);
				return new BepInExFileCopy(sourcePath, Path.Combine(hearthstoneRoot, relativePath), relativePath);
			})
			where !string.Equals(copy.RelativePath, "BepInEx\\patchers\\hdt_v3.dll", StringComparison.OrdinalIgnoreCase) && !string.Equals(copy.RelativePath, "BepInEx\\patchers\\hswebcompat.dll", StringComparison.OrdinalIgnoreCase) && !FilesHaveSameContent(copy.SourcePath, copy.TargetPath)
			select copy).ToList();
		if (!flag2)
		{
			list.Add(new BepInExFileCopy(webViewPatcherSource, text, "BepInEx\\patchers\\hdt_v3.dll"));
		}
		return new BepInExInstallPlan(RequiresInstall: true, status, list);
	}

	public static async Task<int> ApplyInstallPlanAsync(BepInExInstallPlan plan, string hearthstoneRoot, CancellationToken cancellationToken)
	{
		if (!plan.RequiresInstall)
		{
			return 0;
		}
		int copied = 0;
		string path = Path.Combine(hearthstoneRoot, "BepInEx\\corelib_override_full");
		if (Directory.Exists(path))
		{
			foreach (string item in Directory.EnumerateFiles(path, "UnityEngine*.dll", SearchOption.TopDirectoryOnly))
			{
				File.Delete(item);
			}
		}
		foreach (BepInExFileCopy file in plan.Files)
		{
			cancellationToken.ThrowIfCancellationRequested();
			Directory.CreateDirectory(Path.GetDirectoryName(file.TargetPath));
			IOException lastException = null;
			for (int attempt = 0; attempt < 10; attempt++)
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					File.Copy(file.SourcePath, file.TargetPath, overwrite: true);
					copied++;
					lastException = null;
				}
				catch (IOException ex)
				{
					lastException = ex;
					await Task.Delay(300, cancellationToken);
					continue;
				}
				break;
			}
			if (lastException != null)
			{
				throw new IOException("自动安装 BepInEx 文件失败：" + file.RelativePath, lastException);
			}
		}
		if (!IsRuntimeReady(hearthstoneRoot, out string status))
		{
			throw new IOException("BepInEx 文件复制完成，但完整性检查未通过：" + status);
		}
		string path2 = Path.Combine(hearthstoneRoot, "BepInEx\\patchers\\hswebcompat.dll");
		ScriptRepairFiles.EnsureNoRedirectedAncestors(path2);
		if (TryReadWebViewPatcherVersion(Path.Combine(hearthstoneRoot, "BepInEx\\patchers\\hdt_v3.dll"), out Version _) && IsLegacyWebViewPatcher(path2))
		{
			File.Delete(path2);
		}
		return copied;
	}

	public static bool IsRuntimeReady(string hearthstoneRoot, out string status)
	{
		if (string.IsNullOrWhiteSpace(hearthstoneRoot) || !File.Exists(Path.Combine(hearthstoneRoot, "Hearthstone.exe")))
		{
			status = "炉石客户端目录无效";
			return false;
		}
		string[] requiredRuntimeFiles = RequiredRuntimeFiles;
		foreach (string text in requiredRuntimeFiles)
		{
			if (!File.Exists(Path.Combine(hearthstoneRoot, text)))
			{
				status = "缺少 " + text;
				return false;
			}
		}
		string path = Path.Combine(hearthstoneRoot, "BepInEx\\corelib_override_full");
		if (Directory.Exists(path) && Directory.EnumerateFiles(path, "UnityEngine*.dll", SearchOption.TopDirectoryOnly).Any())
		{
			status = "核心类库覆盖目录混入了不兼容的 UnityEngine 程序集";
			return false;
		}
		string text2 = File.ReadAllText(Path.Combine(hearthstoneRoot, "doorstop_config.ini"));
		if (!ContainsEnabledSetting(text2) || !text2.Contains("target_assembly=BepInEx\\core\\BepInEx.Preloader.dll", StringComparison.OrdinalIgnoreCase) || !text2.Contains("dll_search_path_override = BepInEx\\corelib_override_full", StringComparison.OrdinalIgnoreCase))
		{
			status = "doorstop_config.ini 未启用适用于炉石的 BepInEx 加载配置";
			return false;
		}
		if (!TryValidateNativeLoaderArchitecture(hearthstoneRoot, out string status2))
		{
			status = status2;
			return false;
		}
		if (!TryReadFileVersion(Path.Combine(hearthstoneRoot, "BepInEx\\core\\BepInEx.dll"), out Version version) || version.CompareTo(MinimumSupportedBepInExVersion) < 0)
		{
			status = $"BepInEx 版本过旧或无法识别，需要安装 {MinimumSupportedBepInExVersion} 或更高版本";
			return false;
		}
		if (!TryReadFileVersion(Path.Combine(hearthstoneRoot, "winhttp.dll"), out Version version2) || version2.CompareTo(MinimumSupportedDoorstopVersion) < 0)
		{
			status = $"UnityDoorstop 版本过旧或无法识别，需要安装 {MinimumSupportedDoorstopVersion} 或更高版本";
			return false;
		}
		status = $"BepInEx {version} / UnityDoorstop {version2} 已就绪（{status2}）";
		return true;
	}

	private static bool ContainsEnabledSetting(string config)
	{
		return (from line in config.Split(new char[2] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
			select line.Trim()).Any((string line) => string.Equals(line, "enabled = true", StringComparison.OrdinalIgnoreCase) || string.Equals(line, "enabled=true", StringComparison.OrdinalIgnoreCase));
	}

	internal static string? ResolveBundleRoot()
	{
		return (from path in new string[3]
			{
				Environment.GetEnvironmentVariable("HSAUTO_BEPINEX_RUNTIME"),
				Path.Combine(AppContext.BaseDirectory, "BepInEx.Runtime"),
				Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..\\..\\..\\..\\..\\artifacts\\HsAuto-Package-win-x64\\BepInEx.Runtime"))
			}
			where !string.IsNullOrWhiteSpace(path)
			select Path.GetFullPath(path)).FirstOrDefault(Directory.Exists);
	}

	private static void ValidateBundle(string bundleRoot, string hearthstoneRoot)
	{
		string[] requiredRuntimeFiles = RequiredRuntimeFiles;
		foreach (string text in requiredRuntimeFiles)
		{
			if (!File.Exists(Path.Combine(bundleRoot, text)))
			{
				throw new FileNotFoundException("发布包内的 BepInEx 运行时不完整，缺少 " + text + "。请重新下载并完整解压发布包。");
			}
		}
		if (!TryReadFileVersion(Path.Combine(bundleRoot, "BepInEx\\core\\BepInEx.dll"), out Version version) || version.CompareTo(MinimumSupportedBepInExVersion) < 0)
		{
			throw new InvalidOperationException($"发布包内 BepInEx 版本过旧，需要 {MinimumSupportedBepInExVersion} 或更高版本。");
		}
		string path = Path.Combine(bundleRoot, "winhttp.dll");
		if (!TryReadFileVersion(path, out Version version2) || version2.CompareTo(MinimumSupportedDoorstopVersion) < 0)
		{
			throw new InvalidOperationException($"发布包内 UnityDoorstop 版本过旧，需要 {MinimumSupportedDoorstopVersion} 或更高版本。");
		}
		if (Directory.EnumerateFiles(Path.Combine(bundleRoot, "BepInEx\\corelib_override_full"), "UnityEngine*.dll", SearchOption.TopDirectoryOnly).Any())
		{
			throw new InvalidOperationException("发布包内核心类库覆盖目录不得包含 UnityEngine 程序集。");
		}
		string path2 = Path.Combine(hearthstoneRoot, "Hearthstone.exe");
		if (File.Exists(path2))
		{
			if (!TryReadPeMachine(path2, out var machine))
			{
				throw new IOException("无法读取 Hearthstone.exe 的位数，无法确认 BepInEx 运行时是否兼容。");
			}
			if (!TryReadPeMachine(path, out var machine2))
			{
				throw new IOException("无法读取发布包内 BepInEx.Runtime\\winhttp.dll 的位数，无法确认 BepInEx 运行时是否兼容。");
			}
			if (machine != machine2)
			{
				throw new InvalidOperationException($"发布包内 BepInEx native loader 位数不匹配：炉石客户端是 {FormatMachine(machine)}，但 {"BepInEx.Runtime"}\\winhttp.dll 是 {FormatMachine(machine2)}。" + "请换用与 Hearthstone.exe 位数一致的 BepInEx_win_x64 或 BepInEx_win_x86 运行时。");
			}
		}
	}

	private static bool IsBundleSynchronizedAtTarget(string bundleRoot, string hearthstoneRoot, out string mismatchedRelativePath)
	{
		foreach (string item in Directory.EnumerateFiles(bundleRoot, "*", SearchOption.AllDirectories))
		{
			string relativePath = Path.GetRelativePath(bundleRoot, item);
			if (!string.Equals(relativePath, "BepInEx\\patchers\\hdt_v3.dll", StringComparison.OrdinalIgnoreCase) && !FilesHaveSameContent(item, Path.Combine(hearthstoneRoot, relativePath)))
			{
				mismatchedRelativePath = relativePath;
				return false;
			}
		}
		mismatchedRelativePath = "";
		return true;
	}

	private static bool FilesHaveSameContent(string firstPath, string secondPath)
	{
		if (!File.Exists(firstPath) || !File.Exists(secondPath))
		{
			return false;
		}
		try
		{
			FileInfo fileInfo = new FileInfo(firstPath);
			FileInfo fileInfo2 = new FileInfo(secondPath);
			if (fileInfo.Length != fileInfo2.Length)
			{
				return false;
			}
			using FileStream source = File.OpenRead(firstPath);
			using FileStream source2 = File.OpenRead(secondPath);
			return SHA256.HashData(source).AsSpan().SequenceEqual(SHA256.HashData(source2));
		}
		catch (IOException)
		{
			return false;
		}
		catch (UnauthorizedAccessException)
		{
			return false;
		}
	}

	private static bool TryReadWebViewPatcherVersion(string path, out Version? version)
	{
		version = null;
		try
		{
			AssemblyName assemblyName = AssemblyName.GetAssemblyName(path);
			version = assemblyName.Version;
			return assemblyName.Name == "hdt_v3" && version != null;
		}
		catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException || ex is BadImageFormatException) ? true : false)
		{
			return false;
		}
	}

	private static bool IsLegacyWebViewPatcher(string path)
	{
		try
		{
			string name = AssemblyName.GetAssemblyName(path).Name;
			return (name == "hswebcompat" || name == "hdt_v3") ? true : false;
		}
		catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException || ex is BadImageFormatException) ? true : false)
		{
			return false;
		}
	}

	private static bool TryValidateNativeLoaderArchitecture(string hearthstoneRoot, out string status)
	{
		if (!TryReadPeMachine(Path.Combine(hearthstoneRoot, "Hearthstone.exe"), out var machine))
		{
			status = "无法读取 Hearthstone.exe 的位数";
			return false;
		}
		if (!TryReadPeMachine(Path.Combine(hearthstoneRoot, "winhttp.dll"), out var machine2))
		{
			status = "无法读取 winhttp.dll 的位数";
			return false;
		}
		if (machine != machine2)
		{
			status = $"winhttp.dll 位数不匹配：炉石客户端是 {FormatMachine(machine)}，当前 BepInEx loader 是 {FormatMachine(machine2)}";
			return false;
		}
		status = FormatMachine(machine);
		return true;
	}

	private static bool TryReadFileVersion(string path, out Version version)
	{
		version = new Version(0, 0);
		if (!File.Exists(path))
		{
			return false;
		}
		try
		{
			return Version.TryParse(FileVersionInfo.GetVersionInfo(path).FileVersion, out version);
		}
		catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) ? true : false)
		{
			return false;
		}
	}

	private static bool TryReadPeMachine(string path, out PeMachine machine)
	{
		machine = PeMachine.Unknown;
		if (!File.Exists(path))
		{
			return false;
		}
		try
		{
			using FileStream fileStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			using BinaryReader binaryReader = new BinaryReader(fileStream);
			if (fileStream.Length < 64 || binaryReader.ReadUInt16() != 23117)
			{
				return false;
			}
			fileStream.Seek(60L, SeekOrigin.Begin);
			int num = binaryReader.ReadInt32();
			if (num <= 0 || num > fileStream.Length - 6)
			{
				return false;
			}
			fileStream.Seek(num, SeekOrigin.Begin);
			if (binaryReader.ReadUInt32() != 17744)
			{
				return false;
			}
			machine = binaryReader.ReadUInt16() switch
			{
				332 => PeMachine.I386, 
				34404 => PeMachine.Amd64, 
				43620 => PeMachine.Arm64, 
				_ => PeMachine.Unknown, 
			};
			return machine != PeMachine.Unknown;
		}
		catch (IOException)
		{
			return false;
		}
		catch (UnauthorizedAccessException)
		{
			return false;
		}
	}

	private static string FormatMachine(PeMachine machine)
	{
		return machine switch
		{
			PeMachine.I386 => "x86", 
			PeMachine.Amd64 => "x64", 
			PeMachine.Arm64 => "ARM64", 
			_ => "未知位数", 
		};
	}
}
