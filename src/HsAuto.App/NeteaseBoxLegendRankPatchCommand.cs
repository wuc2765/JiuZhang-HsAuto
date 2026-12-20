using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using HsAuto.Core.Automation;
using HsAuto.Core.Maintenance;

namespace HsAuto.App;

internal static class NeteaseBoxLegendRankPatchCommand
{
	private sealed record PatchCommandEnvelope(bool Success, bool RequestedEnabled, NeteaseBoxLegendRankPatchResult? Result, string Error);

	private sealed record PatchCommandAuthorization(bool RequestedEnabled, DateTime ExpiresAtUtc, string Nonce, string? InstallationDirectory = null, bool RequireOriginal = false);

	private const string CommandArgument = "--netease-box-legend-rank-patch";

	private const string ResultFileArgument = "--result-file";

	private const string AuthorizationFileArgument = "--authorization-file";

	private static readonly JsonSerializerOptions ResultJsonOptions = new JsonSerializerOptions
	{
		PropertyNameCaseInsensitive = true,
		WriteIndented = true
	};

	public static bool TryExecute(string[] args, out int exitCode)
	{
		exitCode = 0;
		int num = Array.FindIndex(args, (string argument) => string.Equals(argument, "--netease-box-legend-rank-patch", StringComparison.OrdinalIgnoreCase));
		if (num < 0)
		{
			return false;
		}
		string text = ((num + 1 < args.Length) ? args[num + 1].Trim() : "");
		bool flag = text.Equals("install", StringComparison.OrdinalIgnoreCase);
		bool num2 = flag || text.Equals("restore", StringComparison.OrdinalIgnoreCase);
		string text2 = ReadArgumentValue(args, "--result-file");
		PatchCommandEnvelope envelope;
		if (!num2)
		{
			envelope = new PatchCommandEnvelope(Success: false, RequestedEnabled: false, null, "补丁命令必须指定 install 或 restore。");
			exitCode = 2;
		}
		else
		{
			try
			{
				PatchCommandAuthorization patchCommandAuthorization = ValidateAndConsumeAuthorization(ReadArgumentValue(args, "--authorization-file"), flag);
				NeteaseBoxLegendRankPatchResult result = NeteaseBoxLegendRankPatch.ApplyAndRestart(flag, patchCommandAuthorization.InstallationDirectory, patchCommandAuthorization.RequireOriginal);
				envelope = new PatchCommandEnvelope(Success: true, flag, result, "");
			}
			catch (Exception ex)
			{
				envelope = new PatchCommandEnvelope(Success: false, flag, null, ex.Message);
				exitCode = 1;
			}
		}
		if (!string.IsNullOrWhiteSpace(text2))
		{
			try
			{
				WriteResult(text2, envelope);
			}
			catch
			{
				exitCode = 3;
			}
		}
		return true;
	}

	public static async Task<NeteaseBoxLegendRankPatchResult> RunElevatedAsync(bool enabled, string? installationDirectory = null, bool requireOriginal = false)
	{
		string packageDataPath = ApplicationStoragePaths.GetPackageDataPath("runtime", "box-rank-patch");
		Directory.CreateDirectory(packageDataPath);
		string resultPath = Path.Combine(packageDataPath, $"operation-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
		string authorizationPath = Path.Combine(packageDataPath, $"authorization-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
		try
		{
			PatchCommandAuthorization value = new PatchCommandAuthorization(enabled, DateTime.UtcNow.AddMinutes(2.0), Guid.NewGuid().ToString("N"), installationDirectory, requireOriginal);
			await File.WriteAllTextAsync(authorizationPath, JsonSerializer.Serialize(value, ResultJsonOptions));
			string text = Path.Combine(AppContext.BaseDirectory, "HsAuto.exe");
			string text2 = (File.Exists(text) ? text : Environment.ProcessPath);
			if (string.IsNullOrWhiteSpace(text2) || !File.Exists(text2))
			{
				throw new FileNotFoundException("无法定位当前 HsAuto.exe，不能启动管理员补丁进程。");
			}
			ProcessStartInfo processStartInfo = new ProcessStartInfo
			{
				FileName = text2,
				WorkingDirectory = AppContext.BaseDirectory,
				UseShellExecute = true,
				Verb = "runas",
				WindowStyle = ProcessWindowStyle.Hidden
			};
			processStartInfo.ArgumentList.Add("--netease-box-legend-rank-patch");
			processStartInfo.ArgumentList.Add(enabled ? "install" : "restore");
			processStartInfo.ArgumentList.Add("--result-file");
			processStartInfo.ArgumentList.Add(resultPath);
			processStartInfo.ArgumentList.Add("--authorization-file");
			processStartInfo.ArgumentList.Add(authorizationPath);
			Process process;
			try
			{
				process = Process.Start(processStartInfo) ?? throw new InvalidOperationException("管理员补丁进程未能启动。");
			}
			catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
			{
				throw new OperationCanceledException("已取消管理员权限确认。", ex);
			}
			using (process)
			{
				await process.WaitForExitAsync();
				if (!File.Exists(resultPath))
				{
					throw new InvalidOperationException($"补丁进程未返回执行结果（退出代码 {process.ExitCode}）。");
				}
				PatchCommandEnvelope patchCommandEnvelope = JsonSerializer.Deserialize<PatchCommandEnvelope>(await File.ReadAllTextAsync(resultPath), ResultJsonOptions) ?? throw new InvalidDataException("补丁进程返回了无效结果。");
				if (!patchCommandEnvelope.Success || (object)patchCommandEnvelope.Result == null)
				{
					throw new InvalidOperationException(string.IsNullOrWhiteSpace(patchCommandEnvelope.Error) ? $"补丁操作失败（退出代码 {process.ExitCode}）。" : patchCommandEnvelope.Error);
				}
				return patchCommandEnvelope.Result;
			}
		}
		finally
		{
			try
			{
				if (File.Exists(resultPath))
				{
					File.Delete(resultPath);
				}
				if (File.Exists(authorizationPath))
				{
					File.Delete(authorizationPath);
				}
			}
			catch
			{
			}
		}
	}

	private static PatchCommandAuthorization ValidateAndConsumeAuthorization(string? authorizationPath, bool requestedEnabled)
	{
		if (string.IsNullOrWhiteSpace(authorizationPath))
		{
			throw new UnauthorizedAccessException("补丁命令缺少一次性授权。");
		}
		string fullPath = Path.GetFullPath(authorizationPath);
		string value = Path.GetFullPath(ApplicationStoragePaths.GetPackageDataPath("runtime", "box-rank-patch")).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
		if (!fullPath.StartsWith(value, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
		{
			throw new UnauthorizedAccessException("补丁命令授权文件路径无效。");
		}
		PatchCommandAuthorization patchCommandAuthorization;
		try
		{
			patchCommandAuthorization = JsonSerializer.Deserialize<PatchCommandAuthorization>(File.ReadAllText(fullPath), ResultJsonOptions) ?? throw new InvalidDataException("补丁命令授权为空。");
		}
		finally
		{
			File.Delete(fullPath);
		}
		if (patchCommandAuthorization.RequestedEnabled != requestedEnabled || patchCommandAuthorization.ExpiresAtUtc <= DateTime.UtcNow || patchCommandAuthorization.ExpiresAtUtc > DateTime.UtcNow.AddMinutes(3.0) || string.IsNullOrWhiteSpace(patchCommandAuthorization.Nonce))
		{
			throw new UnauthorizedAccessException("补丁命令一次性授权已失效。");
		}
		return patchCommandAuthorization;
	}

	private static string? ReadArgumentValue(string[] args, string name)
	{
		for (int i = 0; i + 1 < args.Length; i++)
		{
			if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
			{
				return args[i + 1];
			}
		}
		return null;
	}

	private static void WriteResult(string resultPath, PatchCommandEnvelope envelope)
	{
		string fullPath = Path.GetFullPath(resultPath);
		Directory.CreateDirectory(Path.GetDirectoryName(fullPath) ?? throw new InvalidOperationException("无法确定补丁结果目录。"));
		string text = fullPath + $".{Environment.ProcessId}.tmp";
		try
		{
			File.WriteAllText(text, JsonSerializer.Serialize(envelope, ResultJsonOptions));
			File.Move(text, fullPath, overwrite: true);
		}
		finally
		{
			if (File.Exists(text))
			{
				File.Delete(text);
			}
		}
	}
}
