using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Automation;

public sealed class HearthstoneAccountDetailsClient
{
	private readonly UnityBridgeClient _client;

	public HearthstoneAccountDetailsClient(UnityBridgeClient client)
	{
		_client = client;
	}

	public async Task<HearthstoneAccountDetailsSnapshot> ReadAsync(CancellationToken cancellationToken, bool allowInGame = true, bool preferVisibleConstructedRank = false)
	{
		return Parse(await _client.SendAsync("accountDetails", new { allowInGame, preferVisibleConstructedRank }, 5000, cancellationToken));
	}

	public static HearthstoneAccountDetailsSnapshot Parse(BridgeResponse response)
	{
		if (!response.Ok)
		{
			return HearthstoneAccountDetailsSnapshot.Unavailable(response.Error ?? "UnityBridge request failed.");
		}
		JsonElement data = response.Data;
		JsonElement element = GetObject(data, "rewardTrack");
		JsonElement jsonElement = GetObject(data, "questStatus");
		JsonElement element2 = GetObject(data, "constructedRanks");
		HearthstoneAccountDetailsSnapshot hearthstoneAccountDetailsSnapshot = new HearthstoneAccountDetailsSnapshot(GetBool(data, "ready"), GetBool(data, "loggedIn"), GetBool(data, "rewardTracksReady"), GetBool(data, "goldAvailable"), GetBool(data, "inGame"), GetString(data, "reason"), GetLong(data, "elapsedMs"), GetInt(element, "trackId"), GetString(element, "name"), GetInt(element, "season"), GetInt(element, "currentLevel"), GetLong(element, "currentLevelExperience"), GetLong(element, "nextLevelExperience"), GetLong(element, "totalExperience"), GetLong(element, "maximumExperience"), GetInt(element, "levelSoftCap"), GetInt(element, "levelHardCap"), GetLong(data, "gold"), GetBool(jsonElement, "ready"), ParseQuests(jsonElement))
		{
			BattleTag = GetString(data, "battleTag"),
			TrackEndDate = (DateOnly.TryParseExact(GetString(element, "endDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var result) ? new DateOnly?(result) : ((DateOnly?)null)),
			GoldError = GetString(data, "goldReason"),
			DustAvailable = GetBool(data, "dustAvailable"),
			SpendableDust = GetLong(data, "spendableDust"),
			MassDisenchantDust = GetLong(data, "massDisenchantDust"),
			TotalDust = GetLong(data, "dust"),
			RankedPlayAvailable = GetBool(data, "rankedPlayAvailable"),
			StandardRank = ParseConstructedRank(GetObject(element2, "standard"), "Standard"),
			WildRank = ParseConstructedRank(GetObject(element2, "wild"), "Wild"),
			ArenaTicketsAvailable = GetBool(data, "arenaTicketsAvailable"),
			ArenaTickets = Math.Max(0L, GetLong(data, "arenaTickets")),
			CardPackCount = ((TryGetProperty(data, "cardPackCount", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var value2) && value2 >= 0) ? new long?(value2) : ((long?)null))
		};
		HearthstoneAccountDetailsSnapshot hearthstoneAccountDetailsSnapshot2 = hearthstoneAccountDetailsSnapshot;
		bool flag = TryGetProperty(data, "undergroundArenaUnlocked", out var value3);
		if (flag)
		{
			JsonValueKind valueKind = value3.ValueKind;
			bool flag2 = valueKind - 5 <= JsonValueKind.Object;
			flag = flag2;
		}
		hearthstoneAccountDetailsSnapshot2.UndergroundArenaUnlocked = (flag ? new bool?(value3.GetBoolean()) : ((bool?)null));
		hearthstoneAccountDetailsSnapshot.BattlegroundsRatingAvailable = GetBool(data, "battlegroundsRatingAvailable");
		hearthstoneAccountDetailsSnapshot.BattlegroundsRating = Math.Max(0, GetInt(data, "battlegroundsRating"));
		return hearthstoneAccountDetailsSnapshot;
	}

	private static HearthstoneConstructedRankSnapshot ParseConstructedRank(JsonElement rank, string fallbackFormat)
	{
		if (rank.ValueKind != JsonValueKind.Object)
		{
			return HearthstoneConstructedRankSnapshot.Unavailable(fallbackFormat);
		}
		bool available = GetBool(rank, "available");
		string text = GetString(rank, "format");
		return new HearthstoneConstructedRankSnapshot(available, (text != null && text.Length > 0) ? text : fallbackFormat, GetBool(rank, "isNewPlayer"), GetBool(rank, "isLegend"), Math.Max(0, GetInt(rank, "legendRank")), Math.Max(0, GetInt(rank, "starLevel")), Math.Max(0, GetInt(rank, "leagueId")), GetString(rank, "rankName"), GetString(rank, "medalText"), GetString(rank, "cheatName"), GetString(rank, "displayName"), GetString(rank, "reason"))
		{
			Stars = Math.Max(0, GetInt(rank, "stars"))
		};
	}

	private static IReadOnlyList<HearthstoneAccountQuestSnapshot> ParseQuests(JsonElement questStatus)
	{
		if (!TryGetProperty(questStatus, "tasks", out var value) || value.ValueKind != JsonValueKind.Array)
		{
			return Array.Empty<HearthstoneAccountQuestSnapshot>();
		}
		return (from task in value.EnumerateArray()
			select new HearthstoneAccountQuestSnapshot(GetInt(task, "questId"), GetString(task, "poolType"), GetString(task, "name"), GetString(task, "description"), Math.Max(0, GetInt(task, "progress")), Math.Max(0, GetInt(task, "quota")), Math.Max(0, GetInt(task, "rewardTrackXp")), GetString(task, "status"), GetBool(task, "isChainQuest")) into task
			where task.QuestId > 0 && (task.Quota <= 0 || task.Progress < task.Quota)
			select task).ToArray();
	}

	private static JsonElement GetObject(JsonElement element, string name)
	{
		if (!TryGetProperty(element, name, out var value) || value.ValueKind != JsonValueKind.Object)
		{
			return default;
		}
		return value;
	}

	private static string GetString(JsonElement element, string name)
	{
		if (!TryGetProperty(element, name, out var value))
		{
			return "";
		}
		return value.ToString();
	}

	private static int GetInt(JsonElement element, string name)
	{
		if (!TryGetProperty(element, name, out var value) || !value.TryGetInt32(out var value2))
		{
			return 0;
		}
		return value2;
	}

	private static long GetLong(JsonElement element, string name)
	{
		if (!TryGetProperty(element, name, out var value) || !value.TryGetInt64(out var value2))
		{
			return 0L;
		}
		return value2;
	}

	private static bool GetBool(JsonElement element, string name)
	{
		bool flag = TryGetProperty(element, name, out var value);
		if (flag)
		{
			JsonValueKind valueKind = value.ValueKind;
			bool flag2 = valueKind - 5 <= JsonValueKind.Object;
			flag = flag2;
		}
		if (flag)
		{
			return value.GetBoolean();
		}
		return false;
	}

	private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
	{
		if (element.ValueKind == JsonValueKind.Object)
		{
			if (element.TryGetProperty(name, out value))
			{
				return true;
			}
			foreach (JsonProperty item in element.EnumerateObject())
			{
				if (string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase))
				{
					value = item.Value;
					return true;
				}
			}
		}
		value = default;
		return false;
	}
}
