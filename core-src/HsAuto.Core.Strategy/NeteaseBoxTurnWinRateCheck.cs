using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

internal static class NeteaseBoxTurnWinRateCheck
{
	internal static string StateKey(ConstructedGameState state)
	{
		HashCode hashCode = default;
		hashCode.Add(state.MatchId);
		hashCode.Add(state.Turn);
		hashCode.Add(state.Phase);
		hashCode.Add(state.Tags.GetValueOrDefault("unity.optionsPacketId", ""));
		hashCode.Add(state.ManaAvailable);
		hashCode.Add(state.ManaTotal);
		hashCode.Add(state.HeroHealth);
		hashCode.Add(state.HeroArmor);
		hashCode.Add(state.OpponentHealth);
		hashCode.Add(state.OpponentArmor);
		foreach (ConstructedEntity item in state.Hand.Concat(state.FriendlyBoard).Concat(state.EnemyBoard))
		{
			hashCode.Add(item.EntityId);
			hashCode.Add(item.CardId);
			hashCode.Add(item.Attack);
			hashCode.Add(item.Health);
			hashCode.Add(item.Tags.GetValueOrDefault("unity.zonePos", ""));
		}
		return hashCode.ToHashCode().ToString(CultureInfo.InvariantCulture);
	}
}
