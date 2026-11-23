using System;
using System.Collections.Generic;

namespace HsAuto.Core.Models;

public sealed record ConstructedEntity
{
	public string EntityId { get; set; } = "";

	public string CardId { get; set; } = "";

	public int DbfId { get; set; }

	public string Name { get; set; } = "";

	public string RulesText { get; set; } = "";

	public string CardType { get; set; } = "";

	public string CardClass { get; set; } = "";

	public string CardSet { get; set; } = "";

	public string Rarity { get; set; } = "";

	public string SpellSchool { get; set; } = "";

	public int BaseCost { get; set; }

	public int BaseAttack { get; set; }

	public int BaseHealth { get; set; }

	public int BaseDurability { get; set; }

	public int SpellDamage { get; set; }

	public IReadOnlyList<string> Mechanics { get; set; } = Array.Empty<string>();

	public IReadOnlyList<string> Races { get; set; } = Array.Empty<string>();

	public IReadOnlyList<string> ReferencedTags { get; set; } = Array.Empty<string>();

	public ConstructedZone Zone { get; set; }

	public int Cost { get; set; }

	public int Attack { get; set; }

	public int Health { get; set; }

	public int Damage { get; set; }

	public bool CanAttack { get; set; }

	public bool HasTaunt { get; set; }

	public bool HasDivineShield { get; set; }

	public bool HasRush { get; set; }

	public bool HasCharge { get; set; }

	public bool HasStealth { get; set; }

	public bool CantBeTargetedBySpellsOrHeroPowers { get; set; }

	public bool HasImmune { get; set; }

	public bool IsSpell { get; set; }

	public bool IsMinion { get; set; }

	public bool IsWeapon { get; set; }

	public bool IsHeroPower { get; set; }

	public bool IsLocation { get; set; }

	public bool IsTradeable { get; set; }

	public int LocationDurability { get; set; }

	public int LocationCooldown { get; set; }

	public IReadOnlyDictionary<string, string> Tags { get; set; } = new Dictionary<string, string>();
}
