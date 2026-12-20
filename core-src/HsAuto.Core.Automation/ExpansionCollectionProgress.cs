using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HsAuto.Core.Automation;

public sealed record ExpansionCollectionProgress([property: JsonPropertyName("setId")] int SetId, [property: JsonPropertyName("name")] string Name, [property: JsonPropertyName("updatedAtUtc")] DateTimeOffset UpdatedAtUtc, [property: JsonPropertyName("common")] RarityProgress Common, [property: JsonPropertyName("rare")] RarityProgress Rare, [property: JsonPropertyName("epic")] RarityProgress Epic, [property: JsonPropertyName("legendary")] RarityProgress Legendary)
{
	public static ExpansionCollectionProgress FromBridge(JsonElement data)
	{
		int setId = data.GetProperty("setId").GetInt32();
		string name = data.GetProperty("name").GetString()?.Trim();
		Dictionary<string, (int Rarity, bool Owned)> cards = new Dictionary<string, (int, bool)>(StringComparer.OrdinalIgnoreCase);
		foreach (JsonElement item in data.GetProperty("cards").EnumerateArray())
		{
			string cardName = item.GetProperty("name").GetString()?.Trim();
			int rarity = item.GetProperty("rarity").GetInt32();
			if (rarity == 1 || (uint)(rarity - 3) <= 2u)
			{
				if (string.IsNullOrEmpty(cardName))
				{
					throw new InvalidDataException("卡名尚未加载完成。");
				}
				cards.TryGetValue(cardName, out (int, bool) value);
				cards[cardName] = (rarity, value.Item2 || item.GetProperty("owned").GetBoolean());
			}
		}
		if (setId <= 0 || string.IsNullOrEmpty(name) || !new int[4] { 1, 3, 4, 5 }.All((int r) => cards.Values.Any(((int Rarity, bool Owned) c) => c.Rarity == r)))
		{
			throw new InvalidDataException("扩展包卡牌数据不完整。");
		}
		return new ExpansionCollectionProgress(setId, name, DateTimeOffset.UtcNow, Count(1), Count(3), Count(4), Count(5));
		RarityProgress Count(int rarity)
		{
			return new RarityProgress(Enumerable.Count(cards.Values, ((int Rarity, bool Owned) c) => c.Rarity == rarity && c.Owned), Enumerable.Count(cards.Values, ((int Rarity, bool Owned) c) => c.Rarity == rarity));
		}
	}

	public string[] Labels()
	{
		return new string[4]
		{
			Common.Format("普通"),
			Rare.Format("稀有"),
			Epic.Format("史诗"),
			Legendary.Format("传说")
		};
	}
}
