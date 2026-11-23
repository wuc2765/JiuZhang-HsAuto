using System;
using System.Collections.Generic;

namespace HsAuto.Core.Models;

public sealed record BattlegroundsEntity
{
	public string EntityId { get; set; } = "";

	public string CardId { get; set; } = "";

	public string Name { get; set; } = "";

	public BattlegroundsZone Zone { get; set; }

	public int Attack { get; set; }

	public int Health { get; set; }

	public int TavernTier { get; set; } = 1;

	public int Cost { get; set; } = 3;

	public bool IsGolden { get; set; }

	public bool IsSpell { get; set; }

	public IReadOnlyList<string> MinionTypes { get; set; } = Array.Empty<string>();

	public IReadOnlyDictionary<string, string> Tags { get; set; } = new Dictionary<string, string>();
}
