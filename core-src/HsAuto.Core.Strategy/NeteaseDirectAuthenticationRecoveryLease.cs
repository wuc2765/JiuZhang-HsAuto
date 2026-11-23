using System.Threading.Tasks;

namespace HsAuto.Core.Strategy;

internal sealed record NeteaseDirectAuthenticationRecoveryLease(long Generation, bool IsOwner, Task<NeteaseDirectAuthenticationRecoveryResult> Completion);
