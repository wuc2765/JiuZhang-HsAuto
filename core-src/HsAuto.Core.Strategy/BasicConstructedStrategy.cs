using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Cards;
using HsAuto.Core.Configuration;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public sealed class BasicConstructedStrategy : IConstructedStrategy
{
	private sealed record EfficientCombinationRemoval(ConstructedEntity Target, IReadOnlyList<ConstructedEntity> Attackers, int Mask, int TargetPriority, int TotalAttack, int WastedDamage, int AttackerCount, int HeroCount, int TradeCost);

	private enum HeroPowerKind
	{
		Unknown,
		Direct,
		PreferEnemyTarget,
		PreferFriendlyTarget,
		Summon
	}

	private sealed record TurnPlan(bool EarlyBoardControl, bool VeryEarlyTempo, bool OwnLowHealth, bool EnemyLowHealth, bool PreferRemoval, bool PreferFace);

	private sealed record OpponentAttackThreat(string EntityId, int Attack);

	private sealed record TauntClearPlan(int FirstAttackerIndex, int FirstTauntIndex);

	public const string StrategyName = "BuiltInConstructedBasic";

	internal const int BuiltInPlanningLevel = 1;

	internal const int BuiltInLocalPhaseStabilityMs = 700;

	internal const int BuiltInLocalZoneStabilityMs = 900;

	internal const int BuiltInLocalActionStabilityMs = 900;

	internal const int LocalPhaseStabilityMs = 240;

	internal const int LocalZoneStabilityMs = 300;

	internal const int LocalActionStabilityMs = 240;

	private static readonly TimeSpan PredictedTargetDeathCooldown = TimeSpan.FromSeconds(8.0);

	private static readonly TimeSpan PendingInputRecoveryDelay = TimeSpan.FromSeconds(3.0);

	private static readonly TimeSpan PendingInputRecoveryCooldown = TimeSpan.FromSeconds(2.0);

	private const int FaceOnlyAttackThreshold = 6;

	private readonly HearthstoneCardDatabase _cardDatabase;

	private readonly GeneralConstructedCardPolicy _generalCardPolicy;

	private readonly IConstructedDeckPolicy? _deckPolicy;

	private readonly ConstructedOfflineTurnSearch _offlineTurnSearch;

	private readonly object _predictedDeadTargetsLock = new object();

	private readonly Dictionary<string, DateTimeOffset> _predictedDeadTargets = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);

	private readonly HashSet<string> _seenFriendlyBoardThisTurn = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

	private readonly HashSet<string> _rushSummonedThisTurn = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

	private string _pendingInputWaitKey = "";

	private string _rushTrackingTurnKey = "";

	private DateTimeOffset _pendingInputWaitSince = DateTimeOffset.MinValue;

	private DateTimeOffset _lastPendingInputRecoveryAt = DateTimeOffset.MinValue;

	private bool _enforceBuiltInBoardCapacityGuard;

	public string Name => "BuiltInConstructedBasic";

	private bool TryBuildChooseOneAction(ConstructedGameState state, int availableMana, out ConstructedAction action)
	{
		foreach (ConstructedEntity card in from constructedEntity in state.Hand.Where(IsPlayable)
			where constructedEntity.Cost <= availableMana && CanPlayCardWithBoardSpace(state, constructedEntity)
			where !_generalCardPolicy.ShouldDelayCard(state, constructedEntity)
			orderby constructedEntity.Cost descending
			select constructedEntity)
		{
			if (state.CurrentPlayableActions.Any((ConstructedAction option) => option.Type == ConstructedActionType.InternalOption && option.SourceEntityId == card.EntityId && option.Parameters.Keys.Any((string key) => key.StartsWith("unity.subOption.", StringComparison.OrdinalIgnoreCase))))
			{
				action = BindChooseOneAction(state, new ConstructedAction
				{
					Type = ConstructedActionType.PlayCard,
					SourceEntityId = card.EntityId,
					TargetEntityId = SelectTargetedMinionPlayTarget(state, card)?.EntityId,
					Confidence = 0.68,
					Reason = "按当前策略打出 " + DisplayName(card)
				});
				if (action.Type == ConstructedActionType.InternalOption)
				{
					return true;
				}
			}
		}
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		return false;
	}

	private ConstructedAction BindChooseOneAction(ConstructedGameState state, ConstructedAction action)
	{
		ConstructedActionType type = action.Type;
		if ((uint)(type - 5) > 1u)
		{
			return action;
		}
		ConstructedEntity source = state.Hand.FirstOrDefault((ConstructedEntity card) => card.EntityId == action.SourceEntityId);
		if ((object)source == null)
		{
			return action;
		}
		ConstructedAction[] array = state.CurrentPlayableActions.Where((ConstructedAction candidate) => candidate.Type == ConstructedActionType.InternalOption && candidate.SourceEntityId == source.EntityId && candidate.OptionIndex.HasValue && (!action.OptionIndex.HasValue || candidate.OptionIndex == action.OptionIndex)).DistinctBy((ConstructedAction candidate) => candidate.OptionIndex).ToArray();
		bool flag = false;
		ConstructedAction constructedAction = null;
		int num = int.MinValue;
		ConstructedAction[] array2 = array;
		foreach (ConstructedAction option in array2)
		{
			ConstructedPredictorOption constructedPredictorOption = state.PredictorOptions.FirstOrDefault((ConstructedPredictorOption candidate) => candidate.Id == option.OptionIndex && candidate.EntityId.ToString(CultureInfo.InvariantCulture) == source.EntityId);
			foreach (KeyValuePair<string, string> item in option.Parameters.Where((KeyValuePair<string, string> pair) => pair.Key.StartsWith("unity.subOption.", StringComparison.OrdinalIgnoreCase) && pair.Key.EndsWith(".cardId", StringComparison.OrdinalIgnoreCase)))
			{
				flag = true;
				string text = item.Key.Split('.')[2];
				if (string.IsNullOrWhiteSpace(item.Value) || !int.TryParse(text, out var index))
				{
					continue;
				}
				ConstructedPredictorSubOption constructedPredictorSubOption = constructedPredictorOption?.SubOptions.FirstOrDefault((ConstructedPredictorSubOption candidate) => candidate.Id == index);
				if ((object)constructedPredictorSubOption != null && !constructedPredictorSubOption.Error.Equals("NONE", StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}
				string prefix = "unity.subOption." + text + ".target.";
				HashSet<string> hashSet = (from pair in option.Parameters
					where pair.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
					select pair.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
				string text2 = ((hashSet.Count == 0) ? null : action.TargetEntityId);
				if (hashSet.Count <= 0 || (text2 != null && hashSet.Contains(text2)))
				{
					int num3 = ScoreChooseOneBranch(state, item.Value);
					if (num3 > num)
					{
						Dictionary<string, string> parameters = new Dictionary<string, string>(option.Parameters, StringComparer.OrdinalIgnoreCase)
						{
							["unity.selectedSubOptionIndex"] = text,
							["netease.subOptionCardId"] = item.Value
						};
						constructedAction = option with
						{
							TargetEntityId = text2,
							ExpectedCost = source.Cost,
							Confidence = action.Confidence,
							Parameters = parameters,
							Reason = action.Reason + "；直接提交抉择分支 " + item.Value
						};
						num = num3;
					}
				}
			}
		}
		if ((object)constructedAction != null)
		{
			return constructedAction;
		}
		bool flag2 = source.Mechanics.Contains("CHOOSE_ONE", StringComparer.OrdinalIgnoreCase) || (_cardDatabase.TryGetByCardId(source.CardId, out HearthstoneCardMetadata metadata) && metadata.HasMechanic("CHOOSE_ONE"));
		bool flag3 = state.CurrentPlayableActions.Any((ConstructedAction candidate) =>
		{
			bool flag4 = candidate.SourceEntityId == source.EntityId;
			if (flag4)
			{
				ConstructedActionType type2 = candidate.Type;
				bool flag5 = (uint)(type2 - 5) <= 1u;
				flag4 = flag5;
			}
			return flag4 && (!action.OptionIndex.HasValue || candidate.OptionIndex == action.OptionIndex) && IsInternalPlayableAction(candidate) && candidate.Parameters.GetValueOrDefault("unity.subOptionCount") == "0";
		});
		if (!flag && (!flag2 || flag3))
		{
			return action;
		}
		return new ConstructedAction
		{
			Type = ConstructedActionType.Wait,
			Reason = "等待抉择牌的合法原生子选项"
		};
	}

	private int ScoreChooseOneBranch(ConstructedGameState state, string cardId)
	{
		if (!_cardDatabase.TryGetByCardId(cardId, out HearthstoneCardMetadata metadata))
		{
			return 0;
		}
		int num = ScoreChoiceOption(state, new ConstructedEntity
		{
			CardId = metadata.Id,
			Cost = metadata.Cost,
			Attack = metadata.Attack,
			Health = metadata.Health,
			RulesText = metadata.PlainText,
			IsSpell = (metadata.Type == "SPELL"),
			IsMinion = (metadata.Type == "MINION"),
			Mechanics = metadata.Mechanics
		});
		int num2 = Enumerable.Count(state.FriendlyBoard, (ConstructedEntity card) => card.IsMinion);
		if (ContainsAnyText(metadata.PlainText, "召唤", "Summon"))
		{
			num += ((num2 < 7) ? 10 : (-100));
		}
		if (ContainsAnyText(metadata.PlainText, "所有随从", "all minions", "your minions") && ContainsAnyText(metadata.PlainText, "+"))
		{
			num += ((num2 == 0) ? (-100) : (num2 * 8));
		}
		return num;
	}

	public BasicConstructedStrategy(HearthstoneCardDatabase? cardDatabase = null)
		: this(cardDatabase ?? HearthstoneCardDatabase.Default, null)
	{
	}

	internal BasicConstructedStrategy(HearthstoneCardDatabase cardDatabase, IConstructedDeckPolicy? deckPolicy)
	{
		_cardDatabase = cardDatabase;
		_generalCardPolicy = new GeneralConstructedCardPolicy(cardDatabase);
		_deckPolicy = deckPolicy;
		_offlineTurnSearch = new ConstructedOfflineTurnSearch(deckPolicy, _generalCardPolicy, cardDatabase);
	}

	public Task<IReadOnlyList<ConstructedAction>> DecideAsync(ConstructedGameState state, ConstructedSettings settings, CancellationToken cancellationToken)
	{
		if (state.Phase != ConstructedPhase.LocalTurn)
		{
			ResetPendingInputWait();
		}
		IReadOnlyList<ConstructedAction> result;
		switch (state.Phase)
		{
		case ConstructedPhase.Mulligan:
			result = DecideMulligan(state);
			break;
		case ConstructedPhase.Discover:
		case ConstructedPhase.Choice:
			result = DecideChoice(state);
			break;
		case ConstructedPhase.LocalTurn:
			result = DecideLocalTurn(state, settings);
			break;
		case ConstructedPhase.OpponentTurn:
			result = DecideOpponentTurn(state);
			break;
		case ConstructedPhase.GameOver:
			result = new ConstructedAction[1]
			{
				new ConstructedAction
				{
					Type = ConstructedActionType.NoOp,
					Reason = "传统对战已结束"
				}
			};
			break;
		case ConstructedPhase.Queue:
			result = new ConstructedAction[1]
			{
				new ConstructedAction
				{
					Type = ConstructedActionType.Wait,
					Reason = "正在匹配传统对战"
				}
			};
			break;
		default:
			result = new ConstructedAction[1]
			{
				new ConstructedAction
				{
					Type = ConstructedActionType.Wait,
					Reason = "当前阶段为" + PhaseLabel(state.Phase) + "，等待可操作阶段"
				}
			};
			break;
		}
		return Task.FromResult(result);
	}

	private IReadOnlyList<ConstructedAction> DecideMulligan(ConstructedGameState state)
	{
		if (!IsMulliganReady(state))
		{
			return new ConstructedAction[1]
			{
				new ConstructedAction
				{
					Type = ConstructedActionType.Wait,
					Confidence = 0.82,
					Reason = "等待真正进入起手换牌且手牌/按钮稳定"
				}
			};
		}
		List<ConstructedAction> list = new List<ConstructedAction>();
		Dictionary<string, int> dictionary = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
		foreach (ConstructedEntity item in from card in state.Hand
			orderby card.Cost, card.Name
			select card)
		{
			string key = (string.IsNullOrWhiteSpace(item.CardId) ? item.EntityId : item.CardId);
			dictionary.TryGetValue(key, out var value);
			bool? flag = _deckPolicy?.MulliganOverride(state, item, value);
			bool? flag2 = flag ?? _generalCardPolicy.MulliganOverride(state, item, value);
			bool flag3 = flag2 ?? ShouldKeepMulliganCard(item);
			if (flag3)
			{
				dictionary[key] = value + 1;
			}
			string value2 = _generalCardPolicy.MappedName(item);
			list.Add(new ConstructedAction
			{
				Type = (flag3 ? ConstructedActionType.MulliganKeep : ConstructedActionType.MulliganReplace),
				SourceEntityId = item.EntityId,
				Confidence = (flag3 ? 0.74 : 0.78),
				Parameters = BuildEntityParameters(item),
				Reason = (flag.HasValue ? $"{_deckPolicy.DisplayName}留牌规则（CardId→hdt：{value2}）：{(flag3 ? "保留" : "换掉")} {DisplayName(item)}" : (flag2.HasValue ? $"通用留牌规则（CardId→hdt：{value2}）：{(flag3 ? "保留" : "换掉")} {DisplayName(item)}" : (flag3 ? ("起手保留低费节奏牌 " + DisplayName(item)) : ("起手换掉高费或节奏较慢的 " + DisplayName(item)))))
			});
		}
		list.Add(new ConstructedAction
		{
			Type = ConstructedActionType.ConfirmMulligan,
			Confidence = 0.9,
			Reason = "起手换牌选择完成，确认换牌"
		});
		return list;
	}

	private IReadOnlyList<ConstructedAction> DecideChoice(ConstructedGameState state)
	{
		var source = (from item in ((state.DiscoverOptions.Count > 0) ? state.DiscoverOptions : state.ChoiceOptions).Select((ConstructedEntity entity, int index) => new
			{
				Entity = entity,
				Index = index,
				Score = ScoreChoiceOption(state, entity) + _generalCardPolicy.ChoiceAdjustment(state, entity) + (_deckPolicy?.ChoiceAdjustment(state, entity) ?? 0)
			})
			orderby item.Score descending, item.Index
			select item).ToArray();
		var anon = source.FirstOrDefault();
		if (anon != null)
		{
			string text = string.Join("；", source.Select(item => $"{DisplayName(item.Entity)}={item.Score}"));
			Dictionary<string, string> parameters = new Dictionary<string, string>(BuildEntityParameters(anon.Entity), StringComparer.OrdinalIgnoreCase)
			{
				["choice.score"] = anon.Score.ToString(CultureInfo.InvariantCulture),
				["choice.candidates"] = text
			};
			return new ConstructedAction[1]
			{
				new ConstructedAction
				{
					Type = ConstructedActionType.ChooseOption,
					SourceEntityId = anon.Entity.EntityId,
					OptionIndex = anon.Index,
					Confidence = 0.76,
					Parameters = parameters,
					Reason = "按当前血量、场面、费用曲线及卡牌联动选择 " + DisplayName(anon.Entity) + "；候选评分：" + text
				}
			};
		}
		return new ConstructedAction[1]
		{
			new ConstructedAction
			{
				Type = ConstructedActionType.Wait,
				Reason = "检测到选择阶段，但暂未读到可选择项"
			}
		};
	}

	private IReadOnlyList<ConstructedAction> DecideOpponentTurn(ConstructedGameState state)
	{
		return new ConstructedAction[1]
		{
			new ConstructedAction
			{
				Type = ConstructedActionType.Wait,
				Confidence = 0.74,
				Reason = "当前是对手回合，按规则不在对手回合投降，等待我方可操作阶段"
			}
		};
	}

	private IReadOnlyList<ConstructedAction> DecideLocalTurn(ConstructedGameState state, ConstructedSettings settings)
	{
		List<ConstructedAction> list = new List<ConstructedAction>();
		int num = Math.Max(0, state.ManaAvailable);
		_enforceBuiltInBoardCapacityGuard = UsesLegacyBuiltInBasicProfile(settings);
		UpdateRushSummonedThisTurn(state);
		if (!IsLocalTurnReady(state, settings))
		{
			list.Add(new ConstructedAction
			{
				Type = ConstructedActionType.Wait,
				Confidence = 0.84,
				Reason = "等待我方回合发牌/动画和可操作列表稳定"
			});
			return list;
		}
		if (TryBuildForcedImmediateLocationAction(state, out ConstructedAction action))
		{
			return CompleteLocalTurnDecision(state, action);
		}
		if (TryBuildLethalAction(state, num, out ConstructedAction action2))
		{
			return CompleteLocalTurnDecision(state, action2);
		}
		if (TryBuildDeckImmediatePlayAction(state, num, out ConstructedAction action3, 12000))
		{
			return CompleteLocalTurnDecision(state, action3);
		}
		if (TryBuildLocationAction(state, out ConstructedAction action4, deckPriorityOnly: false, beforeFreshRushOnly: true))
		{
			return CompleteLocalTurnDecision(state, action4);
		}
		if (TryBuildFreshRushAttackAction(state, out ConstructedAction action5))
		{
			return CompleteLocalTurnDecision(state, action5);
		}
		if (TryBuildDeckImmediatePlayAction(state, num, out ConstructedAction action6, 12000))
		{
			return CompleteLocalTurnDecision(state, action6);
		}
		if (TryBuildDeckPrioritySpellRemovalAction(state, num, out ConstructedAction action7, 11000))
		{
			return CompleteLocalTurnDecision(state, action7);
		}
		if (TryBuildDeckImmediatePlayAction(state, num, out ConstructedAction action8, 10000))
		{
			return CompleteLocalTurnDecision(state, action8);
		}
		if (TryBuildDeckPrioritySpellRemovalAction(state, num, out ConstructedAction action9, 5000))
		{
			return CompleteLocalTurnDecision(state, action9);
		}
		if (TryBuildDeckPriorityWeaponRemovalAction(state, out ConstructedAction action10))
		{
			return CompleteLocalTurnDecision(state, action10);
		}
		if (TryBuildDeckWeaponMinionCombinationRemovalAction(state, out ConstructedAction action11))
		{
			return CompleteLocalTurnDecision(state, action11);
		}
		if (TryBuildDeckRequiredPreCombatAttackAction(state, out ConstructedAction action12))
		{
			return CompleteLocalTurnDecision(state, action12);
		}
		if (TryBuildDeckEfficientCombinationRemovalAction(state, out ConstructedAction action13))
		{
			return CompleteLocalTurnDecision(state, action13);
		}
		int planningLevel = (UsesLegacyBuiltInBasicProfile(settings) ? 1 : 10);
		ConstructedAction constructedAction = _offlineTurnSearch.Plan(state, planningLevel);
		if ((object)constructedAction != null)
		{
			return CompleteLocalTurnDecision(state, constructedAction);
		}
		TurnPlan turnPlan = ResolveTurnPlan(state);
		int availableMana = num;
		if (TryBuildZeroCostHeroPowerAction(state, availableMana, out ConstructedAction action14))
		{
			return CompleteLocalTurnDecision(state, action14);
		}
		if (TryBuildImmediateGeneralQuestAction(state, availableMana, out ConstructedAction action15))
		{
			return CompleteLocalTurnDecision(state, action15);
		}
		if (TryBuildCoinTempoAction(state, availableMana, out ConstructedAction action16))
		{
			return CompleteLocalTurnDecision(state, action16);
		}
		if (TryBuildDeckImmediatePlayAction(state, availableMana, out ConstructedAction action17, 3000))
		{
			return CompleteLocalTurnDecision(state, action17);
		}
		if (TryBuildDeckPriorityTargetedPlayAction(state, availableMana, out ConstructedAction action18))
		{
			return CompleteLocalTurnDecision(state, action18);
		}
		if (TryBuildDeckImmediatePlayAction(state, availableMana, out ConstructedAction action19))
		{
			return CompleteLocalTurnDecision(state, action19);
		}
		if (turnPlan.VeryEarlyTempo)
		{
			if (TryBuildDeckPriorityWeaponRemovalAction(state, out ConstructedAction action20))
			{
				return CompleteLocalTurnDecision(state, action20);
			}
			if (TryBuildLocationAction(state, out ConstructedAction action21, deckPriorityOnly: true))
			{
				return CompleteLocalTurnDecision(state, action21);
			}
			if (TryBuildWhiteTradeAction(state, out ConstructedAction action22))
			{
				return CompleteLocalTurnDecision(state, action22);
			}
			if (TryBuildProfitableTradeAction(state, out ConstructedAction action23))
			{
				return CompleteLocalTurnDecision(state, action23);
			}
			if (TryBuildDeckWeaponMinionCombinationRemovalAction(state, out ConstructedAction action24))
			{
				return CompleteLocalTurnDecision(state, action24);
			}
			if (TryBuildProfitableSpellRemovalAction(state, availableMana, out ConstructedAction action25))
			{
				return CompleteLocalTurnDecision(state, action25);
			}
			if (TryBuildPlayMinionAction(state, availableMana, turnPlan, out ConstructedAction action26))
			{
				return CompleteLocalTurnDecision(state, action26);
			}
			if (TryBuildFriendlyBuffSpellAction(state, availableMana, out ConstructedAction action27))
			{
				return CompleteLocalTurnDecision(state, action27);
			}
			if (TryBuildFaceAttackOnlyAction(state, highAttackOnly: false, "1-2费不做亏交换，改为随从直接攻击敌方英雄", out ConstructedAction action28))
			{
				return CompleteLocalTurnDecision(state, action28);
			}
			if (TryBuildTauntAttackAction(state, out ConstructedAction action29))
			{
				return CompleteLocalTurnDecision(state, action29);
			}
		}
		if (turnPlan.PreferRemoval)
		{
			if (TryBuildDeckPriorityWeaponRemovalAction(state, out ConstructedAction action30))
			{
				return CompleteLocalTurnDecision(state, action30);
			}
			if (TryBuildLocationAction(state, out ConstructedAction action31, deckPriorityOnly: true))
			{
				return CompleteLocalTurnDecision(state, action31);
			}
			if (TryBuildWhiteTradeAction(state, out ConstructedAction action32))
			{
				return CompleteLocalTurnDecision(state, action32);
			}
			if (TryBuildProfitableTradeAction(state, out ConstructedAction action33))
			{
				return CompleteLocalTurnDecision(state, action33);
			}
			if (TryBuildDeckWeaponMinionCombinationRemovalAction(state, out ConstructedAction action34))
			{
				return CompleteLocalTurnDecision(state, action34);
			}
			if (TryBuildSpellRemovalAction(state, availableMana, out ConstructedAction action35))
			{
				return CompleteLocalTurnDecision(state, action35);
			}
			if (TryBuildTauntAttackAction(state, out ConstructedAction action36))
			{
				return CompleteLocalTurnDecision(state, action36);
			}
		}
		if (_deckPolicy != null && TryBuildDeckPrioritySpellRemovalAction(state, availableMana, out ConstructedAction action37))
		{
			return CompleteLocalTurnDecision(state, action37);
		}
		if (TryBuildLocationAction(state, out ConstructedAction action38))
		{
			return CompleteLocalTurnDecision(state, action38);
		}
		if (TryBuildDeckRequiredPreCombatAttackAction(state, out ConstructedAction action39))
		{
			return CompleteLocalTurnDecision(state, action39);
		}
		if (!turnPlan.VeryEarlyTempo && ShouldPlayMinionBeforeCombat(state, availableMana) && TryBuildPlayMinionAction(state, availableMana, turnPlan, out ConstructedAction action40))
		{
			return CompleteLocalTurnDecision(state, action40);
		}
		if (TryBuildFriendlyBuffSpellAction(state, availableMana, out ConstructedAction action41))
		{
			return CompleteLocalTurnDecision(state, action41);
		}
		if (TryBuildFaceAttackOnlyAction(state, highAttackOnly: true, $"攻击超过{6}点只打脸", out ConstructedAction action42))
		{
			return CompleteLocalTurnDecision(state, action42);
		}
		if (turnPlan.PreferFace && TryBuildAttackAction(state, preferFace: true, out ConstructedAction action43))
		{
			return CompleteLocalTurnDecision(state, action43);
		}
		if (turnPlan.PreferFace && TryBuildFaceSpellAction(state, availableMana, out ConstructedAction action44))
		{
			return CompleteLocalTurnDecision(state, action44);
		}
		if (!turnPlan.PreferRemoval && TryBuildWhiteTradeAction(state, out ConstructedAction action45))
		{
			return CompleteLocalTurnDecision(state, action45);
		}
		if (_enforceBuiltInBoardCapacityGuard && TryBuildChooseOneAction(state, availableMana, out ConstructedAction action46))
		{
			return CompleteLocalTurnDecision(state, action46);
		}
		if (TryBuildPlayCardAction(state, availableMana, turnPlan, out ConstructedAction action47))
		{
			return CompleteLocalTurnDecision(state, action47);
		}
		if (!turnPlan.PreferFace && !turnPlan.VeryEarlyTempo && TryBuildAttackAction(state, preferFace: false, out ConstructedAction action48, allowFaceFallback: true))
		{
			return CompleteLocalTurnDecision(state, action48);
		}
		ConstructedAction constructedAction2 = FindLegalHeroPower(state, availableMana);
		if ((object)constructedAction2 != null && !HasUnspentRequiredAttack(state))
		{
			return CompleteLocalTurnDecision(state, BuildHeroPowerAction(state, constructedAction2, 0.48, "所有可用出牌和攻击均已处理，最后使用英雄技能"));
		}
		if (HasUnspentRequiredAttack(state))
		{
			return new _003C_003Ez__ReadOnlySingleElementList<ConstructedAction>(new ConstructedAction
			{
				Type = ConstructedActionType.Wait,
				Confidence = 0.9,
				Reason = "桥接仍报告合法攻击，禁止使用英雄技能或结束回合，等待攻击动作刷新"
			});
		}
		if (CanEndTurnNow(state, availableMana))
		{
			if (TryBuildLocalTurnConcedeAction(state, out ConstructedAction action49))
			{
				return CompleteLocalTurnDecision(state, action49);
			}
			ResetPendingInputWait();
			list.Add(new ConstructedAction
			{
				Type = ConstructedActionType.EndTurn,
				Confidence = 0.92,
				Reason = "没有可执行动作且结束回合按钮已可用，立即结束回合"
			});
			return list;
		}
		if (turnPlan.VeryEarlyTempo && CanClickEndTurnButton(state))
		{
			if (TryBuildLocalTurnConcedeAction(state, out ConstructedAction action50))
			{
				return CompleteLocalTurnDecision(state, action50);
			}
			ResetPendingInputWait();
			list.Add(new ConstructedAction
			{
				Type = ConstructedActionType.EndTurn,
				Confidence = 0.86,
				Reason = "1-2费没有铺场、白吃或高收益交换，不做亏解场，直接结束回合"
			});
			return list;
		}
		if (ShouldRecoverPendingInput(state))
		{
			list.Add(new ConstructedAction
			{
				Type = ConstructedActionType.CancelPendingInput,
				Confidence = 0.9,
				Reason = "没有可执行动作且结束回合持续不可用，清理客户端待定目标/攻击选择"
			});
			return list;
		}
		if (ShouldWaitForPlayableState(state, availableMana))
		{
			list.Add(new ConstructedAction
			{
				Type = ConstructedActionType.Wait,
				Confidence = 0.72,
				Reason = "已进入我方回合且客户端提示仍有可操作项，等待动作列表刷新"
			});
			return list;
		}
		if (TryBuildLocalTurnConcedeAction(state, out ConstructedAction action51))
		{
			return CompleteLocalTurnDecision(state, action51);
		}
		list.Add(new ConstructedAction
		{
			Type = ConstructedActionType.EndTurn,
			Confidence = 0.78,
			Reason = "没有可执行动作，直接尝试结束回合（即使按钮暂未变绿也使用内部结束回合）"
		});
		return list;
	}

	private static bool TryBuildLocalTurnConcedeAction(ConstructedGameState state, out ConstructedAction action)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		if (state.Phase != ConstructedPhase.LocalTurn || !HasOpponentVisibleLethal(state, out var damageAfterTaunts))
		{
			return false;
		}
		action = new ConstructedAction
		{
			Type = ConstructedActionType.Concede,
			Confidence = 0.86,
			Reason = $"我方回合已无更高优先级操作，对手可见场攻在处理我方嘲讽后仍有 {damageAfterTaunts} 点伤害，结束前认输进入下一局"
		};
		return true;
	}

	private static bool ShouldKeepMulliganCard(ConstructedEntity card)
	{
		if (IsCoinCard(card))
		{
			return true;
		}
		if (card.IsMinion)
		{
			return card.Cost <= 2;
		}
		return false;
	}

	private static bool IsMulliganReady(ConstructedGameState state)
	{
		if (state.Phase == ConstructedPhase.Mulligan && state.Hand.Count > 0 && !IsTagTrue(state, "unity.hasMatchingPopup") && HasMulliganInputSignal(state) && IsStableFor(state, "constructed.phaseStableMs", 900))
		{
			return IsStableFor(state, "constructed.handStableMs", 900);
		}
		return false;
	}

	private static bool IsLocalTurnReady(ConstructedGameState state, ConstructedSettings settings)
	{
		if (state.Phase != ConstructedPhase.LocalTurn || IsTagTrue(state, "unity.hasMatchingPopup") || IsTagTrue(state, "unity.turnStart.blockingInput") || IsTagTrue(state, "unity.turnStart.indicatorShowing") || IsTagTrue(state, "unity.turnTimer.waitingForTurnStartManager"))
		{
			return false;
		}
		bool flag = UsesLegacyBuiltInBasicProfile(settings);
		int minimumMs = (flag ? 700 : 240);
		int minimumMs2 = (flag ? 900 : 300);
		int minimumMs3 = (flag ? 900 : 240);
		if (IsStableFor(state, "constructed.phaseStableMs", minimumMs) && IsStableFor(state, "constructed.handStableMs", minimumMs2) && IsStableFor(state, "constructed.boardStableMs", minimumMs2))
		{
			return IsStableFor(state, "constructed.actionStableMs", minimumMs3);
		}
		return false;
	}

	private static bool UsesLegacyBuiltInBasicProfile(ConstructedSettings settings)
	{
		return string.Equals(settings.StrategyName, "BuiltInConstructedBasic", StringComparison.OrdinalIgnoreCase);
	}

	private IReadOnlyList<ConstructedAction> CompleteLocalTurnDecision(ConstructedGameState state, ConstructedAction action)
	{
		if (_enforceBuiltInBoardCapacityGuard)
		{
			action = BindChooseOneAction(state, action);
		}
		ResetPendingInputWait();
		RememberPredictedTargetDeath(state, action);
		return new ConstructedAction[1] { action };
	}

	private bool ShouldRecoverPendingInput(ConstructedGameState state)
	{
		if (state.Phase != ConstructedPhase.LocalTurn || state.CurrentPlayableActions.Count > 0 || ReadTagInt(state, "constructed.phaseStableMs") < 900 || ReadTagInt(state, "constructed.boardStableMs") < 900)
		{
			ResetPendingInputWait();
			return false;
		}
		string text = string.Join("|", state.MatchId, state.Turn, state.ManaAvailable, string.Join(",", state.Hand.Select((ConstructedEntity card) => card.EntityId)), string.Join(",", state.FriendlyBoard.Select((ConstructedEntity card) => card.EntityId)), string.Join(",", state.EnemyBoard.Select((ConstructedEntity card) => card.EntityId)));
		DateTimeOffset utcNow = DateTimeOffset.UtcNow;
		if (!string.Equals(text, _pendingInputWaitKey, StringComparison.Ordinal))
		{
			_pendingInputWaitKey = text;
			_pendingInputWaitSince = utcNow;
			return false;
		}
		if (utcNow - _pendingInputWaitSince < PendingInputRecoveryDelay || utcNow - _lastPendingInputRecoveryAt < PendingInputRecoveryCooldown)
		{
			return false;
		}
		_lastPendingInputRecoveryAt = utcNow;
		_pendingInputWaitSince = utcNow;
		return true;
	}

	private void ResetPendingInputWait()
	{
		_pendingInputWaitKey = "";
		_pendingInputWaitSince = DateTimeOffset.MinValue;
	}

	private void UpdateRushSummonedThisTurn(ConstructedGameState state)
	{
		string text = $"{state.MatchId}|{state.Turn}";
		if (!string.Equals(text, _rushTrackingTurnKey, StringComparison.Ordinal))
		{
			_rushTrackingTurnKey = text;
			_seenFriendlyBoardThisTurn.Clear();
			_rushSummonedThisTurn.Clear();
			{
				foreach (string item in from card in state.FriendlyBoard
					select card.EntityId into id
					where !string.IsNullOrWhiteSpace(id)
					select id)
				{
					_seenFriendlyBoardThisTurn.Add(item);
				}
				return;
			}
		}
		HashSet<string> currentBoardIds = (from card in state.FriendlyBoard
			select card.EntityId into id
			where !string.IsNullOrWhiteSpace(id)
			select id).ToHashSet(StringComparer.OrdinalIgnoreCase);
		_seenFriendlyBoardThisTurn.RemoveWhere((string id) => !currentBoardIds.Contains(id));
		_rushSummonedThisTurn.RemoveWhere((string id) => !currentBoardIds.Contains(id));
		foreach (ConstructedEntity item2 in state.FriendlyBoard.Where((ConstructedEntity card) => !string.IsNullOrWhiteSpace(card.EntityId)))
		{
			if (_seenFriendlyBoardThisTurn.Add(item2.EntityId) && item2.HasRush)
			{
				_rushSummonedThisTurn.Add(item2.EntityId);
			}
		}
	}

	private bool IsRushSummonedThisTurn(ConstructedEntity attacker)
	{
		if (attacker.Zone == ConstructedZone.FriendlyBoard && attacker.HasRush)
		{
			return _rushSummonedThisTurn.Contains(attacker.EntityId);
		}
		return false;
	}

	private IEnumerable<ConstructedEntity> ActiveEnemyBoard(ConstructedGameState state)
	{
		return from card in ConstructedActionRules.TargetableEnemyBoard(state)
			where !IsPredictedDeadTarget(state, card)
			select card;
	}

	private bool IsPredictedDeadTarget(ConstructedGameState state, ConstructedEntity entity)
	{
		if (entity.Zone != ConstructedZone.EnemyBoard || string.IsNullOrWhiteSpace(entity.EntityId))
		{
			return false;
		}
		DateTimeOffset utcNow = DateTimeOffset.UtcNow;
		lock (_predictedDeadTargetsLock)
		{
			PrunePredictedDeadTargets(utcNow);
			DateTimeOffset value;
			return _predictedDeadTargets.TryGetValue(PredictedDeadTargetKey(state, entity.EntityId), out value) && value > utcNow;
		}
	}

	private void RememberPredictedTargetDeath(ConstructedGameState state, ConstructedAction action)
	{
		if (string.IsNullOrWhiteSpace(action.TargetEntityId))
		{
			return;
		}
		ConstructedEntity constructedEntity = FindAnyEntityById(state, action.TargetEntityId);
		if ((object)constructedEntity == null || constructedEntity.Zone != ConstructedZone.EnemyBoard)
		{
			return;
		}
		ConstructedEntity constructedEntity2 = FindAnyEntityById(state, action.SourceEntityId);
		if ((object)constructedEntity2 == null || !IsExpectedToDestroyTarget(action, constructedEntity2, constructedEntity))
		{
			return;
		}
		DateTimeOffset utcNow = DateTimeOffset.UtcNow;
		lock (_predictedDeadTargetsLock)
		{
			PrunePredictedDeadTargets(utcNow);
			_predictedDeadTargets[PredictedDeadTargetKey(state, constructedEntity.EntityId)] = utcNow.Add(PredictedTargetDeathCooldown);
		}
	}

	private void PrunePredictedDeadTargets(DateTimeOffset now)
	{
		string[] array = (from item in _predictedDeadTargets
			where item.Value <= now
			select item.Key).ToArray();
		foreach (string key in array)
		{
			_predictedDeadTargets.Remove(key);
		}
	}

	private static bool IsExpectedToDestroyTarget(ConstructedAction action, ConstructedEntity source, ConstructedEntity target)
	{
		return action.Type switch
		{
			ConstructedActionType.Attack => CanKillDefender(source, target), 
			ConstructedActionType.PlayCardWithTarget => EstimateDirectDamage(source) > 0 && CanSpellKill(EstimateDirectDamage(source), target), 
			ConstructedActionType.UseHeroPowerWithTarget => source.IsHeroPower && target.Health <= 1 && !target.HasImmune && !target.HasDivineShield, 
			_ => false, 
		};
	}

	private static string PredictedDeadTargetKey(ConstructedGameState state, string entityId)
	{
		return state.MatchId + "|" + entityId;
	}

	private TurnPlan ResolveTurnPlan(ConstructedGameState state)
	{
		int num = Math.Max(state.ManaTotal, ReadTagInt(state, "unity.turnStart.maxResources"));
		int num2 = Math.Max(0, state.HeroHealth + state.HeroArmor);
		int num3 = Math.Max(0, state.OpponentHealth + state.OpponentArmor);
		bool flag = num2 > 0 && num2 < 10;
		bool flag2 = num3 > 0 && num3 < 15;
		bool flag3 = num <= 5;
		bool flag4 = num <= 2 && !flag && !flag2;
		bool flag5 = _deckPolicy?.ShouldCommitToTwoTurnLethal(state) ?? false;
		bool flag6 = _deckPolicy?.ShouldAvoidRoutineRemoval(state) ?? false;
		bool flag7 = !flag5 && !flag6 && (flag || (flag3 && !flag2 && !flag4));
		bool flag8 = _deckPolicy?.ShouldPreferFace(state) ?? false;
		bool preferFace = (flag6 | flag5) || (!flag7 && ((_deckPolicy != null) ? flag8 : (flag2 || !flag3)));
		return new TurnPlan(flag3, flag4, flag, flag2, flag7, preferFace);
	}

	private bool TryBuildLethalAction(ConstructedGameState state, int availableMana, out ConstructedAction action)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp,
			Reason = ""
		};
		int opponentEffectiveHealth = Math.Max(1, state.OpponentHealth + state.OpponentArmor);
		ConstructedEntity[] array = (from card in GetFriendlyAttackers(state)
			orderby card.Attack descending, card.EntityId
			select card).ToArray();
		ConstructedEntity[] array2 = (from card in ActiveEnemyBoard(state)
			where card.HasTaunt
			orderby EffectiveCombatHealth(card), card.Attack descending
			select card).ToArray();
		if (array2.Length != 0)
		{
			if (TryBuildFaceDamageCardLethalAction(state, availableMana, opponentEffectiveHealth, "敌方有嘲讽，但可打脸直伤牌总伤害已足够斩杀，先把直伤指向敌方英雄", out action))
			{
				return true;
			}
			if (TryPlanTauntClearForLethal(state, array, array2, out ConstructedAction firstAction, out int remainingFaceDamage) && remainingFaceDamage + EstimatePlayableFaceDamage(state, availableMana) >= opponentEffectiveHealth)
			{
				action = firstAction with
				{
					Confidence = 0.93,
					Reason = "敌方有嘲讽，先击杀 " + DisplayName(FindAnyEntityById(state, firstAction.TargetEntityId)) + "，清完嘲讽后仍有斩杀伤害"
				};
				return true;
			}
			return false;
		}
		ConstructedEntity[] array3 = array.Where((ConstructedEntity card) => CanAttackTarget(state, card, state.OpponentHero)).ToArray();
		ConstructedEntity constructedEntity = (from card in array3
			where card.Attack >= opponentEffectiveHealth
			orderby card.Attack
			select card).FirstOrDefault();
		if ((object)constructedEntity != null)
		{
			action = BuildAttackAction(constructedEntity, state.OpponentHero, 0.95, "检测到 " + DisplayName(constructedEntity) + " 可直接斩杀敌方英雄");
			return true;
		}
		int num = array3.Sum((ConstructedEntity card) => Math.Max(0, card.Attack));
		if (num >= opponentEffectiveHealth && array3.Length != 0)
		{
			ConstructedEntity attacker = array3.OrderByDescending((ConstructedEntity card) => card.Attack).First();
			action = BuildAttackAction(attacker, state.OpponentHero, 0.93, $"我方可攻击角色总伤害 {num} 已足够斩杀，优先攻击敌方英雄");
			return true;
		}
		if (TryBuildFaceDamageCardLethalAction(state, availableMana, opponentEffectiveHealth, "可打脸直伤牌总伤害已足够斩杀敌方英雄，先使用直伤牌", out action))
		{
			return true;
		}
		int num2 = EstimatePlayableFaceDamage(state, availableMana);
		if (array3.Length != 0 && num + num2 >= opponentEffectiveHealth)
		{
			ConstructedEntity constructedEntity2 = array3.OrderByDescending((ConstructedEntity card) => card.Attack).First();
			action = BuildAttackAction(constructedEntity2, state.OpponentHero, 0.9, "攻击伤害配合法术伤害已足够斩杀，先用 " + DisplayName(constructedEntity2) + " 打敌方英雄");
			return true;
		}
		return false;
	}

	private bool TryBuildCoinTempoAction(ConstructedGameState state, int availableMana, out ConstructedAction action)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		ConstructedEntity constructedEntity = (from card in state.Hand.Where(IsCoinCard).Where(IsPlayable)
			where card.Cost <= availableMana
			orderby (card.Zone != ConstructedZone.Hand) ? 1 : 0, card.EntityId
			select card).FirstOrDefault();
		if ((object)constructedEntity == null)
		{
			return false;
		}
		IConstructedDeckPolicy? deckPolicy = _deckPolicy;
		if (deckPolicy != null && deckPolicy.ShouldDelayCard(state, constructedEntity))
		{
			return false;
		}
		ConstructedEntity[] source = (from card in state.Hand.Where((ConstructedEntity card) => !IsCoinCard(card)).Where(IsPlayable)
			where CanPlayCardWithBoardSpace(state, card)
			where !_generalCardPolicy.ShouldDelayCard(state, card)
			select card).Where((ConstructedEntity card) =>
		{
			IConstructedDeckPolicy? deckPolicy2 = _deckPolicy;
			return deckPolicy2 == null || !deckPolicy2.ShouldDelayCard(state, card);
		}).ToArray();
		ConstructedEntity[] source2 = source.Where((ConstructedEntity card) => card.IsMinion).ToArray();
		bool flag = source2.Any((ConstructedEntity card) => card.Cost == availableMana + 1);
		bool flag2 = source.Any((ConstructedEntity card) => card.Cost > 0 && card.Cost <= availableMana + 1);
		if (!((availableMana == 1) ? (!source2.Any((ConstructedEntity card) => card.Cost == 1) & flag) : ((availableMana >= 2) & flag2)))
		{
			return false;
		}
		action = new ConstructedAction
		{
			Type = ConstructedActionType.PlayCard,
			SourceEntityId = constructedEntity.EntityId,
			Confidence = ((availableMana == 2) ? 0.82 : 0.78),
			Parameters = BuildEntityParameters(constructedEntity),
			Reason = ((availableMana == 1) ? "1费无1费随从但有2费随从，使用幸运币抢节奏" : ((availableMana == 2) ? "2费回合优先使用幸运币，把节奏尽早打出去" : "幸运币仍未用掉，本回合有可接续动作，先使用幸运币"))
		};
		return true;
	}

	private bool TryBuildZeroCostHeroPowerAction(ConstructedGameState state, int availableMana, out ConstructedAction action)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		ConstructedAction constructedAction = FindLegalHeroPower(state, availableMana);
		if ((object)constructedAction == null || ResolveActionCost(state, constructedAction, 2) != 0)
		{
			return false;
		}
		action = BuildHeroPowerAction(state, constructedAction, 0.87, "0费英雄技能，优先使用");
		return true;
	}

	private bool TryBuildFaceDamageCardLethalAction(ConstructedGameState state, int availableMana, int opponentEffectiveHealth, string reasonPrefix, out ConstructedAction action)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		IReadOnlyList<ConstructedEntity> source = SelectBestPlayableFaceDamageCardPlan(state, availableMana);
		if (((IEnumerable<ConstructedEntity>)source).Sum((Func<ConstructedEntity, int>)EstimateDirectDamage) < opponentEffectiveHealth)
		{
			return false;
		}
		ConstructedEntity constructedEntity = source.OrderByDescending(EstimateDirectDamage).ThenBy((ConstructedEntity card) => card.Cost).FirstOrDefault();
		if ((object)constructedEntity == null)
		{
			return false;
		}
		ConstructedEntity constructedEntity2 = (RequiresTarget(state, constructedEntity) ? state.OpponentHero : null);
		action = new ConstructedAction
		{
			Type = (((object)constructedEntity2 == null) ? ConstructedActionType.PlayCard : ConstructedActionType.PlayCardWithTarget),
			SourceEntityId = constructedEntity.EntityId,
			TargetEntityId = constructedEntity2?.EntityId,
			Confidence = 0.94,
			Parameters = BuildTargetedParameters(constructedEntity, constructedEntity2),
			Reason = reasonPrefix + "：" + DisplayName(constructedEntity)
		};
		return true;
	}

	private bool TryBuildWhiteTradeAction(ConstructedGameState state, out ConstructedAction action)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		ConstructedEntity[] array = (from card in ActiveEnemyBoard(state)
			where !string.IsNullOrWhiteSpace(card.EntityId)
			where !ActiveEnemyBoard(state).Any((ConstructedEntity enemy) => enemy.HasTaunt) || card.HasTaunt
			select card).OrderByDescending(ScoreEnemyMinionThreat).ThenBy((ConstructedEntity card) => EffectiveCombatHealth(card)).ToArray();
		foreach (ConstructedEntity target in array)
		{
			ConstructedEntity constructedEntity = (from card in state.FriendlyBoard
				where card.CanAttack && card.Attack > 0
				where !ShouldReserveAttackerForFace(card) || target.HasTaunt
				where CanAttackTarget(state, card, target)
				where CanKillDefender(card, target) && CanSurviveCombat(card, target)
				where DeckAllowsVoluntaryTrade(state, card, target)
				orderby DeckAttackPriority(state, card, target) descending, Math.Max(0, card.Attack - EffectiveCombatHealth(target)), card.Health
				select card).FirstOrDefault();
			if ((object)constructedEntity != null)
			{
				action = BuildAttackAction(constructedEntity, target, 0.82, $"优先白吃解场：{DisplayName(constructedEntity)} 攻击 {DisplayName(target)} 后仍可存活");
				return true;
			}
		}
		return false;
	}

	private bool TryBuildDeckPriorityWeaponRemovalAction(ConstructedGameState state, out ConstructedAction action)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		if (_deckPolicy == null)
		{
			return false;
		}
		ConstructedEntity[] attackers = (from attacker in GetFriendlyAttackers(state)
			where !_deckPolicy.ShouldDelayAttackForCard(state, attacker)
			where _deckPolicy.ShouldPrioritizeWeaponRemoval(state, attacker)
			select attacker).ToArray();
		if (attackers.Length == 0)
		{
			return false;
		}
		ConstructedEntity[] source = ActiveEnemyBoard(state).ToArray();
		bool hasTaunt = source.Any((ConstructedEntity card) => card.HasTaunt);
		var anon = (from pair in (from target in source
				where !string.IsNullOrWhiteSpace(target.EntityId)
				where !hasTaunt || target.HasTaunt
				select target).SelectMany((ConstructedEntity target) => from attacker in attackers
				where CanAttackTarget(state, attacker, target)
				where CanKillDefender(attacker, target)
				select new
				{
					Attacker = attacker,
					Target = target
				})
			orderby pair.Target.Attack descending, ScoreEnemyMinionThreat(pair.Target) descending, Math.Max(0, pair.Attacker.Attack - EffectiveCombatHealth(pair.Target))
			select pair).FirstOrDefault();
		if (anon == null)
		{
			return false;
		}
		action = BuildAttackAction(anon.Attacker, anon.Target, 0.9, "5费前优先用武器一刀解场，并先砍攻击最高的可击杀随从 " + DisplayName(anon.Target));
		return true;
	}

	private bool TryBuildProfitableTradeAction(ConstructedGameState state, out ConstructedAction action)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		bool hasTaunt = ActiveEnemyBoard(state).Any((ConstructedEntity card) => card.HasTaunt);
		ConstructedEntity[] array = (from card in ActiveEnemyBoard(state)
			where !string.IsNullOrWhiteSpace(card.EntityId)
			where !hasTaunt || card.HasTaunt
			select card).OrderByDescending(ScoreEnemyMinionThreat).ThenBy((ConstructedEntity card) => EffectiveCombatHealth(card)).ToArray();
		foreach (ConstructedEntity target in array)
		{
			ConstructedEntity constructedEntity = (from card in state.FriendlyBoard
				where card.CanAttack && card.Attack > 0
				where !ShouldReserveAttackerForFace(card) || target.HasTaunt
				where CanAttackTarget(state, card, target)
				where IsProfitableTrade(card, target)
				where DeckAllowsVoluntaryTrade(state, card, target)
				orderby DeckAttackPriority(state, card, target) descending, EstimateFriendlyTradeCost(card), Math.Max(0, card.Attack - EffectiveCombatHealth(target))
				select card).FirstOrDefault();
			if ((object)constructedEntity != null)
			{
				action = BuildAttackAction(constructedEntity, target, 0.78, "5费前优先做低属性换高属性的优势交换：" + DisplayName(constructedEntity) + " 换掉 " + DisplayName(target));
				return true;
			}
		}
		return false;
	}

	private bool TryBuildDeckWeaponMinionCombinationRemovalAction(ConstructedGameState state, out ConstructedAction action)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		if (_deckPolicy == null)
		{
			return false;
		}
		ConstructedEntity[] source = GetFriendlyAttackers(state).ToArray();
		ConstructedEntity weaponAttacker = (from attacker in source
			where _deckPolicy.ShouldPrioritizeWeaponRemoval(state, attacker)
			orderby attacker.Attack descending
			select attacker).FirstOrDefault();
		if ((object)weaponAttacker == null)
		{
			return false;
		}
		ConstructedEntity[] minionAttackers = (from attacker in source
			where attacker.Zone == ConstructedZone.FriendlyBoard
			where attacker.IsMinion && attacker.Attack > 0
			where !ShouldReserveAttackerForFace(attacker)
			select attacker).ToArray();
		if (minionAttackers.Length == 0)
		{
			return false;
		}
		ConstructedEntity[] source2 = ActiveEnemyBoard(state).ToArray();
		bool hasTaunt = source2.Any((ConstructedEntity target) => target.HasTaunt);
		var anon = (from pair in source2.Where((ConstructedEntity target) => !hasTaunt || target.HasTaunt).SelectMany((ConstructedEntity target) => from minion in minionAttackers
				where CanAttackTarget(state, minion, target)
				where CanAttackTarget(state, weaponAttacker, target)
				where (!target.HasDivineShield) ? (minion.Attack + weaponAttacker.Attack >= EffectiveCombatHealth(target)) : (weaponAttacker.Attack >= Math.Max(1, target.Health))
				where target.HasDivineShield || !CanKillDefender(minion, target)
				select new
				{
					Minion = minion,
					Target = target,
					WastedDamage = Math.Max(0, minion.Attack + weaponAttacker.Attack - Math.Max(1, target.Health))
				})
			orderby pair.Target.Attack descending, ScoreEnemyMinionThreat(pair.Target) descending, pair.WastedDamage, CanSurviveCombat(pair.Minion, pair.Target) descending, EstimateFriendlyTradeCost(pair.Minion)
			select pair).FirstOrDefault();
		if (anon == null)
		{
			return false;
		}
		action = BuildAttackAction(anon.Minion, anon.Target, 0.86, "5费前用低价值随从先补伤害，再由武器完成组合解场：" + DisplayName(anon.Target));
		return true;
	}

	private bool TryBuildDeckEfficientCombinationRemovalAction(ConstructedGameState state, out ConstructedAction action)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		if (_deckPolicy == null)
		{
			return false;
		}
		ConstructedAction[] source = (from candidate in state.CurrentPlayableActions
			where candidate.Type == ConstructedActionType.Attack
			where !string.IsNullOrWhiteSpace(candidate.SourceEntityId)
			where !string.IsNullOrWhiteSpace(candidate.TargetEntityId)
			select candidate).ToArray();
		EfficientCombinationRemoval best = null;
		foreach (ConstructedEntity target in from constructedEntity3 in ActiveEnemyBoard(state)
			where !constructedEntity3.HasDivineShield && !constructedEntity3.HasImmune
			select constructedEntity3)
		{
			int num = _deckPolicy.CombinationRemovalPriority(state, target);
			if (num <= 0)
			{
				continue;
			}
			HashSet<string> legalSourceIds = (from candidate in source
				where string.Equals(candidate.TargetEntityId, target.EntityId, StringComparison.OrdinalIgnoreCase)
				select candidate.SourceEntityId).ToHashSet(StringComparer.OrdinalIgnoreCase);
			ConstructedEntity[] array = (from @group in (from attacker in GetFriendlyAttackers(state)
					where !_deckPolicy.ShouldDelayAttackForCard(state, attacker)
					where attacker.Attack > 0 && legalSourceIds.Contains(attacker.EntityId)
					select attacker).GroupBy((ConstructedEntity attacker) => attacker.EntityId, StringComparer.OrdinalIgnoreCase)
				select @group.First()).Take(8).ToArray();
			if (array.Length < 2)
			{
				continue;
			}
			int num2 = 1 << array.Length;
			for (int num3 = 1; num3 < num2; num3++)
			{
				int num4 = 0;
				int num5 = 0;
				int num6 = 0;
				int num7 = 0;
				for (int num8 = 0; num8 < array.Length; num8++)
				{
					if ((num3 & (1 << num8)) != 0)
					{
						ConstructedEntity constructedEntity = array[num8];
						num4 += Math.Max(0, constructedEntity.Attack);
						num5++;
						num6 += ((constructedEntity.Zone == ConstructedZone.FriendlyHero) ? 1 : 0);
						num7 += ((constructedEntity.Zone == ConstructedZone.FriendlyHero) ? 12 : EstimateFriendlyTradeCost(constructedEntity));
					}
				}
				if (num4 >= target.Health)
				{
					EfficientCombinationRemoval efficientCombinationRemoval = new EfficientCombinationRemoval(target, array, num3, num, num4, num4 - target.Health, num5, num6, num7);
					if ((object)best == null || IsBetterEfficientCombination(efficientCombinationRemoval, best))
					{
						best = efficientCombinationRemoval;
					}
				}
			}
		}
		if ((object)best == null)
		{
			return false;
		}
		ConstructedEntity constructedEntity2 = (from attacker in best.Attackers.Where((ConstructedEntity _, int index) => (best.Mask & (1 << index)) != 0)
			orderby attacker.Attack, (attacker.Zone == ConstructedZone.FriendlyHero) ? 1 : 0, attacker.EntityId
			select attacker).First();
		action = BuildAttackAction(constructedEntity2, best.Target, 0.94, $"组合解场按最少过量伤害执行：总攻击 {best.TotalAttack} 处理 {best.Target.Health} 血，过量 {best.WastedDamage}，先用 {DisplayName(constructedEntity2)}");
		return true;
	}

	private static bool IsBetterEfficientCombination(EfficientCombinationRemoval candidate, EfficientCombinationRemoval current)
	{
		if (candidate.TargetPriority != current.TargetPriority)
		{
			return candidate.TargetPriority > current.TargetPriority;
		}
		if (candidate.WastedDamage != current.WastedDamage)
		{
			return candidate.WastedDamage < current.WastedDamage;
		}
		if (candidate.AttackerCount != current.AttackerCount)
		{
			return candidate.AttackerCount < current.AttackerCount;
		}
		if (candidate.HeroCount != current.HeroCount)
		{
			return candidate.HeroCount < current.HeroCount;
		}
		if (candidate.TradeCost != current.TradeCost)
		{
			return candidate.TradeCost < current.TradeCost;
		}
		return string.Compare(candidate.Target.EntityId, current.Target.EntityId, StringComparison.OrdinalIgnoreCase) < 0;
	}

	private bool TryBuildSpellRemovalAction(ConstructedGameState state, int availableMana, out ConstructedAction action)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		if (!ActiveEnemyBoard(state).Any())
		{
			return false;
		}
		var anon = (from card in (from card in state.Hand
				where card.IsSpell && IsPlayable(card) && card.Cost <= availableMana
				where !_generalCardPolicy.ShouldDelayCard(state, card)
				select card).Where((ConstructedEntity card) =>
			{
				IConstructedDeckPolicy? deckPolicy = _deckPolicy;
				return deckPolicy == null || !deckPolicy.ShouldDelayCard(state, card);
			})
			where RequiresTarget(state, card) && CanTargetEnemyMinion(state, card)
			select new
			{
				Card = card,
				Damage = EstimateDirectDamage(card)
			} into item
			where item.Damage > 0
			select new
			{
				Card = item.Card,
				Damage = item.Damage,
				Target = SelectSpellRemovalTarget(state, item.Card, item.Damage)
			} into item
			where (object)item.Target != null
			orderby CanSpellKill(item.Damage, item.Target) descending, _deckPolicy?.SpellRemovalPriority(state, item.Card, item.Target) ?? 0 descending, ScoreEnemyMinionThreat(item.Target) descending, Math.Max(0, item.Damage - EffectiveCombatHealth(item.Target)), item.Card.Cost
			select item).FirstOrDefault();
		if (anon != null)
		{
			action = new ConstructedAction
			{
				Type = ConstructedActionType.PlayCardWithTarget,
				SourceEntityId = anon.Card.EntityId,
				TargetEntityId = anon.Target?.EntityId,
				Confidence = (CanSpellKill(anon.Damage, anon.Target) ? 0.86 : 0.72),
				Parameters = BuildTargetedParameters(anon.Card, anon.Target),
				Reason = (CanSpellKill(anon.Damage, anon.Target) ? ("前期/低血优先用法术解场：" + DisplayName(anon.Card) + " 击杀 " + DisplayName(anon.Target)) : ("前期/低血优先压低高威胁随从：" + DisplayName(anon.Card) + " 指向 " + DisplayName(anon.Target)))
			};
			return true;
		}
		ConstructedEntity constructedEntity = (from card in (from card in state.Hand
				where card.IsSpell && IsPlayable(card) && card.Cost <= availableMana
				where !_generalCardPolicy.ShouldDelayCard(state, card)
				select card).Where((ConstructedEntity card) =>
			{
				IConstructedDeckPolicy? deckPolicy = _deckPolicy;
				return deckPolicy == null || !deckPolicy.ShouldDelayCard(state, card);
			})
			where !RequiresTarget(state, card) && IsBoardRemovalSpell(card)
			orderby ActiveEnemyBoard(state).Count() descending, card.Cost
			select card).FirstOrDefault();
		if ((object)constructedEntity != null)
		{
			action = new ConstructedAction
			{
				Type = ConstructedActionType.PlayCard,
				SourceEntityId = constructedEntity.EntityId,
				Confidence = 0.72,
				Parameters = BuildEntityParameters(constructedEntity),
				Reason = "前期/低血优先用群体或随机法术解场：" + DisplayName(constructedEntity)
			};
			return true;
		}
		return false;
	}

	private bool TryBuildDeckImmediatePlayAction(ConstructedGameState state, int availableMana, out ConstructedAction action, int minimumPriority = 1)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		if (_deckPolicy == null)
		{
			return false;
		}
		var anon = (from card in state.Hand
			where IsPlayable(card) && card.Cost <= availableMana
			where CanPlayCardWithBoardSpace(state, card)
			where !_generalCardPolicy.ShouldDelayCard(state, card)
			where !_deckPolicy.ShouldDelayCard(state, card)
			where !RequiresTarget(state, card)
			select new
			{
				Card = card,
				Priority = _deckPolicy.ImmediatePlayPriority(state, card)
			} into item
			where item.Priority >= minimumPriority
			orderby item.Priority descending, item.Card.Cost descending
			select item).FirstOrDefault();
		if (anon == null)
		{
			return false;
		}
		action = new ConstructedAction
		{
			Type = ConstructedActionType.PlayCard,
			SourceEntityId = anon.Card.EntityId,
			Confidence = 0.95,
			Parameters = BuildEntityParameters(anon.Card),
			Reason = "卡组专属最高优先级配合/解场：" + DisplayName(anon.Card)
		};
		return true;
	}

	private bool TryBuildDeckPriorityTargetedPlayAction(ConstructedGameState state, int availableMana, out ConstructedAction action)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		if (_deckPolicy == null)
		{
			return false;
		}
		var anon = (from candidate in (from candidate in state.CurrentPlayableActions
				where candidate.Type == ConstructedActionType.PlayCardWithTarget
				select new
				{
					Action = candidate,
					Source = FindAnyEntityById(state, candidate.SourceEntityId),
					Target = FindAnyEntityById(state, candidate.TargetEntityId)
				}).Where(candidate =>
			{
				ConstructedEntity source = candidate.Source;
				return (object)source != null && source.Zone == ConstructedZone.Hand && (object)candidate.Target != null && IsPlayable(candidate.Source) && CanPlayCardWithBoardSpace(state, candidate.Source) && candidate.Source.Cost <= availableMana;
			})
			select new
			{
				Action = candidate.Action,
				Source = candidate.Source,
				Target = candidate.Target,
				Priority = _deckPolicy.TargetedPlayPriority(state, candidate.Source, candidate.Target)
			} into candidate
			where candidate.Priority > 0
			orderby candidate.Priority descending, ScoreEnemyMinionThreat(candidate.Target) descending, candidate.Source.Cost
			select candidate).FirstOrDefault();
		if (anon == null)
		{
			return false;
		}
		action = anon.Action with
		{
			Confidence = 0.95,
			Parameters = BuildActionParameters(anon.Action, anon.Target),
			Reason = "卡组专属定向配合：" + DisplayName(anon.Source) + " 指向 " + DisplayName(anon.Target)
		};
		return true;
	}

	private bool TryBuildProfitableSpellRemovalAction(ConstructedGameState state, int availableMana, out ConstructedAction action)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		if (!ActiveEnemyBoard(state).Any())
		{
			return false;
		}
		var anon = (from item in (from card in (from card in state.Hand
					where card.IsSpell && IsPlayable(card) && card.Cost <= availableMana
					where !_generalCardPolicy.ShouldDelayCard(state, card)
					select card).Where((ConstructedEntity card) =>
				{
					IConstructedDeckPolicy? deckPolicy = _deckPolicy;
					return deckPolicy == null || !deckPolicy.ShouldDelayCard(state, card);
				})
				where RequiresTarget(state, card) && CanTargetEnemyMinion(state, card)
				select new
				{
					Card = card,
					Damage = EstimateDirectDamage(card)
				} into item
				where item.Damage > 0
				select item).SelectMany(item => from target in ActiveEnemyBoard(state)
				where IsLegalTarget(state, item.Card.EntityId, ConstructedActionType.PlayCardWithTarget, target.EntityId)
				where CanSpellKill(item.Damage, target)
				select new
				{
					Card = item.Card,
					Damage = item.Damage,
					Target = target,
					DeckPriority = (_deckPolicy?.SpellRemovalPriority(state, item.Card, target) ?? 0)
				})
			where IsProfitableSpellRemoval(item.Card, item.Damage, item.Target) || item.DeckPriority > 0
			orderby item.DeckPriority descending, ScoreEnemyMinionThreat(item.Target) descending, Math.Max(0, item.Damage - EffectiveCombatHealth(item.Target)), item.Card.Cost
			select item).FirstOrDefault();
		if (anon == null)
		{
			return false;
		}
		action = new ConstructedAction
		{
			Type = ConstructedActionType.PlayCardWithTarget,
			SourceEntityId = anon.Card.EntityId,
			TargetEntityId = anon.Target.EntityId,
			Confidence = 0.8,
			Parameters = BuildTargetedParameters(anon.Card, anon.Target),
			Reason = "1-2费只做高收益法术解场：" + DisplayName(anon.Card) + " 击杀 " + DisplayName(anon.Target)
		};
		return true;
	}

	private bool TryBuildDeckPrioritySpellRemovalAction(ConstructedGameState state, int availableMana, out ConstructedAction action, int minimumPriority = 1)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		if (_deckPolicy == null || !ActiveEnemyBoard(state).Any())
		{
			return false;
		}
		var anon = (from item in (from card in state.Hand
				where card.IsSpell && IsPlayable(card) && card.Cost <= availableMana
				where !_generalCardPolicy.ShouldDelayCard(state, card)
				where !_deckPolicy.ShouldDelayCard(state, card)
				where RequiresTarget(state, card) && CanTargetEnemyMinion(state, card)
				select card).SelectMany((ConstructedEntity card) => from target in ActiveEnemyBoard(state)
				where IsLegalTarget(state, card.EntityId, ConstructedActionType.PlayCardWithTarget, target.EntityId)
				select new
				{
					Card = card,
					Target = target,
					Damage = EstimateDirectDamage(card),
					Priority = _deckPolicy.SpellRemovalPriority(state, card, target)
				})
			where item.Priority >= minimumPriority
			orderby item.Priority descending, ScoreEnemyMinionThreat(item.Target) descending, item.Card.Cost
			select item).FirstOrDefault();
		if (anon == null)
		{
			return false;
		}
		action = new ConstructedAction
		{
			Type = ConstructedActionType.PlayCardWithTarget,
			SourceEntityId = anon.Card.EntityId,
			TargetEntityId = anon.Target.EntityId,
			Confidence = ((anon.Damage > 0 && CanSpellKill(anon.Damage, anon.Target)) ? 0.9 : 0.82),
			Parameters = BuildTargetedParameters(anon.Card, anon.Target),
			Reason = "卡组专属高优先级解场：" + DisplayName(anon.Card) + " 处理 " + DisplayName(anon.Target)
		};
		return true;
	}

	private bool TryBuildFaceSpellAction(ConstructedGameState state, int availableMana, out ConstructedAction action)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		ConstructedEntity constructedEntity = (from card in state.Hand
			where card.IsSpell && IsPlayable(card) && card.Cost <= availableMana
			where EstimateDirectDamage(card) > 0
			where RequiresTarget(state, card) ? CanTargetEnemyHero(state, card) : CanUntargetedSpellHitFace(card)
			select card).OrderByDescending(EstimateDirectDamage).ThenBy((ConstructedEntity card) => card.Cost).FirstOrDefault();
		if ((object)constructedEntity == null)
		{
			return false;
		}
		ConstructedEntity constructedEntity2 = (RequiresTarget(state, constructedEntity) ? state.OpponentHero : null);
		action = new ConstructedAction
		{
			Type = (((object)constructedEntity2 == null) ? ConstructedActionType.PlayCard : ConstructedActionType.PlayCardWithTarget),
			SourceEntityId = constructedEntity.EntityId,
			TargetEntityId = constructedEntity2?.EntityId,
			Confidence = 0.82,
			Parameters = BuildTargetedParameters(constructedEntity, constructedEntity2),
			Reason = (((object)constructedEntity2 == null) ? ("后期/敌方低血只走打脸伤害，打出 " + DisplayName(constructedEntity)) : ("后期/敌方低血法术只指向敌方英雄：" + DisplayName(constructedEntity)))
		};
		return true;
	}

	private bool TryBuildTauntAttackAction(ConstructedGameState state, out ConstructedAction action)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		if (!ActiveEnemyBoard(state).Any((ConstructedEntity card) => card.HasTaunt))
		{
			return false;
		}
		return TryBuildAttackAction(state, preferFace: false, out action);
	}

	private bool TryBuildAttackAction(ConstructedGameState state, bool preferFace, out ConstructedAction action, bool allowFaceFallback = false)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		ConstructedEntity[] array = (from card in GetFriendlyAttackers(state).Where((ConstructedEntity attacker) =>
			{
				IConstructedDeckPolicy? deckPolicy = _deckPolicy;
				return deckPolicy == null || !deckPolicy.ShouldDelayAttackForCard(state, attacker);
			})
			orderby card.Attack descending, card.EntityId
			select card).ToArray();
		if (array.Length == 0)
		{
			return false;
		}
		ConstructedEntity[] array2 = ActiveEnemyBoard(state).ToArray();
		ConstructedEntity[] array3 = (from card in array2
			where card.HasTaunt
			orderby EffectiveCombatHealth(card), card.Attack descending
			select card).ToArray();
		if (array3.Length != 0)
		{
			ConstructedEntity target = array3.First();
			ConstructedEntity constructedEntity = (from card in array
				where CanAttackTarget(state, card, target)
				where CanKillDefender(card, target)
				orderby ShouldReserveAttackerForFace(card) ? 1 : 0, Math.Max(0, card.Attack - EffectiveCombatHealth(target))
				select card).FirstOrDefault() ?? (from card in array
				where CanAttackTarget(state, card, target)
				orderby ShouldReserveAttackerForFace(card) ? 1 : 0, card.Attack descending
				select card).FirstOrDefault();
			if ((object)constructedEntity == null)
			{
				return false;
			}
			action = BuildAttackAction(constructedEntity, target, 0.76, "敌方有嘲讽，必须先攻击嘲讽随从 " + DisplayName(target));
			return true;
		}
		if (!preferFace && array2.Length != 0)
		{
			foreach (ConstructedEntity target2 in array2.OrderByDescending(ScoreEnemyMinionThreat).ThenBy((ConstructedEntity card) => EffectiveCombatHealth(card)))
			{
				ConstructedEntity constructedEntity2 = (from card in array
					where !ShouldReserveAttackerForFace(card)
					where CanAttackTarget(state, card, target2)
					where CanKillDefender(card, target2)
					where DeckAllowsVoluntaryTrade(state, card, target2)
					orderby DeckAttackPriority(state, card, target2) descending, CanSurviveCombat(card, target2) descending, Math.Max(0, card.Attack - EffectiveCombatHealth(target2))
					select card).FirstOrDefault();
				if ((object)constructedEntity2 != null)
				{
					action = BuildAttackAction(constructedEntity2, target2, CanSurviveCombat(constructedEntity2, target2) ? 0.79 : 0.68, CanSurviveCombat(constructedEntity2, target2) ? $"优先解场：{DisplayName(constructedEntity2)} 攻击 {DisplayName(target2)} 后仍可存活" : ("我方低血/前期解场：" + DisplayName(constructedEntity2) + " 换掉 " + DisplayName(target2)));
					return true;
				}
			}
			if (!allowFaceFallback)
			{
				return false;
			}
		}
		if ((object)state.OpponentHero == null)
		{
			return false;
		}
		ConstructedEntity constructedEntity3 = (from card in array.Where((ConstructedEntity card) =>
			{
				IConstructedDeckPolicy? deckPolicy = _deckPolicy;
				return deckPolicy == null || !deckPolicy.ShouldHoldFaceAttack(state, card);
			})
			where CanAttackTarget(state, card, state.OpponentHero)
			select card).FirstOrDefault();
		if ((object)constructedEntity3 == null)
		{
			return false;
		}
		action = BuildAttackAction(constructedEntity3, state.OpponentHero, 0.7, "无敌方嘲讽，使用 " + DisplayName(constructedEntity3) + " 攻击敌方英雄");
		return true;
	}

	private bool TryBuildFreshRushAttackAction(ConstructedGameState state, out ConstructedAction action)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		ConstructedEntity[] enemyBoard = ActiveEnemyBoard(state).ToArray();
		if (enemyBoard.Length == 0)
		{
			return false;
		}
		ConstructedAction[] internalAttacks = (from candidate in state.CurrentPlayableActions.Where(IsInternalPlayableAction)
			where candidate.Type == ConstructedActionType.Attack
			select candidate).ToArray();
		HashSet<string> enemyBoardIds = enemyBoard.Select((ConstructedEntity target) => target.EntityId).ToHashSet(StringComparer.OrdinalIgnoreCase);
		string enemyHeroId = state.OpponentHero?.EntityId;
		var anon = (from candidate in (from attacker in GetFriendlyAttackers(state)
				where attacker.Zone == ConstructedZone.FriendlyBoard && attacker.HasRush
				select attacker).Where((ConstructedEntity attacker) =>
			{
				if (IsRushSummonedThisTurn(attacker))
				{
					return true;
				}
				ConstructedAction[] source = internalAttacks.Where((ConstructedAction candidate) => string.Equals(candidate.SourceEntityId, attacker.EntityId, StringComparison.OrdinalIgnoreCase)).ToArray();
				return !attacker.HasCharge && source.Any((ConstructedAction candidate) => enemyBoardIds.Contains(candidate.TargetEntityId ?? "")) && !source.Any((ConstructedAction candidate) => !string.IsNullOrWhiteSpace(enemyHeroId) && string.Equals(candidate.TargetEntityId, enemyHeroId, StringComparison.OrdinalIgnoreCase));
			}).SelectMany((ConstructedEntity attacker) => from target in enemyBoard
				where CanAttackTarget(state, attacker, target)
				select new
				{
					Attacker = attacker,
					Target = target,
					Kills = CanKillDefender(attacker, target),
					Survives = CanSurviveCombat(attacker, target)
				})
			orderby candidate.Kills && candidate.Survives descending, candidate.Kills descending, ScoreEnemyMinionThreat(candidate.Target) descending, candidate.Kills ? Math.Max(0, candidate.Attacker.Attack - EffectiveCombatHealth(candidate.Target)) : 0, candidate.Attacker.Attack descending, candidate.Attacker.EntityId
			select candidate).FirstOrDefault();
		if (anon == null)
		{
			return false;
		}
		action = BuildAttackAction(anon.Attacker, anon.Target, anon.Kills ? 0.94 : 0.9, anon.Kills ? ("新下场突袭随从必须优先解场：" + DisplayName(anon.Attacker) + " 击杀 " + DisplayName(anon.Target)) : ("新下场突袭随从不能攻击英雄，先攻击敌方随从蹭血：" + DisplayName(anon.Attacker) + " 攻击 " + DisplayName(anon.Target)));
		return true;
	}

	private bool TryBuildFaceAttackOnlyAction(ConstructedGameState state, bool highAttackOnly, string reasonPrefix, out ConstructedAction action)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		if ((object)state.OpponentHero == null || ActiveEnemyBoard(state).Any((ConstructedEntity card) => card.HasTaunt))
		{
			return false;
		}
		ConstructedEntity constructedEntity = (from card in (from card in GetFriendlyAttackers(state).Where((ConstructedEntity attacker) =>
				{
					IConstructedDeckPolicy? deckPolicy = _deckPolicy;
					return deckPolicy == null || !deckPolicy.ShouldDelayAttackForCard(state, attacker);
				})
				where !highAttackOnly || ShouldReserveAttackerForFace(card)
				select card).Where((ConstructedEntity card) =>
			{
				IConstructedDeckPolicy? deckPolicy = _deckPolicy;
				return deckPolicy == null || !deckPolicy.ShouldHoldFaceAttack(state, card);
			})
			where CanAttackTarget(state, card, state.OpponentHero)
			orderby card.Attack descending, card.EntityId
			select card).FirstOrDefault();
		if ((object)constructedEntity == null)
		{
			return false;
		}
		action = BuildAttackAction(constructedEntity, state.OpponentHero, highAttackOnly ? 0.82 : 0.68, reasonPrefix + "：" + DisplayName(constructedEntity) + " 攻击敌方英雄");
		return true;
	}

	private bool TryBuildDeckRequiredPreCombatAttackAction(ConstructedGameState state, out ConstructedAction action)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		if (_deckPolicy == null || (object)state.OpponentHero == null || ActiveEnemyBoard(state).Any((ConstructedEntity card) => card.HasTaunt))
		{
			return false;
		}
		ConstructedEntity constructedEntity = (from card in GetFriendlyAttackers(state)
			where _deckPolicy.ShouldAttackBeforePlayingCards(state, card)
			where CanAttackTarget(state, card, state.OpponentHero)
			orderby card.Attack descending, card.EntityId
			select card).FirstOrDefault();
		if ((object)constructedEntity == null)
		{
			return false;
		}
		action = BuildAttackAction(constructedEntity, state.OpponentHero, 0.88, "即将用战吼替换当前武器，先用 " + DisplayName(constructedEntity) + " 消耗武器耐久");
		return true;
	}

	private bool TryBuildFriendlyBuffSpellAction(ConstructedGameState state, int availableMana, out ConstructedAction action)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		var anon = (from card in state.Hand
			where card.IsSpell && IsPlayable(card) && card.Cost <= availableMana
			where RequiresTarget(state, card) && IsFriendlyBuffSpell(state, card)
			select new
			{
				Spell = card,
				Target = SelectFriendlyBuffTarget(state, card)
			} into item
			where (object)item.Target != null
			orderby ScoreFriendlyBuffTarget(item.Target) descending, item.Spell.Cost, ScoreEntity(item.Spell) descending
			select item).FirstOrDefault();
		if ((object)anon?.Target == null)
		{
			return false;
		}
		action = new ConstructedAction
		{
			Type = ConstructedActionType.PlayCardWithTarget,
			SourceEntityId = anon.Spell.EntityId,
			TargetEntityId = anon.Target.EntityId,
			Confidence = 0.72,
			Parameters = BuildTargetedParameters(anon.Spell, anon.Target),
			Reason = "对友方使用增益法术：" + DisplayName(anon.Spell) + " 指向 " + DisplayName(anon.Target)
		};
		return true;
	}

	private bool TryBuildPlayCardAction(ConstructedGameState state, int availableMana, TurnPlan plan, out ConstructedAction action)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		foreach (ConstructedEntity item in SelectCardsToPlay(state, availableMana, plan))
		{
			if (item.Cost > availableMana)
			{
				continue;
			}
			ConstructedEntity constructedEntity = null;
			if (RequiresTarget(state, item))
			{
				if (plan.VeryEarlyTempo && item.IsSpell)
				{
					continue;
				}
				if (item.IsSpell && plan.PreferFace)
				{
					if (!CanTargetEnemyHero(state, item))
					{
						continue;
					}
					constructedEntity = state.OpponentHero;
				}
				else
				{
					if (item.IsSpell && IsFriendlyBuffSpell(state, item))
					{
						constructedEntity = SelectFriendlyBuffTarget(state, item);
					}
					else
					{
						constructedEntity = (item.IsSpell ? SelectSpellRemovalTarget(state, item, EstimateDirectDamage(item), allowPressureTarget: true) : SelectTargetedMinionPlayTarget(state, item));
					}
					if ((object)constructedEntity == null)
					{
						continue;
					}
				}
			}
			ConstructedAction constructedAction = new ConstructedAction
			{
				Type = (((object)constructedEntity == null) ? ConstructedActionType.PlayCard : ConstructedActionType.PlayCardWithTarget),
				SourceEntityId = item.EntityId,
				TargetEntityId = constructedEntity?.EntityId,
				Confidence = (((object)constructedEntity == null) ? 0.68 : 0.66),
				Parameters = BuildTargetedParameters(item, constructedEntity)
			};
			ConstructedAction constructedAction2 = constructedAction;
			string reason;
			if ((object)constructedEntity == null)
			{
				reason = "按当前策略打出 " + DisplayName(item);
			}
			else
			{
				string text;
				if (constructedEntity.Zone == ConstructedZone.Hand)
				{
					text = "按当前策略打出 " + DisplayName(item) + "，并指定手牌目标 " + DisplayName(constructedEntity);
				}
				else
				{
					string text2;
					if (plan.PreferFace && item.IsSpell)
					{
						text2 = "后期/敌方低血法术只指向敌方英雄：" + DisplayName(item);
					}
					else
					{
						bool flag = item.IsSpell;
						if (flag)
						{
							ConstructedZone zone = constructedEntity.Zone;
							bool flag2 = ((zone == ConstructedZone.FriendlyBoard || zone == ConstructedZone.FriendlyHero) ? true : false);
							flag = flag2;
						}
						text2 = (flag ? ("对友方使用增益法术：" + DisplayName(item) + " 指向 " + DisplayName(constructedEntity)) : ("前期/低血使用 " + DisplayName(item) + " 处理目标 " + DisplayName(constructedEntity)));
					}
					text = text2;
				}
				reason = text;
			}
			constructedAction2.Reason = reason;
			action = constructedAction;
			return true;
		}
		return false;
	}

	private bool DeckAllowsVoluntaryTrade(ConstructedGameState state, ConstructedEntity attacker, ConstructedEntity target)
	{
		if (target.HasTaunt || _deckPolicy == null)
		{
			return true;
		}
		return DeckAttackPriority(state, attacker, target) > -2500;
	}

	private int DeckAttackPriority(ConstructedGameState state, ConstructedEntity attacker, ConstructedEntity target)
	{
		return _deckPolicy?.SearchAttackPriority(state, Array.Empty<ConstructedEntity>(), attacker, target) ?? 0;
	}

	private bool TryBuildImmediateGeneralQuestAction(ConstructedGameState state, int availableMana, out ConstructedAction action)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		ConstructedEntity constructedEntity = (from item in (from item in state.Hand.Where(IsPlayable)
				where CanPlayCardWithBoardSpace(state, item)
				where item.Cost <= availableMana
				select item).Where(_generalCardPolicy.IsImmediateQuest)
			where !RequiresTarget(state, item)
			orderby item.Cost, item.EntityId
			select item).FirstOrDefault();
		if ((object)constructedEntity == null)
		{
			return false;
		}
		action = new ConstructedAction
		{
			Type = ConstructedActionType.PlayCard,
			SourceEntityId = constructedEntity.EntityId,
			Confidence = 0.9,
			Parameters = BuildEntityParameters(constructedEntity),
			ExpectedCost = constructedEntity.Cost,
			Reason = "通用任务规则优先打出（CardId→hdt：" + _generalCardPolicy.MappedName(constructedEntity) + "）"
		};
		return true;
	}

	private bool TryBuildLocationAction(ConstructedGameState state, out ConstructedAction action, bool deckPriorityOnly = false, bool beforeFreshRushOnly = false)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		var anon = (from item in (from item in state.CurrentPlayableActions.Where((ConstructedAction item) =>
				{
					ConstructedActionType type = item.Type;
					return (uint)(type - 10) <= 1u;
				})
				select new
				{
					Action = item,
					Source = FindAnyEntityById(state, item.SourceEntityId),
					Target = FindAnyEntityById(state, item.TargetEntityId)
				}).Where(item =>
			{
				ConstructedEntity source = item.Source;
				return (object)source != null && source.IsLocation && source.LocationCooldown <= 0;
			})
			where !beforeFreshRushOnly || (_deckPolicy?.ShouldPrioritizeLocationBeforeFreshRush(state, item.Source, item.Target) ?? false)
			where beforeFreshRushOnly || !deckPriorityOnly || (_deckPolicy?.ShouldPrioritizeLocationBeforeCombat(state, item.Source, item.Target) ?? false)
			select new
			{
				Action = item.Action,
				Source = item.Source,
				Target = item.Target,
				Priority = (_generalCardPolicy.LocationPriority(item.Source) + (_deckPolicy?.LocationPriority(state, item.Source, item.Target) ?? 0)) * 100 + (((object)item.Target != null) ? ScoreTargetedMinionPlayTarget(item.Source, item.Target) : 0)
			} into item
			where item.Priority > 0
			orderby item.Priority descending, item.Source.EntityId
			select item).FirstOrDefault();
		if (anon == null)
		{
			return false;
		}
		action = anon.Action with
		{
			Confidence = 0.76,
			Reason = "激活可用地标（CardId→hdt：" + _generalCardPolicy.MappedName(anon.Source) + "）" + (((object)anon.Target == null) ? "" : ("，目标 " + DisplayName(anon.Target)))
		};
		return true;
	}

	private bool TryBuildForcedImmediateLocationAction(ConstructedGameState state, out ConstructedAction action)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		if (_deckPolicy == null)
		{
			return false;
		}
		var anon = (from item in (from item in state.CurrentPlayableActions.Where((ConstructedAction item) =>
				{
					ConstructedActionType type = item.Type;
					return (uint)(type - 10) <= 1u;
				})
				select new
				{
					Action = item,
					Source = FindAnyEntityById(state, item.SourceEntityId),
					Target = FindAnyEntityById(state, item.TargetEntityId)
				}).Where(item =>
			{
				ConstructedEntity source = item.Source;
				return (object)source != null && source.IsLocation && source.LocationCooldown <= 0;
			})
			where _deckPolicy.ShouldForceLocationImmediately(state, item.Source, item.Target)
			orderby item.Source.EntityId
			select item).FirstOrDefault();
		if (anon == null)
		{
			return false;
		}
		action = anon.Action with
		{
			Confidence = 0.98,
			Reason = "火焰法术结算后立即激活地标（CardId→hdt：" + _generalCardPolicy.MappedName(anon.Source) + "）"
		};
		return true;
	}

	private static bool ShouldPlayMinionBeforeCombat(ConstructedGameState state, int availableMana)
	{
		if (state.FriendlyBoard.Count < 7)
		{
			return state.Hand.Any((ConstructedEntity card) => card.IsMinion && IsPlayable(card) && card.Cost <= availableMana);
		}
		return false;
	}

	private bool TryBuildPlayMinionAction(ConstructedGameState state, int availableMana, TurnPlan plan, out ConstructedAction action)
	{
		action = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		if (_enforceBuiltInBoardCapacityGuard && state.FriendlyBoard.Count >= 7)
		{
			return false;
		}
		foreach (ConstructedEntity item in from card in SelectCardsToPlay(state, availableMana, plan)
			where card.IsMinion
			select card)
		{
			if (item.Cost > availableMana)
			{
				continue;
			}
			ConstructedEntity constructedEntity = null;
			if (RequiresTarget(state, item))
			{
				constructedEntity = SelectTargetedMinionPlayTarget(state, item);
				if ((object)constructedEntity == null)
				{
					continue;
				}
			}
			string text;
			if (plan.VeryEarlyTempo)
			{
				text = "早期优先铺场";
			}
			else
			{
				text = (plan.PreferFace ? "后期先补充可用随从" : "战斗前优先补充场面");
			}
			action = new ConstructedAction
			{
				Type = (((object)constructedEntity == null) ? ConstructedActionType.PlayCard : ConstructedActionType.PlayCardWithTarget),
				SourceEntityId = item.EntityId,
				TargetEntityId = constructedEntity?.EntityId,
				Confidence = 0.74,
				Parameters = BuildTargetedParameters(item, constructedEntity),
				Reason = (((object)constructedEntity == null) ? (text + "，打出随从 " + DisplayName(item)) : ((constructedEntity.Zone == ConstructedZone.Hand) ? $"{text}，打出随从 {DisplayName(item)} 并指定手牌目标 {DisplayName(constructedEntity)}" : $"{text}，打出随从 {DisplayName(item)} 并处理目标 {DisplayName(constructedEntity)}"))
			};
			return true;
		}
		return false;
	}

	private IEnumerable<ConstructedEntity> SelectCardsToPlay(ConstructedGameState state, int availableMana, TurnPlan plan)
	{
		return (from card in (from card in state.Hand.Where(IsPlayable)
				where CanPlayCardWithBoardSpace(state, card)
				where card.Cost <= availableMana
				where !_generalCardPolicy.ShouldDelayCard(state, card)
				select card).Where((ConstructedEntity card) =>
			{
				IConstructedDeckPolicy? deckPolicy = _deckPolicy;
				return deckPolicy == null || !deckPolicy.ShouldDelayCard(state, card);
			})
			where !IsTemporaryManaSpell(card) || ShouldPlayTemporaryManaSpell(state, availableMana, plan)
			where !plan.PreferFace || !card.IsSpell || !RequiresTarget(state, card) || CanTargetEnemyHero(state, card)
			orderby _generalCardPolicy.PlayPriority(state, card) + (_deckPolicy?.PlayPriority(state, card) ?? 0) descending
			select card).ThenBy((ConstructedEntity card) =>
		{
			if (!plan.PreferFace)
			{
				if (!card.IsMinion)
				{
					if (!card.IsSpell)
					{
						return 2;
					}
					return 1;
				}
				return 0;
			}
			return (!card.IsSpell || !CanTargetEnemyHero(state, card)) ? (card.IsMinion ? 1 : 2) : 0;
		}).ThenByDescending((ConstructedEntity card) => card.Cost).ThenByDescending(ScoreEntity);
	}

	private bool CanAttackTarget(ConstructedGameState state, ConstructedEntity attacker, ConstructedEntity? target)
	{
		if ((object)target == null)
		{
			return false;
		}
		if (!ConstructedActionRules.IsTargetAllowed(state, ConstructedActionType.Attack, attacker, target, out string _))
		{
			return false;
		}
		if (target.Zone == ConstructedZone.EnemyHero && IsRushSummonedThisTurn(attacker) && !attacker.HasCharge)
		{
			return false;
		}
		ConstructedAction[] array = (from action in state.CurrentPlayableActions.Where(IsInternalPlayableAction)
			where action.Type == ConstructedActionType.Attack
			select action).ToArray();
		if (array.Length == 0)
		{
			return true;
		}
		return array.Any((ConstructedAction action) => string.Equals(action.SourceEntityId, attacker.EntityId, StringComparison.OrdinalIgnoreCase) && string.Equals(action.TargetEntityId, target.EntityId, StringComparison.OrdinalIgnoreCase));
	}

	private bool CanEventuallyAttackEnemyHero(ConstructedEntity attacker)
	{
		if (!attacker.HasCharge)
		{
			return !IsRushSummonedThisTurn(attacker);
		}
		return true;
	}

	private static bool IsInternalPlayableAction(ConstructedAction action)
	{
		string value;
		bool result = default;
		return (action.Parameters.TryGetValue("unity.internalOption", out value) && bool.TryParse(value, out result)) & result;
	}

	private static IEnumerable<ConstructedEntity> GetFriendlyAttackers(ConstructedGameState state)
	{
		HashSet<string> legalAttackSourceIds = (from action in state.CurrentPlayableActions
			where action.Type == ConstructedActionType.Attack
			select action.SourceEntityId into entityId
			where !string.IsNullOrWhiteSpace(entityId)
			select entityId).ToHashSet(StringComparer.OrdinalIgnoreCase);
		foreach (ConstructedEntity item in state.FriendlyBoard.Where((ConstructedEntity card) => card.Attack > 0 && (card.CanAttack || legalAttackSourceIds.Contains(card.EntityId))))
		{
			yield return item.CanAttack ? item : item with
			{
				CanAttack = true
			};
		}
		ConstructedEntity hero = state.LocalHero;
		if ((object)hero != null)
		{
			bool flag = state.CurrentPlayableActions.Any((ConstructedAction action) => action.Type == ConstructedActionType.Attack && IsInternalPlayableAction(action) && string.Equals(action.SourceEntityId, hero.EntityId, StringComparison.OrdinalIgnoreCase));
			int num = Math.Max(hero.Attack, state.FriendlyWeapon?.Attack ?? 0);
			if ((num <= 0) & flag)
			{
				num = Math.Max(1, state.FriendlyWeapon?.BaseAttack ?? 0);
			}
			if (num > 0 && (hero.CanAttack | flag))
			{
				yield return hero with
				{
					Attack = num,
					CanAttack = true
				};
			}
		}
	}

	private bool TryPlanTauntClearForLethal(ConstructedGameState state, IReadOnlyList<ConstructedEntity> attackers, IReadOnlyList<ConstructedEntity> taunts, out ConstructedAction firstAction, out int remainingFaceDamage)
	{
		firstAction = new ConstructedAction
		{
			Type = ConstructedActionType.NoOp
		};
		remainingFaceDamage = 0;
		if (attackers.Count == 0 || taunts.Count == 0 || attackers.Count >= 31)
		{
			return false;
		}
		int num = (1 << attackers.Count) - 1;
		Dictionary<int, TauntClearPlan> dictionary = new Dictionary<int, TauntClearPlan> { [0] = new TauntClearPlan(-1, -1) };
		for (int i = 0; i < taunts.Count; i++)
		{
			ConstructedEntity taunt = taunts[i];
			Dictionary<int, TauntClearPlan> dictionary2 = new Dictionary<int, TauntClearPlan>();
			foreach (var (num3, tauntClearPlan2) in dictionary)
			{
				int num4 = num & ~num3;
				for (int num5 = num4; num5 > 0; num5 = (num5 - 1) & num4)
				{
					if (CanAttackerSubsetClearTaunt(state, attackers, num5, taunt))
					{
						int key = num3 | num5;
						if (!dictionary2.ContainsKey(key))
						{
							int num6 = tauntClearPlan2.FirstAttackerIndex;
							int firstTauntIndex = tauntClearPlan2.FirstTauntIndex;
							if (num6 < 0)
							{
								num6 = SelectFirstTauntClearAttacker(attackers, num5, taunt);
								firstTauntIndex = i;
							}
							dictionary2[key] = new TauntClearPlan(num6, firstTauntIndex);
						}
					}
				}
			}
			if (dictionary2.Count == 0)
			{
				return false;
			}
			dictionary = dictionary2;
		}
		var anon = (from item in dictionary
			select new
			{
				Key = item.Key,
				Plan = item.Value,
				FaceDamage = (from indexed in attackers.Select((ConstructedEntity attacker2, int index) => new
					{
						attacker = attacker2,
						index = index
					})
					where (item.Key & (1 << indexed.index)) == 0
					where CanEventuallyAttackEnemyHero(indexed.attacker)
					select indexed).Sum(indexed => Math.Max(0, indexed.attacker.Attack)),
				UsedCount = CountSetBits(item.Key),
				ConsumedAttack = (from indexed in attackers.Select((ConstructedEntity attacker2, int index) => new
					{
						attacker = attacker2,
						index = index
					})
					where (item.Key & (1 << indexed.index)) != 0
					select indexed).Sum(indexed => Math.Max(0, indexed.attacker.Attack)),
				HeroUsed = attackers.Select((ConstructedEntity attacker2, int index) => new
				{
					attacker = attacker2,
					index = index
				}).Any(indexed => (item.Key & (1 << indexed.index)) != 0 && indexed.attacker.Zone == ConstructedZone.FriendlyHero)
			} into item
			orderby item.FaceDamage descending, item.UsedCount, item.ConsumedAttack, item.HeroUsed
			select item).First();
		if (anon.Plan.FirstAttackerIndex < 0 || anon.Plan.FirstTauntIndex < 0)
		{
			return false;
		}
		ConstructedEntity attacker = attackers[anon.Plan.FirstAttackerIndex];
		ConstructedEntity constructedEntity = taunts[anon.Plan.FirstTauntIndex];
		firstAction = BuildAttackAction(attacker, constructedEntity, 0.93, "按最省打脸伤害的组合清理敌方嘲讽 " + DisplayName(constructedEntity));
		remainingFaceDamage = anon.FaceDamage;
		return true;
	}

	private bool CanAttackerSubsetClearTaunt(ConstructedGameState state, IReadOnlyList<ConstructedEntity> attackers, int subset, ConstructedEntity taunt)
	{
		if (taunt.HasImmune)
		{
			return false;
		}
		int num = 0;
		int num2 = int.MaxValue;
		int num3 = 0;
		for (int i = 0; i < attackers.Count; i++)
		{
			if ((subset & (1 << i)) != 0)
			{
				ConstructedEntity constructedEntity = attackers[i];
				if (!CanAttackTarget(state, constructedEntity, taunt))
				{
					return false;
				}
				int num4 = Math.Max(0, constructedEntity.Attack);
				num += num4;
				num2 = Math.Min(num2, num4);
				num3++;
			}
		}
		int num5 = Math.Max(1, taunt.Health);
		if (!taunt.HasDivineShield)
		{
			return num >= num5;
		}
		if (num3 >= 2)
		{
			return num - num2 >= num5;
		}
		return false;
	}

	private static int SelectFirstTauntClearAttacker(IReadOnlyList<ConstructedEntity> attackers, int subset, ConstructedEntity taunt)
	{
		return (from item in attackers.Select((ConstructedEntity attacker, int index) => new { attacker, index })
			where (subset & (1 << item.index)) != 0
			orderby Math.Max(0, item.attacker.Attack), item.attacker.Zone == ConstructedZone.FriendlyHero, item.attacker.EntityId
			select item.index).First();
	}

	private static int CountSetBits(int value)
	{
		int num = 0;
		while (value != 0)
		{
			value &= value - 1;
			num++;
		}
		return num;
	}

	private static bool HasOpponentVisibleLethal(ConstructedGameState state, out int damageAfterTaunts)
	{
		int num = Math.Max(1, state.HeroHealth + state.HeroArmor);
		List<OpponentAttackThreat> list = (from card in state.EnemyBoard
			where card.Attack > 0
			select new OpponentAttackThreat(card.EntityId, Math.Max(0, card.Attack))).ToList();
		int num2 = Math.Max(Math.Max(0, state.OpponentHero?.Attack ?? 0), Math.Max(0, state.EnemyWeapon?.Attack ?? 0));
		if (num2 > 0)
		{
			list.Add(new OpponentAttackThreat(state.OpponentHero?.EntityId ?? "enemyHero", num2));
		}
		damageAfterTaunts = 0;
		if (list.Count == 0)
		{
			return false;
		}
		ConstructedEntity[] defenders = (from card in state.FriendlyBoard
			where card.HasTaunt
			orderby Math.Max(1, card.Health), card.EntityId
			select card).ToArray();
		if (!TryFindMaximumRemainingAttackDamage(list.Select((OpponentAttackThreat attacker) => attacker.Attack).ToArray(), defenders, out damageAfterTaunts))
		{
			return false;
		}
		return damageAfterTaunts >= num;
	}

	private static bool TryFindMaximumRemainingAttackDamage(IReadOnlyList<int> attacks, IReadOnlyList<ConstructedEntity> defenders, out int remainingDamage)
	{
		remainingDamage = 0;
		if (attacks.Count >= 31)
		{
			return false;
		}
		if (defenders.Count == 0)
		{
			remainingDamage = attacks.Sum((int attack) => Math.Max(0, attack));
			return true;
		}
		int num = (1 << attacks.Count) - 1;
		HashSet<int> hashSet = new HashSet<int> { 0 };
		foreach (ConstructedEntity defender in defenders)
		{
			HashSet<int> hashSet2 = new HashSet<int>();
			foreach (int item in hashSet)
			{
				int num2 = num & ~item;
				for (int num3 = num2; num3 > 0; num3 = (num3 - 1) & num2)
				{
					if (CanAttackValuesClearDefender(attacks, num3, defender))
					{
						hashSet2.Add(item | num3);
					}
				}
			}
			if (hashSet2.Count == 0)
			{
				return false;
			}
			hashSet = hashSet2;
		}
		remainingDamage = hashSet.Max((int usedMask) => (from item in attacks.Select((int attack, int index) => new { attack, index })
			where (usedMask & (1 << item.index)) == 0
			select item).Sum(item => Math.Max(0, item.attack)));
		return true;
	}

	private static bool CanAttackValuesClearDefender(IReadOnlyList<int> attacks, int subset, ConstructedEntity defender)
	{
		if (defender.HasImmune)
		{
			return false;
		}
		int num = 0;
		int num2 = int.MaxValue;
		int num3 = 0;
		for (int i = 0; i < attacks.Count; i++)
		{
			if ((subset & (1 << i)) != 0)
			{
				int num4 = Math.Max(0, attacks[i]);
				num += num4;
				num2 = Math.Min(num2, num4);
				num3++;
			}
		}
		int num5 = Math.Max(1, defender.Health);
		if (!defender.HasDivineShield)
		{
			return num >= num5;
		}
		if (num3 >= 2)
		{
			return num - num2 >= num5;
		}
		return false;
	}

	private bool HasLocalVisibleLethalPotential(ConstructedGameState state, out int potentialDamage)
	{
		potentialDamage = 0;
		int num = Math.Max(1, state.OpponentHealth + state.OpponentArmor);
		int availableMana = EstimateNextLocalTurnMana(state);
		int num2 = EstimatePotentialFaceDamage(state, availableMana);
		List<ConstructedEntity> source = (from attacker in GetPotentialFriendlyAttackers(state)
			orderby attacker.Attack descending, attacker.EntityId
			select attacker).ToList();
		ConstructedEntity[] array = (from card in ActiveEnemyBoard(state)
			where card.HasTaunt
			orderby EffectiveCombatHealth(card), card.Attack descending
			select card).ToArray();
		if (array.Length == 0)
		{
			potentialDamage = source.Sum((ConstructedEntity attacker) => Math.Max(0, attacker.Attack)) + num2;
			return potentialDamage >= num;
		}
		List<ConstructedEntity> list = source.ToList();
		ConstructedEntity[] array2 = array;
		foreach (ConstructedEntity taunt in array2)
		{
			ConstructedEntity constructedEntity = (from attacker in list
				where CanKillDefender(attacker, taunt)
				orderby Math.Max(0, attacker.Attack - EffectiveCombatHealth(taunt))
				select attacker).FirstOrDefault();
			if ((object)constructedEntity != null)
			{
				list.Remove(constructedEntity);
				continue;
			}
			int num4 = 0;
			List<ConstructedEntity> list2 = new List<ConstructedEntity>();
			foreach (ConstructedEntity item in list.OrderByDescending((ConstructedEntity attacker) => attacker.Attack))
			{
				list2.Add(item);
				num4 += Math.Max(0, item.Attack);
				if (num4 >= EffectiveCombatHealth(taunt))
				{
					break;
				}
			}
			if (num4 < EffectiveCombatHealth(taunt))
			{
				potentialDamage = num2;
				return potentialDamage >= num;
			}
			foreach (ConstructedEntity item2 in list2)
			{
				list.Remove(item2);
			}
		}
		potentialDamage = list.Sum((ConstructedEntity attacker) => Math.Max(0, attacker.Attack)) + num2;
		return potentialDamage >= num;
	}

	private static int EstimateNextLocalTurnMana(ConstructedGameState state)
	{
		return Math.Clamp(Math.Max(state.ManaTotal, ReadTagInt(state, "unity.turnStart.maxResources")) + 1, 0, 10);
	}

	private static IEnumerable<ConstructedEntity> GetPotentialFriendlyAttackers(ConstructedGameState state)
	{
		foreach (ConstructedEntity item in state.FriendlyBoard.Where((ConstructedEntity card) => card.Attack > 0))
		{
			yield return item;
		}
		int num = Math.Max(Math.Max(0, state.LocalHero?.Attack ?? 0), Math.Max(0, state.FriendlyWeapon?.Attack ?? 0));
		if (num > 0)
		{
			yield return ((object)state.LocalHero == null) ? new ConstructedEntity
			{
				EntityId = "localHero",
				Name = "我方英雄",
				Zone = ConstructedZone.FriendlyHero,
				Attack = num,
				Health = Math.Max(1, state.HeroHealth)
			} : state.LocalHero with
			{
				Attack = num
			};
		}
	}

	private static int EstimatePotentialFaceDamage(ConstructedGameState state, int availableMana)
	{
		return ((IEnumerable<ConstructedEntity>)SelectBestFaceDamageSpellPlan(from card in state.Hand
			where card.IsSpell && IsPotentiallyPlayableNextTurn(card) && card.Cost <= availableMana
			where RequiresTarget(state, card) ? CanTargetEnemyHero(state, card) : CanUntargetedSpellHitFace(card)
			select card, availableMana)).Sum((Func<ConstructedEntity, int>)EstimateDirectDamage);
	}

	private int EstimatePlayableFaceDamage(ConstructedGameState state, int availableMana)
	{
		return ((IEnumerable<ConstructedEntity>)SelectBestPlayableFaceDamageCardPlan(state, availableMana)).Sum((Func<ConstructedEntity, int>)EstimateDirectDamage);
	}

	private IReadOnlyList<ConstructedEntity> SelectBestPlayableFaceDamageCardPlan(ConstructedGameState state, int availableMana)
	{
		return SelectBestFaceDamageSpellPlan(PlayableFaceDamageCards(state, availableMana), availableMana);
	}

	private static IReadOnlyList<ConstructedEntity> SelectBestFaceDamageSpellPlan(IEnumerable<ConstructedEntity> candidates, int availableMana)
	{
		int mana = Math.Max(0, availableMana);
		ConstructedEntity[] array = (from card in candidates
			where card.Cost >= 0 && card.Cost <= mana
			where EstimateDirectDamage(card) > 0
			select card).Take(63).ToArray();
		if (array.Length == 0)
		{
			return Array.Empty<ConstructedEntity>();
		}
		int[] array2 = new int[mana + 1];
		ulong[] array3 = new ulong[mana + 1];
		for (int num = 0; num < array.Length; num++)
		{
			ConstructedEntity constructedEntity = array[num];
			int num2 = EstimateDirectDamage(constructedEntity);
			int num3 = Math.Max(0, constructedEntity.Cost);
			ulong num4 = (ulong)(1L << num);
			for (int num5 = mana; num5 >= num3; num5--)
			{
				int num6 = array2[num5 - num3] + num2;
				if (num6 > array2[num5])
				{
					array2[num5] = num6;
					array3[num5] = array3[num5 - num3] | num4;
				}
			}
		}
		ulong selectedMask = array3[mana];
		return (from item in array.Select((ConstructedEntity spell, int index) => new { spell, index })
			where (selectedMask & (ulong)(1L << item.index)) != 0
			select item.spell).ToArray();
	}

	private IEnumerable<ConstructedEntity> PlayableFaceDamageCards(ConstructedGameState state, int availableMana)
	{
		return (from card in state.Hand
			where IsPlayable(card) && card.Cost <= availableMana
			where CanPlayCardWithBoardSpace(state, card)
			where EstimateDirectDamage(card) > 0
			select card).Where((ConstructedEntity card) =>
		{
			if (RequiresTarget(state, card))
			{
				return CanDirectDamageCardTargetEnemyHero(state, card);
			}
			return card.IsSpell && CanUntargetedSpellHitFace(card);
		});
	}

	private static bool CanDirectDamageCardTargetEnemyHero(ConstructedGameState state, ConstructedEntity card)
	{
		ConstructedEntity opponentHero = state.OpponentHero;
		if ((object)opponentHero == null || EstimateDirectDamage(card) <= 0)
		{
			return false;
		}
		ConstructedActionType actionType = (card.IsHeroPower ? ConstructedActionType.UseHeroPowerWithTarget : ConstructedActionType.PlayCardWithTarget);
		if (state.CurrentPlayableActions.Any((ConstructedAction action) => action.Type == actionType && string.Equals(action.SourceEntityId, card.EntityId, StringComparison.OrdinalIgnoreCase) && string.Equals(action.TargetEntityId, opponentHero.EntityId, StringComparison.OrdinalIgnoreCase)))
		{
			return IsLegalTarget(state, card.EntityId, actionType, opponentHero.EntityId);
		}
		return false;
	}

	private static bool CanKillDefender(ConstructedEntity attacker, ConstructedEntity defender)
	{
		if (attacker.Attack > 0 && !defender.HasImmune && !defender.HasDivineShield)
		{
			return attacker.Attack >= EffectiveCombatHealth(defender);
		}
		return false;
	}

	private static bool CanSurviveCombat(ConstructedEntity attacker, ConstructedEntity defender)
	{
		if (!attacker.HasDivineShield)
		{
			return attacker.Health > Math.Max(0, defender.Attack);
		}
		return true;
	}

	private static bool IsProfitableTrade(ConstructedEntity attacker, ConstructedEntity target)
	{
		if (!CanKillDefender(attacker, target) || CanSurviveCombat(attacker, target))
		{
			return false;
		}
		int num = Math.Max(1, attacker.Cost);
		int num2 = Math.Max(1, target.Cost);
		bool num3 = attacker.Attack <= 2 && attacker.Health <= 2 && target.Attack >= attacker.Attack + 2;
		bool flag = num2 >= num + 2;
		bool flag2 = ScoreEnemyMinionThreat(target) >= EstimateFriendlyTradeCost(attacker) + 14 && target.Attack >= Math.Max(3, attacker.Attack + 1);
		bool flag3 = attacker.Attack + EffectiveCombatHealth(attacker) < target.Attack + EffectiveCombatHealth(target);
		if (!(num3 | flag3 | flag | flag2))
		{
			if (target.HasTaunt && target.Attack >= 3)
			{
				return num2 >= num + 1;
			}
			return false;
		}
		return true;
	}

	private static bool IsProfitableSpellRemoval(ConstructedEntity spell, int damage, ConstructedEntity target)
	{
		if (!CanSpellKill(damage, target))
		{
			return false;
		}
		int num = Math.Max(0, spell.Cost);
		int num2 = Math.Max(1, target.Cost);
		if (target.Attack < 3 && num2 < num + 2 && ScoreEnemyMinionThreat(target) < num * 12 + 18)
		{
			return target.HasTaunt;
		}
		return true;
	}

	private static int EstimateFriendlyTradeCost(ConstructedEntity entity)
	{
		return Math.Max(1, entity.Cost) * 8 + Math.Max(0, entity.Attack) * 3 + EffectiveCombatHealth(entity) * 2 + (entity.HasTaunt ? 8 : 0) + (entity.HasDivineShield ? 10 : 0);
	}

	private static bool ShouldReserveAttackerForFace(ConstructedEntity attacker)
	{
		return attacker.Attack > 6;
	}

	private static bool IsDamaged(ConstructedEntity entity)
	{
		if (entity.Damage <= 0)
		{
			string text = ReadTag(entity, "damage");
			if (text != null && text.Length > 0 && int.TryParse(text, out var result))
			{
				return result > 0;
			}
			return false;
		}
		return true;
	}

	private static int EffectiveCombatHealth(ConstructedEntity entity)
	{
		return Math.Max(1, entity.Health) + (entity.HasDivineShield ? 1 : 0);
	}

	private static int ScoreEnemyMinionThreat(ConstructedEntity entity)
	{
		return entity.Attack * 4 + EffectiveCombatHealth(entity) + (entity.HasTaunt ? 30 : 0) + (entity.HasDivineShield ? 8 : 0) + ((entity.HasRush || entity.HasCharge) ? 5 : 0);
	}

	private static ConstructedAction BuildAttackAction(ConstructedEntity attacker, ConstructedEntity? target, double confidence, string reason)
	{
		return new ConstructedAction
		{
			Type = ConstructedActionType.Attack,
			SourceEntityId = attacker.EntityId,
			TargetEntityId = target?.EntityId,
			Confidence = confidence,
			Parameters = BuildTargetedParameters(attacker, target),
			Reason = reason
		};
	}

	private ConstructedEntity? SelectSpellTarget(ConstructedGameState state, ConstructedEntity source, bool preferFace)
	{
		ConstructedActionType actionType = (source.IsHeroPower ? ConstructedActionType.UseHeroPowerWithTarget : ConstructedActionType.PlayCardWithTarget);
		if (preferFace && (object)state.OpponentHero != null && IsLegalTarget(state, source.EntityId, actionType, state.OpponentHero.EntityId))
		{
			return state.OpponentHero;
		}
		ConstructedEntity? constructedEntity = (from card in ActiveEnemyBoard(state)
			where IsLegalTarget(state, source.EntityId, actionType, card.EntityId)
			where card.HasTaunt
			orderby card.Health
			select card).FirstOrDefault();
		if ((object)constructedEntity == null)
		{
			constructedEntity = (from card in ActiveEnemyBoard(state)
				where IsLegalTarget(state, source.EntityId, actionType, card.EntityId)
				orderby card.Attack descending, card.Health
				select card).FirstOrDefault();
			if ((object)constructedEntity == null)
			{
				if ((object)state.OpponentHero == null || !IsLegalTarget(state, source.EntityId, actionType, state.OpponentHero.EntityId))
				{
					return null;
				}
				constructedEntity = state.OpponentHero;
			}
		}
		return constructedEntity;
	}

	private ConstructedEntity? SelectTargetedMinionPlayTarget(ConstructedGameState state, ConstructedEntity source)
	{
		HashSet<string> legalTargetIds = GetLegalTargetIds(state, source.EntityId, ConstructedActionType.PlayCardWithTarget);
		if (legalTargetIds.Count > 0)
		{
			return (from id in legalTargetIds
				select FindAnyEntityById(state, id) into target
				where (object)target != null
				select (target) into target
				where IsLegalTarget(state, source.EntityId, ConstructedActionType.PlayCardWithTarget, target.EntityId)
				select new
				{
					Target = target,
					DeckPriority = (_deckPolicy?.TargetedPlayPriority(state, source, target) ?? 0)
				} into candidate
				where candidate.DeckPriority >= 0
				orderby candidate.DeckPriority descending, ScoreTargetedMinionPlayTarget(source, candidate.Target) descending, string.Equals(candidate.Target.EntityId, source.EntityId, StringComparison.OrdinalIgnoreCase) ? 1 : 0, candidate.Target.EntityId
				select candidate.Target).FirstOrDefault();
		}
		if (state.CurrentPlayableActions.Count > 0)
		{
			return null;
		}
		return SelectSpellTarget(state, source, preferFace: false);
	}

	private static int ScoreTargetedMinionPlayTarget(ConstructedEntity source, ConstructedEntity target)
	{
		string text = CardRulesText(source);
		bool flag = ContainsAnyText(text, "手牌", "hand");
		bool flag2 = ContainsDamageText(text) || ContainsAnyText(text, "消灭", "摧毁", "destroy", "沉默", "silence");
		bool flag3 = ContainsAnyText(text, "友方", "你的", "获得", "赋予", "friendly", "your ", "gain", "give");
		int num = (string.Equals(target.EntityId, source.EntityId, StringComparison.OrdinalIgnoreCase) ? (-250) : 0);
		return target.Zone switch
		{
			ConstructedZone.Hand => (flag ? 10000 : 8000) + (target.IsMinion ? 600 : 0) + ScoreEntity(target) + num, 
			ConstructedZone.FriendlyBoard => (flag3 ? 7000 : 3500) + ScoreFriendlyBuffTarget(target), 
			ConstructedZone.EnemyBoard => (flag2 ? 7500 : 2500) + ScoreEnemyMinionThreat(target), 
			ConstructedZone.FriendlyHero => flag3 ? 3000 : 900, 
			ConstructedZone.EnemyHero => flag2 ? 4500 : 700, 
			_ => 0, 
		};
	}

	private ConstructedEntity? SelectFriendlyBuffTarget(ConstructedGameState state, ConstructedEntity spell)
	{
		HashSet<string> legalTargets = GetLegalTargetIds(state, spell.EntityId, ConstructedActionType.PlayCardWithTarget);
		ConstructedEntity constructedEntity = (from card in state.FriendlyBoard
			where !string.IsNullOrWhiteSpace(card.EntityId)
			where legalTargets.Count == 0 || legalTargets.Contains(card.EntityId)
			where IsLegalTarget(state, spell.EntityId, ConstructedActionType.PlayCardWithTarget, card.EntityId)
			where !IsPredictedDeadTarget(state, card)
			select card).OrderByDescending(ScoreFriendlyBuffTarget).ThenBy((ConstructedEntity card) => card.EntityId).FirstOrDefault();
		if ((object)constructedEntity != null)
		{
			return constructedEntity;
		}
		string text = CardRulesText(spell);
		if ((object)state.LocalHero != null && !IsMinionOnlySpell(text) && (legalTargets.Count == 0 || legalTargets.Contains(state.LocalHero.EntityId)) && IsLegalTarget(state, spell.EntityId, ConstructedActionType.PlayCardWithTarget, state.LocalHero.EntityId))
		{
			return state.LocalHero;
		}
		return null;
	}

	private ConstructedEntity? SelectSpellRemovalTarget(ConstructedGameState state, ConstructedEntity spell, int damage, bool allowPressureTarget = false)
	{
		if (!ActiveEnemyBoard(state).Any() || !CanTargetEnemyMinion(state, spell))
		{
			return null;
		}
		HashSet<string> legalTargets = GetLegalTargetIds(state, spell.EntityId, ConstructedActionType.PlayCardWithTarget);
		return (from card in ActiveEnemyBoard(state)
			where !string.IsNullOrWhiteSpace(card.EntityId)
			where legalTargets.Count == 0 || legalTargets.Contains(card.EntityId)
			select new
			{
				Entity = card,
				Kill = CanSpellKill(damage, card),
				Threat = ScoreEnemyMinionThreat(card),
				Overkill = Math.Max(0, damage - EffectiveCombatHealth(card)),
				DeckPriority = (_deckPolicy?.SpellRemovalPriority(state, spell, card) ?? 0)
			} into item
			where (item.Kill | allowPressureTarget) || item.Entity.HasTaunt || item.Entity.Attack >= 3 || item.DeckPriority > 0
			orderby item.DeckPriority descending, item.Kill descending, (!item.Entity.HasTaunt) ? 1 : 0, item.Threat descending, item.Overkill
			select item).FirstOrDefault()?.Entity;
	}

	private static bool CanSpellKill(int damage, ConstructedEntity target)
	{
		if (damage > 0 && !target.HasImmune && !target.HasDivineShield)
		{
			return damage >= EffectiveCombatHealth(target);
		}
		return false;
	}

	private static bool CanTargetEnemyMinion(ConstructedGameState state, ConstructedEntity spell)
	{
		if (!spell.IsSpell || !RequiresTarget(state, spell))
		{
			return false;
		}
		HashSet<string> legalTargets = GetLegalTargetIds(state, spell.EntityId, ConstructedActionType.PlayCardWithTarget);
		if (legalTargets.Count > 0)
		{
			return state.EnemyBoard.Any((ConstructedEntity card) => legalTargets.Contains(card.EntityId) && IsLegalTarget(state, spell.EntityId, ConstructedActionType.PlayCardWithTarget, card.EntityId));
		}
		string text = CardRulesText(spell);
		if (!ContainsAnyText(text, "友方", "friendly") && (ContainsDamageText(text) || ContainsAnyText(text, "随从", "minion", "敌人", "enemy", "角色", "character")))
		{
			return state.EnemyBoard.Any((ConstructedEntity card) => IsLegalTarget(state, spell.EntityId, ConstructedActionType.PlayCardWithTarget, card.EntityId));
		}
		return false;
	}

	private static bool CanTargetEnemyHero(ConstructedGameState state, ConstructedEntity spell)
	{
		if ((object)state.OpponentHero == null || !spell.IsSpell || !RequiresTarget(state, spell) || EstimateDirectDamage(spell) <= 0)
		{
			return false;
		}
		HashSet<string> legalTargetIds = GetLegalTargetIds(state, spell.EntityId, ConstructedActionType.PlayCardWithTarget);
		if (legalTargetIds.Count > 0)
		{
			if (legalTargetIds.Contains(state.OpponentHero.EntityId))
			{
				return IsLegalTarget(state, spell.EntityId, ConstructedActionType.PlayCardWithTarget, state.OpponentHero.EntityId);
			}
			return false;
		}
		string text = CardRulesText(spell);
		if (IsMinionOnlySpell(text) || IsBoardOnlySpellText(text))
		{
			return false;
		}
		if (ContainsDamageText(text) || ContainsAnyText(text, "敌方英雄", "enemy hero", "敌人", "enemy", "角色", "character"))
		{
			return IsLegalTarget(state, spell.EntityId, ConstructedActionType.PlayCardWithTarget, state.OpponentHero.EntityId);
		}
		return false;
	}

	private static bool IsFriendlyBuffSpell(ConstructedGameState state, ConstructedEntity spell)
	{
		if (!spell.IsSpell || IsTemporaryManaSpell(spell) || !RequiresTarget(state, spell))
		{
			return false;
		}
		HashSet<string> legalTargets = GetLegalTargetIds(state, spell.EntityId, ConstructedActionType.PlayCardWithTarget);
		bool num;
		if (legalTargets.Count != 0)
		{
			if (!state.FriendlyBoard.Any((ConstructedEntity card) => legalTargets.Contains(card.EntityId) && IsLegalTarget(state, spell.EntityId, ConstructedActionType.PlayCardWithTarget, card.EntityId)))
			{
				if ((object)state.LocalHero != null && legalTargets.Contains(state.LocalHero.EntityId))
				{
					num = IsLegalTarget(state, spell.EntityId, ConstructedActionType.PlayCardWithTarget, state.LocalHero.EntityId);
					goto IL_013c;
				}
				goto IL_013e;
			}
		}
		else if (!state.FriendlyBoard.Any((ConstructedEntity card) => IsLegalTarget(state, spell.EntityId, ConstructedActionType.PlayCardWithTarget, card.EntityId)))
		{
			if ((object)state.LocalHero != null)
			{
				num = IsLegalTarget(state, spell.EntityId, ConstructedActionType.PlayCardWithTarget, state.LocalHero.EntityId);
				goto IL_013c;
			}
			goto IL_013e;
		}
		goto IL_0140;
		IL_013e:
		return false;
		IL_013c:
		if (!num)
		{
			goto IL_013e;
		}
		goto IL_0140;
		IL_0140:
		string text = CardRulesText(spell);
		if (ContainsAnyText(text, "造成", "伤害", "damage", "消灭", "摧毁", "destroy", "沉默", "silence", "变形", "transform", "返回", "return "))
		{
			return false;
		}
		if (!ContainsAnyText(text, "+", "获得", "赋予", "使一个友方", "友方随从", "你的随从", "你的英雄", "攻击力", "生命值", "圣盾", "嘲讽", "突袭", "冲锋", "风怒", "吸血", "免疫", "gain", "give", "attack", "health", "divine shield", "taunt", "rush", "charge", "windfury", "lifesteal", "immune"))
		{
			if (EstimateDirectDamage(spell) <= 0 && legalTargets.Count > 0)
			{
				return state.FriendlyBoard.Any((ConstructedEntity card) => legalTargets.Contains(card.EntityId));
			}
			return false;
		}
		return true;
	}

	private static bool CanUntargetedSpellHitFace(ConstructedEntity spell)
	{
		if (!spell.IsSpell || EstimateDirectDamage(spell) <= 0)
		{
			return false;
		}
		string text = CardRulesText(spell);
		if (!IsBoardOnlySpellText(text) && !IsMinionOnlySpell(text))
		{
			return ContainsAnyText(text, "敌人", "enemy", "敌方英雄", "enemy hero", "英雄", "hero");
		}
		return false;
	}

	private static bool IsBoardRemovalSpell(ConstructedEntity spell)
	{
		if (!spell.IsSpell)
		{
			return false;
		}
		string text = CardRulesText(spell);
		if (ContainsDamageText(text))
		{
			if (!ContainsAnyText(text, "所有随从", "全体随从", "all minions", "随机", "random"))
			{
				return ContainsAnyText(text, "敌方随从", "enemy minions", "敌人", "enemy");
			}
			return true;
		}
		return false;
	}

	private ConstructedEntity? SelectHeroPowerTarget(ConstructedGameState state)
	{
		return (from card in ActiveEnemyBoard(state)
			orderby card.Health, card.Attack descending
			select card).FirstOrDefault() ?? state.OpponentHero;
	}

	private ConstructedAction? FindLegalHeroPower(ConstructedGameState state, int availableMana)
	{
		ConstructedAction[] array = (from action in state.CurrentPlayableActions.Where((ConstructedAction action) =>
			{
				ConstructedActionType type = action.Type;
				return (uint)(type - 8) <= 1u;
			})
			where ResolveActionCost(state, action, 2) <= availableMana
			where action.Type != ConstructedActionType.UseHeroPowerWithTarget || IsLegalTarget(state, action.SourceEntityId ?? "", action.Type, action.TargetEntityId ?? "")
			select action).ToArray();
		if (array.Length == 0)
		{
			return null;
		}
		HeroPowerKind heroPowerKind = ResolveHeroPowerKind(state);
		if (heroPowerKind == HeroPowerKind.Summon && state.FriendlyBoard.Count >= 7)
		{
			return null;
		}
		if ((heroPowerKind == HeroPowerKind.Direct || heroPowerKind == HeroPowerKind.Summon) ? true : false)
		{
			return array.FirstOrDefault((ConstructedAction action) => action.Type == ConstructedActionType.UseHeroPower) ?? PickHeroPowerTargetAction(state, array, EnemyHeroPowerTargets(state), heroPowerKind == HeroPowerKind.Direct);
		}
		return heroPowerKind switch
		{
			HeroPowerKind.PreferEnemyTarget => PickHeroPowerTargetAction(state, array, EnemyHeroPowerTargets(state), fallbackToAnyTarget: true) ?? array.FirstOrDefault((ConstructedAction action) => action.Type == ConstructedActionType.UseHeroPower), 
			HeroPowerKind.PreferFriendlyTarget => PickHeroPowerTargetAction(state, array, FriendlyHeroPowerTargets(state), fallbackToAnyTarget: true) ?? array.FirstOrDefault((ConstructedAction action) => action.Type == ConstructedActionType.UseHeroPower), 
			_ => (from action in array
				where action.Type == ConstructedActionType.UseHeroPowerWithTarget
				orderby ScoreHeroPowerTarget(state, action.TargetEntityId)
				select action).FirstOrDefault() ?? array.FirstOrDefault((ConstructedAction action) => action.Type == ConstructedActionType.UseHeroPower), 
		};
	}

	private ConstructedAction BuildHeroPowerAction(ConstructedGameState state, ConstructedAction heroPower, double confidence, string reasonPrefix)
	{
		ConstructedEntity constructedEntity = ((heroPower.Type == ConstructedActionType.UseHeroPowerWithTarget) ? (FindAnyEntityById(state, heroPower.TargetEntityId) ?? SelectHeroPowerTarget(state)) : null);
		return new ConstructedAction
		{
			Type = heroPower.Type,
			SourceEntityId = heroPower.SourceEntityId,
			TargetEntityId = ((heroPower.Type != ConstructedActionType.UseHeroPowerWithTarget) ? null : (constructedEntity?.EntityId ?? heroPower.TargetEntityId)),
			Confidence = confidence,
			Parameters = BuildActionParameters(heroPower, constructedEntity),
			Reason = ((heroPower.Type == ConstructedActionType.UseHeroPower) ? reasonPrefix : (reasonPrefix + "，指向 " + DisplayName(constructedEntity)))
		};
	}

	private ConstructedAction? PickHeroPowerTargetAction(ConstructedGameState state, IReadOnlyList<ConstructedAction> candidates, IEnumerable<ConstructedEntity> preferredTargets, bool fallbackToAnyTarget)
	{
		foreach (ConstructedEntity target in preferredTargets)
		{
			ConstructedAction constructedAction = candidates.FirstOrDefault((ConstructedAction action) => action.Type == ConstructedActionType.UseHeroPowerWithTarget && string.Equals(action.TargetEntityId, target.EntityId, StringComparison.OrdinalIgnoreCase) && IsLegalTarget(state, action.SourceEntityId ?? "", action.Type, target.EntityId));
			if ((object)constructedAction != null)
			{
				return constructedAction;
			}
		}
		if (!fallbackToAnyTarget)
		{
			return null;
		}
		return (from action in candidates
			where action.Type == ConstructedActionType.UseHeroPowerWithTarget
			where IsLegalTarget(state, action.SourceEntityId ?? "", action.Type, action.TargetEntityId ?? "")
			where !IsPredictedDeadTarget(state, FindAnyEntityById(state, action.TargetEntityId))
			orderby ScoreHeroPowerTarget(state, action.TargetEntityId)
			select action).FirstOrDefault();
	}

	private IEnumerable<ConstructedEntity> EnemyHeroPowerTargets(ConstructedGameState state)
	{
		foreach (ConstructedEntity item in from card in ActiveEnemyBoard(state)
			orderby (!card.HasTaunt) ? 1 : 0, EffectiveCombatHealth(card), card.Attack descending
			select card)
		{
			yield return item;
		}
		if ((object)state.OpponentHero != null)
		{
			yield return state.OpponentHero;
		}
	}

	private static IEnumerable<ConstructedEntity> FriendlyHeroPowerTargets(ConstructedGameState state)
	{
		foreach (ConstructedEntity item in from card in state.FriendlyBoard.Where(IsDamaged)
			orderby card.Attack descending, EffectiveCombatHealth(card)
			select card)
		{
			yield return item;
		}
		if ((object)state.LocalHero != null && state.HeroHealth + state.HeroArmor < 30)
		{
			yield return state.LocalHero;
		}
		foreach (ConstructedEntity item2 in from card in state.FriendlyBoard
			where !IsDamaged(card)
			orderby ScoreEntity(card) descending
			select card)
		{
			yield return item2;
		}
		if ((object)state.LocalHero != null)
		{
			yield return state.LocalHero;
		}
	}

	private static HeroPowerKind ResolveHeroPowerKind(ConstructedGameState state)
	{
		string text = $"{state.LocalPlayerClass} {state.LocalHero?.Name} {state.LocalHero?.CardId} {state.LocalHeroPower?.Name} {state.LocalHeroPower?.CardId}";
		if (ContainsAnyText(text, "MAGE", "HERO_08", "法师", "火焰冲击", "Fireblast"))
		{
			return HeroPowerKind.PreferEnemyTarget;
		}
		if (ContainsAnyText(text, "PRIEST", "HERO_09", "牧师", "次级治疗术", "治疗", "Lesser Heal"))
		{
			return HeroPowerKind.PreferFriendlyTarget;
		}
		if (ContainsAnyText(text, "PALADIN", "HERO_04", "SHAMAN", "HERO_02", "DEATHKNIGHT", "HERO_11", "圣骑士", "萨满", "死亡骑士", "Reinforce", "Totemic", "Ghoul"))
		{
			return HeroPowerKind.Summon;
		}
		if (ContainsAnyText(text, "WARLOCK", "HERO_07", "DRUID", "HERO_06", "WARRIOR", "HERO_01", "ROGUE", "HERO_03", "DEMONHUNTER", "HERO_10", "HUNTER", "HERO_05", "术士", "德鲁伊", "战士", "潜行者", "恶魔猎手", "猎人", "Life Tap", "Shapeshift", "Armor Up", "Dagger Mastery", "Demon Claws", "Steady Shot"))
		{
			return HeroPowerKind.Direct;
		}
		return HeroPowerKind.Unknown;
	}

	private bool ShouldWaitForPlayableState(ConstructedGameState state, int availableMana)
	{
		if (state.Phase != ConstructedPhase.LocalTurn || state.CurrentPlayableActions.Count > 0 || IsEndTurnNoMorePlays(state))
		{
			return false;
		}
		return HasPotentialPlayableSoon(state, availableMana);
	}

	private bool CanEndTurnNow(ConstructedGameState state, int availableMana)
	{
		if (state.Tags.TryGetValue("unity.endTurn.hasEndTurnOption", out string value) && bool.TryParse(value, out var _))
		{
			if (!CanClickEndTurnButton(state))
			{
				return false;
			}
			if (IsEndTurnNoMorePlays(state))
			{
				return true;
			}
			return !HasPotentialPlayableSoon(state, availableMana);
		}
		if (state.Phase == ConstructedPhase.LocalTurn)
		{
			return !HasPotentialPlayableSoon(state, availableMana);
		}
		return false;
	}

	private static bool CanClickEndTurnButton(ConstructedGameState state)
	{
		if (state.Phase != ConstructedPhase.LocalTurn)
		{
			return false;
		}
		if (!state.Tags.TryGetValue("unity.endTurn.hasEndTurnOption", out string value) || !bool.TryParse(value, out var result))
		{
			return false;
		}
		if (result && !IsTagTrue(state, "unity.endTurn.isDisabled") && !IsTagTrue(state, "unity.endTurn.inputBlockedInternally"))
		{
			return !IsTagTrue(state, "unity.endTurn.isInputBlocked");
		}
		return false;
	}

	private static bool IsEndTurnNoMorePlays(ConstructedGameState state)
	{
		if (!IsTagTrue(state, "unity.endTurn.hasNoMorePlays"))
		{
			return IsTagTrue(state, "unity.endTurn.isInNmpState");
		}
		return true;
	}

	private bool HasPotentialPlayableSoon(ConstructedGameState state, int availableMana)
	{
		if (!state.Hand.Any((ConstructedEntity card) => CanPlayCardWithBoardSpace(state, card) && !IsTemporaryManaSpell(card) && IsPotentialPlayableSoon(card, availableMana)) && !HasPotentialAttackSoon(state))
		{
			return IsPotentialHeroPowerSoon(state, availableMana);
		}
		return true;
	}

	private bool HasPotentialAttackSoon(ConstructedGameState state)
	{
		if (state.CurrentPlayableActions.Any((ConstructedAction action) => action.Type == ConstructedActionType.Attack))
		{
			return true;
		}
		ConstructedEntity[] array = ConstructedActionRules.TargetableEnemyTaunts(state).ToArray();
		ConstructedEntity[] targets = ((array.Length != 0) ? array : ConstructedActionRules.TargetableEnemyBoard(state).Concat(((object)state.OpponentHero == null) ? Array.Empty<ConstructedEntity>() : new ConstructedEntity[1] { state.OpponentHero }).ToArray());
		if (targets.Length != 0)
		{
			return GetFriendlyAttackers(state).Any((ConstructedEntity attacker) => targets.Any((ConstructedEntity target) => CanAttackTarget(state, attacker, target)));
		}
		return false;
	}

	private bool HasUnspentRequiredAttack(ConstructedGameState state)
	{
		foreach (ConstructedAction item in state.CurrentPlayableActions.Where((ConstructedAction action) => action.Type == ConstructedActionType.Attack))
		{
			ConstructedEntity source = FindAnyEntityById(state, item.SourceEntityId);
			ConstructedEntity constructedEntity = FindAnyEntityById(state, item.TargetEntityId);
			if ((object)source == null || (object)constructedEntity == null)
			{
				return true;
			}
			bool flag = _deckPolicy?.ShouldHoldFaceAttack(state, source) ?? false;
			if ((constructedEntity.Zone == ConstructedZone.EnemyHero) & flag)
			{
				continue;
			}
			if ((constructedEntity.Zone == ConstructedZone.EnemyBoard) & flag)
			{
				ConstructedEntity constructedEntity2 = GetFriendlyAttackers(state).FirstOrDefault((ConstructedEntity item) => string.Equals(item.EntityId, source.EntityId, StringComparison.OrdinalIgnoreCase));
				if ((object)constructedEntity2 != null && !CanKillDefender(constructedEntity2, constructedEntity))
				{
					continue;
				}
			}
			return true;
		}
		return false;
	}

	private static bool IsPotentialHeroPowerSoon(ConstructedGameState state, int availableMana)
	{
		if (ResolveHeroPowerKind(state) == HeroPowerKind.Summon && state.FriendlyBoard.Count >= 7)
		{
			return false;
		}
		return IsPotentialPlayableSoon(state.LocalHeroPower, availableMana);
	}

	private static bool IsPotentialPlayableSoon(ConstructedEntity? entity, int availableMana)
	{
		if ((object)entity == null || entity.Cost > availableMana)
		{
			return false;
		}
		if (entity.Tags.TryGetValue("unity.locked", out string value) && string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}
		if (IsHardPlayError(ReadTag(entity, "unity.playError")))
		{
			return false;
		}
		if (!entity.IsMinion && !entity.IsSpell && !entity.IsWeapon && !entity.IsHeroPower)
		{
			return entity.Zone == ConstructedZone.Hand;
		}
		return true;
	}

	private static bool IsHardPlayError(string playError)
	{
		if (!playError.Contains("REQ_ENOUGH_MANA", StringComparison.OrdinalIgnoreCase))
		{
			return playError.Contains("REQ_YOUR_TURN", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private static bool IsTagTrue(ConstructedGameState state, string key)
	{
		string value;
		bool result = default;
		return (state.Tags.TryGetValue(key, out value) && bool.TryParse(value, out result)) & result;
	}

	private static bool HasMulliganInputSignal(ConstructedGameState state)
	{
		bool flag = state.Tags.ContainsKey("unity.hasMulliganConfirmButton");
		bool flag2 = state.Tags.ContainsKey("unity.isMulliganWaitingForUserInput");
		if (flag || flag2)
		{
			if (!flag || IsTagTrue(state, "unity.hasMulliganConfirmButton"))
			{
				if (flag2)
				{
					return IsTagTrue(state, "unity.isMulliganWaitingForUserInput");
				}
				return true;
			}
			return false;
		}
		return true;
	}

	private static bool IsStableFor(ConstructedGameState state, string key, int minimumMs)
	{
		if (state.Tags.ContainsKey(key))
		{
			return ReadTagInt(state, key) >= minimumMs;
		}
		return true;
	}

	private static int ReadTagInt(ConstructedGameState state, string key)
	{
		if (!state.Tags.TryGetValue(key, out string value) || !int.TryParse(value, out var result))
		{
			return 0;
		}
		return result;
	}

	private static int ScoreHeroPowerTarget(ConstructedGameState state, string? targetEntityId)
	{
		ConstructedEntity constructedEntity = FindAnyEntityById(state, targetEntityId);
		if ((object)constructedEntity == null)
		{
			return 1000;
		}
		return constructedEntity.Zone switch
		{
			ConstructedZone.EnemyBoard => constructedEntity.Health * 10 - constructedEntity.Attack, 
			ConstructedZone.EnemyHero => 500, 
			ConstructedZone.FriendlyBoard => 700, 
			ConstructedZone.FriendlyHero => 900, 
			_ => 800, 
		};
	}

	private static int ScoreFriendlyBuffTarget(ConstructedEntity target)
	{
		return target.Zone switch
		{
			ConstructedZone.FriendlyBoard => 500 + (target.CanAttack ? 120 : 0) + Math.Max(0, target.Attack) * 24 + EffectiveCombatHealth(target) * 10 + Math.Max(0, target.Cost) * 8 + ((target.HasRush || target.HasCharge) ? 20 : 0), 
			ConstructedZone.FriendlyHero => 180 + Math.Max(0, target.Attack) * 18, 
			_ => 0, 
		};
	}

	private static ConstructedEntity? FindAnyEntityById(ConstructedGameState state, string? entityId)
	{
		if (string.IsNullOrWhiteSpace(entityId))
		{
			return null;
		}
		object obj = state.Hand.FirstOrDefault((ConstructedEntity entity) => IsEntity(entity, entityId));
		if (obj == null)
		{
			obj = state.FriendlyBoard.FirstOrDefault((ConstructedEntity entity) => IsEntity(entity, entityId));
			if (obj == null)
			{
				obj = state.EnemyBoard.FirstOrDefault((ConstructedEntity entity) => IsEntity(entity, entityId));
				if (obj == null)
				{
					obj = state.DiscoverOptions.FirstOrDefault((ConstructedEntity entity) => IsEntity(entity, entityId));
					if (obj == null)
					{
						obj = state.ChoiceOptions.FirstOrDefault((ConstructedEntity entity) => IsEntity(entity, entityId));
						if (obj == null)
						{
							obj = (IsEntity(state.LocalHero, entityId) ? state.LocalHero : null);
							if (obj == null)
							{
								obj = (IsEntity(state.OpponentHero, entityId) ? state.OpponentHero : null);
								if (obj == null)
								{
									if (!IsEntity(state.LocalHeroPower, entityId))
									{
										return null;
									}
									obj = state.LocalHeroPower;
								}
							}
						}
					}
				}
			}
		}
		return (ConstructedEntity?)obj;
	}

	private static bool IsEntity(ConstructedEntity? entity, string entityId)
	{
		if ((object)entity != null)
		{
			return string.Equals(entity.EntityId, entityId, StringComparison.OrdinalIgnoreCase);
		}
		return false;
	}

	private static bool IsPlayable(ConstructedEntity card)
	{
		if (card.Tags.TryGetValue("unity.locked", out string value) && string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}
		string value2;
		bool result = default;
		return (!card.Tags.TryGetValue("unity.hasResponse", out value2) || !bool.TryParse(value2, out result)) | result;
	}

	private bool CanPlayCardWithBoardSpace(ConstructedGameState state, ConstructedEntity card)
	{
		if (_enforceBuiltInBoardCapacityGuard && state.FriendlyBoard.Count >= 7)
		{
			if (!card.IsMinion)
			{
				return !card.IsLocation;
			}
			return false;
		}
		return true;
	}

	private static bool IsPotentiallyPlayableNextTurn(ConstructedEntity card)
	{
		if (card.Tags.TryGetValue("unity.locked", out string value))
		{
			return !string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private static bool RequiresTarget(ConstructedGameState state, ConstructedEntity card)
	{
		ConstructedActionType actionType = (card.IsHeroPower ? ConstructedActionType.UseHeroPowerWithTarget : ConstructedActionType.PlayCardWithTarget);
		if (HasActionForSource(state, card.EntityId, actionType))
		{
			return true;
		}
		ConstructedActionType actionType2 = (card.IsHeroPower ? ConstructedActionType.UseHeroPower : ConstructedActionType.PlayCard);
		if (HasActionForSource(state, card.EntityId, actionType2))
		{
			return false;
		}
		return NeedsTarget(card);
	}

	private static bool HasActionForSource(ConstructedGameState state, string sourceEntityId, ConstructedActionType actionType)
	{
		if (!string.IsNullOrWhiteSpace(sourceEntityId))
		{
			return state.CurrentPlayableActions.Any((ConstructedAction action) => action.Type == actionType && string.Equals(action.SourceEntityId, sourceEntityId, StringComparison.OrdinalIgnoreCase));
		}
		return false;
	}

	private static HashSet<string> GetLegalTargetIds(ConstructedGameState state, string sourceEntityId, ConstructedActionType actionType)
	{
		return (from action in state.CurrentPlayableActions
			where action.Type == actionType && string.Equals(action.SourceEntityId, sourceEntityId, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(action.TargetEntityId)
			select action.TargetEntityId).ToHashSet(StringComparer.OrdinalIgnoreCase);
	}

	private static bool IsLegalTarget(ConstructedGameState state, string sourceEntityId, ConstructedActionType actionType, string targetEntityId)
	{
		HashSet<string> legalTargetIds = GetLegalTargetIds(state, sourceEntityId, actionType);
		if (legalTargetIds.Count > 0 && !legalTargetIds.Contains(targetEntityId))
		{
			return false;
		}
		ConstructedEntity source = FindAnyEntityById(state, sourceEntityId);
		ConstructedEntity constructedEntity = FindAnyEntityById(state, targetEntityId);
		if ((object)constructedEntity == null)
		{
			return false;
		}
		string reason;
		return ConstructedActionRules.IsTargetAllowed(state, actionType, source, constructedEntity, out reason);
	}

	private static bool NeedsTarget(ConstructedEntity card)
	{
		if (card.Tags.TryGetValue("requiresTarget", out string value) && bool.TryParse(value, out var result))
		{
			return result;
		}
		string text = $"{card.Name} {card.CardId} {card.RulesText} {ReadTag(card, "unity.cardText")}";
		if (!card.IsSpell || IsRandomOrAreaEffectText(text))
		{
			return false;
		}
		if (!ContainsAnyText(text, "目标", "target", "一个角色", "一个随从", "一个敌人", "任意角色", "a character", "a minion", "an enemy"))
		{
			return ContainsDamageText(text);
		}
		return true;
	}

	private static bool IsRandomOrAreaEffectText(string text)
	{
		return ContainsAnyText(text, "随机", "random", "所有", "全体", "全部", "每个", "all ", "each ");
	}

	private static bool LooksLikeTempoSpell(ConstructedEntity card)
	{
		string text = CardRulesText(card);
		if (!text.Contains("造成", StringComparison.OrdinalIgnoreCase) && !text.Contains("抽", StringComparison.OrdinalIgnoreCase) && !text.Contains("召唤", StringComparison.OrdinalIgnoreCase) && !text.Contains("damage", StringComparison.OrdinalIgnoreCase) && !text.Contains("draw", StringComparison.OrdinalIgnoreCase))
		{
			return text.Contains("summon", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private static bool IsTemporaryManaSpell(ConstructedEntity card)
	{
		if (!card.IsSpell)
		{
			return false;
		}
		return ContainsAnyText(CardRulesText(card), "幸运币", "The Coin", "GAME_005", "获得一个法力水晶", "gain 1 mana crystal");
	}

	private static bool IsCoinCard(ConstructedEntity card)
	{
		if (!card.IsSpell)
		{
			return false;
		}
		return ContainsAnyText($"{card.Name} {card.CardId} {ReadTag(card, "unity.cardId")}", "GAME_005", "幸运币", "The Coin");
	}

	private bool ShouldPlayTemporaryManaSpell(ConstructedGameState state, int availableMana, TurnPlan plan)
	{
		int boostedMana = Math.Min(10, availableMana + 1);
		if (state.Hand.Any((ConstructedEntity card) => !IsTemporaryManaSpell(card) && IsPlayable(card) && CanPlayCardWithBoardSpace(state, card) && card.IsMinion && card.Cost > availableMana && card.Cost <= boostedMana))
		{
			return true;
		}
		if (plan.PreferFace && state.Hand.Any((ConstructedEntity card) => !IsTemporaryManaSpell(card) && card.IsSpell && IsPlayable(card) && CanPlayCardWithBoardSpace(state, card) && card.Cost > availableMana && card.Cost <= boostedMana && EstimateDirectDamage(card) > 0 && (RequiresTarget(state, card) ? CanTargetEnemyHero(state, card) : CanUntargetedSpellHitFace(card))))
		{
			return true;
		}
		if (!plan.VeryEarlyTempo)
		{
			return state.Hand.Any((ConstructedEntity card) => !IsTemporaryManaSpell(card) && IsPlayable(card) && CanPlayCardWithBoardSpace(state, card) && !card.IsSpell && card.Cost > availableMana && card.Cost <= boostedMana);
		}
		return false;
	}

	private static string CardRulesText(ConstructedEntity card)
	{
		return $"{card.Name} {card.CardId} {card.RulesText} {ReadTag(card, "unity.cardText")}";
	}

	private static bool ContainsDamageText(string text)
	{
		if (!text.Contains("造成", StringComparison.OrdinalIgnoreCase) && !text.Contains("伤害", StringComparison.OrdinalIgnoreCase) && !text.Contains("damage", StringComparison.OrdinalIgnoreCase))
		{
			return text.Contains("deal", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private static bool IsMinionOnlySpell(string text)
	{
		if (!ContainsAnyText(text, "一个随从", "目标随从", "随机随从", "a minion", "target minion", "random minion"))
		{
			if (ContainsAnyText(text, "随从", "minion"))
			{
				return !ContainsAnyText(text, "敌人", "enemy", "角色", "character", "英雄", "hero");
			}
			return false;
		}
		return true;
	}

	private static bool IsBoardOnlySpellText(string text)
	{
		if (!ContainsAnyText(text, "所有随从", "全体随从", "all minions", "每个随从", "each minion"))
		{
			if (ContainsAnyText(text, "随从", "minions"))
			{
				return ContainsAnyText(text, "所有", "全体", "all");
			}
			return false;
		}
		return true;
	}

	private static int EstimateDirectDamage(ConstructedEntity card)
	{
		if (card.Tags.TryGetValue("damage", out string value) && int.TryParse(value, out var result) && result > 0)
		{
			return result;
		}
		string text = $"{card.Name} {card.CardId} {card.RulesText} {ReadTag(card, "unity.cardText")}";
		int[] array = new int[10] { 10, 9, 8, 7, 6, 5, 4, 3, 2, 1 };
		foreach (int num in array)
		{
			if (text.Contains($"造成{num}点", StringComparison.OrdinalIgnoreCase) || text.Contains($"Deal {num}", StringComparison.OrdinalIgnoreCase) || text.Contains($"deals {num}", StringComparison.OrdinalIgnoreCase))
			{
				return num;
			}
		}
		return 0;
	}

	private static bool ContainsAnyText(string text, params string[] needles)
	{
		return needles.Any((string needle) => text.Contains(needle, StringComparison.OrdinalIgnoreCase));
	}

	private static int ScoreEntity(ConstructedEntity entity)
	{
		int num = (entity.HasTaunt ? 6 : 0) + (entity.HasDivineShield ? 9 : 0) + (entity.HasRush ? 4 : 0) + (entity.HasCharge ? 8 : 0);
		int num2 = (entity.IsMinion ? 12 : (entity.IsSpell ? 5 : 0));
		return entity.Cost * 20 + entity.Attack * 3 + entity.Health * 2 + num + num2;
	}

	private int ScoreChoiceOption(ConstructedGameState state, ConstructedEntity entity)
	{
		int num = Math.Clamp(Math.Max(state.ManaTotal, ReadTagInt(state, "unity.turnStart.maxResources")) + 1, 1, 10);
		bool flag = ActiveEnemyBoard(state).Count() > Enumerable.Count(state.FriendlyBoard, (ConstructedEntity card) => card.IsMinion);
		bool flag2 = state.HeroHealth + state.HeroArmor <= 15;
		int num2 = ((entity.Cost <= num) ? (18 - Math.Abs(num - entity.Cost) * 2) : (-(entity.Cost - num) * 8));
		int num3 = (entity.HasTaunt ? (flag2 ? 14 : 6) : 0) + (entity.HasDivineShield ? 8 : 0) + (entity.HasRush ? (flag ? 12 : 6) : 0) + (entity.HasCharge ? 8 : 0) + (entity.Mechanics.Any((string value) => value.Equals("LIFESTEAL", StringComparison.OrdinalIgnoreCase)) ? (flag2 ? 12 : 4) : 0);
		string text = entity.RulesText + " " + entity.Tags.GetValueOrDefault("unity.cardText", "");
		int num4 = ((flag && ContainsAnyText(text, "造成", "伤害", "消灭", "摧毁", "沉默", "Damage", "Destroy", "Silence")) ? 12 : 0);
		int num5 = (ContainsAnyText(text, "抽一张", "抽牌", "Draw a card", "Draw cards") ? 6 : 0);
		int num6 = (entity.IsMinion ? 8 : (entity.IsSpell ? 6 : 0));
		return entity.Attack * 3 + entity.Health * 2 + num2 + num3 + num4 + num5 + num6;
	}

	private static string DisplayName(ConstructedEntity? entity)
	{
		if ((object)entity == null)
		{
			return "未知目标";
		}
		if (!string.IsNullOrWhiteSpace(entity.Name))
		{
			return entity.Name;
		}
		return entity.EntityId;
	}

	private static IReadOnlyDictionary<string, string> BuildEntityParameters(ConstructedEntity entity)
	{
		return new Dictionary<string, string>(entity.Tags, StringComparer.OrdinalIgnoreCase) { ["cost"] = entity.Cost.ToString(CultureInfo.InvariantCulture) };
	}

	private static IReadOnlyDictionary<string, string> BuildActionParameters(ConstructedAction action, ConstructedEntity? target)
	{
		Dictionary<string, string> dictionary = new Dictionary<string, string>(action.Parameters, StringComparer.OrdinalIgnoreCase);
		if ((object)target == null)
		{
			return dictionary;
		}
		AddTargetParameters(dictionary, target);
		return dictionary;
	}

	private static IReadOnlyDictionary<string, string> BuildTargetedParameters(ConstructedEntity source, ConstructedEntity? target)
	{
		Dictionary<string, string> dictionary = new Dictionary<string, string>(source.Tags, StringComparer.OrdinalIgnoreCase) { ["cost"] = source.Cost.ToString(CultureInfo.InvariantCulture) };
		if ((object)target != null)
		{
			AddTargetParameters(dictionary, target);
		}
		return dictionary;
	}

	private static int ResolveActionCost(ConstructedGameState state, ConstructedAction action, int defaultCost)
	{
		if (action.Parameters.TryGetValue("cost", out string value) && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) && result >= 0)
		{
			return result;
		}
		ConstructedEntity constructedEntity = FindAnyEntityById(state, action.SourceEntityId);
		if ((object)constructedEntity != null && (constructedEntity.Cost > 0 || constructedEntity.IsHeroPower))
		{
			return constructedEntity.Cost;
		}
		return defaultCost;
	}

	private static void AddTargetParameters(IDictionary<string, string> parameters, ConstructedEntity target)
	{
		CopyTag(target, parameters, "unity.path", "unity.targetPath");
		CopyTag(target, parameters, "unity.instanceId", "unity.targetInstanceId");
		CopyTag(target, parameters, "unity.cardPath", "unity.targetCardPath");
		CopyTag(target, parameters, "unity.cardInstanceId", "unity.targetCardInstanceId");
		CopyTag(target, parameters, "unity.name", "unity.targetName");
	}

	private static void CopyTag(ConstructedEntity source, IDictionary<string, string> parameters, string sourceKey, string targetKey)
	{
		if (source.Tags.TryGetValue(sourceKey, out string value) && !string.IsNullOrWhiteSpace(value))
		{
			parameters[targetKey] = value;
		}
	}

	private static string ReadTag(ConstructedEntity entity, string key)
	{
		if (!entity.Tags.TryGetValue(key, out string value))
		{
			return "";
		}
		return value;
	}

	private static string PhaseLabel(ConstructedPhase phase)
	{
		return phase switch
		{
			ConstructedPhase.Queue => "匹配中", 
			ConstructedPhase.Mulligan => "起手换牌", 
			ConstructedPhase.LocalTurn => "我方回合", 
			ConstructedPhase.OpponentTurn => "对手回合", 
			ConstructedPhase.Discover => "发现选择", 
			ConstructedPhase.Choice => "选择阶段", 
			ConstructedPhase.GameOver => "对局结束", 
			ConstructedPhase.Unknown => "未知阶段", 
			_ => phase.ToString(), 
		};
	}
}
