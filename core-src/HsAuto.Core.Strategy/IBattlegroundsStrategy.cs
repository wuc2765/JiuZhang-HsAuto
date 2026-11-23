using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Configuration;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public interface IBattlegroundsStrategy
{
	string Name { get; }

	Task<IReadOnlyList<BotAction>> DecideAsync(BattlegroundsGameState state, BotSettings settings, CancellationToken cancellationToken);
}
