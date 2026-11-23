using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public interface IConstructedActionExecutionObserver
{
	void OnActionExecutionSucceeded(ConstructedGameState state, ConstructedAction action);
}
