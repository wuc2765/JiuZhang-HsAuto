using System;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Configuration;
using HsAuto.Core.Models;
using HsAuto.Core.Monitoring;

namespace HsAuto.Core.Automation;

public interface IConstructedNavigator
{
	string? BlockingStatus { get; }

	ClientConnectionState ConnectionState => ClientConnectionState.Unknown;

	long MatchmakingObservationSequence { get; }

	long MatchStartRequestSequence { get; }

	long PostGameTransitionProgressSequence { get; }

	bool PostGamePending => false;

	MatchmakingActivityState MatchmakingActivityState { get; }

	event Action<string>? Log;

	event Action<ConstructedGameResult>? GameCompleted;

	Task<bool> TryPrepareConstructedAsync(ConstructedSettings settings, CancellationToken cancellationToken);

	Task<bool> TryHandleConfirmedGameOverAsync(ConstructedSettings settings, CancellationToken cancellationToken);

	Task<bool> TryAdvanceTerminalSettlementAsync(ConstructedSettings settings, CancellationToken cancellationToken)
	{
		return TryRecoverDisconnectedClientOnlyAsync(cancellationToken);
	}

	Task<bool> TryRecoverDisconnectedClientOnlyAsync(CancellationToken cancellationToken);
}
