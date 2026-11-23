using System;
using System.Collections.Generic;
using System.Linq;
using HsAuto.Core.Models;

namespace HsAuto.Core.Bot;

public sealed class BattlegroundsOpeningHeroSelectionGate
{
	private string? _matchId;

	private string? _heroEntityId;

	private bool _selectionConfirmed;

	public bool SelectionConfirmed => _selectionConfirmed;

	public void Observe(BattlegroundsGameState state)
	{
		ArgumentNullException.ThrowIfNull(state, "state");
		BattlegroundsPhase phase = state.Phase;
		if ((phase == BattlegroundsPhase.Unknown || phase == BattlegroundsPhase.GameOver) ? true : false)
		{
			Reset();
		}
		else if (_selectionConfirmed && !string.Equals(_matchId, state.MatchId, StringComparison.Ordinal))
		{
			Reset();
		}
	}

	public bool ShouldSuppress(BattlegroundsGameState state, IReadOnlyList<BotAction> actions, out string reason)
	{
		ArgumentNullException.ThrowIfNull(state, "state");
		ArgumentNullException.ThrowIfNull(actions, "actions");
		Observe(state);
		BotAction botAction = ((actions.Count == 1) ? actions[0] : null);
		if (!_selectionConfirmed || !IsOpeningHeroChoice(state) || (object)botAction == null || botAction.Type != BotActionType.ChooseDiscover || !string.Equals(_matchId, state.MatchId, StringComparison.Ordinal) || (!string.IsNullOrWhiteSpace(_heroEntityId) && !string.Equals(_heroEntityId, botAction.SourceEntityId, StringComparison.Ordinal)))
		{
			reason = "";
			return false;
		}
		reason = "开局英雄选择已确认，忽略残留英雄选项快照";
		return true;
	}

	public void RecordSuccessful(BattlegroundsGameState state, BotAction action)
	{
		ArgumentNullException.ThrowIfNull(state, "state");
		ArgumentNullException.ThrowIfNull(action, "action");
		if (action.Type == BotActionType.ChooseDiscover && IsOpeningHeroChoice(state) && !string.IsNullOrWhiteSpace(action.SourceEntityId))
		{
			_matchId = state.MatchId;
			_heroEntityId = action.SourceEntityId;
			_selectionConfirmed = true;
		}
	}

	public void Reset()
	{
		_matchId = null;
		_heroEntityId = null;
		_selectionConfirmed = false;
	}

	internal static bool IsOpeningHeroChoice(BattlegroundsGameState state)
	{
		if (state.Phase == BattlegroundsPhase.Discover && state.Turn <= 1 && state.DiscoverOptions.Count >= 2)
		{
			return state.DiscoverOptions.All((BattlegroundsEntity entity) => entity.Zone == BattlegroundsZone.Discover && entity.CardId.Contains("HERO", StringComparison.OrdinalIgnoreCase));
		}
		return false;
	}
}
