using System;
using System.Collections.Generic;
using System.Linq;

namespace HsAuto.Core.Cards;

public sealed record HearthstoneCardMetadata
{
	public string Id { get; set; } = "";

	public int DbfId { get; set; }

	public string Name { get; set; } = "";

	public string Text { get; set; } = "";

	public string PlainText { get; set; } = "";

	public string Type { get; set; } = "";

	public string CardClass { get; set; } = "";

	public string Set { get; set; } = "";

	public string Rarity { get; set; } = "";

	public string SpellSchool { get; set; } = "";

	public int Cost { get; set; }

	public int Attack { get; set; }

	public int Health { get; set; }

	public int Durability { get; set; }

	public int SpellDamage { get; set; }

	public bool Collectible { get; set; }

	public IReadOnlyList<string> Mechanics { get; set; } = Array.Empty<string>();

	public IReadOnlyList<string> Races { get; set; } = Array.Empty<string>();

	public IReadOnlyList<string> ReferencedTags { get; set; } = Array.Empty<string>();

	public bool HasMechanic(string mechanic)
	{
		return Mechanics.Any((string item) => string.Equals(item, mechanic, StringComparison.OrdinalIgnoreCase));
	}
}
