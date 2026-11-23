using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Monitoring;

public sealed class AccountOperationCoordinator
{
	private readonly ConcurrentDictionary<string, SemaphoreSlim> _accountGates = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.Ordinal);

	public async Task RunAsync(string accountId, Func<CancellationToken, Task> operation, Action? onWaiting = null, CancellationToken cancellationToken = default(CancellationToken))
	{
		await RunAsync(accountId, async (CancellationToken token) =>
		{
			await operation(token);
			return true;
		}, onWaiting, cancellationToken);
	}

	public async Task<TResult> RunAsync<TResult>(string accountId, Func<CancellationToken, Task<TResult>> operation, Action? onWaiting = null, CancellationToken cancellationToken = default(CancellationToken))
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(accountId, "accountId");
		ArgumentNullException.ThrowIfNull(operation, "operation");
		SemaphoreSlim gate = _accountGates.GetOrAdd(accountId, (string _) => new SemaphoreSlim(1, 1));
		if (!gate.Wait(0))
		{
			onWaiting?.Invoke();
			await gate.WaitAsync(cancellationToken);
		}
		try
		{
			return await operation(cancellationToken);
		}
		finally
		{
			gate.Release();
		}
	}
}
