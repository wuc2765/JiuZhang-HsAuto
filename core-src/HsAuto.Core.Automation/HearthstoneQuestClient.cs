using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Automation;

public sealed class HearthstoneQuestClient
{
	private readonly UnityBridgeClient _client;

	public HearthstoneQuestClient(UnityBridgeClient client)
	{
		_client = client;
	}

	public Task<HearthstoneQuestSnapshot?> ReadStatusAsync(CancellationToken cancellationToken)
	{
		return ReadSnapshotAsync("questStatus", cancellationToken);
	}

	public Task<HearthstoneQuestSnapshot?> ReadAvailabilityAsync(CancellationToken cancellationToken)
	{
		return ReadSnapshotAsync("questAvailability", cancellationToken);
	}

	public async Task<HearthstoneQuestRerollResult> RerollAsync(int questId, string poolType, int expectedProgress, bool dryRun, CancellationToken cancellationToken)
	{
		BridgeResponse bridgeResponse = await _client.SendAsync("rerollQuest", new
		{
			questId = questId,
			expectedPoolType = poolType,
			expectedProgress = expectedProgress,
			dryRun = dryRun
		}, 5000, cancellationToken);
		return new HearthstoneQuestRerollResult(bridgeResponse.Ok && GetBool(bridgeResponse.Data, "requestSubmitted"), bridgeResponse.Ok && GetBool(bridgeResponse.Data, "validated"), bridgeResponse.Error ?? "");
	}

	private async Task<HearthstoneQuestSnapshot?> ReadSnapshotAsync(string command, CancellationToken cancellationToken)
	{
		BridgeResponse bridgeResponse = await _client.SendAsync(command, null, 5000, cancellationToken);
		if (!bridgeResponse.Ok)
		{
			return null;
		}
		HearthstoneQuestInfo[] tasks = (from item in ReadArray(bridgeResponse.Data, "tasks")
			select new HearthstoneQuestInfo(GetInt(item, "questId"), GetInt(item, "poolId"), GetString(item, "poolType"), GetString(item, "name"), GetString(item, "description"), GetInt(item, "progress"), GetInt(item, "quota"), GetInt(item, "rerollCount"), GetInt(item, "rewardTrackXp"), GetBool(item, "isChainQuest"), GetString(item, "status")) into item
			where item.QuestId > 0
			select item).ToArray();
		HearthstoneQuestPoolInfo[] pools = (from item in ReadArray(bridgeResponse.Data, "pools")
			select new HearthstoneQuestPoolInfo(GetInt(item, "poolId"), GetString(item, "poolType"), GetInt(item, "rerollAvailableCount"), GetInt(item, "secondsUntilNextGrant"), GetInt(item, "bankedQuestCount"))).ToArray();
		return new HearthstoneQuestSnapshot(GetBool(bridgeResponse.Data, "ready"), tasks, pools);
	}

	private static IEnumerable<JsonElement> ReadArray(JsonElement element, string name)
	{
		if (element.ValueKind != JsonValueKind.Object || !TryGetProperty(element, name, out var value) || value.ValueKind != JsonValueKind.Array)
		{
			return Array.Empty<JsonElement>();
		}
		return (from item in value.EnumerateArray()
			select item.Clone()).ToArray();
	}

	private static string GetString(JsonElement element, string name)
	{
		if (element.ValueKind != JsonValueKind.Object || !TryGetProperty(element, name, out var value))
		{
			return "";
		}
		return value.ToString();
	}

	private static int GetInt(JsonElement element, string name)
	{
		if (element.ValueKind != JsonValueKind.Object || !TryGetProperty(element, name, out var value) || !value.TryGetInt32(out var value2))
		{
			return 0;
		}
		return value2;
	}

	private static bool GetBool(JsonElement element, string name)
	{
		JsonElement value = default;
		bool flag = element.ValueKind == JsonValueKind.Object && TryGetProperty(element, name, out value);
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
		value = default;
		return false;
	}
}
