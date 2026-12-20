using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.RegularExpressions.Generated;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Automation.Native;

namespace HsAuto.Core.Automation;

internal sealed class NeteasePowerLogStateTracker : INeteasePredictStateSource, IAsyncDisposable
{
	private sealed class PowerEntity(int id)
	{
		public int Id { get; } = id;

		public string CardId { get; set; } = "";

		public string LastKnownZone { get; set; } = "";

		public long ZoneEntrySequence { get; set; }

		public int EnterZoneIndex { get; set; } = -1;

		public int EnterZoneTurn { get; set; }

		public Dictionary<string, object> Tags { get; } = new Dictionary<string, object>(StringComparer.Ordinal);

		public int Controller => IntTag("CONTROLLER");

		public int IntTag(string name)
		{
			if (Tags.TryGetValue(name, out object value) && value is int)
			{
				return (int)value;
			}
			return 0;
		}

		public string StringTag(string name)
		{
			if (!Tags.TryGetValue(name, out object value))
			{
				return "";
			}
			return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
		}

		public Dictionary<string, object> ToPayload()
		{
			Dictionary<string, object> dictionary = new Dictionary<string, object>(Tags, StringComparer.Ordinal) { ["ENTITY_ID"] = Id };
			if (StringTag("ZONE").Equals("GRAVEYARD", StringComparison.OrdinalIgnoreCase) && EnterZoneIndex >= 0)
			{
				dictionary["_ENTER_ZONE_IDX"] = EnterZoneIndex;
				dictionary["_ENTER_ZONE_TURN"] = Math.Max(1, EnterZoneTurn);
			}
			if (!string.IsNullOrWhiteSpace(CardId))
			{
				dictionary["_CARD_ID"] = CardId;
			}
			return dictionary;
		}
	}

	private sealed record RewindEntityMetadata(string CardId, string LastKnownZone, long ZoneEntrySequence, int EnterZoneIndex, int EnterZoneTurn, IReadOnlyDictionary<string, object> ZeroTags)
	{
		public static RewindEntityMetadata Capture(PowerEntity entity)
		{
			return new RewindEntityMetadata(entity.CardId, entity.LastKnownZone, entity.ZoneEntrySequence, entity.EnterZoneIndex, entity.EnterZoneTurn, (entity.StringTag("CARDTYPE") == "PLAYER") ? entity.Tags.Where((KeyValuePair<string, object> pair) => pair.Value is int num && num == 0).ToDictionary((KeyValuePair<string, object> pair) => pair.Key, (KeyValuePair<string, object> pair) => pair.Value, StringComparer.Ordinal) : new Dictionary<string, object>(StringComparer.Ordinal));
		}

		public void Restore(PowerEntity entity)
		{
			entity.CardId = CardId;
			entity.LastKnownZone = LastKnownZone;
			entity.ZoneEntrySequence = ZoneEntrySequence;
			entity.EnterZoneIndex = EnterZoneIndex;
			entity.EnterZoneTurn = EnterZoneTurn;
			foreach (KeyValuePair<string, object> zeroTag in ZeroTags)
			{
				entity.Tags[zeroTag.Key] = zeroTag.Value;
			}
		}
	}

	private sealed class DeckCounter
	{
		private readonly Dictionary<string, int> _push = new Dictionary<string, int>(StringComparer.Ordinal);

		private readonly Dictionary<string, int> _pop = new Dictionary<string, int>(StringComparer.Ordinal);

		public void Push(string cardId)
		{
			Add(_push, cardId);
		}

		public void Pop(string cardId)
		{
			Add(_pop, cardId);
		}

		public void Clear()
		{
			_push.Clear();
			_pop.Clear();
		}

		public Dictionary<string, object> ToPayload(int currentDeckCount, bool omitEmptyPops)
		{
			int value = ResolveInitialDeckSize(currentDeckCount, _push, _pop);
			Dictionary<string, int> dictionary = new Dictionary<string, int>(StringComparer.Ordinal) { [""] = value };
			foreach (KeyValuePair<string, int> item in _push)
			{
				dictionary[item.Key] = dictionary.GetValueOrDefault(item.Key) + item.Value;
			}
			Dictionary<string, object> dictionary2 = new Dictionary<string, object> { ["push"] = dictionary };
			if (!omitEmptyPops || _pop.Count > 0)
			{
				dictionary2["pop"] = new Dictionary<string, int>(_pop);
			}
			return dictionary2;
		}

		private static void Add(Dictionary<string, int> target, string key)
		{
			target[key ?? ""] = target.GetValueOrDefault(key ?? "") + 1;
		}
	}

	private sealed class TrackedChoice(int id, string type, int countMin, int countMax)
	{
		private readonly HashSet<int> _entitySet = new HashSet<int>();

		private readonly List<int> _entityIds = new List<int>();

		public int Id { get; } = id;

		public int SourceEntityId { get; set; }

		public string Type { get; } = type;

		public int CountMin { get; } = countMin;

		public int CountMax { get; } = countMax;

		public IReadOnlyList<int> EntityIds => _entityIds;

		public void AddEntity(int entityId)
		{
			if (_entitySet.Add(entityId))
			{
				_entityIds.Add(entityId);
			}
		}
	}

	private readonly bool _preferLocalChoiceHeaderWithoutController;

	private readonly bool _boxNativeOrder;

	private readonly bool _omitEmptyDeckPops;

	private readonly bool _arenaEntityGroups;

	private readonly bool _deferInferredPlayerTag;

	private readonly bool _deferInferredPlayerTagBatch;

	private readonly bool _includeSecretParentAttachments;

	private readonly bool _preserveRewindPlayerTags;

	private readonly bool _captureBattlegroundsBoundaries;

	private readonly bool _captureBattlegroundsDuosMetadata;

	private readonly bool _freezePlayedCardIdsAtFirstBlockEnd;

	private readonly bool _applyDormantCachedTags;

	private readonly bool _limitGraveyardTo100;

	private int _battlegroundsInitialRecruitTurn;

	private IReadOnlyList<Dictionary<string, object>>? _battlegroundsInitialRecruitEntities;

	private readonly Dictionary<int, int> _battlegroundsPresentedTriples = new Dictionary<int, int>();

	private readonly Dictionary<int, BattlegroundsHeroTagUpdates> _battlegroundsHeroTagUpdates = new Dictionary<int, BattlegroundsHeroTagUpdates>();

	private Dictionary<int, int>? _battlegroundsInitialPresentedTriples;

	private int _battlegroundsPresentedRecruitTurn;

	private string _battlegroundsPresentedRecruitStamp = "";

	private int _battlegroundsOptionsId;

	private IReadOnlyList<Dictionary<string, object>>? _battlegroundsOptionsPlayers;

	private readonly Dictionary<int, string> _battlegroundsOptionEntityNames = new Dictionary<int, string>();

	private readonly Dictionary<int, string> _battlegroundsOptionCardIds = new Dictionary<int, string>();

	private readonly HashSet<int> _battlegroundsTransformedEntityIds = new HashSet<int>();

	private Dictionary<int, int> _battlegroundsOptionControlCosts = new Dictionary<int, int>();

	private bool _battlegroundsOptionMainValid;

	private bool _battlegroundsOptionPartValid;

	private int[] _battlegroundsCombatOrder = Array.Empty<int>();

	private int _battlegroundsCombatOpponentId;

	private int _battlegroundsCombatRound;

	private bool _battlegroundsCombatSnapshotReady;

	private readonly Dictionary<string, object> _boxGameMetadata = new Dictionary<string, object>(StringComparer.Ordinal);

	private readonly object _sync = new object();

	private readonly Dictionary<int, PowerEntity> _entities = new Dictionary<int, PowerEntity>();

	private readonly Dictionary<int, RewindEntityMetadata> _rewindEntityMetadata = new Dictionary<int, RewindEntityMetadata>();

	private readonly Dictionary<string, int> _namedEntities = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

	private readonly HashSet<string> _newPlayerNamesInPowerList = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

	private bool _hasNativePowerList;

	private readonly List<Dictionary<string, object>> _myPlayed = new List<Dictionary<string, object>>();

	private readonly List<Dictionary<string, object>> _opponentPlayed = new List<Dictionary<string, object>>();

	private readonly Stack<Dictionary<string, object>?> _boxPlayBlocks = new Stack<Dictionary<string, object>>();

	private readonly HashSet<Dictionary<string, object>> _boxUnfinishedPlayed = new HashSet<Dictionary<string, object>>();

	private readonly DeckCounter _controller1Deck = new DeckCounter();

	private readonly DeckCounter _controller2Deck = new DeckCounter();

	private CancellationTokenSource? _tailCancellation;

	private Task? _tailTask;

	private string _battleTag = "";

	private int _hearthstoneProcessId;

	private int _currentEntityId;

	private int _gameEntityId;

	private int _localController;

	private int _authoritativeLocalPlayerId;

	private int _choiceId;

	private int _choiceSourceEntityId;

	private string _choiceType = "";

	private int _choiceCountMin;

	private int _choiceCountMax;

	private int _hearthstoneBuildNumber;

	private int _lastActionPriorityEntityId;

	private long _actionSequence;

	private readonly Dictionary<int, long> _lastActionSequenceByPriorityEntity = new Dictionary<int, long>();

	private readonly HashSet<int> _choiceEntityIds = new HashSet<int>();

	private readonly List<int> _choiceEntityOrder = new List<int>();

	private readonly Dictionary<int, TrackedChoice> _choiceByController = new Dictionary<int, TrackedChoice>();

	private readonly Dictionary<int, NeteasePredictStateSnapshot> _boxMulliganSnapshots = new Dictionary<int, NeteasePredictStateSnapshot>();

	private bool _readingBoxChoice;

	private readonly Dictionary<int, Dictionary<string, object>> _battlegroundsInitialCombatOpponentLineup = new Dictionary<int, Dictionary<string, object>>();

	private readonly Dictionary<int, Dictionary<string, object>> _battlegroundsInitialCombatOpponentEntities = new Dictionary<int, Dictionary<string, object>>();

	private int _parsingChoiceController;

	private bool _acceptingChoiceDetails;

	private bool _battlegroundsCombatPairActive;

	private bool _battlegroundsInitialCombatLineupLocked;

	private long _battlegroundsCombatSequence;

	private string _path = "";

	private string? _boundPowerLogPath;

	private string? _openingReplay;

	private bool _invalidHistory;

	private DateTimeOffset _nextReadWarning;

	private int _openingReplayGeneration;

	internal int OpeningReplayGeneration => Volatile.Read(ref _openingReplayGeneration);

	internal volatile bool ReplayingOpening;

	private long _position;

	private long _stateRevision;

	private int _rewindSequence;

	private NeteasePredictStateSnapshot? _firstRewindOptions;

	private long _zoneEntrySequence;

	private int _graveyardEnterIndex = -1;

	private DateTimeOffset _lastMutationAt = DateTimeOffset.MinValue;

	private readonly Decoder _utf8Decoder = Encoding.UTF8.GetDecoder();

	private string _pendingLine = "";

	private PowerLogTerminalState? _terminalState;

	private static readonly Regex _createEntityRegex = new Regex("^(?:GameEntity EntityID=(\\d+)|Player EntityID=(\\d+).*|FULL_ENTITY - Creating ID=(\\d+) CardID=(.*))$", RegexOptions.Compiled);

	internal bool CaptureRewindOptionBoundaries { get; set; }

	public PowerLogTerminalState? TerminalState
	{
		get
		{
			lock (_sync)
			{
				return _terminalState;
			}
		}
	}

	internal int RewindSequence
	{
		get
		{
			lock (_sync)
			{
				return _rewindSequence;
			}
		}
	}

	internal long BattlegroundsStateRevision
	{
		get
		{
			lock (_sync)
			{
				return _stateRevision;
			}
		}
	}

	public event Action<string>? Log;

	public event Action<PowerLogTerminalState>? TerminalStateObserved;

	internal void RequestOpeningReplay(string nativePath)
	{
		if (_boxNativeOrder && _boundPowerLogPath != null && Path.IsPathFullyQualified(nativePath) && Path.GetFileName(nativePath).Equals("Power.log", StringComparison.OrdinalIgnoreCase))
		{
			Volatile.Write(ref _openingReplay, nativePath);
		}
	}

	internal NeteasePredictStateSnapshot? GetFirstRewindOptions(int afterSequence)
	{
		lock (_sync)
		{
			NeteasePredictStateSnapshot? firstRewindOptions = _firstRewindOptions;
			return ((object)firstRewindOptions != null && firstRewindOptions.RewindSequence > afterSequence) ? _firstRewindOptions : null;
		}
	}

	void INeteasePredictStateSource.SetAuthoritativeLocalPlayerId(int playerId)
	{
		SetAuthoritativeLocalPlayerId(playerId);
	}

	string INeteasePredictStateSource.ResolveLocalBattleTag(string fallbackBattleTag)
	{
		return ResolveLocalBattleTag(fallbackBattleTag);
	}

	public NeteasePowerLogStateTracker(bool preferLocalChoiceHeaderWithoutController = false, bool boxNativeOrder = false, bool omitEmptyDeckPops = false, bool arenaEntityGroups = false, bool deferInferredPlayerTag = false, bool preserveRewindPlayerTags = false, bool captureBattlegroundsBoundaries = false, bool freezePlayedCardIdsAtFirstBlockEnd = false, bool applyDormantCachedTags = false, bool deferInferredPlayerTagBatch = false, bool includeSecretParentAttachments = false, bool captureBattlegroundsDuosMetadata = false, bool limitGraveyardTo100 = false)
	{
		_preferLocalChoiceHeaderWithoutController = preferLocalChoiceHeaderWithoutController;
		_boxNativeOrder = boxNativeOrder;
		_omitEmptyDeckPops = omitEmptyDeckPops;
		_arenaEntityGroups = arenaEntityGroups;
		_deferInferredPlayerTag = deferInferredPlayerTag;
		_deferInferredPlayerTagBatch = deferInferredPlayerTagBatch;
		_includeSecretParentAttachments = includeSecretParentAttachments;
		_preserveRewindPlayerTags = preserveRewindPlayerTags;
		_captureBattlegroundsBoundaries = captureBattlegroundsBoundaries;
		_captureBattlegroundsDuosMetadata = captureBattlegroundsDuosMetadata;
		_freezePlayedCardIdsAtFirstBlockEnd = freezePlayedCardIdsAtFirstBlockEnd;
		_applyDormantCachedTags = applyDormantCachedTags;
		_limitGraveyardTo100 = limitGraveyardTo100;
	}

	public Task InitializeAsync(int hearthstoneProcessId, string battleTag, CancellationToken cancellationToken)
	{
		return InitializeCoreAsync(hearthstoneProcessId, battleTag, null, cancellationToken);
	}

	internal Task InitializeBoundAsync(int hearthstoneProcessId, string battleTag, string powerLogPath, CancellationToken cancellationToken)
	{
		if (!Path.IsPathFullyQualified(powerLogPath) || !Path.GetFileName(powerLogPath).Equals("Power.log", StringComparison.OrdinalIgnoreCase))
		{
			throw new ArgumentException("Expected an absolute native-bound Power.log path.", "powerLogPath");
		}
		return InitializeCoreAsync(hearthstoneProcessId, battleTag, powerLogPath, cancellationToken);
	}

	private async Task InitializeCoreAsync(int hearthstoneProcessId, string battleTag, string? boundPowerLogPath, CancellationToken cancellationToken)
	{
		await StopTailAsync().ConfigureAwait(continueOnCapturedContext: false);
		_battleTag = battleTag;
		_hearthstoneProcessId = hearthstoneProcessId;
		_boundPowerLogPath = boundPowerLogPath;
		_path = boundPowerLogPath ?? TryResolvePowerLogPath(hearthstoneProcessId) ?? "";
		if (!string.IsNullOrWhiteSpace(_path) && File.Exists(_path))
		{
			await Task.Run(() =>
			{
				ReadAvailable(reset: true);
			}, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		}
		else
		{
			lock (_sync)
			{
				ResetState();
			}
			_position = 0L;
			_pendingLine = "";
			_utf8Decoder.Reset();
		}
		_tailCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		_tailTask = TailAsync(_tailCancellation.Token);
		Log?.Invoke(string.IsNullOrWhiteSpace(_path) ? "最强AI2.0 已启动 Power.log 后台增量状态源，等待当前客户端创建日志。" : ("最强AI2.0 已启动 Power.log 后台增量状态源：" + Path.GetFileName(Path.GetDirectoryName(_path))));
	}

	internal NeteasePredictStateSnapshot? GetReceivedMulliganSnapshot(int choiceId)
	{
		lock (_sync)
		{
			NeteasePredictStateSnapshot value;
			return (_boxMulliganSnapshots.TryGetValue(_localController, out value) && value.ChoiceId == choiceId) ? value : null;
		}
	}

	private void SaveReceivedMulliganSnapshot()
	{
		if (!_choiceByController.TryGetValue(_parsingChoiceController, out TrackedChoice value) || value.Type != "MULLIGAN")
		{
			_readingBoxChoice = false;
			return;
		}
		int parsingChoiceController = _parsingChoiceController;
		bool flag = (uint)(parsingChoiceController - 1) <= 1u;
		if (!flag || _entities.Count == 0 || _entities.Values.Any((PowerEntity entity) => entity.IntTag("PLAYER_ID") > 2))
		{
			_readingBoxChoice = false;
		}
		else if (value.SourceEntityId > 0 && value.EntityIds.Count != 0 && value.EntityIds.Count >= value.CountMax)
		{
			_readingBoxChoice = false;
			int localController = _localController;
			try
			{
				_localController = _parsingChoiceController;
				_boxMulliganSnapshots[_localController] = GetSnapshot() with
				{
					ChoiceId = value.Id,
					ChoiceSourceEntityId = value.SourceEntityId,
					ChoiceType = value.Type,
					ChoiceCountMin = value.CountMin,
					ChoiceCountMax = value.CountMax,
					ChoiceEntityIds = value.EntityIds.ToArray()
				};
			}
			finally
			{
				_localController = localController;
			}
		}
	}

	public NeteasePredictStateSnapshot GetSnapshot()
	{
		lock (_sync)
		{
			bool flag = _invalidHistory || _entities.Count == 0;
			int localController;
			if (!flag)
			{
				localController = _localController;
				bool flag2 = (uint)(localController - 1) <= 1u;
				flag = !flag2;
			}
			if (flag)
			{
				throw new InvalidOperationException("最强AI2.0 尚未从 Power.log 识别当前玩家局面。");
			}
			int opponentController = ((_localController != 1) ? 1 : 2);
			PowerEntity entity = _entities.Values.FirstOrDefault((PowerEntity powerEntity) => powerEntity.StringTag("CARDTYPE") == "GAME");
			PowerEntity entity2 = FindPlayer(_localController);
			PowerEntity entity3 = FindPlayer(opponentController);
			object[] array = ArrayOf(entity);
			if (_hearthstoneBuildNumber > 0 && array.FirstOrDefault() is Dictionary<string, object> dictionary)
			{
				dictionary["BUILD_NUMBER"] = _hearthstoneBuildNumber;
			}
			if (_boxNativeOrder && array.FirstOrDefault() is Dictionary<string, object> dictionary2)
			{
				foreach (KeyValuePair<string, object> boxGameMetadatum in _boxGameMetadata)
				{
					dictionary2[boxGameMetadatum.Key] = boxGameMetadatum.Value;
				}
			}
			int assembleTargetId = GetArenaChoiceAssembleTargetId();
			bool allowGraveyardLocationSource = _boxNativeOrder && _arenaEntityGroups && _choiceType == "GENERAL" && _choiceEntityIds.Count > 0;
			Dictionary<string, object> dictionary3 = new Dictionary<string, object>(StringComparer.Ordinal)
			{
				["game"] = array,
				["opp_player"] = ArrayOf(entity3),
				["my_player"] = ArrayOf(entity2),
				["my_hero"] = Filter((PowerEntity powerEntity) => powerEntity.Controller == _localController && powerEntity.StringTag("CARDTYPE") == "HERO" && powerEntity.StringTag("ZONE") == "PLAY"),
				["my_hero_power"] = Filter((PowerEntity powerEntity) => powerEntity.Controller == _localController && powerEntity.StringTag("CARDTYPE") == "HERO_POWER" && powerEntity.StringTag("ZONE") == "PLAY"),
				["opp_hero"] = Filter((PowerEntity powerEntity) => powerEntity.Controller == opponentController && powerEntity.StringTag("CARDTYPE") == "HERO" && powerEntity.StringTag("ZONE") == "PLAY"),
				["opp_hero_power"] = Filter((PowerEntity powerEntity) => powerEntity.Controller == opponentController && powerEntity.StringTag("CARDTYPE") == "HERO_POWER" && powerEntity.StringTag("ZONE") == "PLAY"),
				["opp_weapon"] = Filter((PowerEntity powerEntity) => powerEntity.Controller == opponentController && powerEntity.StringTag("CARDTYPE") == "WEAPON" && powerEntity.StringTag("ZONE") == "PLAY"),
				["opp_lineup"] = Filter((PowerEntity entity4) => IsLineup(entity4, opponentController)),
				["opp_hands"] = Filter((PowerEntity powerEntity) => powerEntity.Controller == opponentController && powerEntity.StringTag("ZONE") == "HAND"),
				["opp_secrets"] = Filter((PowerEntity powerEntity) => powerEntity.Controller == opponentController && powerEntity.StringTag("ZONE") == "SECRET" && (!_boxNativeOrder || powerEntity.StringTag("CARDTYPE") == "SPELL")),
				["opp_deck"] = FilterDeck((PowerEntity powerEntity) => powerEntity.Controller == opponentController && powerEntity.StringTag("ZONE") == "DECK"),
				["opp_graveyard"] = FilterGraveyard(opponentController),
				["my_weapon"] = Filter((PowerEntity powerEntity) => powerEntity.Controller == _localController && powerEntity.StringTag("CARDTYPE") == "WEAPON" && powerEntity.StringTag("ZONE") == "PLAY"),
				["my_lineup"] = Filter((PowerEntity entity4) => IsLineup(entity4, _localController)),
				["my_hands"] = Filter((PowerEntity powerEntity) => powerEntity.Controller == _localController && powerEntity.StringTag("ZONE") == "HAND"),
				["my_secrets"] = Filter((PowerEntity powerEntity) => powerEntity.Controller == _localController && powerEntity.StringTag("ZONE") == "SECRET" && (!_boxNativeOrder || powerEntity.StringTag("CARDTYPE") == "SPELL")),
				["my_deck"] = FilterDeck((PowerEntity powerEntity) => powerEntity.Controller == _localController && powerEntity.StringTag("ZONE") == "DECK"),
				["my_graveyard"] = FilterGraveyard(_localController),
				["attachments"] = Filter(IsAttachment),
				["others"] = Filter((PowerEntity powerEntity) => powerEntity.Id == assembleTargetId || ShouldIncludeChoiceEntityInOthers(powerEntity.Id, _choiceEntityIds, _choiceType) || ShouldIncludeChoiceSourceInOthers(powerEntity.Id, _choiceSourceEntityId, powerEntity.StringTag("ZONE"), powerEntity.StringTag("CARDTYPE"), IsAttachment(powerEntity) && !_arenaEntityGroups && !_boxNativeOrder, allowGraveyardLocationSource))
			};
			if (_arenaEntityGroups && dictionary3["others"] is object[] array2 && array2.Length > 0)
			{
				HashSet<int> classified = (from Dictionary<string, object> dictionary5 in dictionary3.Where((KeyValuePair<string, object> pair) =>
					{
						string key2 = pair.Key;
						bool flag3 = ((key2 == "others" || key2 == "attachments") ? true : false);
						return !flag3;
					}).SelectMany((KeyValuePair<string, object> pair) => (object[])pair.Value)
					select (int)dictionary5["ENTITY_ID"]).ToHashSet();
				dictionary3["others"] = array2.Where((object obj) => !classified.Contains((int)((Dictionary<string, object>)obj)["ENTITY_ID"])).ToArray();
			}
			if (_boxNativeOrder)
			{
				ApplyBoxEntityOrder(dictionary3, assembleTargetId);
				string[] array3 = (from pair in dictionary3
					where pair.Value is object[] array4 && array4.Length == 0
					select pair.Key).ToArray();
				foreach (string key in array3)
				{
					dictionary3.Remove(key);
				}
			}
			DeckCounter deckCounter = ((_localController == 1) ? _controller1Deck : _controller2Deck);
			DeckCounter deckCounter2 = ((_localController == 1) ? _controller2Deck : _controller1Deck);
			int currentDeckCount = Enumerable.Count(_entities.Values, (PowerEntity powerEntity) => powerEntity.Controller == _localController && powerEntity.StringTag("ZONE") == "DECK");
			int currentDeckCount2 = Enumerable.Count(_entities.Values, (PowerEntity powerEntity) => powerEntity.Controller == opponentController && powerEntity.StringTag("ZONE") == "DECK");
			Dictionary<string, object> dictionary4 = new Dictionary<string, object>();
			if (_myPlayed.Count > 0)
			{
				dictionary4["my"] = _myPlayed.Select(CloneMap).ToArray();
			}
			if (_opponentPlayed.Count > 0)
			{
				dictionary4["opp"] = _opponentPlayed.Select(CloneMap).ToArray();
			}
			ReadOnlyDictionary<string, object> entities = new ReadOnlyDictionary<string, object>(dictionary3);
			Dictionary<string, object> deckCardCounter = new Dictionary<string, object>
			{
				["my_deck"] = deckCounter.ToPayload(currentDeckCount, _omitEmptyDeckPops),
				["opp_deck"] = deckCounter2.ToPayload(currentDeckCount2, _omitEmptyDeckPops)
			};
			int choiceId = _choiceId;
			int choiceSourceEntityId = _choiceSourceEntityId;
			string choiceType = _choiceType;
			int choiceCountMin = _choiceCountMin;
			int choiceCountMax = _choiceCountMax;
			long stateRevision = _stateRevision;
			DateTimeOffset lastMutationAt = _lastMutationAt;
			int lastActionPriorityEntityId = _lastActionPriorityEntityId;
			ReadOnlyDictionary<int, long> actionSequenceByPriorityEntity = new ReadOnlyDictionary<int, long>(new Dictionary<int, long>(_lastActionSequenceByPriorityEntity));
			int[] choiceEntityIds = _choiceEntityOrder.ToArray();
			bool boxNativeOrder = _boxNativeOrder;
			IReadOnlyDictionary<int, int> boxEntityControllers = (_boxNativeOrder ? _entities.ToDictionary((KeyValuePair<int, PowerEntity> pair) => pair.Key, (KeyValuePair<int, PowerEntity> pair) => pair.Value.Controller) : null);
			IReadOnlyDictionary<int, string> boxEntityCardIds = (_boxNativeOrder ? _entities.Where((KeyValuePair<int, PowerEntity> pair) => !string.IsNullOrWhiteSpace(pair.Value.CardId)).ToDictionary((KeyValuePair<int, PowerEntity> pair) => pair.Key, (KeyValuePair<int, PowerEntity> pair) => pair.Value.CardId) : null);
			localController = _rewindSequence;
			return new NeteasePredictStateSnapshot(entities, dictionary4, deckCardCounter, choiceId, choiceSourceEntityId, choiceType, choiceCountMin, choiceCountMax, stateRevision, lastMutationAt, lastActionPriorityEntityId, actionSequenceByPriorityEntity, choiceEntityIds, boxNativeOrder, 0, null, default, boxEntityControllers, localController, IsFrozenRewindOption: false, boxEntityCardIds);
		}
	}

	public NeteaseBattlegroundsPowerSnapshot GetBattlegroundsSnapshot()
	{
		lock (_sync)
		{
			TryResolveAuthoritativeLocalController();
			if (_entities.Count == 0 || _localController <= 0)
			{
				throw new InvalidOperationException("超强AI2.0 尚未从 Power.log 识别当前战棋玩家局面。");
			}
			Dictionary<int, int[]> attachments = (from entity in _entities.Values.Where(IsAttachment)
				group entity by entity.IntTag("ATTACHED")).ToDictionary((IGrouping<int, PowerEntity> group) => group.Key, (IGrouping<int, PowerEntity> group) => group.Select((PowerEntity entity) => entity.Id).ToArray());
			Dictionary<string, object>[] array = (from entity in _entities.Values
				orderby entity.ZoneEntrySequence, entity.Id
				select entity).Select((PowerEntity entity) =>
			{
				Dictionary<string, object> dictionary2 = entity.ToPayload();
				if (attachments.TryGetValue(entity.Id, out var value))
				{
					dictionary2["_ATTACHMENTS"] = value;
				}
				return dictionary2;
			}).ToArray();
			Dictionary<string, object> dictionary = array.FirstOrDefault((Dictionary<string, object> entity) => string.Equals(Convert.ToString(entity.GetValueOrDefault("CARDTYPE"), CultureInfo.InvariantCulture), "GAME", StringComparison.OrdinalIgnoreCase));
			if (dictionary != null && _hearthstoneBuildNumber > 0)
			{
				dictionary["BUILD_NUMBER"] = _hearthstoneBuildNumber;
			}
			if (_captureBattlegroundsDuosMetadata && dictionary != null)
			{
				foreach (KeyValuePair<string, object> boxGameMetadatum in _boxGameMetadata)
				{
					dictionary[boxGameMetadatum.Key] = boxGameMetadatum.Value;
				}
			}
			PowerEntity powerEntity = _entities.Values.FirstOrDefault((PowerEntity entity) => entity.StringTag("CARDTYPE") == "PLAYER" && entity.Controller == _localController);
			Dictionary<string, object>[] initialCombatOpponentLineup = (from entity in _battlegroundsInitialCombatOpponentLineup.Values
				orderby ReadPayloadInt(entity, "ZONE_POSITION"), ReadPayloadInt(entity, "ENTITY_ID")
				select entity).Select(CloneMap).ToArray();
			if (_captureBattlegroundsBoundaries && _battlegroundsCombatSnapshotReady)
			{
				initialCombatOpponentLineup = (from id in _battlegroundsCombatOrder.Where(_battlegroundsInitialCombatOpponentLineup.ContainsKey)
					select CloneMap(_battlegroundsInitialCombatOpponentLineup[id])).ToArray();
			}
			Dictionary<string, object>[] initialCombatOpponentEntities = _battlegroundsInitialCombatOpponentEntities.Values.OrderBy((Dictionary<string, object> entity) => ReadPayloadInt(entity, "ENTITY_ID")).Select(CloneMap).ToArray();
			return new NeteaseBattlegroundsPowerSnapshot(array, _localController, powerEntity?.IntTag("PLAYER_ID") ?? _authoritativeLocalPlayerId, ResolveLocalBattleTag(_battleTag), _choiceId, _choiceSourceEntityId, _choiceType, _choiceEntityOrder.ToArray(), _stateRevision, _lastMutationAt, initialCombatOpponentLineup, _battlegroundsCombatSequence, initialCombatOpponentEntities, _captureBattlegroundsBoundaries ? _entities.Keys.ToArray() : null, _battlegroundsInitialRecruitTurn, _battlegroundsInitialRecruitEntities, _battlegroundsOptionsId, _battlegroundsOptionsPlayers, _battlegroundsCombatSnapshotReady, _battlegroundsCombatOpponentId, _battlegroundsCombatRound, _captureBattlegroundsBoundaries ? new Dictionary<int, string>(_battlegroundsOptionEntityNames) : null, _battlegroundsPresentedRecruitTurn, (_battlegroundsInitialPresentedTriples == null) ? null : new Dictionary<int, int>(_battlegroundsInitialPresentedTriples), _captureBattlegroundsBoundaries ? new Dictionary<int, string>(_battlegroundsOptionCardIds) : null, _captureBattlegroundsBoundaries ? new Dictionary<int, int>(_battlegroundsOptionControlCosts) : null, _captureBattlegroundsBoundaries ? new Dictionary<int, BattlegroundsHeroTagUpdates>(_battlegroundsHeroTagUpdates) : null, _captureBattlegroundsBoundaries ? _battlegroundsTransformedEntityIds.ToHashSet() : null);
		}
	}

	internal void SetAuthoritativeLocalPlayerId(int playerId)
	{
		if (playerId <= 0)
		{
			return;
		}
		lock (_sync)
		{
			_authoritativeLocalPlayerId = playerId;
			TryResolveAuthoritativeLocalController();
		}
	}

	internal string ResolveLocalBattleTag(string fallbackBattleTag)
	{
		lock (_sync)
		{
			TryResolveAuthoritativeLocalController();
			if (_localController <= 0)
			{
				return fallbackBattleTag;
			}
			foreach (var (text2, key) in _namedEntities.Reverse())
			{
				if (BattleTagRegex().IsMatch(text2) && _entities.TryGetValue(key, out PowerEntity value) && value.Controller == _localController)
				{
					return text2;
				}
			}
			return fallbackBattleTag;
		}
	}

	internal void ReplayFileForDiagnostics(string powerLogPath, string battleTag, int inclusiveLineNumber, int authoritativeLocalPlayerId = 0)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(powerLogPath, "powerLogPath");
		ArgumentException.ThrowIfNullOrWhiteSpace(battleTag, "battleTag");
		if (inclusiveLineNumber <= 0)
		{
			throw new ArgumentOutOfRangeException("inclusiveLineNumber");
		}
		lock (_sync)
		{
			ResetState();
			_battleTag = battleTag;
			_authoritativeLocalPlayerId = authoritativeLocalPlayerId;
		}
		using FileStream stream = new FileStream(powerLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
		using StreamReader streamReader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
		int num = 0;
		do
		{
			string text = streamReader.ReadLine();
			if (text != null)
			{
				num++;
				ParseLine(text);
				if (authoritativeLocalPlayerId > 0)
				{
					SetAuthoritativeLocalPlayerId(authoritativeLocalPlayerId);
				}
				continue;
			}
			break;
		}
		while (num < inclusiveLineNumber);
	}

	public async ValueTask DisposeAsync()
	{
		await StopTailAsync().ConfigureAwait(continueOnCapturedContext: false);
	}

	private async Task StopTailAsync()
	{
		if (_tailCancellation == null)
		{
			return;
		}
		await _tailCancellation.CancelAsync().ConfigureAwait(continueOnCapturedContext: false);
		if (_tailTask != null)
		{
			try
			{
				await _tailTask.ConfigureAwait(continueOnCapturedContext: false);
			}
			catch (OperationCanceledException)
			{
			}
		}
		_tailCancellation.Dispose();
		_tailCancellation = null;
		_tailTask = null;
	}

	private async Task TailAsync(CancellationToken cancellationToken)
	{
		using PeriodicTimer timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50.0));
		DateTimeOffset nextPathRefreshAt = DateTimeOffset.MinValue;
		while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(continueOnCapturedContext: false))
		{
			try
			{
				DateTimeOffset utcNow = DateTimeOffset.UtcNow;
				if (Volatile.Read(in _openingReplay) != null)
				{
					string replayPath = Interlocked.Exchange(ref _openingReplay, null);
					if (replayPath != null)
					{
						ReplayLastOpening(replayPath);
					}
				}
				if (_boundPowerLogPath != null || !(utcNow >= nextPathRefreshAt))
				{
					goto IL_0102;
				}
				nextPathRefreshAt = utcNow.AddSeconds(1.0);
				string text = TryResolvePowerLogPath(_hearthstoneProcessId) ?? "";
				if (string.IsNullOrWhiteSpace(text) || string.Equals(text, _path, StringComparison.OrdinalIgnoreCase))
				{
					goto IL_0102;
				}
				_path = text;
				_position = 0L;
				_pendingLine = "";
				_utf8Decoder.Reset();
				ReadAvailable(reset: true);
				Log?.Invoke("最强AI2.0 已切换到当前重启客户端的 Power.log：" + Path.GetFileName(Path.GetDirectoryName(_path)));
				continue;
				IL_0102:
				if (!string.IsNullOrWhiteSpace(_path))
				{
					goto IL_016b;
				}
				_path = TryResolvePowerLogPath(_hearthstoneProcessId) ?? "";
				if (string.IsNullOrWhiteSpace(_path))
				{
					continue;
				}
				_position = 0L;
				Log?.Invoke("最强AI2.0 已接入当前 Power.log：" + Path.GetFileName(Path.GetDirectoryName(_path)));
				goto IL_016b;
				IL_016b:
				ReadAvailable(reset: false);
			}
			catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException) ? true : false)
			{
				if (ex is ArgumentException && _boundPowerLogPath == null)
				{
					_path = "";
				}
				if (_boundPowerLogPath != null && DateTimeOffset.UtcNow >= _nextReadWarning)
				{
					_nextReadWarning = DateTimeOffset.UtcNow.AddMinutes(1.0);
					Log?.Invoke($"本进程 Power.log 暂不可读，等待恢复（{ex.GetType().Name}，偏移={_position}）。");
				}
			}
		}
	}

	private void ReplayLastOpening(string nativePath)
	{
		using FileStream fileStream = new FileStream(nativePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
		long length = fileStream.Length;
		byte[] array = new byte[(int)Math.Min(length, 4194304L)];
		fileStream.Position = length - array.Length;
		fileStream.ReadExactly(array);
		int num = array.AsSpan().LastIndexOf("GameState.DebugPrintPower() - CREATE_GAME"u8);
		if (num < 0 || array.AsSpan(num).IndexOf<byte>(10) < 0)
		{
			Log?.Invoke("本进程日志尾部没有完整的新局起点，保留同步校验。");
			return;
		}
		if (array.AsSpan(num).IndexOf("tag=STATE value=COMPLETE"u8) >= 0)
		{
			Log?.Invoke("本进程日志最后一局已结束，等待当前对局的完整开局记录。");
			return;
		}
		lock (_sync)
		{
			if (_terminalState != null)
			{
				return;
			}
			int? num2 = _entities.GetValueOrDefault(_gameEntityId)?.IntTag("TURN");
			if (!num2.HasValue || num2.GetValueOrDefault() < 5)
			{
				return;
			}
			ReplayingOpening = true;
			Interlocked.Increment(ref _openingReplayGeneration);
		}
		try
		{
			_path = (_boundPowerLogPath = nativePath);
			_position = length;
			_pendingLine = "";
			_utf8Decoder.Reset();
			char[] array2 = new char[Encoding.UTF8.GetMaxCharCount(array.Length - num)];
			int chars = _utf8Decoder.GetChars(array, num, array.Length - num, array2, 0, flush: false);
			ParseCompleteLines(new string(array2, 0, chars));
			lock (_sync)
			{
				Log?.Invoke($"已从本进程最近一次开局重建 Power.log 状态，回合={_entities.GetValueOrDefault(_gameEntityId)?.IntTag("TURN")}。");
			}
		}
		finally
		{
			Interlocked.Increment(ref _openingReplayGeneration);
			ReplayingOpening = false;
		}
	}

	private void ReadAvailable(bool reset)
	{
		using FileStream fileStream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
		if (reset || fileStream.Length < _position)
		{
			lock (_sync)
			{
				ResetState();
			}
			_position = 0L;
			_pendingLine = "";
			_utf8Decoder.Reset();
		}
		fileStream.Position = _position;
		byte[] array = new byte[65536];
		StringBuilder stringBuilder = new StringBuilder(_pendingLine);
		int byteCount;
		while ((byteCount = fileStream.Read(array, 0, array.Length)) > 0)
		{
			char[] array2 = new char[Encoding.UTF8.GetMaxCharCount(byteCount)];
			int chars = _utf8Decoder.GetChars(array, 0, byteCount, array2, 0, flush: false);
			stringBuilder.Append(array2, 0, chars);
		}
		_position = fileStream.Position;
		ParseCompleteLines(stringBuilder.ToString());
	}

	private void ParseCompleteLines(string completeText)
	{
		int num = completeText.LastIndexOf('\n');
		if (num < 0)
		{
			_pendingLine = completeText;
			return;
		}
		string[] array = completeText.Substring(0, num).Split('\n');
		foreach (string text in array)
		{
			try
			{
				ParseLine(text.TrimEnd('\r'));
			}
			catch (Exception ex) when (_boxNativeOrder && _boundPowerLogPath != null && (ex is InvalidDataException || ex is OverflowException || ex is FormatException || ex is InvalidOperationException || ex is ArgumentException))
			{
				bool shouldLog;
				lock (_sync)
				{
					shouldLog = !_invalidHistory;
					_invalidHistory = true;
				}
				if (shouldLog)
				{
					Log?.Invoke("Power.log 事件无法解析，已暂停使用本局历史，等待新局（" + ex.GetType().Name + "）。");
				}
			}
		}
		int i = num + 1;
		_pendingLine = completeText.Substring(i, completeText.Length - i);
	}

	private void ParseLine(string line)
	{
		if (_captureBattlegroundsBoundaries)
		{
			if (line.Contains("GameState.DebugPrintOptions() - ", StringComparison.Ordinal))
			{
				lock (_sync)
				{
					if (line.Contains(" option ", StringComparison.Ordinal))
					{
						_battlegroundsOptionPartValid = (_battlegroundsOptionMainValid = line.Contains(" error=NONE ", StringComparison.Ordinal));
					}
					else if (line.Contains(" subOption ", StringComparison.Ordinal))
					{
						_battlegroundsOptionPartValid = _battlegroundsOptionMainValid && line.Contains(" error=NONE ", StringComparison.Ordinal);
					}
					if (_battlegroundsOptionPartValid && line.Contains(" error=NONE ", StringComparison.Ordinal))
					{
						RecordBattlegroundsInputEntityName(line);
					}
				}
			}
			int num = line.IndexOf("GameState.DebugPrintOptions() - id=", StringComparison.Ordinal);
			if (num >= 0 && int.TryParse(line.AsSpan(num + "GameState.DebugPrintOptions() - id=".Length), out var result) && result > 0)
			{
				lock (_sync)
				{
					_battlegroundsOptionsId = result;
					_battlegroundsOptionCardIds.Clear();
					_battlegroundsOptionControlCosts = _entities.Values.Where((PowerEntity e) =>
					{
						bool flag5 = e.Tags.ContainsKey("COST");
						if (flag5)
						{
							string cardId = e.CardId;
							bool flag6 = ((cardId == "TB_BaconShop_8p_Reroll_Button" || cardId == "TB_BaconShop_DragBuy") ? true : false);
							flag5 = flag6 || e.CardId.StartsWith("TB_BaconShopTechUp", StringComparison.Ordinal);
						}
						return flag5;
					}).ToDictionary((PowerEntity e) => e.Id, (PowerEntity e) => e.IntTag("COST"));
					_battlegroundsOptionMainValid = (_battlegroundsOptionPartValid = false);
					_battlegroundsOptionsPlayers = _entities.Values.Where((PowerEntity e) =>
					{
						switch (e.StringTag("CARDTYPE"))
						{
						case "PLAYER":
						case "HERO":
						case "HERO_POWER":
							return true;
						default:
							return false;
						}
					}).Select(ToPayloadWithAttachments).ToArray();
				}
			}
		}
		int localController;
		if (CaptureRewindOptionBoundaries)
		{
			int num2 = line.IndexOf("GameState.DebugPrintOptions() - id=", StringComparison.Ordinal);
			if (num2 >= 0 && int.TryParse(line.AsSpan(num2 + "GameState.DebugPrintOptions() - id=".Length), out var result2) && result2 > 0)
			{
				lock (_sync)
				{
					localController = _localController;
					bool flag = (uint)(localController - 1) <= 1u;
					if (flag && _rewindSequence > 0 && _firstRewindOptions?.RewindSequence != _rewindSequence)
					{
						_firstRewindOptions = GetSnapshot() with
						{
							NativeOptionsId = result2,
							IsFrozenRewindOption = true
						};
					}
				}
			}
		}
		if (_boxNativeOrder && _readingBoxChoice && (!line.Contains("GameState.DebugPrintEntityChoices() -", StringComparison.Ordinal) || line.Contains("GameState.DebugPrintEntityChoices() - id=", StringComparison.Ordinal)))
		{
			lock (_sync)
			{
				SaveReceivedMulliganSnapshot();
			}
		}
		if (_deferInferredPlayerTagBatch && line.Contains("GameState.DebugPrintPowerList() - ", StringComparison.Ordinal))
		{
			lock (_sync)
			{
				_hasNativePowerList = true;
				_newPlayerNamesInPowerList.Clear();
				return;
			}
		}
		string text;
		if (_boxNativeOrder || _captureBattlegroundsDuosMetadata)
		{
			int num3 = line.IndexOf("GameState.DebugPrintGame() - ", StringComparison.Ordinal);
			if (num3 >= 0)
			{
				text = line;
				localController = num3 + "GameState.DebugPrintGame() - ".Length;
				string text2 = text.Substring(localController, text.Length - localController);
				(string, string)[] array = new (string, string)[3]
				{
					("GameType=", "GAME_TYPE"),
					("FormatType=", "FormatType"),
					("ScenarioID=", "SCENARIO_ID")
				};
				for (localController = 0; localController < array.Length; localController++)
				{
					(string, string) tuple = array[localController];
					if (text2.StartsWith(tuple.Item1, StringComparison.Ordinal))
					{
						text = text2;
						int length = tuple.Item1.Length;
						string text3 = text.Substring(length, text.Length - length).Trim();
						lock (_sync)
						{
							_boxGameMetadata[tuple.Item2] = (int.TryParse(text3, out var result3) ? ((object)result3) : text3);
							MarkMutation();
							return;
						}
					}
				}
			}
		}
		int num4 = line.IndexOf("PowerTaskList.DebugPrintPower() - ", StringComparison.Ordinal);
		if (num4 >= 0)
		{
			if (_deferInferredPlayerTagBatch)
			{
				text = line;
				localController = num4 + "PowerTaskList.DebugPrintPower() - ".Length;
				RecordPresentedMulliganPlayerName(text.Substring(localController, text.Length - localController).Trim());
			}
			if (_captureBattlegroundsBoundaries)
			{
				text = line;
				localController = num4 + "PowerTaskList.DebugPrintPower() - ".Length;
				RecordBattlegroundsPresentedTriples(line, text.Substring(localController, text.Length - localController).Trim());
			}
			return;
		}
		Match match = BuildNumberRegex().Match(line);
		if (match.Success)
		{
			lock (_sync)
			{
				int num5 = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
				if (_hearthstoneBuildNumber != num5)
				{
					_hearthstoneBuildNumber = num5;
					MarkMutation();
				}
				return;
			}
		}
		Match match2 = ChoiceHeaderRegex().Match(line);
		if (match2.Success)
		{
			lock (_sync)
			{
				string playerName = match2.Groups[2].Value.Trim();
				bool flag2 = IsLocalChoicePlayer(playerName);
				_parsingChoiceController = ResolveChoicePlayerController(playerName);
				if (_boxNativeOrder)
				{
					_readingBoxChoice = true;
				}
				if (((_preferLocalChoiceHeaderWithoutController && _parsingChoiceController <= 0) & flag2) && _localController > 0)
				{
					_parsingChoiceController = _localController;
				}
				_acceptingChoiceDetails = flag2;
				TrackedChoice trackedChoice = new TrackedChoice(int.Parse(match2.Groups[1].Value, CultureInfo.InvariantCulture), match2.Groups[3].Value, int.Parse(match2.Groups[4].Value, CultureInfo.InvariantCulture), int.Parse(match2.Groups[5].Value, CultureInfo.InvariantCulture));
				if (_parsingChoiceController > 0)
				{
					_choiceByController[_parsingChoiceController] = trackedChoice;
					if (_acceptingChoiceDetails)
					{
						ApplyTrackedChoice(trackedChoice);
					}
				}
				else if (_preferLocalChoiceHeaderWithoutController && _acceptingChoiceDetails)
				{
					ApplyTrackedChoice(trackedChoice);
				}
				return;
			}
		}
		Match match3 = ChoiceEntityRegex().Match(line);
		if (match3.Success)
		{
			lock (_sync)
			{
				int num6 = int.Parse(match3.Groups[1].Value, CultureInfo.InvariantCulture);
				if (_parsingChoiceController > 0 && _choiceByController.TryGetValue(_parsingChoiceController, out TrackedChoice value))
				{
					value.AddEntity(num6);
				}
				if (_acceptingChoiceDetails && _choiceId > 0)
				{
					if (_captureBattlegroundsBoundaries)
					{
						RecordBattlegroundsInputEntityName(line);
					}
					if (_choiceEntityIds.Add(num6))
					{
						_choiceEntityOrder.Add(num6);
					}
					MarkMutation();
				}
				return;
			}
		}
		Match match4 = EntitiesChosenRegex().Match(line);
		if (match4.Success)
		{
			lock (_sync)
			{
				int chosenId = int.Parse(match4.Groups[1].Value, CultureInfo.InvariantCulture);
				int[] array2 = (from pair in _choiceByController
					where pair.Value.Id == chosenId
					select pair.Key).ToArray();
				foreach (int key in array2)
				{
					_choiceByController.Remove(key);
				}
				if (_choiceId == chosenId)
				{
					_choiceId = 0;
					_choiceSourceEntityId = 0;
					_choiceType = "";
					_choiceCountMin = 0;
					_choiceCountMax = 0;
					_choiceEntityIds.Clear();
					_choiceEntityOrder.Clear();
					_acceptingChoiceDetails = false;
					MarkMutation();
				}
				return;
			}
		}
		Match match5 = ChoiceSourceRegex().Match(line);
		bool flag3 = line.Contains("GameState.DebugPrintEntityChoices() -", StringComparison.Ordinal) && line.TrimEnd().EndsWith("Source=GameEntity", StringComparison.Ordinal);
		if (match5.Success | flag3)
		{
			lock (_sync)
			{
				int num7 = (flag3 ? _gameEntityId : int.Parse(match5.Groups[1].Value, CultureInfo.InvariantCulture));
				if (_parsingChoiceController > 0 && _choiceByController.TryGetValue(_parsingChoiceController, out TrackedChoice value2))
				{
					value2.SourceEntityId = num7;
				}
				if (_acceptingChoiceDetails && _choiceId > 0)
				{
					_choiceSourceEntityId = num7;
					MarkMutation();
				}
				return;
			}
		}
		int num8 = line.IndexOf("GameState.DebugPrintPower() - ", StringComparison.Ordinal);
		if (num8 < 0)
		{
			ParsePlayerName(line);
			return;
		}
		text = line;
		localController = num8 + "GameState.DebugPrintPower() - ".Length;
		string text4 = text.Substring(localController, text.Length - localController).Trim();
		lock (_sync)
		{
			MarkMutation();
		}
		lock (_sync)
		{
			if (text4 == "CREATE_GAME")
			{
				ResetState();
				return;
			}
			if (text4 == "RESET_GAME")
			{
				ResetForRewindSnapshot();
				return;
			}
			if (_boxNativeOrder && text4 == "BLOCK_END")
			{
				if (_freezePlayedCardIdsAtFirstBlockEnd)
				{
					_boxUnfinishedPlayed.Clear();
				}
				_boxPlayBlocks.TryPop(out Dictionary<string, object> _);
				return;
			}
			if (_boxNativeOrder && text4.StartsWith("BLOCK_START ", StringComparison.Ordinal) && _boxPlayBlocks.Count >= 512)
			{
				throw new InvalidDataException("最强AI3.0 日志动作嵌套超出已验证边界。");
			}
			Match match6 = ActionBlockStartRegex().Match(text4);
			bool flag;
			if (match6.Success)
			{
				int num9 = ParseEntityId(match6.Groups[2].Value);
				int num10 = ParseEntityId(match6.Groups[3].Value);
				flag = num9 > 0;
				if (flag)
				{
					bool flag4;
					switch (match6.Groups[1].Value)
					{
					case "PLAY":
					case "ATTACK":
					case "POWER":
						flag4 = true;
						break;
					default:
						flag4 = false;
						break;
					}
					flag = flag4;
				}
				if (flag)
				{
					_lastActionPriorityEntityId = ((num10 > 0) ? num10 : num9);
					_actionSequence++;
					_lastActionSequenceByPriorityEntity[_lastActionPriorityEntityId] = _actionSequence;
				}
				Dictionary<string, object> dictionary = ((num9 > 0 && match6.Groups[1].Value == "PLAY") ? TrackPlayedCard(GetOrCreate(num9)) : null);
				if (_boxNativeOrder)
				{
					_boxPlayBlocks.Push(dictionary);
				}
				if (_freezePlayedCardIdsAtFirstBlockEnd && dictionary != null)
				{
					_boxUnfinishedPlayed.Add(dictionary);
				}
				if (match6.Groups[1].Value == "ATTACK" && _battlegroundsCombatPairActive)
				{
					FreezeBattlegroundsCombatLineup();
				}
				return;
			}
			if (_boxNativeOrder && text4.StartsWith("BLOCK_START ", StringComparison.Ordinal))
			{
				_boxPlayBlocks.Push(null);
				return;
			}
			Match match7 = PlayerEntityRegex().Match(text4);
			if (match7.Success)
			{
				_currentEntityId = int.Parse(match7.Groups[1].Value, CultureInfo.InvariantCulture);
				PowerEntity orCreate = GetOrCreate(_currentEntityId);
				if (match7.Groups[3].Success && match7.Groups[4].Success)
				{
					orCreate.Tags["_GAME_ACCOUNT_ID_LO"] = LowUInt32(match7.Groups[4].Value);
					orCreate.Tags["_GAME_ACCOUNT_ID_HI"] = LowUInt32(match7.Groups[3].Value);
				}
				return;
			}
			Match match8 = CreateEntityRegex().Match(text4);
			if (match8.Success)
			{
				Group obj;
				if (match8.Groups[1].Success)
				{
					obj = match8.Groups[1];
				}
				else
				{
					obj = (match8.Groups[2].Success ? match8.Groups[2] : match8.Groups[3]);
				}
				_currentEntityId = int.Parse(obj.Value, CultureInfo.InvariantCulture);
				if (match8.Groups[1].Success)
				{
					_gameEntityId = _currentEntityId;
				}
				PowerEntity orCreate2 = GetOrCreate(_currentEntityId);
				if (match8.Groups[4].Success)
				{
					orCreate2.CardId = match8.Groups[4].Value;
				}
				return;
			}
			Match match9 = FullEntityUpdateRegex().Match(text4);
			if (match9.Success)
			{
				_currentEntityId = ResolveUpdatedEntityId(match9.Groups[1].Value);
				if (_currentEntityId <= 0)
				{
					return;
				}
				PowerEntity orCreate3 = GetOrCreate(_currentEntityId);
				if (_preserveRewindPlayerTags && orCreate3.StringTag("CARDTYPE") == "PLAYER" && _rewindEntityMetadata.ContainsKey(orCreate3.Id))
				{
					_currentEntityId = 0;
					return;
				}
				object valueOrDefault = orCreate3.Tags.GetValueOrDefault("_GAME_ACCOUNT_ID_HI");
				object valueOrDefault2 = orCreate3.Tags.GetValueOrDefault("_GAME_ACCOUNT_ID_LO");
				orCreate3.Tags.Clear();
				if (valueOrDefault != null)
				{
					orCreate3.Tags["_GAME_ACCOUNT_ID_HI"] = valueOrDefault;
				}
				if (valueOrDefault2 != null)
				{
					orCreate3.Tags["_GAME_ACCOUNT_ID_LO"] = valueOrDefault2;
				}
				RestoreRewindZeroTags(orCreate3);
				if (!string.IsNullOrWhiteSpace(match9.Groups[2].Value))
				{
					orCreate3.CardId = match9.Groups[2].Value;
				}
				CompletePlayedCardIds(orCreate3);
				return;
			}
			Match match10 = ShowEntityRegex().Match(text4);
			if (match10.Success)
			{
				_currentEntityId = ParseEntityId(match10.Groups[1].Value);
				if (_currentEntityId > 0)
				{
					PowerEntity orCreate4 = GetOrCreate(_currentEntityId);
					orCreate4.CardId = match10.Groups[2].Value;
					CompletePlayedCardIds(orCreate4);
					CompleteRevealedSecretPlay(orCreate4);
				}
				return;
			}
			Match match11 = ChangeEntityRegex().Match(text4);
			if (match11.Success)
			{
				_currentEntityId = ParseEntityId(match11.Groups[1].Value);
				if (_currentEntityId <= 0)
				{
					return;
				}
				if (_captureBattlegroundsBoundaries)
				{
					if (_battlegroundsTransformedEntityIds.Count >= 20000 && !_battlegroundsTransformedEntityIds.Contains(_currentEntityId))
					{
						throw new InvalidDataException("战棋变形实体记录超出边界。");
					}
					_battlegroundsTransformedEntityIds.Add(_currentEntityId);
				}
				PowerEntity orCreate5 = GetOrCreate(_currentEntityId);
				orCreate5.CardId = match11.Groups[2].Value;
				CompletePlayedCardIds(orCreate5);
				return;
			}
			Match match12 = HideEntityRegex().Match(text4);
			if (match12.Success)
			{
				_currentEntityId = ParseEntityId(match12.Groups[1].Value);
				if (_currentEntityId > 0)
				{
					ApplyTag(GetOrCreate(_currentEntityId), match12.Groups[2].Value, match12.Groups[3].Value.Trim());
				}
				return;
			}
			Match match13 = InlineTagRegex().Match(text4);
			if (match13.Success && _currentEntityId > 0)
			{
				ApplyTag(GetOrCreate(_currentEntityId), match13.Groups[1].Value, match13.Groups[2].Value);
				return;
			}
			Match match14 = TagChangeRegex().Match(text4);
			if (!match14.Success && _applyDormantCachedTags)
			{
				match14 = DormantCachedTagRegex().Match(text4);
				if (match14.Success && match14.Groups[3].Value.Trim() == "0")
				{
					return;
				}
			}
			if (!match14.Success)
			{
				return;
			}
			string text5 = match14.Groups[1].Value.Trim();
			int num11 = ParseEntityId(text5);
			if (num11 <= 0 && _namedEntities.TryGetValue(text5, out var value3))
			{
				if (_deferInferredPlayerTagBatch && _newPlayerNamesInPowerList.Contains(text5))
				{
					return;
				}
				num11 = value3;
			}
			if (num11 <= 0 && TryResolveOpponentBattleTag(text5, out var entityId))
			{
				if (_deferInferredPlayerTag)
				{
					if (_deferInferredPlayerTagBatch && _hasNativePowerList)
					{
						_newPlayerNamesInPowerList.Add(text5);
					}
					return;
				}
				num11 = entityId;
			}
			if (num11 <= 0)
			{
				return;
			}
			PowerEntity orCreate6 = GetOrCreate(num11);
			string value4 = match14.Groups[2].Value;
			ApplyTag(orCreate6, value4, match14.Groups[3].Value.Trim());
			flag = _captureBattlegroundsBoundaries;
			if (flag)
			{
				bool flag4 = ((value4 == "PLAYER_LEADERBOARD_PLACE" || value4 == "HERO_POWER_ENTITY") ? true : false);
				flag = flag4;
			}
			if (flag && orCreate6.StringTag("CARDTYPE") == "HERO")
			{
				localController = orCreate6.IntTag("PLAYER_ID");
				if (localController >= 1 && localController <= 8)
				{
					int key2 = orCreate6.IntTag("PLAYER_ID");
					BattlegroundsHeroTagUpdates battlegroundsHeroTagUpdates = _battlegroundsHeroTagUpdates.GetValueOrDefault(key2) ?? new BattlegroundsHeroTagUpdates();
					_battlegroundsHeroTagUpdates[key2] = ((value4 == "PLAYER_LEADERBOARD_PLACE") ? battlegroundsHeroTagUpdates with
					{
						Rank = orCreate6.IntTag(value4),
						RankSource = num11
					} : battlegroundsHeroTagUpdates with
					{
						Power = orCreate6.IntTag(value4),
						PowerSource = num11
					});
				}
			}
		}
	}

	private void ParsePlayerName(string line)
	{
		Match match = PlayerNameRegex().Match(line);
		if (!match.Success)
		{
			return;
		}
		lock (_sync)
		{
			int playerId = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
			string text = match.Groups[2].Value.Trim();
			PowerEntity powerEntity = _entities.Values.FirstOrDefault((PowerEntity entity) => entity.IntTag("PLAYER_ID") == playerId);
			if (powerEntity != null)
			{
				_namedEntities[text] = powerEntity.Id;
				_newPlayerNamesInPowerList.Remove(text);
				if (text.Equals(_battleTag, StringComparison.OrdinalIgnoreCase))
				{
					_localController = powerEntity.Controller;
				}
			}
		}
	}

	private void RecordPresentedMulliganPlayerName(string message)
	{
		if (!message.StartsWith("TAG_CHANGE ", StringComparison.Ordinal) || !message.Contains(" tag=MULLIGAN_STATE ", StringComparison.Ordinal))
		{
			return;
		}
		Match match = TagChangeRegex().Match(message);
		if (!match.Success)
		{
			return;
		}
		string text = match.Groups[1].Value.Trim();
		lock (_sync)
		{
			if (!_namedEntities.ContainsKey(text) && !text.Equals(_battleTag, StringComparison.OrdinalIgnoreCase))
			{
				TryResolveOpponentBattleTag(text, out var _);
			}
		}
	}

	private void ApplyTag(PowerEntity entity, string tag, string rawValue)
	{
		string lastKnownZone = entity.LastKnownZone;
		int num = entity.IntTag("BACON_CURRENT_COMBAT_PLAYER_ID");
		string text = NormalizeTagValue(tag, rawValue);
		bool flag = tag.Equals("CONTROLLER", StringComparison.OrdinalIgnoreCase) && lastKnownZone == "DECK";
		if (flag)
		{
			int controller = entity.Controller;
			bool flag2 = (uint)(controller - 1) <= 1u;
			flag = flag2;
		}
		int result = default;
		bool flag3 = flag && int.TryParse(text, out result);
		if (flag3)
		{
			bool flag2 = (uint)(result - 1) <= 1u;
			flag3 = flag2;
		}
		if (flag3 && result != entity.Controller)
		{
			((entity.Controller == 1) ? _controller1Deck : _controller2Deck).Pop(entity.CardId);
			if (_boxNativeOrder)
			{
				((result == 1) ? _controller1Deck : _controller2Deck).Push(entity.CardId);
			}
		}
		entity.Tags[tag] = (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result2) ? ((object)result2) : text);
		if (_captureBattlegroundsBoundaries && tag == "TURN" && entity.Id == _gameEntityId && result2 > 0 && result2 % 2 == 1 && result2 != _battlegroundsInitialRecruitTurn)
		{
			_battlegroundsInitialRecruitTurn = result2;
			_battlegroundsInitialRecruitEntities = _entities.Values.Select(ToPayloadWithAttachments).ToArray();
		}
		if (_boxNativeOrder && (object)_terminalState == null && tag == "STATE" && text == "COMPLETE" && entity.StringTag("CARDTYPE") == "GAME")
		{
			_terminalState = new PowerLogTerminalState(DateTimeOffset.UtcNow, entity.Id, entity.IntTag("TURN"), _stateRevision);
			TerminalStateObserved?.Invoke(_terminalState);
		}
		if (tag.Equals("ENTITY_ID", StringComparison.OrdinalIgnoreCase))
		{
			entity.Tags[tag] = entity.Id;
		}
		if (tag.Equals("PLAYER_ID", StringComparison.OrdinalIgnoreCase) || tag.Equals("CONTROLLER", StringComparison.OrdinalIgnoreCase) || tag.Equals("CARDTYPE", StringComparison.OrdinalIgnoreCase))
		{
			TryResolveAuthoritativeLocalController();
		}
		if (tag.Equals("ZONE", StringComparison.OrdinalIgnoreCase) && !lastKnownZone.Equals(rawValue, StringComparison.OrdinalIgnoreCase))
		{
			entity.LastKnownZone = rawValue;
			entity.ZoneEntrySequence = ++_zoneEntrySequence;
			TrackDeckTransition(entity, lastKnownZone, rawValue);
			if (rawValue.Equals("GRAVEYARD", StringComparison.OrdinalIgnoreCase))
			{
				entity.EnterZoneIndex = ++_graveyardEnterIndex;
				entity.EnterZoneTurn = CurrentRoundTurn();
			}
		}
		if (tag.Equals("BACON_CURRENT_COMBAT_PLAYER_ID", StringComparison.OrdinalIgnoreCase) && IsLocalBattlegroundsPlayer(entity))
		{
			int num2 = entity.IntTag("BACON_CURRENT_COMBAT_PLAYER_ID");
			if (num <= 0 && num2 > 0)
			{
				_battlegroundsCombatSequence++;
				_battlegroundsInitialCombatOpponentLineup.Clear();
				_battlegroundsInitialCombatOpponentEntities.Clear();
				_battlegroundsInitialCombatLineupLocked = false;
				_battlegroundsCombatPairActive = true;
				_battlegroundsCombatSnapshotReady = false;
				_battlegroundsCombatOrder = Array.Empty<int>();
				_battlegroundsCombatOpponentId = entity.IntTag("NEXT_OPPONENT_PLAYER_ID");
				PowerEntity? valueOrDefault = _entities.GetValueOrDefault(_gameEntityId);
				_battlegroundsCombatRound = Math.Max(1, (valueOrDefault == null) ? 1 : (valueOrDefault.IntTag("TURN") / 2));
			}
			else if (num2 <= 0)
			{
				_battlegroundsCombatPairActive = false;
				_battlegroundsInitialCombatLineupLocked = true;
			}
		}
		if (_battlegroundsCombatPairActive && !_battlegroundsInitialCombatLineupLocked)
		{
			flag3 = entity.Id == _gameEntityId && tag == "STEP";
			if (flag3)
			{
				flag = ((rawValue == "MAIN_START" || rawValue == "MAIN_ACTION") ? true : false);
				flag3 = flag;
			}
			if (flag3)
			{
				FreezeBattlegroundsCombatLineup();
			}
			if (tag.Equals("COPIED_FROM_ENTITY_ID", StringComparison.OrdinalIgnoreCase) && entity.IntTag("COPIED_FROM_ENTITY_ID") > 0 && IsBattlegroundsOpponentCombatClone(entity))
			{
				CaptureInitialCombatClone(entity);
			}
			else if (_battlegroundsInitialCombatOpponentLineup.ContainsKey(entity.Id))
			{
				CaptureInitialCombatClone(entity);
			}
			int num3 = entity.IntTag("ATTACHED");
			if (num3 > 0 && _battlegroundsInitialCombatOpponentLineup.ContainsKey(num3) && _entities.TryGetValue(num3, out PowerEntity value))
			{
				_battlegroundsInitialCombatOpponentLineup[num3] = ToPayloadWithAttachments(value);
				_battlegroundsInitialCombatOpponentEntities[num3] = CloneMap(_battlegroundsInitialCombatOpponentLineup[num3]);
				_battlegroundsInitialCombatOpponentEntities[entity.Id] = ToPayloadWithAttachments(entity);
			}
		}
	}

	private void CaptureInitialCombatClone(PowerEntity entity)
	{
		Dictionary<string, object> dictionary = ToPayloadWithAttachments(entity);
		_battlegroundsInitialCombatOpponentLineup[entity.Id] = dictionary;
		_battlegroundsInitialCombatOpponentEntities[entity.Id] = CloneMap(dictionary);
		foreach (PowerEntity item in _entities.Values.Where((PowerEntity candidate) => candidate.IntTag("ATTACHED") == entity.Id && IsAttachment(candidate)))
		{
			_battlegroundsInitialCombatOpponentEntities[item.Id] = ToPayloadWithAttachments(item);
		}
	}

	private void FreezeBattlegroundsCombatLineup()
	{
		if (_battlegroundsInitialCombatLineupLocked)
		{
			return;
		}
		_battlegroundsInitialCombatLineupLocked = true;
		_battlegroundsCombatSnapshotReady = true;
		int opponentController = _battlegroundsInitialCombatOpponentLineup.Values.Select((Dictionary<string, object> e) => ReadPayloadInt(e, "CONTROLLER")).FirstOrDefault();
		if (_captureBattlegroundsDuosMetadata)
		{
			int[] array = (from e in _entities.Values
				where e.Controller != _localController && (opponentController == 0 || e.Controller == opponentController) && e.StringTag("CARDTYPE") == "HERO" && e.StringTag("ZONE") == "PLAY" && e.IntTag("BACON_COMBAT_PHASE_HERO") > 0
				select e.IntTag("PLAYER_ID") into id
				where id >= 1 && id <= 8
				select id).Distinct().ToArray();
			_battlegroundsCombatOpponentId = ((array.Length == 1) ? array[0] : 0);
		}
		if (_captureBattlegroundsBoundaries)
		{
			int[] source = BoxEntityOrder.Enumerate(_entities.Keys);
			_battlegroundsCombatOrder = BoxEntityOrder.Enumerate(source.Where((int id) => _entities[id].StringTag("ZONE") == "PLAY" && _entities[id].Controller == opponentController)).Where(_battlegroundsInitialCombatOpponentLineup.ContainsKey).ToArray();
		}
	}

	private bool IsLocalBattlegroundsPlayer(PowerEntity entity)
	{
		if (_localController > 0 && entity.Controller == _localController)
		{
			return entity.StringTag("CARDTYPE").Equals("PLAYER", StringComparison.OrdinalIgnoreCase);
		}
		return false;
	}

	private bool IsBattlegroundsOpponentCombatClone(PowerEntity entity)
	{
		if (_localController > 0 && entity.Controller > 0 && entity.Controller != _localController && entity.StringTag("CARDTYPE").Equals("MINION", StringComparison.OrdinalIgnoreCase) && entity.StringTag("ZONE").Equals("PLAY", StringComparison.OrdinalIgnoreCase))
		{
			int num = entity.IntTag("ZONE_POSITION");
			if (num >= 1)
			{
				return num <= 7;
			}
			return false;
		}
		return false;
	}

	private static int ReadPayloadInt(IReadOnlyDictionary<string, object> payload, string key)
	{
		if (!payload.TryGetValue(key, out object value))
		{
			return 0;
		}
		return Convert.ToInt32(value, CultureInfo.InvariantCulture);
	}

	private int CurrentRoundTurn()
	{
		PowerEntity powerEntity = _entities.Values.FirstOrDefault((PowerEntity entity) => entity.StringTag("CARDTYPE") == "GAME");
		int num = powerEntity?.IntTag("NUM_TURNS_IN_PLAY") ?? 0;
		if (num <= 0)
		{
			num = powerEntity?.IntTag("TURN") ?? 0;
		}
		return Math.Max(1, Math.Max(1, num) / 2 + 1);
	}

	internal static string NormalizeTagValue(string tag, string value)
	{
		if (!tag.Equals("CARDRACE", StringComparison.OrdinalIgnoreCase) || !value.Equals("BEAST", StringComparison.OrdinalIgnoreCase))
		{
			return value;
		}
		return "PET";
	}

	private void TrackDeckTransition(PowerEntity entity, string oldZone, string newZone)
	{
		int controller = entity.Controller;
		if ((uint)(controller - 1) <= 1u)
		{
			DeckCounter deckCounter = ((entity.Controller == 1) ? _controller1Deck : _controller2Deck);
			if (oldZone == "DECK" && newZone != "DECK")
			{
				deckCounter.Pop(entity.CardId);
			}
			if (!string.IsNullOrWhiteSpace(oldZone) && oldZone != "DECK" && newZone == "DECK")
			{
				deckCounter.Push(entity.CardId);
			}
		}
	}

	private Dictionary<string, object>? TrackPlayedCard(PowerEntity entity)
	{
		int controller = entity.Controller;
		if ((uint)(controller - 1) > 1u)
		{
			return null;
		}
		PowerEntity powerEntity = FindPlayer(entity.Controller);
		int num = ResolvePlayedTurn(powerEntity?.IntTag("TURN") ?? 0, powerEntity?.IntTag("NUM_TURNS_IN_PLAY") ?? 0, powerEntity?.IntTag("FIRST_PLAYER") ?? 0);
		Dictionary<string, object> dictionary = new Dictionary<string, object>
		{
			["ENTITY_ID"] = entity.Id,
			["_PLAYED_TURN"] = num
		};
		if (!string.IsNullOrWhiteSpace(entity.CardId))
		{
			dictionary["_CARD_ID"] = entity.CardId;
		}
		List<Dictionary<string, object>> list = ((entity.Controller == _localController) ? _myPlayed : _opponentPlayed);
		list.Add(dictionary);
		if (_boxNativeOrder && list.Count > 100)
		{
			list.RemoveRange(0, list.Count - 100);
		}
		return dictionary;
	}

	private void CompletePlayedCardIds(PowerEntity entity)
	{
		if (string.IsNullOrWhiteSpace(entity.CardId))
		{
			return;
		}
		IEnumerable<Dictionary<string, object>> source;
		if (!_boxNativeOrder)
		{
			IEnumerable<Dictionary<string, object>> enumerable = _myPlayed.Concat(_opponentPlayed);
			source = enumerable;
		}
		else
		{
			IEnumerable<Dictionary<string, object>> enumerable2;
			IEnumerable<Dictionary<string, object>> enumerable;
			if (!_freezePlayedCardIdsAtFirstBlockEnd)
			{
				enumerable2 = _boxPlayBlocks.OfType<Dictionary<string, object>>();
			}
			else
			{
				enumerable = _boxUnfinishedPlayed;
				enumerable2 = enumerable;
			}
			enumerable = enumerable2;
			source = enumerable;
		}
		foreach (Dictionary<string, object> item in source.Where((Dictionary<string, object> entry) => entry.TryGetValue("ENTITY_ID", out var value) && value is int num && num == entity.Id && !entry.ContainsKey("_CARD_ID")))
		{
			item["_CARD_ID"] = entity.CardId;
		}
	}

	private void CompleteRevealedSecretPlay(PowerEntity entity)
	{
		if (_boxNativeOrder && !_arenaEntityGroups && !string.IsNullOrWhiteSpace(entity.CardId) && !(entity.StringTag("ZONE") != "SECRET") && entity.IntTag("SECRET") == 1)
		{
			Dictionary<string, object> dictionary = ((entity.Controller == _localController) ? _myPlayed : _opponentPlayed).LastOrDefault((Dictionary<string, object> candidate) => candidate.TryGetValue("ENTITY_ID", out var value) && value is int num && num == entity.Id);
			if (dictionary != null && !dictionary.ContainsKey("_CARD_ID"))
			{
				dictionary["_CARD_ID"] = entity.CardId;
			}
		}
	}

	private PowerEntity? FindPlayer(int controller)
	{
		return _entities.Values.FirstOrDefault((PowerEntity entity) => entity.StringTag("CARDTYPE") == "PLAYER" && entity.Controller == controller);
	}

	private void TryResolveAuthoritativeLocalController()
	{
		if (_authoritativeLocalPlayerId <= 0)
		{
			return;
		}
		PowerEntity powerEntity = _entities.Values.FirstOrDefault((PowerEntity entity) => entity.IntTag("PLAYER_ID") == _authoritativeLocalPlayerId);
		if (powerEntity != null && powerEntity.Controller > 0)
		{
			_localController = powerEntity.Controller;
			if (_choiceByController.TryGetValue(_localController, out TrackedChoice value) && _choiceId != value.Id)
			{
				ApplyTrackedChoice(value);
			}
		}
	}

	private int ResolveChoicePlayerController(string playerName)
	{
		if (_namedEntities.TryGetValue(playerName, out var value) && _entities.TryGetValue(value, out PowerEntity value2) && value2.Controller > 0)
		{
			return value2.Controller;
		}
		if (!playerName.Equals(_battleTag, StringComparison.OrdinalIgnoreCase) || _localController <= 0)
		{
			return 0;
		}
		return _localController;
	}

	private void ApplyTrackedChoice(TrackedChoice choice)
	{
		_choiceId = choice.Id;
		_choiceSourceEntityId = choice.SourceEntityId;
		_choiceType = choice.Type;
		_choiceCountMin = choice.CountMin;
		_choiceCountMax = choice.CountMax;
		_choiceEntityIds.Clear();
		_choiceEntityOrder.Clear();
		foreach (int entityId in choice.EntityIds)
		{
			if (_choiceEntityIds.Add(entityId))
			{
				_choiceEntityOrder.Add(entityId);
			}
		}
		_acceptingChoiceDetails = true;
		MarkMutation();
	}

	private bool IsLocalChoicePlayer(string playerName)
	{
		if (playerName.Equals(_battleTag, StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}
		if (_localController > 0 && _namedEntities.TryGetValue(playerName, out var value) && _entities.TryGetValue(value, out PowerEntity value2))
		{
			return value2.Controller == _localController;
		}
		return false;
	}

	private bool TryResolveOpponentBattleTag(string entityName, out int entityId)
	{
		entityId = 0;
		int num = entityName.LastIndexOf('#');
		int num3;
		if (num > 0 && num != entityName.Length - 1)
		{
			int num2 = num + 1;
			num3 = ((!int.TryParse(entityName.Substring(num2, entityName.Length - num2), NumberStyles.None, CultureInfo.InvariantCulture, out var _)) ? 1 : 0);
		}
		else
		{
			num3 = 1;
		}
		bool flag = (byte)num3 != 0;
		if (!flag)
		{
			int result = _localController;
			bool flag2 = (uint)(result - 1) <= 1u;
			flag = !flag2;
		}
		if (flag)
		{
			return false;
		}
		PowerEntity powerEntity = FindPlayer((_localController != 1) ? 1 : 2);
		if (powerEntity == null)
		{
			return false;
		}
		_namedEntities[entityName] = powerEntity.Id;
		entityId = powerEntity.Id;
		return true;
	}

	private int ResolveUpdatedEntityId(string descriptor)
	{
		int value = ParseEntityId(descriptor);
		if (value > 0)
		{
			return value;
		}
		string text = descriptor.Trim();
		if (_namedEntities.TryGetValue(text, out value))
		{
			return value;
		}
		foreach (var (text3, result) in _namedEntities)
		{
			int num2 = text3.LastIndexOf('#');
			if (num2 > 0 && BattleTagRegex().IsMatch(text3) && text.Equals(text3.Substring(0, num2), StringComparison.OrdinalIgnoreCase))
			{
				return result;
			}
		}
		int localController = _localController;
		if ((uint)(localController - 1) > 1u)
		{
			return 0;
		}
		int num3 = _battleTag.LastIndexOf('#');
		string value2 = ((num3 > 0) ? _battleTag.Substring(0, num3) : _battleTag);
		int controller = (text.Equals(value2, StringComparison.OrdinalIgnoreCase) ? _localController : ((_localController != 1) ? 1 : 2));
		return FindPlayer(controller)?.Id ?? 0;
	}

	internal static int ResolvePlayedTurn(int playerTurn, int numTurnsInPlay, int firstPlayer)
	{
		if (playerTurn <= 0)
		{
			return Math.Max(1, (Math.Max(0, numTurnsInPlay) + 1) / 2 + ((firstPlayer == 0 && numTurnsInPlay > 0) ? 1 : 0));
		}
		return playerTurn + ((firstPlayer != 1) ? 1 : 0);
	}

	internal static bool ShouldIncludeInGraveyard(string cardType)
	{
		return cardType.Equals("MINION", StringComparison.OrdinalIgnoreCase);
	}

	private object[] FilterGraveyard(int controller)
	{
		object[] array = Filter((PowerEntity entity) => entity.Controller == controller && entity.StringTag("ZONE") == "GRAVEYARD" && ShouldIncludeInGraveyard(entity.StringTag("CARDTYPE")));
		if (!_limitGraveyardTo100 || array.Length <= 100)
		{
			return array;
		}
		return array[^100..];
	}

	private object[] Filter(Func<PowerEntity, bool> predicate)
	{
		return (from entity in _entities.Values.Where(predicate)
			orderby entity.ZoneEntrySequence, entity.Id
			select entity).Select(ToPayloadWithAttachments).ToArray();
	}

	private int GetArenaChoiceAssembleTargetId()
	{
		if (!_boxNativeOrder || !_arenaEntityGroups || _choiceType != "GENERAL" || !_entities.TryGetValue(_choiceSourceEntityId, out PowerEntity value) || !_choiceEntityIds.Any((int id) => _entities.TryGetValue(id, out PowerEntity value3) && value3.IntTag("CRAFTABLE_OUTPUT_POWER") == 1 && (value3.IntTag("CRAFTABLE_FIRST_HALF_DBID") == 1 || value3.IntTag("CRAFTABLE_SECOND_HALF_DBID") == 1)))
		{
			return 0;
		}
		int num = value.IntTag("ASSEMBLE_TARGET");
		if (!_entities.TryGetValue(num, out PowerEntity value2) || value2.Controller != value.Controller || !(value2.StringTag("ZONE") == "SETASIDE") || !(value2.StringTag("CARDTYPE") == "MINION") || value2.IntTag("CRAFTABLE_OUTPUT_POWER") != 1)
		{
			return 0;
		}
		return num;
	}

	private void ApplyBoxEntityOrder(Dictionary<string, object?> groups, int assembleTargetId)
	{
		int[] source = BoxEntityOrder.Enumerate(_entities.Keys);
		if (groups["others"] is object[] array && array.Length > 1)
		{
			Dictionary<int, Dictionary<string, object>> byId = array.Cast<Dictionary<string, object>>().ToDictionary((Dictionary<string, object> e) => (int)e["ENTITY_ID"]);
			int[] array2 = _choiceEntityOrder.Concat(new _003C_003Ez__ReadOnlyArray<int>(new int[2] { _choiceSourceEntityId, assembleTargetId })).Distinct().Where(byId.ContainsKey)
				.ToArray();
			if (array2.Length != array.Length)
			{
				throw new InvalidDataException("Incomplete Box choice entity ordering.");
			}
			groups["others"] = ((IEnumerable<int>)array2).Select((Func<int, object>)((int id) => byId[id])).ToArray();
		}
		Dictionary<(string, int), int[]> dictionary = new Dictionary<(string, int), int[]>();
		string[] array3 = groups.Keys.ToArray();
		foreach (string text in array3)
		{
			string zone;
			if (text.EndsWith("_hands", StringComparison.Ordinal))
			{
				zone = "HAND";
			}
			else if (text.EndsWith("_deck", StringComparison.Ordinal))
			{
				zone = "DECK";
			}
			else if (text.EndsWith("_secrets", StringComparison.Ordinal))
			{
				zone = "SECRET";
			}
			else
			{
				zone = ((text.EndsWith("_lineup", StringComparison.Ordinal) || text.EndsWith("_weapon", StringComparison.Ordinal) || text.EndsWith("_hero_power", StringComparison.Ordinal)) ? "PLAY" : "");
			}
			if (zone.Length == 0 || !(groups[text] is object[] array4) || array4.Length < 2)
			{
				continue;
			}
			bool flag = ((text == "my_hands" || text == "my_deck") ? true : false);
			int controller = ((!flag && !text.EndsWith("_hero_power", StringComparison.Ordinal)) ? (text.StartsWith("my_", StringComparison.Ordinal) ? _localController : ((_localController != 1) ? 1 : 2)) : 0);
			if (!dictionary.TryGetValue((zone, controller), out var value))
			{
				value = (dictionary[(zone, controller)] = BoxEntityOrder.Enumerate(source.Where((int id) => _entities[id].StringTag("ZONE") == zone && (controller == 0 || _entities[id].Controller == controller))));
			}
			Dictionary<int, Dictionary<string, object>> byId2 = array4.Cast<Dictionary<string, object>>().ToDictionary((Dictionary<string, object> e) => (int)e["ENTITY_ID"]);
			object[] array6 = value.Where(byId2.ContainsKey).Select((Func<int, object>)((int id) => byId2[id])).ToArray();
			if (array6.Length != array4.Length)
			{
				throw new InvalidDataException("Incomplete Box entity ordering.");
			}
			groups[text] = array6;
		}
		PowerEntity[] source2 = source.Select((int id) => _entities[id]).Where(IsAttachment).ToArray();
		List<object> list = new List<object>();
		foreach (var (text3, obj2) in groups)
		{
			if (text3 == "others" && !_arenaEntityGroups && obj2 is object[] source3)
			{
				foreach (Dictionary<string, object> item in source3.Cast<Dictionary<string, object>>())
				{
					item.Remove("_ATTACHMENTS");
				}
				continue;
			}
			bool flag;
			switch (text3)
			{
			case "attachments":
			case "my_deck":
			case "opp_deck":
			case "my_graveyard":
			case "opp_graveyard":
				flag = true;
				break;
			default:
				flag = false;
				break;
			}
			if (flag || !(obj2 is object[] source4))
			{
				continue;
			}
			foreach (Dictionary<string, object> parent in source4.Cast<Dictionary<string, object>>())
			{
				PowerEntity[] array7 = source2.Where((PowerEntity e) => e.IntTag("ATTACHED") == (int)parent["ENTITY_ID"]).ToArray();
				parent.Remove("_ATTACHMENTS");
				if (array7.Length != 0)
				{
					parent["_ATTACHMENTS"] = array7.Select((PowerEntity e) => e.Id).ToArray();
					list.AddRange(((IEnumerable<PowerEntity>)array7).Select((Func<PowerEntity, object>)((PowerEntity e) => e.ToPayload())));
				}
			}
		}
		groups["attachments"] = list.ToArray();
	}

	private object[] FilterDeck(Func<PowerEntity, bool> predicate)
	{
		return ((IEnumerable<PowerEntity>)(from entity in _entities.Values.Where(predicate)
			orderby entity.ZoneEntrySequence, entity.Id
			select entity)).Select((Func<PowerEntity, object>)((PowerEntity entity) =>
		{
			Dictionary<string, object> dictionary = new Dictionary<string, object> { ["ENTITY_ID"] = entity.Id };
			if (!string.IsNullOrWhiteSpace(entity.CardId))
			{
				dictionary["_CARD_ID"] = entity.CardId;
			}
			return dictionary;
		})).ToArray();
	}

	internal static int ResolveInitialDeckSize(int currentDeckCount, IReadOnlyDictionary<string, int> pushes, IReadOnlyDictionary<string, int> pops)
	{
		return Math.Max(0, currentDeckCount + pops.Values.Sum() - pushes.Values.Sum());
	}

	private object[] ArrayOf(PowerEntity? entity)
	{
		if (entity != null)
		{
			return new object[1] { ToPayloadWithAttachments(entity) };
		}
		return Array.Empty<object>();
	}

	private Dictionary<string, object> ToPayloadWithAttachments(PowerEntity entity)
	{
		Dictionary<string, object> dictionary = entity.ToPayload();
		int[] array = (from candidate in _entities.Values
			where candidate.IntTag("ATTACHED") == entity.Id && IsAttachment(candidate)
			select candidate.Id).ToArray();
		if (array.Length != 0)
		{
			dictionary["_ATTACHMENTS"] = array;
		}
		return dictionary;
	}

	private static bool IsLineup(PowerEntity entity, int controller)
	{
		bool flag = entity.Controller == controller && entity.StringTag("ZONE") == "PLAY";
		if (flag)
		{
			string text = entity.StringTag("CARDTYPE");
			bool flag2 = ((text == "MINION" || text == "LOCATION") ? true : false);
			flag = flag2;
		}
		return flag;
	}

	private bool IsAttachment(PowerEntity entity)
	{
		int num = entity.IntTag("ATTACHED");
		if (!_entities.TryGetValue(num, out PowerEntity value))
		{
			return false;
		}
		return ShouldIncludeInAttachments(num, entity.StringTag("ZONE"), value.StringTag("ZONE"), value.StringTag("CARDTYPE"), _arenaEntityGroups || _includeSecretParentAttachments);
	}

	internal static bool ShouldIncludeInAttachments(int attachedEntityId)
	{
		return attachedEntityId > 0;
	}

	internal static bool ShouldIncludeInAttachments(int attachedEntityId, string parentCardType)
	{
		bool flag = ShouldIncludeInAttachments(attachedEntityId);
		if (flag)
		{
			bool flag2 = ((parentCardType == "PLAYER" || parentCardType == "GAME") ? true : false);
			flag = !flag2;
		}
		return flag;
	}

	internal static bool ShouldIncludeInAttachments(int attachedEntityId, string attachmentZone, string parentZone, string parentCardType, bool allowSecretParent = false)
	{
		if (ShouldIncludeInAttachments(attachedEntityId) && attachmentZone.Equals("PLAY", StringComparison.OrdinalIgnoreCase) && !parentCardType.Equals("GAME", StringComparison.OrdinalIgnoreCase))
		{
			if (!parentCardType.Equals("PLAYER", StringComparison.OrdinalIgnoreCase) && !parentZone.Equals("PLAY", StringComparison.OrdinalIgnoreCase) && !parentZone.Equals("HAND", StringComparison.OrdinalIgnoreCase))
			{
				if (allowSecretParent && parentZone.Equals("SECRET", StringComparison.OrdinalIgnoreCase))
				{
					return parentCardType.Equals("SPELL", StringComparison.OrdinalIgnoreCase);
				}
				return false;
			}
			return true;
		}
		return false;
	}

	internal static bool ShouldIncludeChoiceEntityInOthers(int entityId, IReadOnlySet<int> activeChoiceEntityIds, string choiceType)
	{
		if (entityId > 0 && string.Equals(choiceType, "GENERAL", StringComparison.OrdinalIgnoreCase))
		{
			return activeChoiceEntityIds.Contains(entityId);
		}
		return false;
	}

	private static bool IsHeroEntity(PowerEntity entity)
	{
		string text = entity.StringTag("CARDTYPE");
		if (text == "HERO" || text == "HERO_POWER")
		{
			return true;
		}
		return false;
	}

	internal static bool ShouldIncludeChoiceSourceInOthers(int entityId, int choiceSourceEntityId, string zone, string cardType, bool hasAttachedTag, bool allowGraveyardLocationSource = false)
	{
		if ((entityId <= 0 || entityId != choiceSourceEntityId) | hasAttachedTag)
		{
			return false;
		}
		string text = (zone ?? "").Trim().ToUpperInvariant();
		string text2 = (cardType ?? "").Trim().ToUpperInvariant();
		if (allowGraveyardLocationSource && text == "GRAVEYARD" && text2 == "LOCATION")
		{
			return true;
		}
		bool flag;
		switch (text)
		{
		case "HAND":
		case "DECK":
		case "SECRET":
		case "GRAVEYARD":
		case "SETASIDE":
		case "REMOVEDFROMGAME":
			flag = true;
			break;
		default:
			flag = false;
			break;
		}
		if (flag)
		{
			return false;
		}
		flag = text == "PLAY";
		if (flag)
		{
			bool flag2;
			switch (text2)
			{
			case "HERO":
			case "HERO_POWER":
			case "WEAPON":
			case "MINION":
			case "LOCATION":
				flag2 = true;
				break;
			default:
				flag2 = false;
				break;
			}
			flag = flag2;
		}
		if (flag)
		{
			return false;
		}
		flag = ((text2 == "GAME" || text2 == "PLAYER") ? true : false);
		return !flag;
	}

	private PowerEntity GetOrCreate(int id)
	{
		if (!_entities.TryGetValue(id, out PowerEntity value))
		{
			value = new PowerEntity(id);
			if (_rewindEntityMetadata.TryGetValue(id, out RewindEntityMetadata value2))
			{
				value2.Restore(value);
			}
			_entities[id] = value;
		}
		return value;
	}

	private void RestoreRewindZeroTags(PowerEntity entity)
	{
		if (!_rewindEntityMetadata.TryGetValue(entity.Id, out RewindEntityMetadata value))
		{
			return;
		}
		foreach (KeyValuePair<string, object> zeroTag in value.ZeroTags)
		{
			entity.Tags.TryAdd(zeroTag.Key, zeroTag.Value);
		}
	}

	private void RecordBattlegroundsPresentedTriples(string line, string message)
	{
		if (line.Length < 18 || !message.StartsWith("TAG_CHANGE ", StringComparison.Ordinal) || (!message.Contains("tag=TURN ", StringComparison.Ordinal) && !message.Contains("tag=PLAYER_TRIPLES ", StringComparison.Ordinal)))
		{
			return;
		}
		Match match = TagChangeRegex().Match(message);
		if (!match.Success || !int.TryParse(match.Groups[3].Value, out var result))
		{
			return;
		}
		lock (_sync)
		{
			int entityId = ParseEntityId(match.Groups[1].Value);
			string text = line.Substring(2, 16);
			if (match.Groups[2].Value == "TURN" && entityId == _gameEntityId && result > 0 && result % 2 == 1 && result != _battlegroundsPresentedRecruitTurn)
			{
				_battlegroundsPresentedRecruitTurn = result;
				_battlegroundsPresentedRecruitStamp = text;
				_battlegroundsInitialPresentedTriples = Enumerable.Range(1, 8).ToDictionary((int id) => id, (int id) => _battlegroundsPresentedTriples.GetValueOrDefault(id));
				MarkMutation();
			}
			else
			{
				if (!(match.Groups[2].Value == "PLAYER_TRIPLES") || !_entities.TryGetValue(entityId, out PowerEntity hero) || !(hero.StringTag("CARDTYPE") == "HERO"))
				{
					return;
				}
				int num = hero.IntTag("PLAYER_ID");
				if (num < 1 || num > 8)
				{
					return;
				}
				int playerId = hero.IntTag("PLAYER_ID");
				if (result != 0 || !(hero.StringTag("ZONE") == "REMOVEDFROMGAME") || !_entities.Values.Any((PowerEntity candidate) =>
				{
					bool flag = candidate.StringTag("CARDTYPE") == "HERO" && candidate.IntTag("PLAYER_ID") == playerId && candidate.Controller == hero.Controller && candidate.IntTag("REPLACEMENT_ENTITY") == 1 && candidate.IntTag("COPIED_FROM_ENTITY_ID") == entityId;
					if (flag)
					{
						string text2 = candidate.StringTag("ZONE");
						bool flag2 = ((text2 == "PLAY" || text2 == "SETASIDE") ? true : false);
						flag = flag2;
					}
					return flag;
				}))
				{
					_battlegroundsPresentedTriples[playerId] = result;
					if (_battlegroundsInitialPresentedTriples != null && text == _battlegroundsPresentedRecruitStamp)
					{
						_battlegroundsInitialPresentedTriples[playerId] = result;
					}
					MarkMutation();
				}
			}
		}
	}

	private void ResetState()
	{
		_invalidHistory = false;
		_battlegroundsInitialRecruitTurn = 0;
		_battlegroundsInitialRecruitEntities = null;
		_battlegroundsPresentedTriples.Clear();
		_battlegroundsHeroTagUpdates.Clear();
		_battlegroundsInitialPresentedTriples = null;
		_battlegroundsPresentedRecruitTurn = 0;
		_battlegroundsPresentedRecruitStamp = "";
		_battlegroundsOptionsId = 0;
		_battlegroundsOptionsPlayers = null;
		_battlegroundsOptionEntityNames.Clear();
		_battlegroundsOptionCardIds.Clear();
		_battlegroundsTransformedEntityIds.Clear();
		_battlegroundsOptionControlCosts.Clear();
		_battlegroundsOptionMainValid = (_battlegroundsOptionPartValid = false);
		_battlegroundsCombatOrder = Array.Empty<int>();
		_battlegroundsCombatOpponentId = 0;
		_battlegroundsCombatRound = 0;
		_battlegroundsCombatSnapshotReady = false;
		_terminalState = null;
		_boxMulliganSnapshots.Clear();
		_readingBoxChoice = false;
		_boxGameMetadata.Clear();
		_entities.Clear();
		_rewindEntityMetadata.Clear();
		_namedEntities.Clear();
		_newPlayerNamesInPowerList.Clear();
		_hasNativePowerList = false;
		_myPlayed.Clear();
		_opponentPlayed.Clear();
		_boxPlayBlocks.Clear();
		_boxUnfinishedPlayed.Clear();
		_controller1Deck.Clear();
		_controller2Deck.Clear();
		_currentEntityId = 0;
		_gameEntityId = 0;
		_localController = 0;
		_authoritativeLocalPlayerId = 0;
		_choiceId = 0;
		_choiceSourceEntityId = 0;
		_choiceType = "";
		_choiceCountMin = 0;
		_choiceCountMax = 0;
		_hearthstoneBuildNumber = 0;
		_lastActionPriorityEntityId = 0;
		_actionSequence = 0L;
		_lastActionSequenceByPriorityEntity.Clear();
		_choiceEntityIds.Clear();
		_choiceEntityOrder.Clear();
		_choiceByController.Clear();
		_battlegroundsInitialCombatOpponentLineup.Clear();
		_battlegroundsInitialCombatOpponentEntities.Clear();
		_parsingChoiceController = 0;
		_acceptingChoiceDetails = false;
		_battlegroundsCombatPairActive = false;
		_battlegroundsInitialCombatLineupLocked = false;
		_battlegroundsCombatSequence = 0L;
		_zoneEntrySequence = 0L;
		_graveyardEnterIndex = -1;
		_stateRevision = 0L;
		_rewindSequence = 0;
		_firstRewindOptions = null;
		_lastMutationAt = DateTimeOffset.MinValue;
	}

	private void ResetForRewindSnapshot()
	{
		_rewindSequence++;
		_boxPlayBlocks.Clear();
		_boxUnfinishedPlayed.Clear();
		_rewindEntityMetadata.Clear();
		foreach (PowerEntity value in _entities.Values)
		{
			_rewindEntityMetadata[value.Id] = RewindEntityMetadata.Capture(value);
		}
		_controller1Deck.Clear();
		_controller2Deck.Clear();
		foreach (PowerEntity item in _entities.Values.Where((PowerEntity entity) =>
		{
			int controller = entity.Controller;
			bool flag = (uint)(controller - 1) <= 1u;
			return flag && entity.StringTag("ZONE") == "DECK" && !string.IsNullOrWhiteSpace(entity.CardId);
		}))
		{
			((item.Controller == 1) ? _controller1Deck : _controller2Deck).Push(item.CardId);
		}
		PowerEntity[] array = _entities.Values.Where((PowerEntity entity) =>
		{
			string text = entity.StringTag("CARDTYPE");
			return (text == "GAME" || text == "PLAYER") ? true : false;
		}).ToArray();
		_entities.Clear();
		PowerEntity[] array2 = array;
		foreach (PowerEntity powerEntity in array2)
		{
			_entities[powerEntity.Id] = powerEntity;
		}
		_currentEntityId = 0;
		_choiceId = 0;
		_choiceSourceEntityId = 0;
		_choiceType = "";
		_choiceCountMin = 0;
		_choiceCountMax = 0;
		_lastActionPriorityEntityId = 0;
		_actionSequence = 0L;
		_lastActionSequenceByPriorityEntity.Clear();
		_choiceEntityIds.Clear();
		_choiceEntityOrder.Clear();
		_choiceByController.Clear();
		_parsingChoiceController = 0;
		_acceptingChoiceDetails = false;
		_boxMulliganSnapshots.Clear();
		_readingBoxChoice = false;
	}

	private void MarkMutation()
	{
		_stateRevision++;
		_lastMutationAt = DateTimeOffset.UtcNow;
	}

	private int ParseEntityId(string value)
	{
		if (int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
		{
			return result;
		}
		Match match = EntityIdRegex().Match(value);
		if (!match.Success)
		{
			if (!(value.Trim() == "GameEntity"))
			{
				return 0;
			}
			return _gameEntityId;
		}
		return int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
	}

	private static uint LowUInt32(string value)
	{
		return (uint)ulong.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
	}

	private static Dictionary<string, object> CloneMap(Dictionary<string, object> source)
	{
		return new Dictionary<string, object>(source, StringComparer.Ordinal);
	}

	private static string? TryResolvePowerLogPath(int processId)
	{
		try
		{
			using Process process = Process.GetProcessById(processId);
			string text = process.MainModule?.FileName;
			if (string.IsNullOrWhiteSpace(text))
			{
				return null;
			}
			string path = Path.Combine(Path.GetDirectoryName(text), "Logs");
			return SelectPowerLogPathForProcessStart(processStartUtc: process.StartTime.ToUniversalTime(), powerLogs: from fileName in Directory.EnumerateFiles(path, "Power.log", SearchOption.AllDirectories)
				select new FileInfo(fileName));
		}
		catch (Exception ex) when ((ex is ArgumentException || ex is InvalidOperationException || ex is IOException || ex is UnauthorizedAccessException) ? true : false)
		{
			return null;
		}
	}

	internal static string? SelectPowerLogPathForProcessStart(IEnumerable<FileInfo> powerLogs, DateTime processStartUtc)
	{
		return (from file in powerLogs
			select new
			{
				File = file,
				DirectoryCreatedUtc = (file.Directory?.CreationTimeUtc ?? DateTime.MinValue)
			} into candidate
			where candidate.DirectoryCreatedUtc >= processStartUtc.AddSeconds(-2.0)
			orderby Math.Abs((candidate.DirectoryCreatedUtc - processStartUtc).TotalMilliseconds), candidate.File.LastWriteTimeUtc descending
			select candidate).FirstOrDefault()?.File.FullName;
	}

	private static Regex CreateEntityRegex()
	{
		return _createEntityRegex;
	}

	private void RecordBattlegroundsInputEntityName(string line)
	{
		Match match = BattlegroundsOptionEntityNameRegex().Match(line);
		if (!match.Success || !int.TryParse(match.Groups[2].Value, out var result))
		{
			return;
		}
		if (line.Contains(" mainEntity=", StringComparison.Ordinal))
		{
			_battlegroundsOptionCardIds[result] = match.Groups[3].Value;
			MarkMutation();
		}
		if (match.Groups[1].Value.StartsWith("UNKNOWN ENTITY", StringComparison.Ordinal))
		{
			return;
		}
		string value = match.Groups[1].Value;
		if (!(_battlegroundsOptionEntityNames.GetValueOrDefault(result) == value))
		{
			if (_battlegroundsOptionEntityNames.Count >= 20000)
			{
				throw new InvalidDataException("战棋选项名称记录超出边界。");
			}
			_battlegroundsOptionEntityNames[result] = value;
			MarkMutation();
		}
	}

	[GeneratedCode("System.Text.RegularExpressions.Generator", "8.0.14.7010")]
	private static Regex BattlegroundsOptionEntityNameRegex()
	{
		return _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__BattlegroundsOptionEntityNameRegex_0.Instance;
	}

	[GeneratedCode("System.Text.RegularExpressions.Generator", "8.0.14.7010")]
	private static Regex FullEntityUpdateRegex()
	{
		return _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__FullEntityUpdateRegex_1.Instance;
	}

	[GeneratedCode("System.Text.RegularExpressions.Generator", "8.0.14.7010")]
	private static Regex PlayerEntityRegex()
	{
		return _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__PlayerEntityRegex_2.Instance;
	}

	[GeneratedCode("System.Text.RegularExpressions.Generator", "8.0.14.7010")]
	private static Regex ShowEntityRegex()
	{
		return _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__ShowEntityRegex_3.Instance;
	}

	[GeneratedCode("System.Text.RegularExpressions.Generator", "8.0.14.7010")]
	private static Regex ChangeEntityRegex()
	{
		return _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__ChangeEntityRegex_4.Instance;
	}

	[GeneratedCode("System.Text.RegularExpressions.Generator", "8.0.14.7010")]
	private static Regex HideEntityRegex()
	{
		return _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__HideEntityRegex_5.Instance;
	}

	[GeneratedCode("System.Text.RegularExpressions.Generator", "8.0.14.7010")]
	private static Regex InlineTagRegex()
	{
		return _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__InlineTagRegex_6.Instance;
	}

	[GeneratedCode("System.Text.RegularExpressions.Generator", "8.0.14.7010")]
	private static Regex TagChangeRegex()
	{
		return _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__TagChangeRegex_7.Instance;
	}

	[GeneratedCode("System.Text.RegularExpressions.Generator", "8.0.14.7010")]
	private static Regex DormantCachedTagRegex()
	{
		return _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__DormantCachedTagRegex_8.Instance;
	}

	[GeneratedCode("System.Text.RegularExpressions.Generator", "8.0.14.7010")]
	private static Regex ActionBlockStartRegex()
	{
		return _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__ActionBlockStartRegex_9.Instance;
	}

	[GeneratedCode("System.Text.RegularExpressions.Generator", "8.0.14.7010")]
	private static Regex EntityIdRegex()
	{
		return _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__EntityIdRegex_10.Instance;
	}

	[GeneratedCode("System.Text.RegularExpressions.Generator", "8.0.14.7010")]
	private static Regex PlayerNameRegex()
	{
		return _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__PlayerNameRegex_11.Instance;
	}

	[GeneratedCode("System.Text.RegularExpressions.Generator", "8.0.14.7010")]
	private static Regex BuildNumberRegex()
	{
		return _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__BuildNumberRegex_12.Instance;
	}

	[GeneratedCode("System.Text.RegularExpressions.Generator", "8.0.14.7010")]
	private static Regex BattleTagRegex()
	{
		return _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__BattleTagRegex_13.Instance;
	}

	[GeneratedCode("System.Text.RegularExpressions.Generator", "8.0.14.7010")]
	private static Regex ChoiceHeaderRegex()
	{
		return _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__ChoiceHeaderRegex_14.Instance;
	}

	[GeneratedCode("System.Text.RegularExpressions.Generator", "8.0.14.7010")]
	private static Regex ChoiceSourceRegex()
	{
		return _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__ChoiceSourceRegex_15.Instance;
	}

	[GeneratedCode("System.Text.RegularExpressions.Generator", "8.0.14.7010")]
	private static Regex ChoiceEntityRegex()
	{
		return _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__ChoiceEntityRegex_16.Instance;
	}

	[GeneratedCode("System.Text.RegularExpressions.Generator", "8.0.14.7010")]
	private static Regex EntitiesChosenRegex()
	{
		return _003CRegexGenerator_g_003EF0886F9691E0C63F17A8CAF4B86AF600F3928C2ACFF2E6E24D7C72157CCD802A7__EntitiesChosenRegex_17.Instance;
	}
}
