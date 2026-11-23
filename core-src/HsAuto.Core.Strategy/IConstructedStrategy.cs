using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Configuration;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public interface IConstructedStrategy
{
	string Name { get; }

	Task<IReadOnlyList<ConstructedAction>> DecideAsync(ConstructedGameState state, ConstructedSettings settings, CancellationToken cancellationToken);
}
