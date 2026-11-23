using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Monitoring;

public sealed class AccountRecoveryWorkflow
{
	private readonly AccountOperationCoordinator _accountOperations;

	private readonly SemaphoreSlim _recoveryQueue = new SemaphoreSlim(1, 1);

	private readonly ConcurrentDictionary<string, Lazy<Task<AccountRecoveryOutcome>>> _activeRecoveries = new ConcurrentDictionary<string, Lazy<Task<AccountRecoveryOutcome>>>(StringComparer.Ordinal);

	public AccountRecoveryWorkflow(AccountOperationCoordinator accountOperations)
	{
		_accountOperations = accountOperations;
	}

	public Task<AccountRecoveryOutcome> RunAsync(string accountId, AccountRecoveryOperations operations, Action? onRecoveryQueued = null, Action? onAccountOperationWaiting = null, Action? onRecoveryCoalesced = null, CancellationToken cancellationToken = default(CancellationToken), Func<bool>? shouldRecover = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(accountId, "accountId");
		ArgumentNullException.ThrowIfNull(operations, "operations");
		Lazy<Task<AccountRecoveryOutcome>> lazy = new Lazy<Task<AccountRecoveryOutcome>>(() => RunCoreAsync(accountId, operations, onRecoveryQueued, onAccountOperationWaiting, cancellationToken, shouldRecover), LazyThreadSafetyMode.ExecutionAndPublication);
		Lazy<Task<AccountRecoveryOutcome>> orAdd = _activeRecoveries.GetOrAdd(accountId, lazy);
		if (orAdd != lazy)
		{
			onRecoveryCoalesced?.Invoke();
		}
		return AwaitAndRemoveRecoveryAsync(accountId, orAdd);
	}

	private async Task<AccountRecoveryOutcome> RunCoreAsync(string accountId, AccountRecoveryOperations operations, Action? onRecoveryQueued, Action? onAccountOperationWaiting, CancellationToken cancellationToken, Func<bool>? shouldRecover)
	{
		if (!_recoveryQueue.Wait(0))
		{
			onRecoveryQueued?.Invoke();
			await _recoveryQueue.WaitAsync(cancellationToken);
		}
		try
		{
			return await _accountOperations.RunAsync(accountId, async (CancellationToken token) =>
			{
				token.ThrowIfCancellationRequested();
				Func<bool>? func = shouldRecover;
				if (func != null && !func())
				{
					return AccountRecoveryOutcome.Superseded;
				}
				await operations.StopBotAsync(token);
				token.ThrowIfCancellationRequested();
				await operations.StopClientAsync(token);
				token.ThrowIfCancellationRequested();
				await operations.WaitBeforeRestartAsync(token);
				return (!(await operations.EnsureClientAsync(token))) ? AccountRecoveryOutcome.ClientStartFailed : ((!(await operations.StartBotAsync(token))) ? AccountRecoveryOutcome.BotStartFailed : AccountRecoveryOutcome.Success);
			}, onAccountOperationWaiting, cancellationToken);
		}
		finally
		{
			_recoveryQueue.Release();
		}
	}

	private async Task<AccountRecoveryOutcome> AwaitAndRemoveRecoveryAsync(string accountId, Lazy<Task<AccountRecoveryOutcome>> recovery)
	{
		try
		{
			return await recovery.Value;
		}
		finally
		{
			((ICollection<KeyValuePair<string, Lazy<Task<AccountRecoveryOutcome>>>>)_activeRecoveries).Remove(new KeyValuePair<string, Lazy<Task<AccountRecoveryOutcome>>>(accountId, recovery));
		}
	}
}
