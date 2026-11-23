using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public interface IBattlegroundsActionExecutionObserver
{
	void OnActionExecutionSucceeded(BattlegroundsGameState state, BotAction action);
}
