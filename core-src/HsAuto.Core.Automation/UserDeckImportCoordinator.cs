using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Decks;

namespace HsAuto.Core.Automation;

public sealed class UserDeckImportCoordinator(UnityBridgeClient client)
{
	public Action<string>? Progress { get; set; }

	private async Task<JsonElement> Send(string command, object args, CancellationToken ct)
	{
		for (int i = 0; i < 60; i++)
		{
			BridgeResponse bridgeResponse = await client.SendAsync(command, args, 8000, ct);
			if (!bridgeResponse.Ok)
			{
				throw new InvalidOperationException(bridgeResponse.Error);
			}
			if (!bridgeResponse.Data.TryGetProperty("ready", out var value) || value.ValueKind != JsonValueKind.False)
			{
				return bridgeResponse.Data;
			}
			await Task.Delay(500, ct);
		}
		throw new TimeoutException("等待收藏数据超时，请稍后重试。");
	}

	public async Task<ImportedUserDeck> ImportAsync(DeckImportInput input, CancellationToken ct)
	{
		Progress?.Invoke("正在校验卡组、缺卡和可用粉尘…");
		JsonElement jsonElement = await Send("userDeckImportPlan", new
		{
			code = input.Code
		}, ct);
		string signature = jsonElement.GetProperty("signature").GetString();
		string format = jsonElement.GetProperty("format").GetString();
		if (format != input.Format)
		{
			throw new InvalidOperationException("游戏返回的卡组模式与代码不一致。");
		}
		string name = DeckImportInput.UniqueName(input.Name, from e in jsonElement.GetProperty("names").EnumerateArray()
			select e.GetString());
		Progress?.Invoke($"预检通过，补齐普通卡预计消耗{jsonElement.GetProperty("cost").GetInt64()}粉尘。");
		long spent = 0L;
		foreach (JsonElement item in jsonElement.GetProperty("missing").EnumerateArray())
		{
			string cardId = item.GetProperty("cardId").GetString();
			int count = item.GetProperty("count").GetInt32();
			int owned = item.GetProperty("owned").GetInt32();
			Progress?.Invoke($"正在静默合成普通卡：{item.GetProperty("name").GetString()} ×{count}");
			if ((await Send("craftUserDeckImportCard", new
			{
				code = input.Code,
				cardId = cardId,
				count = count,
				expectedOwned = owned
			}, ct)).TryGetProperty("cost", out var value))
			{
				spent += value.GetInt64();
			}
			bool confirmed = false;
			for (int attempt = 0; attempt < 60; attempt++)
			{
				await Task.Delay(500, ct);
				if ((await Send("userDeckImportCardState", new { cardId }, ct)).GetProperty("owned").GetInt32() >= owned + count)
				{
					confirmed = true;
					break;
				}
			}
			if (!confirmed)
			{
				throw new TimeoutException("合成回执超时，已停止；不会自动重复合成，请核对收藏后重试。");
			}
		}
		ct.ThrowIfCancellationRequested();
		Progress?.Invoke("卡牌已齐全，正在静默创建并核对卡组…");
		HashSet<long> before = (from d in (await Send("studioDecks", new { }, ct)).GetProperty("decks").EnumerateArray()
			select d.GetProperty("deckId").GetInt64()).ToHashSet();
		await Send("importStudioDeck", new
		{
			code = input.Code,
			name = name,
			forceNew = true
		}, ct);
		for (int owned = 0; owned < 120; owned++)
		{
			await Task.Delay(500, ct);
			JsonElement jsonElement2 = await Send("studioDecks", new { }, ct);
			if (jsonElement2.GetProperty("importPending").GetBoolean())
			{
				continue;
			}
			string text = jsonElement2.GetProperty("importError").GetString();
			if (!string.IsNullOrEmpty(text))
			{
				throw new InvalidOperationException(text);
			}
			foreach (JsonElement item2 in jsonElement2.GetProperty("decks").EnumerateArray())
			{
				long @int = item2.GetProperty("deckId").GetInt64();
				if (!before.Contains(@int) && !(item2.GetProperty("name").GetString() != name))
				{
					if (item2.GetProperty("signature").GetString() != signature || item2.GetProperty("isPlayable").ValueKind != JsonValueKind.True)
					{
						throw new InvalidOperationException("新卡组未通过完整性或可用性检查，原运行配置已保留：" + item2.GetProperty("unavailableReason").GetString());
					}
					return new ImportedUserDeck(@int, name, format, spent);
				}
			}
		}
		throw new TimeoutException("卡组保存确认超时，原运行配置已保留，请检查游戏收藏。");
	}
}
