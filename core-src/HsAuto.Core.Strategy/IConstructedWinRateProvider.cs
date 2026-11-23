namespace HsAuto.Core.Strategy;

public interface IConstructedWinRateProvider
{
	bool TryGetLatestWinRate(string matchId, out ConstructedWinRateSnapshot snapshot);

	void ResetWinRate();
}
