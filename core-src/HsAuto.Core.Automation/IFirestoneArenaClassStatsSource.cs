using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Configuration;

namespace HsAuto.Core.Automation;

public interface IFirestoneArenaClassStatsSource
{
	Task<FirestoneArenaClassStats> GetLatestAsync(ArenaVariant variant, CancellationToken cancellationToken);
}
