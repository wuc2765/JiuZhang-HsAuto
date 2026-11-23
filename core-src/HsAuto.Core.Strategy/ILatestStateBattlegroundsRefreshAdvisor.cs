using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public interface ILatestStateBattlegroundsRefreshAdvisor
{
	Task<DirectBattlegroundsStateRefreshProbe> ProbeStateRefreshAsync(BattlegroundsGameState pulseState, CancellationToken cancellationToken);
}
