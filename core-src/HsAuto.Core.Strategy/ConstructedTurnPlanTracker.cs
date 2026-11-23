using System;
using System.Collections.Generic;
using System.Linq;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public sealed class ConstructedTurnPlanTracker
{
	private readonly Queue<ConstructedAction> _remaining = new Queue<ConstructedAction>();

	private string _matchId = "";

	private int _turn = -1;

	public bool HasActivePlan => _remaining.Count > 0;

	public int RemainingCount => _remaining.Count;

	public void Lock(ConstructedGameState state, IEnumerable<ConstructedAction> actions)
	{
		Clear();
		_matchId = state.MatchId;
		_turn = state.Turn;
		foreach (ConstructedAction item in actions.Where(IsTrackable))
		{
			_remaining.Enqueue(item);
		}
	}

	public bool TryGetNext(ConstructedGameState state, out ConstructedAction action, out string reason)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		reason = "";
		if (_remaining.Count == 0)
		{
			reason = "没有锁定计划";
			return false;
		}
		if (!string.Equals(_matchId, state.MatchId, StringComparison.Ordinal) || _turn != state.Turn)
		{
			reason = "对局或回合已变化";
			Clear();
			return false;
		}
		ConstructedAction constructedAction = _remaining.Peek();
		ConstructedEntity constructedEntity = FindEntity(state, constructedAction.SourceEntityId);
		if (!string.IsNullOrWhiteSpace(constructedAction.SourceEntityId) && (object)constructedEntity == null)
		{
			reason = "计划源实体已消失";
			Clear();
			return false;
		}
		if (!string.IsNullOrWhiteSpace(constructedAction.TargetEntityId) && (object)FindEntity(state, constructedAction.TargetEntityId) == null)
		{
			reason = "计划目标实体已消失";
			Clear();
			return false;
		}
		if (constructedAction.ExpectedCost.HasValue && constructedAction.Type != ConstructedActionType.TradeCard && constructedEntity?.Cost != constructedAction.ExpectedCost.Value)
		{
			reason = $"计划费用 {constructedAction.ExpectedCost.Value} 与实时费用 {constructedEntity?.Cost} 不一致";
			Clear();
			return false;
		}
		action = constructedAction;
		return true;
	}

	public void Complete(ConstructedAction executed)
	{
		if (_remaining.Count == 0)
		{
			return;
		}
		ConstructedAction constructedAction = _remaining.Peek();
		if (!SameAction(constructedAction, executed))
		{
			Clear();
			return;
		}
		_remaining.Dequeue();
		bool result = default;
		if (((constructedAction.Parameters.TryGetValue("plan.replanAfter", out string value) && bool.TryParse(value, out result)) & result) && (_remaining.Count == 0 || !string.Equals(constructedAction.AtomicSequenceId, _remaining.Peek().AtomicSequenceId, StringComparison.Ordinal)))
		{
			Clear();
		}
	}

	public void Clear()
	{
		_remaining.Clear();
		_matchId = "";
		_turn = -1;
	}

	private static bool IsTrackable(ConstructedAction action)
	{
		ConstructedActionType type = action.Type;
		if (type != ConstructedActionType.NoOp && type != ConstructedActionType.Wait && type != ConstructedActionType.MulliganKeep && type != ConstructedActionType.MulliganReplace)
		{
			return type != ConstructedActionType.ConfirmMulligan;
		}
		return false;
	}

	private static bool SameAction(ConstructedAction expected, ConstructedAction actual)
	{
		if (expected.Type == actual.Type && string.Equals(expected.SourceEntityId, actual.SourceEntityId, StringComparison.OrdinalIgnoreCase))
		{
			return string.Equals(expected.TargetEntityId, actual.TargetEntityId, StringComparison.OrdinalIgnoreCase);
		}
		return false;
	}

	private static ConstructedEntity? FindEntity(ConstructedGameState state, string? entityId)
	{
		if (string.IsNullOrWhiteSpace(entityId))
		{
			return null;
		}
		object obj = state.Hand.Concat(state.FriendlyBoard).Concat(state.EnemyBoard).FirstOrDefault((ConstructedEntity entity) => string.Equals(entity.EntityId, entityId, StringComparison.OrdinalIgnoreCase));
		if (obj == null)
		{
			obj = (string.Equals(state.LocalHero?.EntityId, entityId, StringComparison.OrdinalIgnoreCase) ? state.LocalHero : null);
			if (obj == null)
			{
				obj = (string.Equals(state.OpponentHero?.EntityId, entityId, StringComparison.OrdinalIgnoreCase) ? state.OpponentHero : null);
				if (obj == null)
				{
					if (!string.Equals(state.LocalHeroPower?.EntityId, entityId, StringComparison.OrdinalIgnoreCase))
					{
						return null;
					}
					obj = state.LocalHeroPower;
				}
			}
		}
		return (ConstructedEntity?)obj;
	}
}
