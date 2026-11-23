using System;
using System.Linq;
using HsAuto.Core.Models;

namespace HsAuto.Core.Automation.Native;

internal sealed class NativeAttackSamplingPacing
{
	private bool _enabled;

	private string _matchId = "";

	private int _turn;

	private int _optionsPacketId;

	private DateTimeOffset _submittedAt;

	internal void Configure(bool enabled)
	{
		_enabled = enabled;
		if (!enabled)
		{
			Reset();
		}
	}

	internal void ObserveState(ConstructedGameState state)
	{
		if (state.Phase != ConstructedPhase.LocalTurn || state.Result != ConstructedGameResult.Unknown || state.MatchId != _matchId || state.Turn != _turn)
		{
			Reset();
		}
	}

	internal void RecordSuccess(ConstructedGameState state, ConstructedAction action, DateTimeOffset now)
	{
		Reset();
		if (_enabled && state.Phase == ConstructedPhase.LocalTurn && state.Result == ConstructedGameResult.Unknown && action.Type == ConstructedActionType.Attack && !string.IsNullOrWhiteSpace(state.MatchId) && state.Turn > 0 && !string.IsNullOrEmpty(action.SourceEntityId) && state.FriendlyBoard.Any((ConstructedEntity card) => card.EntityId == action.SourceEntityId && card.IsMinion) && state.Tags.TryGetValue("unity.optionsPacketId", out string value) && int.TryParse(value, out var result) && result > 0)
		{
			_matchId = state.MatchId;
			_turn = state.Turn;
			_optionsPacketId = result;
			_submittedAt = now;
		}
	}

	internal bool CanSkipComparisonWindow(ConstructedGameState state, int optionId, DateTimeOffset now)
	{
		if (_enabled && _optionsPacketId > 0 && optionId > _optionsPacketId && state.Phase == ConstructedPhase.LocalTurn && state.Result == ConstructedGameResult.Unknown && state.MatchId == _matchId && state.Turn == _turn && now >= _submittedAt && now - _submittedAt <= TimeSpan.FromSeconds(8.0))
		{
			return state.CurrentPlayableActions.Any((ConstructedAction action) => action.Type == ConstructedActionType.Attack && state.FriendlyBoard.Any((ConstructedEntity card) => card.EntityId == action.SourceEntityId && card.IsMinion));
		}
		return false;
	}

	private void Reset()
	{
		_matchId = "";
		_optionsPacketId = 0;
	}
}
