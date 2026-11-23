using System;
using System.Collections.Generic;
using System.Linq;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public sealed class ConstructedThreatEvaluator
{
	private static readonly IReadOnlyDictionary<string, int> KnownThreats = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
	{
		["GVG_075"] = 100,
		["DRG_023"] = 100,
		["EX1_608"] = 100,
		["BRM_002"] = 100,
		["LOE_077"] = 100,
		["BT_307"] = 100,
		["DMF_120"] = 100,
		["WW_091"] = 100,
		["SW_063"] = 100,
		["TSC_922"] = 100,
		["TSC_074"] = 100,
		["DS1_178"] = 100,
		["WON_133"] = 100,
		["TLC_836"] = 100,
		["NEW1_019"] = 82,
		["EX1_531"] = 82,
		["FP1_028"] = 82,
		["EX1_565"] = 82,
		["CORE_NEW1_027"] = 82,
		["WON_031"] = 82,
		["CORE_EX1_604"] = 82,
		["REV_332"] = 82,
		["CORE_ICC_210"] = 78,
		["RLK_061"] = 75
	};

	private static readonly IReadOnlyDictionary<int, int> KnownThreatsByDbfId = new Dictionary<int, int>
	{
		[2043] = 100,
		[55004] = 100,
		[614] = 100,
		[2275] = 100,
		[2949] = 100,
		[56523] = 100,
		[61642] = 100,
		[102144] = 100,
		[64711] = 100,
		[72314] = 100,
		[78113] = 100,
		[699] = 100,
		[102677] = 100,
		[121029] = 100,
		[1073] = 82,
		[1281] = 82,
		[1910] = 82,
		[1008] = 82,
		[69679] = 82,
		[102556] = 82,
		[69645] = 82,
		[78142] = 82,
		[95746] = 78,
		[78353] = 75
	};

	public ConstructedThreat Evaluate(ConstructedEntity entity, bool faceMode)
	{
		List<string> reasons = new List<string>();
		int score = 20;
		if (KnownThreats.TryGetValue(entity.CardId, out var value) || (entity.DbfId > 0 && KnownThreatsByDbfId.TryGetValue(entity.DbfId, out value)))
		{
			score = value;
			reasons.Add($"固定威胁表 {value}");
		}
		string text = entity.RulesText ?? "";
		HashSet<string> hashSet = entity.Mechanics.ToHashSet(StringComparer.OrdinalIgnoreCase);
		AddIf(Contains(text, "法力值消耗减少", "cost less", "复原", "refresh mana"), 45, "减费/复原法力");
		AddIf(Contains(text, "每当", "在你施放", "在你召唤", "whenever", "after you cast", "after you summon") && Contains(text, "伤害", "抽", "召唤", "damage", "draw", "summon"), 35, "持续触发引擎");
		AddIf(Contains(text, "风怒", "冲锋", "windfury", "charge"), 50, "风怒/冲锋来源");
		AddIf(Contains(text, "抽一张", "抽牌", "draw a card", "draw cards"), 30, "抽牌引擎");
		AddIf(faceMode && (hashSet.Contains("LIFESTEAL") || Contains(text, "吸血", "恢复", "lifesteal", "restore")), 35, "吸血/恢复");
		AddIf(Contains(text, "其他", "攻击力", "other", "attack"), 25, "攻击光环");
		AddIf(entity.Attack >= 5, 15, "高攻击");
		AddIf(entity.Attack >= 8, 20, "极高攻击");
		int score2 = score;
		string tier;
		if (score >= 90)
		{
			tier = "S";
		}
		else
		{
			tier = ((score >= 70) ? "A" : "B");
		}
		return new ConstructedThreat(score2, tier, reasons);
		void AddIf(bool condition, int num, string reason)
		{
			if (condition)
			{
				score += num;
				reasons.Add($"{reason} +{num}");
			}
		}
	}

	private static bool Contains(string text, params string[] needles)
	{
		return needles.Any((string needle) => text.Contains(needle, StringComparison.OrdinalIgnoreCase));
	}
}
