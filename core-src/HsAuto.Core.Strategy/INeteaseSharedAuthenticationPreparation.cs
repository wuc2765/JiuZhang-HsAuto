using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Strategy;

public interface INeteaseSharedAuthenticationPreparation
{
	Task RefreshSharedAuthenticationBeforeMatchAsync(CancellationToken cancellationToken);
}
