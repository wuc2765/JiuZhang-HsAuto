using System;
using System.Threading.Tasks;

namespace HsAuto.Core.Strategy;

internal static class NeteaseDirectAuthenticationRecoveryCoordinator
{
	private sealed record ActiveRecovery(long Generation, Guid OwnerId, TaskCompletionSource<NeteaseDirectAuthenticationRecoveryResult> Completion);

	private static readonly object Sync = new object();

	private static ActiveRecovery? _active;

	private static long _nextGeneration;

	public static NeteaseDirectAuthenticationRecoveryLease Join(Guid participantId)
	{
		ActiveRecovery activeRecovery;
		bool isOwner;
		lock (Sync)
		{
			if ((object)_active == null)
			{
				activeRecovery = (_active = new ActiveRecovery(++_nextGeneration, participantId, new TaskCompletionSource<NeteaseDirectAuthenticationRecoveryResult>(TaskCreationOptions.RunContinuationsAsynchronously)));
				isOwner = true;
				ExpireAsync(activeRecovery.Generation);
			}
			else
			{
				activeRecovery = _active;
				isOwner = activeRecovery.OwnerId == participantId;
			}
		}
		return new NeteaseDirectAuthenticationRecoveryLease(activeRecovery.Generation, isOwner, activeRecovery.Completion.Task);
	}

	public static bool Complete(Guid participantId, long generation, bool succeeded, string failureReason = "")
	{
		TaskCompletionSource<NeteaseDirectAuthenticationRecoveryResult> completion;
		lock (Sync)
		{
			if ((object)_active == null || _active.Generation != generation || _active.OwnerId != participantId)
			{
				return false;
			}
			completion = _active.Completion;
			_active = null;
		}
		completion.TrySetResult(new NeteaseDirectAuthenticationRecoveryResult(succeeded, failureReason));
		return true;
	}

	private static async Task ExpireAsync(long generation)
	{
		await Task.Delay(TimeSpan.FromMinutes(4.0)).ConfigureAwait(continueOnCapturedContext: false);
		TaskCompletionSource<NeteaseDirectAuthenticationRecoveryResult> completion;
		lock (Sync)
		{
			if ((object)_active == null || _active.Generation != generation)
			{
				return;
			}
			completion = _active.Completion;
			_active = null;
		}
		completion.TrySetResult(new NeteaseDirectAuthenticationRecoveryResult(Succeeded: false, "盒子鉴权更新协调超时，已允许其他账号重新尝试。"));
	}

	internal static void ResetForTests()
	{
		TaskCompletionSource<NeteaseDirectAuthenticationRecoveryResult> taskCompletionSource;
		lock (Sync)
		{
			taskCompletionSource = _active?.Completion;
			_active = null;
			_nextGeneration = 0L;
		}
		taskCompletionSource?.TrySetResult(new NeteaseDirectAuthenticationRecoveryResult(Succeeded: false, "测试重置"));
	}
}
