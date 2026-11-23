using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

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

	public event Action<string>? Log;

	public async Task<NeteaseDirectRequestProfile> CaptureAndSaveAsync(int hsAngProcessId, CancellationToken cancellationToken, TimeSpan? timeout = null, Func<NeteaseDirectRequestProfile, Task>? beforeSave = null, Func<Task>? afterAttach = null)
	{
		_ = hsAngProcessId;
		DateTimeOffset deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromMinutes(3.0));
		Log?.Invoke("正在读取网易盒子登录资料建立推荐会话（无注入，不修改盒子）。");
		while (!cancellationToken.IsCancellationRequested)
		{
			NeteaseDirectRequestProfile? profile = await NeteaseAccountSession.OpenAsync(cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			if (profile != null)
			{
				_ = afterAttach;
				_ = beforeSave;
				NeteaseDirectRequestProfileStore.Save(profile.AuthenticationOnly());
				Log?.Invoke("已从 HSAng user.dat 建立并保存推荐会话，本次无需注入盒子。");
				return profile;
			}
			if (DateTimeOffset.UtcNow >= deadline)
			{
				break;
			}
			await Task.Delay(1000, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		}
		throw new NeteaseDirectAuthenticationException("未能从网易盒子登录资料建立推荐会话，请打开并登录网易盒子后重试。");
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
