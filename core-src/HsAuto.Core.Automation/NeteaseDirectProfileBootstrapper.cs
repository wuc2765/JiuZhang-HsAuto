using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Monitoring;

namespace HsAuto.Core.Automation;

/// <summary>
/// Non-injecting replacement for the official Box profile capture.
/// It only reads the logged-in HSAng profile from %APPDATA%\HSAng\user.dat,
/// optionally after the user starts/opens the Box; it never injects into HSAng.
/// </summary>
public sealed class NeteaseDirectProfileBootstrapper
{
	private sealed class NoopDisposable : IDisposable
	{
		public void Dispose()
		{
		}
	}

	internal static bool SupportsPredictorExchangeTap => false;

	public event Action<string>? Log;

	public Task<NeteaseDirectRequestProfile> CaptureAndSaveAsync(int hsAngProcessId, CancellationToken cancellationToken, TimeSpan? timeout = null, Func<NeteaseDirectRequestProfile, Task>? beforeSave = null, Func<Task>? afterAttach = null)
	{
		return CaptureAndSaveAsync(
			hsAngProcessId,
			cancellationToken,
			timeout,
			beforeSave,
			afterAttach,
			NeteaseAccountSession.OpenAsync,
			static profile => NeteaseDirectRequestProfileStore.Save(profile),
			TimeSpan.FromSeconds(1.0));
	}

	internal async Task<NeteaseDirectRequestProfile> CaptureAndSaveAsync(
		int hsAngProcessId,
		CancellationToken cancellationToken,
		TimeSpan? timeout,
		Func<NeteaseDirectRequestProfile, Task>? beforeSave,
		Func<Task>? afterAttach,
		Func<CancellationToken, Task<NeteaseDirectRequestProfile?>> openSession,
		Action<NeteaseDirectRequestProfile> saveProfile,
		TimeSpan? pollInterval = null)
	{
		TimeSpan delay = pollInterval ?? TimeSpan.FromSeconds(1.0);
		DateTimeOffset deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromMinutes(3.0));
		Log?.Invoke("正在读取网易盒子登录资料建立推荐会话（无注入，不修改盒子）。");
		if (afterAttach != null)
		{
			await afterAttach().ConfigureAwait(continueOnCapturedContext: false);
		}
		Exception? lastValidationError = null;
		string? lastLoggedValidationMessage = null;
		while (!cancellationToken.IsCancellationRequested)
		{
			if (HasProcessExited(hsAngProcessId))
			{
				throw new InvalidOperationException("盒子已退出，等待重新采集");
			}
			NeteaseDirectRequestProfile? profile = null;
			try
			{
				profile = await openSession(cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex) when (!MemoryFailure.Is(ex))
			{
				lastValidationError = ex;
				if (!string.Equals(lastLoggedValidationMessage, ex.Message, StringComparison.Ordinal))
				{
					lastLoggedValidationMessage = ex.Message;
					Log?.Invoke("读取网易盒子登录资料暂未就绪，等待重试：" + ex.Message);
				}
			}
			if (profile != null)
			{
				bool validated = true;
				if (beforeSave != null)
				{
					try
					{
						await beforeSave(profile).ConfigureAwait(continueOnCapturedContext: false);
					}
					catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
					{
						throw;
					}
					catch (Exception ex) when (!MemoryFailure.Is(ex))
					{
						validated = false;
						lastValidationError = ex;
						if (!string.Equals(lastLoggedValidationMessage, ex.Message, StringComparison.Ordinal))
						{
							lastLoggedValidationMessage = ex.Message;
							Log?.Invoke("网易盒子登录资料尚未通过在线验证，等待刷新后重试：" + ex.Message);
						}
					}
				}
				if (validated)
				{
					saveProfile(profile.AuthenticationOnly());
					Log?.Invoke("已从 HSAng user.dat 建立并验证保存推荐会话，本次无需注入盒子。");
					return profile;
				}
			}
			if (DateTimeOffset.UtcNow >= deadline)
			{
				break;
			}
			await Task.Delay(delay, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		}
		cancellationToken.ThrowIfCancellationRequested();
		if (lastValidationError != null)
		{
			throw new NeteaseDirectAuthenticationException("网易盒子登录资料未通过在线鉴权验证，请重新登录网易盒子后重试：" + lastValidationError.Message, lastValidationError);
		}
		throw new NeteaseDirectAuthenticationException("未能从网易盒子登录资料建立推荐会话，请打开并登录网易盒子后重试。");
	}

	private static bool HasProcessExited(int processId)
	{
		if (processId <= 0)
		{
			return false;
		}
		try
		{
			using Process process = Process.GetProcessById(processId);
			return process.HasExited;
		}
		catch (ArgumentException)
		{
			return true;
		}
		catch (InvalidOperationException)
		{
			return true;
		}
		catch (Win32Exception)
		{
			return false;
		}
	}

	public async Task<NeteaseDirectRequestProfile> StartFreshBoxAndCaptureAsync(string executablePath, CancellationToken cancellationToken, TimeSpan? timeout = null, Func<int, Task>? verifyStarted = null, Func<NeteaseDirectRequestProfile, Task>? beforeSave = null)
	{
		if (!File.Exists(executablePath))
		{
			throw new FileNotFoundException("未找到网易盒子客户端。", executablePath);
		}
		using Process? process = Process.Start(new ProcessStartInfo(executablePath)
		{
			UseShellExecute = true,
			WorkingDirectory = Path.GetDirectoryName(executablePath) ?? AppContext.BaseDirectory,
			WindowStyle = ProcessWindowStyle.Normal
		});
		if (process == null)
		{
			throw new InvalidOperationException("网易盒子未能启动。");
		}
		if (verifyStarted != null)
		{
			await verifyStarted(process.Id).ConfigureAwait(continueOnCapturedContext: false);
		}
		return await CaptureAndSaveAsync(process.Id, cancellationToken, timeout, beforeSave, null).ConfigureAwait(continueOnCapturedContext: false);
	}

	internal IDisposable StartPredictorExchangeTap(int hsAngProcessId, Action<NeteaseBoxPredictorExchange> onExchange)
	{
		_ = hsAngProcessId;
		_ = onExchange;
		Log?.Invoke("无注入模式未启用盒子原包监听。");
		return new NoopDisposable();
	}
}
