using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public interface IBattlegroundsActionExecutionFailureObserver
{
	void OnActionExecutionFailed(BattlegroundsGameState state, BotAction action, string reason);
}
