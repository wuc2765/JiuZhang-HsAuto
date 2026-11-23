using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Automation;

public interface INeteaseBoxArenaRecommendationSource
{
	event Action<string>? Log;

	Task InitializeAsync(int hearthstoneProcessId, CancellationToken cancellationToken);

	Task<bool> RestartAndReconnectAsync(int hearthstoneProcessId, string reason, CancellationToken cancellationToken);

	Task<NeteaseBoxArenaRecommendation?> RefreshAsync(IReadOnlyCollection<string> currentCardIds, bool expectDiscard, CancellationToken cancellationToken);

	Task<NeteaseBoxArenaRecommendation?> ReadAsync(IReadOnlyCollection<string> currentCardIds, bool expectDiscard, CancellationToken cancellationToken);
}
