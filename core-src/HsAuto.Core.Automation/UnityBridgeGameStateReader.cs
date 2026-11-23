using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Models;

namespace HsAuto.Core.Automation;

public sealed class UnityBridgeGameStateReader
{
	private sealed record UnityCard(string Name, string EntityId, int EntityNumber, string CardId, string UnityZone, int ZonePos, int PlayerId, string Path, int InstanceId, bool IsSpell, bool IsBaconSpell, bool IsMinion, bool? HasResponse, bool? IsValidOption, string? CardText, string? PlayError, string? PlayErrorParam, int Attack, int Health, bool Frozen, int TavernTier, int RealTimeCost);

	private sealed record UnityControls(UnityCard? Refresh, UnityCard? Freeze, UnityCard? Upgrade, UnityCard? DragSell, UnityCard? DarkGift);

	private sealed record BattlegroundsOptionTargetInfo(bool RequiresTarget, IReadOnlySet<string> ValidTargetEntityIds, string SourceCardId, string SourceZone, bool IsHeroPower, int SubOptionIndex, int SubOptionEntityId, string SubOptionCardId, int SubOptionPosition);

	private static readonly Regex CardObjectNamePattern = new Regex("^(?<name>.*)\\s\\[id=(?<id>\\d+) cardId=(?<cardId>[^ ]+) zone=(?<zone>[^ ]+) zonePos=(?<zonePos>\\d+) player=(?<player>\\d+)\\]$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

	private readonly UnityBridgeClient _client;

	private readonly bool _includeNeteasePredictorMetadata;

	private readonly bool _includeTopFourStatus;

	private readonly bool _includeDuos;

	private long _sequence;

	private int _lastLocalPlayerId;

	private int _lastShopPlayerId = -1;

	private bool _lastBattlegroundsHeroesReady;

	public event Action<string>? Log;

	public UnityBridgeGameStateReader(UnityBridgeClient? client = null, bool includeNeteasePredictorMetadata = false, bool includeTopFourStatus = false, bool includeDuos = false)
	{
		_client = client ?? new UnityBridgeClient();
		_includeNeteasePredictorMetadata = includeNeteasePredictorMetadata;
		_includeTopFourStatus = includeTopFourStatus;
		_includeDuos = includeDuos;
	}

	public async Task<UnityBridgeObservedState> ReadAsync(CancellationToken cancellationToken)
	{
		UnityBridgeObservedState unityBridgeObservedState = await TryReadLiteAsync(cancellationToken);
		if ((object)unityBridgeObservedState != null)
		{
			return unityBridgeObservedState;
		}
		return await ReadLegacyAsync(cancellationToken);
	}

	public async Task<UnityBridgeObservedState> ReadPulseAsync(CancellationToken cancellationToken)
	{
		BridgeResponse bridgeResponse = await _client.SendAsync("battlegroundsPulse", new { }, 5000, cancellationToken);
		if (!bridgeResponse.Ok)
		{
			throw new InvalidOperationException(bridgeResponse.Error ?? "UnityBridge Battlegrounds pulse read failed.");
		}
		JsonElement data = bridgeResponse.Data;
		bool flag = GetBool(data, "isBattlegroundsCombatPhase");
		bool flag2 = GetBool(data, "isBattlegroundsShopPhase");
		bool flag3 = GetBool(data, "hasBattlegroundsEndGameScreen");
		bool flag4 = GetBool(data, "hasHeroChoicePrompt");
		int num = GetInt(data, "choiceCardCount");
		bool flag5 = (GetBool(data, "hasChoicePrompt") | flag4) || num > 0;
		int num2 = Math.Clamp(ReadNestedInt(data, "mana", "ready", 0), 0, 99);
		int turn = ResolveTurn(data, num2);
		int num3 = ReadNestedInt(data, "turnOwner", "friendlyPlayerId", _lastLocalPlayerId);
		if (num3 > 0)
		{
			_lastLocalPlayerId = num3;
		}
		BattlegroundsPhase phase;
		if (flag3)
		{
			phase = BattlegroundsPhase.GameOver;
		}
		else if (flag)
		{
			phase = BattlegroundsPhase.Combat;
		}
		else
		{
			phase = (flag5 ? BattlegroundsPhase.Discover : (flag2 ? BattlegroundsPhase.Recruit : BattlegroundsPhase.Unknown));
		}
		Dictionary<string, string> tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
		{
			["source"] = "UnityBridgePulse",
			["localPlayerId"] = num3.ToString(CultureInfo.InvariantCulture),
			["shopPlayerId"] = _lastShopPlayerId.ToString(CultureInfo.InvariantCulture),
			["unity.pulseState"] = bool.TrueString,
			["unity.pulseRevision"] = GetString(data, "stateRevision") ?? "",
			["unity.pulseElapsedMs"] = GetInt(data, "elapsedMs").ToString(CultureInfo.InvariantCulture),
			["unity.isBattlegroundsCombatPhase"] = flag.ToString(),
			["unity.isBattlegroundsShopPhase"] = flag2.ToString(),
			["unity.hasBattlegroundsEndGameScreen"] = flag3.ToString(),
			["unity.hasChoicePrompt"] = flag5.ToString(),
			["unity.hasHeroChoicePrompt"] = flag4.ToString(),
			["unity.optionsPacketAvailable"] = GetBool(data, "optionsPacketAvailable").ToString(),
			["unity.optionsPacketCount"] = GetInt(data, "optionsPacketCount").ToString(CultureInfo.InvariantCulture),
			["unity.optionsPacketId"] = GetInt(data, "optionsPacketId").ToString(CultureInfo.InvariantCulture)
		};
		AddLitePerformanceTags(tags, data);
		AddLiteTurnTags(tags, data);
		return new UnityBridgeObservedState(++_sequence, new BattlegroundsGameState
		{
			MatchId = $"unity-{num3}-{_lastShopPlayerId}",
			Turn = turn,
			Phase = phase,
			Gold = num2,
			TavernTier = Math.Clamp(GetInt(data, "battlegroundsTavernTier", 1), 1, 6),
			BattlegroundsRating = GetInt(data, "battlegroundsRating", -1),
			SettlementRatingBefore = GetInt(data, "battlegroundsRatingBefore", -1),
			SettlementRatingAfter = GetInt(data, "battlegroundsRatingAfter", -1),
			HeroCardId = (GetString(data, "friendlyHeroCardId") ?? ""),
			HeroName = (GetString(data, "friendlyHeroName") ?? ""),
			BothHeroesVisible = _lastBattlegroundsHeroesReady,
			Placement = GetInt(data, "battlegroundsPlacement"),
			Shop = Array.Empty<BattlegroundsEntity>(),
			Board = Array.Empty<BattlegroundsEntity>(),
			Hand = Array.Empty<BattlegroundsEntity>(),
			DiscoverOptions = Array.Empty<BattlegroundsEntity>(),
			Tags = tags
		});
	}

	private async Task<UnityBridgeObservedState> ReadLegacyAsync(CancellationToken cancellationToken)
	{
		List<UnityCard> cards = await ReadCardsAsync(cancellationToken);
		bool hasTrinketShopPrompt = await HasTrinketShopPromptAsync(cancellationToken);
		bool hasStandardChoicePrompt = await HasStandardChoicePromptAsync(cancellationToken);
		List<UnityCard> choiceCards = await ReadChoiceCardsAsync(cancellationToken);
		if (choiceCards.Count > 0)
		{
			hasStandardChoicePrompt = true;
		}
		if (choiceCards.Count > 0)
		{
			cards = DeduplicateCards(cards.Concat(choiceCards));
		}
		int localPlayerId = DetectLocalPlayerId(cards);
		int shopPlayerId = DetectShopPlayerId(cards, localPlayerId);
		UnityControls controls = BuildControls(cards, localPlayerId);
		List<UnityCard> buyOverlays = (from card in cards
			where card.PlayerId == localPlayerId && IsBuyOverlay(card.CardId)
			orderby card.EntityNumber
			select card).ToList();
		bool flag = hasTrinketShopPrompt | hasStandardChoicePrompt;
		if (!flag)
		{
			flag = await HasChoicePromptAsync(cancellationToken);
		}
		bool hasChoicePrompt = flag;
		bool hasHeroChoicePrompt = await HasHeroChoicePromptAsync(cancellationToken);
		HashSet<string> lockedHeroEntityIds = await ReadLockedHeroEntityIdsAsync(cancellationToken);
		List<UnityCard> handRawCards = (from card in (from card in cards
				where card.PlayerId == localPlayerId
				where IsUnityZone(card, "HAND")
				select card).Where(IsGameplayCard)
			orderby card.ZonePos
			select card).ToList();
		HashSet<string> lockedHandEntityIds = await ReadLockedHandEntityIdsAsync(handRawCards, cancellationToken);
		List<UnityCard> source = (from card in (from card in cards
				where card.PlayerId == shopPlayerId
				where IsUnityZone(card, "PLAY")
				where card.ZonePos > 0
				select card).Where(IsGameplayCard)
			orderby card.ZonePos, card.EntityNumber
			select card).ToList();
		BattlegroundsEntity[] shop = source.Select((UnityCard card, int index) =>
		{
			UnityCard unityCard = FindBuyOverlay(card, buyOverlays, index);
			return ToEntity(card, BattlegroundsZone.Shop, ((object)unityCard == null) ? null : BuildBuyOverlayTags(unityCard), unityCard?.CardId.Contains("Spell", StringComparison.OrdinalIgnoreCase));
		}).ToArray();
		BattlegroundsEntity[] board = (from card in (from card in cards
				where card.PlayerId == localPlayerId
				where IsUnityZone(card, "PLAY")
				where card.ZonePos > 0
				select card).Where(IsGameplayCard)
			orderby card.ZonePos
			select ToEntity(card, BattlegroundsZone.Board)).ToArray();
		BattlegroundsEntity[] hand = handRawCards.Select((UnityCard card) => ToEntity(card, BattlegroundsZone.Hand, lockedHandEntityIds.Contains(card.EntityId) ? BuildLockedTags("lock-overlay") : null)).ToArray();
		IEnumerable<UnityCard> enumerable = from card in cards
			where hasHeroChoicePrompt
			where card.PlayerId == localPlayerId
			where IsHero(card.CardId)
			where IsUnityZone(card, "HAND") || IsUnityZone(card, "CHOICE")
			where !lockedHeroEntityIds.Contains(card.EntityId)
			select card;
		List<UnityCard> list = (from card in choiceCards
			where card.PlayerId == localPlayerId
			where !IsHero(card.CardId)
			where !ShouldReserveForTrinketChoice(card, hasTrinketShopPrompt)
			where IsStandardChoiceCandidate(card, hasChoicePrompt: true, hasStandardChoicePrompt: true)
			orderby card.ZonePos, card.EntityNumber
			select card).ToList();
		HashSet<string> exactStandardChoiceEntityIds = list.Select((UnityCard card) => card.EntityId).ToHashSet(StringComparer.OrdinalIgnoreCase);
		List<UnityCard> list2 = (from card in choiceCards.Where((UnityCard card) => card.PlayerId == localPlayerId).Where(IsTrinketChoiceCandidate)
			orderby card.ZonePos, card.EntityNumber
			select card).ToList();
		bool hasTrinketChoices = hasTrinketShopPrompt && list2.Count >= 2;
		IEnumerable<UnityCard> enumerable3;
		if (!hasTrinketChoices)
		{
			if (!hasHeroChoicePrompt)
			{
				IEnumerable<UnityCard> enumerable2 = list;
				enumerable3 = enumerable2;
			}
			else
			{
				enumerable3 = enumerable;
			}
		}
		else
		{
			IEnumerable<UnityCard> enumerable2 = list2;
			enumerable3 = enumerable2;
		}
		IEnumerable<UnityCard> source2 = enumerable3;
		List<UnityCard> discoverCardList = (from card in source2
			orderby card.ZonePos, card.EntityNumber
			select card).ToList();
		BattlegroundsEntity[] discoverOptions = discoverCardList.Select((UnityCard card, int index) =>
		{
			UnityCard card2 = card;
			IReadOnlyDictionary<string, string> extraTags = ((hasTrinketChoices && IsTrinketChoiceCandidate(card)) ? BuildChoiceTags("Trinket", discoverCardList.Count, index) : ((hasStandardChoicePrompt && (exactStandardChoiceEntityIds.Contains(card.EntityId) || IsUnityZone(card, "SETASIDE"))) ? BuildChoiceTags("Choice", discoverCardList.Count, index) : null));
			return ToEntity(card2, BattlegroundsZone.Discover, extraTags, IsLikelySpell(card));
		}).ToArray();
		int num = (((object)controls.Upgrade != null) ? ParseFirstNumber(controls.Upgrade.Name) : 0);
		int tavernTier = ((num <= 1) ? 1 : (num - 1));
		UnityCard upgrade = controls.Upgrade;
		int tavernUpgradeCost = (((object)upgrade != null && upgrade.RealTimeCost > 0) ? Math.Clamp(controls.Upgrade.RealTimeCost, 0, 10) : EstimateUpgradeCost(tavernTier));
		int gold = await TryReadGoldAsync(cancellationToken);
		int turn = await TryReadTurnAsync(gold, cancellationToken);
		BattlegroundsPhase phase = await DetectPhaseAsync(cards, shop.Length, discoverOptions.Length, controls, hasChoicePrompt, hasTrinketChoices, cancellationToken);
		Dictionary<string, string> tags = new Dictionary<string, string>(BuildStateTags(localPlayerId, shopPlayerId, controls, cards.Count, buyOverlays.Count), StringComparer.OrdinalIgnoreCase);
		AddNeteaseHeroChoiceNames(tags, choiceCards, hasHeroChoicePrompt);
		BattlegroundsGameState state = new BattlegroundsGameState
		{
			MatchId = $"unity-{localPlayerId}-{shopPlayerId}",
			Turn = turn,
			Phase = phase,
			Gold = gold,
			TavernTier = tavernTier,
			TavernUpgradeCost = tavernUpgradeCost,
			CanUpgradeTavern = ((object)controls.Upgrade != null),
			DarkGiftCost = GetControlCost(controls.DarkGift),
			CanBuyDarkGift = IsActionableControl(controls.DarkGift),
			Shop = shop,
			Board = board,
			Hand = hand,
			DiscoverOptions = discoverOptions,
			Tags = tags
		};
		return new UnityBridgeObservedState(++_sequence, state);
	}

	private async Task<UnityBridgeObservedState?> TryReadLiteAsync(CancellationToken cancellationToken)
	{
		BridgeResponse bridgeResponse;
		try
		{
			bridgeResponse = await _client.SendAsync("battlegroundsStateLite", new
			{
				maxCards = 96,
				mode = "Battlegrounds",
				activeBattlegroundsOnly = true,
				includeNeteasePredictorMetadata = _includeNeteasePredictorMetadata,
				includeDuos = _includeDuos,
				includeTopFourStatus = _includeTopFourStatus
			}, 10000, cancellationToken);
		}
		catch (Exception ex) when (!(ex is OperationCanceledException))
		{
			Log?.Invoke("UnityBridge 轻量局面读取不可用，回退旧路径：" + ex.Message);
			return null;
		}
		if (!bridgeResponse.Ok)
		{
			Log?.Invoke("UnityBridge 轻量局面读取失败，回退旧路径：" + bridgeResponse.Error);
			return null;
		}
		try
		{
			JsonElement data = bridgeResponse.Data;
			List<UnityCard> list = ReadCardsFromProperty(data, "objects");
			bool hasTrinketChoicePrompt = GetBool(data, "hasTrinketChoicePrompt");
			bool hasStandardChoicePrompt = GetBool(data, "hasStandardChoicePrompt");
			bool hasHeroChoicePrompt = GetBool(data, "hasHeroChoicePrompt");
			bool hasKerriganTurnStartChoicePrompt = GetBool(data, "friendlyKerriganChoicePending");
			List<UnityCard> list2 = ReadCardsFromProperty(data, "choiceCards");
			if (list2.Count > 0 && !hasTrinketChoicePrompt)
			{
				hasStandardChoicePrompt = true;
			}
			if (!(hasTrinketChoicePrompt | hasStandardChoicePrompt | hasHeroChoicePrompt))
			{
				_ = list2.Count > 0;
			}
			bool hasRecruitText = GetBool(data, "hasRecruitText");
			bool isBattlegroundsCombatPhase = GetBool(data, "isBattlegroundsCombatPhase");
			bool isBattlegroundsShopPhase = GetBool(data, "isBattlegroundsShopPhase");
			bool hasBattlegroundsEndGameScreen = GetBool(data, "hasBattlegroundsEndGameScreen");
			int battlegroundsRating = GetInt(data, "battlegroundsRating", -1);
			int placement = GetInt(data, "battlegroundsPlacement");
			string heroCardId = GetString(data, "friendlyHeroCardId") ?? "";
			string heroName = GetString(data, "friendlyHeroName") ?? "";
			bool flag = GetBool(data, "battlegroundsHeroesReady");
			if (flag)
			{
				_lastBattlegroundsHeroesReady = true;
			}
			if (list2.Count > 0)
			{
				list = DeduplicateCards(list.Concat(list2));
			}
			int localPlayerId = DetectLocalPlayerId(list);
			if (localPlayerId <= 0)
			{
				localPlayerId = ReadNestedInt(data, "turnOwner", "friendlyPlayerId", _lastLocalPlayerId);
			}
			if (localPlayerId > 0)
			{
				_lastLocalPlayerId = localPlayerId;
			}
			int shopPlayerId = DetectShopPlayerId(list, localPlayerId);
			if (shopPlayerId > 0)
			{
				_lastShopPlayerId = shopPlayerId;
			}
			else if (_lastShopPlayerId > 0)
			{
				shopPlayerId = _lastShopPlayerId;
			}
			UnityControls unityControls = BuildControls(list, localPlayerId);
			List<UnityCard> buyOverlays = (from card in list
				where card.PlayerId == localPlayerId && IsBuyOverlay(card.CardId)
				orderby card.EntityNumber
				select card).ToList();
			HashSet<string> lockedHeroEntityIds = ReadStringSet(data, "lockedHeroEntityIds");
			IReadOnlyList<string> lockOverlayPaths = ReadStringList(data, "lockOverlayPaths");
			IReadOnlyDictionary<string, BattlegroundsOptionTargetInfo> optionTargetInfo = ReadBattlegroundsOptionTargetInfo(data);
			HashSet<string> buyTargetEntityIds = ReadEntityIdSet(data, "battlegroundsBuyTargetEntityIds");
			HashSet<string> buyMinionTargetEntityIds = ReadEntityIdSet(data, "battlegroundsBuyMinionTargetEntityIds");
			HashSet<string> buySpecialTargetEntityIds = ReadEntityIdSet(data, "battlegroundsBuySpecialTargetEntityIds");
			List<UnityCard> list3 = (from card in (from card in list
					where card.PlayerId == localPlayerId
					where IsUnityZone(card, "HAND")
					select card).Where(IsGameplayCard)
				orderby card.ZonePos
				select card).ToList();
			HashSet<string> lockedHandEntityIds = ReadLockedHandEntityIdsFromPaths(list3, lockOverlayPaths);
			BattlegroundsEntity[] array = (from card in (from card in list
					where card.PlayerId == shopPlayerId
					where IsUnityZone(card, "PLAY")
					where card.ZonePos > 0
					select card).Where(IsGameplayCard)
				orderby card.ZonePos, card.EntityNumber
				select card).ToList().Select((UnityCard card, int index) =>
			{
				UnityCard unityCard = FindBuyOverlay(card, buyOverlays, index);
				Dictionary<string, string> dictionary2 = (((object)unityCard == null) ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) : new Dictionary<string, string>(BuildBuyOverlayTags(unityCard), StringComparer.OrdinalIgnoreCase));
				if (buyTargetEntityIds.Contains(card.EntityId))
				{
					dictionary2["unity.currentBuyOption"] = bool.TrueString;
				}
				return ToEntity(card, BattlegroundsZone.Shop, dictionary2, (buySpecialTargetEntityIds.Contains(card.EntityId) ? new bool?(true) : (buyMinionTargetEntityIds.Contains(card.EntityId) ? new bool?(false) : ((bool?)null))) ?? unityCard?.CardId.Contains("Spell", StringComparison.OrdinalIgnoreCase));
			}).ToArray();
			BattlegroundsEntity[] board = (from card in (from card in list
					where card.PlayerId == localPlayerId
					where IsUnityZone(card, "PLAY")
					where card.ZonePos > 0
					select card).Where(IsGameplayCard)
				orderby card.ZonePos
				select ToEntity(card, BattlegroundsZone.Board, _includeNeteasePredictorMetadata ? BuildHandCardTags(card, lockedHandEntityIds, optionTargetInfo) : null)).ToArray();
			BattlegroundsEntity[] hand = list3.Select((UnityCard card) => ToEntity(card, BattlegroundsZone.Hand, BuildHandCardTags(card, lockedHandEntityIds, optionTargetInfo))).ToArray();
			IEnumerable<UnityCard> enumerable = from card in list
				where hasHeroChoicePrompt
				where card.PlayerId == localPlayerId
				where IsHero(card.CardId)
				where IsUnityZone(card, "HAND") || IsUnityZone(card, "CHOICE")
				where !lockedHeroEntityIds.Contains(card.EntityId)
				select card;
			List<UnityCard> list4 = (from card in list2
				where !IsHero(card.CardId) || (hasKerriganTurnStartChoicePrompt && IsKerriganTurnStartChoice(card.CardId))
				where !hasTrinketChoicePrompt
				where IsStandardChoiceCandidate(card, hasChoicePrompt: true, hasStandardChoicePrompt: true, hasKerriganTurnStartChoicePrompt)
				orderby card.ZonePos, card.EntityNumber
				select card).ToList();
			HashSet<string> exactStandardChoiceEntityIds = list4.Select((UnityCard card) => card.EntityId).ToHashSet(StringComparer.OrdinalIgnoreCase);
			List<UnityCard> list5 = (from card in list2
				where hasTrinketChoicePrompt
				where !IsHero(card.CardId)
				orderby card.ZonePos, card.EntityNumber
				select card).ToList();
			bool hasTrinketChoices = hasTrinketChoicePrompt && list5.Count > 0;
			IEnumerable<UnityCard> enumerable3;
			if (!hasTrinketChoices)
			{
				if (!hasHeroChoicePrompt)
				{
					IEnumerable<UnityCard> enumerable2 = list4;
					enumerable3 = enumerable2;
				}
				else
				{
					enumerable3 = enumerable;
				}
			}
			else
			{
				IEnumerable<UnityCard> enumerable2 = list5;
				enumerable3 = enumerable2;
			}
			IEnumerable<UnityCard> source = enumerable3;
			List<UnityCard> discoverCardList = (from card in source
				orderby card.ZonePos, card.EntityNumber
				select card).ToList();
			BattlegroundsEntity[] array2 = discoverCardList.Select((UnityCard card, int index) =>
			{
				UnityCard card2 = card;
				IReadOnlyDictionary<string, string> extraTags = (hasTrinketChoices ? BuildChoiceTags("Trinket", discoverCardList.Count, index) : ((hasStandardChoicePrompt && (exactStandardChoiceEntityIds.Contains(card.EntityId) || IsUnityZone(card, "SETASIDE"))) ? BuildChoiceTags("Choice", discoverCardList.Count, index) : null));
				return ToEntity(card2, BattlegroundsZone.Discover, extraTags, IsLikelySpell(card));
			}).ToArray();
			int num = (((object)unityControls.Upgrade != null) ? ParseFirstNumber(unityControls.Upgrade.Name) : 0);
			int fallback = ((num <= 1) ? 1 : (num - 1));
			int tavernTier = Math.Clamp(GetInt(data, "battlegroundsTavernTier", fallback), 1, 6);
			UnityCard upgrade = unityControls.Upgrade;
			int tavernUpgradeCost = (((object)upgrade != null && upgrade.RealTimeCost > 0) ? Math.Clamp(unityControls.Upgrade.RealTimeCost, 0, 10) : EstimateUpgradeCost(tavernTier));
			int num2 = ReadNestedInt(data, "mana", "ready", 3);
			int turn = ResolveTurn(data, num2);
			BattlegroundsPhase phase = DetectPhaseFromLite(list, array.Length, array2.Length, list2.Count, unityControls, hasTrinketChoices, isBattlegroundsCombatPhase, isBattlegroundsShopPhase, hasBattlegroundsEndGameScreen, hasRecruitText);
			Dictionary<string, string> dictionary = new Dictionary<string, string>(BuildStateTags(localPlayerId, shopPlayerId, unityControls, list.Count, buyOverlays.Count), StringComparer.OrdinalIgnoreCase);
			if (data.TryGetProperty("battlegroundsOptionTargets", out var value))
			{
				AddBattlegroundsNativeOptionTags(dictionary, optionTargetInfo, unityControls);
			}
			AddLitePerformanceTags(dictionary, data);
			AddLiteTurnTags(dictionary, data);
			dictionary["unity.optionsPacketAvailable"] = GetBool(data, "optionsPacketAvailable").ToString();
			dictionary["unity.optionsPacketCount"] = GetInt(data, "optionsPacketCount").ToString(CultureInfo.InvariantCulture);
			dictionary["unity.optionsPacketId"] = GetInt(data, "optionsPacketId").ToString(CultureInfo.InvariantCulture);
			dictionary["unity.buyTargetSnapshotAvailable"] = data.TryGetProperty("battlegroundsBuyTargetEntityIds", out value).ToString();
			dictionary["unity.buyTargetEntityIds"] = string.Join(',', buyTargetEntityIds);
			dictionary["unity.buyMinionTargetEntityIds"] = string.Join(',', buyMinionTargetEntityIds);
			dictionary["unity.buySpecialTargetEntityIds"] = string.Join(',', buySpecialTargetEntityIds);
			dictionary["unity.isBattlegroundsCombatPhase"] = isBattlegroundsCombatPhase.ToString();
			dictionary["unity.isBattlegroundsShopPhase"] = isBattlegroundsShopPhase.ToString();
			dictionary["unity.hasBattlegroundsEndGameScreen"] = hasBattlegroundsEndGameScreen.ToString();
			dictionary["unity.battlegroundsRating"] = battlegroundsRating.ToString();
			dictionary["unity.battlegroundsHeroesReady"] = flag.ToString();
			if (data.TryGetProperty("battlegroundsPlayerRatings", out var value2) && value2.ValueKind == JsonValueKind.Array)
			{
				string[] array3 = (from item in (from item in value2.EnumerateArray()
						select new
						{
							PlayerId = GetInt(item, "playerId"),
							Rating = GetInt(item, "rating")
						}).Where(item =>
					{
						int playerId = item.PlayerId;
						return playerId >= 1 && playerId <= 7 && item.Rating > 0;
					})
					orderby item.PlayerId
					select $"{item.PlayerId}:{item.Rating}").ToArray();
				if (array3.Length != 0)
				{
					dictionary["netease.playerRatings"] = string.Join(',', array3);
				}
			}
			if (data.TryGetProperty("battlegroundsPlayerRaceCounts", out var value3) && value3.ValueKind == JsonValueKind.Array)
			{
				string[] array4 = (from item in (from item in value3.EnumerateArray()
						select new
						{
							PlayerId = GetInt(item, "playerId"),
							Races = ((item.TryGetProperty("races", out var value6) && value6.ValueKind == JsonValueKind.Array) ? (from race in value6.EnumerateArray()
								select new
								{
									Race = GetInt(race, "race"),
									Count = GetInt(race, "count")
								} into race
								where race.Race > 0 && race.Count > 0
								orderby race.Race
								select $"{race.Race}:{race.Count}").ToArray() : Array.Empty<string>())
						}).Where(item =>
					{
						int playerId = item.PlayerId;
						return playerId >= 1 && playerId <= 8;
					})
					orderby item.PlayerId
					select $"{item.PlayerId}={string.Join('|', item.Races)}").ToArray();
				if (array4.Length != 0)
				{
					dictionary["netease.playerRaceCounts"] = string.Join(';', array4);
				}
			}
			AddNeteaseHeroChoiceNames(dictionary, list, hasHeroChoicePrompt);
			if (data.TryGetProperty("battlegroundsAvailableRaces", out var value4) && value4.ValueKind == JsonValueKind.Array)
			{
				int[] array5 = (from item in value4.EnumerateArray()
					where item.TryGetInt32(out var _)
					select item.GetInt32() into item
					where item > 0
					select item).Distinct().ToArray();
				if (array5.Length != 0)
				{
					dictionary["netease.availableRaces"] = string.Join(',', array5);
				}
			}
			BattlegroundsGameState state = new BattlegroundsGameState
			{
				MatchId = $"unity-{localPlayerId}-{shopPlayerId}",
				Duos = ((_includeDuos && data.TryGetProperty("battlegroundsDuos", out var value5) && value5.ValueKind == JsonValueKind.Object) ? value5.Deserialize<BattlegroundsDuosState>(new JsonSerializerOptions
				{
					PropertyNameCaseInsensitive = true
				}) : null),
				Turn = turn,
				Phase = phase,
				Gold = Math.Clamp(num2, 0, 99),
				TavernTier = tavernTier,
				TavernUpgradeCost = tavernUpgradeCost,
				CanUpgradeTavern = ((object)unityControls.Upgrade != null),
				DarkGiftCost = GetControlCost(unityControls.DarkGift),
				CanBuyDarkGift = (IsActionableControl(unityControls.DarkGift) || IsNativeControlOptionAvailable(dictionary, "darkGift")),
				BattlegroundsRating = battlegroundsRating,
				SettlementRatingBefore = GetInt(data, "battlegroundsRatingBefore", -1),
				SettlementRatingAfter = GetInt(data, "battlegroundsRatingAfter", -1),
				HeroCardId = heroCardId,
				HeroName = heroName,
				BothHeroesVisible = flag,
				Placement = placement,
				LivingPlayerCount = GetInt(data, "battlegroundsLivingPlayerCount", -1),
				FriendlyHeroEntityId = GetInt(data, "battlegroundsFriendlyHeroEntityId"),
				Shop = array,
				Board = board,
				Hand = hand,
				DiscoverOptions = array2,
				Tags = dictionary
			};
			return new UnityBridgeObservedState(++_sequence, state);
		}
		catch (Exception ex2) when (!(ex2 is OperationCanceledException))
		{
			Log?.Invoke("UnityBridge 轻量局面解析失败，回退旧路径：" + ex2.Message);
			return null;
		}
	}

	private void AddNeteaseHeroChoiceNames(Dictionary<string, string> tags, IReadOnlyList<UnityCard> choiceCards, bool hasHeroChoicePrompt)
	{
		if (_includeNeteasePredictorMetadata && hasHeroChoicePrompt)
		{
			Dictionary<string, string> dictionary = (from card in choiceCards
				where IsHero(card.CardId)
				where !string.IsNullOrWhiteSpace(card.Name)
				select card).GroupBy((UnityCard card) => card.EntityId, StringComparer.Ordinal).ToDictionary((IGrouping<string, UnityCard> group) => group.Key, (IGrouping<string, UnityCard> group) => group.First().Name, StringComparer.Ordinal);
			if (dictionary.Count > 0)
			{
				tags["netease.heroChoiceNames"] = JsonSerializer.Serialize(dictionary);
			}
		}
	}

	private async Task<List<UnityCard>> ReadCardsAsync(CancellationToken cancellationToken)
	{
		BridgeResponse bridgeResponse = await _client.SendAsync("find", new
		{
			selector = new
			{
				component = "Card"
			},
			maxObjects = 1600,
			includeComponents = false
		}, 10000, cancellationToken);
		if (!bridgeResponse.Ok)
		{
			throw new InvalidOperationException(bridgeResponse.Error ?? "UnityBridge card scan failed.");
		}
		List<UnityCard> cards = (from card in EnumerateObjects(bridgeResponse.Data).Select(TryParseCard)
			where (object)card != null
			select (card)).ToList();
		List<UnityCard> list = cards;
		list.AddRange(await ReadExtraTrinketCardsAsync(cancellationToken));
		return DeduplicateCards(cards);
	}

	private async Task<List<UnityCard>> ReadChoiceCardsAsync(CancellationToken cancellationToken)
	{
		try
		{
			BridgeResponse bridgeResponse = await _client.SendAsync("choiceCards", new { }, 5000, cancellationToken);
			if (!bridgeResponse.Ok)
			{
				return new List<UnityCard>();
			}
			return DeduplicateCards((from card in EnumerateObjects(bridgeResponse.Data).Select(TryParseCard)
				where (object)card != null
				select (card)).Where(IsGameplayCard));
		}
		catch
		{
			return new List<UnityCard>();
		}
	}

	private static List<UnityCard> DeduplicateCards(IEnumerable<UnityCard> cards)
	{
		return (from card in cards
			group card by card.EntityId into @group
			select @group.OrderBy((UnityCard card) => card.Path.Length).First() into card
			orderby card.EntityNumber
			select card).ToList();
	}

	private async Task<IEnumerable<UnityCard>> ReadExtraTrinketCardsAsync(CancellationToken cancellationToken)
	{
		List<UnityCard> cards = new List<UnityCard>();
		object[] array = new object[2]
		{
			new
			{
				pathContains = "MagicItem"
			},
			new
			{
				pathContains = "Trinket"
			}
		};
		foreach (object selector in array)
		{
			try
			{
				BridgeResponse bridgeResponse = await _client.SendAsync("find", new
				{
					selector = selector,
					maxObjects = 400,
					includeComponents = false
				}, 5000, cancellationToken);
				if (bridgeResponse.Ok)
				{
					cards.AddRange(from card in EnumerateObjects(bridgeResponse.Data).Select(TryParseCard)
						where (object)card != null
						select (card));
				}
			}
			catch
			{
			}
		}
		return cards;
	}

	private async Task<int> TryReadGoldAsync(CancellationToken cancellationToken)
	{
		try
		{
			BridgeResponse bridgeResponse = await _client.SendAsync("mana", new { }, 5000, cancellationToken);
			if (bridgeResponse.Ok && bridgeResponse.Data.TryGetProperty("ready", out var value) && value.ValueKind == JsonValueKind.Number)
			{
				return Math.Clamp(value.GetInt32(), 0, 99);
			}
		}
		catch
		{
		}
		try
		{
			BridgeResponse bridgeResponse2 = await _client.SendAsync("find", new
			{
				selector = new
				{
					nameContains = "Resource_Coin"
				},
				maxObjects = 10,
				includeComponents = false
			}, 5000, cancellationToken);
			if (bridgeResponse2.Ok && bridgeResponse2.Data.TryGetProperty("count", out var value2))
			{
				return Math.Clamp(value2.GetInt32(), 0, 99);
			}
		}
		catch
		{
		}
		return 3;
	}

	private async Task<int> TryReadTurnAsync(int currentGold, CancellationToken cancellationToken)
	{
		try
		{
			BridgeResponse bridgeResponse = await _client.SendAsync("mana", new { }, 5000, cancellationToken);
			if (bridgeResponse.Ok && bridgeResponse.Data.TryGetProperty("total", out var value) && value.ValueKind == JsonValueKind.Number)
			{
				return Math.Max(1, value.GetInt32() - 2);
			}
		}
		catch
		{
		}
		return Math.Max(1, currentGold - 2);
	}

	private async Task<BattlegroundsPhase> DetectPhaseAsync(IReadOnlyList<UnityCard> cards, int shopCount, int discoverOptionCount, UnityControls controls, bool hasChoicePrompt, bool hasTrinketShopPrompt, CancellationToken cancellationToken)
	{
		if (await HasEndGameScreenAsync(cancellationToken))
		{
			return BattlegroundsPhase.GameOver;
		}
		if (discoverOptionCount > 0)
		{
			return BattlegroundsPhase.Discover;
		}
		if (hasTrinketShopPrompt)
		{
			return BattlegroundsPhase.Discover;
		}
		if (shopCount > 0 && (object)controls.Refresh != null)
		{
			return BattlegroundsPhase.Recruit;
		}
		if (await HasVisibleTextAsync("招揽随从", cancellationToken))
		{
			return BattlegroundsPhase.Recruit;
		}
		return BattlegroundsPhase.Unknown;
	}

	private async Task<bool> HasChoicePromptAsync(CancellationToken cancellationToken)
	{
		string[] array = new string[5] { "发现", "选择一个", "选择一项", "饰品", "英雄" };
		foreach (string text in array)
		{
			if (await HasVisibleTextAsync(text, cancellationToken))
			{
				return true;
			}
		}
		return false;
	}

	private async Task<bool> HasEndGameScreenAsync(CancellationToken cancellationToken)
	{
		object[] array = new object[3]
		{
			new
			{
				nameContains = "BaconTwoScoop"
			},
			new
			{
				component = "BaconEndGameScreen"
			},
			new
			{
				pathContains = "/BaconTwoScoop"
			}
		};
		foreach (object selector in array)
		{
			try
			{
				BridgeResponse bridgeResponse = await _client.SendAsync("find", new
				{
					selector = selector,
					maxObjects = 1,
					includeComponents = false
				}, 2500, cancellationToken);
				if (bridgeResponse.Ok && bridgeResponse.Data.TryGetProperty("count", out var value) && value.ValueKind == JsonValueKind.Number && value.GetInt32() > 0)
				{
					return true;
				}
			}
			catch
			{
			}
		}
		return false;
	}

	private async Task<bool> HasHeroChoicePromptAsync(CancellationToken cancellationToken)
	{
		try
		{
			BridgeResponse bridgeResponse = await _client.SendAsync("find", new
			{
				selector = new
				{
					pathContains = "/Gameplay/MulliganManager(Clone)/ConfirmButton"
				},
				maxObjects = 1,
				includeComponents = false
			}, 3500, cancellationToken);
			JsonElement value;
			return bridgeResponse.Ok && bridgeResponse.Data.TryGetProperty("count", out value) && value.ValueKind == JsonValueKind.Number && value.GetInt32() > 0;
		}
		catch
		{
			return false;
		}
	}

	private async Task<bool> HasStandardChoicePromptAsync(CancellationToken cancellationToken)
	{
		if (!(await HasVisibleStandardChoiceTextAsync(cancellationToken)))
		{
			return false;
		}
		try
		{
			BridgeResponse bridgeResponse = await _client.SendAsync("inspect", new
			{
				selector = new
				{
					name = "ChoiceCardMgr(Clone)"
				},
				includeAllMethods = false,
				includeValues = true
			}, 5000, cancellationToken);
			if (!bridgeResponse.Ok || !bridgeResponse.Data.TryGetProperty("components", out var value) || value.ValueKind != JsonValueKind.Array)
			{
				return false;
			}
			bool result = default;
			foreach (JsonElement item in value.EnumerateArray())
			{
				if ((GetString(item, "type") ?? "").Contains("ChoiceCardMgr", StringComparison.OrdinalIgnoreCase) && item.TryGetProperty("values", out var value2) && value2.ValueKind == JsonValueKind.Object && value2.TryGetProperty("m_friendlyChoicesShown", out var value3))
				{
					if (value3.ValueKind == JsonValueKind.True)
					{
						return true;
					}
					if ((value3.ValueKind == JsonValueKind.String && bool.TryParse(value3.GetString(), out result)) & result)
					{
						return true;
					}
				}
			}
		}
		catch
		{
		}
		return false;
	}

	private async Task<bool> HasVisibleStandardChoiceTextAsync(CancellationToken cancellationToken)
	{
		string[] array = new string[4] { "进行选择", "选择一个", "选择一项", "发现" };
		foreach (string text in array)
		{
			if (await HasVisibleTextAsync(text, cancellationToken))
			{
				return true;
			}
		}
		return false;
	}

	private async Task<bool> HasTrinketShopPromptAsync(CancellationToken cancellationToken)
	{
		string[] array = new string[2] { "饰品商店", "选择一项并购买" };
		foreach (string text in array)
		{
			if (await HasVisibleTextAsync(text, cancellationToken))
			{
				return true;
			}
		}
		array = new string[2] { "TrinketShop", "BaconTrinket" };
		foreach (string nameContains in array)
		{
			if (await HasObjectNamedLikeAsync(nameContains, cancellationToken))
			{
				return true;
			}
		}
		return false;
	}

	private async Task<HashSet<string>> ReadLockedHeroEntityIdsAsync(CancellationToken cancellationToken)
	{
		try
		{
			BridgeResponse bridgeResponse = await _client.SendAsync("find", new
			{
				selector = new
				{
					name = "Locked hero bg new"
				},
				maxObjects = 8,
				includeComponents = false
			}, 3500, cancellationToken);
			if (!bridgeResponse.Ok)
			{
				return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			}
			return (from entityId in (from item in EnumerateObjects(bridgeResponse.Data)
					where !item.TryGetProperty("activeInHierarchy", out var value) || value.ValueKind == JsonValueKind.True
					select GetString(item, "path") ?? "").Select(TryReadEntityIdFromPath)
				where !string.IsNullOrWhiteSpace(entityId)
				select (entityId)).ToHashSet(StringComparer.OrdinalIgnoreCase);
		}
		catch
		{
			return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		}
	}

	private async Task<HashSet<string>> ReadLockedHandEntityIdsAsync(IReadOnlyList<UnityCard> handCards, CancellationToken cancellationToken)
	{
		if (handCards.Count == 0)
		{
			return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		}
		HashSet<string> locked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		object[] array = new object[7]
		{
			new
			{
				nameContains = "Lock"
			},
			new
			{
				nameContains = "Locked"
			},
			new
			{
				nameContains = "Disabled"
			},
			new
			{
				nameContains = "Cant"
			},
			new
			{
				nameContains = "CostLock"
			},
			new
			{
				textContains = "锁"
			},
			new
			{
				textContains = "不能"
			}
		};
		foreach (object selector in array)
		{
			try
			{
				BridgeResponse bridgeResponse = await _client.SendAsync("find", new
				{
					selector = selector,
					maxObjects = 80,
					includeComponents = false
				}, 3500, cancellationToken);
				if (!bridgeResponse.Ok)
				{
					continue;
				}
				foreach (JsonElement item in EnumerateObjects(bridgeResponse.Data))
				{
					if (item.TryGetProperty("activeInHierarchy", out var value) && value.ValueKind == JsonValueKind.False)
					{
						continue;
					}
					string text = GetString(item, "path") ?? "";
					if (string.IsNullOrWhiteSpace(text))
					{
						continue;
					}
					string entityId = TryReadEntityIdFromPath(text);
					if (!string.IsNullOrWhiteSpace(entityId) && handCards.Any((UnityCard card) => string.Equals(card.EntityId, entityId, StringComparison.OrdinalIgnoreCase)))
					{
						locked.Add(entityId);
						continue;
					}
					foreach (UnityCard handCard in handCards)
					{
						if (!string.IsNullOrWhiteSpace(handCard.Path) && text.StartsWith(handCard.Path + "/", StringComparison.OrdinalIgnoreCase))
						{
							locked.Add(handCard.EntityId);
						}
					}
				}
			}
			catch
			{
			}
		}
		return locked;
	}

	private static string? TryReadEntityIdFromPath(string path)
	{
		int num = path.IndexOf("[id=", StringComparison.Ordinal);
		if (num < 0)
		{
			return null;
		}
		num += "[id=".Length;
		int num2 = path.IndexOf(' ', num);
		if (num2 <= num)
		{
			return null;
		}
		int num3 = num;
		return path.Substring(num3, num2 - num3);
	}

	private async Task<bool> HasObjectNamedLikeAsync(string nameContains, CancellationToken cancellationToken)
	{
		try
		{
			BridgeResponse bridgeResponse = await _client.SendAsync("find", new
			{
				selector = new { nameContains },
				maxObjects = 1,
				includeComponents = false
			}, 3500, cancellationToken);
			JsonElement value;
			return bridgeResponse.Ok && bridgeResponse.Data.TryGetProperty("count", out value) && value.GetInt32() > 0;
		}
		catch
		{
			return false;
		}
	}

	private async Task<bool> HasVisibleTextAsync(string text, CancellationToken cancellationToken)
	{
		try
		{
			BridgeResponse bridgeResponse = await _client.SendAsync("find", new
			{
				selector = new
				{
					textContains = text
				},
				maxObjects = 1,
				includeComponents = false
			}, 3500, cancellationToken);
			JsonElement value;
			return bridgeResponse.Ok && bridgeResponse.Data.TryGetProperty("count", out value) && value.GetInt32() > 0;
		}
		catch
		{
			return false;
		}
	}

	private static List<UnityCard> ReadCardsFromProperty(JsonElement data, string property)
	{
		if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Array)
		{
			return new List<UnityCard>();
		}
		return (from card in value.EnumerateArray().Select(TryParseCard)
			where (object)card != null
			select (card)).ToList();
	}

	private static IReadOnlyList<string> ReadStringList(JsonElement data, string property)
	{
		if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Array)
		{
			return Array.Empty<string>();
		}
		return (from item in value.EnumerateArray()
			where item.ValueKind == JsonValueKind.String
			select item.GetString() ?? "" into item
			where !string.IsNullOrWhiteSpace(item)
			select item).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
	}

	private static HashSet<string> ReadStringSet(JsonElement data, string property)
	{
		return ReadStringList(data, property).ToHashSet(StringComparer.OrdinalIgnoreCase);
	}

	private static HashSet<string> ReadEntityIdSet(JsonElement data, string property)
	{
		if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Array)
		{
			return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		}
		return (from item in value.EnumerateArray()
			select item.ValueKind switch
			{
				JsonValueKind.Number => item.ToString(), 
				JsonValueKind.String => item.GetString() ?? "", 
				_ => "", 
			} into item
			where !string.IsNullOrWhiteSpace(item)
			select item).ToHashSet(StringComparer.OrdinalIgnoreCase);
	}

	private static HashSet<string> ReadLockedHandEntityIdsFromPaths(IReadOnlyList<UnityCard> handCards, IReadOnlyList<string> lockOverlayPaths)
	{
		if (handCards.Count == 0 || lockOverlayPaths.Count == 0)
		{
			return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		}
		HashSet<string> hashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (string lockOverlayPath in lockOverlayPaths)
		{
			string entityId = TryReadEntityIdFromPath(lockOverlayPath);
			if (!string.IsNullOrWhiteSpace(entityId) && handCards.Any((UnityCard card) => string.Equals(card.EntityId, entityId, StringComparison.OrdinalIgnoreCase)))
			{
				hashSet.Add(entityId);
				continue;
			}
			foreach (UnityCard handCard in handCards)
			{
				if (!string.IsNullOrWhiteSpace(handCard.Path) && lockOverlayPath.StartsWith(handCard.Path + "/", StringComparison.OrdinalIgnoreCase))
				{
					hashSet.Add(handCard.EntityId);
				}
			}
		}
		return hashSet;
	}

	private static BattlegroundsPhase DetectPhaseFromLite(IReadOnlyList<UnityCard> cards, int shopCount, int discoverOptionCount, int rawChoiceCardCount, UnityControls controls, bool hasTrinketChoices, bool isBattlegroundsCombatPhase, bool isBattlegroundsShopPhase, bool hasBattlegroundsEndGameScreen, bool hasRecruitText)
	{
		if (hasBattlegroundsEndGameScreen)
		{
			return BattlegroundsPhase.GameOver;
		}
		BattlegroundsPhase? battlegroundsPhase = DetectAuthoritativePhase(discoverOptionCount, rawChoiceCardCount, hasTrinketChoices, isBattlegroundsCombatPhase, isBattlegroundsShopPhase);
		if (battlegroundsPhase.HasValue)
		{
			return battlegroundsPhase.Value;
		}
		if (shopCount > 0 && (object)controls.Refresh != null)
		{
			return BattlegroundsPhase.Recruit;
		}
		if (hasRecruitText)
		{
			return BattlegroundsPhase.Recruit;
		}
		return BattlegroundsPhase.Unknown;
	}

	private static BattlegroundsPhase? DetectAuthoritativePhase(int discoverOptionCount, int rawChoiceCardCount, bool hasTrinketChoices, bool isBattlegroundsCombatPhase, bool isBattlegroundsShopPhase)
	{
		if (isBattlegroundsCombatPhase)
		{
			return BattlegroundsPhase.Combat;
		}
		if ((discoverOptionCount > 0 || rawChoiceCardCount > 0) | hasTrinketChoices)
		{
			return BattlegroundsPhase.Discover;
		}
		if (isBattlegroundsShopPhase)
		{
			return BattlegroundsPhase.Recruit;
		}
		return null;
	}

	private static int ResolveTurn(JsonElement data, int currentGold)
	{
		int num = GetInt(data, "gameTurn");
		if (num > 0)
		{
			return num;
		}
		int num2 = ReadNestedInt(data, "turnStart", "maxResources", 0);
		if (num2 > 0)
		{
			return Math.Max(1, num2 - 2);
		}
		int num3 = ReadNestedInt(data, "mana", "total", 0);
		if (num3 > 0)
		{
			return Math.Max(1, num3 - 2);
		}
		return Math.Max(1, currentGold - 2);
	}

	private static void AddLitePerformanceTags(IDictionary<string, string> tags, JsonElement data)
	{
		AddTag(tags, data, "elapsedMs", "unity.liteElapsedMs");
		AddTag(tags, data, "objectCount", "unity.liteObjectCount");
		AddTag(tags, data, "componentScanCount", "unity.liteComponentScanCount");
		AddTag(tags, data, "entityMapCount", "unity.entityMapCount");
		AddTag(tags, data, "unfilteredDirectCardCount", "unity.unfilteredDirectCardCount");
		AddTag(tags, data, "textScanCount", "unity.liteTextScanCount");
		AddTag(tags, data, "cardCount", "unity.liteCardCount");
		AddTag(tags, data, "choiceCardCount", "unity.liteChoiceCardCount");
		AddTag(tags, data, "minimalState", "unity.liteMinimalState");
	}

	private static void AddLiteTurnTags(IDictionary<string, string> tags, JsonElement data)
	{
		AddTag(tags, data, "battlegroundsTutorialGameId", "unity.battlegroundsTutorialGameId");
		AddTag(tags, data, "gameTurn", "unity.gameTurn");
		AddNestedTag(tags, data, "mana", "total", "unity.manaTotal");
		AddNestedTag(tags, data, "mana", "ready", "unity.manaReady");
		AddNestedTag(tags, data, "mana", "visualReady", "unity.manaVisualReady");
		AddNestedTag(tags, data, "mana", "used", "unity.manaUsed");
		AddNestedTag(tags, data, "mana", "proposed", "unity.manaProposed");
		AddNestedTag(tags, data, "turnStart", "manaCrystalsFilled", "unity.turnStartManaCrystalsFilled");
		AddNestedTag(tags, data, "turnStart", "manaCrystalsGained", "unity.turnStartManaCrystalsGained");
		AddNestedTag(tags, data, "turnStart", "maxResources", "unity.turnStartMaxResources");
		AddNestedTag(tags, data, "turnStart", "blockingInput", "unity.turnStartBlockingInput");
		AddNestedTag(tags, data, "turnStart", "listeningForTurnEvents", "unity.turnStartListeningForTurnEvents");
		AddNestedTag(tags, data, "turnStart", "indicatorShowing", "unity.turnStartIndicatorShowing");
		AddNestedTag(tags, data, "turnTimer", "state", "unity.turnTimerState");
		AddNestedTag(tags, data, "turnTimer", "countdownTimeoutSec", "unity.turnTimerCountdownTimeoutSec");
		AddNestedDecimalTag(tags, data, "turnTimer", "remainingSec", "unity.turnTimerRemainingSec");
		AddNestedTag(tags, data, "turnTimer", "friendlySidePlayer", "unity.turnTimerFriendlySidePlayer");
		AddNestedTag(tags, data, "turnTimer", "waitingForTurnStartManager", "unity.turnTimerWaitingForTurnStartManager");
		AddNestedTag(tags, data, "turnTimer", "ropeActive", "unity.turnTimerRopeActive");
	}

	private static void AddNestedDecimalTag(IDictionary<string, string> tags, JsonElement data, string objectName, string source, string target)
	{
		if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty(objectName, out var value) && value.ValueKind == JsonValueKind.Object && value.TryGetProperty(source, out var value2) && value2.ValueKind == JsonValueKind.Number && value2.TryGetDouble(out var value3) && double.IsFinite(value3))
		{
			tags[target] = value3.ToString("0.###", CultureInfo.InvariantCulture);
		}
	}

	private static void AddTag(IDictionary<string, string> tags, JsonElement data, string source, string target)
	{
		if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty(source, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var value2))
		{
			tags[target] = value2.ToString(CultureInfo.InvariantCulture);
		}
	}

	private static void AddNestedTag(IDictionary<string, string> tags, JsonElement data, string objectProperty, string valueProperty, string target)
	{
		if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(objectProperty, out var value) || value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(valueProperty, out var value2))
		{
			return;
		}
		switch (value2.ValueKind)
		{
		case JsonValueKind.Number:
		{
			if (value2.TryGetInt32(out var value4))
			{
				tags[target] = value4.ToString(CultureInfo.InvariantCulture);
			}
			break;
		}
		case JsonValueKind.String:
		{
			string value3 = value2.GetString();
			if (!string.IsNullOrWhiteSpace(value3))
			{
				tags[target] = value3;
			}
			break;
		}
		case JsonValueKind.True:
			tags[target] = bool.TrueString;
			break;
		case JsonValueKind.False:
			tags[target] = bool.FalseString;
			break;
		}
	}

	private static bool GetBool(JsonElement data, string property)
	{
		if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty(property, out var value))
		{
			return value.ValueKind == JsonValueKind.True;
		}
		return false;
	}

	private static int ReadNestedInt(JsonElement data, string objectProperty, string numberProperty, int fallback)
	{
		if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(objectProperty, out var value) || value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(numberProperty, out var value2) || value2.ValueKind != JsonValueKind.Number || !value2.TryGetInt32(out var value3))
		{
			return fallback;
		}
		return value3;
	}

	private static IEnumerable<JsonElement> EnumerateObjects(JsonElement data)
	{
		if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("objects", out var value) || value.ValueKind != JsonValueKind.Array)
		{
			yield break;
		}
		foreach (JsonElement item in value.EnumerateArray())
		{
			yield return item;
		}
	}

	private static UnityCard? TryParseCard(JsonElement item)
	{
		string text = GetString(item, "name");
		if (string.IsNullOrWhiteSpace(text))
		{
			return null;
		}
		Match match = CardObjectNamePattern.Match(text);
		if (!match.Success)
		{
			return null;
		}
		string value = match.Groups["id"].Value;
		int zonePos = int.Parse(match.Groups["zonePos"].Value, CultureInfo.InvariantCulture);
		int playerId = int.Parse(match.Groups["player"].Value, CultureInfo.InvariantCulture);
		int instanceId = GetInt(item, "instanceId");
		return new UnityCard(match.Groups["name"].Value.Trim(), value, int.Parse(value, CultureInfo.InvariantCulture), match.Groups["cardId"].Value, match.Groups["zone"].Value, zonePos, playerId, GetString(item, "path") ?? "", instanceId, GetEntityBool(item, "isSpell"), GetEntityBool(item, "isBaconSpell"), GetEntityBool(item, "isMinion"), GetOptionalEntityBool(item, "hasResponse"), GetOptionalEntityBool(item, "isValidOption"), GetEntityString(item, "cardText"), GetEntityString(item, "playError"), GetEntityString(item, "playErrorParam"), GetEntityInt(item, "attack"), GetEntityInt(item, "health"), GetEntityBool(item, "frozen"), GetEntityInt(item, "techLevel"), GetEntityInt(item, "realTimeCost"));
	}

	private static int DetectLocalPlayerId(IReadOnlyList<UnityCard> cards)
	{
		int? num = ((IEnumerable<IGrouping<int, UnityCard>>)(from card in cards
			where IsLocalControl(card.CardId)
			group card by card.PlayerId into @group
			orderby @group.Count() descending
			select @group)).Select((Func<IGrouping<int, UnityCard>, int?>)((IGrouping<int, UnityCard> group) => group.Key)).FirstOrDefault();
		if (num.HasValue)
		{
			return num.Value;
		}
		int? num2 = ((IEnumerable<IGrouping<int, UnityCard>>)(from card in cards
			where IsUnityZone(card, "HAND") || IsUnityZone(card, "CHOICE")
			where IsHero(card.CardId)
			where !card.CardId.Contains("_PH", StringComparison.OrdinalIgnoreCase)
			group card by card.PlayerId into @group
			orderby @group.Count() descending
			select @group)).Select((Func<IGrouping<int, UnityCard>, int?>)((IGrouping<int, UnityCard> group) => group.Key)).FirstOrDefault();
		if (num2.HasValue)
		{
			return num2.Value;
		}
		return (from card in cards
			where IsUnityZone(card, "PLAY")
			where IsHero(card.CardId)
			where !card.CardId.Contains("_PH", StringComparison.OrdinalIgnoreCase)
			select card).Select((Func<UnityCard, int?>)((UnityCard card) => card.PlayerId)).FirstOrDefault().GetValueOrDefault();
	}

	private static int DetectShopPlayerId(IReadOnlyList<UnityCard> cards, int localPlayerId)
	{
		return cards.FirstOrDefault((UnityCard card) => card.CardId.StartsWith("TB_BaconShopBob", StringComparison.OrdinalIgnoreCase))?.PlayerId ?? ((IEnumerable<IGrouping<int, UnityCard>>)(from card in (from card in cards
				where card.PlayerId != localPlayerId
				where IsUnityZone(card, "PLAY")
				where card.ZonePos > 0
				select card).Where(IsGameplayCard)
			group card by card.PlayerId into @group
			orderby @group.Count() descending
			select @group)).Select((Func<IGrouping<int, UnityCard>, int?>)((IGrouping<int, UnityCard> group) => group.Key)).FirstOrDefault() ?? (-1);
	}

	private static UnityControls BuildControls(IReadOnlyList<UnityCard> cards, int localPlayerId)
	{
		UnityCard[] source = (from card in cards
			where card.PlayerId == localPlayerId
			where IsUnityZone(card, "PLAY")
			select card).ToArray();
		return new UnityControls(source.FirstOrDefault((UnityCard card) => card.CardId.Equals("TB_BaconShop_8p_Reroll_Button", StringComparison.OrdinalIgnoreCase)), source.FirstOrDefault((UnityCard card) => card.CardId.Equals("TB_BaconShopLockAll_Button", StringComparison.OrdinalIgnoreCase)), source.FirstOrDefault((UnityCard card) => card.CardId.StartsWith("TB_BaconShopTechUp", StringComparison.OrdinalIgnoreCase)), source.FirstOrDefault((UnityCard card) => card.CardId.Equals("TB_BaconShop_DragSell", StringComparison.OrdinalIgnoreCase)), source.FirstOrDefault((UnityCard card) => card.CardId.Equals("BG36_Button_DarkGift", StringComparison.OrdinalIgnoreCase)));
	}

	private static int GetControlCost(UnityCard? control)
	{
		if ((object)control == null || control.RealTimeCost <= 0)
		{
			return 0;
		}
		return Math.Clamp(control.RealTimeCost, 1, 10);
	}

	private static bool IsActionableControl(UnityCard? control)
	{
		if ((object)control != null && (control.HasResponse == true || control.IsValidOption == true))
		{
			if (!string.IsNullOrWhiteSpace(control.PlayError))
			{
				return control.PlayError.Equals("NONE", StringComparison.OrdinalIgnoreCase);
			}
			return true;
		}
		return false;
	}

	private static UnityCard? FindBuyOverlay(UnityCard shopCard, IReadOnlyList<UnityCard> buyOverlays, int shopIndex)
	{
		UnityCard unityCard = buyOverlays.FirstOrDefault((UnityCard overlay) => overlay.EntityNumber == shopCard.EntityNumber + 1);
		if ((object)unityCard != null)
		{
			return unityCard;
		}
		if (shopIndex < 0 || shopIndex >= buyOverlays.Count)
		{
			return null;
		}
		return buyOverlays[shopIndex];
	}

	private static BattlegroundsEntity ToEntity(UnityCard card, BattlegroundsZone zone, IReadOnlyDictionary<string, string>? extraTags = null, bool? isSpellOverride = null)
	{
		Dictionary<string, string> dictionary = BuildEntityTags(card);
		if (extraTags != null)
		{
			foreach (KeyValuePair<string, string> extraTag in extraTags)
			{
				dictionary[extraTag.Key] = extraTag.Value;
			}
		}
		bool isSpell = isSpellOverride ?? IsLikelySpell(card);
		return new BattlegroundsEntity
		{
			EntityId = card.EntityId,
			CardId = card.CardId,
			Name = card.Name,
			Zone = zone,
			Attack = Math.Max(0, card.Attack),
			Health = Math.Max(0, card.Health),
			TavernTier = Math.Max(1, card.TavernTier),
			Cost = ((card.RealTimeCost > 0) ? Math.Clamp(card.RealTimeCost, 0, 10) : 3),
			IsSpell = isSpell,
			Tags = dictionary
		};
	}

	private static Dictionary<string, string> BuildEntityTags(UnityCard card)
	{
		Dictionary<string, string> dictionary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
		{
			["source"] = "UnityBridge",
			["unity.path"] = card.Path,
			["unity.cardPath"] = card.Path,
			["unity.name"] = card.Name,
			["unity.cardId"] = card.CardId,
			["unity.entityId"] = card.EntityId,
			["unity.instanceId"] = card.InstanceId.ToString(CultureInfo.InvariantCulture),
			["unity.cardInstanceId"] = card.InstanceId.ToString(CultureInfo.InvariantCulture),
			["unity.cardObjectName"] = $"{card.Name} [id={card.EntityId} cardId={card.CardId} zone={card.UnityZone} zonePos={card.ZonePos} player={card.PlayerId}]",
			["unity.zone"] = card.UnityZone,
			["unity.zonePos"] = card.ZonePos.ToString(CultureInfo.InvariantCulture),
			["unity.playerId"] = card.PlayerId.ToString(CultureInfo.InvariantCulture)
		};
		if (card.HasResponse.HasValue)
		{
			dictionary["unity.hasResponse"] = card.HasResponse.Value.ToString();
		}
		if (card.IsValidOption.HasValue)
		{
			dictionary["unity.isValidOption"] = card.IsValidOption.Value.ToString();
		}
		dictionary["unity.frozen"] = card.Frozen.ToString();
		if (!string.IsNullOrWhiteSpace(card.CardText))
		{
			dictionary["unity.cardText"] = card.CardText;
		}
		if (!string.IsNullOrWhiteSpace(card.PlayError))
		{
			dictionary["unity.playError"] = card.PlayError;
		}
		if (!string.IsNullOrWhiteSpace(card.PlayErrorParam))
		{
			dictionary["unity.playErrorParam"] = card.PlayErrorParam;
		}
		return dictionary;
	}

	private static IReadOnlyDictionary<string, string> BuildBuyOverlayTags(UnityCard overlay)
	{
		return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
		{
			["unity.buyPath"] = overlay.Path,
			["unity.buyHoverTargetPath"] = BuildHoverTargetPath(overlay.Path),
			["unity.buyName"] = overlay.Name,
			["unity.buyInstanceId"] = overlay.InstanceId.ToString(CultureInfo.InvariantCulture),
			["unity.buyEntityId"] = overlay.EntityId,
			["unity.buyCardId"] = overlay.CardId
		};
	}

	private static IReadOnlyDictionary<string, string> BuildChoiceTags(string kind, int? count = null, int? index = null)
	{
		Dictionary<string, string> dictionary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["unity.choiceKind"] = kind };
		if (count.HasValue)
		{
			dictionary["unity.choiceCount"] = count.Value.ToString(CultureInfo.InvariantCulture);
		}
		if (index.HasValue)
		{
			dictionary["unity.choiceIndex"] = index.Value.ToString(CultureInfo.InvariantCulture);
		}
		return dictionary;
	}

	private static IReadOnlyDictionary<string, string> BuildLockedTags(string? reason = null)
	{
		Dictionary<string, string> dictionary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
		{
			["unity.locked"] = "true",
			["playable"] = "false"
		};
		if (!string.IsNullOrWhiteSpace(reason))
		{
			dictionary["unity.lockReason"] = reason;
		}
		return dictionary;
	}

	private static IReadOnlyDictionary<string, string>? BuildHandCardTags(UnityCard card, IReadOnlySet<string> lockedHandEntityIds, IReadOnlyDictionary<string, BattlegroundsOptionTargetInfo> optionTargetInfo)
	{
		Dictionary<string, string> dictionary = null;
		bool flag = optionTargetInfo.ContainsKey(card.EntityId);
		if (lockedHandEntityIds.Contains(card.EntityId))
		{
			dictionary = new Dictionary<string, string>(BuildLockedTags("lock-overlay"), StringComparer.OrdinalIgnoreCase);
		}
		if (optionTargetInfo.TryGetValue(card.EntityId, out BattlegroundsOptionTargetInfo value))
		{
			if (dictionary == null)
			{
				dictionary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			}
			if (flag)
			{
				dictionary["unity.currentNativeOption"] = bool.TrueString;
			}
			dictionary["unity.requiresTarget"] = value.RequiresTarget.ToString();
			dictionary["unity.validTargetEntityIds"] = string.Join(',', value.ValidTargetEntityIds);
			if (value.SubOptionIndex >= 0)
			{
				dictionary["unity.subOptionIndex"] = value.SubOptionIndex.ToString(CultureInfo.InvariantCulture);
				dictionary["unity.subOptionEntityId"] = value.SubOptionEntityId.ToString(CultureInfo.InvariantCulture);
				dictionary["unity.subOptionCardId"] = value.SubOptionCardId;
				dictionary["unity.subOptionPosition"] = value.SubOptionPosition.ToString(CultureInfo.InvariantCulture);
			}
		}
		return dictionary;
	}

	private static IReadOnlyDictionary<string, BattlegroundsOptionTargetInfo> ReadBattlegroundsOptionTargetInfo(JsonElement data)
	{
		Dictionary<string, BattlegroundsOptionTargetInfo> dictionary = new Dictionary<string, BattlegroundsOptionTargetInfo>(StringComparer.OrdinalIgnoreCase);
		if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("battlegroundsOptionTargets", out var value) || value.ValueKind != JsonValueKind.Array)
		{
			return dictionary;
		}
		foreach (JsonElement item in value.EnumerateArray())
		{
			int num = GetInt(item, "sourceEntityId");
			if (num <= 0)
			{
				continue;
			}
			HashSet<string> hashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			if (item.TryGetProperty("validTargetEntityIds", out var value2) && value2.ValueKind == JsonValueKind.Array)
			{
				foreach (JsonElement item2 in value2.EnumerateArray())
				{
					if (item2.ValueKind == JsonValueKind.Number && item2.TryGetInt32(out var value3) && value3 > 0)
					{
						hashSet.Add(value3.ToString(CultureInfo.InvariantCulture));
					}
				}
			}
			string key = num.ToString(CultureInfo.InvariantCulture);
			int num2 = GetInt(item, "subOptionIndex", -1);
			int subOptionEntityId = GetInt(item, "subOptionEntityId");
			string subOptionCardId = GetString(item, "subOptionCardId") ?? "";
			int subOptionPosition = GetInt(item, "subOptionPosition");
			string text = GetString(item, "sourceCardId") ?? "";
			string text2 = GetString(item, "sourceZone") ?? "";
			bool flag = GetBool(item, "isHeroPower");
			if (dictionary.TryGetValue(key, out var value4))
			{
				hashSet.UnionWith(value4.ValidTargetEntityIds);
				if (num2 < 0 && value4.SubOptionIndex >= 0)
				{
					num2 = value4.SubOptionIndex;
					subOptionEntityId = value4.SubOptionEntityId;
					subOptionCardId = value4.SubOptionCardId;
					subOptionPosition = value4.SubOptionPosition;
				}
				if (string.IsNullOrWhiteSpace(text))
				{
					text = value4.SourceCardId;
				}
				if (string.IsNullOrWhiteSpace(text2))
				{
					text2 = value4.SourceZone;
				}
				flag |= value4.IsHeroPower;
			}
			dictionary[key] = new BattlegroundsOptionTargetInfo(GetBool(item, "requiresTarget") || hashSet.Count > 0, hashSet, text, text2, flag, num2, subOptionEntityId, subOptionCardId, subOptionPosition);
		}
		return dictionary;
	}

	private static bool IsNativeControlOptionAvailable(IReadOnlyDictionary<string, string> tags, string controlName)
	{
		string value;
		bool result = default;
		string value2;
		bool result2 = default;
		return (((tags.TryGetValue("unity.nativeOptionSnapshotAvailable", out value) && bool.TryParse(value, out result)) & result) && tags.TryGetValue("unity." + controlName + "OptionAvailable", out value2) && bool.TryParse(value2, out result2)) & result2;
	}

	private static void AddBattlegroundsNativeOptionTags(IDictionary<string, string> tags, IReadOnlyDictionary<string, BattlegroundsOptionTargetInfo> options, UnityControls controls)
	{
		tags["unity.nativeOptionSnapshotAvailable"] = bool.TrueString;
		AddControlOptionAvailability(tags, "refresh", controls.Refresh, options);
		AddControlOptionAvailability(tags, "freeze", controls.Freeze, options);
		AddControlOptionAvailability(tags, "upgrade", controls.Upgrade, options);
		AddControlOptionAvailability(tags, "dragSell", controls.DragSell, options);
		AddControlOptionAvailability(tags, "darkGift", controls.DarkGift, options);
		KeyValuePair<string, BattlegroundsOptionTargetInfo> keyValuePair = options.Where((KeyValuePair<string, BattlegroundsOptionTargetInfo> item) => item.Value.IsHeroPower).OrderBy((KeyValuePair<string, BattlegroundsOptionTargetInfo> item) => item.Key, StringComparer.Ordinal).FirstOrDefault();
		if (!string.IsNullOrWhiteSpace(keyValuePair.Key))
		{
			tags["unity.heroPowerOptionAvailable"] = bool.TrueString;
			tags["unity.heroPowerOptionEntityId"] = keyValuePair.Key;
			tags["unity.heroPowerOptionCardId"] = keyValuePair.Value.SourceCardId;
			tags["unity.heroPowerRequiresTarget"] = keyValuePair.Value.RequiresTarget.ToString();
			tags["unity.heroPowerTargetEntityIds"] = string.Join(',', keyValuePair.Value.ValidTargetEntityIds.OrderBy((string value) => value, StringComparer.Ordinal));
		}
	}

	private static void AddControlOptionAvailability(IDictionary<string, string> tags, string key, UnityCard? control, IReadOnlyDictionary<string, BattlegroundsOptionTargetInfo> options)
	{
		tags["unity." + key + "OptionAvailable"] = ((object)control != null && options.ContainsKey(control.EntityId)).ToString();
	}

	private static IReadOnlyDictionary<string, string> BuildStateTags(int localPlayerId, int shopPlayerId, UnityControls controls, int cardCount, int buyOverlayCount)
	{
		Dictionary<string, string> dictionary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
		{
			["source"] = "UnityBridge",
			["localPlayerId"] = localPlayerId.ToString(CultureInfo.InvariantCulture),
			["shopPlayerId"] = shopPlayerId.ToString(CultureInfo.InvariantCulture),
			["unity.cardCount"] = cardCount.ToString(CultureInfo.InvariantCulture),
			["unity.buyOverlayCount"] = buyOverlayCount.ToString(CultureInfo.InvariantCulture)
		};
		AddControl(dictionary, "refresh", controls.Refresh);
		AddControl(dictionary, "freeze", controls.Freeze);
		AddControl(dictionary, "upgrade", controls.Upgrade);
		AddControl(dictionary, "dragSell", controls.DragSell);
		AddControl(dictionary, "darkGift", controls.DarkGift);
		return dictionary;
	}

	private static void AddControl(IDictionary<string, string> tags, string key, UnityCard? card)
	{
		if ((object)card != null)
		{
			tags["unity." + key + "Path"] = card.Path;
			if (key.Equals("dragSell", StringComparison.OrdinalIgnoreCase))
			{
				tags["unity." + key + "HoverTargetPath"] = BuildHoverTargetPath(card.Path);
			}
			tags["unity." + key + "EntityId"] = card.EntityId;
			tags["unity." + key + "InstanceId"] = card.InstanceId.ToString(CultureInfo.InvariantCulture);
			tags["unity." + key + "CardId"] = card.CardId;
			tags["unity." + key + "ZonePos"] = card.ZonePos.ToString(CultureInfo.InvariantCulture);
			tags["unity." + key + "Cost"] = card.RealTimeCost.ToString(CultureInfo.InvariantCulture);
		}
	}

	private static string BuildHoverTargetPath(string rootPath)
	{
		if (!rootPath.EndsWith("/Card_Play_MoveMinionHoverTarget(Clone)", StringComparison.OrdinalIgnoreCase))
		{
			return rootPath + "/Card_Play_MoveMinionHoverTarget(Clone)";
		}
		return rootPath;
	}

	private static bool IsGameplayCard(UnityCard card)
	{
		if (!IsLocalControl(card.CardId) && !IsBuyOverlay(card.CardId) && (!IsHero(card.CardId) || card.IsMinion) && !card.CardId.StartsWith("TB_BaconShopBob", StringComparison.OrdinalIgnoreCase) && !card.CardId.Contains("FXWatcher", StringComparison.OrdinalIgnoreCase) && !card.CardId.Contains("PlayerE", StringComparison.OrdinalIgnoreCase) && !card.CardId.Contains("CheckTriple", StringComparison.OrdinalIgnoreCase) && !card.CardId.Contains("Checke", StringComparison.OrdinalIgnoreCase))
		{
			return !card.Name.EndsWith("[DNT]", StringComparison.OrdinalIgnoreCase);
		}
		return false;
	}

	private static bool IsDiscoverCandidate(UnityCard card, bool hasChoicePrompt)
	{
		if (IsLocalControl(card.CardId) || IsBuyOverlay(card.CardId) || card.CardId.StartsWith("TB_BaconShopBob", StringComparison.OrdinalIgnoreCase) || card.CardId.Contains("_PH", StringComparison.OrdinalIgnoreCase) || card.CardId.Contains("FXWatcher", StringComparison.OrdinalIgnoreCase) || card.CardId.Contains("CheckTriple", StringComparison.OrdinalIgnoreCase) || card.Name.EndsWith("[DNT]", StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}
		if (IsHero(card.CardId))
		{
			return true;
		}
		if (!hasChoicePrompt)
		{
			return IsUnityZone(card, "CHOICE");
		}
		return true;
	}

	private static bool IsStandardChoiceZone(UnityCard card, bool hasStandardChoicePrompt)
	{
		if (hasStandardChoicePrompt)
		{
			if (!IsUnityZone(card, "SETASIDE"))
			{
				return IsUnityZone(card, "CHOICE");
			}
			return true;
		}
		if (!IsUnityZone(card, "HAND"))
		{
			return IsUnityZone(card, "CHOICE");
		}
		return true;
	}

	private static bool IsStandardChoiceCandidate(UnityCard card, bool hasChoicePrompt, bool hasStandardChoicePrompt, bool allowKerriganHeroPrefixedCandidate = false)
	{
		if (!IsDiscoverCandidate(card, hasChoicePrompt))
		{
			return false;
		}
		if (!hasStandardChoicePrompt)
		{
			return true;
		}
		if (IsHero(card.CardId) && (!allowKerriganHeroPrefixedCandidate || !IsKerriganTurnStartChoice(card.CardId)))
		{
			return false;
		}
		if (IsUnityZone(card, "SETASIDE"))
		{
			if (card.ZonePos > 0)
			{
				return card.ZonePos <= 8;
			}
			return true;
		}
		return IsUnityZone(card, "CHOICE");
	}

	private static bool IsKerriganTurnStartChoice(string? cardId)
	{
		if (!string.IsNullOrWhiteSpace(cardId))
		{
			return cardId.StartsWith("BG31_HERO_811t", StringComparison.OrdinalIgnoreCase);
		}
		return false;
	}

	private static bool ShouldReserveForTrinketChoice(UnityCard card, bool hasTrinketChoicePrompt)
	{
		if (hasTrinketChoicePrompt)
		{
			return IsTrinketChoiceCandidate(card);
		}
		return false;
	}

	private static bool IsTrinketChoiceCandidate(UnityCard card)
	{
		if (!card.CardId.Contains("MagicItem", StringComparison.OrdinalIgnoreCase) && !card.CardId.Contains("Trinket", StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}
		if (card.ZonePos <= 0 && !IsUnityZone(card, "SETASIDE"))
		{
			return false;
		}
		if (IsLocalControl(card.CardId) || IsBuyOverlay(card.CardId) || IsHero(card.CardId) || card.CardId.StartsWith("TB_BaconShopBob", StringComparison.OrdinalIgnoreCase) || card.CardId.Contains("_PH", StringComparison.OrdinalIgnoreCase) || card.CardId.Contains("FXWatcher", StringComparison.OrdinalIgnoreCase) || card.CardId.Contains("CheckTriple", StringComparison.OrdinalIgnoreCase) || card.Name.EndsWith("[DNT]", StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}
		if (card.IsMinion || card.Attack > 0 || card.Health > 0)
		{
			return false;
		}
		return true;
	}

	private static bool IsLocalControl(string cardId)
	{
		if (!cardId.Equals("TB_BaconShop_8p_Reroll_Button", StringComparison.OrdinalIgnoreCase) && !cardId.Equals("TB_BaconShopLockAll_Button", StringComparison.OrdinalIgnoreCase) && !cardId.StartsWith("TB_BaconShopTechUp", StringComparison.OrdinalIgnoreCase) && !cardId.Equals("TB_BaconShop_DragSell", StringComparison.OrdinalIgnoreCase))
		{
			return cardId.Equals("BG36_Button_DarkGift", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private static bool IsBuyOverlay(string cardId)
	{
		if (!cardId.Equals("TB_BaconShop_DragBuy", StringComparison.OrdinalIgnoreCase))
		{
			return cardId.Equals("TB_BaconShop_DragBuy_Spell", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private static bool IsHero(string cardId)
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

	private static bool IsLikelySpell(UnityCard card)
	{
		if (!card.IsSpell && !card.IsBaconSpell && !card.CardId.Contains("MagicItem", StringComparison.OrdinalIgnoreCase) && !card.CardId.Contains("_Spell", StringComparison.OrdinalIgnoreCase))
		{
			return card.CardId.EndsWith("Spell", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private static bool IsUnityZone(UnityCard card, string zone)
	{
		return string.Equals(card.UnityZone, zone, StringComparison.OrdinalIgnoreCase);
	}

	private static int EstimateUpgradeCost(int tavernTier)
	{
		if (tavernTier > 1)
		{
			return tavernTier switch
			{
				2 => 7, 
				3 => 8, 
				4 => 9, 
				_ => 10, 
			};
		}
		return 5;
	}

	private static int ParseFirstNumber(string text)
	{
		Match match = Regex.Match(text ?? "", "\\d+");
		if (!match.Success || !int.TryParse(match.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
		{
			return 0;
		}
		return result;
	}

	private static string? GetString(JsonElement item, string property)
	{
		if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String)
		{
			return null;
		}
		return value.GetString();
	}

	private static int GetInt(JsonElement item, string property, int fallback = 0)
	{
		if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var value2))
		{
			return fallback;
		}
		return value2;
	}

	private static bool GetEntityBool(JsonElement item, string property)
	{
		if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("entity", out var value) || value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(property, out var value2))
		{
			return false;
		}
		bool result;
		return value2.ValueKind switch
		{
			JsonValueKind.True => true, 
			JsonValueKind.String => bool.TryParse(value2.GetString(), out result) & result, 
			_ => false, 
		};
	}

	private static bool? GetOptionalEntityBool(JsonElement item, string property)
	{
		if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("entity", out var value) || value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(property, out var value2))
		{
			return null;
		}
		switch (value2.ValueKind)
		{
		case JsonValueKind.True:
			return true;
		case JsonValueKind.False:
			return false;
		case JsonValueKind.String:
		{
			if (bool.TryParse(value2.GetString(), out var result))
			{
				return result;
			}
			break;
		}
		}
		return null;
	}

	private static string? GetEntityString(JsonElement item, string property)
	{
		if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("entity", out var value) || value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(property, out var value2))
		{
			return null;
		}
		return value2.ValueKind switch
		{
			JsonValueKind.String => value2.GetString(), 
			JsonValueKind.Number => value2.ToString(), 
			JsonValueKind.True => bool.TrueString, 
			JsonValueKind.False => bool.FalseString, 
			_ => null, 
		};
	}

	private static int GetEntityInt(JsonElement item, string property)
	{
		if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("entity", out var value) || value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(property, out var value2))
		{
			return 0;
		}
		if (value2.ValueKind == JsonValueKind.Number && value2.TryGetInt32(out var value3))
		{
			return value3;
		}
		if (value2.ValueKind != JsonValueKind.String || !int.TryParse(value2.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
		{
			return 0;
		}
		return result;
	}
}
