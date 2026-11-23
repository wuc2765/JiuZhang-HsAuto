using System;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Monitoring;

public sealed record AccountRecoveryOperations(Func<CancellationToken, Task> StopBotAsync, Func<CancellationToken, Task> StopClientAsync, Func<CancellationToken, Task> WaitBeforeRestartAsync, Func<CancellationToken, Task<bool>> EnsureClientAsync, Func<CancellationToken, Task<bool>> StartBotAsync);
