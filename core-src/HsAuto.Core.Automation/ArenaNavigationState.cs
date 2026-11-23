using System;
using System.Globalization;
using System.Text.Json;
using HsAuto.Core.Configuration;

namespace HsAuto.Core.Automation;

public sealed record ArenaNavigationState
{
	public bool Ready { get; set; }

	public bool BattlegroundsLobbyVisible { get; set; }

	public bool ArenaLandingVisible { get; set; }

	public bool SceneReady { get; set; }

	public bool? UndergroundUnlocked { get; set; }

	public int LandingInstanceId { get; set; }

	public ArenaVariant SelectedVariant { get; set; }

	public bool HasActiveRun { get; set; }

	public bool ActiveRunButtonVisible { get; set; }

	public bool NoActiveRunButtonVisible { get; set; }

	public bool PlayButtonEnabled { get; set; }

	public int TicketsOwned { get; set; } = -1;

	public int TicketsRequired { get; set; } = 1;

	public int TicketGoldCost { get; set; } = 150;

	public long Gold { get; set; }

	public bool GoldAvailable { get; set; }

	public int Wins { get; set; } = -1;

	public int Losses { get; set; } = -1;

	public bool ShouldBeDrafting { get; set; }

	public bool HasDraftedCards { get; set; }

	public bool DraftingVisible { get; set; }

	public bool Redrafting { get; set; }

	public bool RewardsVisible { get; set; }

	public bool RewardListPopupVisible { get; set; }

	public bool MatchmakingVisible { get; set; }

	public bool HasVisibleUndergroundRedraftAction
	{
		get
		{
			if (SelectedVariant == ArenaVariant.Underground && ArenaLandingVisible && HasActiveRun && ActiveRunButtonVisible && PlayButtonEnabled)
			{
				return Redrafting;
			}
			return false;
		}
	}

	public static ArenaNavigationState FromBridge(JsonElement data)
	{
		ArenaNavigationState arenaNavigationState = new ArenaNavigationState
		{
			Ready = ReadBool(data, "ready"),
			BattlegroundsLobbyVisible = ReadBool(data, "battlegroundsLobbyVisible"),
			ArenaLandingVisible = ReadBool(data, "arenaLandingVisible"),
			SceneReady = ReadBool(data, "sceneReady")
		};
		ArenaNavigationState arenaNavigationState2 = arenaNavigationState;
		bool flag = data.TryGetProperty("undergroundUnlocked", out var value);
		if (flag)
		{
			JsonValueKind valueKind = value.ValueKind;
			bool flag2 = valueKind - 5 <= JsonValueKind.Object;
			flag = flag2;
		}
		arenaNavigationState2.UndergroundUnlocked = (flag ? new bool?(value.GetBoolean()) : ((bool?)null));
		arenaNavigationState.LandingInstanceId = ReadInt(data, "landingInstanceId", 0);
		arenaNavigationState.SelectedVariant = (string.Equals(ReadString(data, "selectedMode"), "Underground", StringComparison.OrdinalIgnoreCase) ? ArenaVariant.Underground : ArenaVariant.Normal);
		arenaNavigationState.HasActiveRun = ReadBool(data, "hasActiveRun");
		arenaNavigationState.ActiveRunButtonVisible = ReadBool(data, "activeRunButtonVisible");
		arenaNavigationState.NoActiveRunButtonVisible = ReadBool(data, "noActiveRunButtonVisible");
		arenaNavigationState.PlayButtonEnabled = ReadBool(data, "playButtonEnabled");
		arenaNavigationState.TicketsOwned = ReadInt(data, "ticketsOwned", -1);
		arenaNavigationState.TicketsRequired = Math.Max(1, ReadInt(data, "ticketsRequired", 1));
		arenaNavigationState.TicketGoldCost = Math.Max(1, ReadInt(data, "ticketGoldCost", 150));
		arenaNavigationState.Gold = Math.Max(0L, ReadLong(data, "gold"));
		arenaNavigationState.GoldAvailable = ReadBool(data, "goldAvailable");
		arenaNavigationState.Wins = ReadInt(data, "wins", -1);
		arenaNavigationState.Losses = ReadInt(data, "losses", -1);
		arenaNavigationState.ShouldBeDrafting = ReadBool(data, "shouldBeDrafting");
		arenaNavigationState.HasDraftedCards = ReadBool(data, "hasDraftedCards");
		arenaNavigationState.DraftingVisible = ReadBool(data, "draftingVisible");
		arenaNavigationState.Redrafting = ReadBool(data, "redrafting");
		arenaNavigationState.RewardsVisible = ReadBool(data, "rewardsVisible");
		arenaNavigationState.RewardListPopupVisible = ReadBool(data, "rewardListPopupVisible");
		arenaNavigationState.MatchmakingVisible = ReadBool(data, "matchmakingVisible");
		return arenaNavigationState;
	}

	private static bool ReadBool(JsonElement data, string name)
	{
		if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var value))
		{
			return value.ValueKind == JsonValueKind.True;
		}
		return false;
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

	private static long ReadLong(JsonElement data, string name)
	{
		if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(name, out var value))
		{
			return 0L;
		}
		switch (value.ValueKind)
		{
		case JsonValueKind.Number:
		{
			if (value.TryGetInt64(out var value2))
			{
				return value2;
			}
			break;
		}
		case JsonValueKind.String:
		{
			if (long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
			{
				return result;
			}
			break;
		}
		}
		return 0L;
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
