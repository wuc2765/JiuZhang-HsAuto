using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Configuration;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public sealed class HeuristicBattlegroundsDuosStrategy : IBattlegroundsStrategy, ILatestStateBattlegroundsStrategy, ILatestStateBattlegroundsRefreshAdvisor, IBattlegroundsActionExecutionObserver, IBattlegroundsActionExecutionFailureObserver
{
	private readonly HeuristicBattlegroundsStrategy _inner = new HeuristicBattlegroundsStrategy();

	private readonly BattlegroundsDuosCollaboration _collaboration = new BattlegroundsDuosCollaboration();

	public string Name => "BuiltInBattlegroundsDuos";

	public Task<IReadOnlyList<BotAction>> DecideAsync(BattlegroundsGameState state, BotSettings settings, CancellationToken token)
	{
		BotAction botAction = _collaboration.Decide(state, settings);
		if ((object)botAction == null)
		{
			return _inner.DecideAsync(state, settings, token);
		}
		return Task.FromResult((IReadOnlyList<BotAction>)new _003C_003Ez__ReadOnlySingleElementList<BotAction>(botAction));
	}

	public Task<DirectBattlegroundsStateRefreshProbe> ProbeStateRefreshAsync(BattlegroundsGameState state, CancellationToken token)
	{
		return _inner.ProbeStateRefreshAsync(state, token);
	}

	public void OnActionExecutionSucceeded(BattlegroundsGameState state, BotAction action)
	{
		_collaboration.Succeeded(action);
		_inner.OnActionExecutionSucceeded(state, action);
	}

	public void OnActionExecutionFailed(BattlegroundsGameState state, BotAction action, string reason)
	{
		_collaboration.Failed(action);
	}
}
