using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HsAuto.Core.Automation;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

internal static class BattlegroundsDuosPassConfirmation
{
	internal static bool IsConfirmed(BattlegroundsGameState before, BotAction action, BattlegroundsGameState current, NeteaseBattlegroundsPowerSnapshot power)
	{
		if (action.Type == BotActionType.PassToTeammate)
		{
			BattlegroundsDuosState duos = before.Duos;
			if ((object)duos != null && duos.Ready)
			{
				BattlegroundsDuosState duos2 = current.Duos;
				if ((object)duos2 != null && duos2.Ready && current.Phase == BattlegroundsPhase.Recruit && !(before.MatchId != current.MatchId) && before.Turn == current.Turn && duos2.TeamId == duos.TeamId && duos2.TeammatePlayerId == duos.TeammatePlayerId && duos2.OptionsPacketId > duos.OptionsPacketId && int.TryParse(action.SourceEntityId, out var source) && int.TryParse(action.Parameters.GetValueOrDefault("duos.playerId"), out var result) && result == power.LocalPlayerId && result == power.LocalController && !(current.Tags.GetValueOrDefault("localPlayerId") != result.ToString(CultureInfo.InvariantCulture)))
				{
					string cardId = action.Parameters.GetValueOrDefault("unity.cardId");
					if (string.IsNullOrEmpty(cardId) || !before.Hand.Any((BattlegroundsEntity c) => c.EntityId == action.SourceEntityId && c.CardId == cardId) || !duos.PassOptions.Any((BattlegroundsDuosPassOption p) => p.EntityId == source && p.CardId == cardId && p.Cost >= 0 && p.Cost <= before.Gold) || current.Hand.Concat(current.Board).Any((BattlegroundsEntity c) => c.EntityId == action.SourceEntityId))
					{
						return false;
					}
					Dictionary<string, object> dictionary = power.Entities.SingleOrDefault((Dictionary<string, object> e) => Number(e, "ENTITY_ID") == source);
					if (dictionary != null && object.Equals(dictionary.GetValueOrDefault("_CARD_ID"), cardId) && object.Equals(dictionary.GetValueOrDefault("ZONE"), "SETASIDE"))
					{
						return Number(dictionary, "CONTROLLER") == result;
					}
					return false;
				}
			}
		}
		return false;
	}

	private static int Number(Dictionary<string, object> entity, string key)
	{
		if (!int.TryParse(Convert.ToString(entity.GetValueOrDefault(key), CultureInfo.InvariantCulture), out var result))
		{
			return 0;
		}
		return result;
	}
}
