using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Configuration;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public sealed class HeuristicBattlegroundsStrategy : IBattlegroundsStrategy, ILatestStateBattlegroundsStrategy, ILatestStateBattlegroundsRefreshAdvisor, IBattlegroundsActionExecutionObserver
{
	private const int MaxBoardSize = 7;

	private const int MaxHandSize = 10;

	private const string DarkGiftChoiceFlowParameter = "hsauto.builtInDarkGiftChoiceFlow";

	private string _pendingDarkGiftMatchId = "";

	private int _pendingDarkGiftTurn = -1;

	private DateTimeOffset _pendingDarkGiftChoiceExpiresAt = DateTimeOffset.MinValue;

	private int _successfulDarkGiftCount;

	public string Name => "BuiltInHeuristic";

	public int SuccessfulDarkGiftCount => _successfulDarkGiftCount;

	public Task<IReadOnlyList<BotAction>> DecideAsync(BattlegroundsGameState state, BotSettings settings, CancellationToken cancellationToken)
	{
		if (state.Phase == BattlegroundsPhase.GameOver)
		{
			return Single(new BotAction
			{
				Type = BotActionType.NoOp,
				Reason = "本局已结束"
			});
		}
		if (state.DiscoverOptions.Count > 0 && settings.AllowDiscover)
		{
			bool flag = BattlegroundsHeroSelectionPolicy.IsOpeningHeroChoice(state);
			IReadOnlyList<BattlegroundsEntity> readOnlyList2;
			if (!flag)
			{
				IReadOnlyList<BattlegroundsEntity> readOnlyList = SelectDiscoverCandidates(state.DiscoverOptions).ToArray();
				readOnlyList2 = readOnlyList;
			}
			else
			{
				readOnlyList2 = BattlegroundsHeroSelectionPolicy.Candidates(state, strongAi: false);
			}
			IReadOnlyList<BattlegroundsEntity> discoverOptions = readOnlyList2;
			var anon = (from item in (flag ? state.DiscoverOptions : discoverOptions).Select((BattlegroundsEntity entity, int index) => new
				{
					Entity = entity,
					Index = index,
					Score = Score(entity)
				})
				where discoverOptions.Contains(item.Entity)
				orderby item.Score descending
				select item).FirstOrDefault();
			if (anon != null)
			{
				Dictionary<string, string> dictionary = new Dictionary<string, string>(BuildEntityParameters(anon.Entity), StringComparer.OrdinalIgnoreCase);
				if (IsPendingDarkGiftChoice(state))
				{
					dictionary["hsauto.builtInDarkGiftChoiceFlow"] = bool.TrueString;
				}
				return Single(new BotAction
				{
					Type = BotActionType.ChooseDiscover,
					SourceEntityId = anon.Entity.EntityId,
					OptionIndex = anon.Index,
					Confidence = 0.82,
					Parameters = dictionary,
					Reason = (IsHeroChoice(anon.Entity) ? ("英雄选择可用位中评分最高的 " + DisplayName(anon.Entity)) : ("发现选择评分最高的 " + DisplayName(anon.Entity)))
				});
			}
			return Single(new BotAction
			{
				Type = BotActionType.Wait,
				Reason = "当前是选择阶段，但暂未读到可选择项"
			});
		}
		if (state.Phase != BattlegroundsPhase.Recruit)
		{
			if (state.Phase == BattlegroundsPhase.Unknown)
			{
				BotAction botAction = SelectHandAction(state, settings);
				if ((object)botAction != null)
				{
					return Single(botAction);
				}
			}
			return Single(new BotAction
			{
				Type = BotActionType.Wait,
				Reason = $"当前阶段为 {state.Phase}，等待可操作招募阶段"
			});
		}
		if (IsWaitingForFirstRecruitAfterHeroChoice(state))
		{
			return Single(new BotAction
			{
				Type = BotActionType.Wait,
				Reason = "英雄已确认，等待其他玩家完成英雄选择并进入第一回合"
			});
		}
		if (!IsRecruitInputReady(state, out string reason))
		{
			return Single(new BotAction
			{
				Type = BotActionType.Wait,
				Reason = reason
			});
		}
		if (state.TavernTier >= 4 && CanUseDarkGiftControl(state))
		{
			return Single(BuildDarkGiftAction(state));
		}
		if (settings.PrioritizeTavernUpgrade && ShouldUpgrade(state, settings, state.Gold))
		{
			return Single(BuildUpgradeAction(state, settings, state.Gold));
		}
		BotAction botAction2 = SelectHandAction(state, settings);
		if ((object)botAction2 != null)
		{
			return Single(botAction2);
		}
		if (!settings.PrioritizeTavernUpgrade && !(from entity in state.Shop
			where IsActionableShopEntity(entity, settings)
			where entity.IsSpell || state.Hand.Count < 10
			select entity).Any((BattlegroundsEntity entity) => entity.Cost <= state.Gold - settings.MinimumGoldAfterBuy) && ShouldUpgrade(state, settings, state.Gold))
		{
			return Single(BuildUpgradeAction(state, settings, state.Gold));
		}
		BattlegroundsEntity battlegroundsEntity = (from entity in state.Shop
			where IsActionableShopEntity(entity, settings)
			where entity.IsSpell || state.Hand.Count < 10
			where entity.Cost <= state.Gold - settings.MinimumGoldAfterBuy
			orderby entity.IsSpell
			select entity).ThenByDescending(Score).FirstOrDefault();
		if ((object)battlegroundsEntity != null)
		{
			if (battlegroundsEntity.IsSpell && settings.AllowSpells)
			{
				Dictionary<string, string> parameters = new Dictionary<string, string>(BuildEntityParameters(battlegroundsEntity, "unity.buyPath"), StringComparer.OrdinalIgnoreCase) { ["hsauto.nativeBattlegroundsAction"] = "buy" };
				return Single(new BotAction
				{
					Type = BotActionType.CastSpell,
					SourceEntityId = battlegroundsEntity.EntityId,
					Confidence = 0.7,
					Parameters = parameters,
					Reason = "施放酒馆中评分最高的法术 " + DisplayName(battlegroundsEntity)
				});
			}
			if (settings.AllowBuy && state.Hand.Count < 10)
			{
				Dictionary<string, string> parameters2 = new Dictionary<string, string>(BuildEntityParameters(battlegroundsEntity, "unity.buyPath"), StringComparer.OrdinalIgnoreCase) { ["hsauto.nativeBattlegroundsAction"] = "buy" };
				return Single(new BotAction
				{
					Type = BotActionType.BuyMinion,
					SourceEntityId = battlegroundsEntity.EntityId,
					Confidence = 0.74,
					Parameters = parameters2,
					Reason = "购买酒馆中评分最高的随从 " + DisplayName(battlegroundsEntity)
				});
			}
		}
		if (settings.SpendAllGold && state.Gold >= 1 && state.Tags.ContainsKey("unity.refreshPath"))
		{
			return Single(new BotAction
			{
				Type = BotActionType.RefreshTavern,
				Confidence = 0.55,
				Parameters = BuildControlParameters(state, "refresh"),
				Reason = $"当前没有可执行的购买或升级，刷新并继续花完剩余 {state.Gold} 金币"
			});
		}
		BotAction botAction3 = SelectBoardReorderAction(state);
		if ((object)botAction3 != null)
		{
			return Single(botAction3);
		}
		return Single(new BotAction
		{
			Type = BotActionType.Wait,
			Reason = ((state.Gold <= 0) ? "金币已花完，等待酒馆战棋自动进入下一回合" : "当前金币暂时没有可执行控件，等待局面更新后继续花费")
		});
	}

	public Task<DirectBattlegroundsStateRefreshProbe> ProbeStateRefreshAsync(BattlegroundsGameState pulseState, CancellationToken cancellationToken)
	{
		return Task.FromResult(new DirectBattlegroundsStateRefreshProbe(RecommendationChanged: false, "built-in"));
	}

	public void OnActionExecutionSucceeded(BattlegroundsGameState state, BotAction action)
	{
		string value;
		bool result = default;
		if (action.Type == BotActionType.BuyDarkGift)
		{
			_pendingDarkGiftMatchId = state.MatchId;
			_pendingDarkGiftTurn = state.Turn;
			_pendingDarkGiftChoiceExpiresAt = DateTimeOffset.UtcNow.AddSeconds(30.0);
		}
		else if ((action.Type == BotActionType.ChooseDiscover && action.Parameters.TryGetValue("hsauto.builtInDarkGiftChoiceFlow", out value) && bool.TryParse(value, out result)) & result)
		{
			_successfulDarkGiftCount++;
			ClearPendingDarkGiftChoice();
		}
	}

	private bool IsPendingDarkGiftChoice(BattlegroundsGameState state)
	{
		if (DateTimeOffset.UtcNow > _pendingDarkGiftChoiceExpiresAt || !string.Equals(state.MatchId, _pendingDarkGiftMatchId, StringComparison.Ordinal) || state.Turn != _pendingDarkGiftTurn)
		{
			ClearPendingDarkGiftChoice();
			return false;
		}
		return true;
	}

	private void ClearPendingDarkGiftChoice()
	{
		_pendingDarkGiftMatchId = "";
		_pendingDarkGiftTurn = -1;
		_pendingDarkGiftChoiceExpiresAt = DateTimeOffset.MinValue;
	}

	private static Task<IReadOnlyList<BotAction>> Single(BotAction action)
	{
		return Task.FromResult((IReadOnlyList<BotAction>)new _003C_003Ez__ReadOnlySingleElementList<BotAction>(action));
	}

	private static bool IsWaitingForFirstRecruitAfterHeroChoice(BattlegroundsGameState state)
	{
		int num = ReadStateIntTag(state, "unity.gameTurn", state.Turn);
		int num2 = ReadStateIntTag(state, "unity.manaTotal", state.Gold);
		if (state.Phase == BattlegroundsPhase.Recruit && state.Gold <= 0 && state.Hand.Count == 0 && state.Board.Count == 0 && state.DiscoverOptions.Count == 0)
		{
			if (state.Shop.Count != 0)
			{
				if (num <= 1)
				{
					return num2 <= 0;
				}
				return false;
			}
			return true;
		}
		return false;
	}

	private static BotAction? SelectHandAction(BattlegroundsGameState state, BotSettings settings)
	{
		BattlegroundsEntity[] array = (from card in state.Hand
			where !card.IsSpell
			where IsPlayableHandCard(card, state.Phase)
			select card).OrderByDescending(Score).ToArray();
		if (state.Board.Count >= 7 && settings.AllowSell && array.Length != 0)
		{
			BattlegroundsEntity battlegroundsEntity = state.Board.OrderBy(Score).FirstOrDefault();
			if ((object)battlegroundsEntity != null)
			{
				return new BotAction
				{
					Type = BotActionType.SellMinion,
					SourceEntityId = battlegroundsEntity.EntityId,
					Confidence = 0.68,
					Parameters = BuildSellParameters(battlegroundsEntity, state),
					Reason = $"满场且手牌有 {array.Length} 个随从，先出售低评分随从 {DisplayName(battlegroundsEntity)} 腾格子"
				};
			}
		}
		BattlegroundsEntity[] array2 = array;
		foreach (BattlegroundsEntity battlegroundsEntity2 in array2)
		{
			if (state.Board.Count < 7)
			{
				bool flag = IsLikelyTargetedHandMinion(battlegroundsEntity2);
				bool hasExactNativeTargetInfo = battlegroundsEntity2.Tags.ContainsKey("unity.requiresTarget");
				IReadOnlySet<string> validTargetIds = ReadValidTargetEntityIds(battlegroundsEntity2);
				BattlegroundsEntity battlegroundsEntity3 = state.Board.Where((BattlegroundsEntity entity) => !hasExactNativeTargetInfo || validTargetIds.Contains(entity.EntityId)).OrderByDescending(Score).FirstOrDefault();
				if (!flag || (object)battlegroundsEntity3 != null)
				{
					Dictionary<string, string> parameters = new Dictionary<string, string>(flag ? BuildTargetedParameters(battlegroundsEntity2, battlegroundsEntity3) : BuildEntityParameters(battlegroundsEntity2), StringComparer.OrdinalIgnoreCase) { ["hsauto.nativeBattlegroundsAction"] = "play" };
					return new BotAction
					{
						Type = BotActionType.PlayCard,
						SourceEntityId = battlegroundsEntity2.EntityId,
						TargetEntityId = ((!flag) ? null : battlegroundsEntity3?.EntityId),
						BoardPosition = Math.Clamp(state.Board.Count + 1, 1, 7),
						Confidence = 0.68,
						Parameters = parameters,
						Reason = ((flag && (object)battlegroundsEntity3 != null) ? ("打出手牌随从 " + DisplayName(battlegroundsEntity2) + "，目标 " + DisplayName(battlegroundsEntity3)) : ("打出手牌随从 " + DisplayName(battlegroundsEntity2)))
					};
				}
			}
		}
		if (!settings.AllowSpells)
		{
			return null;
		}
		foreach (BattlegroundsEntity item in (from card in state.Hand
			where card.IsSpell
			where IsPlayableHandCard(card, state.Phase)
			select card).OrderByDescending(Score))
		{
			bool flag2 = RequiresFriendlySpellTarget(item);
			bool hasExactNativeTargetInfo2 = item.Tags.ContainsKey("unity.requiresTarget");
			IReadOnlySet<string> validTargetIds2 = ReadValidTargetEntityIds(item);
			BattlegroundsEntity battlegroundsEntity4 = state.Board.Where((BattlegroundsEntity entity) => !hasExactNativeTargetInfo2 || validTargetIds2.Contains(entity.EntityId)).OrderByDescending(Score).FirstOrDefault();
			if (!flag2 || (object)battlegroundsEntity4 != null)
			{
				Dictionary<string, string> parameters2 = new Dictionary<string, string>(flag2 ? BuildTargetedParameters(item, battlegroundsEntity4) : BuildEntityParameters(item), StringComparer.OrdinalIgnoreCase) { ["hsauto.nativeBattlegroundsAction"] = "play" };
				return new BotAction
				{
					Type = BotActionType.CastSpell,
					SourceEntityId = item.EntityId,
					TargetEntityId = ((!flag2) ? null : battlegroundsEntity4?.EntityId),
					Confidence = 0.64,
					Parameters = parameters2,
					Reason = ((flag2 && (object)battlegroundsEntity4 != null) ? ("使用手牌法术 " + DisplayName(item) + "，按当前原生选项目标 " + DisplayName(battlegroundsEntity4)) : ("使用无需目标的手牌法术 " + DisplayName(item)))
				};
			}
		}
		return null;
	}

	private static bool IsRecruitInputReady(BattlegroundsGameState state, out string reason)
	{
		if (ReadStateBoolTag(state, "unity.turnStartBlockingInput"))
		{
			reason = "等待新回合输入解锁和对象就绪";
			return false;
		}
		if (ReadStateBoolTag(state, "unity.turnStartIndicatorShowing"))
		{
			reason = "等待新回合提示动画稳定";
			return false;
		}
		if (ReadStateBoolTag(state, "unity.turnTimerWaitingForTurnStartManager"))
		{
			reason = "等待回合开始管理器完成和对象就绪";
			return false;
		}
		reason = "";
		return true;
	}

	private static bool ShouldUpgrade(BattlegroundsGameState state, BotSettings settings, int gold)
	{
		if (settings.AllowUpgrade && state.CanUpgradeTavern && state.TavernTier < settings.TargetTavernTier && state.TavernUpgradeCost > 0)
		{
			return gold >= state.TavernUpgradeCost + settings.MinimumGoldAfterUpgrade;
		}
		return false;
	}

	private static bool IsPlayableHandCard(BattlegroundsEntity entity, BattlegroundsPhase phase)
	{
		if (!IsLocked(entity) && !HasBlockingPlayError(entity, phase))
		{
			if (phase != BattlegroundsPhase.Recruit)
			{
				return !HasNoCurrentResponse(entity);
			}
			return true;
		}
		return false;
	}

	private static bool IsLocked(BattlegroundsEntity entity)
	{
		if (entity.Tags.TryGetValue("unity.locked", out string value))
		{
			return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
		}
		return false;
	}

	private static bool HasNoCurrentResponse(BattlegroundsEntity entity)
	{
		if (entity.Tags.TryGetValue("unity.hasResponse", out string value) && bool.TryParse(value, out var result) && !result && !HasCurrentNativeOption(entity))
		{
			return !IsBoardSpaceOnlyPlayError(entity);
		}
		return false;
	}

	private static bool HasCurrentNativeOption(BattlegroundsEntity entity)
	{
		if (!ReadEntityBoolTag(entity, "unity.currentNativeOption"))
		{
			return ReadEntityBoolTag(entity, "unity.isValidOption");
		}
		return true;
	}

	private static bool ReadEntityBoolTag(BattlegroundsEntity entity, string key)
	{
		string value;
		bool result = default;
		return (entity.Tags.TryGetValue(key, out value) && bool.TryParse(value, out result)) & result;
	}

	private static bool IsBoardSpaceOnlyPlayError(BattlegroundsEntity entity)
	{
		if (entity.Tags.TryGetValue("unity.playError", out string value))
		{
			return value.Contains("MINION_CAP", StringComparison.OrdinalIgnoreCase);
		}
		return false;
	}

	private static bool HasBlockingPlayError(BattlegroundsEntity entity, BattlegroundsPhase phase)
	{
		if (entity.Tags.TryGetValue("unity.playError", out string value) && !string.IsNullOrWhiteSpace(value) && !value.Equals("NONE", StringComparison.OrdinalIgnoreCase) && (phase != BattlegroundsPhase.Recruit || !value.Contains("REQ_YOUR_TURN", StringComparison.OrdinalIgnoreCase)) && (phase != BattlegroundsPhase.Recruit || !value.Equals("INVALID", StringComparison.OrdinalIgnoreCase) || !HasCurrentNativeOption(entity)))
		{
			return !IsBoardSpaceOnlyPlayError(entity);
		}
		return false;
	}

	private static BotAction BuildUpgradeAction(BattlegroundsGameState state, BotSettings settings, int gold)
	{
		return new BotAction
		{
			Type = BotActionType.UpgradeTavern,
			Confidence = 0.82,
			Parameters = BuildControlParameters(state, "upgrade"),
			Reason = (settings.PrioritizeTavernUpgrade ? $"金币满足升级条件，优先升本到目标等级 {settings.TargetTavernTier}，剩余金币预计 {gold - state.TavernUpgradeCost}" : $"升本到目标等级 {settings.TargetTavernTier}，剩余金币预计 {gold - state.TavernUpgradeCost}")
		};
	}

	private static BotAction BuildDarkGiftAction(BattlegroundsGameState state)
	{
		Dictionary<string, string> dictionary = new Dictionary<string, string>(BuildControlParameters(state, "darkGift"), StringComparer.OrdinalIgnoreCase)
		{
			["hsauto.nativeBattlegroundsAction"] = "dark_gift",
			["unity.cardId"] = "BG36_Button_DarkGift"
		};
		state.Tags.TryGetValue("unity.darkGiftEntityId", out string value);
		state.Tags.TryGetValue("unity.darkGiftZonePos", out string value2);
		if (!string.IsNullOrWhiteSpace(value2))
		{
			dictionary["unity.zonePos"] = value2;
		}
		return new BotAction
		{
			Type = BotActionType.BuyDarkGift,
			SourceEntityId = value,
			Confidence = 0.9,
			Parameters = dictionary,
			Reason = ((state.DarkGiftCost > 0) ? $"金币足够，优先购买黑暗发现（{state.DarkGiftCost} 金币）并处理随后发现" : "当前原生选项已确认黑暗发现可用，优先购买并处理随后发现")
		};
	}

	private static bool CanUseDarkGiftControl(BattlegroundsGameState state)
	{
		if (ReadStateBool(state, "unity.nativeOptionSnapshotAvailable"))
		{
			if (ReadStateBool(state, "unity.darkGiftOptionAvailable") && state.Tags.TryGetValue("unity.darkGiftEntityId", out string value))
			{
				return !string.IsNullOrWhiteSpace(value);
			}
			return false;
		}
		if (state.CanBuyDarkGift && state.DarkGiftCost > 0)
		{
			return state.Gold >= state.DarkGiftCost;
		}
		return false;
	}

	private static bool ReadStateBool(BattlegroundsGameState state, string key)
	{
		string value;
		bool result = default;
		return (state.Tags.TryGetValue(key, out value) && bool.TryParse(value, out result)) & result;
	}

	private static BotAction? SelectBoardReorderAction(BattlegroundsGameState state)
	{
		if (state.Board.Count < 2)
		{
			return null;
		}
		BattlegroundsEntity[] current = state.Board.ToArray();
		BattlegroundsEntity[] desired = (from item in current.Select((BattlegroundsEntity entity, int index) => new
			{
				Entity = entity,
				Index = index
			})
			orderby GetBoardPositionPriority(item.Entity), item.Entity.Attack descending, item.Index
			select item.Entity).ToArray();
		int num = Enumerable.Range(0, current.Length).FirstOrDefault((int index) => !string.Equals(current[index].EntityId, desired[index].EntityId, StringComparison.OrdinalIgnoreCase), -1);
		if (num < 0)
		{
			return null;
		}
		BattlegroundsEntity battlegroundsEntity = desired[num];
		BattlegroundsEntity battlegroundsEntity2 = current[num];
		Dictionary<string, string> parameters = new Dictionary<string, string>(BuildEntityParameters(battlegroundsEntity), StringComparer.OrdinalIgnoreCase) { ["hsauto.desiredOrder"] = string.Join(',', desired.Select((BattlegroundsEntity entity) => entity.EntityId)) };
		return new BotAction
		{
			Type = BotActionType.ReorderBoard,
			SourceEntityId = battlegroundsEntity.EntityId,
			TargetEntityId = battlegroundsEntity2.EntityId,
			BoardPosition = num + 1,
			Confidence = 0.75,
			Parameters = parameters,
			Reason = $"刀剑收藏家、进击随从优先靠左，组内按攻击力从左到右递减：移动 {DisplayName(battlegroundsEntity)} 到第 {num + 1} 位"
		};
	}

	private static int GetBoardPositionPriority(BattlegroundsEntity entity)
	{
		if (IsBladeCollector(entity))
		{
			return 0;
		}
		if (!HasRallyKeyword(entity))
		{
			return 2;
		}
		return 1;
	}

	private static bool IsBladeCollector(BattlegroundsEntity entity)
	{
		if (!entity.CardId.Equals("BG26_817", StringComparison.OrdinalIgnoreCase) && !entity.CardId.Equals("BG26_817_G", StringComparison.OrdinalIgnoreCase) && !entity.Name.Equals("刀剑收藏家", StringComparison.OrdinalIgnoreCase))
		{
			return entity.Name.Equals("Blade Collector", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private static bool HasRallyKeyword(BattlegroundsEntity entity)
	{
		if (!entity.Tags.TryGetValue("unity.cardText", out string value) || string.IsNullOrWhiteSpace(value))
		{
			return false;
		}
		if (!value.Contains("进击", StringComparison.OrdinalIgnoreCase))
		{
			return value.Contains("Rally", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private static bool IsActionableShopEntity(BattlegroundsEntity entity, BotSettings settings)
	{
		if (entity.IsSpell)
		{
			return settings.AllowSpells;
		}
		return settings.AllowBuy;
	}

	private static IEnumerable<BattlegroundsEntity> SelectDiscoverCandidates(IReadOnlyList<BattlegroundsEntity> options)
	{
		var array = (from item in options.Select((BattlegroundsEntity entity, int index) => new
			{
				Entity = entity,
				Index = index
			})
			where IsHeroChoice(item.Entity)
			orderby ReadIntTag(item.Entity, "unity.zonePos", item.Index + 1), item.Index
			select item).ToArray();
		if (array.Length >= 4)
		{
			HashSet<string> selectableEntityIds = (from item in array.Skip(1).Take(array.Length - 2)
				select item.Entity.EntityId).ToHashSet(StringComparer.OrdinalIgnoreCase);
			return options.Where((BattlegroundsEntity entity) => !IsHeroChoice(entity) || selectableEntityIds.Contains(entity.EntityId));
		}
		return options;
	}

	private static int Score(BattlegroundsEntity entity)
	{
		int num = entity.MinionTypes.Count * 4;
		int num2 = (entity.IsGolden ? 35 : 0);
		int num3 = (entity.IsSpell ? 12 : 0);
		return entity.TavernTier * 100 + entity.Attack * 3 + entity.Health * 2 + num2 + num3 + num;
	}

	private static string DisplayName(BattlegroundsEntity entity)
	{
		if (!string.IsNullOrWhiteSpace(entity.Name))
		{
			return entity.Name;
		}
		return entity.EntityId;
	}

	private static IReadOnlyDictionary<string, string> BuildEntityParameters(BattlegroundsEntity entity, string? preferredPathKey = null)
	{
		Dictionary<string, string> dictionary = new Dictionary<string, string>(entity.Tags, StringComparer.OrdinalIgnoreCase);
		if (!string.IsNullOrWhiteSpace(preferredPathKey) && entity.Tags.TryGetValue(preferredPathKey, out string value) && !string.IsNullOrWhiteSpace(value))
		{
			if (dictionary.TryGetValue("unity.path", out var value2) && !dictionary.ContainsKey("unity.cardPath"))
			{
				dictionary["unity.cardPath"] = value2;
			}
			if (dictionary.TryGetValue("unity.instanceId", out var value3) && !dictionary.ContainsKey("unity.cardInstanceId"))
			{
				dictionary["unity.cardInstanceId"] = value3;
			}
			dictionary["unity.path"] = value;
			object obj;
			if (!preferredPathKey.EndsWith("Path", StringComparison.OrdinalIgnoreCase))
			{
				obj = null;
			}
			else
			{
				obj = preferredPathKey.Substring(0, preferredPathKey.Length - 4) + "InstanceId";
			}
			string text = (string)obj;
			if (text != null && entity.Tags.TryGetValue(text, out string value4) && !string.IsNullOrWhiteSpace(value4))
			{
				dictionary["unity.instanceId"] = value4;
			}
		}
		return dictionary;
	}

	private static IReadOnlyDictionary<string, string> BuildTargetedParameters(BattlegroundsEntity source, BattlegroundsEntity? target)
	{
		Dictionary<string, string> dictionary = new Dictionary<string, string>(BuildEntityParameters(source), StringComparer.OrdinalIgnoreCase);
		if ((object)target == null)
		{
			return dictionary;
		}
		AddTargetParameter(dictionary, target, "unity.path", "unity.targetPath");
		AddTargetParameter(dictionary, target, "unity.instanceId", "unity.targetInstanceId");
		AddTargetParameter(dictionary, target, "unity.cardPath", "unity.targetCardPath");
		AddTargetParameter(dictionary, target, "unity.cardInstanceId", "unity.targetCardInstanceId");
		AddTargetParameter(dictionary, target, "unity.name", "unity.targetName");
		return dictionary;
	}

	private static IReadOnlyDictionary<string, string> BuildSellParameters(BattlegroundsEntity entity, BattlegroundsGameState state)
	{
		Dictionary<string, string> dictionary = new Dictionary<string, string>(BuildEntityParameters(entity), StringComparer.OrdinalIgnoreCase);
		if (state.Tags.TryGetValue("unity.dragSellPath", out string value) && !string.IsNullOrWhiteSpace(value))
		{
			dictionary["unity.sellPath"] = value;
		}
		if (state.Tags.TryGetValue("unity.dragSellInstanceId", out string value2) && !string.IsNullOrWhiteSpace(value2))
		{
			dictionary["unity.sellInstanceId"] = value2;
		}
		if (state.Tags.TryGetValue("unity.dragSellEntityId", out string value3) && !string.IsNullOrWhiteSpace(value3))
		{
			dictionary["unity.sellEntityId"] = value3;
		}
		return dictionary;
	}

	private static void AddTargetParameter(IDictionary<string, string> parameters, BattlegroundsEntity target, string sourceKey, string targetKey)
	{
		if (target.Tags.TryGetValue(sourceKey, out string value) && !string.IsNullOrWhiteSpace(value))
		{
			parameters[targetKey] = value;
		}
	}

	private static IReadOnlyDictionary<string, string> BuildControlParameters(BattlegroundsGameState state, string controlName)
	{
		Dictionary<string, string> dictionary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["hsauto.nativeBattlegroundsAction"] = controlName };
		if (state.Tags.TryGetValue("unity." + controlName + "Path", out string value) && !string.IsNullOrWhiteSpace(value))
		{
			dictionary["unity.path"] = value;
		}
		if (state.Tags.TryGetValue("unity." + controlName + "InstanceId", out string value2) && !string.IsNullOrWhiteSpace(value2))
		{
			dictionary["unity.instanceId"] = value2;
		}
		(string, string)[] array = new (string, string)[3]
		{
			("EntityId", "unity.entityId"),
			("CardId", "unity.cardId"),
			("ZonePos", "unity.zonePos")
		};
		for (int i = 0; i < array.Length; i++)
		{
			var (text, key) = array[i];
			if (state.Tags.TryGetValue("unity." + controlName + text, out string value3) && !string.IsNullOrWhiteSpace(value3))
			{
				dictionary[key] = value3;
			}
		}
		return dictionary;
	}

	private static bool IsHeroChoice(BattlegroundsEntity entity)
	{
		if (entity.Zone == BattlegroundsZone.Discover)
		{
			return entity.CardId.Contains("HERO", StringComparison.OrdinalIgnoreCase);
		}
		return false;
	}

	private static int ReadIntTag(BattlegroundsEntity entity, string key, int defaultValue)
	{
		if (!entity.Tags.TryGetValue(key, out string value) || !int.TryParse(value, out var result))
		{
			return defaultValue;
		}
		return result;
	}

	private static int ReadStateIntTag(BattlegroundsGameState state, string key, int defaultValue)
	{
		if (!state.Tags.TryGetValue(key, out string value) || !int.TryParse(value, out var result))
		{
			return defaultValue;
		}
		return result;
	}

	private static bool ReadStateBoolTag(BattlegroundsGameState state, string key)
	{
		if (state.Tags.TryGetValue(key, out string value))
		{
			if (!bool.TryParse(value, out var result))
			{
				return value == "1";
			}
			return result;
		}
		return false;
	}

	private static bool IsLikelyTargetedSpell(BattlegroundsEntity entity)
	{
		string text = entity.CardId + " " + entity.Name;
		if (entity.IsSpell)
		{
			if (!text.Contains("Banana", StringComparison.OrdinalIgnoreCase) && !text.Contains("香蕉", StringComparison.OrdinalIgnoreCase) && !text.Contains("强固", StringComparison.OrdinalIgnoreCase) && !text.Contains("附魔链索", StringComparison.OrdinalIgnoreCase) && !text.Contains("尖利箭矢", StringComparison.OrdinalIgnoreCase) && !text.Contains("暴风城之力", StringComparison.OrdinalIgnoreCase) && !text.Contains("鲜血宝石", StringComparison.OrdinalIgnoreCase) && !text.Contains("使一个", StringComparison.OrdinalIgnoreCase))
			{
				return text.Contains("目标", StringComparison.OrdinalIgnoreCase);
			}
			return true;
		}
		return false;
	}

	private static bool RequiresFriendlySpellTarget(BattlegroundsEntity entity)
	{
		if (entity.Tags.TryGetValue("unity.requiresTarget", out string value) && bool.TryParse(value, out var result))
		{
			return result;
		}
		return IsLikelyTargetedSpell(entity);
	}

	private static IReadOnlySet<string> ReadValidTargetEntityIds(BattlegroundsEntity entity)
	{
		if (!entity.Tags.TryGetValue("unity.validTargetEntityIds", out string value) || string.IsNullOrWhiteSpace(value))
		{
			return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		}
		return value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
	}

	private static bool IsLikelyTargetedHandMinion(BattlegroundsEntity entity)
	{
		if (entity.IsSpell)
		{
			return false;
		}
		if (entity.Tags.TryGetValue("unity.requiresTarget", out string value) && bool.TryParse(value, out var result))
		{
			return result;
		}
		string text = entity.CardId + " " + entity.Name;
		if (!text.Contains("BG35_702", StringComparison.OrdinalIgnoreCase) && !text.Contains("浪荡水手", StringComparison.OrdinalIgnoreCase) && !text.Contains("游荡水手", StringComparison.OrdinalIgnoreCase) && !text.Contains("浪蕩水手", StringComparison.OrdinalIgnoreCase) && !text.Contains("遊蕩水手", StringComparison.OrdinalIgnoreCase))
		{
			return text.Contains("Roving Sailor", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}
}
