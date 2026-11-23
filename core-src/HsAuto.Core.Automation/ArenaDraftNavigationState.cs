using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace HsAuto.Core.Automation;

public sealed record ArenaDraftNavigationState
{
	public bool Ready { get; set; }

	public bool ManagerReady { get; set; }

	public bool ReadyToPick { get; set; }

	public bool DraftVisible { get; set; }

	public bool CardsBeingShown { get; set; }

	public bool HandlingChoiceDisplay { get; set; }

	public bool AnimationComplete { get; set; }

	public bool IsRedrafting { get; set; }

	public string ArenaState { get; set; } = "";

	public string DeckId { get; set; } = "";

	public int ChoiceSetId { get; set; }

	public string HeroCardId { get; set; } = "";

	public string HeroPowerCardId { get; set; } = "";

	public string BattleTag { get; set; } = "";

	public bool IsUnderground { get; set; }

	public int Wins { get; set; }

	public int Losses { get; set; }

	public int DeckCardCount { get; set; } = -1;

	public int DeckMaxCardCount { get; set; } = -1;

	public IReadOnlyList<ArenaDraftChoice> Choices { get; set; } = Array.Empty<ArenaDraftChoice>();

	public IReadOnlyList<ArenaDraftDeckCard> DeckCards { get; set; } = Array.Empty<ArenaDraftDeckCard>();

	public IReadOnlyList<ArenaDraftDeckCard> RedraftCards { get; set; } = Array.Empty<ArenaDraftDeckCard>();

	public IReadOnlyList<ArenaDraftDeckCard> BaseDeckCards { get; set; } = Array.Empty<ArenaDraftDeckCard>();

	public bool MissingActiveDraftChoices
	{
		get
		{
			if (ManagerReady && Choices.Count == 0 && !ReadyToPick && !CardsBeingShown)
			{
				if (!ArenaState.Equals("DRAFTING", StringComparison.OrdinalIgnoreCase))
				{
					return ArenaState.Equals("REDRAFTING", StringComparison.OrdinalIgnoreCase);
				}
				return true;
			}
			return false;
		}
	}

	public bool IsDraftFlow
	{
		get
		{
			if (!ArenaState.Equals("NO_RUN", StringComparison.OrdinalIgnoreCase) && !ArenaState.Equals("NO_ACTIVE_RUN", StringComparison.OrdinalIgnoreCase))
			{
				if (!ReadyToPick && (!CardsBeingShown || Choices.Count <= 0) && (!IsRedrafting || !ArenaState.Equals("REDRAFTING", StringComparison.OrdinalIgnoreCase) || Choices.Count <= 0) && (!ArenaState.Equals("DRAFTING", StringComparison.OrdinalIgnoreCase) || Choices.Count <= 0))
				{
					return ArenaState.Equals("EDITING_DECK", StringComparison.OrdinalIgnoreCase);
				}
				return true;
			}
			return false;
		}
	}

	public bool CompletedDraftAwaitingExit
	{
		get
		{
			if (DraftVisible && !IsRedrafting && ArenaState.Equals("MIDRUN", StringComparison.OrdinalIgnoreCase) && DeckMaxCardCount > 0 && DeckCardCount >= DeckMaxCardCount && !ReadyToPick)
			{
				return !CardsBeingShown;
			}
			return false;
		}
	}

	public static ArenaDraftNavigationState FromBridge(JsonElement data)
	{
		IReadOnlyList<ArenaDraftChoice> choices = ReadChoices(data);
		bool handlingChoiceDisplay = ReadBool(data, "handlingChoiceDisplay");
		bool animationComplete = ReadBool(data, "animationComplete");
		return new ArenaDraftNavigationState
		{
			Ready = ReadBool(data, "ready"),
			ManagerReady = ReadBool(data, "managerReady"),
			ReadyToPick = ReadBool(data, "readyToPick"),
			DraftVisible = ReadBool(data, "draftVisible"),
			CardsBeingShown = ReadBool(data, "cardsBeingShown"),
			HandlingChoiceDisplay = handlingChoiceDisplay,
			AnimationComplete = animationComplete,
			IsRedrafting = ReadBool(data, "isRedrafting"),
			ArenaState = ReadString(data, "arenaState"),
			DeckId = ReadString(data, "deckId"),
			ChoiceSetId = ReadInt(data, "choiceSetId", 0),
			HeroCardId = ReadString(data, "heroCardId"),
			HeroPowerCardId = ReadString(data, "heroPowerCardId"),
			BattleTag = ReadString(data, "battleTag"),
			IsUnderground = ReadBool(data, "isUnderground"),
			Wins = ReadInt(data, "wins", 0),
			Losses = ReadInt(data, "losses", 0),
			DeckCardCount = ReadInt(data, "deckCardCount", -1),
			DeckMaxCardCount = ReadInt(data, "deckMaxCardCount", -1),
			Choices = choices,
			DeckCards = ReadDeckCards(data),
			RedraftCards = ReadDeckCards(data, "redraftCards"),
			BaseDeckCards = ReadDeckCards(data, "baseDeckCards")
		};
	}

	private static IReadOnlyList<ArenaDraftChoice> ReadChoices(JsonElement data)
	{
		if (!data.TryGetProperty("choices", out var value) || value.ValueKind != JsonValueKind.Array)
		{
			return Array.Empty<ArenaDraftChoice>();
		}
		return (from choice in value.EnumerateArray()
			select new ArenaDraftChoice(ReadInt(choice, "index", -1), ReadString(choice, "cardId"), ReadString(choice, "premium"), ReadBool(choice, "valid"), ReadBool(choice, "actorReady"))
			{
				PackageCards = ReadStrings(choice, "packageCards")
			} into choice
			where choice.Index > 0 && !string.IsNullOrWhiteSpace(choice.CardId)
			select choice).ToArray();
	}

	private static IReadOnlyList<ArenaDraftDeckCard> ReadDeckCards(JsonElement data, string property = "deckCards")
	{
		if (!data.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Array)
		{
			return Array.Empty<ArenaDraftDeckCard>();
		}
		return (from card in value.EnumerateArray()
			select new ArenaDraftDeckCard(ReadString(card, "cardId"), Math.Max(0, ReadInt(card, "count", 0)), ReadBool(card, "isNew")) into card
			where card.Count > 0 && !string.IsNullOrWhiteSpace(card.CardId)
			select card).ToArray();
	}

	private static bool ReadBool(JsonElement data, string name)
	{
		if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var value))
		{
			return value.ValueKind == JsonValueKind.True;
		}
		return false;
	}

	private static IReadOnlyList<string> ReadStrings(JsonElement data, string name)
	{
		if (!data.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
		{
			return Array.Empty<string>();
		}
		return (from v in value.EnumerateArray()
			select v.GetString() ?? "" into v
			where v.Length > 0
			select v).ToArray();
	}

	private static int ReadInt(JsonElement data, string name, int fallback)
	{
		if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(name, out var value))
		{
			return fallback;
		}
		switch (value.ValueKind)
		{
		case JsonValueKind.Number:
		{
			if (value.TryGetInt32(out var value2))
			{
				return value2;
			}
			break;
		}
		case JsonValueKind.String:
		{
			if (int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
			{
				return result;
			}
			break;
		}
		}
		return fallback;
	}

	private static string ReadString(JsonElement data, string name)
	{
		if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(name, out var value))
		{
			return "";
		}
		return value.ToString();
	}
}
