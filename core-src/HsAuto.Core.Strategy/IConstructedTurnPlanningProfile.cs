using System.Collections.Generic;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public interface IConstructedTurnPlanningProfile<TState> where TState : notnull
{
	TState CreateInitialState(ConstructedGameState state);

	string GetStateKey(TState state);

	IEnumerable<ConstructedAction> GenerateActions(ConstructedGameState observed, TState state);

	ConstructedActionEvaluation TryApply(ConstructedGameState observed, TState state, ConstructedAction action, out TState nextState);

	double CompletionAdjustment(ConstructedGameState observed, TState state);

	bool IsTerminal(TState state);
}
