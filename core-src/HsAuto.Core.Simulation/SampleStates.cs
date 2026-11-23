using System;
using System.Collections.Generic;
using HsAuto.Core.Models;

namespace HsAuto.Core.Simulation;

public static class SampleStates
{
	public static BattlegroundsGameState BuildRecruitState(int turn)
	{
		return new BattlegroundsGameState
		{
			MatchId = "mock-battlegrounds",
			Turn = turn,
			Phase = BattlegroundsPhase.Recruit,
			Gold = Math.Min(10, 3 + turn),
			TavernTier = Math.Clamp(1 + turn / 3, 1, 6),
			TavernUpgradeCost = Math.Max(2, 6 - turn / 2),
			CanUpgradeTavern = true,
			HeroHealth = 30 - turn,
			Board = new BattlegroundsEntity[2]
			{
				Minion("board-1", "微型木乃伊", BattlegroundsZone.Board, 2 + turn, 2, 1, "机械"),
				Minion("board-2", "甲板杂兵", BattlegroundsZone.Board, 3, 3 + turn, 2, "海盗")
			},
			Hand = ((turn % 2 != 0) ? Array.Empty<BattlegroundsEntity>() : new BattlegroundsEntity[1] { Minion("hand-1", "蹦蹦兔", BattlegroundsZone.Hand, 1, 1 + turn, 2, "机械") }),
			Shop = new BattlegroundsEntity[3]
			{
				Minion("shop-1", "青铜守卫", BattlegroundsZone.Shop, 2, 4 + turn, 3, "龙"),
				Minion("shop-2", "派对元素", BattlegroundsZone.Shop, 3 + turn, 2, 2, "元素"),
				Spell("shop-3", "酒馆铸币", BattlegroundsZone.Shop, 2)
			},
			Tags = new Dictionary<string, string> { ["source"] = "HsAuto.MockClient" }
		};
	}

	public static BattlegroundsGameState BuildDiscoverState(int turn)
	{
		return new BattlegroundsGameState
		{
			MatchId = "mock-battlegrounds",
			Turn = turn,
			Phase = BattlegroundsPhase.Discover,
			Gold = 0,
			TavernTier = 3,
			DiscoverOptions = new BattlegroundsEntity[3]
			{
				Minion("discover-1", "偏折机器人", BattlegroundsZone.Discover, 3, 2, 3, "机械"),
				Minion("discover-2", "刺背蛮兵", BattlegroundsZone.Discover, 4, 4, 4, "野猪人"),
				Minion("discover-3", "熔融岩石", BattlegroundsZone.Discover, 2, 6, 2, "元素")
			}
		};
	}

	private static BattlegroundsEntity Minion(string entityId, string name, BattlegroundsZone zone, int attack, int health, int tavernTier, string minionType)
	{
		return new BattlegroundsEntity
		{
			EntityId = entityId,
			CardId = entityId.ToUpperInvariant(),
			Name = name,
			Zone = zone,
			Attack = attack,
			Health = health,
			TavernTier = tavernTier,
			Cost = 3,
			IsSpell = false,
			MinionTypes = new string[1] { minionType }
		};
	}

	private static BattlegroundsEntity Spell(string entityId, string name, BattlegroundsZone zone, int cost)
	{
		return new BattlegroundsEntity
		{
			EntityId = entityId,
			CardId = entityId.ToUpperInvariant(),
			Name = name,
			Zone = zone,
			TavernTier = 1,
			Cost = cost,
			IsSpell = true
		};
	}
}
