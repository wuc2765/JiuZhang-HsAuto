using System;
using System.Collections.Generic;

namespace HsAuto.Core.Models;

public sealed record ConstructedGameState
{
	public string MatchId { get; set; } = "local";

	public int Turn { get; set; }

	public ConstructedPhase Phase { get; set; }

	public ConstructedFormat Format { get; set; }

	public ConstructedGameResult Result { get; set; }

	public string LocalPlayerClass { get; set; } = "";

	public string OpponentClass { get; set; } = "";

	public ConstructedEntity? LocalHero { get; set; }

	public ConstructedEntity? OpponentHero { get; set; }

	public int ManaAvailable { get; set; }

	public int ManaTotal { get; set; }

	public int HeroHealth { get; set; } = 30;

	public int HeroArmor { get; set; }

	public int OpponentHealth { get; set; } = 30;

	public int OpponentArmor { get; set; }

	public IReadOnlyList<ConstructedEntity> Hand { get; set; } = Array.Empty<ConstructedEntity>();

	public IReadOnlyList<ConstructedEntity> FriendlyBoard { get; set; } = Array.Empty<ConstructedEntity>();

	public IReadOnlyList<ConstructedEntity> EnemyBoard { get; set; } = Array.Empty<ConstructedEntity>();

	public ConstructedEntity? FriendlyWeapon { get; set; }

	public ConstructedEntity? EnemyWeapon { get; set; }

	public ConstructedEntity? LocalHeroPower { get; set; }

	public IReadOnlyList<ConstructedEntity> LocalHeroPowers { get; set; } = Array.Empty<ConstructedEntity>();

	public int SecretsCount { get; set; }

	public IReadOnlyList<ConstructedEntity> DiscoverOptions { get; set; } = Array.Empty<ConstructedEntity>();

	public IReadOnlyList<ConstructedEntity> ChoiceOptions { get; set; } = Array.Empty<ConstructedEntity>();

	public IReadOnlyList<ConstructedAction> CurrentPlayableActions { get; set; } = Array.Empty<ConstructedAction>();

	public IReadOnlyList<ConstructedPredictorOption> PredictorOptions { get; set; } = Array.Empty<ConstructedPredictorOption>();

	public IReadOnlyDictionary<string, string> Tags { get; set; } = new Dictionary<string, string>();

	public IReadOnlyList<ConstructedEntity> GetLocalHeroPowers()
	{
		if (LocalHeroPowers.Count > 0)
		{
			return LocalHeroPowers;
		}
		if ((object)LocalHeroPower != null)
		{
			return new ConstructedEntity[1] { LocalHeroPower };
		}
		return Array.Empty<ConstructedEntity>();
	}
}
