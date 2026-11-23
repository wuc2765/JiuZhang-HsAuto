using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Strategy;

public interface INeteaseBoxWinRateSource
{
	void SetWinRateCaptureEnabled(bool enabled);

	IReadOnlyList<NeteaseBoxWinRateObservation> ReadCachedWinRates();

	Task RefreshWinRatesAsync(CancellationToken cancellationToken)
	{
		return Task.CompletedTask;
	}
}
