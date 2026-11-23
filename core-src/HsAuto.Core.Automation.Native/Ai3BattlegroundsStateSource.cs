using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Models;

namespace HsAuto.Core.Automation.Native;

internal sealed class Ai3BattlegroundsStateSource : IAsyncDisposable
{
	private readonly bool _includeDuos;

	private NativeBattlegroundsFrame? _frame;

	private CancellationTokenSource? _stop;

	private Task? _worker;

	private string _error = "等待跨进程战棋对象";

	private string _optionEpoch = "";

	private int? _localTriplesAtOptions;

	private int _localChoiceId;

	private readonly Dictionary<int, (string CardId, string Name)> _knownEntityNames = new Dictionary<int, (string, string)>();

	internal bool IncludesDuos => _includeDuos;

	internal NeteasePowerLogStateTracker History { get; }

	internal IReadOnlyDictionary<string, IReadOnlyDictionary<int, string>> EnumTypes { get; set; } = new Dictionary<string, IReadOnlyDictionary<int, string>>();

	public NativeBattlegroundsFrame? LatestFrame => Volatile.Read(in _frame);

	public event Action<string>? Log;

	public event Action<NativeBattlegroundsFrame>? FrameObserved;

	public Ai3BattlegroundsStateSource(bool includeDuos = false)
	{
		_includeDuos = includeDuos;
		History = new NeteasePowerLogStateTracker(preferLocalChoiceHeaderWithoutController: true, boxNativeOrder: false, omitEmptyDeckPops: false, arenaEntityGroups: false, deferInferredPlayerTag: false, preserveRewindPlayerTags: false, captureBattlegroundsBoundaries: true, freezePlayedCardIdsAtFirstBlockEnd: false, applyDormantCachedTags: false, deferInferredPlayerTagBatch: false, includeSecretParentAttachments: false, includeDuos);
	}

	internal string EnumName(string type, int value)
	{
		if (!EnumTypes.TryGetValue(type, out IReadOnlyDictionary<int, string> value2))
		{
			throw new NeteaseSnapshotRefreshRequiredException("AI3.0双人等待游戏原生枚举。");
		}
		return value2.GetValueOrDefault(value, value.ToString(CultureInfo.InvariantCulture));
	}

	public async Task InitializeAsync(int processId, CancellationToken token)
	{
		using Process process = Process.GetProcessById(processId);
		string directoryName = Path.GetDirectoryName(process.MainModule.FileName);
		NativeEnumCatalog enums = new NativeEnumCatalog(Path.Combine(directoryName, "Hearthstone_Data", "Managed"));
		EnumTypes = enums.Types;
		HearthstoneNativeReader reader = new HearthstoneNativeReader(processId, battlegrounds: true);
		try
		{
			string sessionDirectory = reader.ReadLogSessionDirectory() ?? throw new InvalidOperationException("超强AI3.0 等待本账号原生日志目录。");
			string path = HearthstoneNativeReader.BindPowerLogPath(directoryName, sessionDirectory);
			await History.InitializeBoundAsync(processId, "", path, token).ConfigureAwait(continueOnCapturedContext: false);
			Log?.Invoke("超强AI3.0 已绑定跨进程对象及本客户端 Power.log：" + path);
		}
		catch
		{
			reader.Dispose();
			throw;
		}
		_stop = CancellationTokenSource.CreateLinkedTokenSource(token);
		_worker = Task.Run(async () =>
		{
			using (reader)
			{
				using PeriodicTimer timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100.0));
				try
				{
					DateTimeOffset lastMetadataRefresh = DateTimeOffset.MinValue;
					while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(continueOnCapturedContext: false))
					{
						try
						{
							NativeBattlegroundsFrame nativeBattlegroundsFrame = reader.ReadBattlegrounds(_includeDuos);
							if ((object)nativeBattlegroundsFrame != null)
							{
								nativeBattlegroundsFrame = nativeBattlegroundsFrame with
								{
									OptionErrors = (nativeBattlegroundsFrame.Inputs.Options?.Options ?? Array.Empty<NativeOption>()).Select((NativeOption o) => o.Main.Error).Distinct().ToDictionary((int e) => e, (int e) => enums.Name("PlayErrors.ErrorType", e))
								};
							}
							if ((object)nativeBattlegroundsFrame != null)
							{
								nativeBattlegroundsFrame = ObserveOptionMetadata(nativeBattlegroundsFrame);
							}
							NativePlayer nativePlayer = nativeBattlegroundsFrame?.Inputs.Players.SingleOrDefault((NativePlayer p) => p.Local);
							if ((object)nativePlayer != null)
							{
								History.SetAuthoritativeLocalPlayerId(nativePlayer.Id);
							}
							Volatile.Write(ref _frame, nativeBattlegroundsFrame);
							Volatile.Write(ref _error, "");
							if ((object)nativeBattlegroundsFrame != null)
							{
								FrameObserved?.Invoke(nativeBattlegroundsFrame);
							}
						}
						catch (Exception ex) when ((ex is IOException || ex is InvalidOperationException || ex is InvalidDataException) ? true : false)
						{
							Volatile.Write(ref _frame, null);
							if (ex.Message != _error)
							{
								Log?.Invoke("超强AI3.0 原生采集等待：" + ex.Message);
							}
							Volatile.Write(ref _error, ex.Message);
							if (ex.Message == "目标炉石已退出。")
							{
								break;
							}
							if (ex.Message.StartsWith("Mono type is not initialized:", StringComparison.Ordinal) && DateTimeOffset.UtcNow - lastMetadataRefresh > TimeSpan.FromSeconds(5.0))
							{
								reader.Runtime.RefreshClasses();
								lastMetadataRefresh = DateTimeOffset.UtcNow;
							}
						}
						catch (Exception ex2)
						{
							Volatile.Write(ref _frame, null);
							Volatile.Write(ref _error, ex2.GetType().Name + ": " + ex2.Message);
							Log?.Invoke("超强AI3.0 原生布局未验证，停止推荐：" + _error);
							break;
						}
					}
				}
				catch (OperationCanceledException) when (_stop.IsCancellationRequested)
				{
				}
			}
		}, CancellationToken.None);
	}

	public (BattlegroundsGameState State, NeteaseBattlegroundsPowerSnapshot Power, NativeBattlegroundsFrame Frame) GetSnapshot(bool finalStationOnly = false)
	{
		NativeBattlegroundsFrame latestFrame = LatestFrame;
		if ((object)latestFrame == null || DateTimeOffset.UtcNow - latestFrame.Inputs.CapturedAt > TimeSpan.FromSeconds(2.0))
		{
			throw new NeteaseSnapshotRefreshRequiredException("超强AI3.0 等待原生战棋采集：" + Volatile.Read(in _error));
		}
		return ProjectSnapshot(latestFrame, History.GetBattlegroundsSnapshot(), finalStationOnly);
	}

	internal NativeBattlegroundsFrame ObserveOptionMetadata(NativeBattlegroundsFrame frame)
	{
		if (_optionEpoch != frame.Inputs.Epoch)
		{
			_optionEpoch = frame.Inputs.Epoch;
			_localTriplesAtOptions = null;
			_localChoiceId = 0;
			_knownEntityNames.Clear();
		}
		Dictionary<int, string> dictionary = null;
		NativeEntity[] entities = frame.Entities;
		foreach (NativeEntity nativeEntity in entities)
		{
			if (string.IsNullOrWhiteSpace(nativeEntity.CardId))
			{
				continue;
			}
			(string, string) value2;
			if (frame.Names.TryGetValue(nativeEntity.Id, out string value) && !string.IsNullOrWhiteSpace(value) && !value.StartsWith("UNKNOWN ENTITY", StringComparison.Ordinal))
			{
				_knownEntityNames[nativeEntity.Id] = (nativeEntity.CardId, value);
			}
			else if (_knownEntityNames.TryGetValue(nativeEntity.Id, out value2) && value2.Item1 == nativeEntity.CardId)
			{
				if (dictionary == null)
				{
					dictionary = new Dictionary<int, string>(frame.Names);
				}
				dictionary[nativeEntity.Id] = value2.Item2;
			}
		}
		if (_knownEntityNames.Count > 20000)
		{
			throw new InvalidDataException("超强AI3.0 原生名称记录超出边界。");
		}
		if (dictionary != null)
		{
			frame = frame with
			{
				Names = dictionary
			};
		}
		int localId = frame.Inputs.Players.FirstOrDefault((NativePlayer p) => p.Local)?.Id ?? 0;
		NativeChoice nativeChoice = frame.Inputs.Choices.FirstOrDefault((NativeChoice c) => c.PlayerId == localId && c.Entities.Length != 0);
		bool flag = (object)nativeChoice != null && nativeChoice.Id > 0 && nativeChoice.Id != _localChoiceId;
		if (flag)
		{
			_localChoiceId = nativeChoice.Id;
		}
		if (((object)frame.Inputs.Options != null) | flag)
		{
			_localTriplesAtOptions = frame.Entities.FirstOrDefault((NativeEntity e) => e.Tags.GetValueOrDefault(202) == 3 && e.Tags.GetValueOrDefault(30) == localId)?.Tags.GetValueOrDefault(1447);
		}
		return frame with
		{
			LocalTriplesAtOptions = _localTriplesAtOptions
		};
	}

	internal static (BattlegroundsGameState State, NeteaseBattlegroundsPowerSnapshot Power, NativeBattlegroundsFrame Frame) ProjectSnapshot(NativeBattlegroundsFrame frame, NeteaseBattlegroundsPowerSnapshot power, bool finalStationOnly = false)
	{
		NativePlayer local = frame.Inputs.Players.SingleOrDefault((NativePlayer p) => p.Local) ?? throw new NeteaseSnapshotRefreshRequiredException("超强AI3.0 无法确认本方原生玩家。");
		if (power.LocalPlayerId != local.Id)
		{
			throw new NeteaseSnapshotRefreshRequiredException("超强AI3.0 日志与原生玩家尚未一致。");
		}
		if (power.OptionEntityNames != null)
		{
			NativeOptions options = frame.Inputs.Options;
			if ((object)options != null && power.OptionsPacketId != options.Id)
			{
				throw new NeteaseSnapshotRefreshRequiredException("超强AI3.0 等待日志与原生选项包一致。");
			}
		}
		Dictionary<int, Dictionary<string, object>> entities = power.Entities.ToDictionary((Dictionary<string, object> e) => Number(e, "ENTITY_ID"));
		Dictionary<string, object> game = power.Entities.Single((Dictionary<string, object> e) => Text(e, "CARDTYPE") == "GAME");
		int num = Number(game, "TURN");
		NativeEntity? nativeEntity = frame.Entities.FirstOrDefault((NativeEntity e) => e.Id == Number(game, "ENTITY_ID"));
		if ((object)nativeEntity == null || nativeEntity.Tags.GetValueOrDefault(20) != num)
		{
			throw new NeteaseSnapshotRefreshRequiredException("超强AI3.0 等待原生与日志回合同步。");
		}
		Dictionary<string, object> entity = power.Entities.Single((Dictionary<string, object> e) => Text(e, "CARDTYPE") == "PLAYER" && Number(e, "CONTROLLER") == power.LocalController);
		Dictionary<string, object> valueOrDefault = entities.GetValueOrDefault(Number(entity, "HERO_ENTITY"));
		NativeChoice nativeChoice = frame.Inputs.Choices.SingleOrDefault((NativeChoice c) => c.PlayerId == local.Id);
		int num2;
		if ((object)nativeChoice != null)
		{
			int[] entities2 = nativeChoice.Entities;
			if (entities2 != null && entities2.Length > 0)
			{
				num2 = ((power.ChoiceId == nativeChoice.Id) ? 1 : 0);
				goto IL_0203;
			}
		}
		num2 = 0;
		goto IL_0203;
		IL_0203:
		bool flag = (byte)num2 != 0;
		if (power.ChoiceId > 0 && !flag)
		{
			throw new NeteaseSnapshotRefreshRequiredException("超强AI3.0 等待日志选择包与原生选择对象一致。");
		}
		Dictionary<int, NativeOption> valid = (from o in frame.Inputs.Options?.Options ?? Array.Empty<NativeOption>()
			where o.Main.Error == 0 && o.Main.EntityId > 0 && o.Main.PowerKeyword != 3178 && (!entities.TryGetValue(o.Main.EntityId, out var value2) || Text(value2, "ZONE") != "PLAY" || Text(value2, "CARDTYPE") != "MINION" || o.Main.PowerKeyword == 4089)
			group o by o.Main.EntityId).ToDictionary((IGrouping<int, NativeOption> g) => g.Key, (IGrouping<int, NativeOption> g) => g.First());
		Dictionary<int, NativeEntity> allNative = frame.Entities.ToDictionary((NativeEntity e) => e.Id);
		NativeEntity nativeEntity2 = (frame.Inputs.Options?.Options ?? Array.Empty<NativeOption>()).Select((NativeOption o) => allNative.GetValueOrDefault(o.Main.EntityId)).LastOrDefault((NativeEntity e) => e?.CardId == "TB_BaconShop_DragBuy");
		Dictionary<string, string> dictionary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
		{
			["source"] = "NativeBattlegrounds+Power.log",
			["hsauto.ai3"] = "True",
			["localPlayerId"] = local.Id.ToString(CultureInfo.InvariantCulture),
			["netease.availableRaces"] = string.Join(',', frame.Races),
			["netease.rerollBalance"] = frame.RerollBalance.ToString(CultureInfo.InvariantCulture),
			["netease.heroChoiceNames"] = JsonSerializer.Serialize(frame.Names),
			["unity.nativeOptionSnapshotAvailable"] = "True",
			["unity.buyTargetSnapshotAvailable"] = "True",
			["unity.optionsPacketId"] = (frame.Inputs.Options?.Id ?? 0).ToString(CultureInfo.InvariantCulture),
			["unity.optionsPacketAvailable"] = ((object)frame.Inputs.Options != null).ToString(),
			["unity.optionsPacketCount"] = (frame.Inputs.Options?.Options.Length ?? 0).ToString(CultureInfo.InvariantCulture)
		};
		if ((object)nativeEntity2 != null)
		{
			dictionary["native.buyCost"] = ControlCostValue(nativeEntity2)?.ToString(CultureInfo.InvariantCulture) ?? "null";
		}
		NativeEntity[] entities3 = frame.Entities;
		foreach (NativeEntity nativeEntity3 in entities3)
		{
			string text = Control(nativeEntity3.CardId);
			if (text != null)
			{
				string text2 = "unity." + text;
				dictionary[text2 + "EntityId"] = nativeEntity3.Id.ToString(CultureInfo.InvariantCulture);
				dictionary[text2 + "CardId"] = nativeEntity3.CardId;
				int num4 = ControlCost(nativeEntity3);
				dictionary[text2 + "Cost"] = num4.ToString(CultureInfo.InvariantCulture);
				dictionary[text2 + "OptionAvailable"] = valid.ContainsKey(nativeEntity3.Id).ToString();
			}
		}
		HashSet<int> buyTargets = new HashSet<int>();
		Dictionary<int, NativeEntity> buyControls = new Dictionary<int, NativeEntity>();
		foreach (NativeOption value4 in valid.Values)
		{
			if (!allNative.TryGetValue(value4.Main.EntityId, out var value))
			{
				continue;
			}
			if (value.CardId.StartsWith("TB_BaconShop_DragBuy", StringComparison.Ordinal))
			{
				foreach (NativeTarget item in value4.Main.Targets.Where((NativeTarget t) => t.Error == 0))
				{
					buyTargets.Add(item.Id);
					buyControls.TryAdd(item.Id, value);
				}
			}
			if (value.Tags.GetValueOrDefault(202) == 10 && value.Tags.GetValueOrDefault(50) == power.LocalController)
			{
				dictionary["unity.heroPowerOptionAvailable"] = "True";
				dictionary["unity.heroPowerOptionEntityId"] = value.Id.ToString(CultureInfo.InvariantCulture);
				dictionary["unity.heroPowerOptionCardId"] = value.CardId;
				dictionary["unity.heroPowerTargetEntityIds"] = string.Join(',', from t in value4.Main.Targets
					where t.Error == 0
					select t.Id);
			}
		}
		dictionary["unity.buyTargetEntityIds"] = string.Join(',', buyTargets);
		HashSet<int> boardIds = frame.Zones.Where((NativeBattlegroundsZone z) => z.Side == 1 && z.Zone == 1).SelectMany((NativeBattlegroundsZone z) => z.EntityIds).ToHashSet();
		HashSet<int> handIds = frame.Zones.Where((NativeBattlegroundsZone z) => z.Side == 1 && z.Zone == 3).SelectMany((NativeBattlegroundsZone z) => z.EntityIds).ToHashSet();
		HashSet<int> shopIds = frame.Zones.Where((NativeBattlegroundsZone z) => z.Side == 2 && z.Zone == 1).SelectMany((NativeBattlegroundsZone z) => z.EntityIds).ToHashSet();
		if (finalStationOnly)
		{
			if ((((object)frame.Inputs.Options == null) | flag) || num % 2 == 0)
			{
				throw new NeteaseSnapshotRefreshRequiredException("超强AI3.0 最终站位等待本回合原生选项就绪。");
			}
			NativePlayer shopPlayer = frame.Inputs.Players.SingleOrDefault((NativePlayer p) => p.Side == 2 && !p.Local) ?? throw new NeteaseSnapshotRefreshRequiredException("超强AI3.0 最终站位无法确认酒馆归属。");
			handIds = (from e in power.Entities
				where Text(e, "ZONE") == "HAND" && Number(e, "CONTROLLER") == local.Id && Number(e, "ZONE_POSITION") > 0
				select Number(e, "ENTITY_ID")).ToHashSet();
			shopIds = (from e in power.Entities
				where Text(e, "ZONE") == "PLAY" && Number(e, "CONTROLLER") == shopPlayer.Id && Number(e, "ZONE_POSITION") > 0
				select Number(e, "ENTITY_ID")).ToHashSet();
			dictionary["native.finalStationLogZones"] = "True";
		}
		BattlegroundsEntity[] board = (from e in power.Entities
			where boardIds.Contains(Number(e, "ENTITY_ID")) && Text(e, "CARDTYPE") == "MINION"
			orderby Number(e, "ZONE_POSITION")
			select Project(e, BattlegroundsZone.Board)).ToArray();
		BattlegroundsEntity[] hand = (from e in power.Entities.Where((Dictionary<string, object> e) =>
			{
				bool flag2 = handIds.Contains(Number(e, "ENTITY_ID"));
				if (flag2)
				{
					bool flag3;
					switch (Text(e, "CARDTYPE"))
					{
					case "MINION":
					case "SPELL":
					case "BATTLEGROUND_SPELL":
						flag3 = true;
						break;
					default:
						flag3 = false;
						break;
					}
					flag2 = flag3;
				}
				return flag2;
			})
			orderby Number(e, "ZONE_POSITION")
			select Project(e, BattlegroundsZone.Hand)).ToArray();
		BattlegroundsEntity[] array = (from e in power.Entities.Where((Dictionary<string, object> e) =>
			{
				bool flag2 = shopIds.Contains(Number(e, "ENTITY_ID"));
				if (flag2)
				{
					bool flag3;
					switch (Text(e, "CARDTYPE"))
					{
					case "MINION":
					case "SPELL":
					case "BATTLEGROUND_SPELL":
						flag3 = true;
						break;
					default:
						flag3 = false;
						break;
					}
					flag2 = flag3;
				}
				return flag2;
			})
			orderby Number(e, "ZONE_POSITION")
			select Project(e, BattlegroundsZone.Shop)).ToArray();
		BattlegroundsEntity[] array2 = (flag ? (from id in nativeChoice.Entities.Where(entities.ContainsKey)
			select entities[id] into e
			orderby Number(e, "ZONE_POSITION")
			select Project(e, BattlegroundsZone.Discover)).ToArray() : Array.Empty<BattlegroundsEntity>());
		if (array2.Any((BattlegroundsEntity c) => string.IsNullOrWhiteSpace(c.Name)))
		{
			throw new NeteaseSnapshotRefreshRequiredException("超强AI3.0 等待原生选项名称初始化。");
		}
		if (frame.Races.Length == 0)
		{
			throw new NeteaseSnapshotRefreshRequiredException("超强AI3.0 等待本局可用种族。");
		}
		dictionary["unity.buyMinionTargetEntityIds"] = string.Join(',', from c in array
			where !c.IsSpell && buyTargets.Contains(int.Parse(c.EntityId))
			select c.EntityId);
		dictionary["unity.buySpecialTargetEntityIds"] = string.Join(',', from c in array
			where c.IsSpell && buyTargets.Contains(int.Parse(c.EntityId))
			select c.EntityId);
		dictionary["unity.hasHeroChoicePrompt"] = (flag && nativeChoice.Type == 1).ToString();
		dictionary["unity.hasChoicePrompt"] = flag.ToString();
		return (State: new BattlegroundsGameState
		{
			MatchId = frame.Inputs.Epoch,
			Turn = Math.Max(1, num),
			Phase = (flag ? BattlegroundsPhase.Discover : ((num % 2 != 0) ? BattlegroundsPhase.Recruit : BattlegroundsPhase.Combat)),
			Gold = Math.Max(0, Number(entity, "RESOURCES") + Number(entity, "TEMP_RESOURCES") - Number(entity, "RESOURCES_USED")),
			IsShopFrozen = array.Any((BattlegroundsEntity c) => c.Tags["unity.frozen"] == "True"),
			TavernTier = Number(entity, "PLAYER_TECH_LEVEL"),
			TavernUpgradeCost = int.Parse(dictionary.GetValueOrDefault("unity.upgradeCost", "0"), CultureInfo.InvariantCulture),
			CanUpgradeTavern = (dictionary.GetValueOrDefault("unity.upgradeOptionAvailable") == "True"),
			DarkGiftCost = int.Parse(dictionary.GetValueOrDefault("unity.darkGiftCost", "0"), CultureInfo.InvariantCulture),
			CanBuyDarkGift = (dictionary.GetValueOrDefault("unity.darkGiftOptionAvailable") == "True"),
			HeroHealth = ((valueOrDefault == null) ? 30 : (Number(valueOrDefault, "HEALTH") - Number(valueOrDefault, "DAMAGE"))),
			HeroCardId = ((valueOrDefault == null) ? "" : Text(valueOrDefault, "_CARD_ID")),
			BattlegroundsRating = frame.Rating,
			Board = board,
			Hand = hand,
			Shop = array,
			DiscoverOptions = array2,
			Tags = dictionary,
			Duos = frame.Duos
		}, Power: power, Frame: frame);
		int ControlCost(NativeEntity entity2)
		{
			return ControlCostValue(entity2).GetValueOrDefault();
		}
		int? ControlCostValue(NativeEntity nativeEntity4)
		{
			if (frame.Inputs.Options?.Id == power.OptionsPacketId)
			{
				IReadOnlyDictionary<int, int>? optionControlCosts = power.OptionControlCosts;
				if (optionControlCosts != null && optionControlCosts.TryGetValue(nativeEntity4.Id, out var value2))
				{
					return value2;
				}
			}
			if (!nativeEntity4.Tags.TryGetValue(48, out var value3))
			{
				return null;
			}
			return value3;
		}
		BattlegroundsEntity Project(IReadOnlyDictionary<string, object> entity2, BattlegroundsZone zone)
		{
			int id = Number(entity2, "ENTITY_ID");
			valid.TryGetValue(id, out var value2);
			Dictionary<string, string> dictionary2 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
			{
				["unity.zonePos"] = Number(entity2, "ZONE_POSITION").ToString(CultureInfo.InvariantCulture),
				["unity.currentNativeOption"] = ((object)value2 != null).ToString(),
				["unity.currentBuyOption"] = buyTargets.Contains(id).ToString(),
				["unity.frozen"] = (Number(entity2, "FROZEN") != 0).ToString(),
				["unity.validTargetEntityIds"] = string.Join(',', value2?.Main.Targets.Where((NativeTarget t) => t.Error == 0 && t.Id != id).Select((NativeTarget t) => t.Id) ?? Array.Empty<int>())
			};
			if (buyControls.TryGetValue(id, out NativeEntity value3))
			{
				dictionary2["unity.buyEntityId"] = value3.Id.ToString(CultureInfo.InvariantCulture);
				dictionary2["unity.buyCardId"] = value3.CardId;
			}
			BattlegroundsEntity battlegroundsEntity = new BattlegroundsEntity
			{
				EntityId = id.ToString(CultureInfo.InvariantCulture),
				CardId = Text(entity2, "_CARD_ID"),
				Name = frame.Names.GetValueOrDefault(id, ""),
				Zone = zone,
				Attack = Number(entity2, "ATK"),
				Health = Number(entity2, "HEALTH") - Number(entity2, "DAMAGE"),
				TavernTier = Number(entity2, "TECH_LEVEL"),
				Cost = ((zone != BattlegroundsZone.Shop || !(Text(entity2, "CARDTYPE") == "MINION")) ? Number(entity2, "COST") : (((object)value3 != null) ? ControlCost(value3) : 3)),
				IsGolden = (Number(entity2, "PREMIUM") > 0)
			};
			BattlegroundsEntity battlegroundsEntity2 = battlegroundsEntity;
			bool isSpell;
			switch (Text(entity2, "CARDTYPE"))
			{
			case "SPELL":
			case "BATTLEGROUND_SPELL":
			case "BATTLEGROUND_TRINKET":
				isSpell = true;
				break;
			default:
				isSpell = false;
				break;
			}
			battlegroundsEntity2.IsSpell = isSpell;
			battlegroundsEntity.Tags = dictionary2;
			return battlegroundsEntity;
		}
	}

	private static string? Control(string card)
	{
		switch (card)
		{
		case "TB_BaconShop_8p_Reroll_Button":
			return "refresh";
		case "TB_BaconShopLockAll_Button":
			return "freeze";
		case "TB_BaconShop_DragSell":
			return "dragSell";
		case "BG36_Button_DarkGift":
			return "darkGift";
		default:
			if (card.StartsWith("TB_BaconShopTechUp", StringComparison.Ordinal))
			{
				return "upgrade";
			}
			return null;
		}
	}

	private static int Number(IReadOnlyDictionary<string, object> entity, string key)
	{
		if (!int.TryParse(Convert.ToString(entity.GetValueOrDefault(key), CultureInfo.InvariantCulture), out var result))
		{
			return 0;
		}
		return result;
	}

	private static string Text(IReadOnlyDictionary<string, object> entity, string key)
	{
		return Convert.ToString(entity.GetValueOrDefault(key), CultureInfo.InvariantCulture) ?? "";
	}

	public async ValueTask DisposeAsync()
	{
		if (_stop != null)
		{
			await _stop.CancelAsync().ConfigureAwait(continueOnCapturedContext: false);
		}
		if (_worker != null)
		{
			await _worker.ConfigureAwait(continueOnCapturedContext: false);
		}
		await History.DisposeAsync().ConfigureAwait(continueOnCapturedContext: false);
		_stop?.Dispose();
	}
}
