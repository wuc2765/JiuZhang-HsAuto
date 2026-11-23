using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Monitoring;

public sealed class AccountRecoveryRequestCoordinator
{
	private readonly ConcurrentDictionary<AccountRecoveryTarget, Lazy<Task<bool>>> _active = new ConcurrentDictionary<AccountRecoveryTarget, Lazy<Task<bool>>>();

	public Task<bool> RunAsync(AccountRecoveryRequest request, SemaphoreSlim maintenanceGate, Func<bool> isCurrent, Func<CancellationToken, Task<bool>> recover, Action? onCoalesced = null, Action? onSuperseded = null, CancellationToken cancellationToken = default(CancellationToken), Func<int, TimeSpan>? retryDelay = null, Action<int, TimeSpan>? onRetry = null)
	{
		if (!request.IsValid)
		{
			return Task.FromResult(result: false);
		}
		Lazy<Task<bool>> lazy = new Lazy<Task<bool>>(() => RunCoreAsync(maintenanceGate, isCurrent, recover, onSuperseded, cancellationToken, retryDelay, onRetry), LazyThreadSafetyMode.ExecutionAndPublication);
		Lazy<Task<bool>> orAdd = _active.GetOrAdd(request.Target, lazy);
		if (orAdd != lazy)
		{
			onCoalesced?.Invoke();
		}
		return AwaitAndRemoveAsync(request.Target, orAdd);
	}

	private static async Task<bool> RunCoreAsync(SemaphoreSlim maintenanceGate, Func<bool> isCurrent, Func<CancellationToken, Task<bool>> recover, Action? onSuperseded, CancellationToken cancellationToken, Func<int, TimeSpan>? retryDelay, Action<int, TimeSpan>? onRetry)
	{
		int attempt = 1;
		while (true)
		{
			await maintenanceGate.WaitAsync(cancellationToken);
			try
			{
				if (!isCurrent())
				{
					onSuperseded?.Invoke();
					return true;
				}
				if (await recover(cancellationToken))
				{
					return true;
				}
			}
			finally
			{
				maintenanceGate.Release();
			}
			if (retryDelay == null)
			{
				return false;
			}
			if (!isCurrent())
			{
				break;
			}
			TimeSpan timeSpan = retryDelay(attempt);
			onRetry?.Invoke(attempt, timeSpan);
			await Task.Delay(timeSpan, cancellationToken);
			attempt++;
		}
		return true;
	}

	private async Task<bool> AwaitAndRemoveAsync(AccountRecoveryTarget target, Lazy<Task<bool>> active)
	{
		try
		{
			return await active.Value;
		}
		finally
		{
			((ICollection<KeyValuePair<AccountRecoveryTarget, Lazy<Task<bool>>>>)_active).Remove(new KeyValuePair<AccountRecoveryTarget, Lazy<Task<bool>>>(target, active));
		}
	}
}
