using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Configuration;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public sealed class WildAggroShadowPriestConstructedStrategy : IConstructedStrategy
{
	private sealed record ShadowCardRule(int GoingFirst, int GoingSecond, int BasePlay, int HoldValue);

	private sealed class ShadowPriestPlanningProfile : IConstructedTurnPlanningProfile<ShadowState>
	{
		private readonly ConstructedGameState _root;

		private readonly ConstructedThreatEvaluator _threats;

		private readonly Dictionary<string, ConstructedEntity> _entities;

		private readonly IReadOnlyDictionary<string, ConstructedAction[]> _rootActions;

		private readonly int _visibleEnemyAttack;

		private readonly string _focusedTauntEntityId;

		public ShadowPriestPlanningProfile(ConstructedGameState root, ConstructedThreatEvaluator threats, string focusedTauntEntityId)
		{
			_root = root;
			_threats = threats;
			_focusedTauntEntityId = focusedTauntEntityId;
			IEnumerable<ConstructedEntity> first = root.Hand.Concat(root.FriendlyBoard).Concat(root.EnemyBoard);
			IEnumerable<ConstructedEntity> second;
			if ((object)root.LocalHeroPower != null)
			{
				IEnumerable<ConstructedEntity> enumerable = new _003C_003Ez__ReadOnlySingleElementList<ConstructedEntity>(root.LocalHeroPower);
				second = enumerable;
			}
			else
			{
				IEnumerable<ConstructedEntity> enumerable = Array.Empty<ConstructedEntity>();
				second = enumerable;
			}
			IEnumerable<ConstructedEntity> first2 = first.Concat(second);
			IEnumerable<ConstructedEntity> second2;
			if ((object)root.LocalHero != null)
			{
				IEnumerable<ConstructedEntity> enumerable = new _003C_003Ez__ReadOnlySingleElementList<ConstructedEntity>(root.LocalHero);
				second2 = enumerable;
			}
			else
			{
				IEnumerable<ConstructedEntity> enumerable = Array.Empty<ConstructedEntity>();
				second2 = enumerable;
			}
			IEnumerable<ConstructedEntity> first3 = first2.Concat(second2);
			IEnumerable<ConstructedEntity> second3;
			if ((object)root.OpponentHero != null)
			{
				IEnumerable<ConstructedEntity> enumerable = new _003C_003Ez__ReadOnlySingleElementList<ConstructedEntity>(root.OpponentHero);
				second3 = enumerable;
			}
			else
			{
				IEnumerable<ConstructedEntity> enumerable = Array.Empty<ConstructedEntity>();
				second3 = enumerable;
			}
			_entities = first3.Concat(second3).GroupBy((ConstructedEntity entity) => entity.EntityId, StringComparer.OrdinalIgnoreCase).ToDictionary((IGrouping<string, ConstructedEntity> group) => group.Key, (IGrouping<string, ConstructedEntity> group) => group.First(), StringComparer.OrdinalIgnoreCase);
			_rootActions = root.CurrentPlayableActions.Where((ConstructedAction action) => !string.IsNullOrWhiteSpace(action.SourceEntityId)).GroupBy((ConstructedAction action) => action.SourceEntityId, StringComparer.OrdinalIgnoreCase).ToDictionary((IGrouping<string, ConstructedAction> group) => group.Key, (IGrouping<string, ConstructedAction> group) => group.ToArray(), StringComparer.OrdinalIgnoreCase);
			_visibleEnemyAttack = root.EnemyBoard.Where((ConstructedEntity card) => card.CanAttack || card.Attack > 0).Sum((ConstructedEntity card) => Math.Max(0, card.Attack));
		}

		public ShadowState CreateInitialState(ConstructedGameState state)
		{
			Dictionary<string, int> enemyMinionHealth = state.EnemyBoard.ToDictionary((ConstructedEntity card) => card.EntityId, (ConstructedEntity card) => card.Health, StringComparer.OrdinalIgnoreCase);
			bool paperAngelInHand = state.Hand.Any((ConstructedEntity card) => Is(card, "TOY_381"));
			bool heroPowerUsed = IsHeroPowerUnavailableAfterUse(state, paperAngelInHand);
			return new ShadowState(state.ManaAvailable, state.HeroHealth + state.HeroArmor, state.OpponentHealth + state.OpponentArmor, state.Hand.Select((ConstructedEntity card) => card.EntityId).ToHashSet(StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.OrdinalIgnoreCase), enemyMinionHealth, (from card in state.EnemyBoard
				where card.HasDivineShield
				select card.EntityId).ToHashSet(StringComparer.OrdinalIgnoreCase), _focusedTauntEntityId, new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase), state.FriendlyBoard.Count, Enumerable.Count(state.FriendlyBoard, (ConstructedEntity card) => Is(card, "SW_446")), Enumerable.Count(state.FriendlyBoard, (ConstructedEntity card) => Is(card, "GDB_310")), Enumerable.Count(state.FriendlyBoard, (ConstructedEntity card) => Is(card, "WON_065")), state.FriendlyBoard.Any((ConstructedEntity card) => Is(card, "TOY_381")), heroPowerUsed, HasTurnDamageTag(state), OracleSpellburstPending: false, 0, 0, CoinFollowUpPending: false, Lethal: false);
		}

		public string GetStateKey(ShadowState state)
		{
			return string.Join(";", state.Mana, state.HeroHealth, state.EnemyHealth, string.Join(",", state.Hand.OrderBy((string id) => id, StringComparer.Ordinal)), string.Join(",", state.UsedSources.OrderBy((string id) => id, StringComparer.Ordinal)), string.Join(",", from pair in state.EnemyMinionHealth
				orderby pair.Key
				select $"{pair.Key}:{pair.Value}"), string.Join(",", state.EnemyDivineShields.OrderBy((string id) => id, StringComparer.Ordinal)), state.FocusedTauntEntityId, state.BoardCount, state.VoidtouchCount, state.OracleCount, state.SurgeonCount, state.PaperAngel, state.HeroPowerUsed, state.AnyHeroDamaged, state.OracleSpellburstPending, state.EnemyDamageThisPlan, state.SelfDamageThisPlan, state.CoinFollowUpPending);
		}

		public IEnumerable<ConstructedAction> GenerateActions(ConstructedGameState observed, ShadowState state)
		{
			List<ConstructedAction> list = new List<ConstructedAction>();
			string reason;
			foreach (string entityId in state.Hand.OrderBy((string id) => _entities[id].CardId, StringComparer.Ordinal))
			{
				ConstructedEntity card = _entities[entityId];
				if ((card.Tags.TryGetValue("unity.hasResponse", out string value) && bool.TryParse(value, out var result) && !result && !_rootActions.ContainsKey(entityId)) || (IsCoinCard(card) && !CoinEnablesAllowedLine(state)) || EffectiveCost(card, state) > state.Mana || ((card.IsMinion || card.IsLocation) && state.BoardCount >= 7) || (Is(card, "SW_446") && !ShouldPlayVoidtouch(state)))
				{
					continue;
				}
				ConstructedAction[] array = _rootActions.GetValueOrDefault(entityId) ?? Array.Empty<ConstructedAction>();
				if (Is(card, "WW_331t"))
				{
					if (state.OracleCount <= 0)
					{
						if (!(from id in state.Hand
							where !string.Equals(id, entityId, StringComparison.OrdinalIgnoreCase)
							select _entities[id]).Any((ConstructedEntity candidate) => Is(candidate, "GDB_310")) && (!(from id in state.Hand
							where !string.Equals(id, entityId, StringComparison.OrdinalIgnoreCase)
							select _entities[id]).Any((ConstructedEntity candidate) => candidate.IsMinion && EffectiveCost(candidate, state) <= state.Mana && state.BoardCount < 7) || state.Mana > 5))
						{
							list.AddRange(array.Where((ConstructedAction action) => action.Type == ConstructedActionType.TradeCard));
						}
						continue;
					}
					ConstructedAction[] array2 = (from action in array
						where action.Type == ConstructedActionType.PlayCardWithTarget
						where string.Equals(action.TargetEntityId, observed.OpponentHero?.EntityId, StringComparison.OrdinalIgnoreCase) || (!string.IsNullOrWhiteSpace(action.TargetEntityId) && state.EnemyMinionHealth.GetValueOrDefault(action.TargetEntityId) > 0)
						select action).ToArray();
					if (array2.Length != 0)
					{
						list.AddRange(array2);
					}
					else
					{
						if (observed.CurrentPlayableActions.Any((ConstructedAction action) =>
						{
							bool result2 = default;
							return (action.Parameters.TryGetValue("unity.internalOption", out string value3) && bool.TryParse(value3, out result2)) & result2;
						}))
						{
							continue;
						}
						ConstructedEntity opponentHero = observed.OpponentHero;
						if ((object)opponentHero != null && !opponentHero.HasImmune)
						{
							list.Add(FromCurrentOrNew(Array.Empty<ConstructedAction>(), ConstructedActionType.PlayCardWithTarget, card, opponentHero));
						}
						foreach (ConstructedEntity item in observed.EnemyBoard.Where((ConstructedEntity target) => state.EnemyMinionHealth.GetValueOrDefault(target.EntityId) > 0 && !target.HasImmune && ConstructedActionRules.IsTargetAllowed(observed, ConstructedActionType.PlayCardWithTarget, card, target, out string _)))
						{
							list.Add(FromCurrentOrNew(Array.Empty<ConstructedAction>(), ConstructedActionType.PlayCardWithTarget, card, item));
						}
					}
				}
				else if (Is(card, "NX2_019"))
				{
					if (array.Length != 0)
					{
						HashSet<string> livingEnemyIds = (from target in observed.EnemyBoard
							where state.EnemyMinionHealth.GetValueOrDefault(target.EntityId) > 0
							select target.EntityId).ToHashSet(StringComparer.OrdinalIgnoreCase);
						list.AddRange(array.Where((ConstructedAction action) => action.Type == ConstructedActionType.PlayCardWithTarget && !string.IsNullOrWhiteSpace(action.TargetEntityId) && livingEnemyIds.Contains(action.TargetEntityId)));
						continue;
					}
					foreach (ConstructedEntity item2 in observed.EnemyBoard.Where((ConstructedEntity target) => state.EnemyMinionHealth.GetValueOrDefault(target.EntityId) > 0))
					{
						if (ConstructedActionRules.IsTargetAllowed(observed, ConstructedActionType.PlayCardWithTarget, card, item2, out reason))
						{
							list.Add(FromCurrentOrNew(array, ConstructedActionType.PlayCardWithTarget, card, item2));
						}
					}
				}
				else
				{
					list.Add(FromCurrentOrNew(array, ConstructedActionType.PlayCard, card, null));
				}
			}
			if (!state.HeroPowerUsed)
			{
				ConstructedEntity localHeroPower = observed.LocalHeroPower;
				if ((object)localHeroPower != null && ((!state.PaperAngel) ? localHeroPower.Cost : 0) <= state.Mana)
				{
					ConstructedAction[] array3 = _rootActions.GetValueOrDefault(localHeroPower.EntityId) ?? Array.Empty<ConstructedAction>();
					if (array3.Length != 0)
					{
						list.AddRange(from action in array3.Where((ConstructedAction action) =>
							{
								ConstructedActionType type = action.Type;
								return (uint)(type - 8) <= 1u;
							})
							where action.Type == ConstructedActionType.UseHeroPower || string.Equals(action.TargetEntityId, observed.OpponentHero?.EntityId, StringComparison.OrdinalIgnoreCase) || (!string.IsNullOrWhiteSpace(action.TargetEntityId) && state.EnemyMinionHealth.GetValueOrDefault(action.TargetEntityId) > 0)
							select action);
					}
					else
					{
						ConstructedEntity opponentHero2 = observed.OpponentHero;
						if ((object)opponentHero2 != null && !opponentHero2.HasImmune)
						{
							list.Add(FromCurrentOrNew(array3, ConstructedActionType.UseHeroPowerWithTarget, localHeroPower, opponentHero2));
						}
						foreach (ConstructedEntity item3 in observed.EnemyBoard.Where((ConstructedEntity target) => state.EnemyMinionHealth.GetValueOrDefault(target.EntityId) > 0 && !target.HasImmune))
						{
							if (ConstructedActionRules.IsTargetAllowed(observed, ConstructedActionType.UseHeroPowerWithTarget, localHeroPower, item3, out reason))
							{
								list.Add(FromCurrentOrNew(array3, ConstructedActionType.UseHeroPowerWithTarget, localHeroPower, item3));
							}
						}
					}
				}
			}
			foreach (ConstructedEntity item4 in observed.FriendlyBoard.Where((ConstructedEntity constructedEntity) => constructedEntity.IsLocation && !state.UsedSources.Contains(constructedEntity.EntityId)))
			{
				HashSet<string> friendlyIds = observed.FriendlyBoard.Select((ConstructedEntity constructedEntity) => constructedEntity.EntityId).ToHashSet(StringComparer.OrdinalIgnoreCase);
				list.AddRange(from action in (_rootActions.GetValueOrDefault(item4.EntityId) ?? Array.Empty<ConstructedAction>()).Where((ConstructedAction action) =>
					{
						ConstructedActionType type = action.Type;
						return (uint)(type - 10) <= 1u;
					})
					where !string.IsNullOrWhiteSpace(action.TargetEntityId) && friendlyIds.Contains(action.TargetEntityId)
					select action);
			}
			foreach (ConstructedAction item5 in observed.CurrentPlayableActions.Where((ConstructedAction action) => action.Type == ConstructedActionType.Attack && !state.UsedSources.Contains(action.SourceEntityId ?? "")))
			{
				if (item5.TargetEntityId == null || !state.EnemyMinionHealth.TryGetValue(item5.TargetEntityId, out var value2) || value2 > 0)
				{
					list.Add(item5);
				}
			}
			if (state.CoinFollowUpPending)
			{
				HashSet<string> allowed = AllowedCoinFollowUpSourceIds(state);
				list = list.Where((ConstructedAction action) => !string.IsNullOrWhiteSpace(action.SourceEntityId) && allowed.Contains(action.SourceEntityId)).ToList();
			}
			if (BestAffordableDirectDamage(list, state, includeHeroPower: false) >= state.EnemyHealth)
			{
				return from @group in list.Where((ConstructedAction action) => IsDirectFaceDamageAction(action, state) || IsShadowBomberAction(action)).GroupBy((ConstructedAction action) => $"{action.Type}|{action.SourceEntityId}|{action.TargetEntityId}", StringComparer.OrdinalIgnoreCase)
					select @group.First();
			}
			if (HasCurrentTurnLethal(list, state))
			{
				return from @group in list.Where((ConstructedAction action) => IsLethalLineAction(action, state)).GroupBy((ConstructedAction action) => $"{action.Type}|{action.SourceEntityId}|{action.TargetEntityId}", StringComparer.OrdinalIgnoreCase)
					select @group.First();
			}
			if (!string.IsNullOrWhiteSpace(state.FocusedTauntEntityId) && state.EnemyMinionHealth.GetValueOrDefault(state.FocusedTauntEntityId) > 0)
			{
				ConstructedEntity? valueOrDefault = _entities.GetValueOrDefault(state.FocusedTauntEntityId);
				if ((object)valueOrDefault != null && valueOrDefault.HasTaunt)
				{
					ConstructedAction[] array4 = list.Where((ConstructedAction action) => IsEnemyMinionDamageAction(action) && string.Equals(action.TargetEntityId, state.FocusedTauntEntityId, StringComparison.OrdinalIgnoreCase)).ToArray();
					if (array4.Length != 0)
					{
						if (state.EnemyDivineShields.Contains(state.FocusedTauntEntityId))
						{
							IEnumerable<ConstructedAction> first = array4.Where((ConstructedAction action) => action.Type == ConstructedActionType.UseHeroPowerWithTarget);
							int minAttack = (from action in array4
								where action.Type == ConstructedActionType.Attack
								select _entities.GetValueOrDefault(action.SourceEntityId ?? "")?.Attack ?? int.MaxValue).DefaultIfEmpty(int.MaxValue).Min();
							IEnumerable<ConstructedAction> second = array4.Where((ConstructedAction action) => action.Type == ConstructedActionType.Attack && (_entities.GetValueOrDefault(action.SourceEntityId ?? "")?.Attack ?? int.MaxValue) == minAttack);
							ConstructedAction[] array5 = first.Concat(second).ToArray();
							if (array5.Length != 0)
							{
								return array5;
							}
						}
						return array4;
					}
				}
			}
			IEnumerable<ConstructedAction> source = list.Where((ConstructedAction action) =>
			{
				ConstructedActionType type = action.Type;
				bool flag4 = (uint)(type - 5) <= 1u;
				ConstructedEntity value3;
				return flag4 && !string.IsNullOrWhiteSpace(action.SourceEntityId) && state.Hand.Contains(action.SourceEntityId) && _entities.TryGetValue(action.SourceEntityId, out value3) && Is(value3, "WON_065");
			});
			if (source.Any())
			{
				return from @group in source.GroupBy((ConstructedAction action) => $"{action.Type}|{action.SourceEntityId}|{action.TargetEntityId}", StringComparer.OrdinalIgnoreCase)
					select @group.First();
			}
			if (state.OracleCount > 0 && TotalSpellPower(state) > 0)
			{
				IEnumerable<ConstructedAction> source2 = list.Where((ConstructedAction action) => !string.IsNullOrWhiteSpace(action.SourceEntityId) && _entities.TryGetValue(action.SourceEntityId, out ConstructedEntity value3) && Is(value3, "WW_331t"));
				if (source2.Any())
				{
					return from @group in source2.GroupBy((ConstructedAction action) => $"{action.Type}|{action.SourceEntityId}|{action.TargetEntityId}", StringComparer.OrdinalIgnoreCase)
						select @group.First();
				}
			}
			ConstructedAction[] array6 = HeroPowerDirectClearActions(list, state).ToArray();
			if (array6.Length != 0)
			{
				ConstructedAction[] array7 = array6.Where((ConstructedAction action) =>
				{
					if (!string.IsNullOrWhiteSpace(action.TargetEntityId))
					{
						ConstructedEntity valueOrDefault2 = _entities.GetValueOrDefault(action.TargetEntityId);
						if ((object)valueOrDefault2 != null)
						{
							if (!valueOrDefault2.HasTaunt)
							{
								return HasLifesteal(valueOrDefault2);
							}
							return true;
						}
					}
					return false;
				}).ToArray();
				if (array7.Length != 0)
				{
					return array7;
				}
				ConstructedEntity localHeroPower2 = _root.LocalHeroPower;
				if ((object)localHeroPower2 != null && EffectiveCost(localHeroPower2, state) == 0)
				{
					return array6;
				}
				ConstructedAction[] array8 = list.Where((ConstructedAction action) =>
				{
					ConstructedActionType type = action.Type;
					bool flag4 = (uint)(type - 5) <= 1u;
					ConstructedEntity value3;
					return flag4 && !string.IsNullOrWhiteSpace(action.SourceEntityId) && state.Hand.Contains(action.SourceEntityId) && _entities.TryGetValue(action.SourceEntityId, out value3) && Is(value3, "TOY_381") && EffectiveCost(value3, state) <= state.Mana;
				}).ToArray();
				if (array8.Length != 0)
				{
					return array8;
				}
				HashSet<string> paidClearKeys = array6.Select((ConstructedAction action) => $"{action.Type}|{action.SourceEntityId}|{action.TargetEntityId}").ToHashSet(StringComparer.OrdinalIgnoreCase);
				list = list.Where((ConstructedAction action) => !paidClearKeys.Contains($"{action.Type}|{action.SourceEntityId}|{action.TargetEntityId}")).ToList();
			}
			IEnumerable<ConstructedAction> source3 = list.Where((ConstructedAction action) =>
			{
				ConstructedActionType type = action.Type;
				bool flag4 = (uint)(type - 5) <= 1u;
				ConstructedEntity value3;
				return flag4 && !string.IsNullOrWhiteSpace(action.SourceEntityId) && state.Hand.Contains(action.SourceEntityId) && _entities.TryGetValue(action.SourceEntityId, out value3) && (value3.IsMinion || value3.IsLocation) && (!Is(value3, "FIR_777") || state.HeroPowerUsed);
			});
			bool flag = state.EnemyHealth <= 2 + ((state.VoidtouchCount > 0) ? 1 : 0);
			bool flag2 = !state.AnyHeroDamaged && state.Hand.Any((string id) => Is(_entities[id], "SW_444"));
			if (observed.ManaTotal <= 4 && source3.Any() && !flag && !flag2)
			{
				list = list.Where((ConstructedAction action) =>
				{
					ConstructedActionType type = action.Type;
					bool flag4 = (uint)(type - 8) <= 1u;
					ConstructedEntity value3;
					return !flag4 || string.IsNullOrWhiteSpace(action.SourceEntityId) || !_entities.TryGetValue(action.SourceEntityId, out value3) || EffectiveCost(value3, state) == 0;
				}).ToList();
			}
			if (observed.ManaTotal <= 4 && !state.OracleSpellburstPending && state.VoidtouchCount == 0)
			{
				list = list.Where((ConstructedAction action) => !IsHeldBurstSpell(action)).ToList();
			}
			if (list.Any(IsUsefulActionBeforeBurst))
			{
				list = list.Where((ConstructedAction action) => !IsHeldBurstSpell(action) || (state.OracleSpellburstPending && IsAcupuncture(action))).ToList();
			}
			IEnumerable<ConstructedAction> source4 = list.Where((ConstructedAction action) =>
			{
				ConstructedActionType type = action.Type;
				bool flag4 = (uint)(type - 5) <= 1u;
				ConstructedEntity value3;
				return flag4 && !string.IsNullOrWhiteSpace(action.SourceEntityId) && _entities.TryGetValue(action.SourceEntityId, out value3) && Is(value3, "REV_290");
			});
			if (ReadyAttackerIds().Count > 0 && source4.Any())
			{
				return from @group in source4.GroupBy((ConstructedAction action) => $"{action.Type}|{action.SourceEntityId}|{action.TargetEntityId}", StringComparer.OrdinalIgnoreCase)
					select @group.First();
			}
			HashSet<string> readyAttackers = ReadyAttackerIds();
			IEnumerable<ConstructedAction> source5 = list.Where((ConstructedAction action) => action.Type == ConstructedActionType.UseLocationWithTarget && !string.IsNullOrWhiteSpace(action.TargetEntityId) && readyAttackers.Contains(action.TargetEntityId) && !state.UsedSources.Contains(action.TargetEntityId));
			if (source5.Any())
			{
				return from @group in source5.GroupBy((ConstructedAction action) => $"{action.Type}|{action.SourceEntityId}|{action.TargetEntityId}", StringComparer.OrdinalIgnoreCase)
					select @group.First();
			}
			string playableVoidtouch = state.Hand.FirstOrDefault((string id) => Is(_entities[id], "SW_446") && EffectiveCost(_entities[id], state) <= state.Mana);
			if (observed.ManaTotal <= 4 && HasFullManaNonVoidBoardLine(state) && !string.IsNullOrWhiteSpace(playableVoidtouch))
			{
				list = list.Where((ConstructedAction action) => !string.Equals(action.SourceEntityId, playableVoidtouch, StringComparison.OrdinalIgnoreCase)).ToList();
			}
			else if (!string.IsNullOrWhiteSpace(playableVoidtouch) && ShouldPlayVoidtouch(state))
			{
				return from @group in list.Where((ConstructedAction action) => string.Equals(action.SourceEntityId, playableVoidtouch, StringComparison.OrdinalIgnoreCase)).GroupBy((ConstructedAction action) => $"{action.Type}|{action.SourceEntityId}|{action.TargetEntityId}", StringComparer.OrdinalIgnoreCase)
					select @group.First();
			}
			bool flag3 = state.Hand.Any((string id) => Is(_entities[id], "DS1_233") || Is(_entities[id], "VAC_419"));
			if (flag3 && state.Hand.Any((string id) => Is(_entities[id], "SW_446")) && state.Hand.Any((string id) => Is(_entities[id], "GDB_310")) && state.VoidtouchCount == 0 && ShouldPlayVoidtouch(state))
			{
				list = list.Where((ConstructedAction action) => string.Equals(action.SourceEntityId, state.Hand.First((string id) => Is(_entities[id], "SW_446")), StringComparison.OrdinalIgnoreCase)).ToList();
			}
			else if (flag3 && state.VoidtouchCount > 0 && state.OracleCount == 0 && state.Hand.Any((string id) => Is(_entities[id], "GDB_310")))
			{
				list = list.Where((ConstructedAction action) => string.Equals(action.SourceEntityId, state.Hand.First((string id) => Is(_entities[id], "GDB_310")), StringComparison.OrdinalIgnoreCase)).ToList();
			}
			else if (state.AnyHeroDamaged && state.Hand.Any((string id) => Is(_entities[id], "SW_444")))
			{
				string fraud = state.Hand.First((string id) => Is(_entities[id], "SW_444"));
				list = list.Where((ConstructedAction action) => string.Equals(action.SourceEntityId, fraud, StringComparison.OrdinalIgnoreCase)).ToList();
			}
			else if (state.EnemyDamageThisPlan > 0)
			{
				string freeWing = state.Hand.FirstOrDefault((string id) => Is(_entities[id], "YOD_032") && EffectiveCost(_entities[id], state) == 0);
				if (!string.IsNullOrWhiteSpace(freeWing))
				{
					list = list.Where((ConstructedAction action) => string.Equals(action.SourceEntityId, freeWing, StringComparison.OrdinalIgnoreCase)).ToList();
				}
			}
			return from @group in list.GroupBy((ConstructedAction action) => $"{action.Type}|{action.SourceEntityId}|{action.TargetEntityId}", StringComparer.OrdinalIgnoreCase)
				select @group.First();
		}

		public ConstructedActionEvaluation TryApply(ConstructedGameState observed, ShadowState state, ConstructedAction action, out ShadowState nextState)
		{
			nextState = state;
			if (string.IsNullOrWhiteSpace(action.SourceEntityId) || !_entities.TryGetValue(action.SourceEntityId, out ConstructedEntity value))
			{
				return Illegal(action, "源实体不存在");
			}
			bool flag = action.Type == ConstructedActionType.TradeCard;
			int num;
			ConstructedActionType type;
			bool flag2;
			if (flag)
			{
				num = 1;
			}
			else
			{
				type = action.Type;
				flag2 = ((type == ConstructedActionType.Attack || (uint)(type - 10) <= 1u) ? true : false);
				num = ((!flag2) ? EffectiveCost(value, state) : 0);
			}
			int num2 = num;
			if (num2 > state.Mana)
			{
				return Illegal(action, "费用不足");
			}
			HashSet<string> hashSet = new HashSet<string>(state.Hand, StringComparer.OrdinalIgnoreCase);
			HashSet<string> hashSet2 = new HashSet<string>(state.UsedSources, StringComparer.OrdinalIgnoreCase);
			Dictionary<string, int> enemyMinions = new Dictionary<string, int>(state.EnemyMinionHealth, StringComparer.OrdinalIgnoreCase);
			HashSet<string> enemyDivineShields = new HashSet<string>(state.EnemyDivineShields, StringComparer.OrdinalIgnoreCase);
			string focusedTauntEntityId = state.FocusedTauntEntityId;
			Dictionary<string, int> dictionary = new Dictionary<string, int>(state.AttackBuffs, StringComparer.OrdinalIgnoreCase);
			Dictionary<string, double> scoreParts = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
			int mana = state.Mana - num2;
			int heroHealth = state.HeroHealth;
			int enemyHealth = state.EnemyHealth;
			int num3 = state.BoardCount;
			int num4 = state.VoidtouchCount;
			int num5 = state.OracleCount;
			int num6 = state.SurgeonCount;
			bool flag3 = state.PaperAngel;
			bool flag4 = state.HeroPowerUsed;
			bool anyHeroDamaged = state.AnyHeroDamaged;
			bool flag5 = state.OracleSpellburstPending;
			int newEnemyDamage = 0;
			int newSelfDamage = 0;
			double score = 0.0;
			bool replanAfter = false;
			bool coinFollowUpPending = state.CoinFollowUpPending;
			if (state.Hand.Contains(value.EntityId))
			{
				hashSet.Remove(value.EntityId);
			}
			type = action.Type;
			if ((type == ConstructedActionType.Attack || (uint)(type - 10) <= 1u) ? true : false)
			{
				hashSet2.Add(value.EntityId);
			}
			Add("费用利用", num2 * 3);
			if (IsCoinCard(value))
			{
				mana++;
				coinFollowUpPending = true;
				Add("幸运币机会成本", -15.0);
				if (!hashSet.Any((string id) => EffectiveCost(_entities[id], state with
				{
					Mana = mana
				}) > 0 && EffectiveCost(_entities[id], state with
				{
					Mana = mana
				}) <= mana))
				{
					return Illegal(action, "硬币后没有非零费跟进");
				}
			}
			else if (flag)
			{
				coinFollowUpPending = false;
				if (!value.IsTradeable || !_rootActions.GetValueOrDefault(value.EntityId, Array.Empty<ConstructedAction>()).Any((ConstructedAction item) => item.Type == ConstructedActionType.TradeCard))
				{
					return Illegal(action, "没有内部交易选项");
				}
				Add("交易", 30 + (hashSet.All((string id) => EffectiveCost(_entities[id], state) > state.Mana) ? 25 : 0));
				replanAfter = true;
			}
			else
			{
				type = action.Type;
				if ((uint)(type - 10) <= 1u)
				{
					coinFollowUpPending = false;
					if (value.LocationCooldown > 0)
					{
						return Illegal(action, "地标冷却");
					}
					if (string.IsNullOrWhiteSpace(action.TargetEntityId) || !_root.FriendlyBoard.Any((ConstructedEntity card) => string.Equals(card.EntityId, action.TargetEntityId, StringComparison.OrdinalIgnoreCase)))
					{
						return Illegal(action, "赎罪教堂只能强化友方随从");
					}
					Add("地标抽牌", 42.0);
					Add("地标强化", 20.0);
					if (!string.IsNullOrWhiteSpace(action.TargetEntityId))
					{
						dictionary[action.TargetEntityId] = dictionary.GetValueOrDefault(action.TargetEntityId) + 2;
						ConstructedEntity? valueOrDefault = _entities.GetValueOrDefault(action.TargetEntityId);
						if ((object)valueOrDefault != null && valueOrDefault.CanAttack && !state.UsedSources.Contains(action.TargetEntityId) && ReadyAttackerIds().Contains(action.TargetEntityId))
						{
							Add("强化可攻击随从", 80.0);
						}
					}
					replanAfter = true;
				}
				else if (action.Type == ConstructedActionType.Attack)
				{
					coinFollowUpPending = false;
					int num7 = value.Attack + dictionary.GetValueOrDefault(value.EntityId);
					int value2;
					if (string.Equals(action.TargetEntityId, observed.OpponentHero?.EntityId, StringComparison.OrdinalIgnoreCase))
					{
						int damage = num7 + ((num4 > 0) ? 1 : 0);
						DealEnemy(damage);
						if (num4 > 0)
						{
							Add("虚触攻击增幅", 18.0);
						}
					}
					else if (!string.IsNullOrWhiteSpace(action.TargetEntityId) && enemyMinions.TryGetValue(action.TargetEntityId, out value2))
					{
						bool flag6 = ApplyMinionDamage(action.TargetEntityId, num7, num7);
						if (_entities.TryGetValue(action.TargetEntityId, out ConstructedEntity value3) && value3.Attack >= Math.Max(1, value.Health))
						{
							int num8 = Math.Max(10, value.Attack * 5 + value.Health * 2);
							Add(flag6 ? "交换损失" : "无效送怪", -(flag6 ? num8 : (num8 + 70)));
						}
					}
				}
				else if (value.IsHeroPower)
				{
					coinFollowUpPending = false;
					flag4 = true;
					Add("英雄技能基础", 16 + (flag3 ? 45 : 0));
					bool flag7 = string.Equals(action.TargetEntityId, observed.OpponentHero?.EntityId, StringComparison.OrdinalIgnoreCase);
					int damage2 = 2 + ((flag7 && num4 > 0) ? 1 : 0);
					ApplyTargetDamage(damage2);
				}
				else if (value.IsSpell)
				{
					coinFollowUpPending = false;
					int num9 = num5;
					if (Is(value, "VAC_419"))
					{
						int damage3 = 4 + num9 + ((num4 > 0) ? 1 : 0);
						DealEnemy(damage3);
						DealSelf(damage3);
						Add("针灸基础", 12.0);
						if (num4 > 0)
						{
							Add("C04", 55.0);
						}
						if (num5 > 0)
						{
							Add("C08", 68.0);
						}
					}
					else if (Is(value, "DS1_233"))
					{
						DealEnemy(5 + num9 + ((num4 > 0) ? 1 : 0));
						Add("心灵震爆基础", 10.0);
						if (num4 > 0)
						{
							Add("C05", 38.0);
						}
						if (num5 > 0)
						{
							Add("C07", 75.0);
						}
						if (num4 > 0 && num5 > 0)
						{
							Add("C17", 60.0);
						}
						if (state.EnemyHealth > 15 && num4 == 0 && num5 == 0)
						{
							Add("保留爆发组件", -40.0);
						}
					}
					else if (Is(value, "NX2_019"))
					{
						if (string.IsNullOrWhiteSpace(action.TargetEntityId) || !enemyMinions.TryGetValue(action.TargetEntityId, out var _))
						{
							return Illegal(action, "精神灼烧目标不是存活随从");
						}
						int damage4 = 2 + num9;
						Add("精神灼烧基础", 10.0);
						if (ApplyMinionDamage(action.TargetEntityId, damage4))
						{
							DealEnemy(3 + num9 + ((num4 > 0) ? 1 : 0));
							Add("C14", 55.0);
							if (num5 > 0)
							{
								Add("C09", 80.0);
							}
						}
						else
						{
							ConstructedEntity constructedEntity = _entities[action.TargetEntityId];
							string tier = _threats.Evaluate(constructedEntity, state.EnemyHealth <= 15).Tier;
							if ((!(tier == "S") && !(tier == "A")) || 1 == 0)
							{
								Add("未击杀普通目标", -45.0);
							}
							if (constructedEntity.HasDivineShield)
							{
								Add("仅破圣盾", -35.0);
							}
						}
					}
					else if (Is(value, "WW_331t"))
					{
						bool flag8 = string.Equals(action.TargetEntityId, observed.OpponentHero?.EntityId, StringComparison.OrdinalIgnoreCase);
						int num10 = TotalSpellPower(state) + ((flag8 && num4 > 0) ? 1 : 0);
						if (num10 <= 0)
						{
							return Illegal(action, "蛇油没有真实伤害时禁止施放");
						}
						if (string.IsNullOrWhiteSpace(action.TargetEntityId))
						{
							return Illegal(action, "蛇油施放缺少目标");
						}
						ApplyTargetDamage(num10);
					}
					else
					{
						Add("HDT通用法术", GenericSpellScore(value));
					}
					if (flag5)
					{
						Add("法术迸发抽两张", (observed.Hand.Count >= 9 && enemyHealth > 0) ? (-160) : 44);
						flag5 = false;
						replanAfter = true;
					}
				}
				else if (value.IsLocation)
				{
					coinFollowUpPending = false;
					num3++;
					Add("赎罪教堂", 105.0);
					if (state.CoinFollowUpPending)
					{
						Add("硬币跳教堂", 100.0);
					}
					replanAfter = true;
				}
				else
				{
					coinFollowUpPending = false;
					num3++;
					Rules.TryGetValue(value.CardId, out ShadowCardRule value5);
					Add("出牌基础", value5?.BasePlay ?? GenericMinionScore(value));
					Add("站场", value.Attack * 5 + value.Health * 2);
					if (num6 > 0)
					{
						Add("C12外科医师增益", num6 * 18);
						if (value.Health <= 3)
						{
							Add("关键低血随从", num6 * 5);
						}
					}
					switch (value.CardId.ToUpperInvariant())
					{
					case "GVG_009":
						DealEnemy(3 + ((num4 > 0) ? 1 : 0));
						DealSelf(3 + ((num4 > 0) ? 1 : 0));
						if (num4 > 0)
						{
							Add("C06", 30.0);
						}
						break;
					case "WW_331":
						Add("蛇油未来价值", 10.0);
						break;
					case "WON_065":
						num6++;
						if (state.SurgeonCount > 0)
						{
							Add("双外科医师", 25.0);
						}
						break;
					case "VAC_512":
						if (num6 > 0)
						{
							Add("海盗与外科医师", 65.0);
						}
						break;
					case "SW_444":
						if (anyHeroDamaged)
						{
							Add("C10触发抽牌", 57.0);
							replanAfter = true;
						}
						else
						{
							Add("浪费战吼", -35.0);
						}
						break;
					case "SW_446":
					{
						num4++;
						int count = ReadyFaceAttackerIds().Count;
						if (count >= 3)
						{
							Add("虚触三随从爆发", count * 42);
						}
						if (!hashSet.Any((string id) => IsHeroDamageCard(_entities[id])))
						{
							Add("无后续伤害", -25.0);
						}
						break;
					}
					case "CORE_SCH_713":
						Add("法术干扰", IsClass(observed.OpponentClass, "MAGE", "DRUID", "ROGUE", "WARLOCK", "PRIEST") ? 38 : 18);
						break;
					case "TOY_381":
						flag3 = true;
						if (!flag4)
						{
							Add("C01准备免费技能", 100.0);
						}
						if (hashSet.Any((string id) => Is(_entities[id], "FIR_777")))
						{
							Add("C03准备精魂", 45.0);
						}
						break;
					case "FIR_777":
						if (flag4)
						{
							Add("C02技能后精魂", 110.0);
						}
						else
						{
							Add("浪费战吼", -55.0);
						}
						break;
					case "REV_960":
						Add("保守下回合伤害", 36.0);
						break;
					case "GDB_310":
						num5++;
						flag5 = true;
						if (hashSet.Any((string id) => _entities[id].IsSpell))
						{
							Add("神谕者接法术", 55.0);
						}
						else
						{
							Add("浪费法术迸发", -45.0);
						}
						break;
					case "YOD_032":
						Add("邪翼蝠实时费用", WingScore(num2));
						break;
					}
				}
			}
			if (newSelfDamage > 0)
			{
				anyHeroDamaged = true;
				if (heroHealth <= 0 && enemyHealth > 0)
				{
					return Illegal(action, "自伤导致立即死亡");
				}
				if (state.HeroHealth <= 10 && heroHealth <= _visibleEnemyAttack && enemyHealth > 0)
				{
					return Illegal(action, "自伤后进入可见场攻斩杀");
				}
				num = state.HeroHealth;
				if (num >= 11 && num <= 15)
				{
					num = heroHealth - _visibleEnemyAttack;
					if (num >= 1 && num <= 2)
					{
						Add("自伤低安全边际", -80.0);
					}
				}
			}
			if (enemyHealth <= 0)
			{
				Add("确定斩杀", 10000.0);
			}
			Dictionary<string, string> dictionary2 = new Dictionary<string, string>(action.Parameters, StringComparer.OrdinalIgnoreCase)
			{
				["plan.cardId"] = (value.IsHeroPower ? "EX1_625t" : (IsCoinCard(value) ? "GAME_005" : value.CardId)),
				["plan.sourceName"] = (string.IsNullOrWhiteSpace(value.Name) ? value.CardId : value.Name),
				["plan.replanAfter"] = replanAfter.ToString()
			};
			if (scoreParts.ContainsKey("法术迸发抽两张"))
			{
				dictionary2["plan.waitForSpellburstDraw"] = "true";
			}
			if (state.CoinFollowUpPending)
			{
				dictionary2["plan.allowStaleManaAfterCoin"] = "true";
			}
			ConstructedAction constructedAction = action with { };
			ConstructedAction constructedAction2 = constructedAction;
			type = action.Type;
			flag2 = ((type == ConstructedActionType.Attack || (uint)(type - 10) <= 2u) ? true : false);
			constructedAction2.ExpectedCost = (flag2 ? ((int?)null) : new int?(num2));
			constructedAction.Parameters = dictionary2;
			constructedAction.ScoreBreakdown = scoreParts;
			constructedAction.Reason = string.Join("，", scoreParts.Select((KeyValuePair<string, double> pair) => $"{pair.Key} {pair.Value:+0.#;-0.#;0}"));
			ConstructedAction action2 = constructedAction;
			nextState = new ShadowState(mana, heroHealth, enemyHealth, hashSet, hashSet2, enemyMinions, enemyDivineShields, focusedTauntEntityId, dictionary, num3, num4, num5, num6, flag3, flag4, anyHeroDamaged, flag5, state.EnemyDamageThisPlan + newEnemyDamage, state.SelfDamageThisPlan + newSelfDamage, coinFollowUpPending, enemyHealth <= 0);
			return new ConstructedActionEvaluation(Legal: true, score, newEnemyDamage, newSelfDamage, num2, action2);
			void Add(string key, double num11)
			{
				score += num11;
				scoreParts[key] = scoreParts.GetValueOrDefault(key) + num11;
			}
			void AddKill(string targetId)
			{
				ConstructedEntity constructedEntity2 = _entities[targetId];
				ConstructedThreat constructedThreat = _threats.Evaluate(constructedEntity2, state.EnemyHealth <= 15);
				Add("击杀" + constructedThreat.Tier + "级威胁", (constructedThreat.Tier == "S") ? 150 : ((constructedThreat.Tier == "A") ? 90 : 45));
				if (constructedEntity2.HasTaunt)
				{
					Add("清除嘲讽打开攻击通道", 120.0);
				}
				if (HasLifesteal(constructedEntity2))
				{
					Add("阻止吸血回血", 100.0);
				}
			}
			bool ApplyMinionDamage(string targetId, int num12, int? attackSpentOnShield = null)
			{
				if (!enemyMinions.TryGetValue(targetId, out var value6))
				{
					return false;
				}
				ConstructedEntity valueOrDefault2 = _entities.GetValueOrDefault(targetId);
				if ((object)valueOrDefault2 != null && valueOrDefault2.HasTaunt)
				{
					if (string.IsNullOrWhiteSpace(focusedTauntEntityId))
					{
						focusedTauntEntityId = targetId;
					}
					replanAfter = true;
				}
				if (enemyDivineShields.Remove(targetId))
				{
					Add(((object)valueOrDefault2 != null && valueOrDefault2.HasTaunt) ? "破除嘲讽圣盾" : "破除圣盾", ((object)valueOrDefault2 != null && valueOrDefault2.HasTaunt) ? 120 : 30);
					if (attackSpentOnShield.HasValue && attackSpentOnShield.GetValueOrDefault() > 0)
					{
						Add("低攻随从破盾优先", -attackSpentOnShield.Value * 24);
					}
					return false;
				}
				int num11 = value6 - num12;
				enemyMinions[targetId] = num11;
				if (num11 > 0)
				{
					return false;
				}
				AddKill(targetId);
				if (string.Equals(focusedTauntEntityId, targetId, StringComparison.OrdinalIgnoreCase))
				{
					focusedTauntEntityId = "";
				}
				return true;
			}
			void ApplyTargetDamage(int damage5)
			{
				int value6;
				if (string.Equals(action.TargetEntityId, observed.OpponentHero?.EntityId, StringComparison.OrdinalIgnoreCase))
				{
					DealEnemy(damage5);
				}
				else if (!string.IsNullOrWhiteSpace(action.TargetEntityId) && enemyMinions.TryGetValue(action.TargetEntityId, out value6))
				{
					ApplyMinionDamage(action.TargetEntityId, damage5);
				}
			}
			void DealEnemy(int num11)
			{
				if (num11 > 0)
				{
					ConstructedEntity? opponentHero = observed.OpponentHero;
					if ((object)opponentHero == null || !opponentHero.HasImmune)
					{
						if (num11 < enemyHealth)
						{
							ConstructedEntity[] array = (from pair in enemyMinions
								where pair.Value > 0 && (_entities.GetValueOrDefault(pair.Key)?.HasTaunt ?? false)
								select _entities[pair.Key]).ToArray();
							if (array.Length != 0)
							{
								Add(array.Any(HasLifesteal) ? "未先处理吸血嘲讽" : "未先处理嘲讽", array.Any(HasLifesteal) ? (-120) : (-65));
							}
						}
						int num12 = Math.Min(enemyHealth, num11);
						enemyHealth -= num11;
						newEnemyDamage += num12;
						anyHeroDamaged = true;
						Add("敌方英雄确定伤害", num12 * DamageWeight(state.EnemyHealth));
					}
				}
			}
			void DealSelf(int num11)
			{
				if (num11 > 0)
				{
					ConstructedEntity? localHero = observed.LocalHero;
					if ((object)localHero == null || !localHero.HasImmune)
					{
						heroHealth -= num11;
						newSelfDamage += num11;
						Add("自伤风险", -num11 * SelfDamageWeight(state.HeroHealth));
					}
				}
			}
		}

		public double CompletionAdjustment(ConstructedGameState observed, ShadowState state)
		{
			return -state.Mana * 7 + ((state.EnemyHealth <= 0) ? 1000 : 0);
		}

		public bool IsTerminal(ShadowState state)
		{
			return state.Lethal;
		}

		private ConstructedAction FromCurrentOrNew(IReadOnlyList<ConstructedAction> current, ConstructedActionType type, ConstructedEntity source, ConstructedEntity? target)
		{
			return current.FirstOrDefault((ConstructedAction action) => action.Type == type && ((object)target == null || string.Equals(action.TargetEntityId, target.EntityId, StringComparison.OrdinalIgnoreCase))) ?? new ConstructedAction
			{
				Type = type,
				SourceEntityId = source.EntityId,
				TargetEntityId = target?.EntityId,
				Parameters = source.Tags,
				Reason = "规划器模拟后续合法动作，执行前由实时 OptionsPacket 复核"
			};
		}

		private int EffectiveCost(ConstructedEntity card, ShadowState state)
		{
			if (card.IsHeroPower && state.PaperAngel)
			{
				return 0;
			}
			if (!Is(card, "YOD_032"))
			{
				return card.Cost;
			}
			return Math.Max(0, card.Cost - state.EnemyDamageThisPlan);
		}

		private int TotalSpellPower(ShadowState state)
		{
			return state.OracleCount + _root.FriendlyBoard.Sum((ConstructedEntity card) => Math.Max(0, card.SpellDamage));
		}

		private bool IsHeroPowerUnavailableAfterUse(ConstructedGameState state, bool paperAngelInHand)
		{
			ConstructedEntity localHeroPower = state.LocalHeroPower;
			if ((object)localHeroPower == null)
			{
				return true;
			}
			if ((_rootActions.GetValueOrDefault(localHeroPower.EntityId) ?? Array.Empty<ConstructedAction>()).Any((ConstructedAction action) =>
			{
				ConstructedActionType type = action.Type;
				return (uint)(type - 8) <= 1u;
			}))
			{
				return false;
			}
			bool flag = state.CurrentPlayableActions.Any((ConstructedAction action) =>
			{
				bool result2 = default;
				return (action.Parameters.TryGetValue("unity.internalOption", out string value2) && bool.TryParse(value2, out result2)) & result2;
			});
			bool flag2 = localHeroPower.Tags.TryGetValue("unity.hasResponse", out string value) && bool.TryParse(value, out var result) && !result;
			bool flag3 = state.Tags.ContainsKey("constructed.actionStableMs") || state.Tags.ContainsKey("constructed.phaseStableMs");
			if (state.ManaAvailable >= localHeroPower.Cost && (flag | flag3))
			{
				return true;
			}
			if (paperAngelInHand)
			{
				return false;
			}
			if (!flag2)
			{
				if (flag)
				{
					return state.ManaAvailable >= localHeroPower.Cost;
				}
				return false;
			}
			return true;
		}

		private bool HasCurrentTurnLethal(IEnumerable<ConstructedAction> actions, ShadowState state)
		{
			ConstructedAction[] array = actions.ToArray();
			string enemyHeroId = _root.OpponentHero?.EntityId;
			return (from action in array
				where action.Type == ConstructedActionType.Attack && string.Equals(action.TargetEntityId, enemyHeroId, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(action.SourceEntityId)
				select action.SourceEntityId).Distinct(StringComparer.OrdinalIgnoreCase).Sum((string id) => Math.Max(0, _entities.GetValueOrDefault(id)?.Attack ?? 0) + state.AttackBuffs.GetValueOrDefault(id) + ((state.VoidtouchCount > 0) ? 1 : 0)) + BestAffordableDirectDamage(array, state, includeHeroPower: true) >= state.EnemyHealth;
		}

		private int BestAffordableDirectDamage(IReadOnlyList<ConstructedAction> actions, ShadowState state, bool includeHeroPower)
		{
			List<(int, int)> list = new List<(int, int)>();
			foreach (string entityId in state.Hand)
			{
				ConstructedEntity constructedEntity = _entities[entityId];
				if (!actions.Any((ConstructedAction action) =>
				{
					bool flag = string.Equals(action.SourceEntityId, entityId, StringComparison.OrdinalIgnoreCase);
					if (flag)
					{
						ConstructedActionType type = action.Type;
						bool flag2 = (uint)(type - 5) <= 1u;
						flag = flag2;
					}
					return flag;
				}))
				{
					continue;
				}
				int num;
				switch (constructedEntity.CardId.ToUpperInvariant())
				{
				case "DS1_233":
					num = 5 + state.OracleCount + ((state.VoidtouchCount > 0) ? 1 : 0);
					break;
				case "VAC_419":
					if (state.HeroHealth > 4 + state.OracleCount + ((state.VoidtouchCount > 0) ? 1 : 0))
					{
						num = 4 + state.OracleCount + ((state.VoidtouchCount > 0) ? 1 : 0);
						break;
					}
					goto default;
				case "WW_331T":
					num = TotalSpellPower(state) + ((state.VoidtouchCount > 0) ? 1 : 0);
					break;
				case "GVG_009":
					if (state.HeroHealth > 3 + ((state.VoidtouchCount > 0) ? 1 : 0))
					{
						num = 3 + ((state.VoidtouchCount > 0) ? 1 : 0);
						break;
					}
					goto default;
				default:
					num = 0;
					break;
				}
				int num2 = num;
				if (num2 > 0)
				{
					list.Add((EffectiveCost(constructedEntity, state), num2));
				}
			}
			string enemyHeroId = _root.OpponentHero?.EntityId;
			if (includeHeroPower && !state.HeroPowerUsed)
			{
				ConstructedEntity localHeroPower = _root.LocalHeroPower;
				if ((object)localHeroPower != null && actions.Any((ConstructedAction action) =>
				{
					ConstructedActionType type = action.Type;
					return (uint)(type - 8) <= 1u && (action.Type == ConstructedActionType.UseHeroPower || string.Equals(action.TargetEntityId, enemyHeroId, StringComparison.OrdinalIgnoreCase));
				}))
				{
					list.Add((EffectiveCost(localHeroPower, state), 2 + ((state.VoidtouchCount > 0) ? 1 : 0)));
				}
			}
			int num3 = 0;
			for (int num4 = 1; num4 < 1 << list.Count; num4++)
			{
				int num5 = 0;
				int num6 = 0;
				for (int num7 = 0; num7 < list.Count; num7++)
				{
					if ((num4 & (1 << num7)) != 0)
					{
						num5 += list[num7].Item1;
						num6 += list[num7].Item2;
					}
				}
				if (num5 <= state.Mana)
				{
					num3 = Math.Max(num3, num6);
				}
			}
			return num3;
		}

		private bool IsShadowBomberAction(ConstructedAction action)
		{
			if (!string.IsNullOrWhiteSpace(action.SourceEntityId) && _entities.TryGetValue(action.SourceEntityId, out ConstructedEntity value))
			{
				return Is(value, "GVG_009");
			}
			return false;
		}

		private bool IsLethalLineAction(ConstructedAction action, ShadowState state)
		{
			if (action.Type == ConstructedActionType.Attack)
			{
				return string.Equals(action.TargetEntityId, _root.OpponentHero?.EntityId, StringComparison.OrdinalIgnoreCase);
			}
			ConstructedActionType type = action.Type;
			if ((uint)(type - 8) <= 1u)
			{
				if (action.Type != ConstructedActionType.UseHeroPower)
				{
					return string.Equals(action.TargetEntityId, _root.OpponentHero?.EntityId, StringComparison.OrdinalIgnoreCase);
				}
				return true;
			}
			if (IsDirectFaceDamageAction(action, state))
			{
				return true;
			}
			return IsShadowBomberAction(action);
		}

		private bool IsDirectFaceDamageAction(ConstructedAction action, ShadowState state)
		{
			if (string.IsNullOrWhiteSpace(action.SourceEntityId) || !_entities.TryGetValue(action.SourceEntityId, out ConstructedEntity value))
			{
				return false;
			}
			if (state.Hand.Contains(value.EntityId))
			{
				if (!Is(value, "DS1_233") && (!Is(value, "VAC_419") || state.HeroHealth <= 4 + state.OracleCount + ((state.VoidtouchCount > 0) ? 1 : 0)))
				{
					if (Is(value, "WW_331t"))
					{
						return TotalSpellPower(state) > 0;
					}
					return false;
				}
				return true;
			}
			return false;
		}

		private bool IsHeldBurstSpell(ConstructedAction action)
		{
			if (!string.IsNullOrWhiteSpace(action.SourceEntityId) && _entities.TryGetValue(action.SourceEntityId, out ConstructedEntity value))
			{
				if (!Is(value, "DS1_233"))
				{
					return Is(value, "VAC_419");
				}
				return true;
			}
			return false;
		}

		private bool IsAcupuncture(ConstructedAction action)
		{
			if (!string.IsNullOrWhiteSpace(action.SourceEntityId) && _entities.TryGetValue(action.SourceEntityId, out ConstructedEntity value))
			{
				return Is(value, "VAC_419");
			}
			return false;
		}

		private IEnumerable<ConstructedAction> HeroPowerDirectClearActions(IEnumerable<ConstructedAction> actions, ShadowState state)
		{
			return (from action in actions
				where action.Type == ConstructedActionType.UseHeroPowerWithTarget
				where !string.IsNullOrWhiteSpace(action.TargetEntityId) && state.EnemyMinionHealth.TryGetValue(action.TargetEntityId, out var value) && value > 0 && value <= 2
				select action).Where((ConstructedAction action) =>
			{
				ConstructedEntity? valueOrDefault = _entities.GetValueOrDefault(action.TargetEntityId);
				return (object)valueOrDefault == null || !valueOrDefault.HasDivineShield;
			}).OrderByDescending((ConstructedAction action) =>
			{
				ConstructedEntity valueOrDefault = _entities.GetValueOrDefault(action.TargetEntityId);
				return ((object)valueOrDefault != null) ? _threats.Evaluate(valueOrDefault, state.EnemyHealth <= 15).Score : 0;
			});
		}

		private bool IsUsefulActionBeforeBurst(ConstructedAction action)
		{
			if (IsHeldBurstSpell(action) || string.IsNullOrWhiteSpace(action.SourceEntityId))
			{
				return false;
			}
			if (!_entities.TryGetValue(action.SourceEntityId, out ConstructedEntity value))
			{
				return false;
			}
			ConstructedActionType type = action.Type;
			bool flag = (uint)(type - 7) <= 5u;
			bool flag2 = flag;
			if (!flag2)
			{
				ConstructedActionType type2 = action.Type;
				bool flag3 = (uint)(type2 - 5) <= 1u;
				flag2 = flag3 && (value.IsMinion || value.IsLocation || IsCoinCard(value));
			}
			return flag2;
		}

		private bool CoinEnablesAllowedLine(ShadowState state)
		{
			ConstructedEntity[] array = (from id in state.Hand
				select _entities[id] into card
				where !IsCoinCard(card)
				select card).ToArray();
			int num = state.Mana + 1;
			bool flag = !state.HeroPowerUsed && array.Any((ConstructedEntity card) => Is(card, "TOY_381")) && array.Any((ConstructedEntity card) => Is(card, "FIR_777")) && state.Mana < 4 && num >= 4;
			bool flag2 = array.Any((ConstructedEntity card) => Is(card, "GDB_310")) && array.Any((ConstructedEntity card) => card.IsSpell && card.Cost <= 1) && state.Mana < 4 && num >= 4;
			bool flag3 = array.Any((ConstructedEntity card) => Is(card, "SW_446")) && array.Any((ConstructedEntity card) => Is(card, "VAC_419") || Is(card, "GVG_009")) && state.Mana < 3 && num >= 3;
			bool flag4 = array.Any((ConstructedEntity card) => Is(card, "CORE_SCH_713")) && IsClass(_root.OpponentClass, "MAGE", "DRUID", "ROGUE", "WARLOCK", "PRIEST") && state.Mana < 2 && num >= 2;
			bool flag5 = array.Any((ConstructedEntity card) => Is(card, "REV_290")) && _root.FriendlyBoard.Any((ConstructedEntity card) => card.IsMinion) && state.Mana < 3 && num >= 3;
			bool flag6 = CoinAddsAnEarlyMinion(state, array, num);
			bool flag7 = array.Any((ConstructedEntity card) => Is(card, "SW_446")) && ReadyFaceAttackerIds().Count >= 3 && state.Mana < 2 && num >= 2;
			return flag | flag2 | flag3 | flag4 | flag5 | flag6 | flag7;
		}

		private HashSet<string> AllowedCoinFollowUpSourceIds(ShadowState state)
		{
			HashSet<string> hashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			ConstructedEntity[] source = state.Hand.Select((string id) => _entities[id]).ToArray();
			if (!state.HeroPowerUsed && state.Mana >= 4 && source.Any((ConstructedEntity card) => Is(card, "FIR_777")))
			{
				foreach (ConstructedEntity item in source.Where((ConstructedEntity card) => Is(card, "TOY_381")))
				{
					hashSet.Add(item.EntityId);
				}
			}
			if (state.Mana >= 4 && source.Any((ConstructedEntity card) => card.IsSpell && card.Cost <= 1))
			{
				foreach (ConstructedEntity item2 in source.Where((ConstructedEntity card) => Is(card, "GDB_310")))
				{
					hashSet.Add(item2.EntityId);
				}
			}
			if (state.Mana >= 3 && source.Any((ConstructedEntity card) => Is(card, "VAC_419") || Is(card, "GVG_009")))
			{
				foreach (ConstructedEntity item3 in source.Where((ConstructedEntity card) => Is(card, "SW_446")))
				{
					hashSet.Add(item3.EntityId);
				}
			}
			if (state.Mana >= 2 && IsClass(_root.OpponentClass, "MAGE", "DRUID", "ROGUE", "WARLOCK", "PRIEST"))
			{
				foreach (ConstructedEntity item4 in source.Where((ConstructedEntity card) => Is(card, "CORE_SCH_713")))
				{
					hashSet.Add(item4.EntityId);
				}
			}
			if (state.Mana >= 3 && _root.FriendlyBoard.Any((ConstructedEntity card) => card.IsMinion))
			{
				foreach (ConstructedEntity item5 in source.Where((ConstructedEntity card) => Is(card, "REV_290")))
				{
					hashSet.Add(item5.EntityId);
				}
			}
			if (state.Mana >= 2 && ReadyFaceAttackerIds().Count >= 3)
			{
				foreach (ConstructedEntity item6 in source.Where((ConstructedEntity card) => Is(card, "SW_446")))
				{
					hashSet.Add(item6.EntityId);
				}
			}
			if (hashSet.Count == 0 && _root.ManaAvailable <= 3)
			{
				foreach (ConstructedEntity item7 in source.Where((ConstructedEntity card) => card.IsMinion && EffectiveCost(card, state) <= state.Mana && state.BoardCount < 7))
				{
					hashSet.Add(item7.EntityId);
				}
			}
			return hashSet;
		}

		private bool CoinAddsAnEarlyMinion(ShadowState state, IReadOnlyList<ConstructedEntity> cards, int manaWithCoin)
		{
			if (_root.ManaAvailable > 3 || state.BoardCount >= 7)
			{
				return false;
			}
			int count = 7 - state.BoardCount;
			int[] array = (from card in cards
				where card.IsMinion
				select EffectiveCost(card, state) into cost
				where cost >= 0
				orderby cost
				select cost).Take(count).ToArray();
			if (array.Length == 0)
			{
				return false;
			}
			return MaxAffordableCount(array, manaWithCoin) > MaxAffordableCount(array, state.Mana);
			static int MaxAffordableCount(IEnumerable<int> orderedCosts, int mana)
			{
				int num = 0;
				foreach (int orderedCost in orderedCosts)
				{
					if (orderedCost > mana)
					{
						break;
					}
					mana -= orderedCost;
					num++;
				}
				return num;
			}
		}

		private HashSet<string> ReadyFaceAttackerIds()
		{
			string enemyHeroId = _root.OpponentHero?.EntityId;
			return (from action in _root.CurrentPlayableActions
				where action.Type == ConstructedActionType.Attack && string.Equals(action.TargetEntityId, enemyHeroId, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(action.SourceEntityId)
				select action.SourceEntityId).ToHashSet(StringComparer.OrdinalIgnoreCase);
		}

		private HashSet<string> ReadyAttackerIds()
		{
			return (from action in _root.CurrentPlayableActions
				where action.Type == ConstructedActionType.Attack && !string.IsNullOrWhiteSpace(action.SourceEntityId)
				select action.SourceEntityId).ToHashSet(StringComparer.OrdinalIgnoreCase);
		}

		private bool ShouldPlayVoidtouch(ShadowState state)
		{
			if (state.Mana < 2 || state.BoardCount >= 7)
			{
				return false;
			}
			if (ReadyFaceAttackerIds().Count > 0)
			{
				return true;
			}
			int num = state.Mana - 2;
			string enemyHeroId = _root.OpponentHero?.EntityId;
			ConstructedEntity localHeroPower = _root.LocalHeroPower;
			if ((object)localHeroPower != null && !state.HeroPowerUsed && EffectiveCost(localHeroPower, state) <= num && !string.IsNullOrWhiteSpace(enemyHeroId) && (_rootActions.GetValueOrDefault(localHeroPower.EntityId) ?? Array.Empty<ConstructedAction>()).Any((ConstructedAction action) =>
			{
				ConstructedActionType type = action.Type;
				return (uint)(type - 8) <= 1u && (action.Type == ConstructedActionType.UseHeroPower || string.Equals(action.TargetEntityId, enemyHeroId, StringComparison.OrdinalIgnoreCase));
			}))
			{
				return true;
			}
			foreach (string item in state.Hand.Where((string id) => !Is(_entities[id], "SW_446")))
			{
				ConstructedEntity card = _entities[item];
				if (EffectiveCost(card, state) <= num && HasLiveOrFallbackPlayOption(card))
				{
					if (Is(card, "DS1_233"))
					{
						return true;
					}
					if (Is(card, "VAC_419") && state.HeroHealth > 5 + state.OracleCount)
					{
						return true;
					}
					if (Is(card, "GVG_009") && state.BoardCount <= 5 && state.HeroHealth > 4)
					{
						return true;
					}
					if (Is(card, "WW_331t") && TotalSpellPower(state) > 0)
					{
						return true;
					}
					if (Is(card, "NX2_019") && HasExactSpiritBurnKill(card, state))
					{
						return true;
					}
				}
			}
			return false;
		}

		private bool HasFullManaNonVoidBoardLine(ShadowState state)
		{
			if (state.Mana <= 0 || state.BoardCount >= 7)
			{
				return false;
			}
			int num = 7 - state.BoardCount;
			int[] array = (from id in state.Hand
				select _entities[id] into card
				where !Is(card, "SW_446")
				where card.IsMinion || card.IsLocation
				where HasLiveOrFallbackPlayOption(card)
				select EffectiveCost(card, state) into cost
				where cost > 0 && cost <= state.Mana
				select cost).ToArray();
			if (array.Length == 0)
			{
				return false;
			}
			bool[,] array2 = new bool[num + 1, state.Mana + 1];
			array2[0, 0] = true;
			int[] array3 = array;
			foreach (int num3 in array3)
			{
				for (int num4 = num - 1; num4 >= 0; num4--)
				{
					for (int num5 = state.Mana - num3; num5 >= 0; num5--)
					{
						if (array2[num4, num5])
						{
							array2[num4 + 1, num5 + num3] = true;
						}
					}
				}
			}
			for (int num6 = 1; num6 <= num; num6++)
			{
				if (array2[num6, state.Mana])
				{
					return true;
				}
			}
			return false;
		}

		private bool HasLiveOrFallbackPlayOption(ConstructedEntity card)
		{
			if ((_rootActions.GetValueOrDefault(card.EntityId) ?? Array.Empty<ConstructedAction>()).Any((ConstructedAction action) =>
			{
				ConstructedActionType type = action.Type;
				return (uint)(type - 5) <= 1u;
			}))
			{
				return true;
			}
			return !_root.CurrentPlayableActions.Any((ConstructedAction action) =>
			{
				bool result = default;
				return (action.Parameters.TryGetValue("unity.internalOption", out string value) && bool.TryParse(value, out result)) & result;
			});
		}

		private bool HasExactSpiritBurnKill(ConstructedEntity card, ShadowState state)
		{
			int damage = 2 + state.OracleCount;
			return (_rootActions.GetValueOrDefault(card.EntityId) ?? Array.Empty<ConstructedAction>()).Any((ConstructedAction action) => action.Type == ConstructedActionType.PlayCardWithTarget && !string.IsNullOrWhiteSpace(action.TargetEntityId) && state.EnemyMinionHealth.TryGetValue(action.TargetEntityId, out var value) && value > 0 && value <= damage);
		}

		private static int WingScore(int cost)
		{
			return cost switch
			{
				0 => 115, 
				1 => 88, 
				2 => 65, 
				3 => 42, 
				_ => 22, 
			};
		}

		private static int DamageWeight(int health)
		{
			if (health > 10)
			{
				if (health > 15)
				{
					return 18;
				}
				return 25;
			}
			return 34;
		}

		private static int SelfDamageWeight(int health)
		{
			if (health > 8)
			{
				if (health > 15)
				{
					return 8;
				}
				return 14;
			}
			return 28;
		}

		private static bool HasLifesteal(ConstructedEntity source)
		{
			if (!source.Mechanics.Any((string mechanic) => string.Equals(mechanic, "LIFESTEAL", StringComparison.OrdinalIgnoreCase)) && !source.RulesText.Contains("吸血", StringComparison.OrdinalIgnoreCase))
			{
				return source.RulesText.Contains("lifesteal", StringComparison.OrdinalIgnoreCase);
			}
			return true;
		}

		private static int GenericMinionScore(ConstructedEntity source)
		{
			return source.Attack * 2 + source.Health - source.Cost;
		}

		private static int GenericSpellScore(ConstructedEntity source)
		{
			if (!source.RulesText.Contains("抽", StringComparison.OrdinalIgnoreCase))
			{
				return 8;
			}
			return 22;
		}

		private static bool IsHeroDamageCard(ConstructedEntity source)
		{
			if (!Is(source, "GVG_009") && !Is(source, "VAC_419") && !Is(source, "DS1_233"))
			{
				return source.IsHeroPower;
			}
			return true;
		}

		private static bool HasTurnDamageTag(ConstructedGameState state)
		{
			return state.Tags.Any((KeyValuePair<string, string> pair) =>
			{
				bool result = default;
				return (pair.Key.Contains("damagedThisTurn", StringComparison.OrdinalIgnoreCase) && bool.TryParse(pair.Value, out result)) & result;
			});
		}

		private static ConstructedActionEvaluation Illegal(ConstructedAction action, string reason)
		{
			return new ConstructedActionEvaluation(Legal: false, -10000.0, 0, 0, 0, action, reason);
		}
	}

	private sealed record ShadowState(int Mana, int HeroHealth, int EnemyHealth, HashSet<string> Hand, HashSet<string> UsedSources, Dictionary<string, int> EnemyMinionHealth, HashSet<string> EnemyDivineShields, string FocusedTauntEntityId, Dictionary<string, int> AttackBuffs, int BoardCount, int VoidtouchCount, int OracleCount, int SurgeonCount, bool PaperAngel, bool HeroPowerUsed, bool AnyHeroDamaged, bool OracleSpellburstPending, int EnemyDamageThisPlan, int SelfDamageThisPlan, bool CoinFollowUpPending, bool Lethal);

	public const string StrategyName = "BuiltInWildAggroShadowPriest";

	public const string DisplayName = "狂野暗牧";

	public const string DeckCode = "AAEBAa0GBpG8AqyUB6fkBKP3A633A7v3AwzQngahBOTqBpEP3aQFhoMFxKgG1cEG17oGyKEGhY4GurYDAAA=";

	private static readonly IReadOnlyDictionary<string, ShadowCardRule> Rules = new Dictionary<string, ShadowCardRule>(StringComparer.OrdinalIgnoreCase)
	{
		["GVG_009"] = new ShadowCardRule(86, 84, 20, 10),
		["CFM_637"] = new ShadowCardRule(-10000, -10000, 8, 0),
		["NX2_019"] = new ShadowCardRule(42, 56, 10, 62),
		["WW_331"] = new ShadowCardRule(96, 94, 20, 5),
		["WON_065"] = new ShadowCardRule(93, 92, 24, 12),
		["VAC_512"] = new ShadowCardRule(91, 89, 18, 8),
		["VAC_419"] = new ShadowCardRule(35, 40, 12, 78),
		["DS1_233"] = new ShadowCardRule(8, 10, 10, 94),
		["SW_444"] = new ShadowCardRule(58, 67, 18, 38),
		["SW_446"] = new ShadowCardRule(73, 80, 30, 90),
		["CORE_SCH_713"] = new ShadowCardRule(55, 70, 16, 32),
		["TOY_381"] = new ShadowCardRule(64, 74, 22, 78),
		["FIR_777"] = new ShadowCardRule(32, 50, 8, 72),
		["REV_960"] = new ShadowCardRule(18, 30, 16, 28),
		["REV_290"] = new ShadowCardRule(44, 62, 28, 36),
		["GDB_310"] = new ShadowCardRule(15, 22, 20, 86),
		["YOD_032"] = new ShadowCardRule(12, 18, 8, 38),
		["SW_448"] = new ShadowCardRule(-10000, -10000, 6, 0)
	};

	private readonly ConstructedTurnPlanner _planner = new ConstructedTurnPlanner();

	private readonly ConstructedThreatEvaluator _threats = new ConstructedThreatEvaluator();

	private string _focusedTauntMatchId = "";

	private int _focusedTauntTurn = -1;

	private string _focusedTauntEntityId = "";

	public string Name => "BuiltInWildAggroShadowPriest";

	public ConstructedTurnPlan? LastPlan { get; private set; }

	public Task<IReadOnlyList<ConstructedAction>> DecideAsync(ConstructedGameState state, ConstructedSettings settings, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		RefreshFocusedTaunt(state);
		if (state.Phase == ConstructedPhase.Mulligan)
		{
			if (!IsMulliganReady(state))
			{
				return Task.FromResult((IReadOnlyList<ConstructedAction>)new _003C_003Ez__ReadOnlySingleElementList<ConstructedAction>(Wait("等待真正进入起手换牌且手牌/按钮稳定")));
			}
			return Task.FromResult(BuildMulligan(state));
		}
		ConstructedPhase phase = state.Phase;
		if ((uint)(phase - 5) <= 1u)
		{
			var anon = (from item in ((state.DiscoverOptions.Count > 0) ? state.DiscoverOptions : state.ChoiceOptions).Select((ConstructedEntity card, int index2) => new
				{
					Card = card,
					Index = index2,
					Score = GenericCardValue(card)
				})
				orderby item.Score descending
				select item).ThenBy(item => item.Card.CardId, StringComparer.Ordinal).FirstOrDefault();
			IReadOnlyList<ConstructedAction> result;
			if (anon != null)
			{
				IReadOnlyList<ConstructedAction> readOnlyList = new _003C_003Ez__ReadOnlySingleElementList<ConstructedAction>(new ConstructedAction
				{
					Type = ConstructedActionType.ChooseOption,
					SourceEntityId = anon.Card.EntityId,
					OptionIndex = anon.Index,
					Reason = $"HDT 通用选择评分 {anon.Score:0.#}"
				});
				result = readOnlyList;
			}
			else
			{
				IReadOnlyList<ConstructedAction> readOnlyList = new _003C_003Ez__ReadOnlySingleElementList<ConstructedAction>(Wait("等待可见选择项"));
				result = readOnlyList;
			}
			return Task.FromResult(result);
		}
		if (state.Phase != ConstructedPhase.LocalTurn)
		{
			return Task.FromResult((IReadOnlyList<ConstructedAction>)new _003C_003Ez__ReadOnlySingleElementList<ConstructedAction>(Wait("当前不是我方行动阶段")));
		}
		if (!IsLocalTurnReady(state))
		{
			return Task.FromResult((IReadOnlyList<ConstructedAction>)new _003C_003Ez__ReadOnlySingleElementList<ConstructedAction>(Wait("等待我方回合发牌、动画和 OptionsPacket 稳定")));
		}
		ShadowPriestPlanningProfile profile = new ShadowPriestPlanningProfile(state, _threats, _focusedTauntEntityId);
		ConstructedTurnPlan constructedTurnPlan = _planner.Plan(state, profile, TimeSpan.FromMilliseconds(80.0));
		List<ConstructedAction> list = AnnotateAtomicSequences(constructedTurnPlan.Actions);
		RememberFocusedTaunt(state, list);
		string value = string.Join("；", constructedTurnPlan.TopCandidates.Select((ConstructedPlanCandidate candidate, int num2) => $"#{num2 + 1} {candidate.Summary}"));
		if (list.Count > 0)
		{
			ConstructedAction constructedAction = list[0];
			list[0] = constructedAction with
			{
				Reason = $"暗牧回合计划：{constructedTurnPlan.Summary}；候选前三：{value}；规划 {constructedTurnPlan.Elapsed.TotalMilliseconds:0.#}ms" + (constructedTurnPlan.TimedOut ? "（预算到期，返回当前最高合法方案）" : "")
			};
		}
		LastPlan = constructedTurnPlan with
		{
			Actions = list
		};
		List<ConstructedAction> list2;
		if (list.Count <= 0)
		{
			int num = 1;
			list2 = new List<ConstructedAction>(num);
			CollectionsMarshal.SetCount(list2, num);
			Span<ConstructedAction> span = CollectionsMarshal.AsSpan(list2);
			int index = 0;
			span[index] = new ConstructedAction
			{
				Type = ConstructedActionType.EndTurn,
				Reason = "完整枚举后没有正收益合法动作，主动结束回合避免烧绳"
			};
		}
		else
		{
			list2 = list;
		}
		return Task.FromResult((IReadOnlyList<ConstructedAction>)list2);
	}

	private void RefreshFocusedTaunt(ConstructedGameState state)
	{
		if (state.Phase != ConstructedPhase.LocalTurn || !string.Equals(_focusedTauntMatchId, state.MatchId, StringComparison.Ordinal) || _focusedTauntTurn != state.Turn)
		{
			_focusedTauntMatchId = state.MatchId;
			_focusedTauntTurn = state.Turn;
			_focusedTauntEntityId = "";
		}
		else if (!string.IsNullOrWhiteSpace(_focusedTauntEntityId) && !state.EnemyBoard.Any((ConstructedEntity card) => string.Equals(card.EntityId, _focusedTauntEntityId, StringComparison.OrdinalIgnoreCase) && card.HasTaunt && card.Health > 0))
		{
			_focusedTauntEntityId = "";
		}
	}

	private void RememberFocusedTaunt(ConstructedGameState state, IReadOnlyList<ConstructedAction> actions)
	{
		if (string.IsNullOrWhiteSpace(_focusedTauntEntityId))
		{
			HashSet<string> tauntIds = (from card in state.EnemyBoard
				where card.HasTaunt && card.Health > 0
				select card.EntityId).ToHashSet(StringComparer.OrdinalIgnoreCase);
			ConstructedAction constructedAction = actions.FirstOrDefault((ConstructedAction action) => IsEnemyMinionDamageAction(action) && !string.IsNullOrWhiteSpace(action.TargetEntityId) && tauntIds.Contains(action.TargetEntityId));
			if ((object)constructedAction != null)
			{
				_focusedTauntMatchId = state.MatchId;
				_focusedTauntTurn = state.Turn;
				_focusedTauntEntityId = constructedAction.TargetEntityId;
			}
		}
	}

	private static bool IsEnemyMinionDamageAction(ConstructedAction action)
	{
		ConstructedActionType type = action.Type;
		if ((uint)(type - 6) <= 1u || type == ConstructedActionType.UseHeroPowerWithTarget)
		{
			return true;
		}
		return false;
	}

	private static IReadOnlyList<ConstructedAction> BuildMulligan(ConstructedGameState state)
	{
		bool second = IsGoingSecond(state);
		Dictionary<string, int> scores = state.Hand.ToDictionary((ConstructedEntity card) => card.EntityId, (ConstructedEntity card) =>
		{
			if (!Rules.TryGetValue(card.CardId, out ShadowCardRule value))
			{
				return GenericMulliganScore(card);
			}
			return (!second) ? value.GoingFirst : value.GoingSecond;
		}, StringComparer.OrdinalIgnoreCase);
		HashSet<string> hashSet = state.Hand.Select((ConstructedEntity card) => card.CardId).ToHashSet(StringComparer.OrdinalIgnoreCase);
		ConstructedEntity[] array = state.Hand.Where((ConstructedEntity card) => Is(card, "WON_065")).ToArray();
		ConstructedEntity[] array2 = state.Hand.Where((ConstructedEntity card) => card.Cost == 1 && !Is(card, "CFM_637")).ToArray();
		if (array.Length != 0 && array2.Any((ConstructedEntity card) => !Is(card, "WON_065")))
		{
			Add(array, 12);
			Add(array2.Where((ConstructedEntity card) => !Is(card, "WON_065")), 12);
		}
		ConstructedEntity[] source = state.Hand.Where(IsPirate).ToArray();
		if (array.Length != 0 && source.Any((ConstructedEntity card) => !Is(card, "WON_065")) && !hashSet.Contains("CFM_637"))
		{
			Add(array, 12);
			Add(source.Where((ConstructedEntity card) => !Is(card, "WON_065")), 8);
		}
		if (hashSet.Contains("SW_444") && (hashSet.Contains("GVG_009") || hashSet.Contains("VAC_419")))
		{
			AddId("SW_444", 22);
		}
		if (hashSet.Contains("TOY_381") && hashSet.Contains("FIR_777"))
		{
			AddId("TOY_381", second ? 38 : 30);
			AddId("FIR_777", second ? 38 : 30);
		}
		if (hashSet.Contains("SW_446") && (hashSet.Contains("VAC_419") || hashSet.Contains("DS1_233") || hashSet.Contains("GVG_009")))
		{
			AddId("SW_446", 18);
		}
		if (IsClass(state.OpponentClass, "PALADIN", "HUNTER", "SHAMAN", "ROGUE", "DEMONHUNTER"))
		{
			AddId("NX2_019", 20);
		}
		if (IsClass(state.OpponentClass, "MAGE", "DRUID", "ROGUE", "WARLOCK", "PRIEST"))
		{
			AddId("CORE_SCH_713", 20);
		}
		if (second && array2.Length != 0)
		{
			AddId("REV_290", 12);
		}
		foreach (ConstructedEntity item in array2.OrderByDescending((ConstructedEntity card) => scores.GetValueOrDefault(card.EntityId)).ThenBy((ConstructedEntity card) => card.CardId, StringComparer.Ordinal).Skip(2))
		{
			scores[item.EntityId] -= 18;
		}
		foreach (ConstructedEntity item2 in state.Hand.Where((ConstructedEntity card) => Is(card, "CFM_637") || Is(card, "SW_448")))
		{
			scores[item2.EntityId] = -10000;
		}
		List<ConstructedAction> list = state.Hand.Select((ConstructedEntity card) => new ConstructedAction
		{
			Type = ((scores.GetValueOrDefault(card.EntityId) >= 70) ? ConstructedActionType.MulliganKeep : ConstructedActionType.MulliganReplace),
			SourceEntityId = card.EntityId,
			Reason = $"{card.CardId} {(second ? "后手" : "先手")}起手总分 {scores.GetValueOrDefault(card.EntityId)}，阈值 70"
		}).ToList();
		list.Add(new ConstructedAction
		{
			Type = ConstructedActionType.ConfirmMulligan,
			Reason = "全部留换选择完成"
		});
		return list;
		void Add(IEnumerable<ConstructedEntity> cards, int value)
		{
			foreach (ConstructedEntity card in cards)
			{
				scores[card.EntityId] += value;
			}
		}
		void AddId(string cardId, int value)
		{
			Add(state.Hand.Where((ConstructedEntity card) => Is(card, cardId)), value);
		}
	}

	private static List<ConstructedAction> AnnotateAtomicSequences(IReadOnlyList<ConstructedAction> actions)
	{
		List<ConstructedAction> result = actions.ToList();
		string[] ids = result.Select((ConstructedAction action) => action.Parameters.GetValueOrDefault("plan.cardId", "")).ToArray();
		Mark(new string[3] { "TOY_381", "EX1_625t", "FIR_777" }, "C01-C03-paper-skill-kaldorei");
		Mark(new string[3] { "SW_446", "GDB_310", "DS1_233" }, "C05-C07-C17-shadow-burst");
		Mark(new string[3] { "SW_446", "GDB_310", "VAC_419" }, "C04-C08-C17-shadow-burst");
		Mark(new string[2] { "GDB_310", "DS1_233" }, "C07-oracle-spell");
		Mark(new string[2] { "GDB_310", "VAC_419" }, "C08-oracle-spell");
		Mark(new string[3] { "VAC_419", "SW_444", "YOD_032" }, "C18-damage-draw-wing");
		Mark(new string[3] { "GVG_009", "SW_444", "YOD_032" }, "C18-damage-draw-wing");
		for (int num = 0; num + 1 < result.Count; num++)
		{
			if (result[num].Type == ConstructedActionType.UseLocationWithTarget && result[num + 1].Type == ConstructedActionType.Attack && string.Equals(result[num].TargetEntityId, result[num + 1].SourceEntityId, StringComparison.OrdinalIgnoreCase))
			{
				Apply(num, 2, "C15-location-attack");
			}
		}
		return result;
		void Apply(int start, int length, string atomicId)
		{
			for (int i = 0; i < length; i++)
			{
				result[start + i] = result[start + i] with
				{
					AtomicSequenceId = atomicId,
					AtomicStepIndex = i + 1
				};
			}
		}
		void Mark(string[] pattern, string atomicId)
		{
			int i;
			for (i = 0; i <= ids.Length - pattern.Length; i++)
			{
				if (pattern.Select((string id, int offset) => string.Equals(ids[i + offset], id, StringComparison.OrdinalIgnoreCase)).All((bool match) => match))
				{
					Apply(i, pattern.Length, atomicId);
				}
			}
		}
	}

	private static bool IsGoingSecond(ConstructedGameState state)
	{
		if (state.Hand.Any(IsCoinCard))
		{
			return true;
		}
		string[] array = new string[4] { "mulligan.hasCoin", "hasCoin", "goingSecond", "friendlyPlayer.goingSecond" };
		foreach (string key in array)
		{
			if (state.Tags.TryGetValue(key, out string value) && bool.TryParse(value, out var result))
			{
				return result;
			}
		}
		return false;
	}

	private static bool IsMulliganReady(ConstructedGameState state)
	{
		if (state.Hand.Count > 0 && !IsTagTrue(state, "unity.hasMatchingPopup") && (!state.Tags.ContainsKey("unity.hasMulliganConfirmButton") || IsTagTrue(state, "unity.hasMulliganConfirmButton")) && (!state.Tags.ContainsKey("unity.isMulliganWaitingForUserInput") || IsTagTrue(state, "unity.isMulliganWaitingForUserInput")) && IsStableFor(state, "constructed.phaseStableMs", 900))
		{
			return IsStableFor(state, "constructed.handStableMs", 900);
		}
		return false;
	}

	private static bool IsLocalTurnReady(ConstructedGameState state)
	{
		if ((state.ManaTotal <= 0 && state.CurrentPlayableActions.Count == 0) || IsTagTrue(state, "unity.hasMatchingPopup") || IsTagTrue(state, "unity.turnStart.blockingInput") || IsTagTrue(state, "unity.turnStart.indicatorShowing") || IsTagTrue(state, "unity.turnTimer.waitingForTurnStartManager"))
		{
			return false;
		}
		HashSet<string> readyFriendlyIds = (from card in state.FriendlyBoard
			where card.IsMinion && card.CanAttack
			select card.EntityId).ToHashSet(StringComparer.OrdinalIgnoreCase);
		bool num = state.FriendlyBoard.Any((ConstructedEntity card) => card.IsLocation && card.LocationCooldown <= 0 && card.LocationDurability > 0) && readyFriendlyIds.Count > 0;
		bool flag = state.CurrentPlayableActions.Any((ConstructedAction action) =>
		{
			ConstructedActionType type = action.Type;
			bool flag2 = (uint)(type - 10) <= 1u;
			return flag2 && !string.IsNullOrWhiteSpace(action.TargetEntityId) && readyFriendlyIds.Contains(action.TargetEntityId);
		});
		if (num && !flag)
		{
			return false;
		}
		if (IsStableFor(state, "constructed.phaseStableMs", 700) && IsStableFor(state, "constructed.handStableMs", 900) && IsStableFor(state, "constructed.boardStableMs", 900))
		{
			return IsStableFor(state, "constructed.actionStableMs", 900);
		}
		return false;
	}

	private static bool IsTagTrue(ConstructedGameState state, string key)
	{
		string value;
		bool result = default;
		return (state.Tags.TryGetValue(key, out value) && bool.TryParse(value, out result)) & result;
	}

	private static bool IsStableFor(ConstructedGameState state, string key, int minimumMs)
	{
		if (state.Tags.ContainsKey(key))
		{
			if (state.Tags.TryGetValue(key, out string value) && int.TryParse(value, out var result))
			{
				return result >= minimumMs;
			}
			return false;
		}
		return true;
	}

	private static int GenericMulliganScore(ConstructedEntity card)
	{
		return card.Cost switch
		{
			0 => 75, 
			1 => 72, 
			2 => 58, 
			_ => 20, 
		};
	}

	private static double GenericCardValue(ConstructedEntity card)
	{
		int num = (card.IsMinion ? (card.Attack * 5 + card.Health * 2 - card.Cost * 3) : (10 - card.Cost));
		if (card.RulesText.Contains("抽", StringComparison.OrdinalIgnoreCase))
		{
			num += 22;
		}
		if (card.RulesText.Contains("伤害", StringComparison.OrdinalIgnoreCase))
		{
			num += 18;
		}
		if (card.Mechanics.Any((string mechanic) => string.Equals(mechanic, "TAUNT", StringComparison.OrdinalIgnoreCase)))
		{
			num += 10;
		}
		return num;
	}

	private static bool Is(ConstructedEntity card, string id)
	{
		return string.Equals(card.CardId, id, StringComparison.OrdinalIgnoreCase);
	}

	private static bool IsCoinCard(ConstructedEntity card)
	{
		if (!Is(card, "GAME_005"))
		{
			if (card.CardId.Contains("COIN", StringComparison.OrdinalIgnoreCase) && card.Cost == 0 && card.IsSpell)
			{
				if (!card.RulesText.Contains("法力水晶", StringComparison.OrdinalIgnoreCase) && !card.RulesText.Contains("Mana Crystal", StringComparison.OrdinalIgnoreCase))
				{
					return card.Name.Contains("幸运币", StringComparison.Ordinal);
				}
				return true;
			}
			return false;
		}
		return true;
	}

	private static bool IsPirate(ConstructedEntity card)
	{
		if (!card.Races.Any((string race) => string.Equals(race, "PIRATE", StringComparison.OrdinalIgnoreCase)) && !Is(card, "WON_065") && !Is(card, "VAC_512"))
		{
			return Is(card, "CFM_637");
		}
		return true;
	}

	private static bool IsClass(string value, params string[] classes)
	{
		return classes.Any((string item) => value.Contains(item, StringComparison.OrdinalIgnoreCase) || value.Contains(ClassChinese(item), StringComparison.Ordinal));
	}

	private static string ClassChinese(string value)
	{
		return value switch
		{
			"PALADIN" => "圣骑", 
			"HUNTER" => "猎人", 
			"SHAMAN" => "萨满", 
			"ROGUE" => "盗贼", 
			"DEMONHUNTER" => "恶魔猎手", 
			"MAGE" => "法师", 
			"DRUID" => "德鲁伊", 
			"WARLOCK" => "术士", 
			"PRIEST" => "牧师", 
			_ => value, 
		};
	}

	private static ConstructedAction Wait(string reason)
	{
		return new ConstructedAction
		{
			Type = ConstructedActionType.Wait,
			Reason = reason
		};
	}
}
