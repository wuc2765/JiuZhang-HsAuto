using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Automation;

public interface INeteaseBoxArenaScoreSource
{
	event Action<string>? Log;

	Task<IReadOnlyDictionary<string, int>> ReadScoresAsync(IReadOnlyCollection<string> cardIds, CancellationToken cancellationToken);
}
