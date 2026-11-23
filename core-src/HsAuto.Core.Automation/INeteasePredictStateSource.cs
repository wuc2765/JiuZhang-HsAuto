using System;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Automation;

internal interface INeteasePredictStateSource : IAsyncDisposable
{
	event Action<string>? Log;

	Task InitializeAsync(int hearthstoneProcessId, string battleTag, CancellationToken cancellationToken);

	NeteasePredictStateSnapshot GetSnapshot();

	void SetAuthoritativeLocalPlayerId(int playerId);

	string ResolveLocalBattleTag(string fallbackBattleTag);
}
