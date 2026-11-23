using System;
using System.Collections.Generic;
using System.Linq;
using HsAuto.Core.Cards;
using HsAuto.Core.Configuration;

namespace HsAuto.Core.Automation;

public sealed record FirestoneArenaClassStats(ArenaVariant Variant, DateTimeOffset LastUpdated, IReadOnlyDictionary<string, FirestoneArenaClassWinRate> Classes)
{
	public FirestoneArenaHeroRecommendation? SelectHero(IReadOnlyList<ArenaDraftChoice> choices, HearthstoneCardDatabase? cardDatabase = null)
	{
		if (choices.Count == 0 || choices.Any((ArenaDraftChoice c) => !c.CardId.StartsWith("HERO_", StringComparison.OrdinalIgnoreCase)))
		{
			return null;
		}
		if (cardDatabase == null)
		{
			cardDatabase = HearthstoneCardDatabase.Default;
		}
		List<FirestoneArenaHeroCandidate> list = new List<FirestoneArenaHeroCandidate>();
		foreach (ArenaDraftChoice choice in choices)
		{
			if (!choice.Valid || !choice.ActorReady || !cardDatabase.TryGetByCardId(choice.CardId, out HearthstoneCardMetadata metadata) || !metadata.Type.Equals("HERO", StringComparison.OrdinalIgnoreCase) || !Classes.TryGetValue(metadata.CardClass.Replace("_", "").ToLowerInvariant(), out FirestoneArenaClassWinRate value) || value.TotalGames <= 0)
			{
				return null;
			}
			list.Add(new FirestoneArenaHeroCandidate(choice, value));
		}
		return new FirestoneArenaHeroRecommendation((from c in list
			orderby c.Stats.WinRatePercent descending, c.Stats.TotalGames descending, c.Choice.Index
			select c).First(), LastUpdated, list);
	}
}
