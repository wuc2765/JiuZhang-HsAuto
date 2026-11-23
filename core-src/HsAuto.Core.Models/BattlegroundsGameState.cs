using System;
using System.Collections.Generic;

namespace HsAuto.Core.Models;

public sealed record BattlegroundsGameState
{
	public BattlegroundsDuosState? Duos { get; set; }

	public string MatchId { get; set; } = "local";

	public int Turn { get; set; }

	public BattlegroundsPhase Phase { get; set; }

	public int Gold { get; set; }

	public int TavernTier { get; set; } = 1;

	public int TavernUpgradeCost { get; set; } = 5;

	public bool CanUpgradeTavern { get; set; } = true;

	public int DarkGiftCost { get; set; }

	public bool CanBuyDarkGift { get; set; }

	public bool IsShopFrozen { get; set; }

	public int HeroHealth { get; set; } = 30;

	public int BattlegroundsRating { get; set; } = -1;

	public int SettlementRatingBefore { get; set; } = -1;

	public int SettlementRatingAfter { get; set; } = -1;

	public string HeroCardId { get; set; } = "";

	public string HeroName { get; set; } = "";

	public bool BothHeroesVisible { get; set; }

	public int Placement { get; set; }

	public int LivingPlayerCount { get; set; } = -1;

	public int FriendlyHeroEntityId { get; set; }

	public IReadOnlyList<BattlegroundsEntity> Board { get; set; } = Array.Empty<BattlegroundsEntity>();

	public IReadOnlyList<BattlegroundsEntity> Hand { get; set; } = Array.Empty<BattlegroundsEntity>();

	public IReadOnlyList<BattlegroundsEntity> Shop { get; set; } = Array.Empty<BattlegroundsEntity>();

	public IReadOnlyList<BattlegroundsEntity> DiscoverOptions { get; set; } = Array.Empty<BattlegroundsEntity>();

	public IReadOnlyDictionary<string, string> Tags { get; set; } = new Dictionary<string, string>();
}
