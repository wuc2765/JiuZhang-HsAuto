using System;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Automation;

public interface INeteaseBoxBattlegroundsRecommendationSource
{
	event Action<string>? Log;

	Task InitializeAsync(int hearthstoneProcessId, CancellationToken cancellationToken);

	Task<NeteaseBoxBattlegroundsReadResult> ReadAsync(int expectedTurn, CancellationToken cancellationToken);

	Task<NeteaseBoxBattlegroundsReadResult> ReadAllAsync(CancellationToken cancellationToken);

	Task<bool> RestartAndReconnectAsync(int hearthstoneProcessId, string reason, CancellationToken cancellationToken);

	void RequestAcceleratedScan()
	{
	}
}
