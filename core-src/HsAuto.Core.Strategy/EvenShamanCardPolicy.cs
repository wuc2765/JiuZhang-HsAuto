using System;
using System.Collections.Generic;
using System.Linq;
using HsAuto.Core.Cards;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

internal sealed class EvenShamanCardPolicy : IConstructedDeckPolicy
{
	private static readonly IReadOnlyDictionary<string, int> KeepCards = CardCopies(("TTN_710", 2), ("WW_027", 1), ("REV_917", 1), ("CORE_REV_917", 1), ("WORK_011", 1), ("TSC_922", 1), ("REV_921", 1), ("CORE_REV_921", 1));

	private static readonly IReadOnlySet<string> ForcedReplace = Cards("DEEP_008", "EX1_565", "CORE_EX1_565", "GVG_038", "ULD_413", "GIL_692", "CORE_GIL_692");

	private static readonly IReadOnlyDictionary<string, int> PlayPriorities = Priorities(("TTN_710", 440), ("REV_917", 390), ("CORE_REV_917", 390), ("TSC_922", 360), ("WORK_011", 340), ("WW_027", 320), ("EX1_244", 300), ("ULD_171", 300), ("REV_921", 260), ("CORE_REV_921", 260));

	private static readonly IReadOnlySet<string> BoardRequiredCards = Cards("EX1_244", "ULD_171");

	private readonly HearthstoneCardDatabase _cards;

	public string DisplayName => "偶数萨";

	public EvenShamanCardPolicy(HearthstoneCardDatabase cards)
	{
		_cards = cards;
	}

	public bool? MulliganOverride(ConstructedGameState state, ConstructedEntity card, int sameCardCopiesAlreadyKept)
	{
		if (!TryResolve(card, out HearthstoneCardMetadata metadata))
		{
			return null;
		}
		if (KeepCards.TryGetValue(metadata.Id, out var value))
		{
			return sameCardCopiesAlreadyKept < value;
		}
		if (!ForcedReplace.Contains(metadata.Id))
		{
			return null;
		}
		return false;
	}

	public bool ShouldDelayCard(ConstructedGameState state, ConstructedEntity card)
	{
		if (TryResolve(card, out HearthstoneCardMetadata metadata) && BoardRequiredCards.Contains(metadata.Id))
		{
			return !state.FriendlyBoard.Any((ConstructedEntity item) => item.IsMinion && item.Health > 0);
		}
		return false;
	}

	public int ImmediatePlayPriority(ConstructedGameState state, ConstructedEntity card)
	{
		return 0;
	}

	public int PlayPriority(ConstructedGameState state, ConstructedEntity card)
	{
		if (!TryResolve(card, out HearthstoneCardMetadata metadata) || !PlayPriorities.TryGetValue(metadata.Id, out var value))
		{
			return 0;
		}
		return value;
	}

	public int SpellRemovalPriority(ConstructedGameState state, ConstructedEntity spell, ConstructedEntity target)
	{
		return 0;
	}

	public int SearchSequencePriority(ConstructedGameState state, IReadOnlyList<ConstructedEntity> previousSources, ConstructedEntity source, ConstructedEntity? target)
	{
		if (!IsAnyCard(source, "EX1_244", "ULD_171", "ULD_413", "REV_921", "CORE_REV_921"))
		{
			return 0;
		}
		if (previousSources.Any((ConstructedEntity card) => card.IsHeroPower))
		{
			return 900;
		}
		if (!state.FriendlyBoard.Any((ConstructedEntity card) => card.Races.Any((string race) => race.Equals("TOTEM", StringComparison.OrdinalIgnoreCase))))
		{
			return -2000;
		}
		return 350;
	}

	public int ChoiceAdjustment(ConstructedGameState state, ConstructedEntity option)
	{
		return 0;
	}

	public int LocationPriority(ConstructedGameState state, ConstructedEntity location, ConstructedEntity? target)
	{
		return 0;
	}

	public bool ShouldHoldFaceAttack(ConstructedGameState state, ConstructedEntity attacker)
	{
		return false;
	}

	public bool ShouldAttackBeforePlayingCards(ConstructedGameState state, ConstructedEntity attacker)
	{
		return false;
	}

	public bool ShouldPreferFace(ConstructedGameState state)
	{
		return true;
	}

	private static bool IsAnyCard(ConstructedEntity card, params string[] ids)
	{
		return ids.Any((string id) => card.CardId.Equals(id, StringComparison.OrdinalIgnoreCase));
	}

	private bool TryResolve(ConstructedEntity card, out HearthstoneCardMetadata metadata)
	{
		if (_cards.TryGetByCardId(card.CardId, out metadata))
		{
			return true;
		}
		if (card.DbfId > 0 && _cards.TryGetByDbfId(card.DbfId, out metadata))
		{
			return true;
		}
		if (card.CardId.StartsWith("CORE_", StringComparison.OrdinalIgnoreCase))
		{
			HearthstoneCardDatabase cards = _cards;
			string cardId = card.CardId;
			return cards.TryGetByCardId(cardId.Substring(5, cardId.Length - 5), out metadata);
		}
		return false;
	}

	private static IReadOnlyDictionary<string, int> CardCopies(params (string CardId, int Copies)[] cards)
	{
		return cards.ToDictionary(((string CardId, int Copies) item) => item.CardId, ((string CardId, int Copies) item) => item.Copies, StringComparer.OrdinalIgnoreCase);
	}

	private static IReadOnlyDictionary<string, int> Priorities(params (string CardId, int Priority)[] cards)
	{
		return cards.ToDictionary(((string CardId, int Priority) item) => item.CardId, ((string CardId, int Priority) item) => item.Priority, StringComparer.OrdinalIgnoreCase);
	}

	private static IReadOnlySet<string> Cards(params string[] cards)
	{
		return cards.ToHashSet(StringComparer.OrdinalIgnoreCase);
	}
}
