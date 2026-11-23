using System;
using System.Linq;
using HsAuto.Decks;

namespace HsAuto.Remote;

public static class GoldStudioConfigurationPolicy
{
	public const string MinimumClientVersion = "0.9.10";

	public const string DefaultTargetRank = "Gold10";

	public static readonly GoldStudioOption[] ConstructedStrategies = new GoldStudioOption[2]
	{
		new GoldStudioOption("BuiltInConstructedBasic", "传统基础"),
		new GoldStudioOption("NeteaseBoxConstructed", "最强AI")
	};

	public static readonly GoldStudioOption[] BattlegroundsStrategies = new GoldStudioOption[2]
	{
		new GoldStudioOption("BuiltInHeuristic", "内置酒馆策略"),
		new GoldStudioOption("NeteaseBoxBattlegroundsMax10", "超强AI")
	};

	public static readonly GoldStudioOption[] ArenaStrategies = new GoldStudioOption[1]
	{
		new GoldStudioOption("NeteaseBoxArena", "更强AI")
	};

	public static readonly GoldStudioRankTarget[] RankTargets = new GoldStudioRankTarget[7]
	{
		new GoldStudioRankTarget("Gold10", "黄金10", 21),
		new GoldStudioRankTarget("Gold5", "黄金5", 26),
		new GoldStudioRankTarget("Platinum10", "白金10", 31),
		new GoldStudioRankTarget("Platinum5", "白金5", 36),
		new GoldStudioRankTarget("Diamond10", "钻石10", 41),
		new GoldStudioRankTarget("Diamond5", "钻石5", 46),
		new GoldStudioRankTarget("Legend", "传说", 51)
	};

	public static bool IsRankedMode(string? mode)
	{
		if (mode == "Constructed:Standard" || mode == "Constructed:Wild")
		{
			return true;
		}
		return false;
	}

	public static GoldStudioOption[] Strategies(string? mode)
	{
		switch (mode)
		{
		case "Constructed:Standard":
		case "Constructed:Wild":
		case "Constructed:Casual":
			return ConstructedStrategies;
		case "Battlegrounds":
			return BattlegroundsStrategies;
		case "ArenaNormal":
		case "ArenaUnderground":
			return ArenaStrategies;
		default:
			return Array.Empty<GoldStudioOption>();
		}
	}

	public static bool RequiresNewClient(string? strategy, string? stopCondition, string? deckPreset = null)
	{
		if (string.IsNullOrEmpty(strategy) && !(stopCondition == "Rank"))
		{
			return !string.IsNullOrWhiteSpace(deckPreset);
		}
		return true;
	}

	public static bool RankReached(string target, int level)
	{
		if (level >= 1 && level <= 51)
		{
			return RankTargets.Any((GoldStudioRankTarget t) => t.Value == target && level >= t.Level);
		}
		return false;
	}

	public static string RankLabel(string target)
	{
		return RankTargets.FirstOrDefault((GoldStudioRankTarget t) => t.Value == target)?.Label ?? target;
	}

	public static void Validate(GoldStudioSettings settings)
	{
		GoldStudioOption[] array = Strategies(settings.Mode);
		string[] source = GoldStudioDeckPreset.Parse(settings.DeckPreset);
		if (!settings.Mode.StartsWith("Constructed:") && source.Any((string d) => d != "自动"))
		{
			throw new ArgumentException("指定卡组仅适用于传统对战，其他模式请使用自动。");
		}
		bool flag = array.Length == 0;
		if (!flag)
		{
			int perSlotCapacity = settings.PerSlotCapacity;
			bool flag2 = ((perSlotCapacity < 1 || perSlotCapacity > 50) ? true : false);
			flag = flag2;
		}
		bool flag3 = flag;
		if (!flag3)
		{
			int perSlotCapacity = settings.PeriodCount;
			bool flag2 = (((uint)(perSlotCapacity - 1) <= 3u || perSlotCapacity == 6) ? true : false);
			flag3 = !flag2;
		}
		bool flag4 = flag3;
		if (!flag4)
		{
			int perSlotCapacity = settings.TargetGold;
			bool flag2 = ((perSlotCapacity < 1 || perSlotCapacity > 1000000) ? true : false);
			flag4 = flag2;
		}
		if (flag4)
		{
			throw new ArgumentException("模式、并发数（1–50）、时段或金币目标无效。");
		}
		string stopCondition = settings.StopCondition;
		flag4 = ((stopCondition == "Gold" || stopCondition == "Rank") ? true : false);
		if (!flag4 || !RankTargets.Any((GoldStudioRankTarget t) => t.Value == settings.TargetRank))
		{
			throw new ArgumentException("请选择有效的目标停止条件和段位。");
		}
		if (settings.StopCondition == "Rank" && !IsRankedMode(settings.Mode))
		{
			throw new ArgumentException("按达到段位停止仅适用于标准和狂野模式。");
		}
		if (!string.IsNullOrEmpty(settings.StrategyName) && !array.Any((GoldStudioOption s) => s.Value == settings.StrategyName))
		{
			throw new ArgumentException("所选预设策略不适用于该模式。");
		}
	}
}
