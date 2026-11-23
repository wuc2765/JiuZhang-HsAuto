using System;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Strategy;

public interface IInitializableBattlegroundsStrategy
{
	event Action<string>? Log;

	Task InitializeAsync(BattlegroundsStrategyRuntimeContext context, CancellationToken cancellationToken);
}
