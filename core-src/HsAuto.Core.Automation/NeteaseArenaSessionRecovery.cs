using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Automation;

internal static class NeteaseArenaSessionRecovery
{
	internal sealed record Result<T>(T Value, int RequestCount);

	internal static async Task<Result<T>> RunAsync<T>(Func<TimeSpan, CancellationToken, Task<T>> send, Func<T, bool> accept, CancellationToken token, TimeSpan? budget = null)
	{
		using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
		deadline.CancelAfter(budget ?? TimeSpan.FromSeconds(2.0));
		List<Task<T>> calls = new List<Task<T>>(6);
		T last = default;
		bool hasLast = false;
		Exception failure = null;
		try
		{
			for (int batch = 0; batch < 3; batch++)
			{
				deadline.Token.ThrowIfCancellationRequested();
				List<Task<T>> pending = new List<Task<T>>
				{
					send(TimeSpan.Zero, deadline.Token),
					send(TimeSpan.FromMilliseconds(30.0), deadline.Token)
				};
				calls.AddRange(pending);
				while (pending.Count > 0)
				{
					Task<T> task = await Task.WhenAny(pending).WaitAsync(deadline.Token).ConfigureAwait(continueOnCapturedContext: false);
					pending.Remove(task);
					try
					{
						last = await task.ConfigureAwait(continueOnCapturedContext: false);
						hasLast = true;
						if (accept(last))
						{
							return new Result<T>(last, calls.Count);
						}
					}
					catch (Exception ex) when (!(ex is OperationCanceledException) && !(ex is NeteaseAuthenticationException))
					{
						failure = ex;
					}
				}
			}
		}
		catch (OperationCanceledException) when (!token.IsCancellationRequested)
		{
		}
		finally
		{
			deadline.Cancel();
			foreach (Task<T> item in calls)
			{
				item.ContinueWith((Task<T> t) =>
				{
					_ = t.Exception;
				}, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
			}
		}
		token.ThrowIfCancellationRequested();
		if (hasLast)
		{
			return new Result<T>(last, calls.Count);
		}
		throw failure ?? new TimeoutException("更强AI2.0 本轮会话恢复已到时，下一轮按最新局面重试");
	}
}
