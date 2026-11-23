using System;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Strategy;

public interface IInitializableConstructedStrategy
{
	event Action<string>? Log;

	Task InitializeAsync(ConstructedStrategyRuntimeContext context, CancellationToken cancellationToken);
}
