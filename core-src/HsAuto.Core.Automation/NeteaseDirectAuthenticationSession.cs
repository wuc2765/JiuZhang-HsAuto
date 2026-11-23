using System;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Automation;

internal sealed class NeteaseDirectAuthenticationSession
{
	private readonly Func<NeteaseDirectRequestProfile?> _load;

	private readonly Func<int, string, CancellationToken, Task<NeteaseDirectRequestProfile>> _recover;

	private readonly TimeProvider _clock;

	private CancellationToken _lifetimeToken;

	private int _processId;

	private string _rejected = "";

	private Task<NeteaseDirectRequestProfile>? _pending;

	private DateTimeOffset _retryAt;

	private NeteaseDirectRequestProfile? _profile;

	internal bool Ready { get; private set; }

	internal bool NeedsAttention => _pending?.IsCompleted ?? (_clock.GetUtcNow() >= _retryAt);

	internal event Action<string>? Log;

	internal NeteaseDirectAuthenticationSession(Func<NeteaseDirectRequestProfile?>? load = null, Func<int, string, CancellationToken, Task<NeteaseDirectRequestProfile>>? recover = null, TimeProvider? clock = null)
	{
		_load = load ?? new Func<NeteaseDirectRequestProfile>(NeteaseDirectAuthenticationWorker.TryLoad);
		_recover = recover ?? ((Func<int, string, CancellationToken, Task<NeteaseDirectRequestProfile>>)((int pid, string rejected, CancellationToken token) => NeteaseDirectAuthenticationWorker.RecoverAsync(pid, rejected, token, (string message) =>
		{
			Log?.Invoke("鉴权采集进度：" + message);
		})));
		_clock = clock ?? TimeProvider.System;
	}

	internal async Task<bool> InitializeAsync(int processId, CancellationToken token)
	{
		_processId = processId;
		_lifetimeToken = token;
		_profile = await Task.Run(_load, token).ConfigureAwait(continueOnCapturedContext: false);
		Ready = (object)_profile != null;
		if (!Ready)
		{
			BeginRecovery();
		}
		return Ready;
	}

	internal void BeginRecovery()
	{
		Task<NeteaseDirectRequestProfile> pending = _pending;
		if (pending != null && !pending.IsCompleted)
		{
			return;
		}
		if ((object)_profile != null)
		{
			_rejected = NeteaseDirectAuthenticationWorker.Fingerprint(_profile);
		}
		Ready = false;
		if (!(_clock.GetUtcNow() < _retryAt))
		{
			_pending = _recover(_processId, _rejected, _lifetimeToken);
			_pending.ContinueWith((Task<NeteaseDirectRequestProfile> task) =>
			{
				_ = task.Exception;
			}, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
			Log?.Invoke("鉴权尚未就绪，已通知独立采集进程；多个账号共用一次采集，当前对局继续等待");
		}
	}

	internal async Task RefreshBeforeMatchAsync(Func<CancellationToken, Task> reload, CancellationToken token)
	{
		if (!Ready)
		{
			NeteaseDirectRequestProfile neteaseDirectRequestProfile = await Task.Run(_load, token).ConfigureAwait(continueOnCapturedContext: false);
			if ((object)neteaseDirectRequestProfile != null && NeteaseDirectAuthenticationWorker.Fingerprint(neteaseDirectRequestProfile) != _rejected)
			{
				_pending = Task.FromResult(neteaseDirectRequestProfile);
			}
			await TryResumeAsync(reload, token).ConfigureAwait(continueOnCapturedContext: false);
		}
	}

	internal async Task<bool> TryResumeAsync(Func<CancellationToken, Task> reload, CancellationToken token)
	{
		if (Ready)
		{
			return true;
		}
		token.ThrowIfCancellationRequested();
		if (_pending == null)
		{
			BeginRecovery();
			return false;
		}
		if (!_pending.IsCompleted)
		{
			return false;
		}
		Task<NeteaseDirectRequestProfile> pending = _pending;
		_pending = null;
		try
		{
			_profile = await pending.ConfigureAwait(continueOnCapturedContext: false);
			await reload(token).ConfigureAwait(continueOnCapturedContext: false);
			Ready = true;
			_retryAt = DateTimeOffset.MinValue;
			Log?.Invoke("已加载共享采集结果，恢复当前账号直连推荐");
			return true;
		}
		catch (Exception ex) when (!(ex is OperationCanceledException) || !token.IsCancellationRequested)
		{
			_retryAt = _clock.GetUtcNow().AddSeconds(15.0);
			Log?.Invoke("鉴权恢复暂未完成，15 秒后自动重试：" + ex.Message);
			return false;
		}
	}
}
