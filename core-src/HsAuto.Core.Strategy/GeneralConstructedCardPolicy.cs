using System;
using System.Collections.Generic;
using System.Linq;
using HsAuto.Core.Cards;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

internal sealed class GeneralConstructedCardPolicy
{
	private static readonly HashSet<string> ImmediateQuestNames = new HashSet<string>(StringComparer.Ordinal)
	{
		"恐怖再起", "放出巨虫", "治愈荒野", "食物链", "禁忌序列", "潜入葛拉卡", "寻求平衡", "暗中设伏", "群山之灵", "逃离邪能地窟",
		"走进失落之城"
	};

	private static readonly IReadOnlyDictionary<string, int> StaticPlayPriorities = new Dictionary<string, int>(StringComparer.Ordinal)
	{
		["顶级恐龙学"] = 900,
		["城市首脑埃舒"] = 100,
		["奇利亚斯豪华版3000型"] = 50,
		["邦桑迪"] = 50,
		["行程保安"] = 50,
		["拾箭龙鹰"] = 20,
		["基尔加丹"] = 20,
		["主人的召唤"] = 20,
		["牧人之杖"] = 16,
		["劳作老马"] = 16,
		["可靠的鱼竿"] = 15,
		["拼布好朋友"] = 15,
		["穆克拉"] = 14,
		["抛接嬉戏"] = 14,
		["远古迅猛龙"] = 14,
		["渺小的振翅蝶"] = 14,
		["黏团焦油"] = 14
	};

	private static readonly IReadOnlyDictionary<string, int> LocationPriorities = new Dictionary<string, int>(StringComparer.Ordinal)
	{
		["惊险悬崖"] = 68,
		["鹦鹉乐园"] = 59,
		["大地之末号"] = 59,
		["尤格-萨隆的监狱"] = 52,
		["维希度斯的窟穴"] = 52,
		["潮汐之池"] = 50,
		["远足步道"] = 49,
		["小玩物小屋"] = 48,
		["树篱迷宫"] = 47
	};

	private readonly HearthstoneCardDatabase _cards;

	public GeneralConstructedCardPolicy(HearthstoneCardDatabase cards)
	{
		_cards = cards;
	}

	public string MappedName(ConstructedEntity card)
	{
		if (!_cards.TryGetByCardId(card.CardId, out HearthstoneCardMetadata metadata))
		{
			return "";
		}
		return metadata.Name;
	}

	public bool IsMappedCard(ConstructedEntity card, string name)
	{
		return string.Equals(MappedName(card), name, StringComparison.Ordinal);
	}

	public bool? MulliganOverride(ConstructedGameState state, ConstructedEntity card, int sameCardCopiesAlreadyKept)
	{
		if (!IsWarrior(state))
		{
			return null;
		}
		switch (MappedName(card))
		{
		case "倒霉的炸药师":
			return true;
		case "剃刀沼泽摇滚明星":
			return false;
		case "萨隆苦囚":
			return sameCardCopiesAlreadyKept == 0;
		case "雷纳索尔王子":
			return false;
		case "奇利亚斯豪华版3000型":
			if (card.CardId.Equals("TOY_330t5", StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}
			break;
		}
		return null;
	}

	public bool IsImmediateQuest(ConstructedEntity card)
	{
		return ImmediateQuestNames.Contains(MappedName(card));
	}

	public bool ShouldDelayCard(ConstructedGameState state, ConstructedEntity card)
	{
		switch (MappedName(card))
		{
		case "阿玛拉的故事":
			return state.HeroHealth + state.HeroArmor >= 15;
		case "惬意的沃金":
			return !HasProfitableVoljinSwap(state);
		case "星辰坠落":
		case "暴风雪":
		case "邪爆":
			return state.EnemyBoard.Count == 0;
		case "末日使者安布拉":
			return !HasOtherDeathrattleCard(state, card);
		default:
			return false;
		}
	}

	public int PlayPriority(ConstructedGameState state, ConstructedEntity card)
	{
		string text = MappedName(card);
		if (ImmediateQuestNames.Contains(text))
		{
			return 10000;
		}
		int num = (StaticPlayPriorities.TryGetValue(text, out var value) ? value : 0);
		int count = state.EnemyBoard.Count;
		int count2 = state.FriendlyBoard.Count;
		int num2 = state.EnemyBoard.Sum((ConstructedEntity entity) => Math.Max(0, entity.Attack));
		int num3 = num;
		int num4;
		switch (text)
		{
		case "时空扭曲":
			num4 = ((count2 < 3) ? (-50) : 100);
			break;
		case "赞达拉的惨象":
			num4 = Enumerable.Count(state.EnemyBoard, (ConstructedEntity entity) => entity.Health <= 2 && !entity.HasDivineShield && !entity.HasImmune) * 40;
			break;
		case "高阶教徒赫雷恩":
			num4 = ((7 - count2 < 2 || !HasDeathrattleCard(state)) ? (-100) : 100);
			break;
		case "拾箭龙鹰":
			if (state.Hand.Count == 1)
			{
				num4 = 80;
				break;
			}
			if (Enumerable.Count(state.Hand, (ConstructedEntity item) => IsMappedCard(item, "拾箭龙鹰")) == 2 && state.Hand.Count == 2)
			{
				num4 = 49;
				break;
			}
			goto default;
		case "卡纳莎的故事":
			num4 = ((count == 0) ? 30 : 8);
			break;
		case "城市首脑埃舒":
			num4 = ((count2 >= 2) ? 1000 : 10);
			break;
		case "漆彩帆布龙":
			num4 = ((count2 >= 2) ? 100 : (-20));
			break;
		case "狡诈的郊狼":
			num4 = ((card.Cost > 3 || state.FriendlyBoard.Any((ConstructedEntity entity) => entity.CanAttack && entity.Attack > 0)) ? (-20) : (20 + (3 - card.Cost) * 10));
			break;
		case "游侠将军希尔瓦娜斯":
			num4 = ((count >= 2) ? 100 : 20);
			break;
		case "游侠新兵温蕾萨":
		case "游侠队长奥蕾莉亚":
			num4 = ((count < 2) ? 50 : 20);
			break;
		case "梦想策划师杰弗里斯":
			num4 = ((count >= 3) ? 80 : ((state.ManaAvailable >= 3) ? 6 : 0));
			break;
		case "永恒雏龙":
			num4 = ((count >= 1 && count <= 2 && num2 > 5) ? 80 : 0);
			break;
		case "海关执法者":
			num4 = ((count == 0 || num2 <= 4) ? 80 : 0);
			break;
		case "星辰坠落":
		case "暴风雪":
			if (count > 0 && state.EnemyBoard.All((ConstructedEntity entity) => entity.Health <= 2))
			{
				num4 = 100;
				break;
			}
			if (count > 0)
			{
				num4 = 20;
				break;
			}
			goto default;
		case "灵魂联结":
			num4 = (state.EnemyBoard.Any((ConstructedEntity entity) => entity.Health <= 3) ? 50 : 0);
			break;
		case "主人的召唤":
			num4 = ((state.Hand.Count < 3) ? 20 : 0);
			break;
		case "惬意的沃金":
			num4 = (HasProfitableVoljinSwap(state) ? 100 : (-300));
			break;
		case "阿玛拉的故事":
			num4 = ((state.HeroHealth + state.HeroArmor < 15) ? 100 : (-300));
			break;
		case "鲜血魔术师":
		{
			if (TryReadCorpseCount(state, out var count3))
			{
				num4 = ((count3 > 0) ? 11 : (-150));
				break;
			}
			goto default;
		}
		default:
			num4 = 0;
			break;
		}
		return num3 + num4;
	}

	public int LocationPriority(ConstructedEntity location)
	{
		if (!LocationPriorities.TryGetValue(MappedName(location), out var value))
		{
			return 0;
		}
		return value;
	}

	public int ChoiceAdjustment(ConstructedGameState state, ConstructedEntity option)
	{
		string a = MappedName(option);
		if (state.Hand.Any((ConstructedEntity card) => IsMappedCard(card, "远古迅猛龙")))
		{
			if (!string.Equals(a, "活性孢子", StringComparison.Ordinal))
			{
				return -1000;
			}
			return 1000;
		}
		if (!state.Hand.Concat(state.FriendlyBoard).Any((ConstructedEntity card) => IsMappedCard(card, "灵魂唤醒者")) || !HasDeathrattle(option))
		{
			return 0;
		}
		return -500;
	}

	private bool HasOtherDeathrattleCard(ConstructedGameState state, ConstructedEntity source)
	{
		return state.Hand.Concat(state.FriendlyBoard).Any((ConstructedEntity card) => !string.Equals(card.EntityId, source.EntityId, StringComparison.OrdinalIgnoreCase) && HasDeathrattle(card));
	}

	private static bool HasDeathrattleCard(ConstructedGameState state)
	{
		return state.Hand.Concat(state.FriendlyBoard).Any(HasDeathrattle);
	}

	private static bool HasDeathrattle(ConstructedEntity card)
	{
		if (!card.Mechanics.Any((string mechanic) => mechanic.Equals("DEATHRATTLE", StringComparison.OrdinalIgnoreCase)) && !card.RulesText.Contains("亡语", StringComparison.Ordinal))
		{
			return card.RulesText.Contains("Deathrattle", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private static bool HasProfitableVoljinSwap(ConstructedGameState state)
	{
		if (state.FriendlyBoard.Count == 0 || state.EnemyBoard.Count == 0)
		{
			return false;
		}
		int num = state.EnemyBoard.Max((ConstructedEntity entity) => entity.Attack + entity.Health);
		int num2 = state.FriendlyBoard.Min((ConstructedEntity entity) => entity.Attack + entity.Health);
		return num > num2;
	}

	private static bool IsWarrior(ConstructedGameState state)
	{
		if (!state.LocalPlayerClass.Contains("WARRIOR", StringComparison.OrdinalIgnoreCase))
		{
			return state.LocalPlayerClass.Contains("战士", StringComparison.Ordinal);
		}
		return true;
	}

	private static bool TryReadCorpseCount(ConstructedGameState state, out int count)
	{
		string[] array = new string[3] { "unity.corpseCount", "constructed.corpseCount", "corpseCount" };
		foreach (string key in array)
		{
			if (state.Tags.TryGetValue(key, out string value) && int.TryParse(value, out count))
			{
				return true;
			}
		}
		count = 0;
		return false;
	}
}
