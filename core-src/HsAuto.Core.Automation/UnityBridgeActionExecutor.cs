using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Models;

namespace HsAuto.Core.Automation;

public sealed class UnityBridgeActionExecutor : IActionExecutor
{
	private enum StandardChoiceProgress
	{
		Pending,
		Closed,
		AdvancedToNextChoice
	}

	private sealed record BattlegroundsHeroPowerBaseline(string CardId, string Zone, int ManaReady, int OptionsPacketId, bool Exhausted, int ActivationsThisTurn, bool? HasResponse, bool? IsValidOption);

	private sealed record HeroChoiceTarget(string EntityId, object Selector);

	internal const string DuosPassConfirmationPendingReason = "传牌提交后未确认手牌离开，等待新局面";

	private const int DefaultPurchaseConfirmAttempts = 12;

	private const int DefaultPurchaseConfirmDelayMs = 250;

	private const int SlowPurchaseConfirmAttempts = 70;

	private const int SlowPurchaseConfirmDelayMs = 500;

	private const int Max10PurchaseConfirmAttempts = 64;

	private const int BuiltInSellOptionReadyAttempts = 8;

	private const int Max10SellOptionReadyAttempts = 64;

	private const int Max10SellOptionReadyDelayMs = 125;

	private static readonly string[] DefaultClickComponents = new string[7] { "PegUIElement", "UIBButton", "BoxScrollButton", "PlayButton", "MulliganButton", "Card", "Clickable" };

	private static readonly string[] CardClickComponents = new string[2] { "Card", "Clickable" };

	private static readonly string[] ControlClickComponents = new string[3] { "PegUIElement", "UIBButton", "Clickable" };

	private static readonly TimeSpan RetrySuppressionWindow = TimeSpan.FromSeconds(20.0);

	private readonly UnityBridgeClient _client;

	private readonly Dictionary<string, DateTimeOffset> _suppressedRetries = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);

	private string? _lastActionFailureDetail;

	private bool _lastSellOptionTemporarilyUnavailable;

	private bool _choiceSelectionDeferred;

	public event Action<string>? Log;

	public UnityBridgeActionExecutor(UnityBridgeClient client)
	{
		_client = client;
	}

	public async Task<ActionExecutionResult> ExecuteAsync(BotDecisionEnvelope decision, CancellationToken cancellationToken)
	{
		BotAction[] array = decision.Actions.Where(IsExecutableAction).ToArray();
		if (array.Length == 0)
		{
			BotAction action = decision.Actions.FirstOrDefault();
			if ((object)action != null)
			{
				return (await ExecuteActionAsync(action, cancellationToken)) ? ActionExecutionResult.Success(action) : ActionExecutionResult.NoAction($"{action.Type} 无需执行或未确认成功");
			}
			return ActionExecutionResult.NoAction("没有可执行动作");
		}
		BotAction lastAttemptedAction = null;
		BotAction[] array2 = array;
		foreach (BotAction action in array2)
		{
			cancellationToken.ThrowIfCancellationRequested();
			Stopwatch actionStopwatch = Stopwatch.StartNew();
			lastAttemptedAction = action;
			_lastActionFailureDetail = null;
			_choiceSelectionDeferred = false;
			bool flag = !IsMax10Action(action) && action.Type != BotActionType.ChooseDiscover && action.Type != BotActionType.Concede;
			if (flag)
			{
				flag = await HasPendingAnyChoiceCardsAsync(cancellationToken);
			}
			if (flag)
			{
				LogMessage($"检测到待处理的发现/抉择，暂停 {action.Type} 并交给下一轮选择处理");
				return ActionExecutionResult.Failed(action, "发现/抉择界面优先于普通规划动作");
			}
			if (await ExecuteActionAsync(action, cancellationToken, decision.StrategyName == "NeteaseNativeBattlegrounds"))
			{
				if (HasRemainingMax10Steps(action))
				{
					flag = await WaitForMax10MultiStepChoiceTransitionAsync(ShouldWaitForDelayedMax10ChoiceTransition(action), cancellationToken);
				}
				else
				{
					bool flag2 = ShouldWaitForPendingChoiceAfterAction(action);
					if (flag2)
					{
						flag2 = await WaitForPendingChoiceCardsAsync(cancellationToken);
					}
					flag = flag2;
				}
				if (flag)
				{
					LogMessage(IsMax10Action(action) ? $"超强AI 已检测到 {action.Type} 打开选择界面，等待盒子 choice 后再读取后续步骤" : $"{action.Type} 的卡牌描述包含发现/抉择，已检测到选择界面并暂停后续规划动作");
				}
				if (IsMax10Action(action))
				{
					LogMessage($"超强AI 动作闭环耗时 {actionStopwatch.ElapsedMilliseconds}ms：" + action.Parameters.GetValueOrDefault("max1.actionName", action.Type.ToString()));
				}
				return ActionExecutionResult.Success(action);
			}
			if (_choiceSelectionDeferred)
			{
				return ActionExecutionResult.NoAction("黑暗发现候选尚未全部展示，等待最新局面");
			}
			LogMessage($"{action.Type} 未确认成功，继续尝试本轮下一个动作。");
		}
		return ((object)lastAttemptedAction == null) ? ActionExecutionResult.NoAction("没有可执行动作") : ActionExecutionResult.Failed(lastAttemptedAction, _lastActionFailureDetail ?? "所有候选动作都未确认成功");
	}

	public async Task<BridgeResponse> SnapshotAsync(int maxObjects, CancellationToken cancellationToken)
	{
		return await _client.SendAsync("snapshot", new
		{
			maxObjects = maxObjects,
			includeComponents = true
		}, 10000, cancellationToken);
	}

	private async Task<bool> ExecuteActionAsync(BotAction action, CancellationToken cancellationToken, bool soloAi3 = false)
	{
		switch (action.Type)
		{
		case BotActionType.NoOp:
		case BotActionType.Wait:
			LogMessage($"跳过 {action.Type}: {action.Reason}");
			return false;
		case BotActionType.EndTurn:
			return await ExecuteBattlegroundsEndTurnAsync(cancellationToken);
		case BotActionType.Concede:
			return await ExecuteBattlegroundsConcedeAsync(action, cancellationToken);
		case BotActionType.PassToTeammate:
			return await ExecuteBattlegroundsPassAsync(action, cancellationToken);
		case BotActionType.UseHeroPower:
			return await ExecuteBattlegroundsOptionActionAsync(action, cancellationToken, soloAi3);
		case BotActionType.BuyDarkGift:
			return await ExecuteBattlegroundsOptionActionAsync(action, cancellationToken);
		case BotActionType.ReorderBoard:
			return await TryReorderBoardAsync(action, cancellationToken);
		case BotActionType.BuyMinion:
		{
			string buyFailureKey = BuildRetrySuppressionKey("buyNoChange", action);
			if (!IsMax10Action(action) && IsRetrySuppressed(buyFailureKey))
			{
				return false;
			}
			if (IsNativeBattlegroundsActionNamed(action, "buy"))
			{
				return await TryBuyBattlegroundsShopCardOptionAsync(action, cancellationToken);
			}
			if (await TryDropOnHoverTargetAsync(action, cancellationToken))
			{
				return true;
			}
			if (await TryBuyBattlegroundsShopCardOptionAsync(action, cancellationToken))
			{
				return true;
			}
			if (await TryNetworkResponseAsync(action, preferCardSelector: false, cancellationToken))
			{
				if (await WaitForPurchasedCardToLeaveShopAsync(action, cancellationToken, 70, 500))
				{
					return true;
				}
				LogMessage("BuyMinion 内部响应未产生可确认的购买变化，继续尝试点击购买目标");
			}
			LogMessage("BuyMinion 跳过点击购买目标回退，避免误触可指定商店随从的英雄技能");
			if (!IsMax10Action(action))
			{
				SuppressRetry(buyFailureKey);
				LogMessage("BuyMinion 未确认成功，20 秒内不再重试同一购买目标");
			}
			return false;
		}
		case BotActionType.CastSpell:
		{
			string castFailureKey = BuildRetrySuppressionKey("castSpellNoChange", action);
			if (!IsMax10Action(action) && IsRetrySuppressed(castFailureKey))
			{
				return false;
			}
			if (IsMax10ActionNamed(action, "buy_special"))
			{
				return await TryBuyBattlegroundsShopCardOptionAsync(action, cancellationToken);
			}
			if (IsMax10ActionNamed(action, "buy"))
			{
				return await TryBuyBattlegroundsShopCardOptionAsync(action, cancellationToken);
			}
			if (IsNativeBattlegroundsActionNamed(action, "buy"))
			{
				return await TryBuyBattlegroundsShopCardOptionAsync(action, cancellationToken);
			}
			if (IsNativeBattlegroundsActionNamed(action, "play") || IsNativeBattlegroundsActionNamed(action, "special") || IsNativeBattlegroundsActionNamed(action, "activate"))
			{
				return await ExecuteBattlegroundsOptionActionAsync(action, cancellationToken);
			}
			bool flag;
			if (IsShopPurchaseAction(action))
			{
				if (await TryBuyBattlegroundsShopCardOptionAsync(action, cancellationToken))
				{
					return true;
				}
				if (await TryDropOnHoverTargetAsync(action, cancellationToken))
				{
					return true;
				}
				flag = await ClickSemanticObjectAsync(action, cancellationToken);
				if (flag)
				{
					flag = await WaitForConfirmedShopPurchaseAsync(action, cancellationToken);
				}
				if (flag)
				{
					LogMessage("CastSpell 已通过法术购买覆盖层完成购买并确认金币扣费");
					return true;
				}
				if (!IsMax10Action(action))
				{
					SuppressRetry(castFailureKey);
				}
				LogMessage("CastSpell 商店法术未确认购买与金币扣费，已阻止把商店法术当作免费手牌直接施放");
				return false;
			}
			if (await TryDropOnHoverTargetAsync(action, cancellationToken))
			{
				return true;
			}
			if (await TryCastSpellWithTargetAsync(action, cancellationToken))
			{
				return true;
			}
			if (await TryNetworkResponseAsync(action, preferCardSelector: true, cancellationToken))
			{
				flag = !IsHandAction(action);
				if (!flag)
				{
					flag = await WaitForCardToLeaveHandAsync(action, cancellationToken);
				}
				if (flag)
				{
					return true;
				}
			}
			flag = await ClickSemanticObjectAsync(action, cancellationToken);
			if (flag)
			{
				bool flag2 = !IsHandAction(action);
				if (!flag2)
				{
					flag2 = await WaitForCardToLeaveHandAsync(action, cancellationToken);
				}
				flag = flag2;
			}
			if (flag)
			{
				return true;
			}
			if (!IsMax10Action(action))
			{
				SuppressRetry(castFailureKey);
				LogMessage("CastSpell 未产生局面变化，20 秒内不再重试同一施法目标");
			}
			return false;
		}
		case BotActionType.PlayCard:
		{
			string playFailureKey = BuildRetrySuppressionKey("playCardNoChange", action);
			if (!IsMax10Action(action) && IsRetrySuppressed(playFailureKey))
			{
				return false;
			}
			if (IsNativeBattlegroundsActionNamed(action, "play"))
			{
				return await ExecuteBattlegroundsOptionActionAsync(action, cancellationToken);
			}
			if (await TryPlayCardWithTargetAsync(action, cancellationToken))
			{
				return true;
			}
			if (await TryPlayCardToBoardAsync(action, cancellationToken))
			{
				return true;
			}
			if (await TryNetworkResponseAsync(action, preferCardSelector: true, cancellationToken))
			{
				if (await WaitForCardToLeaveHandAsync(action, cancellationToken))
				{
					return true;
				}
				if (await HasPendingAnyChoiceCardsAsync(cancellationToken))
				{
					LogMessage("PlayCard 已触发抉择/发现选择，等待下一轮确认选项");
					return true;
				}
			}
			if (await ClickSemanticObjectAsync(action, cancellationToken))
			{
				if (await WaitForCardToLeaveHandAsync(action, cancellationToken))
				{
					return true;
				}
				if (await HasPendingAnyChoiceCardsAsync(cancellationToken))
				{
					LogMessage("PlayCard 点击后触发抉择/发现选择，等待下一轮确认选项");
					return true;
				}
			}
			if (!IsMax10Action(action))
			{
				SuppressRetry(playFailureKey);
				LogMessage("PlayCard 未产生局面变化，20 秒内不再重试同一手牌");
			}
			return false;
		}
		case BotActionType.SellMinion:
		{
			string sellFailureKey = BuildRetrySuppressionKey("sellNoChange", action);
			if (!IsMax10Action(action) && IsRetrySuppressed(sellFailureKey))
			{
				return false;
			}
			if (await TrySellBattlegroundsMinionOptionAsync(action, cancellationToken))
			{
				return true;
			}
			if (_lastSellOptionTemporarilyUnavailable)
			{
				return false;
			}
			if (IsMax10ActionNamed(action, "sell"))
			{
				return false;
			}
			if (await TryDropOnSellTargetAsync(action, cancellationToken))
			{
				return true;
			}
			if (await TryNetworkResponseAsync(action, preferCardSelector: true, cancellationToken))
			{
				if (await WaitForBoardCardToLeaveAsync(action, cancellationToken))
				{
					return true;
				}
				LogMessage("SellMinion 内部响应已提交但未检测到随从离场");
			}
			bool flag = await ClickSemanticObjectAsync(action, cancellationToken);
			if (flag)
			{
				flag = await WaitForBoardCardToLeaveAsync(action, cancellationToken);
			}
			if (flag)
			{
				return true;
			}
			if (!IsMax10Action(action))
			{
				SuppressRetry(sellFailureKey);
				LogMessage("SellMinion 未产生局面变化，20 秒内不再重试同一随从");
			}
			return false;
		}
		case BotActionType.ChooseDiscover:
			return await TryChooseDiscoverAsync(action, cancellationToken);
		case BotActionType.UpgradeTavern:
		{
			string upgradeFailureKey = BuildRetrySuppressionKey("upgradeNoAccept", action);
			if (!IsMax10Action(action) && IsRetrySuppressed(upgradeFailureKey))
			{
				return false;
			}
			bool flag = IsNativeBattlegroundsActionNamed(action, "upgrade");
			if (flag)
			{
				flag = await ExecuteBattlegroundsOptionActionAsync(action, cancellationToken);
			}
			if (flag)
			{
				if (await WaitForTavernUpgradeProgressAsync(action, cancellationToken))
				{
					return true;
				}
				LogMessage("UpgradeTavern 原始 option 已提交但酒馆等级未提升，保留当前推荐并等待最新局面重试");
				return false;
			}
			if (await TryNetworkResponseAsync(action, preferCardSelector: false, cancellationToken))
			{
				if (await WaitForTavernUpgradeProgressAsync(action, cancellationToken))
				{
					return true;
				}
				LogMessage("UpgradeTavern 内部响应已提交但金币/酒馆状态未变化");
			}
			if (HasUnitySelector(action))
			{
				flag = await ClickSemanticObjectAsync(action, cancellationToken);
				if (flag)
				{
					flag = await WaitForTavernUpgradeProgressAsync(action, cancellationToken);
				}
				if (flag)
				{
					return true;
				}
			}
			else if (!IsMax10Action(action))
			{
				flag = await ClickBySelectorAsync(new
				{
					nameContains = "等级"
				}, "升级酒馆", cancellationToken, ControlClickComponents);
				if (flag)
				{
					flag = await WaitForTavernUpgradeProgressAsync(action, cancellationToken);
				}
				if (flag)
				{
					return true;
				}
			}
			if (!IsMax10Action(action))
			{
				SuppressRetry(upgradeFailureKey);
				LogMessage("UpgradeTavern 未确认成功，20 秒内不再重试升本按钮");
			}
			return false;
		}
		case BotActionType.RefreshTavern:
			if (IsNativeBattlegroundsActionNamed(action, "refresh"))
			{
				return await ExecuteBattlegroundsOptionActionAsync(action, cancellationToken);
			}
			if (await TryNetworkResponseAsync(action, preferCardSelector: false, cancellationToken))
			{
				return true;
			}
			if (HasUnitySelector(action))
			{
				return await ClickSemanticObjectAsync(action, cancellationToken);
			}
			if (!IsMax10Action(action))
			{
				return await ClickBySelectorAsync(new
				{
					nameContains = "刷新"
				}, "刷新酒馆", cancellationToken, ControlClickComponents);
			}
			return false;
		case BotActionType.FreezeShop:
			if (IsNativeBattlegroundsActionNamed(action, "freeze") || IsNativeBattlegroundsActionNamed(action, "unfreeze"))
			{
				return await ExecuteBattlegroundsOptionActionAsync(action, cancellationToken);
			}
			if (await TryNetworkResponseAsync(action, preferCardSelector: false, cancellationToken))
			{
				return true;
			}
			if (HasUnitySelector(action))
			{
				return await ClickSemanticObjectAsync(action, cancellationToken);
			}
			if (!IsMax10Action(action))
			{
				return await ClickBySelectorAsync(new
				{
					nameContains = "冻结"
				}, "冻结酒馆", cancellationToken, ControlClickComponents);
			}
			return false;
		default:
			LogMessage($"未知动作 {action.Type}");
			return false;
		}
	}

	private async Task<bool> TryNetworkResponseAsync(BotAction action, bool preferCardSelector, CancellationToken cancellationToken)
	{
		object selector = BuildNetworkResponseSelector(action, preferCardSelector);
		if (selector == null)
		{
			return false;
		}
		BridgeResponse response = await SendNetworkResponseAsync(selector, checkValidInput: true, cancellationToken);
		if (IsAccepted(response))
		{
			LogMessage($"{action.Type} 已通过 InputManager.DoNetworkResponse 执行");
			return true;
		}
		if (response.Ok && ShouldTryUncheckedNetworkResponse(action.Type))
		{
			BridgeResponse bridgeResponse = await SendNetworkResponseAsync(selector, checkValidInput: false, cancellationToken);
			if (IsAccepted(bridgeResponse))
			{
				LogMessage($"{action.Type} 已通过 InputManager.DoNetworkResponse 执行（宽松校验）");
				return true;
			}
			if (!bridgeResponse.Ok)
			{
				LogMessage("宽松内部响应不可用，回退点击: " + bridgeResponse.Error);
			}
		}
		if (!response.Ok)
		{
			LogMessage("内部响应不可用，回退点击: " + response.Error);
			return false;
		}
		LogMessage($"{action.Type} 内部响应未接受，回退点击");
		return false;
	}

	private async Task<bool> TryDropOnHoverTargetAsync(BotAction action, CancellationToken cancellationToken)
	{
		string suppressionKey = BuildRetrySuppressionKey("dropOnHoverTarget", action);
		if (!IsMax10Action(action) && IsRetrySuppressed(suppressionKey))
		{
			return false;
		}
		object obj = BuildCardSelector(action);
		object obj2 = BuildBuyTargetSelector(action);
		if (obj == null || obj2 == null)
		{
			return false;
		}
		BridgeResponse response = await _client.SendAsync("dropOnHoverTarget", new
		{
			cardSelector = obj,
			targetSelector = obj2
		}, 10000, cancellationToken);
		bool flag = response.Ok;
		if (flag)
		{
			flag = await WaitForConfirmedShopPurchaseAsync(action, cancellationToken);
		}
		if (flag)
		{
			LogMessage($"{action.Type} 已通过 MoveMinionHoverTarget.DropCardOnHoverTarget 执行并确认局面变化");
			return true;
		}
		if (response.Ok)
		{
			LogMessage($"{action.Type} 语义拖拽未产生局面变化，回退内部响应");
		}
		else
		{
			LogMessage($"{action.Type} 语义拖拽不可用，回退内部响应: {response.Error}");
			if (!IsMax10Action(action))
			{
				RememberRetryFailure(suppressionKey, response.Error);
			}
		}
		return false;
	}

	private async Task<bool> TryBuyBattlegroundsShopCardOptionAsync(BotAction action, CancellationToken cancellationToken)
	{
		int valueOrDefault = TryReadActionInt(action, "unity.buyEntityId").GetValueOrDefault();
		if (valueOrDefault <= 0 && !IsMax10Action(action) && !IsBuiltInNativeBattlegroundsAction(action))
		{
			LogMessage($"{action.Type} 缺少购买覆盖层 entityId，跳过内部购买 option 以避免误触英雄技能");
			return false;
		}
		int entityId = ParseEntityId(action.SourceEntityId);
		if (entityId <= 0)
		{
			entityId = TryReadActionInt(action, "max1.sourceEntityId").GetValueOrDefault();
		}
		string text = action.Parameters.GetValueOrDefault("max1.sourceCardId") ?? action.Parameters.GetValueOrDefault("unity.cardId") ?? "";
		int position = TryReadActionInt(action, "max1.sourcePosition") ?? TryReadActionInt(action, "unity.zonePos").GetValueOrDefault();
		if (entityId <= 0 && string.IsNullOrWhiteSpace(text))
		{
			LogMessage($"{action.Type} 缺少盒子购买对象的精确 entityId/cardId，已拒绝购买");
			return false;
		}
		BridgeResponse bridgeResponse = await _client.SendAsync("buyBattlegroundsMinion", new
		{
			entityId = entityId,
			cardId = text,
			position = position,
			buyEntityId = valueOrDefault
		}, 10000, cancellationToken);
		if (!bridgeResponse.Ok)
		{
			_lastActionFailureDetail = bridgeResponse.Error;
			LogMessage($"{action.Type} 购买 option 不可用: {bridgeResponse.Error}");
			return false;
		}
		LogMessage($"{action.Type} 购买 option 已提交，等待离店/入手与金币扣费确认");
		if (IsMax10Action(action) || IsBuiltInNativeBattlegroundsAction(action))
		{
			int resolvedSourceEntityId = ((bridgeResponse.Data.TryGetProperty("targetEntityId", out var value) && value.TryGetInt32(out var value2)) ? value2 : entityId);
			if (await WaitForMax10ShopEntityToLeaveAsync(action, resolvedSourceEntityId, cancellationToken))
			{
				LogMessage(IsMax10Action(action) ? $"{action.Type} 已按超强AI指定 DragBuy option 执行并确认目标实体离开商店" : $"{action.Type} 已按内置酒馆当前 DragBuy option 执行并确认目标实体离开商店");
				return true;
			}
			LogMessage(IsMax10Action(action) ? $"{action.Type} 的超强AI DragBuy option 已提交但目标实体仍在商店" : $"{action.Type} 的内置酒馆 DragBuy option 已提交但目标实体仍在商店");
			return false;
		}
		if (await WaitForConfirmedShopPurchaseAsync(action, cancellationToken, 70, 500))
		{
			LogMessage($"{action.Type} 已通过 Battlegrounds buy option 提交并确认购买");
			return true;
		}
		LogMessage($"{action.Type} 购买 option 已提交但未同时确认购买变化与金币扣费");
		return false;
	}

	private async Task<bool> WaitForMax10ShopEntityToLeaveAsync(BotAction action, int resolvedSourceEntityId, CancellationToken cancellationToken)
	{
		int sourceEntityId = ((resolvedSourceEntityId > 0) ? resolvedSourceEntityId : ParseEntityId(action.SourceEntityId));
		if (sourceEntityId <= 0)
		{
			return false;
		}
		int? originalShopPlayerId = TryReadActionInt(action, "unity.playerId");
		int? goldBefore = TryReadActionInt(action, "hsauto.plan.goldBefore");
		int? sourceCost = TryReadActionInt(action, "hsauto.plan.sourceCost");
		bool directAi2Confirmation = IsDirectAi2Action(action);
		for (int attempt = 0; attempt < 64; attempt++)
		{
			if (!directAi2Confirmation)
			{
				await Task.Delay(GetAdaptiveConfirmationDelayMs(attempt), cancellationToken);
			}
			BridgeResponse bridgeResponse = await _client.SendAsync("battlegroundsEntityState", new
			{
				entityId = sourceEntityId
			}, 5000, cancellationToken);
			if (!bridgeResponse.Ok)
			{
				if (directAi2Confirmation)
				{
					await Task.Delay(GetAdaptiveConfirmationDelayMs(attempt), cancellationToken);
				}
				continue;
			}
			if (directAi2Confirmation && HasAdvancedOptionsPacket(bridgeResponse.Data, action))
			{
				LogMessage($"{action.Type} 已由新 OptionsPacket 事件确认");
				return true;
			}
			if (directAi2Confirmation && goldBefore.HasValue && sourceCost.HasValue && sourceCost.GetValueOrDefault() > 0 && ReadInt(bridgeResponse.Data, "manaReady") <= Math.Max(0, goldBefore.Value - sourceCost.Value))
			{
				LogMessage($"{action.Type} 已由金币预期变化事件确认");
				return true;
			}
			if (!ReadBool(bridgeResponse.Data, "exists"))
			{
				return true;
			}
			int num = ReadInt(bridgeResponse.Data, "playerId");
			int num2 = ReadInt(bridgeResponse.Data, "zonePosition");
			string a = ReadScalarString(bridgeResponse.Data, "zone");
			if (num2 <= 0 || !string.Equals(a, "PLAY", StringComparison.OrdinalIgnoreCase) || (originalShopPlayerId.HasValue && num != originalShopPlayerId.Value))
			{
				return true;
			}
			if (directAi2Confirmation)
			{
				await Task.Delay(GetAdaptiveConfirmationDelayMs(attempt), cancellationToken);
			}
		}
		return false;
	}

	private async Task<bool> WaitForConfirmedShopPurchaseAsync(BotAction action, CancellationToken cancellationToken, int maxAttempts = 12, int delayMs = 250)
	{
		if (!(await WaitForPurchasedCardToLeaveShopAsync(action, cancellationToken, maxAttempts, delayMs)))
		{
			return false;
		}
		int? goldBefore = TryReadActionInt(action, "hsauto.plan.goldBefore");
		int? sourceCost = TryReadActionInt(action, "hsauto.plan.sourceCost");
		if (!goldBefore.HasValue || !sourceCost.HasValue || sourceCost.Value <= 0)
		{
			return true;
		}
		int expectedGoldAtMost = Math.Max(0, goldBefore.Value - sourceCost.Value);
		for (int attempt = 0; attempt < 24; attempt++)
		{
			BridgeResponse bridgeResponse = await _client.SendAsync("battlegroundsStateLite", new
			{
				maxCards = 0,
				minimal = true,
				mode = "Battlegrounds"
			}, 5000, cancellationToken);
			if (bridgeResponse.Ok && bridgeResponse.Data.TryGetProperty("mana", out var value) && value.ValueKind == JsonValueKind.Object)
			{
				int num = ReadInt(value, "ready");
				if (num <= expectedGoldAtMost)
				{
					LogMessage($"{action.Type} 购买金币已确认：{goldBefore.Value} -> {num}，实时费用 {sourceCost.Value}");
					return true;
				}
			}
			await Task.Delay(250, cancellationToken);
		}
		LogMessage($"{action.Type} 目标已离开商店，但金币未按实时费用 {sourceCost.Value} 从 {goldBefore.Value} 扣除");
		return false;
	}

	private async Task<bool> TrySellBattlegroundsMinionOptionAsync(BotAction action, CancellationToken cancellationToken)
	{
		_lastSellOptionTemporarilyUnavailable = false;
		if (!int.TryParse(action.SourceEntityId, out var entityId) || entityId <= 0)
		{
			return false;
		}
		if (!action.Parameters.TryGetValue("unity.sellEntityId", out string value) || !int.TryParse(value, out var sellHoverEntityId) || sellHoverEntityId <= 0)
		{
			return false;
		}
		int maxAttempts = (IsMax10Action(action) ? 64 : 8);
		int attempt = 0;
		BridgeResponse bridgeResponse;
		while (true)
		{
			bridgeResponse = await _client.SendAsync("sellBattlegroundsMinion", new { entityId, sellHoverEntityId }, 10000, cancellationToken);
			if (bridgeResponse.Ok || !IsTransientBattlegroundsSellOptionUnavailable(bridgeResponse.Error) || attempt + 1 >= maxAttempts)
			{
				break;
			}
			if (attempt == 0)
			{
				LogMessage(IsMax10Action(action) ? "超强AI 出售对象已精确匹配；等待刚入场动画结束并恢复当前出售 option" : "内置酒馆出售对象已精确匹配；等待回合切换完成并恢复当前出售 option");
			}
			await Task.Delay(GetAdaptiveConfirmationDelayMs(attempt), cancellationToken);
			attempt++;
		}
		if (!bridgeResponse.Ok)
		{
			if (!IsMax10Action(action) && IsTransientBattlegroundsSellOptionUnavailable(bridgeResponse.Error))
			{
				_lastSellOptionTemporarilyUnavailable = true;
				_lastActionFailureDetail = "回合切换中的出售 option 暂未就绪，等待最新局面";
				LogMessage("SellMinion 出售 option 暂未就绪，交回主循环读取最新局面");
				return false;
			}
			LogMessage(IsMax10Action(action) ? ("SellMinion 出售 option 等待超时或不可用: " + bridgeResponse.Error) : ("SellMinion 出售 option 不可用，回退内部响应: " + bridgeResponse.Error));
			return false;
		}
		if (await WaitForBoardCardToLeaveAsync(action, cancellationToken))
		{
			LogMessage("SellMinion 已通过 Battlegrounds sell option 提交并确认出售");
			return true;
		}
		LogMessage("SellMinion 出售 option 已提交但未检测到随从离场，继续尝试内部响应");
		return false;
	}

	private static bool IsTransientBattlegroundsSellOptionUnavailable(string? error)
	{
		if (!string.IsNullOrWhiteSpace(error))
		{
			return error.IndexOf("GameState.GetOptionsPacket().List was not available", StringComparison.OrdinalIgnoreCase) >= 0;
		}
		return false;
	}

	private async Task<bool> WaitForPurchasedCardToLeaveShopAsync(BotAction action, CancellationToken cancellationToken, int maxAttempts = 12, int delayMs = 250)
	{
		object selector = BuildCardSelector(action);
		if (selector == null)
		{
			return false;
		}
		int handStateProbeInterval = Math.Max(1, 1000 / Math.Max(1, delayMs));
		for (int attempt = 0; attempt < maxAttempts; attempt++)
		{
			await Task.Delay(delayMs, cancellationToken);
			BridgeResponse bridgeResponse = await FindObjectsAsync(selector, 4, cancellationToken);
			JsonElement[] array = EnumerateBridgeObjects(bridgeResponse).ToArray();
			if (bridgeResponse.Ok && array.Length == 0)
			{
				return true;
			}
			JsonElement[] array2 = array;
			for (int i = 0; i < array2.Length; i++)
			{
				if (ReadString(array2[i], "name").Contains(" zone=HAND ", StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}
			}
			bool flag = attempt % handStateProbeInterval == 0;
			if (flag)
			{
				flag = await HasExpectedPurchasedCardInHandAsync(action, cancellationToken);
			}
			if (flag)
			{
				return true;
			}
			flag = attempt % handStateProbeInterval == 0;
			if (flag)
			{
				flag = await HasPendingAnyChoiceCardsAsync(cancellationToken);
			}
			if (flag)
			{
				LogMessage("BuyMinion 等待购买变化时检测到发现/选择界面，交给下一轮选择处理");
				return true;
			}
		}
		return false;
	}

	private async Task<bool> TryDropOnSellTargetAsync(BotAction action, CancellationToken cancellationToken)
	{
		string suppressionKey = BuildRetrySuppressionKey("dropOnSellTarget", action);
		if (!IsMax10Action(action) && IsRetrySuppressed(suppressionKey))
		{
			return false;
		}
		object obj = BuildCardSelector(action);
		object obj2 = BuildSellTargetSelector(action);
		if (obj == null || obj2 == null)
		{
			return false;
		}
		BridgeResponse response = await _client.SendAsync("dropOnHoverTarget", new
		{
			cardSelector = obj,
			targetSelector = obj2
		}, 10000, cancellationToken);
		bool flag = response.Ok;
		if (flag)
		{
			flag = await WaitForBoardCardToLeaveAsync(action, cancellationToken);
		}
		if (flag)
		{
			LogMessage($"{action.Type} 已通过 DragSell HoverTarget 出售并确认离场");
			return true;
		}
		if (response.Ok)
		{
			LogMessage($"{action.Type} 出售语义拖拽未产生局面变化，回退内部出售 option");
		}
		else
		{
			LogMessage($"{action.Type} 出售语义拖拽不可用，回退内部响应: {response.Error}");
			if (!IsMax10Action(action))
			{
				RememberRetryFailure(suppressionKey, response.Error);
			}
		}
		return false;
	}

	private async Task<bool> HasExpectedPurchasedCardInHandAsync(BotAction action, CancellationToken cancellationToken)
	{
		action.Parameters.TryGetValue("unity.cardId", out string expectedCardId);
		action.Parameters.TryGetValue("unity.name", out string expectedName);
		if (string.IsNullOrWhiteSpace(expectedCardId) && string.IsNullOrWhiteSpace(expectedName))
		{
			return false;
		}
		BridgeResponse response;
		try
		{
			response = await _client.SendAsync("battlegroundsStateLite", new
			{
				maxCards = 96,
				mode = "Battlegrounds",
				activeBattlegroundsOnly = true
			}, 5000, cancellationToken);
		}
		catch
		{
			return false;
		}
		foreach (JsonElement item2 in EnumerateBridgeObjects(response))
		{
			string text = ReadString(item2, "name");
			string text2 = ReadString(item2, "path");
			JsonElement item = ((item2.TryGetProperty("entity", out var value) && value.ValueKind == JsonValueKind.Object) ? value : default(JsonElement));
			string a = ((item.ValueKind == JsonValueKind.Object) ? ReadScalarString(item, "zone") : "");
			if (text.Contains(" zone=HAND ", StringComparison.OrdinalIgnoreCase) || text2.Contains(" zone=HAND ", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "HAND", StringComparison.OrdinalIgnoreCase))
			{
				string a2 = ((item.ValueKind == JsonValueKind.Object) ? ReadScalarString(item, "cardId") : "");
				string a3 = ((item.ValueKind == JsonValueKind.Object) ? ReadScalarString(item, "name") : "");
				bool num = !string.IsNullOrWhiteSpace(expectedCardId) && (string.Equals(a2, expectedCardId, StringComparison.OrdinalIgnoreCase) || text.Contains("cardId=" + expectedCardId, StringComparison.OrdinalIgnoreCase) || text2.Contains("cardId=" + expectedCardId, StringComparison.OrdinalIgnoreCase));
				bool flag = !string.IsNullOrWhiteSpace(expectedName) && (string.Equals(a3, expectedName, StringComparison.OrdinalIgnoreCase) || text.StartsWith(expectedName, StringComparison.OrdinalIgnoreCase));
				if (num | flag)
				{
					return true;
				}
			}
		}
		return false;
	}

	private async Task<bool> WaitForTavernUpgradeProgressAsync(BotAction action, CancellationToken cancellationToken)
	{
		int? goldBefore = TryReadActionInt(action, "hsauto.plan.goldBefore");
		int? tavernTierBefore = TryReadActionInt(action, "hsauto.plan.tavernTierBefore");
		bool directAi2Confirmation = IsDirectAi2Action(action);
		if (!goldBefore.HasValue && !tavernTierBefore.HasValue)
		{
			LogMessage("UpgradeTavern 缺少动作前酒馆等级/金币快照，拒绝无依据上报成功");
			return false;
		}
		for (int attempt = 0; attempt < 16; attempt++)
		{
			if (!directAi2Confirmation)
			{
				await Task.Delay(250, cancellationToken);
			}
			BridgeResponse bridgeResponse = await _client.SendAsync("battlegroundsStateLite", new
			{
				maxCards = 0,
				minimal = true,
				mode = "Battlegrounds"
			}, 5000, cancellationToken);
			if (!bridgeResponse.Ok)
			{
				if (directAi2Confirmation)
				{
					await Task.Delay(GetAdaptiveConfirmationDelayMs(attempt), cancellationToken);
				}
				continue;
			}
			if (directAi2Confirmation && HasAdvancedOptionsPacket(bridgeResponse.Data, action))
			{
				return true;
			}
			if (HasTavernUpgradeProgress(bridgeResponse.Data, goldBefore, tavernTierBefore))
			{
				return true;
			}
			if (directAi2Confirmation)
			{
				await Task.Delay(250, cancellationToken);
			}
		}
		return false;
	}

	private async Task<bool> TryPlayCardToBoardAsync(BotAction action, CancellationToken cancellationToken)
	{
		string suppressionKey = BuildRetrySuppressionKey("playCardToBoard", action);
		if (!IsMax10Action(action) && IsRetrySuppressed(suppressionKey))
		{
			return false;
		}
		object cardSelector = BuildCardSelector(action);
		if (cardSelector == null)
		{
			return false;
		}
		foreach (object item in BuildPlayTargetSelectors(action))
		{
			BridgeResponse bridgeResponse = await _client.SendAsync("dropOnHoverTarget", new
			{
				cardSelector = cardSelector,
				targetSelector = item
			}, 10000, cancellationToken);
			if (bridgeResponse.Ok)
			{
				if (await WaitForCardToLeaveHandAsync(action, cancellationToken))
				{
					LogMessage($"{action.Type} 已通过战场 HoverTarget 投放并确认离开手牌");
					return true;
				}
				if (await HasPendingAnyChoiceCardsAsync(cancellationToken))
				{
					LogMessage($"{action.Type} 已通过战场 HoverTarget 触发抉择/发现选择");
					return true;
				}
				LogMessage($"{action.Type} HoverTarget 投放未产生局面变化，继续尝试其他方式");
				return false;
			}
			if (!IsMax10Action(action))
			{
				RememberRetryFailure(suppressionKey, bridgeResponse.Error);
			}
		}
		return false;
	}

	private async Task<bool> TryPlayCardWithTargetAsync(BotAction action, CancellationToken cancellationToken)
	{
		object targetSelector = BuildTargetSelector(action);
		if (targetSelector == null)
		{
			return false;
		}
		if (int.TryParse(action.SourceEntityId, out var result) && result > 0 && int.TryParse(action.TargetEntityId, out var result2) && result2 > 0)
		{
			BridgeResponse bridgeResponse = await _client.SendAsync("playBattlegroundsCardWithTarget", new
			{
				sourceEntityId = result,
				targetEntityId = result2
			}, 10000, cancellationToken);
			if (bridgeResponse.Ok)
			{
				if (await WaitForCardToLeaveHandAsync(action, cancellationToken, 20))
				{
					LogMessage($"{action.Type} 已通过 Battlegrounds 目标出牌 option 提交并确认离开手牌");
					return true;
				}
				LogMessage($"{action.Type} 目标出牌 option 已提交但未检测到手牌离开，继续尝试二段内部响应");
			}
			else
			{
				LogMessage($"{action.Type} 目标出牌 option 不可用，尝试二段内部响应: {bridgeResponse.Error}");
			}
		}
		object obj = BuildNetworkResponseSelector(action, preferCardSelector: true);
		if (obj == null)
		{
			return false;
		}
		BridgeResponse bridgeResponse2 = await SendNetworkResponseAsync(obj, checkValidInput: true, cancellationToken);
		if (!IsAccepted(bridgeResponse2))
		{
			if (!bridgeResponse2.Ok)
			{
				LogMessage("手牌随从源选择失败，回退普通出牌: " + bridgeResponse2.Error);
			}
			return false;
		}
		await Task.Delay(250, cancellationToken);
		if (!IsAccepted(await SendNetworkResponseAsync(targetSelector, checkValidInput: true, cancellationToken)) && !IsAccepted(await SendNetworkResponseAsync(targetSelector, checkValidInput: false, cancellationToken)))
		{
			await ClickTargetSelectorAsync(action, cancellationToken);
			if (await WaitForCardToLeaveHandAsync(action, cancellationToken, 20))
			{
				LogMessage($"{action.Type} 已选择源卡牌并通过语义目标点击确认目标");
				return true;
			}
			LogMessage($"{action.Type} 已选择源卡牌，目标内部响应未接受且目标点击未确认出牌");
			return false;
		}
		if (await WaitForCardToLeaveHandAsync(action, cancellationToken, 20))
		{
			LogMessage($"{action.Type} 已通过源卡牌 + 目标卡牌内部响应执行");
			return true;
		}
		LogMessage($"{action.Type} 目标内部响应已接受但未检测到手牌离开");
		return false;
	}

	private async Task<bool> WaitForCardToLeaveHandAsync(BotAction action, CancellationToken cancellationToken, int maxAttempts = 10)
	{
		object selector = BuildCardSelector(action);
		if (selector == null)
		{
			return false;
		}
		for (int attempt = 0; attempt < maxAttempts; attempt++)
		{
			await Task.Delay(250, cancellationToken);
			BridgeResponse bridgeResponse = await FindObjectsAsync(selector, 4, cancellationToken);
			JsonElement[] array = EnumerateBridgeObjects(bridgeResponse).ToArray();
			if (bridgeResponse.Ok && array.Length == 0)
			{
				return true;
			}
			if (bridgeResponse.Ok && array.All((JsonElement item) => !ReadString(item, "name").Contains(" zone=HAND ", StringComparison.OrdinalIgnoreCase)))
			{
				return true;
			}
		}
		return false;
	}

	private async Task<bool> WaitForBoardCardToLeaveAsync(BotAction action, CancellationToken cancellationToken)
	{
		if (IsMax10Action(action))
		{
			int entityId = ParseEntityId(action.SourceEntityId);
			if (entityId <= 0)
			{
				return false;
			}
			bool directAi2Confirmation = IsDirectAi2Action(action);
			for (int attempt = 0; attempt < 32; attempt++)
			{
				if (!directAi2Confirmation)
				{
					await Task.Delay(GetAdaptiveConfirmationDelayMs(attempt), cancellationToken);
				}
				BridgeResponse bridgeResponse = await _client.SendAsync("battlegroundsEntityState", new { entityId }, 5000, cancellationToken);
				if (!bridgeResponse.Ok)
				{
					if (directAi2Confirmation)
					{
						await Task.Delay(GetAdaptiveConfirmationDelayMs(attempt), cancellationToken);
					}
					continue;
				}
				if ((directAi2Confirmation && HasAdvancedOptionsPacket(bridgeResponse.Data, action)) || !ReadBool(bridgeResponse.Data, "exists") || !string.Equals(ReadScalarString(bridgeResponse.Data, "zone"), "PLAY", StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}
				if (directAi2Confirmation)
				{
					await Task.Delay(GetAdaptiveConfirmationDelayMs(attempt), cancellationToken);
				}
			}
			return false;
		}
		object selector = BuildCardSelector(action);
		if (selector == null)
		{
			return false;
		}
		for (int entityId = 0; entityId < 32; entityId++)
		{
			await Task.Delay(250, cancellationToken);
			BridgeResponse bridgeResponse2 = await FindObjectsAsync(selector, 4, cancellationToken);
			JsonElement[] array = EnumerateBridgeObjects(bridgeResponse2).ToArray();
			if (bridgeResponse2.Ok && array.Length == 0)
			{
				return true;
			}
			if (bridgeResponse2.Ok && array.All((JsonElement item) => !ReadString(item, "name").Contains(" zone=PLAY ", StringComparison.OrdinalIgnoreCase)))
			{
				return true;
			}
		}
		return false;
	}

	private async Task<bool> TryChooseDiscoverAsync(BotAction action, CancellationToken cancellationToken)
	{
		if (IsHeroChoiceAction(action))
		{
			return await TryChooseHeroAsync(action, cancellationToken);
		}
		if (IsTrinketChoiceAction(action))
		{
			return await TryChooseTrinketAsync(action, cancellationToken);
		}
		return await TryChooseStandardDiscoverAsync(action, cancellationToken);
	}

	private async Task<bool> TryChooseStandardDiscoverAsync(BotAction action, CancellationToken cancellationToken)
	{
		_choiceSelectionDeferred = false;
		if (await TrySelectFriendlyChoiceByIndexAsync(action, cancellationToken))
		{
			switch (await WaitForStandardChoiceProgressAsync(action, cancellationToken))
			{
			case StandardChoiceProgress.Closed:
				LogMessage("发现/抉择选项已通过当前 Unity 选择列表完成选择");
				return true;
			case StandardChoiceProgress.AdvancedToNextChoice:
				LogMessage("当前 Unity 选择列表已确认并进入下一层选择");
				return true;
			}
			if (await TryConfirmFriendlyChoiceAsync(cancellationToken))
			{
				switch (await WaitForStandardChoiceProgressAsync(action, cancellationToken))
				{
				case StandardChoiceProgress.Closed:
					LogMessage("当前 Unity 选择列表已通过确认回调完成选择");
					return true;
				case StandardChoiceProgress.AdvancedToNextChoice:
					LogMessage("当前 Unity 选择列表确认后进入下一层选择");
					return true;
				}
			}
		}
		if (_choiceSelectionDeferred)
		{
			return false;
		}
		if (await TryNetworkResponseAsync(action, preferCardSelector: true, cancellationToken))
		{
			await Task.Delay(650, cancellationToken);
			switch (await WaitForStandardChoiceProgressAsync(action, cancellationToken))
			{
			case StandardChoiceProgress.Closed:
				LogMessage("发现选项已通过内部响应选择");
				return true;
			case StandardChoiceProgress.AdvancedToNextChoice:
				LogMessage("发现选项已确认并出现下一层选择，等待下一轮继续确认");
				return true;
			}
			LogMessage("发现选项已选中，但选择页面尚未关闭，尝试确认当前选择");
			if (await TryConfirmFriendlyChoiceAsync(cancellationToken))
			{
				switch (await WaitForStandardChoiceProgressAsync(action, cancellationToken))
				{
				case StandardChoiceProgress.Closed:
					LogMessage("发现/抉择选项已通过确认回调完成");
					return true;
				case StandardChoiceProgress.AdvancedToNextChoice:
					LogMessage("发现/抉择选项确认后进入下一层选择");
					return true;
				}
			}
		}
		if (await ClickSemanticObjectAsync(action, cancellationToken))
		{
			await Task.Delay(350, cancellationToken);
			switch (await WaitForStandardChoiceProgressAsync(action, cancellationToken))
			{
			case StandardChoiceProgress.Closed:
				LogMessage("发现选项已点选");
				return true;
			case StandardChoiceProgress.AdvancedToNextChoice:
				LogMessage("发现选项已点选并进入下一层选择");
				return true;
			}
		}
		LogMessage($"{action.Type} 未完成点选，等待下一轮重试");
		return false;
	}

	private async Task<bool> TrySelectFriendlyChoiceByIndexAsync(BotAction action, CancellationToken cancellationToken)
	{
		int optionIndex = action.OptionIndex ?? TryReadActionInt(action, "unity.choiceIndex").GetValueOrDefault();
		int expectedDarkGiftEntityId = (int.TryParse(action.SourceEntityId, out var result) ? result : 0);
		bool result2 = default;
		bool useBuiltInDarkGiftChoiceFlow = (action.Parameters.TryGetValue("hsauto.builtInDarkGiftChoiceFlow", out string value) && bool.TryParse(value, out result2)) & result2;
		BridgeResponse bridgeResponse = ((!useBuiltInDarkGiftChoiceFlow) ? (await _client.SendAsync("selectFriendlyChoice", new { optionIndex, expectedDarkGiftEntityId }, 5000, cancellationToken)) : (await _client.SendAsync("selectFriendlyChoice", new
		{
			mode = "BuiltInDarkGift",
			optionIndex = optionIndex,
			expectedDarkGiftEntityId = expectedDarkGiftEntityId
		}, 5000, cancellationToken)));
		BridgeResponse bridgeResponse2 = bridgeResponse;
		if (bridgeResponse2.Data.ValueKind == JsonValueKind.Object && bridgeResponse2.Data.TryGetProperty("selectionDeferred", out var value2) && value2.ValueKind == JsonValueKind.True)
		{
			_choiceSelectionDeferred = true;
			LogMessage("黑暗发现候选尚未全部展示或已变化，等待最新局面后重试推荐选择");
			return false;
		}
		if (!bridgeResponse2.Ok)
		{
			LogMessage("按当前 Unity 选择列表选择失败: " + bridgeResponse2.Error);
			await Task.Delay(650, cancellationToken);
			if (!(await HasPendingStandardChoiceCardsAsync(cancellationToken)))
			{
				LogMessage("选择列表请求未及时返回，但选择页面已关闭，按成功处理");
				return true;
			}
			return false;
		}
		if (useBuiltInDarkGiftChoiceFlow)
		{
			LogMessage("内置黑暗发现已通过专用可视卡生命周期提交，等待候选项收起");
		}
		await Task.Delay(650, cancellationToken);
		return true;
	}

	private async Task<bool> TryConfirmFriendlyChoiceAsync(CancellationToken cancellationToken)
	{
		_ = 1;
		try
		{
			BridgeResponse bridgeResponse = await _client.SendAsync("confirmFriendlyChoice", null, 5000, cancellationToken);
			if (bridgeResponse.Ok)
			{
				LogMessage("已通过 ChoiceCardMgr 确认当前选择");
				await Task.Delay(650, cancellationToken);
				return true;
			}
			LogMessage("ChoiceCardMgr 当前选择确认不可用: " + bridgeResponse.Error);
			return false;
		}
		catch (Exception ex) when (!(ex is OperationCanceledException))
		{
			LogMessage("ChoiceCardMgr 当前选择确认异常: " + ex.Message);
			return false;
		}
	}

	private async Task<bool> ExecuteBattlegroundsEndTurnAsync(CancellationToken cancellationToken)
	{
		BridgeResponse bridgeResponse = await _client.SendAsync("battlegroundsEndTurn", null, 10000, cancellationToken);
		if (IsAccepted(bridgeResponse))
		{
			LogMessage("EndTurn 已按 超强AI 推荐通过 GameState.SendOption 执行");
			return true;
		}
		LogMessage("EndTurn 未执行：" + (bridgeResponse.Error ?? "当前无可用结束回合选项"));
		return false;
	}

	private async Task<bool> ExecuteBattlegroundsConcedeAsync(BotAction action, CancellationToken cancellationToken)
	{
		BridgeResponse bridgeResponse = await _client.SendAsync("battlegroundsConcede", new
		{
			dryRun = false,
			requireTopFour = action.Parameters.ContainsKey("hsauto.topFour"),
			expectedTurn = action.Parameters.GetValueOrDefault("hsauto.expectedTurn", "0"),
			expectedHero = action.Parameters.GetValueOrDefault("hsauto.expectedHero", "0")
		}, 10000, cancellationToken);
		if (IsAccepted(bridgeResponse))
		{
			LogMessage("战棋投降已通过 GameState.Concede 执行");
			return true;
		}
		LogMessage("Concede 未执行：" + (bridgeResponse.Error ?? "游戏未接受投降"));
		return false;
	}

	private async Task<bool> ExecuteBattlegroundsPassAsync(BotAction action, CancellationToken token)
	{
		int entityId = ParseEntityId(action.SourceEntityId);
		int playerId = TryReadActionInt(action, "duos.playerId").GetValueOrDefault();
		BridgeResponse bridgeResponse = await _client.SendAsync("passBattlegroundsCard", new
		{
			entityId = entityId,
			playerId = playerId,
			cardId = action.Parameters.GetValueOrDefault("unity.cardId"),
			turn = (TryReadActionInt(action, "duos.turn") ?? (-1)),
			optionsPacketId = (TryReadActionInt(action, "duos.optionsPacketId") ?? (-1))
		}, 5000, token);
		if (!IsAccepted(bridgeResponse))
		{
			_lastActionFailureDetail = bridgeResponse.Error ?? "传牌未被客户端接受";
			return false;
		}
		for (int attempt = 0; attempt < 12; attempt++)
		{
			BridgeResponse bridgeResponse2 = await _client.SendAsync("battlegroundsEntityState", new { entityId }, 3000, token);
			if (bridgeResponse2.Ok && (!ReadBool(bridgeResponse2.Data, "exists") || ReadString(bridgeResponse2.Data, "zone") != "HAND" || ReadInt(bridgeResponse2.Data, "playerId") != playerId))
			{
				LogMessage($"双人传牌已确认：entityId={entityId}");
				return true;
			}
			if (attempt < 11)
			{
				await Task.Delay(250, token);
			}
		}
		_lastActionFailureDetail = "传牌提交后未确认手牌离开，等待新局面";
		return false;
	}

	private async Task<bool> ExecuteBattlegroundsOptionActionAsync(BotAction action, CancellationToken cancellationToken, bool soloAi3 = false)
	{
		int sourceEntityId = ParseEntityId(action.SourceEntityId);
		if (sourceEntityId <= 0 && action.Parameters.TryGetValue("max1.sourceEntityId", out string value))
		{
			int.TryParse(value, out sourceEntityId);
		}
		if (sourceEntityId <= 0)
		{
			sourceEntityId = TryReadActionInt(action, "unity.entityId").GetValueOrDefault();
		}
		int targetEntityId = ParseEntityId(action.TargetEntityId);
		if (targetEntityId <= 0 && action.Parameters.TryGetValue("max1.targetEntityId", out string value2))
		{
			int.TryParse(value2, out targetEntityId);
		}
		action.Parameters.TryGetValue("max1.sourceCardId", out string sourceCardId);
		action.Parameters.TryGetValue("max1.targetCardId", out string targetCardId);
		action.Parameters.TryGetValue("max1.subOptionCardId", out string value3);
		int valueOrDefault = TryReadActionInt(action, "max1.subOptionEntityId").GetValueOrDefault();
		bool flag = valueOrDefault > 0 || !string.IsNullOrWhiteSpace(value3);
		string subOptionCardId = (flag ? (value3 ?? "") : action.Parameters.GetValueOrDefault("unity.subOptionCardId"));
		if (sourceCardId == null)
		{
			sourceCardId = action.Parameters.GetValueOrDefault("unity.cardId");
		}
		int sourcePosition = TryReadActionInt(action, "max1.sourcePosition") ?? TryReadActionInt(action, "unity.zonePos").GetValueOrDefault();
		int targetPosition = TryReadActionInt(action, "max1.targetPosition").GetValueOrDefault();
		int subOptionIndex = (flag ? (TryReadActionInt(action, "max1.subOptionIndex") ?? (-1)) : (TryReadActionInt(action, "unity.subOptionIndex") ?? (-1)));
		int subOptionEntityId = (flag ? valueOrDefault : TryReadActionInt(action, "unity.subOptionEntityId").GetValueOrDefault());
		int subOptionPosition = (flag ? TryReadActionInt(action, "max1.subOptionPosition").GetValueOrDefault() : TryReadActionInt(action, "unity.subOptionPosition").GetValueOrDefault());
		string nativeActionName = GetNativeBattlegroundsActionName(action);
		bool flag2 = IsDirectAi2Action(action);
		BattlegroundsHeroPowerBaseline heroPowerBaseline = null;
		if (flag2 && action.Type == BotActionType.UseHeroPower)
		{
			(bool, BattlegroundsHeroPowerBaseline, string) tuple = await ReadBattlegroundsHeroPowerBaselineAsync(sourceEntityId, sourceCardId, cancellationToken);
			if (!tuple.Item1 || (object)tuple.Item2 == null)
			{
				_lastActionFailureDetail = tuple.Item3;
				LogMessage("hero_skill 前置校验失败：" + tuple.Item3);
				return false;
			}
			heroPowerBaseline = tuple.Item2;
		}
		BridgeResponse bridgeResponse = await _client.SendAsync("battlegroundsOptionAction", new
		{
			dryRun = false,
			actionName = nativeActionName,
			sourceEntityId = sourceEntityId,
			sourceCardId = sourceCardId,
			sourcePosition = sourcePosition,
			targetEntityId = targetEntityId,
			targetCardId = targetCardId,
			targetPosition = targetPosition,
			subOptionIndex = subOptionIndex,
			subOptionEntityId = subOptionEntityId,
			subOptionCardId = subOptionCardId,
			subOptionPosition = subOptionPosition,
			boardPosition = action.BoardPosition.GetValueOrDefault()
		}, 10000, cancellationToken);
		if (IsAccepted(bridgeResponse))
		{
			string text = (bridgeResponse.Data.TryGetProperty("targetResolution", out var value4) ? value4.GetString() : null);
			int value5 = ((bridgeResponse.Data.TryGetProperty("boardPosition", out var value6) && value6.TryGetInt32(out var value7)) ? value7 : 0);
			string text2 = (bridgeResponse.Data.TryGetProperty("subOptionCardId", out var value8) ? value8.GetString() : null);
			int value9 = ((bridgeResponse.Data.TryGetProperty("subOptionIndex", out var value10) && value10.TryGetInt32(out var value11)) ? value11 : (-1));
			LogMessage((IsMax10Action(action) ? (nativeActionName + " 已按超强AI原始选项执行：") : (nativeActionName + " 已按内置酒馆当前原始选项执行：")) + $"source={sourceEntityId}/{sourceCardId}，" + $"subOption={subOptionIndex}:{subOptionEntityId}/{subOptionCardId}" + $"->{value9}:{text2 ?? "none"}，" + $"target={targetEntityId}/{targetCardId}，" + "resolution=" + (text ?? "none") + "，" + $"boardPosition={value5}");
			if ((string.Equals(nativeActionName, "play", StringComparison.OrdinalIgnoreCase) || string.Equals(nativeActionName, "special", StringComparison.OrdinalIgnoreCase)) && IsHandAction(action))
			{
				if (await WaitForMax10HandEntityToLeaveAsync(action, sourceEntityId, cancellationToken))
				{
					LogMessage($"{nativeActionName} 已确认：实体 {sourceEntityId} 已离开手牌区");
					return true;
				}
				if (await HasPendingAnyChoiceCardsAsync(cancellationToken))
				{
					LogMessage(nativeActionName + " 已打开选择界面，按已产生实际进展处理");
					return true;
				}
				_lastActionFailureDetail = $"{nativeActionName} 已提交但实体 {sourceEntityId} 仍在手牌区";
				LogMessage($"{nativeActionName} 未确认成功：实体 {sourceEntityId} 仍在手牌区，等待最新局面重试");
				return false;
			}
			if (string.Equals(nativeActionName, "activate", StringComparison.OrdinalIgnoreCase))
			{
				(bool, string) tuple2 = await WaitForBattlegroundsActivateProgressAsync(action, sourceEntityId, cancellationToken);
				if (tuple2.Item1)
				{
					LogMessage("activate 已确认实际生效：" + tuple2.Item2);
					return true;
				}
				_lastActionFailureDetail = "activate 原生响应已接受，但未检测到金币扣除或发动状态变化";
				LogMessage("activate 未确认成功：原生响应返回后金币、来源状态和可执行性均未变化，等待最新局面重试");
				return false;
			}
			if (action.Type == BotActionType.UseHeroPower && (object)heroPowerBaseline != null)
			{
				(bool, string) tuple3 = await WaitForBattlegroundsHeroPowerProgressAsync(action, sourceEntityId, heroPowerBaseline, soloAi3, (soloAi3 && heroPowerBaseline.CardId == "BG20_HERO_301p" && targetPosition > 0 && !string.IsNullOrWhiteSpace(targetCardId)) ? targetEntityId : 0, cancellationToken);
				if (tuple3.Item1)
				{
					LogMessage("hero_skill 已确认实际生效：" + tuple3.Item2);
					return true;
				}
				_lastActionFailureDetail = "hero_skill 原生响应已接受，但未检测到金币、耗尽、选项或选择状态变化";
				LogMessage("hero_skill 未确认成功：原生响应返回后局面没有实际变化，停止推进旧推荐");
				return false;
			}
			if (action.Type == BotActionType.BuyDarkGift)
			{
				if (await WaitForPendingChoiceCardsAsync(cancellationToken, 20))
				{
					LogMessage("dark_gift 已确认打开原生黑暗发现选择界面");
					return true;
				}
				_lastActionFailureDetail = "dark_gift 原生响应已接受，但未检测到黑暗发现选择界面";
				LogMessage("dark_gift 未确认成功：原生响应返回后没有出现选择界面，等待最新局面重试");
				return false;
			}
			return true;
		}
		LogMessage(GetNativeBattlegroundsActionName(action) + " 原始选项未执行：" + (bridgeResponse.Error ?? "当前选项未接受"));
		_lastActionFailureDetail = bridgeResponse.Error ?? "当前选项未接受";
		if (IsMax10Action(action))
		{
			JsonValueKind valueKind = bridgeResponse.Data.ValueKind;
			if (valueKind != JsonValueKind.Undefined && valueKind != JsonValueKind.Null)
			{
				LogMessage("超强AI 原始选项诊断：" + bridgeResponse.Data.GetRawText());
			}
		}
		return false;
	}

	private async Task<(bool Ready, BattlegroundsHeroPowerBaseline? State, string Evidence)> ReadBattlegroundsHeroPowerBaselineAsync(int sourceEntityId, string? expectedCardId, CancellationToken cancellationToken)
	{
		if (sourceEntityId <= 0)
		{
			return (Ready: false, State: null, Evidence: "英雄技能来源实体无效");
		}
		BridgeResponse bridgeResponse = await _client.SendAsync("battlegroundsEntityState", new
		{
			entityId = sourceEntityId
		}, 5000, cancellationToken);
		if (!bridgeResponse.Ok)
		{
			return (Ready: false, State: null, Evidence: bridgeResponse.Error ?? "无法读取英雄技能来源状态");
		}
		if (!ReadBool(bridgeResponse.Data, "exists"))
		{
			return (Ready: false, State: null, Evidence: $"英雄技能实体 {sourceEntityId} 已不存在");
		}
		string text = ReadScalarString(bridgeResponse.Data, "zone");
		if (!string.Equals(text, "PLAY", StringComparison.OrdinalIgnoreCase))
		{
			return (Ready: false, State: null, Evidence: $"英雄技能实体 {sourceEntityId} 不在 PLAY（{text}）");
		}
		string text2 = ReadScalarString(bridgeResponse.Data, "cardId");
		if (!string.IsNullOrWhiteSpace(expectedCardId) && !string.Equals(text2, expectedCardId, StringComparison.OrdinalIgnoreCase))
		{
			return (Ready: false, State: null, Evidence: $"英雄技能实体 {sourceEntityId} 的卡牌已变化：{expectedCardId} -> {text2}");
		}
		bool flag = ReadBool(bridgeResponse.Data, "exhausted");
		if (flag)
		{
			return (Ready: false, State: null, Evidence: $"英雄技能实体 {sourceEntityId} 已耗尽");
		}
		bool? hasResponse = TryReadOptionalBool(bridgeResponse.Data, "hasResponse");
		bool? flag2 = TryReadOptionalBool(bridgeResponse.Data, "isValidOption");
		if (ReadBool(bridgeResponse.Data, "optionsPacketAvailable") && hasResponse.HasValue && hasResponse != true && ((!flag2) ?? false))
		{
			return (Ready: false, State: null, Evidence: $"当前 OptionsPacket 不包含英雄技能实体 {sourceEntityId}");
		}
		return (Ready: true, State: new BattlegroundsHeroPowerBaseline(text2, text, ReadInt(bridgeResponse.Data, "manaReady"), ReadInt(bridgeResponse.Data, "optionsPacketId"), flag, ReadInt(bridgeResponse.Data, "heroPowerActivationsThisTurn"), hasResponse, flag2), Evidence: "英雄技能来源与当前 OptionsPacket 匹配");
	}

	private async Task<(bool Confirmed, string Evidence)> WaitForBattlegroundsHeroPowerProgressAsync(BotAction action, int sourceEntityId, BattlegroundsHeroPowerBaseline baseline, bool soloAi3, int devourTargetId, CancellationToken cancellationToken)
	{
		int? goldBefore = ((baseline.ManaReady > 0) ? new int?(baseline.ManaReady) : TryReadActionInt(action, "hsauto.plan.goldBefore"));
		int unavailableReads = 0;
		for (int attempt = 0; attempt < 20; attempt++)
		{
			if (attempt > 0)
			{
				await Task.Delay((soloAi3 && attempt >= 12) ? 750 : GetAdaptiveConfirmationDelayMs(attempt - 1), cancellationToken);
			}
			bool checkTarget = devourTargetId > 0 && attempt % 4 == 2;
			BridgeResponse bridgeResponse = await _client.SendAsync("battlegroundsEntityState", new
			{
				entityId = (checkTarget ? devourTargetId : sourceEntityId)
			}, 5000, cancellationToken);
			if (checkTarget)
			{
				if (bridgeResponse.Ok && ReadBool(bridgeResponse.Data, "exists") && ReadInt(bridgeResponse.Data, "entityId") == devourTargetId && ReadScalarString(bridgeResponse.Data, "cardId") == action.Parameters["max1.targetCardId"] && ReadScalarString(bridgeResponse.Data, "zone") == "SETASIDE")
				{
					return (Confirmed: true, Evidence: $"吞噬目标 {devourTargetId} 已从场上移至 SETASIDE");
				}
			}
			else
			{
				if (!bridgeResponse.Ok)
				{
					continue;
				}
				if (!ReadBool(bridgeResponse.Data, "exists"))
				{
					return (Confirmed: true, Evidence: $"技能实体 {sourceEntityId} 已离开当前实体表");
				}
				string text = ReadScalarString(bridgeResponse.Data, "zone");
				if (!string.Equals(text, baseline.Zone, StringComparison.OrdinalIgnoreCase))
				{
					return (Confirmed: true, Evidence: "技能实体区域 " + baseline.Zone + " -> " + text);
				}
				string text2 = ReadScalarString(bridgeResponse.Data, "cardId");
				if (!string.IsNullOrWhiteSpace(baseline.CardId) && !string.Equals(text2, baseline.CardId, StringComparison.OrdinalIgnoreCase))
				{
					return (Confirmed: true, Evidence: "技能实体卡牌 " + baseline.CardId + " -> " + text2);
				}
				int num = ReadInt(bridgeResponse.Data, "manaReady");
				if (goldBefore.HasValue && goldBefore.GetValueOrDefault() > 0 && num < goldBefore.Value)
				{
					return (Confirmed: true, Evidence: $"金币 {goldBefore.Value} -> {num}");
				}
				if (!baseline.Exhausted && ReadBool(bridgeResponse.Data, "exhausted"))
				{
					return (Confirmed: true, Evidence: $"技能实体 {sourceEntityId} 已进入耗尽状态");
				}
				int num2 = ReadInt(bridgeResponse.Data, "heroPowerActivationsThisTurn");
				if (num2 > baseline.ActivationsThisTurn)
				{
					return (Confirmed: true, Evidence: $"技能实体 {sourceEntityId} 使用次数 {baseline.ActivationsThisTurn} -> {num2}");
				}
				bool? flag = TryReadOptionalBool(bridgeResponse.Data, "hasResponse");
				bool? flag2 = TryReadOptionalBool(bridgeResponse.Data, "isValidOption");
				if (((baseline.HasResponse ?? true) || !((!baseline.IsValidOption) ?? false)) && ReadBool(bridgeResponse.Data, "optionsPacketAvailable") && flag.HasValue && flag != true && !(flag2 ?? true))
				{
					unavailableReads++;
					if (unavailableReads >= 2)
					{
						return (Confirmed: true, Evidence: $"技能实体 {sourceEntityId} 已连续两次不再是当前选项");
					}
				}
				else
				{
					unavailableReads = 0;
				}
				bool flag3 = attempt == 0 || attempt % 4 == 3;
				if (flag3)
				{
					flag3 = await HasPendingAnyChoiceCardsAsync(cancellationToken);
				}
				if (flag3)
				{
					return (Confirmed: true, Evidence: "英雄技能已打开原生选择界面");
				}
			}
		}
		return (Confirmed: false, Evidence: "未检测到英雄技能后的权威局面变化");
	}

	private async Task<(bool Confirmed, string Evidence)> WaitForBattlegroundsActivateProgressAsync(BotAction action, int sourceEntityId, CancellationToken cancellationToken)
	{
		if (sourceEntityId <= 0)
		{
			return (Confirmed: false, Evidence: "发动来源实体无效");
		}
		int? goldBefore = TryReadActionInt(action, "hsauto.plan.goldBefore");
		int stableUnavailableReads = 0;
		bool directAi2Confirmation = IsDirectAi2Action(action);
		for (int attempt = 0; attempt < 64; attempt++)
		{
			if (!directAi2Confirmation)
			{
				await Task.Delay(GetAdaptiveConfirmationDelayMs(attempt), cancellationToken);
			}
			BridgeResponse response = await _client.SendAsync("battlegroundsEntityState", new
			{
				entityId = sourceEntityId
			}, 5000, cancellationToken);
			if (!response.Ok)
			{
				if (directAi2Confirmation)
				{
					await Task.Delay(GetAdaptiveConfirmationDelayMs(attempt), cancellationToken);
				}
				continue;
			}
			if (directAi2Confirmation && HasAdvancedOptionsPacket(response.Data, action))
			{
				return (Confirmed: true, Evidence: "原生 OptionsPacket 已更新");
			}
			if (!ReadBool(response.Data, "exists"))
			{
				return (Confirmed: true, Evidence: $"来源实体 {sourceEntityId} 已离开当前实体表");
			}
			string text = ReadScalarString(response.Data, "zone");
			if (!string.Equals(text, "PLAY", StringComparison.OrdinalIgnoreCase))
			{
				return (Confirmed: true, Evidence: $"来源实体 {sourceEntityId} 已离开场面区（{text}）");
			}
			if (goldBefore.HasValue && response.Data.TryGetProperty("manaReady", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var value2) && value2 < goldBefore.Value)
			{
				return (Confirmed: true, Evidence: $"金币 {goldBefore.Value} -> {value2}");
			}
			if (ReadBool(response.Data, "exhausted"))
			{
				return (Confirmed: true, Evidence: $"来源实体 {sourceEntityId} 已进入本回合发动耗尽状态");
			}
			bool flag = IsMax10Action(action);
			if (flag)
			{
				flag = await HasPendingAnyChoiceCardsAsync(cancellationToken);
			}
			if (flag)
			{
				return (Confirmed: true, Evidence: "发动已打开原生选择界面");
			}
			if (response.Data.TryGetProperty("interactableObject", out var value3) && value3.ValueKind == JsonValueKind.False)
			{
				return (Confirmed: true, Evidence: $"来源实体 {sourceEntityId} 的发动交互标记已由服务器清除");
			}
			bool? flag2 = TryReadOptionalBool(response.Data, "hasResponse");
			bool? flag3 = TryReadOptionalBool(response.Data, "isValidOption");
			if (ReadBool(response.Data, "optionsPacketAvailable") && flag2.HasValue && flag2 != true && !(flag3 ?? true))
			{
				stableUnavailableReads++;
				if (stableUnavailableReads >= 2)
				{
					return (Confirmed: true, Evidence: $"来源实体 {sourceEntityId} 已连续两次不再是可发动选项");
				}
			}
			else
			{
				stableUnavailableReads = 0;
			}
			if (directAi2Confirmation)
			{
				await Task.Delay(GetAdaptiveConfirmationDelayMs(attempt), cancellationToken);
			}
		}
		return (Confirmed: false, Evidence: "未检测到发动后的权威局面变化");
	}

	private async Task<bool> WaitForMax10HandEntityToLeaveAsync(BotAction action, int entityId, CancellationToken cancellationToken)
	{
		if (entityId <= 0)
		{
			return false;
		}
		bool directAi2Confirmation = IsDirectAi2Action(action);
		for (int attempt = 0; attempt < 32; attempt++)
		{
			if (!directAi2Confirmation)
			{
				await Task.Delay(GetAdaptiveConfirmationDelayMs(attempt), cancellationToken);
			}
			BridgeResponse bridgeResponse = await _client.SendAsync("battlegroundsEntityState", new { entityId }, 5000, cancellationToken);
			if (!bridgeResponse.Ok)
			{
				if (directAi2Confirmation)
				{
					await Task.Delay(GetAdaptiveConfirmationDelayMs(attempt), cancellationToken);
				}
				continue;
			}
			if ((directAi2Confirmation && HasAdvancedOptionsPacket(bridgeResponse.Data, action)) || !ReadBool(bridgeResponse.Data, "exists") || !string.Equals(ReadScalarString(bridgeResponse.Data, "zone"), "HAND", StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
			if (directAi2Confirmation)
			{
				await Task.Delay(GetAdaptiveConfirmationDelayMs(attempt), cancellationToken);
			}
		}
		return false;
	}

	private async Task<bool> TryReorderBoardAsync(BotAction action, CancellationToken cancellationToken)
	{
		int num = ParseEntityId(action.SourceEntityId);
		if (num > 0)
		{
			int? boardPosition = action.BoardPosition;
			if (boardPosition.HasValue && boardPosition.GetValueOrDefault() > 0)
			{
				BridgeResponse bridgeResponse = await _client.SendAsync("battlegroundsReorder", new
				{
					entityId = num,
					boardPosition = action.BoardPosition.Value,
					allowUncheckedFinalRecruitSubmission = IsMax10Action(action)
				}, 10000, cancellationToken);
				if (IsAccepted(bridgeResponse))
				{
					if (await WaitForReorderBoardConfirmedAsync(action, cancellationToken))
					{
						LogMessage($"ReorderBoard 已确认：{action.SourceEntityId} -> 第 {action.BoardPosition} 位，场面实体数量未减少");
						return true;
					}
					LogMessage("ReorderBoard 提交后未确认目标站位，已按失败处理并停止推进盒子站位步骤");
					return false;
				}
				LogMessage("ReorderBoard 未执行：" + bridgeResponse.Error);
				return false;
			}
		}
		LogMessage("ReorderBoard 缺少当前场面实体或目标站位");
		return false;
	}

	private async Task<bool> WaitForReorderBoardConfirmedAsync(BotAction action, CancellationToken cancellationToken)
	{
		if (!action.Parameters.TryGetValue("max1.desiredOrder", out string value) && !action.Parameters.TryGetValue("hsauto.desiredOrder", out value))
		{
			return false;
		}
		int[] expectedEntityIds = (from entityId in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(ParseEntityId)
			where entityId > 0
			select entityId).Distinct().ToArray();
		int sourceEntityId = ParseEntityId(action.SourceEntityId);
		if (expectedEntityIds.Length != 0 && sourceEntityId > 0)
		{
			int? boardPosition = action.BoardPosition;
			if (boardPosition.HasValue && boardPosition.GetValueOrDefault() > 0)
			{
				HashSet<int> expectedSet = expectedEntityIds.ToHashSet();
				bool requireExactMax10Order = IsMax10Action(action);
				int[] expectedOrderAfterStep = (requireExactMax10Order ? (from entityId in action.Parameters.GetValueOrDefault("max1.expectedOrderAfterStep", "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(ParseEntityId)
					where entityId > 0
					select entityId).Distinct().ToArray() : Array.Empty<int>());
				if (requireExactMax10Order && (expectedOrderAfterStep.Length != expectedEntityIds.Length || !expectedOrderAfterStep.ToHashSet().SetEquals(expectedSet)))
				{
					LogMessage("ReorderBoard 缺少超强AI2.0 单步后的完整预期顺序，拒绝宽松确认");
					return false;
				}
				int[] lastObservedOrder = Array.Empty<int>();
				for (int attempt = 0; attempt < 24; attempt++)
				{
					if (attempt > 0)
					{
						await Task.Delay(250, cancellationToken);
					}
					if (requireExactMax10Order)
					{
						BridgeResponse bridgeResponse = await _client.SendAsync("battlegroundsEntityStates", new
						{
							entityIds = expectedEntityIds
						}, 5000, cancellationToken);
						if (!bridgeResponse.Ok || !bridgeResponse.Data.TryGetProperty("entities", out var value2) || value2.ValueKind != JsonValueKind.Array)
						{
							continue;
						}
						var array = (from entity in value2.EnumerateArray()
							where ReadBool(entity, "exists")
							where string.Equals(ReadScalarString(entity, "zone"), "PLAY", StringComparison.OrdinalIgnoreCase)
							select new
							{
								EntityId = ReadInt(entity, "entityId"),
								Position = ReadInt(entity, "zonePosition")
							} into entity
							where expectedSet.Contains(entity.EntityId) && entity.Position > 0
							orderby entity.Position
							select entity).ToArray();
						if (array.Length == expectedEntityIds.Length && array.Select(entity => entity.Position).Distinct().Count() == expectedEntityIds.Length)
						{
							lastObservedOrder = array.Select(entity => entity.EntityId).ToArray();
							if (Enumerable.SequenceEqual(lastObservedOrder, expectedOrderAfterStep))
							{
								return true;
							}
						}
						continue;
					}
					BridgeResponse bridgeResponse2 = await _client.SendAsync("battlegroundsStateLite", new
					{
						maxCards = 96,
						mode = "Battlegrounds",
						activeBattlegroundsOnly = true
					}, 5000, cancellationToken);
					if (!bridgeResponse2.Ok)
					{
						continue;
					}
					if (bridgeResponse2.Data.TryGetProperty("isBattlegroundsCombatPhase", out var value3) && value3.ValueKind == JsonValueKind.True)
					{
						LogMessage("ReorderBoard 原生提交后已切入战斗；按服务器接受的目标站位确认本次站位");
						return true;
					}
					if (!bridgeResponse2.Data.TryGetProperty("objects", out var value4) || value4.ValueKind != JsonValueKind.Array)
					{
						continue;
					}
					Dictionary<int, int> dictionary = new Dictionary<int, int>();
					foreach (JsonElement item in value4.EnumerateArray())
					{
						if ((ReadString(item, "name") + " " + ReadString(item, "path")).Contains(" zone=PLAY ", StringComparison.OrdinalIgnoreCase) && item.TryGetProperty("entity", out var value5) && value5.ValueKind == JsonValueKind.Object)
						{
							int num = ReadInt(value5, "id");
							if (expectedSet.Contains(num))
							{
								dictionary[num] = ReadInt(value5, "zonePosition");
							}
						}
					}
					if (dictionary.Count == expectedEntityIds.Length && dictionary.TryGetValue(sourceEntityId, out var value6) && value6 == action.BoardPosition.Value)
					{
						return true;
					}
				}
				if (requireExactMax10Order)
				{
					LogMessage($"ReorderBoard 完整顺序未确认：期望 [{string.Join(',', expectedOrderAfterStep)}]，实读 [{string.Join(',', lastObservedOrder)}]");
				}
				return false;
			}
		}
		return false;
	}

	internal static bool HasTavernUpgradeProgress(JsonElement state, int? goldBefore, int? tavernTierBefore)
	{
		if (tavernTierBefore.HasValue)
		{
			if (state.TryGetProperty("battlegroundsTavernTier", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var value2))
			{
				return value2 > tavernTierBefore.Value;
			}
			return false;
		}
		if (!goldBefore.HasValue || !state.TryGetProperty("mana", out var value3) || value3.ValueKind != JsonValueKind.Object)
		{
			return false;
		}
		return ReadInt(value3, "ready") < goldBefore.Value;
	}

	private async Task<bool> TryChooseTrinketAsync(BotAction action, CancellationToken cancellationToken)
	{
		if (await TryNetworkResponseAsync(action, preferCardSelector: true, cancellationToken))
		{
			await Task.Delay(650, cancellationToken);
			bool flag = await TryClickTrinketConfirmAsync(cancellationToken);
			if (flag)
			{
				flag = await WaitForTrinketChoicePageClosedAsync(cancellationToken);
			}
			if (flag)
			{
				LogMessage("饰品选项已通过内部响应并确认");
				return true;
			}
			LogMessage("饰品已选中，但确认按钮尚未完成响应，等待下一轮重试");
			return false;
		}
		if (await ClickSemanticObjectAsync(action, cancellationToken))
		{
			await Task.Delay(650, cancellationToken);
			bool flag = await TryClickTrinketConfirmAsync(cancellationToken);
			if (flag)
			{
				flag = await WaitForTrinketChoicePageClosedAsync(cancellationToken);
			}
			if (flag)
			{
				LogMessage("饰品选项已点选并确认");
				return true;
			}
		}
		LogMessage("饰品选项未完成点选，等待下一轮重试");
		return false;
	}

	private async Task<StandardChoiceProgress> WaitForStandardChoiceProgressAsync(BotAction action, CancellationToken cancellationToken)
	{
		string sourceEntityId = action.SourceEntityId;
		for (int attempt = 0; attempt < 12; attempt++)
		{
			BridgeResponse response = await ReadBattlegroundsStateLiteAsync(cancellationToken);
			if (!HasActiveChoiceCards(response, "hasStandardChoicePrompt"))
			{
				return StandardChoiceProgress.Closed;
			}
			if (!string.IsNullOrWhiteSpace(sourceEntityId))
			{
				string[] array = ReadChoiceCardEntityIds(response).ToArray();
				if (array.Length != 0 && !array.Contains(sourceEntityId, StringComparer.OrdinalIgnoreCase))
				{
					return StandardChoiceProgress.AdvancedToNextChoice;
				}
			}
			await Task.Delay(350, cancellationToken);
		}
		return StandardChoiceProgress.Pending;
	}

	private async Task<bool> HasPendingStandardChoiceCardsAsync(CancellationToken cancellationToken)
	{
		try
		{
			return HasActiveChoiceCards(await ReadBattlegroundsStateLiteAsync(cancellationToken), "hasStandardChoicePrompt");
		}
		catch
		{
			return false;
		}
	}

	private async Task<bool> HasPendingAnyChoiceCardsAsync(CancellationToken cancellationToken)
	{
		try
		{
			return HasActiveChoiceCards(await ReadBattlegroundsStateLiteAsync(cancellationToken), "hasChoicePrompt");
		}
		catch
		{
			return false;
		}
	}

	private async Task<bool> WaitForPendingChoiceCardsAsync(CancellationToken cancellationToken, int attempts = 6)
	{
		for (int attempt = 0; attempt < attempts; attempt++)
		{
			if (await HasPendingAnyChoiceCardsAsync(cancellationToken))
			{
				return true;
			}
			await Task.Delay(250, cancellationToken);
		}
		return false;
	}

	private async Task<bool> WaitForMax10MultiStepChoiceTransitionAsync(bool waitForDelayedChoice, CancellationToken cancellationToken)
	{
		Stopwatch stopwatch = Stopwatch.StartNew();
		bool sawUnavailableOptions = false;
		int consecutiveAvailableOptions = 0;
		for (int attempt = 0; attempt < 16; attempt++)
		{
			BridgeResponse bridgeResponse = await ReadBattlegroundsStateLiteAsync(cancellationToken);
			if (HasActiveChoiceCards(bridgeResponse, "hasChoicePrompt"))
			{
				return true;
			}
			if (!bridgeResponse.Ok || !ReadBool(bridgeResponse.Data, "optionsPacketAvailable"))
			{
				sawUnavailableOptions = true;
				consecutiveAvailableOptions = 0;
			}
			else
			{
				consecutiveAvailableOptions++;
				if (!waitForDelayedChoice && !sawUnavailableOptions)
				{
					return false;
				}
				int num = (sawUnavailableOptions ? 2 : 4);
				if (consecutiveAvailableOptions >= num && (sawUnavailableOptions || stopwatch.ElapsedMilliseconds >= 500))
				{
					return false;
				}
			}
			await Task.Delay(GetAdaptiveConfirmationDelayMs(attempt), cancellationToken);
		}
		return false;
	}

	private static bool HasPotentialChoiceEffect(BotAction action)
	{
		BotActionType type = action.Type;
		if ((type != BotActionType.PlayCard && type != BotActionType.CastSpell) || !action.Parameters.TryGetValue("unity.cardText", out string value) || string.IsNullOrWhiteSpace(value))
		{
			return false;
		}
		if (!value.Contains("发现", StringComparison.OrdinalIgnoreCase) && !value.Contains("抉择", StringComparison.OrdinalIgnoreCase) && !value.Contains("选择一个", StringComparison.OrdinalIgnoreCase) && !value.Contains("选择一项", StringComparison.OrdinalIgnoreCase) && !value.Contains("Discover", StringComparison.OrdinalIgnoreCase))
		{
			return value.Contains("Choose One", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private static bool ShouldWaitForPendingChoiceAfterAction(BotAction action)
	{
		if (action.Type != BotActionType.BuyDarkGift)
		{
			return HasPotentialChoiceEffect(action);
		}
		return true;
	}

	private static bool HasRemainingMax10Steps(BotAction action)
	{
		if (IsMax10Action(action))
		{
			int? num = TryReadActionInt(action, "max1.actionIndex");
			if (num.HasValue)
			{
				int valueOrDefault = num.GetValueOrDefault();
				num = TryReadActionInt(action, "max1.actionCount");
				if (num.HasValue)
				{
					int valueOrDefault2 = num.GetValueOrDefault();
					return valueOrDefault + 1 < valueOrDefault2;
				}
			}
		}
		return false;
	}

	private static bool ShouldWaitForDelayedMax10ChoiceTransition(BotAction action)
	{
		if (!HasRemainingMax10Steps(action))
		{
			return false;
		}
		BotActionType type = action.Type;
		if ((type != BotActionType.ChooseDiscover && type != BotActionType.UseHeroPower) || 1 == 0)
		{
			return HasPotentialChoiceEffect(action);
		}
		return true;
	}

	private async Task<BridgeResponse> ReadBattlegroundsStateLiteAsync(CancellationToken cancellationToken)
	{
		return await _client.SendAsync("battlegroundsStateLite", new
		{
			maxCards = 24,
			mode = "Battlegrounds",
			activeBattlegroundsOnly = true
		}, 5000, cancellationToken);
	}

	private async Task<bool> TryChooseHeroAsync(BotAction action, CancellationToken cancellationToken)
	{
		HeroChoiceTarget target = await WaitForStableHeroChoiceAsync(action, cancellationToken);
		if ((object)target == null)
		{
			LogMessage("四个英雄尚未完整稳定出现，等待下一轮重试");
			return false;
		}
		for (int selectionAttempt = 1; selectionAttempt <= 3; selectionAttempt++)
		{
			BridgeResponse response = await _client.SendAsync("selectMulliganHero", new
			{
				selector = target.Selector
			}, 10000, cancellationToken);
			bool networkAccepted = response.Ok && ReadBool(response.Data, "networkAccepted");
			bool flag = await WaitForHeroConfirmEnabledAsync((!response.Ok) ? 1 : 5, cancellationToken);
			if (!flag)
			{
				if (!response.Ok)
				{
					LogMessage($"第 {selectionAttempt} 次原生英雄头像选择失败，回退普通点击: {response.Error}");
				}
				else if (!networkAccepted)
				{
					LogMessage($"第 {selectionAttempt} 次英雄原生网络响应未被接受，回退普通点击");
				}
				if (!(await ClickBySelectorAsync(target.Selector, "选择可用英雄 entityId=" + target.EntityId, cancellationToken)))
				{
					await Task.Delay(350, cancellationToken);
					continue;
				}
				flag = await WaitForHeroConfirmEnabledAsync(20, cancellationToken);
			}
			if (flag)
			{
				await Task.Delay(350, cancellationToken);
				if (await TryClickHeroConfirmAsync(target.EntityId, cancellationToken))
				{
					LogMessage("英雄已点选并确认，英雄选择页面已关闭");
					return true;
				}
				LogMessage("英雄确认按钮未完成响应，等待下一轮重试");
				return false;
			}
			LogMessage($"第 {selectionAttempt} 次英雄点击后确认按钮仍未亮起");
			await Task.Delay(350, cancellationToken);
		}
		LogMessage("英雄已点击，但确认按钮尚未亮起，等待下一轮重试");
		return false;
	}

	private async Task<HeroChoiceTarget?> WaitForStableHeroChoiceAsync(BotAction action, CancellationToken cancellationToken)
	{
		if (!action.Parameters.TryGetValue("unity.entityId", out string targetEntityId) || string.IsNullOrWhiteSpace(targetEntityId))
		{
			return null;
		}
		string previousSignature = null;
		DateTimeOffset? stableSince = null;
		int stableReads = 0;
		for (int attempt = 0; attempt < 48; attempt++)
		{
			BridgeResponse bridgeResponse = await ReadHeroChoiceStateAsync(cancellationToken);
			if (!bridgeResponse.Ok || !ReadBool(bridgeResponse.Data, "readyForSelection") || !bridgeResponse.Data.TryGetProperty("heroes", out var value) || value.ValueKind != JsonValueKind.Array)
			{
				previousSignature = null;
				stableSince = null;
				stableReads = 0;
				await Task.Delay(250, cancellationToken);
				continue;
			}
			JsonElement[] array = value.EnumerateArray().ToArray();
			if (array.Length < 4)
			{
				previousSignature = null;
				stableSince = null;
				stableReads = 0;
				await Task.Delay(250, cancellationToken);
				continue;
			}
			JsonElement item = array.FirstOrDefault((JsonElement item2) => string.Equals(ReadScalarString(item2, "entityId"), targetEntityId, StringComparison.Ordinal));
			if (item.ValueKind != JsonValueKind.Object || ReadInt(item, "instanceId") == 0 || !ReadBool(item, "activeInHierarchy"))
			{
				return null;
			}
			if (ReadBool(item, "locked"))
			{
				LogMessage("拒绝点击锁定英雄 entityId=" + targetEntityId);
				return null;
			}
			string text = ReadString(bridgeResponse.Data, "signature");
			if (string.IsNullOrWhiteSpace(text))
			{
				previousSignature = null;
				stableSince = null;
				stableReads = 0;
				await Task.Delay(250, cancellationToken);
				continue;
			}
			if (string.Equals(previousSignature, text, StringComparison.Ordinal))
			{
				stableReads++;
			}
			else
			{
				stableReads = 1;
				stableSince = DateTimeOffset.UtcNow;
			}
			previousSignature = text;
			if (stableReads >= 4 && stableSince.HasValue && DateTimeOffset.UtcNow - stableSince.Value >= TimeSpan.FromMilliseconds(900.0))
			{
				LogMessage("英雄入场动画和交互状态已持续稳定，准备选择 entityId=" + targetEntityId);
				return new HeroChoiceTarget(targetEntityId, new
				{
					instanceId = ReadInt(item, "instanceId")
				});
			}
			await Task.Delay(250, cancellationToken);
		}
		return null;
	}

	private async Task<bool> WaitForHeroSelectionAppliedAsync(string targetEntityId, CancellationToken cancellationToken)
	{
		for (int attempt = 0; attempt < 12; attempt++)
		{
			if (await IsMulliganManagerTargetSelectedAsync(targetEntityId, cancellationToken))
			{
				LogMessage("客户端已确认目标英雄处于选中状态 entityId=" + targetEntityId);
				return true;
			}
			string text = (from item in EnumerateBridgeObjects(await FindObjectsAsync(new
				{
					component = "Card"
				}, 1600, cancellationToken))
				select ReadString(item, "name")).FirstOrDefault((string name) => name.Contains("[id=" + targetEntityId + " ", StringComparison.Ordinal));
			if (text != null && text.Contains(" zone=PLAY ", StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
			await Task.Delay(350, cancellationToken);
		}
		return false;
	}

	private async Task<bool> WaitForHeroConfirmEnabledAsync(int maxAttempts, CancellationToken cancellationToken)
	{
		for (int attempt = 0; attempt < maxAttempts; attempt++)
		{
			BridgeResponse bridgeResponse = await ReadHeroChoiceStateAsync(cancellationToken);
			if (bridgeResponse.Ok && ReadBool(bridgeResponse.Data, "confirmEnabled"))
			{
				LogMessage("英雄确认按钮已亮起");
				return true;
			}
			await Task.Delay(250, cancellationToken);
		}
		return false;
	}

	private async Task<bool> IsMulliganManagerTargetSelectedAsync(string targetEntityId, CancellationToken cancellationToken)
	{
		BridgeResponse bridgeResponse = await _client.SendAsync("inspect", new
		{
			selector = new
			{
				name = "MulliganManager(Clone)"
			},
			includeAllMethods = false,
			includeValues = true
		}, 10000, cancellationToken);
		if (!bridgeResponse.Ok || !bridgeResponse.Data.TryGetProperty("components", out var value) || value.ValueKind != JsonValueKind.Array)
		{
			return false;
		}
		foreach (JsonElement item in value.EnumerateArray())
		{
			if (string.Equals(ReadString(item, "type"), "MulliganManager", StringComparison.Ordinal))
			{
				if (!item.TryGetProperty("values", out var value2) || value2.ValueKind != JsonValueKind.Object || !value2.TryGetProperty("m_chosenHero", out var value3) || value3.ValueKind != JsonValueKind.Object)
				{
					return false;
				}
				return ReadString(value3, "name").Contains("[id=" + targetEntityId + " ", StringComparison.Ordinal);
			}
		}
		return false;
	}

	private async Task<bool> TryClickHeroConfirmAsync(string targetEntityId, CancellationToken cancellationToken)
	{
		var selector = new
		{
			path = "/Gameplay/MulliganManager(Clone)/ConfirmButton/BlueButtonContainer"
		};
		int.TryParse(targetEntityId, out var entityId);
		BridgeResponse nativeConfirm = await _client.SendAsync("confirmMulliganHero", new { entityId }, 10000, cancellationToken);
		if (nativeConfirm.Ok)
		{
			bool flag = ReadBool(nativeConfirm.Data, "choicesSubmitted");
			bool flag2 = ReadBool(nativeConfirm.Data, "localCleanupCompleted");
			LogMessage($"原生英雄确认已返回：entityId={entityId}，choicesSubmitted={flag}，localCleanupCompleted={flag2}");
			if (flag & flag2)
			{
				return true;
			}
		}
		bool flag3 = nativeConfirm.Ok;
		if (flag3)
		{
			flag3 = await WaitForHeroChoicePageClosedAsync(cancellationToken);
		}
		if (flag3)
		{
			LogMessage("已通过 MulliganManager 原生入口确认英雄");
			return true;
		}
		if (!nativeConfirm.Ok)
		{
			LogMessage("原生英雄确认失败，回退按钮点击: " + nativeConfirm.Error);
		}
		flag3 = await TryPressReleaseAsync(selector, "PegUIElement", cancellationToken);
		if (flag3)
		{
			flag3 = await WaitForHeroChoicePageClosedAsync(cancellationToken);
		}
		if (flag3)
		{
			return true;
		}
		flag3 = await TryInvokeZeroArgumentMethodAsync(selector, "PegUIElement", "TriggerTap", cancellationToken);
		if (flag3)
		{
			flag3 = await WaitForHeroChoicePageClosedAsync(cancellationToken);
		}
		if (flag3)
		{
			return true;
		}
		flag3 = (await _client.SendAsync("clickObject", new { selector }, 10000, cancellationToken)).Ok;
		if (flag3)
		{
			flag3 = await WaitForHeroChoicePageClosedAsync(cancellationToken);
		}
		return flag3;
	}

	private async Task<bool> WaitForHeroChoicePageClosedAsync(CancellationToken cancellationToken)
	{
		for (int attempt = 0; attempt < 24; attempt++)
		{
			BridgeResponse bridgeResponse = await ReadHeroChoiceStateAsync(cancellationToken);
			if (bridgeResponse.Ok && !ReadBool(bridgeResponse.Data, "pageOpen"))
			{
				return true;
			}
			await Task.Delay(350, cancellationToken);
		}
		return false;
	}

	private async Task<BridgeResponse> ReadHeroChoiceStateAsync(CancellationToken cancellationToken)
	{
		return await _client.SendAsync("heroChoiceState", new { }, 5000, cancellationToken);
	}

	private async Task<bool> TryInvokeZeroArgumentMethodAsync(object selector, string componentContains, string method, CancellationToken cancellationToken)
	{
		return (await _client.SendAsync("invokeMethod", new { selector, componentContains, method }, 10000, cancellationToken)).Ok;
	}

	private async Task<BridgeResponse> FindObjectsAsync(object selector, int maxObjects, CancellationToken cancellationToken)
	{
		return await _client.SendAsync("find", new
		{
			selector = selector,
			maxObjects = maxObjects,
			includeComponents = false
		}, 10000, cancellationToken);
	}

	private static IEnumerable<JsonElement> EnumerateBridgeObjects(BridgeResponse response)
	{
		if (!response.Ok || !response.Data.TryGetProperty("objects", out var value) || value.ValueKind != JsonValueKind.Array)
		{
			yield break;
		}
		foreach (JsonElement item in value.EnumerateArray())
		{
			yield return item;
		}
	}

	private static string ReadString(JsonElement item, string propertyName)
	{
		if (!item.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.String)
		{
			return "";
		}
		return value.GetString() ?? "";
	}

	private static string ReadScalarString(JsonElement item, string propertyName)
	{
		if (!item.TryGetProperty(propertyName, out var value))
		{
			return "";
		}
		return value.ValueKind switch
		{
			JsonValueKind.String => value.GetString() ?? "", 
			JsonValueKind.Number => value.ToString(), 
			JsonValueKind.True => "true", 
			JsonValueKind.False => "false", 
			_ => "", 
		};
	}

	private static int ReadInt(JsonElement item, string propertyName)
	{
		if (!item.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.Number)
		{
			return 0;
		}
		return value.GetInt32();
	}

	private static bool ReadBool(JsonElement item, string propertyName)
	{
		if (item.TryGetProperty(propertyName, out var value))
		{
			return value.ValueKind == JsonValueKind.True;
		}
		return false;
	}

	private static bool? TryReadOptionalBool(JsonElement item, string propertyName)
	{
		if (!item.TryGetProperty(propertyName, out var value))
		{
			return null;
		}
		return value.ValueKind switch
		{
			JsonValueKind.True => (bool?)true, 
			JsonValueKind.False => false, 
			_ => null, 
		};
	}

	private static bool HasActiveChoiceCards(BridgeResponse response, string promptProperty)
	{
		if (response.Ok && response.Data.TryGetProperty(promptProperty, out var value) && value.ValueKind == JsonValueKind.True && response.Data.TryGetProperty("choiceCardCount", out var value2) && value2.ValueKind == JsonValueKind.Number)
		{
			return value2.GetInt32() > 0;
		}
		return false;
	}

	private static IEnumerable<string> ReadChoiceCardEntityIds(BridgeResponse response)
	{
		if (!response.Ok || !response.Data.TryGetProperty("choiceCards", out var value) || value.ValueKind != JsonValueKind.Array)
		{
			yield break;
		}
		foreach (JsonElement item in value.EnumerateArray())
		{
			if (item.TryGetProperty("entity", out var value2) && value2.ValueKind == JsonValueKind.Object && value2.TryGetProperty("id", out var value3) && value3.ValueKind == JsonValueKind.Number)
			{
				yield return value3.GetInt32().ToString();
			}
		}
	}

	private static int? TryReadActionInt(BotAction action, string key)
	{
		if (!action.Parameters.TryGetValue(key, out string value) || !int.TryParse(value, out var result))
		{
			return null;
		}
		return result;
	}

	private static bool IsHeroChoiceObjectName(string name)
	{
		if (name.Contains(" cardId=", StringComparison.Ordinal) && name.Contains("HERO", StringComparison.OrdinalIgnoreCase))
		{
			if (!name.Contains(" zone=HAND ", StringComparison.OrdinalIgnoreCase))
			{
				return name.Contains(" zone=CHOICE ", StringComparison.OrdinalIgnoreCase);
			}
			return true;
		}
		return false;
	}

	private async Task<bool> TryClickTrinketConfirmAsync(CancellationToken cancellationToken)
	{
		try
		{
			BridgeResponse bridgeResponse = await _client.SendAsync("confirmTrinketChoice", null, 5000, cancellationToken);
			if (bridgeResponse.Ok)
			{
				LogMessage("已通过 ChoiceCardMgr 内部回调确认饰品选择");
				return true;
			}
			LogMessage("饰品内部确认暂不可用，回退兼容点击: " + bridgeResponse.Error);
		}
		catch (Exception ex) when (!(ex is OperationCanceledException))
		{
			LogMessage("饰品内部确认请求失败，回退兼容点击: " + ex.Message);
		}
		try
		{
			BridgeResponse bridgeResponse2 = await _client.SendAsync("battlegroundsStateLite", new
			{
				maxCards = 24,
				mode = "Battlegrounds",
				activeBattlegroundsOnly = true
			}, 5000, cancellationToken);
			if (bridgeResponse2.Ok && bridgeResponse2.Data.TryGetProperty("trinketConfirmButton", out var value) && value.ValueKind == JsonValueKind.Object)
			{
				int num = ReadInt(value, "instanceId");
				bool flag = num != 0;
				if (flag)
				{
					flag = await ClickBySelectorAsync(new
					{
						instanceId = num
					}, "确认饰品选择", cancellationToken, ControlClickComponents);
				}
				if (flag)
				{
					return true;
				}
			}
		}
		catch
		{
		}
		return await ClickBySelectorAsync(new
		{
			name = "BGTrinketConfirmChoiceButton"
		}, "确认饰品选择（兼容路径）", cancellationToken, ControlClickComponents);
	}

	private async Task<bool> WaitForTrinketChoicePageClosedAsync(CancellationToken cancellationToken)
	{
		for (int attempt = 0; attempt < 12; attempt++)
		{
			if (!(await HasPendingTrinketChoiceCardsAsync(cancellationToken)))
			{
				return true;
			}
			await Task.Delay(350, cancellationToken);
		}
		return false;
	}

	private async Task<bool> HasPendingTrinketChoiceCardsAsync(CancellationToken cancellationToken)
	{
		try
		{
			return HasActiveChoiceCards(await _client.SendAsync("battlegroundsStateLite", new
			{
				maxCards = 24,
				mode = "Battlegrounds",
				activeBattlegroundsOnly = true
			}, 5000, cancellationToken), "hasTrinketChoicePrompt");
		}
		catch
		{
			return false;
		}
	}

	private async Task<bool> TryCastSpellWithTargetAsync(BotAction action, CancellationToken cancellationToken)
	{
		object obj = BuildNetworkResponseSelector(action, preferCardSelector: true);
		object targetSelector = BuildTargetSelector(action);
		if (obj == null || targetSelector == null)
		{
			return false;
		}
		BridgeResponse bridgeResponse = await SendNetworkResponseAsync(obj, checkValidInput: true, cancellationToken);
		if (!IsAccepted(bridgeResponse))
		{
			if (bridgeResponse.Ok)
			{
				return false;
			}
			LogMessage("手牌法术源选择失败，回退普通施放: " + bridgeResponse.Error);
			return false;
		}
		await Task.Delay(250, cancellationToken);
		if (IsAccepted(await SendNetworkResponseAsync(targetSelector, checkValidInput: true, cancellationToken)))
		{
			LogMessage($"{action.Type} 已通过源卡牌 + 目标卡牌内部响应执行");
			return true;
		}
		if (IsAccepted(await SendNetworkResponseAsync(targetSelector, checkValidInput: false, cancellationToken)))
		{
			LogMessage($"{action.Type} 已通过源卡牌 + 目标卡牌内部响应执行（宽松校验）");
			return true;
		}
		await ClickTargetSelectorAsync(action, cancellationToken);
		LogMessage($"{action.Type} 已选择源卡牌，目标内部响应未接受，已尝试语义目标点击");
		return true;
	}

	private async Task<BridgeResponse> SendNetworkResponseAsync(object selector, bool checkValidInput, CancellationToken cancellationToken)
	{
		return await _client.SendAsync("networkResponse", new
		{
			selector = selector,
			checkValidInput = checkValidInput,
			wantDeckOption = false
		}, 10000, cancellationToken);
	}

	private static bool IsAccepted(BridgeResponse response)
	{
		if (response.Ok && response.Data.TryGetProperty("accepted", out var value))
		{
			return value.ValueKind == JsonValueKind.True;
		}
		return false;
	}

	private static object? BuildNetworkResponseSelector(BotAction action, bool preferCardSelector)
	{
		if (preferCardSelector && action.Parameters.TryGetValue("unity.cardInstanceId", out string value) && int.TryParse(value, out var result))
		{
			return new
			{
				instanceId = result
			};
		}
		if (preferCardSelector && action.Parameters.TryGetValue("unity.cardPath", out string value2) && !string.IsNullOrWhiteSpace(value2))
		{
			return new
			{
				path = value2
			};
		}
		if (action.Parameters.TryGetValue("unity.instanceId", out string value3) && int.TryParse(value3, out var result2))
		{
			return new
			{
				instanceId = result2
			};
		}
		if (action.Parameters.TryGetValue("unity.path", out string value4) && !string.IsNullOrWhiteSpace(value4))
		{
			return new
			{
				path = value4
			};
		}
		return null;
	}

	private static object? BuildCardSelector(BotAction action)
	{
		if (action.Parameters.TryGetValue("unity.cardInstanceId", out string value) && int.TryParse(value, out var result))
		{
			return new
			{
				instanceId = result
			};
		}
		if (action.Parameters.TryGetValue("unity.cardPath", out string value2) && !string.IsNullOrWhiteSpace(value2))
		{
			return new
			{
				path = value2
			};
		}
		return null;
	}

	private static object? BuildBuyTargetSelector(BotAction action)
	{
		if (action.Parameters.TryGetValue("unity.buyHoverTargetPath", out string value) && !string.IsNullOrWhiteSpace(value))
		{
			return new
			{
				path = value
			};
		}
		if (action.Parameters.TryGetValue("unity.buyPath", out string value2) && !string.IsNullOrWhiteSpace(value2))
		{
			return new
			{
				path = BuildHoverTargetPath(value2)
			};
		}
		if (action.Parameters.TryGetValue("unity.buyInstanceId", out string value3) && int.TryParse(value3, out var result))
		{
			return new
			{
				instanceId = result
			};
		}
		return null;
	}

	private static object? BuildSellTargetSelector(BotAction action)
	{
		if (action.Parameters.TryGetValue("unity.sellInstanceId", out string value) && int.TryParse(value, out var result))
		{
			return new
			{
				instanceId = result
			};
		}
		if (action.Parameters.TryGetValue("unity.sellHoverTargetPath", out string value2) && !string.IsNullOrWhiteSpace(value2))
		{
			return new
			{
				path = value2
			};
		}
		if (action.Parameters.TryGetValue("unity.sellPath", out string value3) && !string.IsNullOrWhiteSpace(value3))
		{
			return new
			{
				path = BuildHoverTargetPath(value3)
			};
		}
		return null;
	}

	private static string BuildHoverTargetPath(string rootPath)
	{
		if (!rootPath.EndsWith("/Card_Play_MoveMinionHoverTarget(Clone)", StringComparison.OrdinalIgnoreCase))
		{
			return rootPath + "/Card_Play_MoveMinionHoverTarget(Clone)";
		}
		return rootPath;
	}

	private static object? BuildTargetSelector(BotAction action)
	{
		if (action.Parameters.TryGetValue("unity.targetCardInstanceId", out string value) && int.TryParse(value, out var result))
		{
			return new
			{
				instanceId = result
			};
		}
		if (action.Parameters.TryGetValue("unity.targetInstanceId", out string value2) && int.TryParse(value2, out var result2))
		{
			return new
			{
				instanceId = result2
			};
		}
		if (action.Parameters.TryGetValue("unity.targetCardPath", out string value3) && !string.IsNullOrWhiteSpace(value3))
		{
			return new
			{
				path = value3
			};
		}
		if (action.Parameters.TryGetValue("unity.targetPath", out string value4) && !string.IsNullOrWhiteSpace(value4))
		{
			return new
			{
				path = value4
			};
		}
		return null;
	}

	private static IEnumerable<object> BuildPlayTargetSelectors(BotAction action)
	{
		if (action.Parameters.TryGetValue("unity.playTargetInstanceId", out string value) && int.TryParse(value, out var result))
		{
			yield return new
			{
				instanceId = result
			};
		}
		if (action.Parameters.TryGetValue("unity.playTargetPath", out string value2) && !string.IsNullOrWhiteSpace(value2))
		{
			yield return new
			{
				path = value2
			};
		}
		yield return new
		{
			nameContains = "PlayTarget"
		};
		yield return new
		{
			nameContains = "DropTarget"
		};
		yield return new
		{
			nameContains = "HoverTarget"
		};
		yield return new
		{
			nameContains = "Board"
		};
		yield return new
		{
			nameContains = "Battlefield"
		};
		yield return new
		{
			component = "MoveMinionHoverTarget"
		};
	}

	private async Task<bool> ClickSemanticObjectAsync(BotAction action, CancellationToken cancellationToken)
	{
		if ((action.Type == BotActionType.BuyMinion || action.Type == BotActionType.CastSpell) && action.Parameters.TryGetValue("unity.buyInstanceId", out string value) && int.TryParse(value, out var result))
		{
			return await ClickBySelectorAsync(new
			{
				instanceId = result
			}, $"{action.Type} buyInstanceId={result}", cancellationToken, CardClickComponents);
		}
		if ((action.Type == BotActionType.BuyMinion || action.Type == BotActionType.CastSpell) && action.Parameters.TryGetValue("unity.buyPath", out string value2) && !string.IsNullOrWhiteSpace(value2))
		{
			return await ClickBySelectorAsync(new
			{
				path = value2
			}, $"{action.Type} buyPath={value2}", cancellationToken, CardClickComponents);
		}
		if (action.Parameters.TryGetValue("unity.instanceId", out string value3) && int.TryParse(value3, out var result2))
		{
			return await ClickBySelectorAsync(new
			{
				instanceId = result2
			}, $"{action.Type} instanceId={result2}", cancellationToken, GetSemanticClickComponents(action.Type));
		}
		if (action.Parameters.TryGetValue("unity.path", out string value4) && !string.IsNullOrWhiteSpace(value4))
		{
			return await ClickBySelectorAsync(new
			{
				path = value4
			}, $"{action.Type} path={value4}", cancellationToken, GetSemanticClickComponents(action.Type));
		}
		if (action.Parameters.TryGetValue("unity.name", out string value5) && !string.IsNullOrWhiteSpace(value5))
		{
			return await ClickBySelectorAsync(new
			{
				name = value5
			}, $"{action.Type} name={value5}", cancellationToken, GetSemanticClickComponents(action.Type));
		}
		string text = action.SourceEntityId ?? action.TargetEntityId;
		if (!string.IsNullOrWhiteSpace(text))
		{
			return await ClickBySelectorAsync(new
			{
				nameContains = text
			}, $"{action.Type} nameContains={text}", cancellationToken, GetSemanticClickComponents(action.Type));
		}
		LogMessage($"{action.Type} 缺少 unity.* selector，未执行。");
		return false;
	}

	private async Task ClickTargetSelectorAsync(BotAction action, CancellationToken cancellationToken)
	{
		string value2;
		int result2;
		string value3;
		string value4;
		if (action.Parameters.TryGetValue("unity.targetCardInstanceId", out string value) && int.TryParse(value, out var result))
		{
			await ClickBySelectorAsync(new
			{
				instanceId = result
			}, $"{action.Type} targetCardInstanceId={result}", cancellationToken, CardClickComponents);
		}
		else if (action.Parameters.TryGetValue("unity.targetInstanceId", out value2) && int.TryParse(value2, out result2))
		{
			await ClickBySelectorAsync(new
			{
				instanceId = result2
			}, $"{action.Type} targetInstanceId={result2}", cancellationToken, CardClickComponents);
		}
		else if (action.Parameters.TryGetValue("unity.targetCardPath", out value3) && !string.IsNullOrWhiteSpace(value3))
		{
			await ClickBySelectorAsync(new
			{
				path = value3
			}, $"{action.Type} targetCardPath={value3}", cancellationToken, CardClickComponents);
		}
		else if (action.Parameters.TryGetValue("unity.targetPath", out value4) && !string.IsNullOrWhiteSpace(value4))
		{
			await ClickBySelectorAsync(new
			{
				path = value4
			}, $"{action.Type} targetPath={value4}", cancellationToken, CardClickComponents);
		}
	}

	private async Task<bool> ClickBySelectorAsync(object selector, string label, CancellationToken cancellationToken, IReadOnlyList<string>? componentHints = null)
	{
		LogMessage(label);
		IReadOnlyList<string>? readOnlyList;
		if (componentHints == null || componentHints.Count <= 0)
		{
			IReadOnlyList<string> defaultClickComponents = DefaultClickComponents;
			readOnlyList = defaultClickComponents;
		}
		else
		{
			readOnlyList = componentHints;
		}
		foreach (string item in readOnlyList)
		{
			if (await TryPressReleaseAsync(selector, item, cancellationToken))
			{
				return true;
			}
		}
		BridgeResponse bridgeResponse = await _client.SendAsync("clickObject", new { selector }, 10000, cancellationToken);
		if (!bridgeResponse.Ok)
		{
			LogMessage("执行失败: " + bridgeResponse.Error);
		}
		return bridgeResponse.Ok;
	}

	private async Task<bool> TryPressReleaseAsync(object selector, string componentContains, CancellationToken cancellationToken)
	{
		if (!(await _client.SendAsync("invokeMethod", new
		{
			selector = selector,
			componentContains = componentContains,
			method = "TriggerPress"
		}, 10000, cancellationToken)).Ok)
		{
			return false;
		}
		await Task.Delay(120, cancellationToken);
		BridgeResponse bridgeResponse = await _client.SendAsync("invokeMethod", new
		{
			selector = selector,
			componentContains = componentContains,
			method = "TriggerRelease"
		}, 10000, cancellationToken);
		if (!bridgeResponse.Ok)
		{
			LogMessage("按压成功但释放失败: " + bridgeResponse.Error);
		}
		return bridgeResponse.Ok;
	}

	private async Task<bool> ExistsAsync(object selector, CancellationToken cancellationToken)
	{
		BridgeResponse bridgeResponse = await _client.SendAsync("find", new
		{
			selector = selector,
			maxObjects = 1,
			includeComponents = false
		}, 5000, cancellationToken);
		JsonElement value;
		return bridgeResponse.Ok && bridgeResponse.Data.TryGetProperty("count", out value) && value.GetInt32() > 0;
	}

	private void LogMessage(string message)
	{
		Log?.Invoke($"[{DateTime.Now:HH:mm:ss}] [UnityBridge] {message}");
	}

	private static bool HasUnitySelector(BotAction action)
	{
		if (!action.Parameters.ContainsKey("unity.instanceId") && !action.Parameters.ContainsKey("unity.path"))
		{
			return action.Parameters.ContainsKey("unity.name");
		}
		return true;
	}

	private static bool IsHandAction(BotAction action)
	{
		if (action.Parameters.TryGetValue("unity.zone", out string value))
		{
			return value.Equals("HAND", StringComparison.OrdinalIgnoreCase);
		}
		return false;
	}

	private static bool IsShopPurchaseAction(BotAction action)
	{
		if (action.Parameters.ContainsKey("unity.buyEntityId"))
		{
			return !IsHandAction(action);
		}
		return false;
	}

	private static bool IsMax10Action(BotAction action)
	{
		if (action.Parameters.TryGetValue("max1.actionName", out string value))
		{
			return !string.IsNullOrWhiteSpace(value);
		}
		return false;
	}

	private static bool IsMax10ActionNamed(BotAction action, string expectedActionName)
	{
		if (action.Parameters.TryGetValue("max1.actionName", out string value))
		{
			return string.Equals(value, expectedActionName, StringComparison.OrdinalIgnoreCase);
		}
		return false;
	}

	private static bool IsBuiltInNativeBattlegroundsAction(BotAction action)
	{
		if (action.Parameters.TryGetValue("hsauto.nativeBattlegroundsAction", out string value))
		{
			return !string.IsNullOrWhiteSpace(value);
		}
		return false;
	}

	private static bool IsNativeBattlegroundsActionNamed(BotAction action, string expectedActionName)
	{
		if (!IsMax10ActionNamed(action, expectedActionName))
		{
			if (action.Parameters.TryGetValue("hsauto.nativeBattlegroundsAction", out string value))
			{
				return string.Equals(value, expectedActionName, StringComparison.OrdinalIgnoreCase);
			}
			return false;
		}
		return true;
	}

	private static string GetNativeBattlegroundsActionName(BotAction action)
	{
		return action.Parameters.GetValueOrDefault("hsauto.nativeBattlegroundsAction") ?? action.Parameters.GetValueOrDefault("max1.actionName") ?? action.Type.ToString();
	}

	internal static bool HasAdvancedOptionsPacket(JsonElement state, BotAction action)
	{
		int? num = TryReadActionInt(action, "hsauto.plan.optionsPacketId");
		int num2 = ReadInt(state, "optionsPacketId");
		if (num.HasValue && num.GetValueOrDefault() > 0 && num2 > 0)
		{
			return num2 != num.Value;
		}
		return false;
	}

	internal static bool IsDirectAi2Action(BotAction action)
	{
		string value;
		bool result = default;
		return (action.Parameters.TryGetValue("hsauto.directAi2", out value) && bool.TryParse(value, out result)) & result;
	}

	private static int GetAdaptiveConfirmationDelayMs(int attempt)
	{
		if (attempt <= 3)
		{
			if (attempt <= 1)
			{
				return 75;
			}
			return 100;
		}
		if (attempt <= 7)
		{
			return 150;
		}
		return 250;
	}

	private static bool IsExecutableAction(BotAction action)
	{
		BotActionType type = action.Type;
		if (type != BotActionType.NoOp)
		{
			return type != BotActionType.Wait;
		}
		return false;
	}

	private static int ParseEntityId(string? value)
	{
		if (!int.TryParse(value, out var result))
		{
			return 0;
		}
		return result;
	}

	private static bool ShouldTryUncheckedNetworkResponse(BotActionType actionType)
	{
		if (actionType == BotActionType.PlayCard || (uint)(actionType - 7) <= 3u)
		{
			return true;
		}
		return false;
	}

	private static IReadOnlyList<string> GetSemanticClickComponents(BotActionType actionType)
	{
		if (((uint)(actionType - 3) > 3u && actionType != BotActionType.ChooseDiscover) || 1 == 0)
		{
			return ControlClickComponents;
		}
		return CardClickComponents;
	}

	private static string BuildRetrySuppressionKey(string operation, BotAction action)
	{
		return string.Join(":", operation, action.Type, action.SourceEntityId ?? "", action.TargetEntityId ?? "", action.OptionIndex?.ToString(CultureInfo.InvariantCulture) ?? "");
	}

	private bool IsRetrySuppressed(string key)
	{
		PruneRetrySuppressions();
		if (_suppressedRetries.TryGetValue(key, out var value))
		{
			return value > DateTimeOffset.Now;
		}
		return false;
	}

	private void RememberRetryFailure(string key, string? error)
	{
		if (!string.IsNullOrWhiteSpace(error) && (error.Contains("MoveMinionHoverTarget", StringComparison.OrdinalIgnoreCase) || error.Contains("component not found", StringComparison.OrdinalIgnoreCase)))
		{
			_suppressedRetries[key] = DateTimeOffset.Now.Add(RetrySuppressionWindow);
		}
	}

	private void SuppressRetry(string key)
	{
		_suppressedRetries[key] = DateTimeOffset.Now.Add(RetrySuppressionWindow);
	}

	private void PruneRetrySuppressions()
	{
		if (_suppressedRetries.Count != 0)
		{
			DateTimeOffset now = DateTimeOffset.Now;
			string[] array = (from item in _suppressedRetries
				where item.Value <= now
				select item.Key).ToArray();
			foreach (string key in array)
			{
				_suppressedRetries.Remove(key);
			}
		}
	}

	private static bool IsHeroChoiceAction(BotAction action)
	{
		if (action.Type == BotActionType.ChooseDiscover && action.Parameters.TryGetValue("unity.cardId", out string value))
		{
			return IsHeroCardId(value);
		}
		return false;
	}

	private static bool IsHeroCardId(string cardId)
	{
		if (cardId.Contains("_Buddy", StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}
		int num = cardId.IndexOf("_HERO_", StringComparison.OrdinalIgnoreCase);
		if (num >= 0)
		{
			string text = cardId;
			int num2 = num + "_HERO_".Length;
			string text2 = text.Substring(num2, text.Length - num2);
			int num3 = Math.Max(text2.LastIndexOf('p'), text2.LastIndexOf('P'));
			if (num3 >= 0)
			{
				text = text2;
				num2 = num3 + 1;
				string text3 = text.Substring(num2, text.Length - num2);
				if (text3.Length == 0 || text3.All(char.IsDigit) || text3[0] == '_')
				{
					return false;
				}
			}
		}
		if (!cardId.StartsWith("TB_BaconShop_HERO", StringComparison.OrdinalIgnoreCase) && !cardId.Contains("_HERO_", StringComparison.OrdinalIgnoreCase))
		{
			return cardId.StartsWith("HERO_", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private static bool IsTrinketChoiceAction(BotAction action)
	{
		if (action.Type == BotActionType.ChooseDiscover)
		{
			if (!action.Parameters.TryGetValue("unity.choiceKind", out string value) || !value.Equals("Trinket", StringComparison.OrdinalIgnoreCase))
			{
				if (action.Parameters.TryGetValue("unity.cardId", out string value2))
				{
					if (!value2.Contains("MagicItem", StringComparison.OrdinalIgnoreCase))
					{
						return value2.Contains("Trinket", StringComparison.OrdinalIgnoreCase);
					}
					return true;
				}
				return false;
			}
			return true;
		}
		return false;
	}
}
