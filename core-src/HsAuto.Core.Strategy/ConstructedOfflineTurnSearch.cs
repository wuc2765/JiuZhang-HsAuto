using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using HsAuto.Core.Cards;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

internal sealed class ConstructedOfflineTurnSearch
{
	private sealed record SearchCandidate(ConstructedAction Action, ConstructedEntity? Source, ConstructedEntity? Target, bool Authoritative);

	private sealed class SearchNode
	{
		public int Mana { get; set; }

		public int InitialMana { get; set; }

		public int NonHeroPowerManaSpent { get; set; }

		public int MaximumMana { get; set; }

		public int ManaWithoutCoin { get; set; }

		public bool CoinPlayed { get; set; }

		public bool CoinEnabledFollowUp { get; set; }

		public int FriendlyBoardCount { get; set; }

		public int FriendlyMinionCount { get; set; }

		public int OpponentEffectiveHealth { get; set; }

		public double Score { get; set; }

		public bool LethalBonusApplied { get; set; }

		public Dictionary<string, double> ScoreBreakdown { get; set; } = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

		public Dictionary<string, ConstructedEntity> HandEntities { get; set; } = new Dictionary<string, ConstructedEntity>(StringComparer.OrdinalIgnoreCase);

		public HashSet<string> HandEntityIds { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		public HashSet<string> UsedSources { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		public Dictionary<string, int> EnemyHealth { get; set; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

		public HashSet<string> EnemyDivineShields { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		public Dictionary<string, int> FriendlyHealth { get; set; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

		public Dictionary<string, int> FriendlyAttack { get; set; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

		public HashSet<string> FriendlyDivineShields { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		public List<SearchCandidate> Sequence { get; set; } = new List<SearchCandidate>();

		public int LivingEnemyMinions => Enumerable.Count(EnemyHealth, (KeyValuePair<string, int> pair) => pair.Value > 0);

		public void AddScore(string category, double amount)
		{
			if (!(Math.Abs(amount) < 0.0001))
			{
				Score += amount;
				ScoreBreakdown[category] = ScoreBreakdown.GetValueOrDefault(category) + amount;
			}
		}

		public void AddLethalBonus(double amount)
		{
			if (!LethalBonusApplied)
			{
				LethalBonusApplied = true;
				AddScore("斩杀", amount);
			}
		}

		public static SearchNode Create(ConstructedGameState state)
		{
			return new SearchNode
			{
				Mana = Math.Max(0, state.ManaAvailable),
				InitialMana = Math.Max(0, state.ManaAvailable),
				MaximumMana = Math.Max(state.ManaTotal, state.ManaAvailable),
				ManaWithoutCoin = Math.Max(0, state.ManaAvailable),
				FriendlyBoardCount = state.FriendlyBoard.Count,
				FriendlyMinionCount = Enumerable.Count(state.FriendlyBoard, (ConstructedEntity item) => item.IsMinion && item.Health > 0),
				OpponentEffectiveHealth = Math.Max(0, state.OpponentHealth + state.OpponentArmor),
				HandEntities = state.Hand.ToDictionary((ConstructedEntity item) => item.EntityId, StringComparer.OrdinalIgnoreCase),
				HandEntityIds = state.Hand.Select((ConstructedEntity item) => item.EntityId).ToHashSet(StringComparer.OrdinalIgnoreCase),
				EnemyHealth = state.EnemyBoard.Where((ConstructedEntity item) => item.IsMinion && item.Health > 0).ToDictionary((ConstructedEntity item) => item.EntityId, (ConstructedEntity item) => item.Health, StringComparer.OrdinalIgnoreCase),
				EnemyDivineShields = (from item in state.EnemyBoard
					where item.IsMinion && item.Health > 0 && item.HasDivineShield
					select item.EntityId).ToHashSet(StringComparer.OrdinalIgnoreCase),
				FriendlyHealth = state.FriendlyBoard.Where((ConstructedEntity item) => item.IsMinion && item.Health > 0).ToDictionary((ConstructedEntity item) => item.EntityId, (ConstructedEntity item) => item.Health, StringComparer.OrdinalIgnoreCase),
				FriendlyAttack = state.FriendlyBoard.Where((ConstructedEntity item) => item.IsMinion && item.Health > 0).ToDictionary((ConstructedEntity item) => item.EntityId, (ConstructedEntity item) => Math.Max(0, item.Attack), StringComparer.OrdinalIgnoreCase),
				FriendlyDivineShields = (from item in state.FriendlyBoard
					where item.IsMinion && item.Health > 0 && item.HasDivineShield
					select item.EntityId).ToHashSet(StringComparer.OrdinalIgnoreCase)
			};
		}

		public SearchNode Clone()
		{
			return new SearchNode
			{
				Mana = Mana,
				InitialMana = InitialMana,
				NonHeroPowerManaSpent = NonHeroPowerManaSpent,
				MaximumMana = MaximumMana,
				ManaWithoutCoin = ManaWithoutCoin,
				CoinPlayed = CoinPlayed,
				CoinEnabledFollowUp = CoinEnabledFollowUp,
				FriendlyBoardCount = FriendlyBoardCount,
				FriendlyMinionCount = FriendlyMinionCount,
				OpponentEffectiveHealth = OpponentEffectiveHealth,
				Score = Score,
				LethalBonusApplied = LethalBonusApplied,
				ScoreBreakdown = new Dictionary<string, double>(ScoreBreakdown, StringComparer.OrdinalIgnoreCase),
				HandEntities = new Dictionary<string, ConstructedEntity>(HandEntities, StringComparer.OrdinalIgnoreCase),
				HandEntityIds = new HashSet<string>(HandEntityIds, StringComparer.OrdinalIgnoreCase),
				UsedSources = new HashSet<string>(UsedSources, StringComparer.OrdinalIgnoreCase),
				EnemyHealth = new Dictionary<string, int>(EnemyHealth, StringComparer.OrdinalIgnoreCase),
				EnemyDivineShields = new HashSet<string>(EnemyDivineShields, StringComparer.OrdinalIgnoreCase),
				FriendlyHealth = new Dictionary<string, int>(FriendlyHealth, StringComparer.OrdinalIgnoreCase),
				FriendlyAttack = new Dictionary<string, int>(FriendlyAttack, StringComparer.OrdinalIgnoreCase),
				FriendlyDivineShields = new HashSet<string>(FriendlyDivineShields, StringComparer.OrdinalIgnoreCase),
				Sequence = Sequence.ToList()
			};
		}
	}

	internal const int FixedPlanningLevel = 10;

	private const int MaximumDepth = 10;

	private const int CandidateLineLimit = 10;

	private const int MaximumNodes = 400;

	private const double TimeBudgetMilliseconds = 6.0;

	private static readonly Regex StatBuffPattern = new Regex("[+＋](?<attack>\\d+)\\s*/\\s*[+＋](?<health>\\d+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

	private readonly IConstructedDeckPolicy? _policy;

	private readonly GeneralConstructedCardPolicy _generalPolicy;

	private readonly HearthstoneCardDatabase _cards;

	public ConstructedOfflineTurnSearch(IConstructedDeckPolicy? policy, GeneralConstructedCardPolicy generalPolicy, HearthstoneCardDatabase cards)
	{
		_policy = policy;
		_generalPolicy = generalPolicy;
		_cards = cards;
	}

	public ConstructedAction? Plan(ConstructedGameState state, int planningLevel)
	{
		if (state.Phase != ConstructedPhase.LocalTurn || planningLevel <= 1 || !state.Tags.TryGetValue("source", out string value) || !value.Equals("UnityBridge", StringComparison.OrdinalIgnoreCase))
		{
			return null;
		}
		IReadOnlyList<SearchCandidate> readOnlyList = BuildCandidates(state);
		if (readOnlyList.Count < 2)
		{
			return null;
		}
		Stopwatch stopwatch = Stopwatch.StartNew();
		SearchNode searchNode = SearchNode.Create(state);
		List<SearchNode> list = new List<SearchNode> { searchNode };
		Dictionary<string, SearchNode> dictionary = new Dictionary<string, SearchNode>(StringComparer.Ordinal);
		int num = 1;
		for (int i = 0; i < 10; i++)
		{
			if (list.Count <= 0)
			{
				break;
			}
			if (num >= 400)
			{
				break;
			}
			if (i != 0 && !(stopwatch.Elapsed.TotalMilliseconds < 6.0))
			{
				break;
			}
			List<SearchNode> list2 = new List<SearchNode>();
			foreach (SearchNode item in list)
			{
				foreach (SearchCandidate item2 in readOnlyList)
				{
					if (num >= 400 || (i > 0 && stopwatch.Elapsed.TotalMilliseconds >= 6.0))
					{
						break;
					}
					if ((i == 0 && !item2.Authoritative) || !TryApply(state, item, item2, out SearchNode child))
					{
						continue;
					}
					num++;
					list2.Add(child);
					string key = string.Join(">", child.Sequence.Select((SearchCandidate item) => $"{item.Action.Type}:{item.Action.SourceEntityId}:{item.Action.TargetEntityId}"));
					if (dictionary.TryGetValue(key, out var value2))
					{
						if (Evaluate(child) > Evaluate(value2))
						{
							dictionary[key] = child;
						}
						continue;
					}
					if (dictionary.Count < 10)
					{
						dictionary[key] = child;
						continue;
					}
					KeyValuePair<string, SearchNode> keyValuePair = dictionary.MinBy((KeyValuePair<string, SearchNode> pair) => Evaluate(pair.Value));
					if (Evaluate(child) > Evaluate(keyValuePair.Value))
					{
						dictionary.Remove(keyValuePair.Key);
						dictionary[key] = child;
					}
				}
			}
			list = list2.OrderByDescending(Evaluate).ThenByDescending((SearchNode node) => node.Sequence.Count).Take(10)
				.ToList();
		}
		SearchNode searchNode2 = dictionary.Values.Where((SearchNode node) => !node.CoinPlayed || node.CoinEnabledFollowUp).OrderByDescending(Evaluate).ThenByDescending((SearchNode node) => node.Sequence.Count)
			.FirstOrDefault();
		if (searchNode2 == null || Evaluate(searchNode2) <= Evaluate(searchNode) + 8.0)
		{
			return null;
		}
		SearchCandidate searchCandidate = searchNode2.Sequence[0];
		double value3 = Evaluate(searchNode2);
		string value4 = string.Join(" → ", from item in searchNode2.Sequence.Take(6)
			select Describe(item.Source, item.Target, item.Action.Type));
		Dictionary<string, string> parameters = new Dictionary<string, string>(searchCandidate.Action.Parameters, StringComparer.OrdinalIgnoreCase)
		{
			["planning.candidateLimit"] = 10.ToString(CultureInfo.InvariantCulture),
			["planning.candidateLines"] = dictionary.Count.ToString(CultureInfo.InvariantCulture),
			["planning.nodes"] = num.ToString(CultureInfo.InvariantCulture),
			["planning.elapsedMs"] = stopwatch.Elapsed.TotalMilliseconds.ToString("F3", CultureInfo.InvariantCulture)
		};
		return searchCandidate.Action with
		{
			Confidence = 0.96,
			Parameters = parameters,
			ScoreBreakdown = new Dictionary<string, double>(searchNode2.ScoreBreakdown, StringComparer.OrdinalIgnoreCase),
			Reason = $"{_policy?.DisplayName ?? "传统基础"}固定预算规划：{dictionary.Count}/{10}条候选打法，{num}节点/{stopwatch.Elapsed.TotalMilliseconds:F1}ms，最高分 {value3:F0}，路线 {value4}"
		};
	}

	private IReadOnlyList<SearchCandidate> BuildCandidates(ConstructedGameState state)
	{
		List<SearchCandidate> list = (from action in state.CurrentPlayableActions.Where((ConstructedAction action) =>
			{
				ConstructedActionType type = action.Type;
				return (uint)(type - 5) <= 6u;
			})
			select new SearchCandidate(action, FindEntity(state, action.SourceEntityId), FindEntity(state, action.TargetEntityId), Authoritative: true) into candidate
			where (object)candidate.Source != null
			select candidate).Where((SearchCandidate candidate) =>
		{
			ConstructedActionType type = candidate.Action.Type;
			if ((uint)(type - 10) <= 1u)
			{
				ConstructedEntity source = candidate.Source;
				if ((object)source != null && source.IsLocation)
				{
					return source.LocationCooldown <= 0;
				}
				return false;
			}
			return true;
		}).ToList();
		HashSet<string> representedPlaySources = (from candidate in list.Where((SearchCandidate candidate) =>
			{
				ConstructedActionType type = candidate.Action.Type;
				return (uint)(type - 5) <= 1u;
			})
			select candidate.Action.SourceEntityId ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
		foreach (ConstructedEntity item in state.Hand.Where((ConstructedEntity card) => !representedPlaySources.Contains(card.EntityId) && IsConservativeUntargetedCard(card)))
		{
			list.Add(new SearchCandidate(new ConstructedAction
			{
				Type = ConstructedActionType.PlayCard,
				SourceEntityId = item.EntityId,
				ExpectedCost = item.Cost,
				Parameters = new Dictionary<string, string>
				{
					["cost"] = item.Cost.ToString(CultureInfo.InvariantCulture),
					["search.syntheticFuture"] = "true"
				}
			}, item, null, Authoritative: false));
		}
		ConstructedEntity opponentHero = state.OpponentHero;
		if ((object)opponentHero != null)
		{
			HashSet<string> hashSet = (from candidate in list.Where((SearchCandidate candidate) =>
				{
					if (candidate.Action.Type == ConstructedActionType.Attack)
					{
						ConstructedEntity? target = candidate.Target;
						if ((object)target == null)
						{
							return false;
						}
						return target.Zone == ConstructedZone.EnemyHero;
					}
					return false;
				})
				select candidate.Action.SourceEntityId ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
			IEnumerable<ConstructedEntity> first = state.FriendlyBoard.Where((ConstructedEntity card) => card.IsMinion && card.CanAttack && card.Attack > 0);
			ConstructedEntity localHero = state.LocalHero;
			IEnumerable<ConstructedEntity> second;
			if ((object)localHero == null || !localHero.CanAttack)
			{
				IEnumerable<ConstructedEntity> enumerable = Array.Empty<ConstructedEntity>();
				second = enumerable;
			}
			else
			{
				IEnumerable<ConstructedEntity> enumerable = new _003C_003Ez__ReadOnlySingleElementList<ConstructedEntity>(localHero);
				second = enumerable;
			}
			foreach (ConstructedEntity item2 in first.Concat(second))
			{
				if (!hashSet.Contains(item2.EntityId))
				{
					list.Add(new SearchCandidate(new ConstructedAction
					{
						Type = ConstructedActionType.Attack,
						SourceEntityId = item2.EntityId,
						TargetEntityId = opponentHero.EntityId,
						Parameters = new Dictionary<string, string> { ["search.syntheticFuture"] = "true" }
					}, item2, opponentHero, Authoritative: false));
				}
			}
		}
		return (from @group in list.GroupBy((SearchCandidate candidate) => $"{candidate.Action.Type}|{candidate.Action.SourceEntityId}|{candidate.Action.TargetEntityId}", StringComparer.OrdinalIgnoreCase)
			select @group.OrderByDescending((SearchCandidate candidate) => candidate.Authoritative).First()).ToArray();
	}

	private bool IsConservativeUntargetedCard(ConstructedEntity card)
	{
		if (IsCoinCard(card))
		{
			return true;
		}
		if (!_cards.TryGetByCardId(card.CardId, out HearthstoneCardMetadata metadata))
		{
			if (!card.IsMinion && !card.IsWeapon)
			{
				return card.IsLocation;
			}
			return true;
		}
		string plainText = metadata.PlainText;
		return !plainText.Contains("选择一个", StringComparison.Ordinal) && !plainText.Contains("对一个", StringComparison.Ordinal) && !plainText.Contains("一个随从获得", StringComparison.Ordinal) && !plainText.Contains("Choose a", StringComparison.OrdinalIgnoreCase) && !plainText.Contains("target", StringComparison.OrdinalIgnoreCase);
	}

	private bool TryApply(ConstructedGameState original, SearchNode node, SearchCandidate candidate, out SearchNode child)
	{
		child = null;
		ConstructedEntity source = candidate.Source;
		if (string.IsNullOrWhiteSpace(source.EntityId) || node.UsedSources.Contains(source.EntityId) || (source.Zone == ConstructedZone.FriendlyBoard && source.IsMinion && (!node.FriendlyHealth.TryGetValue(source.EntityId, out var value) || value <= 0)))
		{
			return false;
		}
		SearchNode searchNode = node.Clone();
		bool flag;
		switch (candidate.Action.Type)
		{
		case ConstructedActionType.PlayCard:
		case ConstructedActionType.PlayCardWithTarget:
			flag = TryApplyCard(original, searchNode, candidate);
			break;
		case ConstructedActionType.Attack:
			flag = TryApplyAttack(original, searchNode, candidate);
			break;
		case ConstructedActionType.UseLocation:
		case ConstructedActionType.UseLocationWithTarget:
			flag = TryApplyLocation(original, searchNode, candidate);
			break;
		case ConstructedActionType.UseHeroPower:
		case ConstructedActionType.UseHeroPowerWithTarget:
			flag = TryApplyHeroPower(searchNode, candidate);
			break;
		default:
			flag = false;
			break;
		}
		if (!flag)
		{
			return false;
		}
		searchNode.UsedSources.Add(source.EntityId);
		searchNode.Sequence.Add(candidate);
		child = searchNode;
		return true;
	}

	private bool TryApplyCard(ConstructedGameState original, SearchNode node, SearchCandidate candidate)
	{
		ConstructedEntity source = candidate.Source;
		if (source.Zone != ConstructedZone.Hand || !node.HandEntityIds.Contains(source.EntityId) || ShouldDelayCard(original, source, node.FriendlyMinionCount))
		{
			return false;
		}
		int num = ResolveCost(candidate.Action, source.Cost);
		if (num > node.Mana)
		{
			return false;
		}
		int num2 = (((object)candidate.Target != null) ? (TargetedPlayPriority(original, source, candidate.Target) + GeneralTargetPriority(source, candidate.Target) + ((source.IsSpell && candidate.Target.Zone == ConstructedZone.EnemyBoard) ? (_policy?.SpellRemovalPriority(original, source, candidate.Target) ?? 0) : 0)) : 0);
		if (IsCard(source, "TLC_600"))
		{
			ConstructedEntity? target = candidate.Target;
			if ((object)target != null && target.Zone == ConstructedZone.EnemyBoard)
			{
				ConstructedEntity target2 = candidate.Target;
				int valueOrDefault = node.EnemyHealth.GetValueOrDefault(target2.EntityId, target2.Health);
				bool num3 = target2.Attack >= 3 && target2.Health >= 3;
				bool flag = valueOrDefault > 0 && valueOrDefault <= 5 && !node.EnemyDivineShields.Contains(target2.EntityId) && !target2.HasImmune;
				num2 = ((num3 & flag) ? Math.Max(num2, 9500 + Math.Max(0, target2.Attack) * 20) : (-10000));
			}
		}
		if (IsCard(source, "END_020"))
		{
			ConstructedEntity? target3 = candidate.Target;
			if ((object)target3 != null && target3.Zone == ConstructedZone.EnemyBoard && Math.Max(original.ManaTotal, original.ManaAvailable) <= 4)
			{
				ConstructedEntity target4 = candidate.Target;
				num2 = ((node.EnemyHealth.GetValueOrDefault(target4.EntityId, target4.Health) == 1 && !node.EnemyDivineShields.Contains(target4.EntityId) && !target4.HasImmune) ? Math.Max(num2, 6200 + Math.Max(0, target4.Attack) * 20) : Math.Min(num2, 700 + Math.Max(0, target4.Attack) * 4));
			}
		}
		if (num2 < 0)
		{
			return false;
		}
		Math.Max(0, 7 - node.FriendlyBoardCount);
		int num4 = ((source.IsMinion || source.IsLocation) ? 1 : 0);
		if (num4 > 0 && node.FriendlyBoardCount + num4 > 7)
		{
			return false;
		}
		bool flag2 = IsCoinCard(source);
		if (!flag2)
		{
			node.NonHeroPowerManaSpent += Math.Max(0, num);
			if (node.CoinPlayed && num > node.ManaWithoutCoin)
			{
				node.CoinEnabledFollowUp = true;
			}
			node.ManaWithoutCoin = Math.Max(0, node.ManaWithoutCoin - num);
		}
		node.Mana -= num;
		node.HandEntityIds.Remove(source.EntityId);
		node.FriendlyBoardCount += num4;
		if (source.IsMinion)
		{
			node.FriendlyMinionCount += num4;
		}
		int num5 = PlayPriority(original, source);
		int num6 = _policy?.ImmediatePlayPriority(original, source) ?? 0;
		int num7 = _policy?.SearchSequencePriority(original, node.Sequence.Select((SearchCandidate item) => item.Source).ToArray(), source, candidate.Target) ?? 0;
		node.AddScore("卡组卡牌", Math.Max(-500.0, (double)num5 / 10.0));
		node.AddScore("卡组即时", Math.Max(0.0, (double)num6 / 12.0));
		node.AddScore("策略组合", (double)num7 / 10.0);
		node.AddScore("卡牌基础", flag2 ? 0.0 : BaseCardScore(source, num));
		node.AddScore("目标", (double)num2 / 10.0);
		if (flag2)
		{
			node.Mana++;
			node.CoinPlayed = true;
		}
		if (source.IsSpell)
		{
			ApplySpell(original, node, source, candidate.Target);
			ApplyGenericFriendlyBuff(node, source, candidate.Target);
		}
		else if (IsCard(source, "TLC_600") && (object)candidate.Target != null)
		{
			ApplyDamage(node, candidate.Target, 5);
			node.AddScore("组合技", 70.0);
		}
		return true;
	}

	private void ApplySpell(ConstructedGameState original, SearchNode node, ConstructedEntity spell, ConstructedEntity? target)
	{
		if ((object)target != null)
		{
			int num = (IsCard(spell, "FIR_939") ? 2 : (IsCard(spell, "END_020") ? 1 : ReadKnownDamage(spell)));
			if (num > 0)
			{
				ApplyDamage(node, target, num);
			}
		}
	}

	private bool TryApplyAttack(ConstructedGameState original, SearchNode node, SearchCandidate candidate)
	{
		ConstructedEntity source = candidate.Source;
		ConstructedEntity target = candidate.Target;
		if ((object)target == null || !IsTargetAlive(node, target))
		{
			return false;
		}
		ConstructedEntity[] previousSources = node.Sequence.Select((SearchCandidate item) => item.Source).ToArray();
		IConstructedDeckPolicy? policy = _policy;
		if (policy != null && policy.ShouldDelayAttackForCard(original, previousSources, source))
		{
			return false;
		}
		if (target.Zone == ConstructedZone.EnemyHero)
		{
			IConstructedDeckPolicy? policy2 = _policy;
			if (policy2 != null && policy2.ShouldHoldFaceAttack(original, source))
			{
				return false;
			}
		}
		if (target.Zone == ConstructedZone.EnemyHero && original.EnemyBoard.Any((ConstructedEntity enemy) => enemy.HasTaunt && node.EnemyHealth.GetValueOrDefault(enemy.EntityId) > 0))
		{
			return false;
		}
		int num = ((source.Zone == ConstructedZone.FriendlyBoard) ? Math.Max(0, node.FriendlyAttack.GetValueOrDefault(source.EntityId, source.Attack)) : Math.Max(0, source.Attack));
		if (source.Zone == ConstructedZone.FriendlyHero)
		{
			num = Math.Max(num, Math.Max(original.FriendlyWeapon?.Attack ?? 0, original.FriendlyWeapon?.BaseAttack ?? 0));
		}
		if (num <= 0)
		{
			return false;
		}
		node.AddScore("策略组合", (double)(_policy?.SearchAttackPriority(original, previousSources, source, target) ?? 0) / 10.0);
		int num2 = ((target.Zone == ConstructedZone.EnemyBoard) ? node.EnemyHealth.GetValueOrDefault(target.EntityId) : 0);
		ApplyDamage(node, target, num);
		if (target.Zone == ConstructedZone.EnemyBoard)
		{
			ApplyFriendlyDamage(node, source, Math.Max(0, target.Attack));
			bool flag = source.Zone == ConstructedZone.FriendlyHero || node.FriendlyHealth.GetValueOrDefault(source.EntityId) > 0;
			bool flag2 = num2 > 0 && node.EnemyHealth.GetValueOrDefault(target.EntityId) <= 0;
			if (flag2 & flag)
			{
				node.AddScore("白吃", 75 + Math.Max(0, target.Attack) * 6);
			}
			else if (flag2)
			{
				bool flag3 = source.Attack < target.Attack || source.Health < target.Health || source.Attack + source.Health < target.Attack + target.Health;
				node.AddScore("优势交换", flag3 ? 70 : (-Math.Max(0, source.Attack + source.Health) * 2));
			}
			else
			{
				node.AddScore("交换", flag ? 12 : (-Math.Max(0, source.Attack + source.Health) * 4));
			}
			IConstructedDeckPolicy? policy3 = _policy;
			if (policy3 != null && policy3.ShouldPrioritizeWeaponRemoval(original, source))
			{
				node.AddScore("卡组攻击", 70.0);
			}
		}
		else
		{
			bool flag4 = original.OpponentHealth + original.OpponentArmor < 15;
			node.AddScore("英雄伤害", num * (flag4 ? 14 : 5));
		}
		return true;
	}

	private bool TryApplyLocation(ConstructedGameState original, SearchNode node, SearchCandidate candidate)
	{
		ConstructedEntity source = candidate.Source;
		int num = LocationPriority(original, source, candidate.Target);
		if (num <= 0)
		{
			return false;
		}
		node.AddScore("地标", (double)num / 4.0);
		return true;
	}

	private static bool TryApplyHeroPower(SearchNode node, SearchCandidate candidate)
	{
		int num = ResolveCost(candidate.Action, (candidate.Source.Cost > 0) ? candidate.Source.Cost : 2);
		if (num > node.Mana)
		{
			return false;
		}
		bool flag = node.HandEntityIds.Any((string id) => node.HandEntities.TryGetValue(id, out ConstructedEntity value) && value.Cost <= node.Mana);
		node.Mana -= num;
		node.ManaWithoutCoin = Math.Max(0, node.ManaWithoutCoin - num);
		node.AddScore("英雄技能", (num == 0) ? 32 : (flag ? (-28) : 8));
		return true;
	}

	private void ApplyDamage(SearchNode node, ConstructedEntity target, int damage)
	{
		if (damage <= 0)
		{
			return;
		}
		if (target.Zone == ConstructedZone.EnemyHero)
		{
			int num = Math.Min(damage, Math.Max(0, node.OpponentEffectiveHealth));
			node.OpponentEffectiveHealth -= num;
			node.AddScore("英雄伤害", num * 8);
			if (node.OpponentEffectiveHealth <= 0)
			{
				node.AddLethalBonus(10000.0);
			}
		}
		else
		{
			if (target.Zone != ConstructedZone.EnemyBoard || !node.EnemyHealth.TryGetValue(target.EntityId, out var value) || value <= 0)
			{
				return;
			}
			if (node.EnemyDivineShields.Remove(target.EntityId))
			{
				node.AddScore("解场", 18.0);
				return;
			}
			int num2 = Math.Min(damage, value);
			int num3 = value - num2;
			node.EnemyHealth[target.EntityId] = num3;
			node.AddScore("解场", num2 * 9);
			if (num3 <= 0)
			{
				node.AddScore("解场", 95 + Math.Max(0, target.Attack) * 16 + Math.Max(0, target.Health) * 4 + (target.HasTaunt ? 45 : 0));
			}
			else
			{
				node.AddScore("伤害溢出", -Math.Max(0, damage - num2) * 2);
			}
		}
	}

	private void ApplyFriendlyDamage(SearchNode node, ConstructedEntity target, int damage)
	{
		if (damage > 0 && target.Zone != ConstructedZone.FriendlyHero && node.FriendlyHealth.TryGetValue(target.EntityId, out var value) && value > 0 && !node.FriendlyDivineShields.Remove(target.EntityId))
		{
			int num = value - Math.Min(damage, value);
			node.FriendlyHealth[target.EntityId] = num;
			if (num <= 0)
			{
				node.FriendlyBoardCount = Math.Max(0, node.FriendlyBoardCount - 1);
				node.FriendlyMinionCount = Math.Max(0, node.FriendlyMinionCount - 1);
				node.AddScore("我方损失", -Math.Max(8, target.Attack * 7 + target.Health * 3));
			}
		}
	}

	private void ApplyGenericFriendlyBuff(SearchNode node, ConstructedEntity source, ConstructedEntity? target)
	{
		if ((object)target != null && target.Zone == ConstructedZone.FriendlyBoard && _cards.TryGetByCardId(source.CardId, out HearthstoneCardMetadata metadata))
		{
			Match match = StatBuffPattern.Match(metadata.PlainText);
			if (match.Success && int.TryParse(match.Groups["attack"].Value, out var result) && int.TryParse(match.Groups["health"].Value, out var result2))
			{
				node.FriendlyAttack[target.EntityId] = node.FriendlyAttack.GetValueOrDefault(target.EntityId, target.Attack) + result;
				node.FriendlyHealth[target.EntityId] = node.FriendlyHealth.GetValueOrDefault(target.EntityId, target.Health) + result2;
				node.AddScore("组合技", result * (target.CanAttack ? 16 : 9) + result2 * 7);
			}
		}
	}

	private double BaseCardScore(ConstructedEntity card, int cost)
	{
		int num = Math.Max(5, Math.Max(0, cost) * 3) + Math.Max(0, card.Attack) * 7 + Math.Max(0, card.Health) * 4;
		if (!_cards.TryGetByCardId(card.CardId, out HearthstoneCardMetadata metadata))
		{
			return num;
		}
		string plainText = metadata.PlainText;
		if (plainText.Contains("抽", StringComparison.Ordinal) || plainText.Contains("Draw", StringComparison.OrdinalIgnoreCase))
		{
			num += 24;
		}
		if (plainText.Contains("发现", StringComparison.Ordinal) || plainText.Contains("Discover", StringComparison.OrdinalIgnoreCase))
		{
			num += 20;
		}
		if (plainText.Contains("召唤", StringComparison.Ordinal) || plainText.Contains("Summon", StringComparison.OrdinalIgnoreCase))
		{
			num += 18;
		}
		if (plainText.Contains("法力值消耗减少", StringComparison.Ordinal) || plainText.Contains("cost less", StringComparison.OrdinalIgnoreCase))
		{
			num += 22;
		}
		return num;
	}

	private int GeneralTargetPriority(ConstructedEntity source, ConstructedEntity target)
	{
		if (!_cards.TryGetByCardId(source.CardId, out HearthstoneCardMetadata metadata))
		{
			return 0;
		}
		string plainText = metadata.PlainText;
		ConstructedZone zone = target.Zone;
		bool flag = ((zone == ConstructedZone.FriendlyBoard || zone == ConstructedZone.FriendlyHero) ? true : false);
		bool flag2 = flag;
		zone = target.Zone;
		flag = ((zone == ConstructedZone.EnemyBoard || zone == ConstructedZone.EnemyHero) ? true : false);
		bool flag3 = flag;
		if (plainText.Contains("造成", StringComparison.Ordinal) || plainText.Contains("Deal", StringComparison.OrdinalIgnoreCase))
		{
			if (!flag3)
			{
				if (!flag2)
				{
					return 0;
				}
				return -1200;
			}
			return 500 + Math.Max(0, target.Attack) * 20;
		}
		if (plainText.Contains("获得+", StringComparison.Ordinal) || plainText.Contains("Give", StringComparison.OrdinalIgnoreCase))
		{
			if (!flag2)
			{
				if (!flag3)
				{
					return 0;
				}
				return -1500;
			}
			return 450 + (target.CanAttack ? 250 : 0);
		}
		if (plainText.Contains("恢复", StringComparison.Ordinal) || plainText.Contains("Restore", StringComparison.OrdinalIgnoreCase))
		{
			if (!flag2 || target.Damage <= 0)
			{
				return -300;
			}
			return 450 + target.Damage * 20;
		}
		if (plainText.Contains("沉默", StringComparison.Ordinal) || plainText.Contains("Silence", StringComparison.OrdinalIgnoreCase) || plainText.Contains("消灭", StringComparison.Ordinal) || plainText.Contains("Destroy", StringComparison.OrdinalIgnoreCase))
		{
			if (!flag3)
			{
				return -1500;
			}
			return 550 + Math.Max(0, target.Attack) * 20;
		}
		return 0;
	}

	private bool ShouldDelayCard(ConstructedGameState state, ConstructedEntity card, int projectedFriendlyMinionCount)
	{
		if (!_generalPolicy.ShouldDelayCard(state, card))
		{
			return _policy?.ShouldDelayCardInSearch(state, card, projectedFriendlyMinionCount) ?? false;
		}
		return true;
	}

	private int PlayPriority(ConstructedGameState state, ConstructedEntity card)
	{
		return _generalPolicy.PlayPriority(state, card) + (_policy?.PlayPriority(state, card) ?? 0);
	}

	private int TargetedPlayPriority(ConstructedGameState state, ConstructedEntity source, ConstructedEntity target)
	{
		return _policy?.TargetedPlayPriority(state, source, target) ?? 0;
	}

	private int LocationPriority(ConstructedGameState state, ConstructedEntity location, ConstructedEntity? target)
	{
		return _generalPolicy.LocationPriority(location) + (_policy?.LocationPriority(state, location, target) ?? 0);
	}

	private bool IsCoinCard(ConstructedEntity card)
	{
		if (IsCard(card, "GAME_005"))
		{
			return true;
		}
		if (_cards.TryGetByCardId(card.CardId, out HearthstoneCardMetadata metadata))
		{
			string text = $"{metadata.Name} {metadata.PlainText} {metadata.Id}";
			if (!text.Contains("幸运币", StringComparison.OrdinalIgnoreCase))
			{
				return text.Contains("The Coin", StringComparison.OrdinalIgnoreCase);
			}
			return true;
		}
		string text2 = $"{card.Name} {card.RulesText} {card.CardId}";
		if (!text2.Contains("幸运币", StringComparison.OrdinalIgnoreCase))
		{
			return text2.Contains("The Coin", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private static double Evaluate(SearchNode node)
	{
		return node.Score + ManaEfficiencyBonus(node.InitialMana, node.NonHeroPowerManaSpent);
	}

	private static double ManaEfficiencyBonus(int initialMana, int nonHeroPowerManaSpent)
	{
		int num = Math.Max(0, initialMana);
		int num2 = Math.Max(0, nonHeroPowerManaSpent);
		double num3 = (double)Math.Min(num, num2) * 1.5;
		double num4 = ((num > 0 && num2 >= num) ? 4.0 : 0.0);
		return num3 + num4;
	}

	private static bool IsTargetAlive(SearchNode node, ConstructedEntity target)
	{
		switch (target.Zone)
		{
		case ConstructedZone.EnemyBoard:
		{
			int value;
			return node.EnemyHealth.TryGetValue(target.EntityId, out value) && value > 0;
		}
		case ConstructedZone.EnemyHero:
			return node.OpponentEffectiveHealth > 0;
		case ConstructedZone.FriendlyBoard:
		case ConstructedZone.FriendlyHero:
			return true;
		default:
			return false;
		}
	}

	private static int ResolveCost(ConstructedAction action, int fallback)
	{
		int? expectedCost = action.ExpectedCost;
		if (expectedCost.HasValue && expectedCost.GetValueOrDefault() >= 0)
		{
			return action.ExpectedCost.Value;
		}
		if (!action.Parameters.TryGetValue("cost", out string value) || !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) || result < 0)
		{
			return Math.Max(0, fallback);
		}
		return result;
	}

	private static int ReadKnownDamage(ConstructedEntity card)
	{
		if (card.Tags.TryGetValue("damage", out string value) && int.TryParse(value, out var result) && result > 0)
		{
			return result;
		}
		string text = card.RulesText + " " + card.Tags.GetValueOrDefault("unity.cardText", "");
		for (int num = 10; num >= 1; num--)
		{
			if (text.Contains($"{num}点伤害", StringComparison.OrdinalIgnoreCase) || text.Contains($"Deal {num}", StringComparison.OrdinalIgnoreCase))
			{
				return num;
			}
		}
		return 0;
	}

	private static bool IsCard(ConstructedEntity card, string cardId)
	{
		return card.CardId.Equals(cardId, StringComparison.OrdinalIgnoreCase);
	}

	private static ConstructedEntity? FindEntity(ConstructedGameState state, string? entityId)
	{
		if (string.IsNullOrWhiteSpace(entityId))
		{
			return null;
		}
		object obj = state.Hand.FirstOrDefault((ConstructedEntity item) => Matches(item, entityId));
		if (obj == null)
		{
			obj = state.FriendlyBoard.FirstOrDefault((ConstructedEntity item) => Matches(item, entityId));
			if (obj == null)
			{
				obj = state.EnemyBoard.FirstOrDefault((ConstructedEntity item) => Matches(item, entityId));
				if (obj == null)
				{
					obj = (Matches(state.LocalHero, entityId) ? state.LocalHero : null);
					if (obj == null)
					{
						obj = (Matches(state.OpponentHero, entityId) ? state.OpponentHero : null);
						if (obj == null)
						{
							if (!Matches(state.LocalHeroPower, entityId))
							{
								return null;
							}
							obj = state.LocalHeroPower;
						}
					}
				}
			}
		}
		return (ConstructedEntity?)obj;
	}

	private static bool Matches(ConstructedEntity? entity, string entityId)
	{
		return entity?.EntityId.Equals(entityId, StringComparison.OrdinalIgnoreCase) ?? false;
	}

	private string Describe(ConstructedEntity? source, ConstructedEntity? target, ConstructedActionType type)
	{
		string text = ResolveName(source, type.ToString());
		if ((object)target == null)
		{
			return text;
		}
		string text2 = ResolveName(target, target.CardId);
		return text + "→" + text2;
	}

	private string ResolveName(ConstructedEntity? entity, string fallback)
	{
		if ((object)entity != null && _cards.TryGetByCardId(entity.CardId, out HearthstoneCardMetadata metadata) && !string.IsNullOrWhiteSpace(metadata.Name))
		{
			return metadata.Name;
		}
		if (!string.IsNullOrWhiteSpace(entity?.Name))
		{
			return entity.Name;
		}
		return fallback;
	}
}
