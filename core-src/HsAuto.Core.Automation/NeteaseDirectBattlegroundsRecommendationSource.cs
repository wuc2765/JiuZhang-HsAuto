using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Automation.Native;
using HsAuto.Core.Models;
using HsAuto.Core.Strategy;

namespace HsAuto.Core.Automation;

public sealed class NeteaseDirectBattlegroundsRecommendationSource : INeteaseBoxBattlegroundsRecommendationSource, IAsyncDisposable
{
	private sealed record HotStandbyRecovery(string RequestUuid, ZqPredictResponse Response, byte[] RequestJson, byte[] Compressed);

	private sealed record FreshSessionRecoveryAttempt(HotStandbyRecovery? Recovery, int Attempts);

	private sealed record FreshSessionProbe(string RequestUuid, ZqPredictResponse? Response, byte[] RequestJson, byte[] Compressed, Exception? Error);

	private sealed record HotStandbyRearrangementRecovery(string RequestUuid, ZqRearrangeResponse Response, byte[] RequestJson, byte[] Compressed);

	private sealed record ZqPredictResponse
	{
		[JsonPropertyName("status")]
		public bool Status { get; set; }

		[JsonPropertyName("msg")]
		public string Msg { get; set; } = "";

		[JsonPropertyName("ret")]
		public int Ret { get; set; }

		[JsonPropertyName("result")]
		public ZqPredictResult? Result { get; set; }
	}

	private sealed record ZqPredictResult
	{
		[JsonPropertyName("status")]
		public int Status { get; set; }

		[JsonPropertyName("rec")]
		public IReadOnlyList<ZqAction>? Rec { get; set; }
	}

	private sealed record ZqRearrangeResponse
	{
		[JsonPropertyName("status")]
		public bool Status { get; set; }

		[JsonPropertyName("msg")]
		public string Msg { get; set; } = "";

		[JsonPropertyName("ret")]
		public int Ret { get; set; }

		[JsonPropertyName("result")]
		public ZqRearrangeResult? Result { get; set; }
	}

	private sealed record ZqRearrangeResult
	{
		[JsonPropertyName("recommand")]
		public IReadOnlyList<IReadOnlyList<int>>? Recommendations { get; set; }
	}

	internal sealed record ZqAction
	{
		[JsonPropertyName("option")]
		public string Option { get; set; } = "";

		[JsonPropertyName("target")]
		public JsonElement Target { get; set; }

		[JsonPropertyName("position")]
		public int Position { get; set; }

		[JsonExtensionData]
		public Dictionary<string, JsonElement> ExtensionData { get; set; } = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
	}

	internal sealed record CountdownStation(string MatchId, int Turn, int Packet, int[] Order, bool Moved, bool Resumed = false)
	{
		public bool Matches(BattlegroundsGameState state)
		{
			if (state.MatchId == MatchId && state.Turn == Turn)
			{
				return state.Phase == BattlegroundsPhase.Recruit;
			}
			return false;
		}

		public bool Ready(BattlegroundsGameState state)
		{
			int num = ReadStateInt(state, "unity.optionsPacketId", 0);
			if (Matches(state) && !Resumed && Order.Length > 1 && ReadStateDouble(state, "unity.turnTimerRemainingSec", -1.0) > 2.0 && state.DiscoverOptions.Count == 0 && !ReadStateBool(state, "unity.hasChoicePrompt") && num > 0 && (Moved ? (num > Packet) : (num >= Packet)))
			{
				return state.Board.Select((BattlegroundsEntity c) => ParseId(c.EntityId)).SequenceEqual(Order);
			}
			return false;
		}
	}

	private const string SubstepEndpointPath = "/hs/predict/zq_substep";

	private const string RearrangeEndpointPath = "/hs/predict/zq_rearrange";

	private const string AcceptLanguage = "zh-CN,zh;q=0.9";

	private const string RecommendVersion = "1.1.1";

	private const int HotStandbySessionCount = 2;

	internal const int FreshSessionRecoveryWaveSize = 3;

	internal const int FreshSessionRecoveryMaxAttempts = 24;

	internal const int FreshSessionRecoveryMaxRoundsPerFingerprint = 3;

	internal const double FreshSessionRecoveryMinimumRemainingSeconds = 12.5;

	internal static readonly TimeSpan PrimaryTransportAttemptTimeout = TimeSpan.FromSeconds(2.0);

	private static readonly TimeSpan FreshSessionRecoveryMaxElapsed = TimeSpan.FromMilliseconds(1500.0);

	private static readonly TimeSpan FreshSessionRecoveryCooldown = TimeSpan.FromMilliseconds(750.0);

	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
	{
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
	};

	private static readonly int[] SafeRaceFallback = new int[5] { 11, 23, 20, 43, 24 };

	private static readonly string[] BoxMinionOptionalTags = new string[21]
	{
		"AVENGE", "BACON_RALLY", "BATTLECRY", "DEATHRATTLE", "DIVINE_SHIELD", "END_OF_TURN_TRIGGER", "FROZEN", "HAS_DARK_GIFT", "IMMOLATING", "INTERACTABLE_OBJECT",
		"INTERACTABLE_OBJECT_COST", "REBORN", "STEALTH", "TAG_SCRIPT_DATA_NUM_1", "TAG_SCRIPT_DATA_NUM_2", "TAG_SCRIPT_DATA_NUM_3", "TAG_SCRIPT_DATA_NUM_4", "TAUNT", "TRIGGER_VISUAL", "VENOMOUS",
		"WINDFURY"
	};

	private static readonly string[] BoxSpecialOptionalTags = new string[6] { "BACON_COSTS_HEALTH_TO_BUY", "TAG_SCRIPT_DATA_NUM_1", "TAG_SCRIPT_DATA_NUM_2", "TAG_SCRIPT_DATA_NUM_3", "TAG_SCRIPT_DATA_NUM_4", "TRIGGER_VISUAL" };

	private readonly object _sync = new object();

	private readonly SemaphoreSlim _requestGate = new SemaphoreSlim(1, 1);

	private readonly HttpClient _httpClient;

	private readonly NeteasePowerLogStateTracker _tracker;

	private readonly Ai3BattlegroundsStateSource? _native;

	private readonly bool _hotStandbySessionsEnabled;

	private readonly List<string> _hotStandbyRequestUuids = new List<string>();

	private readonly Queue<string> _selectedOptions = new Queue<string>(new _003C_003Ez__ReadOnlyArray<string>(new string[3] { "end_turn", "end_turn", "end_turn" }));

	private readonly Queue<int> _heroHealthHistory = new Queue<int>(new _003C_003Ez__ReadOnlyArray<int>(new int[3] { 30, 30, 30 }));

	private NeteaseDirectRequestProfile? _profile;

	private BattlegroundsGameState? _state;

	private string _requestUuid = "";

	private string _lastRequestFingerprint = "";

	private string _deferredRequestFingerprint = "";

	private Task<NeteaseBoxBattlegroundsReadResult>? _lastRequest;

	private string _lastCompletedPayloadFingerprint = "";

	private long _revision;

	private int _lastMatchTurn;

	private bool _loggedRaceFallback;

	private bool _openingProfileReloaded;

	private int _selectedOptionsTurn;

	private Dictionary<string, object?>? _initialPlayerStates;

	private int _initialPlayerStatesTurn;

	private NeteaseBoxBattlegroundsReadResult? _lastCompletedRead;

	private int _lastCompletedExpectedTurn;

	private NeteaseDirectBattlegroundsRequestBinding? _sameSceneBoxFallbackBinding;

	private readonly List<NeteaseBoxPredictorExchange> _boxPredictorExchanges = new List<NeteaseBoxPredictorExchange>();

	private IDisposable? _boxPredictorExchangeTap;

	private long _boxPredictorExchangeRevision;

	private int _lastExecutedOptionsPacketId;

	private int _lastExecutedGameTurn;

	private int _lastExecutedSourceEntityId;

	private int _lastExecutedActionIndex = -1;

	private bool _lastExecutedBuySourceReachedHand;

	private HashSet<int> _lastExecutedPreBuyHandEntityIds = new HashSet<int>();

	private string _lastExecutedActionName = "";

	private string _lastExecutedStateFingerprint = "";

	private int _lastExecutedGold;

	private int _lastSuccessfulShopToggleTurn;

	private string _lastTransitionWaitKey = "";

	private int _healthHistoryTurn;

	private bool _duosInitialHealthObserved;

	private int[] _currentTurnHealthHistory = new int[3] { 30, 30, 30 };

	private int _stableRecruitShopTurn;

	private int _lastStableShopMinionCount;

	private int _minimumShopMinionCountAfterRefresh;

	private int _postRefreshStartingOptionsPacketId;

	private bool _postRefreshShopMutationPending;

	private int _postRefreshCandidateOptionsPacketId;

	private string _postRefreshCandidateShopKey = "";

	private int _postRefreshCandidateObservationCount;

	private long _postRefreshConfirmationRevision;

	private int _lastRearrangementRequestTurn;

	private int _opponentTrackingTurn;

	private int _currentOpponentPlayerId;

	private int _lastOpponentPlayerId;

	private long _lastObservedCombatSequence;

	private int _lastObservedCombatLineupCount;

	private readonly Dictionary<int, Dictionary<string, object?>> _observedOpponentStates = new Dictionary<int, Dictionary<string, object>>();

	private string _runtimeAccountIdentity = "unbound";

	private int _runtimeProcessId;

	private NeteaseDirectBattlegroundsRequestBinding? _acceptedBinding;

	private string _confirmedRearrangementContinuationKey = "";

	private bool _pipelineContinuationEligible;

	private bool _lastReadUsedPipelineContinuation;

	private string _lastPipelineContinuationRejectionReason = "";

	private string _typeErrorPayloadFingerprint = "";

	private int _typeErrorCountForPayload;

	private string _freshSessionRecoveryPayloadFingerprint = "";

	private string _freshSessionRecoveryStateFingerprint = "";

	private int _freshSessionRecoveryRound;

	private DateTimeOffset _freshSessionRecoveryRetryNotBeforeUtc = DateTimeOffset.MinValue;

	private bool _freshSessionRecoveryRetryScheduled;

	private static readonly string[] NativeBoxCardTags = new string[36]
	{
		"FROZEN", "DORMANT", "DARKMOON_TICKET", "TRIGGER_VISUAL", "TAG_SCRIPT_DATA_NUM_1", "TAG_SCRIPT_DATA_NUM_2", "TAG_SCRIPT_DATA_NUM_3", "TAG_SCRIPT_DATA_NUM_4", "BACON_COSTS_HEALTH_TO_BUY", "DIVINE_SHIELD",
		"DEATHRATTLE", "TAUNT", "REBORN", "POISONOUS", "WINDFURY", "OVERKILL", "FRENZY", "BATTLECRY", "AVENGE", "SPELLCRAFT",
		"VENOMOUS", "STEALTH", "SHIFTING_SPELL", "BACON_RALLY", "BACON_BOUNTY", "BACON_MISSION", "KEYWORD_RESILIENT", "BACON_TIMEWARPED", "IMMOLATING", "HAS_DARK_GIFT",
		"END_OF_TURN_TRIGGER", "INTERACTABLE_OBJECT", "INTERACTABLE_OBJECT_COST", "4421", "CHOOSE_ONE", "CHOOSE_BOTH"
	};

	private static readonly IReadOnlyDictionary<string, string[]> NativeBoxPlayerEnchantments = new Dictionary<string, string[]>(StringComparer.Ordinal)
	{
		["BG34_689e2"] = new string[2] { "TAG_SCRIPT_DATA_NUM_1", "TAG_SCRIPT_DATA_NUM_2" },
		["BG20_HERO_102pe"] = Array.Empty<string>(),
		["BGS_Treasures_030e"] = Array.Empty<string>(),
		["BGS_116e"] = new string[1] { "TAG_SCRIPT_DATA_NUM_2" },
		["BG35_150pe"] = new string[3] { "TAG_SCRIPT_DATA_NUM_1", "TAG_SCRIPT_DATA_NUM_2", "TAG_SCRIPT_DATA_NUM_3" },
		["BG34_854pe"] = new string[2] { "TAG_SCRIPT_DATA_NUM_1", "TAG_SCRIPT_DATA_NUM_2" },
		["BG28_884e"] = Array.Empty<string>(),
		["TB_BaconShop_HERO_62_Buddy_e"] = Array.Empty<string>(),
		["BG25_011pe"] = new string[1] { "TAG_SCRIPT_DATA_NUM_1" },
		["Bacon_Free_Refresh_Player_Ench"] = new string[1] { "BACON_FREE_REFRESH_COUNT" }
	};

	private static readonly string[] NativeBoxHeroPowerTags = new string[6] { "SCORE_VALUE_1", "TAG_SCRIPT_DATA_NUM_1", "TAG_SCRIPT_DATA_NUM_2", "BACON_VERDANTSPHERES", "BACON_COMEONECOMEALL", "BACON_AVALANCHE" };

	private string _nativeRatingsEpoch = "";

	private Dictionary<ulong, int> _nativeRatings = new Dictionary<ulong, int>();

	private int _nativeInitialTurn;

	private string _nativeInitialEpoch = "";

	private Dictionary<string, object?>? _nativeInitialPlayers;

	private Dictionary<string, object?>? _nativeInitialHeader;

	private int _nativeGoldRecoveryTurn;

	private int _nativeGoldRecoveryPacket;

	private int _nativeGoldRecheckPacket;

	private string[]? _nativeShopBeforeRecovery;

	private const double PostStationReserveSeconds = 2.0;

	private CountdownStation? _nativeCountdownStation;

	private int _nativeSentTurn;

	private string _nativeCardRuntimeEpoch = "";

	private Dictionary<string, object?>? _nativeInitialHero;

	private readonly Dictionary<int, (string Name, string Targets, string NameCardId)> _nativeCardRuntime = new Dictionary<int, (string, string, string)>();

	private readonly Dictionary<int, string> _nativeRuntimeCardIds = new Dictionary<int, string>();

	private readonly HashSet<int> _nativeTransformedCardIds = new HashSet<int>();

	private readonly Dictionary<string, object?> _nativeOptionCosts = new Dictionary<string, object>();

	internal bool UsesNativeAcquisition => _native != null;

	internal Ai3ExchangeJournal? NativeJournal { get; set; }

	internal bool LastReadUsedPipelineContinuation
	{
		get
		{
			lock (_sync)
			{
				return _lastReadUsedPipelineContinuation;
			}
		}
	}

	internal bool PipelineContinuationPending
	{
		get
		{
			lock (_sync)
			{
				return _pipelineContinuationEligible;
			}
		}
	}

	internal string LastPipelineContinuationRejectionReason
	{
		get
		{
			lock (_sync)
			{
				return _lastPipelineContinuationRejectionReason;
			}
		}
	}

	internal bool HasCurrentSameSceneBoxFallback
	{
		get
		{
			NeteaseDirectBattlegroundsRequestBinding sameSceneBoxFallbackBinding;
			lock (_sync)
			{
				sameSceneBoxFallbackBinding = _sameSceneBoxFallbackBinding;
			}
			string error;
			if ((object)sameSceneBoxFallbackBinding != null)
			{
				return IsBindingCurrent(sameSceneBoxFallbackBinding, out error);
			}
			return false;
		}
	}

	internal long SameSceneBoxPredictorExchangeRevision => Volatile.Read(in _boxPredictorExchangeRevision);

	public event Action<string>? Log;

	public event Action<NeteaseDirectBattlegroundsExchange>? ExchangeCompleted;

	public NeteaseDirectBattlegroundsRecommendationSource(HttpMessageHandler? handler = null)
		: this(handler, new NeteasePowerLogStateTracker(preferLocalChoiceHeaderWithoutController: true), handler == null)
	{
	}

	internal NeteaseDirectBattlegroundsRecommendationSource(Ai3BattlegroundsStateSource native)
		: this(null, native.History)
	{
		_native = native;
		native.Log += (string message) =>
		{
			Log?.Invoke(message);
		};
	}

	internal NeteaseDirectBattlegroundsRecommendationSource(HttpMessageHandler? handler, NeteasePowerLogStateTracker tracker, bool enableHotStandbySessions = false)
	{
		_tracker = tracker ?? throw new ArgumentNullException("tracker");
		_hotStandbySessionsEnabled = enableHotStandbySessions;
		ResetRequestSessionsLocked();
		if (handler == null)
		{
			handler = new HttpClientHandler
			{
				AutomaticDecompression = (DecompressionMethods.GZip | DecompressionMethods.Deflate),
				UseCookies = false,
				UseProxy = false
			};
		}
		_httpClient = new HttpClient(handler, disposeHandler: true)
		{
			Timeout = TimeSpan.FromSeconds(15.0)
		};
		_tracker.Log += (string message) =>
		{
			Log?.Invoke(message.Replace("最强AI2.0", "超强AI2.0", StringComparison.Ordinal));
		};
	}

	internal void BindRuntimeContext(BattlegroundsStrategyRuntimeContext context)
	{
		ArgumentNullException.ThrowIfNull(context, "context");
		lock (_sync)
		{
			_runtimeProcessId = context.HearthstoneProcessId;
			_nativeCountdownStation = null;
			_runtimeAccountIdentity = (string.IsNullOrWhiteSpace(context.AccountIdentity) ? $"pid:{context.HearthstoneProcessId}" : context.AccountIdentity.Trim());
			_confirmedRearrangementContinuationKey = "";
		}
	}

	internal void AttachSameSceneBoxPredictorTap(int hsAngProcessId)
	{
		if (!NeteaseDirectProfileBootstrapper.SupportsPredictorExchangeTap)
		{
			lock (_sync)
			{
				_boxPredictorExchangeTap?.Dispose();
				_boxPredictorExchangeTap = null;
				_boxPredictorExchanges.Clear();
				Interlocked.Increment(ref _boxPredictorExchangeRevision);
			}
			Log?.Invoke("超强AI2.0 当前为无注入模式，未启用盒子原包监听；同账号盒子仍保留备用结果读取通道。");
			return;
		}
		NeteaseDirectProfileBootstrapper neteaseDirectProfileBootstrapper = new NeteaseDirectProfileBootstrapper();
		neteaseDirectProfileBootstrapper.Log += (string message) =>
		{
			Log?.Invoke(message.Replace("最强AI2.0", "超强AI2.0", StringComparison.Ordinal));
		};
		IDisposable boxPredictorExchangeTap = neteaseDirectProfileBootstrapper.StartPredictorExchangeTap(hsAngProcessId, (NeteaseBoxPredictorExchange exchange) =>
		{
			lock (_sync)
			{
				DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddSeconds(-8.0);
				_boxPredictorExchanges.RemoveAll((NeteaseBoxPredictorExchange item) => item.CapturedAt < cutoff);
				_boxPredictorExchanges.Add(exchange);
				if (_boxPredictorExchanges.Count > 24)
				{
					_boxPredictorExchanges.RemoveRange(0, _boxPredictorExchanges.Count - 24);
				}
				Interlocked.Increment(ref _boxPredictorExchangeRevision);
			}
		});
		lock (_sync)
		{
			_boxPredictorExchangeTap?.Dispose();
			_boxPredictorExchangeTap = boxPredictorExchangeTap;
			_boxPredictorExchanges.Clear();
			Interlocked.Increment(ref _boxPredictorExchangeRevision);
		}
		Log?.Invoke("超强AI2.0 已启用盒子 zq_substep 原包备用监听；原始请求、鉴权与会话键仅驻留内存且不写日志。");
	}

	public async Task InitializeAsync(int hearthstoneProcessId, CancellationToken cancellationToken)
	{
		_profile = NeteaseDirectRequestProfileStore.Load().AuthenticationOnly();
		await Task.Run((Action)NeteaseZlibCodec.WarmUp, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		if (_native == null)
		{
			await _tracker.InitializeAsync(hearthstoneProcessId, _profile.BattleTag, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		}
		else
		{
			await _native.InitializeAsync(hearthstoneProcessId, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		}
		Log?.Invoke("超强AI2.0 直连源已初始化：接口=zq_substep，共用最强AI2.0的本机DPAPI鉴权；" + (_hotStandbySessionsEnabled ? "主会话与两个长生命周期热备用按局面串行同步；盒子内存读取=0。" : "盒子内存读取=0。"));
	}

	public Task ReloadProfileAsync(CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		AbandonPipeline("已重新采集共享鉴权");
		lock (_sync)
		{
			_profile = NeteaseDirectRequestProfileStore.Load().AuthenticationOnly();
			_lastRequestFingerprint = "";
			_lastRequest = null;
			_lastCompletedPayloadFingerprint = "";
			ResetTypeErrorRecoveryLocked();
			ResetFreshSessionRecoveryLocked();
		}
		Log?.Invoke("超强AI2.0 已热重载共享鉴权参数。");
		return Task.CompletedTask;
	}

	public void UpdateGameState(BattlegroundsGameState state)
	{
		ArgumentNullException.ThrowIfNull(state, "state");
		if (_native != null)
		{
			state = state with
			{
				Tags = new Dictionary<string, string>(state.Tags) { ["hsauto.ai3"] = "True" }
			};
		}
		NeteaseBattlegroundsPowerSnapshot neteaseBattlegroundsPowerSnapshot = null;
		if (_native == null && state.Tags.TryGetValue("localPlayerId", out string value) && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
		{
			_tracker.SetAuthoritativeLocalPlayerId(result);
		}
		if (_native == null && state.Phase == BattlegroundsPhase.Combat)
		{
			try
			{
				neteaseBattlegroundsPowerSnapshot = _tracker.GetBattlegroundsSnapshot();
			}
			catch (InvalidOperationException)
			{
			}
		}
		lock (_sync)
		{
			if ((_lastMatchTurn > 1 && state.Turn <= 1) || state.Phase == BattlegroundsPhase.GameOver)
			{
				ResetMatchLocked();
			}
			_lastMatchTurn = state.Turn;
			_state = state;
			if (_native == null && (object)neteaseBattlegroundsPowerSnapshot != null && _currentOpponentPlayerId > 0 && _opponentTrackingTurn > 0)
			{
				IReadOnlyList<Dictionary<string, object>> initialCombatOpponentLineup = neteaseBattlegroundsPowerSnapshot.InitialCombatOpponentLineup;
				if (neteaseBattlegroundsPowerSnapshot.CombatSequence > 0 && initialCombatOpponentLineup != null && initialCombatOpponentLineup.Count > 0 && (neteaseBattlegroundsPowerSnapshot.CombatSequence > _lastObservedCombatSequence || (neteaseBattlegroundsPowerSnapshot.CombatSequence == _lastObservedCombatSequence && initialCombatOpponentLineup.Count > _lastObservedCombatLineupCount)))
				{
					CaptureFrozenOpponentState(initialCombatOpponentLineup, neteaseBattlegroundsPowerSnapshot.InitialCombatOpponentEntities, _currentOpponentPlayerId, _opponentTrackingTurn);
					_lastObservedCombatSequence = neteaseBattlegroundsPowerSnapshot.CombatSequence;
					_lastObservedCombatLineupCount = initialCombatOpponentLineup.Count;
				}
			}
		}
	}

	public string GetStateRefreshFingerprint(BattlegroundsGameState pulseState)
	{
		long battlegroundsStateRevision = _tracker.BattlegroundsStateRevision;
		bool flag;
		string text;
		lock (_sync)
		{
			flag = _native != null && (object)_state != null && _state.MatchId == pulseState.MatchId && _state.Turn == pulseState.Turn && IsFinalRearrangementDueLocked(pulseState with
			{
				Board = _state.Board,
				Tags = new Dictionary<string, string>(pulseState.Tags) { ["hsauto.ai3"] = "True" }
			}, Math.Max(1, (pulseState.Turn + 1) / 2));
			if (_freshSessionRecoveryRetryScheduled)
			{
				text = ((DateTimeOffset.UtcNow >= _freshSessionRecoveryRetryNotBeforeUtc) ? $"fresh-ready:{_freshSessionRecoveryRound}" : $"fresh-wait:{_freshSessionRecoveryRound}");
			}
			else
			{
				text = "";
			}
		}
		object[] array = new object[11]
		{
			pulseState.Turn,
			pulseState.Phase,
			pulseState.Tags.GetValueOrDefault("unity.optionsPacketId", ""),
			pulseState.Tags.GetValueOrDefault("unity.pulseRevision", ""),
			battlegroundsStateRevision,
			(_native?.LatestFrame?.Inputs.Options?.Id).GetValueOrDefault(),
			null,
			null,
			null,
			null,
			null
		};
		NativeBattlegroundsFrame nativeBattlegroundsFrame = _native?.LatestFrame;
		array[6] = (((object)nativeBattlegroundsFrame != null) ? string.Join(';', nativeBattlegroundsFrame.Zones.Select((NativeBattlegroundsZone z) => $"{z.Side}:{z.Zone}:{string.Join(',', z.EntityIds)}")) : "");
		array[7] = Volatile.Read(in _postRefreshConfirmationRevision);
		array[8] = flag;
		array[9] = Volatile.Read(in _revision);
		array[10] = text;
		return string.Join('\u001c', array);
	}

	public Task<NeteaseBoxBattlegroundsReadResult> ReadAsync(int expectedTurn, CancellationToken cancellationToken)
	{
		lock (_sync)
		{
			BattlegroundsGameState state = _state ?? throw new InvalidOperationException("超强AI2.0 尚未收到当前战棋局面。");
			if (_native == null)
			{
				EnsureSelectedOptionTurnLocked(expectedTurn);
			}
			string text = ComputeFingerprint(state, expectedTurn);
			_lastReadUsedPipelineContinuation = false;
			CountdownStation nativeCountdownStation = _nativeCountdownStation;
			if ((object)nativeCountdownStation != null && nativeCountdownStation.Matches(state))
			{
				if (!nativeCountdownStation.Resumed)
				{
					if (!nativeCountdownStation.Ready(state))
					{
						return Task.FromResult(ReadLastCompletedOrEmpty(expectedTurn));
					}
					ResumeAfterStationLocked(nativeCountdownStation);
				}
				else if (!(ReadStateDouble(state, "unity.turnTimerRemainingSec", -1.0) > 2.0))
				{
					return Task.FromResult(EmptyRead());
				}
			}
			if (_pipelineContinuationEligible && (object)_lastCompletedRead != null && _lastCompletedExpectedTurn == expectedTurn && CanContinueAcceptedPipelineLocked(state, expectedTurn, text))
			{
				_lastReadUsedPipelineContinuation = true;
				return Task.FromResult(_lastCompletedRead);
			}
			if (_lastRequest != null && !_lastRequest.IsCanceled && !_lastRequest.IsFaulted && (!_lastRequest.IsCompleted || _deferredRequestFingerprint != text) && string.Equals(_lastRequestFingerprint, text, StringComparison.Ordinal))
			{
				if (!ShouldRestartFreshSessionRecoveryLocked(state, text))
				{
					return _lastRequest.WaitAsync(cancellationToken);
				}
				_lastRequestFingerprint = "";
				_lastRequest = null;
				_lastCompletedPayloadFingerprint = "";
				_lastCompletedRead = null;
				_lastCompletedExpectedTurn = 0;
				Log?.Invoke($"超强AI2.0 TypeError 冷却结束；已重新读取最新稳定局面并启动第 {_freshSessionRecoveryRound + 1}/{3} 轮有界恢复。");
			}
			_lastRequestFingerprint = text;
			_deferredRequestFingerprint = "";
			_lastRequest = RequestAsync(state, expectedTurn, text, cancellationToken);
			return _lastRequest;
		}
	}

	public Task<NeteaseBoxBattlegroundsReadResult> ReadAllAsync(CancellationToken cancellationToken)
	{
		BattlegroundsGameState battlegroundsGameState;
		lock (_sync)
		{
			battlegroundsGameState = _state ?? throw new InvalidOperationException("超强AI2.0 尚未收到当前战棋局面。");
		}
		return ReadAsync(Math.Max(1, (battlegroundsGameState.Turn + 1) / 2), cancellationToken);
	}

	public Task<bool> RestartAndReconnectAsync(int hearthstoneProcessId, string reason, CancellationToken cancellationToken)
	{
		return Task.FromResult(result: false);
	}

	public void RequestAcceleratedScan()
	{
	}

	internal void AbandonPipeline(string reason)
	{
		lock (_sync)
		{
			_pipelineContinuationEligible = false;
			_lastReadUsedPipelineContinuation = false;
			_acceptedBinding = null;
			_confirmedRearrangementContinuationKey = "";
			_sameSceneBoxFallbackBinding = null;
			_lastCompletedRead = null;
			_lastCompletedPayloadFingerprint = "";
			_lastRequestFingerprint = "";
			_lastRequest = null;
		}
		Log?.Invoke("超强AI2.0 连续操作前置条件已变化，已停止剩余操作并请求最新推荐：" + reason + "。");
	}

	internal void NotifyDuosCollaborationSucceeded(BattlegroundsGameState nativeState, BotAction action)
	{
		BattlegroundsDuosState duos = nativeState.Duos;
		bool flag = (object)duos == null || !duos.Ready || duos.OptionsPacketId <= 0 || nativeState.Phase != BattlegroundsPhase.Recruit;
		if (!flag)
		{
			BotActionType type = action.Type;
			bool flag2 = ((type == BotActionType.BuyMinion || type == BotActionType.PassToTeammate) ? true : false);
			flag = !flag2;
		}
		if (flag)
		{
			return;
		}
		if (action.Type == BotActionType.BuyMinion)
		{
			RememberStableRecruitShopRow(nativeState);
			NotifyActionExecutionSucceeded(nativeState, action with
			{
				Parameters = new Dictionary<string, string>(action.Parameters) { ["max1.actionName"] = "buy" }
			});
			return;
		}
		lock (_sync)
		{
			EnsureSelectedOptionTurnLocked(Math.Max(1, (nativeState.Turn + 1) / 2));
			RememberSelectedOptionLocked("play");
			ClearExecutedActionSynchronizationLocked();
			_lastExecutedOptionsPacketId = duos.OptionsPacketId;
			_lastExecutedGameTurn = nativeState.Turn;
			_lastExecutedSourceEntityId = ParseId(action.SourceEntityId);
			_lastExecutedActionName = "duos_pass";
		}
	}

	internal void NotifyActionExecutionSucceeded(BattlegroundsGameState state, BotAction action)
	{
		if (!action.Parameters.TryGetValue("max1.actionName", out string value))
		{
			return;
		}
		string text = value.Trim().ToLowerInvariant();
		if (text == "choice" && action.Parameters.TryGetValue("max1.turnNum", out string value2) && value2.Trim().Equals("-1", StringComparison.Ordinal))
		{
			lock (_sync)
			{
				_lastCompletedRead = null;
				_lastCompletedExpectedTurn = 0;
				_lastCompletedPayloadFingerprint = "";
				_lastRequestFingerprint = "";
				_lastRequest = null;
				_sameSceneBoxFallbackBinding = null;
			}
			Log?.Invoke("超强AI2.0 英雄选择已确认；已清除首包缓存并等待首个酒馆局面。");
			return;
		}
		int num = Math.Max(1, (state.Turn + 1) / 2);
		if ((text == "rearrange" || text == "rearrange_baconshop") ? true : false)
		{
			lock (_sync)
			{
				if ((object)_acceptedBinding != null && string.Equals(_acceptedBinding.AccountIdentity, _runtimeAccountIdentity, StringComparison.Ordinal) && _acceptedBinding.HearthstoneProcessId == _runtimeProcessId && string.Equals(_acceptedBinding.MatchId, state.MatchId, StringComparison.Ordinal) && _acceptedBinding.GameTurn == state.Turn && _acceptedBinding.PredictorTurn == num && action.Parameters.TryGetValue("max1.rearrangementKey", out string value3) && !string.IsNullOrWhiteSpace(value3))
				{
					_confirmedRearrangementContinuationKey = value3;
				}
				return;
			}
		}
		lock (_sync)
		{
			_confirmedRearrangementContinuationKey = "";
			if ((text == "freeze" || text == "unfreeze") ? true : false)
			{
				_lastSuccessfulShopToggleTurn = num;
			}
			else if (text == "refresh")
			{
				Ai3BattlegroundsStateSource native = _native;
				if (native != null && !native.IncludesDuos && _nativeGoldRecoveryTurn == num && _nativeGoldRecoveryPacket == ReadStateInt(state, "unity.optionsPacketId", 0))
				{
					_nativeShopBeforeRecovery = state.Shop.Select((BattlegroundsEntity card) => card.EntityId).ToArray();
				}
				_lastSuccessfulShopToggleTurn = 0;
				EnsureRecruitShopTrackingLocked(state.Turn);
				_minimumShopMinionCountAfterRefresh = ((_native != null) ? _lastStableShopMinionCount : Math.Max(_lastStableShopMinionCount, CountCurrentNativeShopMinions(state)));
				_postRefreshStartingOptionsPacketId = ReadStateInt(state, "unity.optionsPacketId", 0);
				_postRefreshShopMutationPending = false;
				ClearPostRefreshCandidateLocked();
			}
			else if (_minimumShopMinionCountAfterRefresh > 0 && CanChangePostRefreshShopCount(text))
			{
				_postRefreshStartingOptionsPacketId = ReadStateInt(state, "unity.optionsPacketId", _postRefreshStartingOptionsPacketId);
				_postRefreshShopMutationPending = true;
				ClearPostRefreshCandidateLocked();
				Log?.Invoke($"超强AI2.0 刷新后连续动作 {text} 可能改变商店数量；已改用 OptionsPacket #{_postRefreshStartingOptionsPacketId} 为结算锚点。");
			}
			bool flag = state.Phase != BattlegroundsPhase.Recruit;
			if (!flag)
			{
				bool flag2;
				switch (text)
				{
				case "choice":
				case "rearrange":
				case "rearrange_baconshop":
					flag2 = true;
					break;
				default:
					flag2 = false;
					break;
				}
				flag = flag2;
			}
			if (flag || (text != "end_turn" && !RequiresNewOptionsPacket(text)))
			{
				return;
			}
			_lastExecutedOptionsPacketId = ReadStateInt(state, "unity.optionsPacketId", 0);
			_lastExecutedGameTurn = state.Turn;
			_lastExecutedSourceEntityId = ParseId(action.SourceEntityId);
			_lastExecutedBuySourceReachedHand = false;
			flag = ((text == "buy" || text == "buy_special") ? true : false);
			_lastExecutedPreBuyHandEntityIds = (flag ? (from entity in state.Hand
				select ParseId(entity.EntityId) into entityId
				where entityId > 0
				select entityId).ToHashSet() : new HashSet<int>());
			_lastExecutedActionName = text;
			_lastExecutedStateFingerprint = ComputeFingerprint(state, num);
			_lastExecutedGold = state.Gold;
			_lastTransitionWaitKey = "";
			RememberSelectedOptionLocked(NormalizeHistoryOption(text));
			int num2 = TryReadActionParameterInt(action, "max1.actionIndex", -1);
			int num3 = TryReadActionParameterInt(action, "max1.actionCount", 0);
			_lastExecutedActionIndex = num2;
			_pipelineContinuationEligible = _native == null && num2 >= 0 && num3 > num2 + 1 && HasRemainingActionablePipelineStepLocked(num2) && (object)_lastCompletedRead != null && (object)_acceptedBinding != null;
			if (!_pipelineContinuationEligible)
			{
				_lastCompletedRead = new NeteaseBoxBattlegroundsReadResult(Array.Empty<NeteaseBoxRecommendationObservation>(), Array.Empty<NeteaseBoxBattlegroundsRearrangeObservation>(), Volatile.Read(in _revision));
				_lastCompletedExpectedTurn = num;
				_lastCompletedPayloadFingerprint = "";
				_acceptedBinding = null;
			}
			_lastRequestFingerprint = "";
			_lastRequest = null;
			_sameSceneBoxFallbackBinding = null;
		}
		Log?.Invoke(_pipelineContinuationEligible ? ("超强AI2.0 已完成 " + text + "；新原生 OptionsPacket 到达且下一步前置条件仍成立时直接推进服务器连续方案。") : ("超强AI2.0 已完成 " + text + "；等待新的原生 OptionsPacket 后再发送下一局面。"));
	}

	internal bool TryConfirmBoxActionProgress(BotAction action, out string evidence)
	{
		evidence = "";
		if (!action.Parameters.TryGetValue("max1.actionName", out string value) || !int.TryParse(action.SourceEntityId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) || result <= 0)
		{
			return false;
		}
		NeteaseBattlegroundsPowerSnapshot battlegroundsSnapshot;
		try
		{
			battlegroundsSnapshot = _tracker.GetBattlegroundsSnapshot();
		}
		catch (InvalidOperationException)
		{
			return false;
		}
		Dictionary<string, object> dictionary = FindById(battlegroundsSnapshot.Entities, result);
		if (dictionary == null)
		{
			return false;
		}
		string text = ReadString(dictionary, "ZONE");
		string valueOrDefault = action.Parameters.GetValueOrDefault("unity.zone", "");
		if ((value.Equals("play", StringComparison.OrdinalIgnoreCase) || value.Equals("special", StringComparison.OrdinalIgnoreCase)) && valueOrDefault.Equals("HAND", StringComparison.OrdinalIgnoreCase) && !text.Equals("HAND", StringComparison.OrdinalIgnoreCase))
		{
			evidence = $"Power.log/盒子局面已将实体 {result} 从 HAND 更新为 {text}";
			return true;
		}
		if (value.Equals("sell", StringComparison.OrdinalIgnoreCase) && valueOrDefault.Equals("PLAY", StringComparison.OrdinalIgnoreCase) && !text.Equals("PLAY", StringComparison.OrdinalIgnoreCase))
		{
			evidence = $"Power.log/盒子局面已将出售实体 {result} 从 PLAY 更新为 {text}";
			return true;
		}
		return false;
	}

	private async Task<NeteaseBoxBattlegroundsReadResult> RequestAsync(BattlegroundsGameState state, int expectedTurn, string fingerprint, CancellationToken cancellationToken)
	{
		await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		try
		{
			if (IsRequestSuperseded(fingerprint))
			{
				return EmptyRead();
			}
			return await RequestCoreAsync(state, expectedTurn, fingerprint, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		}
		finally
		{
			_requestGate.Release();
		}
	}

	private async Task<NeteaseBoxBattlegroundsReadResult> RequestCoreAsync(BattlegroundsGameState state, int expectedTurn, string fingerprint, CancellationToken cancellationToken)
	{
		NeteaseDirectRequestProfile profile = _profile ?? throw new InvalidOperationException("超强AI2.0 直连源尚未初始化。");
		long requestStarted = Stopwatch.GetTimestamp();
		BattlegroundsPhase phase = state.Phase;
		if ((phase != BattlegroundsPhase.Recruit && phase != BattlegroundsPhase.Discover) || 1 == 0)
		{
			return new NeteaseBoxBattlegroundsReadResult(Array.Empty<NeteaseBoxRecommendationObservation>(), Array.Empty<NeteaseBoxBattlegroundsRearrangeObservation>(), Volatile.Read(in _revision));
		}
		bool finalRearrangementDue;
		bool afterStation;
		lock (_sync)
		{
			finalRearrangementDue = IsFinalRearrangementDueLocked(state, expectedTurn);
			CountdownStation nativeCountdownStation = _nativeCountdownStation;
			afterStation = (object)nativeCountdownStation != null && nativeCountdownStation.Resumed && nativeCountdownStation.Matches(state);
		}
		if (!TryReleaseExecutedActionSynchronization(state, out string waitReason))
		{
			if (!finalRearrangementDue)
			{
				LogTransitionWaitOnce(waitReason);
				return ReadDeferredScene(expectedTurn, fingerprint);
			}
			Log?.Invoke("超强AI2.0 最终倒计时站位请求不再等待上一动作同步：" + waitReason + "。");
		}
		NeteaseBattlegroundsPowerSnapshot snapshot;
		try
		{
			snapshot = _tracker.GetBattlegroundsSnapshot();
		}
		catch (InvalidOperationException ex)
		{
			Log?.Invoke("超强AI2.0 等待 Power.log 补齐战棋实体：" + ex.Message);
			return ReadDeferredScene(expectedTurn, fingerprint);
		}
		bool flag = false;
		if (IsHeroChoice(state, snapshot))
		{
			lock (_sync)
			{
				flag = !_openingProfileReloaded;
				_openingProfileReloaded = true;
			}
		}
		if (flag)
		{
			profile = NeteaseDirectRequestProfileStore.Load().AuthenticationOnly();
			lock (_sync)
			{
				_profile = profile;
			}
			Log?.Invoke("超强AI2.0 英雄首包已重载当前共享DPAPI鉴权；本局后续复用内存参数。");
		}
		BattlegroundsGameState projectionState = state;
		Dictionary<string, object?> requestObject;
		if (_native != null)
		{
			(requestObject, projectionState) = await BuildNativeRequestAsync(state, expectedTurn, profile, finalRearrangementDue, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		}
		else
		{
			requestObject = BuildRequest(state, expectedTurn, snapshot, profile);
		}
		if (afterStation && !projectionState.Board.Select((BattlegroundsEntity c) => c.EntityId).SequenceEqual(state.Board.Select((BattlegroundsEntity c) => c.EntityId)))
		{
			return ReadDeferredScene(expectedTurn, fingerprint);
		}
		int minimumShopMinionCountAfterRefresh;
		lock (_sync)
		{
			EnsureRecruitShopTrackingLocked(projectionState.Turn);
			AcceptStablePostRefreshShopRowLocked(projectionState);
			minimumShopMinionCountAfterRefresh = _minimumShopMinionCountAfterRefresh;
		}
		string recruitPredictorTransitionWaitReason = GetRecruitPredictorTransitionWaitReason(projectionState, requestObject, minimumShopMinionCountAfterRefresh, _native != null);
		if (!string.IsNullOrWhiteSpace(recruitPredictorTransitionWaitReason))
		{
			if (!finalRearrangementDue || !recruitPredictorTransitionWaitReason.Equals("等待酒馆原生操作就绪", StringComparison.Ordinal))
			{
				LogTransitionWaitOnce(recruitPredictorTransitionWaitReason);
				return ReadDeferredScene(expectedTurn, fingerprint);
			}
			Log?.Invoke("超强AI2.0 最终倒计时使用已稳定场面发送一次站位请求：" + recruitPredictorTransitionWaitReason + "。");
		}
		RememberStableRecruitShopRow(projectionState);
		string payloadFingerprint = ComputePredictorPayloadFingerprint(requestObject);
		lock (_sync)
		{
			if (string.Equals(_lastCompletedPayloadFingerprint, payloadFingerprint, StringComparison.Ordinal) && !IsFinalRearrangementDueLocked(state, expectedTurn))
			{
				return ReadLastCompletedOrEmpty(expectedTurn);
			}
		}
		if (!TryValidateRequestStructure(requestObject, state, expectedTurn, out string error))
		{
			Log?.Invoke("超强AI2.0 本地结构校验拒绝发送当前局面：" + error + "。");
			return CacheRejectedScene(expectedTurn, payloadFingerprint);
		}
		byte[] json = JsonSerializer.SerializeToUtf8Bytes(requestObject, JsonOptions);
		if (_native != null && !IsHeroChoice(state, snapshot))
		{
			_nativeSentTurn = expectedTurn;
		}
		DateTimeOffset started = DateTimeOffset.UtcNow;
		byte[] compressed = NeteaseZlibCodec.Compress(json);
		NeteaseDirectBattlegroundsRequestBinding binding = CreateRequestBinding(state, expectedTurn, fingerprint, payloadFingerprint, requestObject);
		if (IsFinalCountdown(state) && !afterStation)
		{
			return await RequestFinalRearrangementOnlyAsync(profile, state, expectedTurn, fingerprint, payloadFingerprint, snapshot, requestObject, binding, json, compressed, started, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		}
		double postStationBudget = ReadStateDouble(state, "unity.turnTimerRemainingSec", -1.0) - 2.0;
		if (afterStation)
		{
			if (!(postStationBudget > Stopwatch.GetElapsedTime(requestStarted).TotalSeconds))
			{
				return EmptyRead();
			}
			NativeJournal?.Battlegrounds("bg-post-station", new
			{
				Turn = state.Turn,
				Gold = state.Gold,
				OptionsId = binding.OptionsPacketId,
				RemainingSeconds = postStationBudget + 2.0,
				Board = state.Board.Select((BattlegroundsEntity c) => c.EntityId).ToArray()
			});
			Log?.Invoke($"超强AI3.0 站位已确认，剩余 {postStationBudget + 2.0:0.0} 秒，按新局面继续请求推荐。");
		}
		bool suppressRepeatedShopToggle;
		using (CancellationTokenSource requestBudget = CreateRequestBudget(state, cancellationToken, afterStation))
		{
			int detectiveGuess = 0;
			bool recoveredFromHotStandby = false;
			bool flag2;
			lock (_sync)
			{
				flag2 = _freshSessionRecoveryRetryScheduled && DateTimeOffset.UtcNow >= _freshSessionRecoveryRetryNotBeforeUtc && string.Equals(_freshSessionRecoveryPayloadFingerprint, payloadFingerprint, StringComparison.Ordinal) && string.Equals(_freshSessionRecoveryStateFingerprint, binding.StateFingerprint, StringComparison.Ordinal);
			}
			ZqPredictResponse wrapper;
			Ai3BattlegroundsStateSource native;
			if (flag2)
			{
				FreshSessionRecoveryAttempt freshSessionRecoveryAttempt = await TryRecoverFromFreshSessionsAsync(profile, requestObject, payloadFingerprint, binding, requestBudget.Token).ConfigureAwait(continueOnCapturedContext: false);
				if ((object)freshSessionRecoveryAttempt.Recovery == null)
				{
					return CacheExhaustedTypeErrorRecovery(state, expectedTurn, payloadFingerprint, binding, freshSessionRecoveryAttempt.Attempts);
				}
				recoveredFromHotStandby = true;
				wrapper = freshSessionRecoveryAttempt.Recovery.Response;
				json = freshSessionRecoveryAttempt.Recovery.RequestJson;
				compressed = freshSessionRecoveryAttempt.Recovery.Compressed;
				binding = CreateRequestBinding(state, expectedTurn, fingerprint, payloadFingerprint, requestObject);
				lock (_sync)
				{
					ResetTypeErrorRecoveryLocked();
					ResetFreshSessionRecoveryLocked();
				}
				Log?.Invoke($"超强AI2.0 冷却后重读局面仍完全匹配；未重试已拒绝的长期 UUID，本轮前 {freshSessionRecoveryAttempt.Attempts} 条三路新隔离会话中，{ShortUuid(freshSessionRecoveryAttempt.Recovery.RequestUuid)} 已接受当前完整局面。");
			}
			else
			{
				try
				{
					wrapper = await ExecutePrimaryTransportAttemptAsync((CancellationToken token) => PostEncryptedAsync<ZqPredictResponse>(profile, "/hs/predict/zq_substep", json, compressed, token), requestBudget.Token).ConfigureAwait(continueOnCapturedContext: false);
				}
				catch (Exception ex2) when (((ex2 is OperationCanceledException && !requestBudget.IsCancellationRequested) || ex2 is HttpRequestException) && !cancellationToken.IsCancellationRequested && !(ex2 is NeteaseDirectAuthenticationException) && !HsAuto.Core.Monitoring.MemoryFailure.Is(ex2))
				{
					if (!IsBindingCurrent(binding, out string error2))
					{
						Log?.Invoke("超强AI2.0 主请求传输失败后局面已变化，迟到结果和恢复请求均不执行：" + error2 + "。");
						return CacheRejectedScene(expectedTurn, payloadFingerprint);
					}
					string uuid = requestObject.GetValueOrDefault("uuid")?.ToString() ?? "";
					Log?.Invoke($"超强AI2.0 主会话 {ShortUuid(uuid)} 在 {PrimaryTransportAttemptTimeout.TotalMilliseconds:0}ms 内未取得完整响应；" + "不以同 UUID 重发，完整绑定仍匹配时改用三路新隔离会话恢复。");
					FreshSessionRecoveryAttempt freshSessionRecoveryAttempt2 = await TryRecoverFromFreshSessionsAsync(profile, requestObject, payloadFingerprint, binding, requestBudget.Token).ConfigureAwait(continueOnCapturedContext: false);
					if ((object)freshSessionRecoveryAttempt2.Recovery == null)
					{
						return CacheExhaustedTypeErrorRecovery(state, expectedTurn, payloadFingerprint, binding, freshSessionRecoveryAttempt2.Attempts);
					}
					recoveredFromHotStandby = true;
					wrapper = freshSessionRecoveryAttempt2.Recovery.Response;
					json = freshSessionRecoveryAttempt2.Recovery.RequestJson;
					compressed = freshSessionRecoveryAttempt2.Recovery.Compressed;
					binding = CreateRequestBinding(state, expectedTurn, fingerprint, payloadFingerprint, requestObject);
					lock (_sync)
					{
						ResetTypeErrorRecoveryLocked();
						ResetFreshSessionRecoveryLocked();
					}
					Log?.Invoke($"超强AI2.0 主请求传输失败后已重读并确认账号/局号/回合/OptionsPacket/指纹未变；前 {freshSessionRecoveryAttempt2.Attempts} 条三路新隔离会话中，{ShortUuid(freshSessionRecoveryAttempt2.Recovery.RequestUuid)} 返回成功，" + "仅该完整绑定结果进入执行队列。");
					goto IL_1640;
				}
				catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
				{
					Log?.Invoke("超强AI2.0 普通推荐已达到本回合时间预算；已取消等待并保留倒计时站位窗口。");
					return CacheRejectedScene(expectedTurn, payloadFingerprint);
				}
				if (wrapper.Status)
				{
					ZqPredictResult? result = wrapper.Result;
					if ((object)result != null && result.Status == 200)
					{
						goto IL_1640;
					}
				}
				string message = wrapper.Msg ?? "";
				ThrowIfAuthenticationFailure(message, wrapper.Ret);
				native = _native;
				if (native != null && !native.IncludesDuos && !wrapper.Status && wrapper.Ret == -1 && message.Contains("[Unsupported choices:", StringComparison.Ordinal))
				{
					int num;
					detectiveGuess = (num = ResolveNativeDetectiveGuess(state, requestObject));
					if (num > 0)
					{
						goto IL_1640;
					}
				}
				if (!message.Contains("TypeError", StringComparison.OrdinalIgnoreCase))
				{
					if (IsNonRetryableRequestRejection(message))
					{
						Log?.Invoke("超强AI2.0 接口明确拒绝当前请求结构；同一局面指纹不再重发，等待原生局面变化：" + message + "。");
						return CacheRejectedScene(expectedTurn, payloadFingerprint);
					}
					throw new InvalidOperationException($"超强AI2.0 接口拒绝当前战棋局面：{message} (ret={wrapper.Ret})。");
				}
				string failedPrimaryUuid = _requestUuid;
				HotStandbyRecovery hotStandbyRecovery = await TryRecoverFromHotStandbyAsync(profile, requestObject, requestBudget.Token).ConfigureAwait(continueOnCapturedContext: false);
				if ((object)hotStandbyRecovery != null)
				{
					recoveredFromHotStandby = true;
					wrapper = hotStandbyRecovery.Response;
					json = hotStandbyRecovery.RequestJson;
					compressed = hotStandbyRecovery.Compressed;
					binding = CreateRequestBinding(state, expectedTurn, fingerprint, payloadFingerprint, requestObject);
					lock (_sync)
					{
						ResetTypeErrorRecoveryLocked();
						ResetFreshSessionRecoveryLocked();
					}
					Log?.Invoke("超强AI2.0 主会话明确返回 TypeError；当前账号/局号/回合/OptionsPacket/局面指纹仍完全匹配，已从 UUID " + ShortUuid(failedPrimaryUuid) + " 切到开局同步至今的热备用 " + ShortUuid(hotStandbyRecovery.RequestUuid) + "，未重放或执行备用旧返回。");
				}
				else
				{
					FreshSessionRecoveryAttempt freshSessionRecoveryAttempt3 = await TryRecoverFromFreshSessionsAsync(profile, requestObject, payloadFingerprint, binding, requestBudget.Token).ConfigureAwait(continueOnCapturedContext: false);
					if ((object)freshSessionRecoveryAttempt3.Recovery != null)
					{
						recoveredFromHotStandby = true;
						wrapper = freshSessionRecoveryAttempt3.Recovery.Response;
						json = freshSessionRecoveryAttempt3.Recovery.RequestJson;
						compressed = freshSessionRecoveryAttempt3.Recovery.Compressed;
						binding = CreateRequestBinding(state, expectedTurn, fingerprint, payloadFingerprint, requestObject);
						lock (_sync)
						{
							ResetTypeErrorRecoveryLocked();
							ResetFreshSessionRecoveryLocked();
						}
						Log?.Invoke($"超强AI2.0 三条长期会话均明确 TypeError；最新账号/局号/回合/OptionsPacket/局面指纹仍完全匹配，前 {freshSessionRecoveryAttempt3.Attempts} 条三路新隔离会话中，{ShortUuid(freshSessionRecoveryAttempt3.Recovery.RequestUuid)} 已接受当前完整局面。" + "仅该匹配返回进入执行队列，其他返回均已丢弃。");
					}
					if ((object)freshSessionRecoveryAttempt3.Recovery == null)
					{
						int count;
						lock (_sync)
						{
							count = _hotStandbyRequestUuids.Count;
						}
						return CacheExhaustedTypeErrorRecovery(state, expectedTurn, payloadFingerprint, binding, 1 + count + freshSessionRecoveryAttempt3.Attempts);
					}
				}
			}
			goto IL_1640;
			IL_1640:
			if (afterStation && (requestBudget.IsCancellationRequested || Stopwatch.GetElapsedTime(requestStarted).TotalSeconds >= postStationBudget))
			{
				return EmptyRead();
			}
			if (!IsBindingCurrent(binding, out string error3))
			{
				Log?.Invoke("超强AI2.0 已丢弃不再匹配当前局面的接口返回：" + error3 + "。");
				return EmptyRead();
			}
			if (!recoveredFromHotStandby && detectiveGuess == 0)
			{
				await SynchronizeHotStandbySessionsAsync(profile, requestObject, requestBudget.Token).ConfigureAwait(continueOnCapturedContext: false);
			}
			IReadOnlyList<ZqAction> raw;
			if (detectiveGuess > 0)
			{
				NativeJournal?.Battlegrounds("bg-detective-guess", new
				{
					Turn = state.Turn,
					Gold = state.Gold,
					Target = detectiveGuess
				});
				Log?.Invoke($"超强AI3.0 接口明确不支持特邀侦探，按对手信息在本次二选一中猜测实体 {detectiveGuess}。");
				raw = new _003C_003Ez__ReadOnlySingleElementList<ZqAction>(new ZqAction
				{
					Option = "choice",
					Target = JsonSerializer.SerializeToElement(detectiveGuess)
				});
			}
			else
			{
				ZqPredictResult zqPredictResult = wrapper.Result ?? throw new InvalidDataException("超强AI2.0 成功响应缺少 result。");
				raw = zqPredictResult.Rec ?? Array.Empty<ZqAction>();
			}
			lock (_sync)
			{
				suppressRepeatedShopToggle = _lastSuccessfulShopToggleTurn == expectedTurn;
			}
			NeteaseBoxRecommendation recommendation = MapActions(raw);
			native = _native;
			if (native != null && native.IncludesDuos)
			{
				recommendation = RecoverNativeUnspentGold(state, recommendation, expectedTurn);
			}
			else if (_native != null && binding.OptionsPacketId > 0 && binding.OptionsPacketId != _nativeGoldRecheckPacket && CanRecoverNativeUnspentGold(state, recommendation, _nativeGoldRecoveryTurn == expectedTurn) && IsNativeTerminalResponse(raw) && !projectionState.IsShopFrozen && !state.Shop.Any((BattlegroundsEntity c) => bool.TryParse(c.Tags.GetValueOrDefault("unity.frozen"), out var result2) & result2))
			{
				IReadOnlyList<ZqAction> readOnlyList = await RecheckNativeEndTurnAsync(profile, state, projectionState, binding, json, compressed, requestStarted, requestBudget.Token, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
				if (readOnlyList == null)
				{
					string error4;
					return IsBindingCurrent(binding, out error4) ? CacheRejectedScene(expectedTurn, payloadFingerprint) : EmptyRead();
				}
				raw = readOnlyList;
				recommendation = MapActions(raw);
				if (IsNativeTerminalResponse(raw))
				{
					recommendation = RecoverNativeUnspentGold(state, recommendation, expectedTurn);
				}
			}
			if (suppressRepeatedShopToggle && !recommendation.Data.Any((NeteaseBoxRecommendedAction action) => action.ActionName == "unfreeze") && raw.Any((ZqAction action) => (action?.Option ?? "").Trim().Equals("freeze", StringComparison.OrdinalIgnoreCase) || (action?.Option ?? "").Trim().Equals("unfreeze", StringComparison.OrdinalIgnoreCase)))
			{
				Log?.Invoke($"超强AI2.0 已忽略盒子同一酒馆回合内重复的冻/解冻开关：回合={expectedTurn}。");
			}
			IReadOnlyList<NeteaseBoxBattlegroundsRearrangeObservation> rearrangements = Array.Empty<NeteaseBoxBattlegroundsRearrangeObservation>();
			if (!IsHeroChoice(state, snapshot) && state.Phase == BattlegroundsPhase.Recruit && state.DiscoverOptions.Count == 0 && state.Board.Count > 1 && ((_native == null) ? ShouldRequestFinalRearrangement(state, recommendation) : (IsFinalCountdown(state) || (state.Gold <= 0 && ShouldRequestFinalRearrangement(state, recommendation)))) && !WasRearrangementRequested(expectedTurn))
			{
				RecordNativeStationRequest(state, expectedTurn);
				ZqRearrangeResponse zqRearrangeResponse = await PostEncryptedAsync<ZqRearrangeResponse>(profile, "/hs/predict/zq_rearrange", json, compressed, requestBudget.Token).ConfigureAwait(continueOnCapturedContext: false);
				if (!zqRearrangeResponse.Status || (object)zqRearrangeResponse.Result == null)
				{
					ThrowIfAuthenticationFailure(zqRearrangeResponse.Msg, zqRearrangeResponse.Ret);
					throw new InvalidOperationException($"超强AI2.0 站位接口拒绝当前战棋局面：{zqRearrangeResponse.Msg} (ret={zqRearrangeResponse.Ret})。");
				}
				rearrangements = MapRearrangements(zqRearrangeResponse.Result.Recommendations, state, expectedTurn, snapshot);
				await SynchronizeHotStandbyRearrangementSessionsAsync(profile, requestObject, requestBudget.Token).ConfigureAwait(continueOnCapturedContext: false);
				lock (_sync)
				{
					_lastRearrangementRequestTurn = expectedTurn;
				}
			}
			if (IsRequestSuperseded(fingerprint))
			{
				return EmptyRead();
			}
			if (IsFinalCountdown(state) && rearrangements.Count > 0 && recommendation.Data.Any((NeteaseBoxRecommendedAction action) => !action.ActionName.Trim().Equals("end_turn", StringComparison.OrdinalIgnoreCase) && !action.ActionName.Trim().Equals("pass", StringComparison.OrdinalIgnoreCase)))
			{
				recommendation = recommendation with
				{
					Data = new _003C_003Ez__ReadOnlySingleElementList<NeteaseBoxRecommendedAction>(new NeteaseBoxRecommendedAction
					{
						ActionName = "end_turn"
					})
				};
				Log?.Invoke($"超强AI2.0 已进入最终倒计时；保留 {state.Gold} 枚未用铸币并优先执行盒子站位。");
			}
			long revision = Interlocked.Increment(ref _revision);
			Log?.Invoke($"超强AI2.0 直接推荐：回合={expectedTurn}，HTTP={(DateTimeOffset.UtcNow - started).TotalMilliseconds:0}ms，局面={json.Length}/{compressed.Length}字节，A打法={recommendation.Data.Count}，站位={rearrangements.Count}；盒子内存读取=0。");
			if (raw.Any((ZqAction action) => action.ExtensionData.Count > 0))
			{
				Log?.Invoke("超强AI2.0 返回扩展字段：" + SerializeRecommendationTrace(raw));
			}
			NeteaseBoxBattlegroundsReadResult neteaseBoxBattlegroundsReadResult = new NeteaseBoxBattlegroundsReadResult(new _003C_003Ez__ReadOnlySingleElementList<NeteaseBoxRecommendationObservation>(new NeteaseBoxRecommendationObservation(recommendation, DateTimeOffset.UtcNow, 0, 0uL)), rearrangements, revision);
			lock (_sync)
			{
				_lastCompletedPayloadFingerprint = payloadFingerprint;
				_lastCompletedRead = neteaseBoxBattlegroundsReadResult;
				_lastCompletedExpectedTurn = expectedTurn;
				_acceptedBinding = binding;
				_sameSceneBoxFallbackBinding = null;
				_confirmedRearrangementContinuationKey = "";
				_pipelineContinuationEligible = false;
				_lastTransitionWaitKey = "";
				ResetTypeErrorRecoveryLocked();
				ResetFreshSessionRecoveryLocked();
			}
			return neteaseBoxBattlegroundsReadResult;
		}
		NeteaseBoxRecommendation MapActions(IReadOnlyList<ZqAction> actions)
		{
			return MapRecommendation(actions, state, expectedTurn, snapshot, suppressRepeatedShopToggle, (_native == null) ? null : GetNativeProjectedOptions(requestObject), (_native == null) ? ((bool?)null) : new bool?(projectionState.IsShopFrozen));
		}
	}

	internal static bool ShouldRequestFinalRearrangement(BattlegroundsGameState state, NeteaseBoxRecommendation recommendation)
	{
		if (!((recommendation.Data.Count == 0) ? (state.Gold <= 0) : StartsWithEndTurn(recommendation)))
		{
			return IsFinalCountdown(state);
		}
		return true;
	}

	internal static bool StartsWithEndTurn(NeteaseBoxRecommendation recommendation)
	{
		string text = recommendation.Data.FirstOrDefault((NeteaseBoxRecommendedAction action) => !string.IsNullOrWhiteSpace(action.ActionName) && !action.ActionName.Trim().Equals("replace", StringComparison.OrdinalIgnoreCase))?.ActionName.Trim().ToLowerInvariant();
		if (text == "end_turn" || text == "pass")
		{
			return true;
		}
		return false;
	}

	private static bool IsFinalCountdown(BattlegroundsGameState state)
	{
		if (state.Phase != BattlegroundsPhase.Recruit)
		{
			return false;
		}
		double num = ReadStateDouble(state, "unity.turnTimerRemainingSec", -1.0);
		if (num > 0.0)
		{
			return num <= (ReadStateBool(state, "hsauto.ai3") ? 8.0 : 10.0);
		}
		if (!ReadStateBool(state, "unity.turnTimerRopeActive"))
		{
			return ReadStateBool(state, "unity.turnTimer.ropeActive");
		}
		return true;
	}

	private bool IsFinalRearrangementDueLocked(BattlegroundsGameState state, int expectedTurn)
	{
		return IsFinalRearrangementDue(state, expectedTurn, _lastRearrangementRequestTurn);
	}

	internal static bool IsFinalRearrangementDue(BattlegroundsGameState state, int expectedTurn, int lastRearrangementRequestTurn)
	{
		if (state.Board.Count > 1 && IsFinalCountdown(state))
		{
			return lastRearrangementRequestTurn != expectedTurn;
		}
		return false;
	}

	private bool WasRearrangementRequested(int expectedTurn)
	{
		lock (_sync)
		{
			return _lastRearrangementRequestTurn == expectedTurn;
		}
	}

	private bool IsRequestSuperseded(string fingerprint)
	{
		lock (_sync)
		{
			return !string.Equals(_lastRequestFingerprint, fingerprint, StringComparison.Ordinal);
		}
	}

	private NeteaseBoxBattlegroundsReadResult EmptyRead()
	{
		return new NeteaseBoxBattlegroundsReadResult(Array.Empty<NeteaseBoxRecommendationObservation>(), Array.Empty<NeteaseBoxBattlegroundsRearrangeObservation>(), Volatile.Read(in _revision));
	}

	private NeteaseBoxBattlegroundsReadResult CacheRejectedScene(int expectedTurn, string payloadFingerprint, NeteaseDirectBattlegroundsRequestBinding? sameSceneBoxFallbackBinding = null)
	{
		NeteaseBoxBattlegroundsReadResult neteaseBoxBattlegroundsReadResult = EmptyRead();
		lock (_sync)
		{
			_lastCompletedPayloadFingerprint = payloadFingerprint;
			_lastCompletedRead = neteaseBoxBattlegroundsReadResult;
			_lastCompletedExpectedTurn = expectedTurn;
			_pipelineContinuationEligible = false;
			_lastReadUsedPipelineContinuation = false;
			_acceptedBinding = null;
			_sameSceneBoxFallbackBinding = sameSceneBoxFallbackBinding;
			return neteaseBoxBattlegroundsReadResult;
		}
	}

	private NeteaseBoxBattlegroundsReadResult CacheExhaustedTypeErrorRecovery(BattlegroundsGameState state, int expectedTurn, string payloadFingerprint, NeteaseDirectBattlegroundsRequestBinding binding, int attemptsThisPass)
	{
		bool flag = HasSuccessfulSameSceneBoxExchange(binding);
		int typeErrorCountForPayload;
		bool flag2;
		int value;
		lock (_sync)
		{
			if (!string.Equals(_typeErrorPayloadFingerprint, payloadFingerprint, StringComparison.Ordinal))
			{
				_typeErrorPayloadFingerprint = payloadFingerprint;
				_typeErrorCountForPayload = 0;
			}
			_typeErrorCountForPayload += Math.Max(0, attemptsThisPass);
			typeErrorCountForPayload = _typeErrorCountForPayload;
			_pipelineContinuationEligible = false;
			_acceptedBinding = null;
			_confirmedRearrangementContinuationKey = "";
			_lastCompletedRead = null;
			_lastCompletedExpectedTurn = 0;
			_lastCompletedPayloadFingerprint = "";
			flag2 = !flag && TryScheduleFreshSessionRecoveryRetryLocked(state, binding, payloadFingerprint);
			value = _freshSessionRecoveryRound + 1;
		}
		if (flag2)
		{
			Log?.Invoke($"超强AI2.0 本次累计 {typeErrorCountForPayload} 条长期/隔离会话均拒绝同一局面；该指纹冷却 {FreshSessionRecoveryCooldown.TotalMilliseconds:0}ms，期间不重发。" + "冷却后重新读取最新稳定局面；仅当账号/局号/回合/OptionsPacket/指纹仍完全一致" + $"且剩余时间充足时，才启动第 {value}/" + $"{3} 轮三路恢复。");
		}
		else
		{
			Log?.Invoke($"超强AI2.0 本次累计 {typeErrorCountForPayload} 条长期/隔离会话均拒绝同一局面；" + (flag ? "同指纹盒子原包已到达，停止普通请求并交由实体及局面校验后的盒子备用通道。" : "该指纹已达到有界恢复次数或回合安全余量，不再发送普通请求。等待实体、金币或 OptionsPacket 变化，并保留倒计时站位安全线。"));
		}
		return CacheRejectedScene(expectedTurn, payloadFingerprint, binding);
	}

	private bool ShouldRestartFreshSessionRecoveryLocked(BattlegroundsGameState state, string stateFingerprint)
	{
		Task<NeteaseBoxBattlegroundsReadResult>? lastRequest = _lastRequest;
		if (lastRequest != null && lastRequest.IsCompleted && _freshSessionRecoveryRetryScheduled && DateTimeOffset.UtcNow >= _freshSessionRecoveryRetryNotBeforeUtc && string.Equals(_freshSessionRecoveryStateFingerprint, stateFingerprint, StringComparison.Ordinal))
		{
			return HasFreshSessionRecoveryRetryBudget(state, _freshSessionRecoveryRound);
		}
		return false;
	}

	private bool TryScheduleFreshSessionRecoveryRetryLocked(BattlegroundsGameState state, NeteaseDirectBattlegroundsRequestBinding binding, string payloadFingerprint)
	{
		if ((!_hotStandbySessionsEnabled && _native == null) || !string.Equals(_freshSessionRecoveryPayloadFingerprint, payloadFingerprint, StringComparison.Ordinal) || !string.Equals(_freshSessionRecoveryStateFingerprint, binding.StateFingerprint, StringComparison.Ordinal) || !HasFreshSessionRecoveryRetryBudget(state, _freshSessionRecoveryRound))
		{
			_freshSessionRecoveryRetryScheduled = false;
			_freshSessionRecoveryRetryNotBeforeUtc = DateTimeOffset.MinValue;
			return false;
		}
		_freshSessionRecoveryRetryScheduled = true;
		_freshSessionRecoveryRetryNotBeforeUtc = DateTimeOffset.UtcNow + FreshSessionRecoveryCooldown;
		return true;
	}

	internal static bool HasFreshSessionRecoveryRetryBudget(BattlegroundsGameState state, int completedRounds)
	{
		bool flag = completedRounds >= 3;
		if (!flag)
		{
			BattlegroundsPhase phase = state.Phase;
			bool flag2 = ((phase == BattlegroundsPhase.Recruit || phase == BattlegroundsPhase.Discover) ? true : false);
			flag = !flag2;
		}
		if (flag || IsFinalCountdown(state))
		{
			return false;
		}
		double num = ReadStateDouble(state, "unity.turnTimerRemainingSec", -1.0);
		if (!(num <= 0.0))
		{
			return num > 12.5;
		}
		return true;
	}

	private CancellationTokenSource CreateRequestBudget(BattlegroundsGameState state, CancellationToken cancellationToken, bool afterStation = false)
	{
		CancellationTokenSource cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		double num = ReadStateDouble(state, "unity.turnTimerRemainingSec", -1.0);
		double val = ((num > 0.0) ? Math.Max(0.25, num - (afterStation ? 2.0 : 10.0)) : 12.0);
		cancellationTokenSource.CancelAfter(TimeSpan.FromSeconds(Math.Min(12.0, val)));
		return cancellationTokenSource;
	}

	internal static async Task<T> ExecutePrimaryTransportAttemptAsync<T>(Func<CancellationToken, Task<T>> sendAsync, CancellationToken turnBudgetToken, TimeSpan? attemptTimeout = null)
	{
		using CancellationTokenSource attempt = CancellationTokenSource.CreateLinkedTokenSource(turnBudgetToken);
		attempt.CancelAfter(attemptTimeout ?? PrimaryTransportAttemptTimeout);
		return await sendAsync(attempt.Token).ConfigureAwait(continueOnCapturedContext: false);
	}

	private async Task<NeteaseBoxBattlegroundsReadResult> RequestFinalRearrangementOnlyAsync(NeteaseDirectRequestProfile profile, BattlegroundsGameState state, int expectedTurn, string fingerprint, string payloadFingerprint, NeteaseBattlegroundsPowerSnapshot snapshot, Dictionary<string, object?> requestObject, NeteaseDirectBattlegroundsRequestBinding binding, byte[] json, byte[] compressed, DateTimeOffset started, CancellationToken cancellationToken)
	{
		IReadOnlyList<NeteaseBoxBattlegroundsRearrangeObservation> rearrangements = Array.Empty<NeteaseBoxBattlegroundsRearrangeObservation>();
		if (state.Board.Count > 1 && !WasRearrangementRequested(expectedTurn))
		{
			RecordNativeStationRequest(state, expectedTurn);
			using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			double num = ReadStateDouble(state, "unity.turnTimerRemainingSec", 3.0);
			linked.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(num - 0.5, 0.25, 4.0)));
			try
			{
				bool recoveredFromHotStandby = false;
				ZqRearrangeResponse zqRearrangeResponse = await PostEncryptedAsync<ZqRearrangeResponse>(profile, "/hs/predict/zq_rearrange", json, compressed, linked.Token).ConfigureAwait(continueOnCapturedContext: false);
				if (!zqRearrangeResponse.Status || (object)zqRearrangeResponse.Result == null)
				{
					ThrowIfAuthenticationFailure(zqRearrangeResponse.Msg, zqRearrangeResponse.Ret);
					if (!zqRearrangeResponse.Msg.Contains("TypeError", StringComparison.OrdinalIgnoreCase))
					{
						throw new InvalidOperationException($"超强AI2.0 站位接口拒绝当前战棋局面：{zqRearrangeResponse.Msg} (ret={zqRearrangeResponse.Ret})。");
					}
					string failedPrimaryUuid = _requestUuid;
					HotStandbyRearrangementRecovery hotStandbyRearrangementRecovery = await TryRecoverRearrangementFromHotStandbyAsync(profile, requestObject, linked.Token).ConfigureAwait(continueOnCapturedContext: false);
					if ((object)hotStandbyRearrangementRecovery == null)
					{
						Log?.Invoke("超强AI2.0 倒计时站位接口及已同步热备用均返回 TypeError；不启用冷 UUID、不重发旧指纹，由炉石安全切入战斗。");
						return CacheRejectedScene(expectedTurn, payloadFingerprint);
					}
					zqRearrangeResponse = hotStandbyRearrangementRecovery.Response;
					recoveredFromHotStandby = true;
					json = hotStandbyRearrangementRecovery.RequestJson;
					compressed = hotStandbyRearrangementRecovery.Compressed;
					binding = CreateRequestBinding(state, expectedTurn, fingerprint, payloadFingerprint, requestObject);
					Log?.Invoke("超强AI2.0 倒计时站位主会话 TypeError；已从 " + ShortUuid(failedPrimaryUuid) + " 切到开局同步的热备用 " + ShortUuid(hotStandbyRearrangementRecovery.RequestUuid) + "，仅发布当前同指纹站位结果。");
				}
				if (!IsBindingCurrent(binding, out string error))
				{
					Log?.Invoke("超强AI2.0 已丢弃过期倒计时站位：" + error + "。");
					return EmptyRead();
				}
				ZqRearrangeResult zqRearrangeResult = zqRearrangeResponse.Result ?? throw new InvalidDataException("超强AI2.0 成功站位响应缺少 result。");
				rearrangements = MapRearrangements(zqRearrangeResult.Recommendations, state, expectedTurn, snapshot);
				if (!recoveredFromHotStandby)
				{
					await SynchronizeHotStandbyRearrangementSessionsAsync(profile, requestObject, linked.Token).ConfigureAwait(continueOnCapturedContext: false);
				}
				lock (_sync)
				{
					_lastRearrangementRequestTurn = expectedTurn;
				}
			}
			catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
			{
				Log?.Invoke("超强AI2.0 倒计时站位请求已触及本回合预算；停止等待，由炉石安全切入战斗。");
				return CacheRejectedScene(expectedTurn, payloadFingerprint);
			}
		}
		NeteaseBoxRecommendation payload = new NeteaseBoxRecommendation
		{
			ChoiceId = (int)Math.Clamp(snapshot.StateRevision, 1L, 2147483647L),
			OptionId = ReadStateInt(state, "unity.optionsPacketId", 0),
			TurnNum = expectedTurn,
			Status = 2,
			Data = new _003C_003Ez__ReadOnlySingleElementList<NeteaseBoxRecommendedAction>(new NeteaseBoxRecommendedAction
			{
				ActionName = "end_turn"
			})
		};
		NeteaseBoxBattlegroundsReadResult neteaseBoxBattlegroundsReadResult = new NeteaseBoxBattlegroundsReadResult(Revision: Interlocked.Increment(ref _revision), Actions: new _003C_003Ez__ReadOnlySingleElementList<NeteaseBoxRecommendationObservation>(new NeteaseBoxRecommendationObservation(payload, DateTimeOffset.UtcNow, 0, 0uL)), Rearrangements: rearrangements);
		lock (_sync)
		{
			_lastCompletedPayloadFingerprint = payloadFingerprint;
			_lastCompletedRead = neteaseBoxBattlegroundsReadResult;
			_lastCompletedExpectedTurn = expectedTurn;
			_acceptedBinding = binding;
			_pipelineContinuationEligible = false;
			RememberCountdownOrderLocked(state, rearrangements);
		}
		Log?.Invoke($"超强AI2.0 最终倒计时优先请求一次站位：HTTP={(DateTimeOffset.UtcNow - started).TotalMilliseconds:0}ms，站位={rearrangements.Count}。");
		return neteaseBoxBattlegroundsReadResult;
	}

	private NeteaseDirectBattlegroundsRequestBinding CreateRequestBinding(BattlegroundsGameState state, int expectedTurn, string fingerprint, string payloadFingerprint, IReadOnlyDictionary<string, object?> request)
	{
		string runtimeAccountIdentity;
		int runtimeProcessId;
		lock (_sync)
		{
			runtimeAccountIdentity = _runtimeAccountIdentity;
			runtimeProcessId = _runtimeProcessId;
		}
		return new NeteaseDirectBattlegroundsRequestBinding(runtimeAccountIdentity, runtimeProcessId, state.MatchId, state.Turn, expectedTurn, ReadStateInt(state, "unity.optionsPacketId", 0), fingerprint, payloadFingerprint, request.GetValueOrDefault("uuid")?.ToString() ?? "", NeteaseBattlegroundsPredictorSceneSignature.Build(state, expectedTurn));
	}

	private bool IsBindingCurrent(NeteaseDirectBattlegroundsRequestBinding binding, out string error)
	{
		lock (_sync)
		{
			BattlegroundsGameState state = _state;
			if ((object)state == null)
			{
				error = "当前账号尚无局面";
				return false;
			}
			string b = ComputeFingerprint(state, binding.PredictorTurn);
			if (!string.Equals(binding.AccountIdentity, _runtimeAccountIdentity, StringComparison.Ordinal) || binding.HearthstoneProcessId != _runtimeProcessId || !string.Equals(binding.MatchId, state.MatchId, StringComparison.Ordinal) || binding.GameTurn != state.Turn || binding.OptionsPacketId != ReadStateInt(state, "unity.optionsPacketId", 0) || !string.Equals(binding.StateFingerprint, b, StringComparison.Ordinal) || !string.Equals(_lastRequestFingerprint, b, StringComparison.Ordinal))
			{
				error = $"账号/局号/回合/OptionsPacket/指纹至少一项已变化（请求包={binding.OptionsPacketId}，当前包={ReadStateInt(state, "unity.optionsPacketId", 0)}）";
				return false;
			}
		}
		error = "";
		return true;
	}

	internal bool TryValidateAcceptedRecommendation(BattlegroundsGameState state, out string error)
	{
		lock (_sync)
		{
			if (_lastReadUsedPipelineContinuation)
			{
				if ((object)_acceptedBinding != null && string.Equals(_acceptedBinding.AccountIdentity, _runtimeAccountIdentity, StringComparison.Ordinal) && _acceptedBinding.HearthstoneProcessId == _runtimeProcessId && string.Equals(_acceptedBinding.MatchId, state.MatchId, StringComparison.Ordinal) && _acceptedBinding.GameTurn == state.Turn)
				{
					error = "";
					return true;
				}
				error = "连续方案的账号、局号或回合已变化";
				return false;
			}
			if ((object)_acceptedBinding == null)
			{
				error = "接口返回尚未建立完整绑定";
				return false;
			}
			string b = ComputeFingerprint(state, _acceptedBinding.PredictorTurn);
			if (string.Equals(_acceptedBinding.AccountIdentity, _runtimeAccountIdentity, StringComparison.Ordinal) && _acceptedBinding.HearthstoneProcessId == _runtimeProcessId && string.Equals(_acceptedBinding.MatchId, state.MatchId, StringComparison.Ordinal) && _acceptedBinding.GameTurn == state.Turn && _acceptedBinding.OptionsPacketId == ReadStateInt(state, "unity.optionsPacketId", 0) && string.Equals(_acceptedBinding.StateFingerprint, b, StringComparison.Ordinal))
			{
				error = "";
				return true;
			}
		}
		error = "接口返回与执行前账号/局号/回合/OptionsPacket/局面指纹不完全匹配";
		return false;
	}

	internal bool TryTakeSameSceneBoxPredictorFallback(BattlegroundsGameState state, out NeteaseBoxRecommendationObservation observation, out string error)
	{
		observation = null;
		NeteaseDirectBattlegroundsRequestBinding binding;
		NeteaseBoxPredictorExchange neteaseBoxPredictorExchange;
		lock (_sync)
		{
			binding = _sameSceneBoxFallbackBinding;
			neteaseBoxPredictorExchange = (((object)binding == null) ? null : (from item in _boxPredictorExchanges
				where item.CapturedAt >= DateTimeOffset.UtcNow.AddSeconds(-6.0) && string.Equals(item.SceneSignature, binding.BoxSceneSignature, StringComparison.Ordinal)
				orderby item.CapturedAt descending
				select item).FirstOrDefault());
		}
		if ((object)binding == null)
		{
			error = "当前局面没有直连 TypeError 绑定";
			return false;
		}
		if (!IsBindingCurrent(binding, out error))
		{
			return false;
		}
		if (!string.Equals(NeteaseBattlegroundsPredictorSceneSignature.Build(state, binding.PredictorTurn), binding.BoxSceneSignature, StringComparison.Ordinal))
		{
			error = "盒子原包场景签名与执行前局面不一致";
			return false;
		}
		if ((object)neteaseBoxPredictorExchange == null)
		{
			error = "当前同场景盒子原包尚未到达";
			return false;
		}
		ZqPredictResponse zqPredictResponse;
		try
		{
			zqPredictResponse = JsonSerializer.Deserialize<ZqPredictResponse>(neteaseBoxPredictorExchange.ResponseJson, JsonOptions);
		}
		catch (JsonException ex)
		{
			error = "盒子原包响应解析失败：" + ex.Message;
			return false;
		}
		if ((object)zqPredictResponse != null && zqPredictResponse.Status)
		{
			ZqPredictResult? result = zqPredictResponse.Result;
			if ((object)result != null && result.Status == 200)
			{
				IReadOnlyList<ZqAction> rec = zqPredictResponse.Result.Rec;
				if (rec != null && rec.Count > 0)
				{
					NeteaseBattlegroundsPowerSnapshot battlegroundsSnapshot;
					try
					{
						battlegroundsSnapshot = _tracker.GetBattlegroundsSnapshot();
					}
					catch (InvalidOperationException ex2)
					{
						error = "Power.log 尚未提供盒子原包实体映射：" + ex2.Message;
						return false;
					}
					NeteaseBoxRecommendation payload = MapRecommendation(rec, state, binding.PredictorTurn, battlegroundsSnapshot);
					observation = new NeteaseBoxRecommendationObservation(payload, neteaseBoxPredictorExchange.CapturedAt, 0, 0uL);
					lock (_sync)
					{
						_boxPredictorExchanges.Remove(neteaseBoxPredictorExchange);
					}
					error = "";
					return true;
				}
			}
		}
		error = "盒子原包未包含可发布的成功方案A";
		return false;
	}

	internal bool TryAcceptSameSceneBoxFallback(out string error)
	{
		NeteaseDirectBattlegroundsRequestBinding sameSceneBoxFallbackBinding;
		lock (_sync)
		{
			sameSceneBoxFallbackBinding = _sameSceneBoxFallbackBinding;
		}
		if ((object)sameSceneBoxFallbackBinding == null)
		{
			error = "当前局面没有直连 TypeError 绑定";
			return false;
		}
		if (!IsBindingCurrent(sameSceneBoxFallbackBinding, out error))
		{
			return false;
		}
		lock (_sync)
		{
			_acceptedBinding = sameSceneBoxFallbackBinding;
			_lastReadUsedPipelineContinuation = false;
			_pipelineContinuationEligible = false;
		}
		error = "";
		return true;
	}

	internal bool TryPublishSameSceneBoxPredictorFallback(BattlegroundsGameState state, out string error)
	{
		if (!TryTakeSameSceneBoxPredictorFallback(state, out NeteaseBoxRecommendationObservation observation, out error))
		{
			return false;
		}
		NeteaseDirectBattlegroundsRequestBinding sameSceneBoxFallbackBinding;
		lock (_sync)
		{
			sameSceneBoxFallbackBinding = _sameSceneBoxFallbackBinding;
		}
		if ((object)sameSceneBoxFallbackBinding == null || !IsBindingCurrent(sameSceneBoxFallbackBinding, out error))
		{
			return false;
		}
		long revision = Interlocked.Increment(ref _revision);
		NeteaseBoxBattlegroundsReadResult neteaseBoxBattlegroundsReadResult = new NeteaseBoxBattlegroundsReadResult(new _003C_003Ez__ReadOnlySingleElementList<NeteaseBoxRecommendationObservation>(observation), Array.Empty<NeteaseBoxBattlegroundsRearrangeObservation>(), revision);
		lock (_sync)
		{
			_lastCompletedRead = neteaseBoxBattlegroundsReadResult;
			_lastCompletedExpectedTurn = sameSceneBoxFallbackBinding.PredictorTurn;
			_lastCompletedPayloadFingerprint = sameSceneBoxFallbackBinding.PayloadFingerprint;
			_acceptedBinding = sameSceneBoxFallbackBinding;
			_lastRequestFingerprint = sameSceneBoxFallbackBinding.StateFingerprint;
			_lastRequest = Task.FromResult(neteaseBoxBattlegroundsReadResult);
			_lastReadUsedPipelineContinuation = false;
			_pipelineContinuationEligible = false;
		}
		error = "";
		return true;
	}

	internal bool TryValidateConfirmedRearrangementContinuation(BattlegroundsGameState state, BotAction action, out string error)
	{
		if (action.Type != BotActionType.ReorderBoard || !action.Parameters.TryGetValue("max1.rearrangementKey", out string value) || string.IsNullOrWhiteSpace(value) || !action.Parameters.TryGetValue("max1.desiredOrder", out string value2))
		{
			error = "不是已确认站位的连续步骤";
			return false;
		}
		int[] array = (from s in value2.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			select int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : 0).ToArray();
		int[] array2 = state.Board.Select((BattlegroundsEntity entity) => ParseId(entity.EntityId)).ToArray();
		int num = Math.Max(1, (state.Turn + 1) / 2);
		lock (_sync)
		{
			if ((object)_acceptedBinding == null || !string.Equals(_confirmedRearrangementContinuationKey, value, StringComparison.Ordinal) || !string.Equals(_acceptedBinding.AccountIdentity, _runtimeAccountIdentity, StringComparison.Ordinal) || _acceptedBinding.HearthstoneProcessId != _runtimeProcessId || !string.Equals(_acceptedBinding.MatchId, state.MatchId, StringComparison.Ordinal) || _acceptedBinding.GameTurn != state.Turn || _acceptedBinding.PredictorTurn != num)
			{
				error = "已确认站位的账号、进程、局号或回合绑定已变化";
				return false;
			}
		}
		if (array.Length == 0 || array.Any((int entityId) => entityId <= 0) || !array.All(((IEnumerable<int>)array2).Contains) || !Enumerable.Contains(array2, ParseId(action.SourceEntityId)) || !Enumerable.Contains(array2, ParseId(action.TargetEntityId)))
		{
			error = "已确认站位的实体集合或下一移动目标已变化";
			return false;
		}
		error = "";
		return true;
	}

	private bool CanContinueAcceptedPipelineLocked(BattlegroundsGameState state, int expectedTurn, string fingerprint)
	{
		if ((object)_acceptedBinding == null)
		{
			_lastPipelineContinuationRejectionReason = "缺少当前推荐绑定";
			return false;
		}
		if (state.Phase != BattlegroundsPhase.Recruit || IsFinalCountdown(state) || state.Turn != _acceptedBinding.GameTurn || expectedTurn != _acceptedBinding.PredictorTurn || !string.Equals(state.MatchId, _acceptedBinding.MatchId, StringComparison.Ordinal))
		{
			_lastPipelineContinuationRejectionReason = "账号/局号/回合或阶段已变化";
			return false;
		}
		if (string.Equals(fingerprint, _lastExecutedStateFingerprint, StringComparison.Ordinal))
		{
			_lastPipelineContinuationRejectionReason = "尚未观察到权威局面推进";
			return false;
		}
		int num = ReadStateInt(state, "unity.optionsPacketId", 0);
		bool flag = _lastExecutedOptionsPacketId > 0 && num > 0 && num != _lastExecutedOptionsPacketId;
		bool flag2 = state.Gold != _lastExecutedGold;
		BattlegroundsEntity battlegroundsEntity = ((_lastExecutedSourceEntityId > 0) ? state.Board.Concat(state.Hand).Concat(state.Shop).FirstOrDefault((BattlegroundsEntity entity) => ParseId(entity.EntityId) == _lastExecutedSourceEntityId) : null);
		bool flag3;
		switch (_lastExecutedActionName)
		{
		case "buy":
		case "buy_special":
			flag3 = (object)battlegroundsEntity == null || battlegroundsEntity.Zone != BattlegroundsZone.Shop;
			break;
		case "sell":
			flag3 = (object)battlegroundsEntity == null || battlegroundsEntity.Zone != BattlegroundsZone.Board;
			break;
		case "play":
		case "special":
			flag3 = (object)battlegroundsEntity == null || battlegroundsEntity.Zone != BattlegroundsZone.Hand;
			break;
		default:
			flag3 = false;
			break;
		}
		bool flag4 = flag3;
		switch (_lastExecutedActionName)
		{
		case "buy":
		case "buy_special":
		case "sell":
		case "play":
		case "special":
			flag3 = true;
			break;
		default:
			flag3 = false;
			break;
		}
		if (flag3 && !flag4)
		{
			_lastPipelineContinuationRejectionReason = $"上一动作={_lastExecutedActionName}，实体={_lastExecutedSourceEntityId} 尚未离开原区域";
			return false;
		}
		if (!flag && !flag2 && !flag4)
		{
			_lastPipelineContinuationRejectionReason = "OptionsPacket、金币和实体均未按预期变化";
			return false;
		}
		if (!IsNextPipelineStepStillExecutableLocked(state))
		{
			if (string.IsNullOrWhiteSpace(_lastPipelineContinuationRejectionReason))
			{
				_lastPipelineContinuationRejectionReason = "下一步实体、区域或费用前置条件不再成立";
			}
			return false;
		}
		_lastPipelineContinuationRejectionReason = "";
		return true;
	}

	private bool IsNextPipelineStepStillExecutableLocked(BattlegroundsGameState state)
	{
		NeteaseBoxRecommendedAction neteaseBoxRecommendedAction = (((object)_lastCompletedRead == null) ? null : (from item in _lastCompletedRead.Actions.SelectMany((NeteaseBoxRecommendationObservation observation) => observation.Payload.Data.Select((NeteaseBoxRecommendedAction action, int index) => (action: action, index: index)))
			where item.index > _lastExecutedActionIndex
			select item.action).FirstOrDefault((NeteaseBoxRecommendedAction action) =>
		{
			string text2 = action.ActionName.Trim().ToLowerInvariant();
			bool flag3;
			switch (text2)
			{
			default:
				if (text2.Length == 0)
				{
					goto case "end_turn";
				}
				goto case null;
			case "end_turn":
			case "pass":
				flag3 = true;
				break;
			case null:
				flag3 = false;
				break;
			}
			return !flag3;
		}));
		if ((object)neteaseBoxRecommendedAction == null)
		{
			return false;
		}
		string text = neteaseBoxRecommendedAction.ActionName.Trim().ToLowerInvariant();
		int entityId = ReadReferenceEntityId(neteaseBoxRecommendedAction.Card);
		BattlegroundsEntity battlegroundsEntity = ((entityId > 0) ? state.Shop.Concat(state.Hand).Concat(state.Board).FirstOrDefault((BattlegroundsEntity entity) => ParseId(entity.EntityId) == entityId) : null);
		bool flag;
		switch (text)
		{
		case "buy":
			flag = (object)battlegroundsEntity != null && battlegroundsEntity.Zone == BattlegroundsZone.Shop && state.Gold >= ResolveBuyCost(state);
			break;
		case "buy_special":
			flag = (object)battlegroundsEntity != null && battlegroundsEntity.Zone == BattlegroundsZone.Shop && state.Gold >= Math.Max(0, battlegroundsEntity.Cost);
			break;
		case "play":
		case "special":
			flag = (object)battlegroundsEntity != null && battlegroundsEntity.Zone == BattlegroundsZone.Hand;
			break;
		case "sell":
			flag = (object)battlegroundsEntity != null && battlegroundsEntity.Zone == BattlegroundsZone.Board;
			break;
		case "refresh":
		case "replace":
			flag = state.Gold >= ReadStateInt(state, "unity.refreshCost", 1);
			break;
		default:
			flag = true;
			break;
		}
		bool flag2 = flag;
		if (!flag2)
		{
			_lastPipelineContinuationRejectionReason = $"下一步={text}，实体={entityId}，区域={battlegroundsEntity?.Zone.ToString() ?? "missing"}，金币={state.Gold}，随从购买费={ResolveBuyCost(state)}";
		}
		return flag2;
	}

	private static int ReadReferenceEntityId(JsonElement reference)
	{
		if (reference.ValueKind != JsonValueKind.Object || !reference.TryGetProperty("ENTITY_ID", out var value) || !value.TryGetInt32(out var value2))
		{
			return 0;
		}
		return value2;
	}

	private bool HasRemainingActionablePipelineStepLocked(int completedActionIndex)
	{
		return _lastCompletedRead?.Actions.SelectMany((NeteaseBoxRecommendationObservation observation) => observation.Payload.Data.Select((NeteaseBoxRecommendedAction action, int index) => (action: action, index: index))).Any(((NeteaseBoxRecommendedAction action, int index) item) =>
		{
			bool flag = item.index > completedActionIndex;
			if (flag)
			{
				string text = item.action.ActionName.Trim().ToLowerInvariant();
				bool flag2;
				switch (text)
				{
				default:
					if (text.Length == 0)
					{
						goto case "end_turn";
					}
					goto case null;
				case "end_turn":
				case "pass":
					flag2 = true;
					break;
				case null:
					flag2 = false;
					break;
				}
				flag = !flag2;
			}
			return flag;
		}) ?? false;
	}

	internal static bool TryValidateRequestStructure(IReadOnlyDictionary<string, object?> request, BattlegroundsGameState state, int expectedTurn, out string error)
	{
		byte[] array;
		try
		{
			array = JsonSerializer.SerializeToUtf8Bytes(request, JsonOptions);
		}
		catch (Exception ex) when ((ex is JsonException || ex is NotSupportedException) && !HsAuto.Core.Monitoring.MemoryFailure.Is(ex))
		{
			error = "请求含不可序列化字段：" + ex.Message;
			return false;
		}
		using JsonDocument jsonDocument = JsonDocument.Parse(array);
		JsonElement rootElement = jsonDocument.RootElement;
		if (rootElement.ValueKind != JsonValueKind.Object || !rootElement.TryGetProperty("type", out var value) || value.GetString() != "normal" || !rootElement.TryGetProperty("uuid", out var value2) || string.IsNullOrWhiteSpace(value2.GetString()) || !rootElement.TryGetProperty("btag", out var value3) || string.IsNullOrWhiteSpace(value3.GetString()))
		{
			error = "根字段 type/uuid/btag 不完整";
			return false;
		}
		if (!rootElement.TryGetProperty("available_races", out var value4) || value4.ValueKind != JsonValueKind.Array || value4.GetArrayLength() == 0 || value4.EnumerateArray().Any((JsonElement item) => !item.TryGetInt32(out var value26) || value26 <= 0))
		{
			error = "available_races 不是非空正整数数组";
			return false;
		}
		bool flag = rootElement.TryGetProperty("mulligan", out var value5);
		bool flag2 = rootElement.TryGetProperty("turns", out var value6);
		if (flag == flag2)
		{
			error = "mulligan 与 turns 必须且只能出现一个";
			return false;
		}
		if (flag)
		{
			if (value5.ValueKind != JsonValueKind.Object || !value5.TryGetProperty("states", out var value7) || value7.ValueKind != JsonValueKind.Array || value7.GetArrayLength() != 1 || !value5.TryGetProperty("choices", out var value8) || !value8.TryGetProperty("entities", out var value9) || value9.ValueKind != JsonValueKind.Array || value9.GetArrayLength() < 2 || value9.EnumerateArray().Any((JsonElement entity) => !entity.TryGetProperty("ENTITY_ID", out var value26) || !value26.TryGetInt32(out var value27) || value27 <= 0 || !entity.TryGetProperty("CARD_ID", out var value28) || string.IsNullOrWhiteSpace(value28.GetString())))
			{
				error = "英雄选择 states/choices 与盒子结构不一致";
				return false;
			}
			JsonElement property = value7[0].GetProperty("entities");
			if (!property.TryGetProperty("game", out var value10) || value10.ValueKind != JsonValueKind.Array || value10.GetArrayLength() != 1 || !value10[0].TryGetProperty("ENTITY_ID", out var value11) || !value11.TryGetInt32(out var value12) || value12 <= 0 || !value8.TryGetProperty("type", out var value13) || !value13.ValueEquals("MULLIGAN") || !value8.TryGetProperty("source", out var value14) || !value14.TryGetProperty("ENTITY_ID", out var value15) || !value15.TryGetInt32(out var value16) || value16 != value12 || !property.TryGetProperty("my_hand_heros", out var value17) || value17.ValueKind != JsonValueKind.Array || value17.GetArrayLength() != value9.GetArrayLength() || value17.EnumerateArray().Any((JsonElement entity) => !entity.TryGetProperty("CARDTYPE", out var value26) || ((value26.ValueKind != JsonValueKind.Number || !value26.TryGetInt32(out var value27) || value27 != 3) && (value26.ValueKind != JsonValueKind.String || !value26.ValueEquals("HERO")))))
			{
				error = "英雄选择必须来自 GameEntity，且 my_hand_heros 只能包含真实 HERO 实体";
				return false;
			}
			error = "";
			return true;
		}
		if (value6.ValueKind != JsonValueKind.Array || value6.GetArrayLength() != 1 || !rootElement.TryGetProperty("recommend_version", out var value18) || value18.GetString() != "1.1.1")
		{
			error = "招募请求 turns/recommend_version 不完整";
			return false;
		}
		JsonElement jsonElement = value6[0];
		if (!jsonElement.TryGetProperty("turn", out var value19) || !value19.TryGetProperty("TURN", out var value20) || !value20.TryGetInt32(out var value21) || value21 != expectedTurn || !jsonElement.TryGetProperty("actions", out var value22) || value22.ValueKind != JsonValueKind.Array || value22.GetArrayLength() != 1)
		{
			error = "招募 turn/actions 与当前盒子回合不一致";
			return false;
		}
		JsonElement jsonElement2 = value22[0];
		if (!jsonElement2.TryGetProperty("state", out var value23) || value23.ValueKind != JsonValueKind.Object || !jsonElement2.TryGetProperty("history", out var value24) || value24.ValueKind != JsonValueKind.Object || jsonElement2.TryGetProperty("options", out var value25) == jsonElement2.TryGetProperty("choices", out value25))
		{
			error = "招募 action 必须含 state/history 且 options/choices 二选一";
			return false;
		}
		if ((state.Phase == BattlegroundsPhase.Recruit && jsonElement2.TryGetProperty("choices", out value25)) || (state.Phase == BattlegroundsPhase.Discover && jsonElement2.TryGetProperty("options", out value25)))
		{
			error = "action options/choices 与当前阶段不一致";
			return false;
		}
		error = "";
		return true;
	}

	internal static string SerializeRecommendationTrace(IReadOnlyList<ZqAction> raw)
	{
		return JsonSerializer.Serialize(ProjectRecommendationTrace(raw), JsonOptions);
	}

	internal static byte[] SerializeRecommendationResponseTrace(bool status, string msg, int ret, int? resultStatus, IReadOnlyList<ZqAction>? raw)
	{
		return JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
		{
			["status"] = status,
			["msg"] = msg,
			["ret"] = ret,
			["result"] = (resultStatus.HasValue ? new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
			{
				["status"] = resultStatus.Value,
				["rec"] = ((raw == null) ? null : ProjectRecommendationTrace(raw))
			} : null)
		}, JsonOptions);
	}

	private static Dictionary<string, object?>[] ProjectRecommendationTrace(IReadOnlyList<ZqAction> raw)
	{
		return raw.Select((ZqAction action) =>
		{
			Dictionary<string, object> dictionary = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
			{
				["option"] = action.Option,
				["position"] = action.Position
			};
			if (action.Target.ValueKind != JsonValueKind.Undefined)
			{
				dictionary["target"] = action.Target;
			}
			foreach (KeyValuePair<string, JsonElement> extensionDatum in action.ExtensionData)
			{
				if (extensionDatum.Value.ValueKind != JsonValueKind.Undefined)
				{
					dictionary[extensionDatum.Key] = extensionDatum.Value;
				}
			}
			return dictionary;
		}).ToArray();
	}

	private Dictionary<string, object?> BuildRequest(BattlegroundsGameState state, int expectedTurn, NeteaseBattlegroundsPowerSnapshot snapshot, NeteaseDirectRequestProfile profile)
	{
		Dictionary<string, object>[] array = snapshot.Entities.Select(NormalizePowerEntity).ToArray();
		ApplyUnityShopRuntimeState(array, state.Shop);
		int[] value = ReadAvailableRaces(state);
		Dictionary<string, object> dictionary = new Dictionary<string, object>
		{
			["type"] = "normal",
			["uuid"] = _requestUuid,
			["btag"] = (string.IsNullOrWhiteSpace(snapshot.BattleTag) ? profile.BattleTag : snapshot.BattleTag),
			["available_races"] = value
		};
		Dictionary<string, object> entity = FindEntity(array, (Dictionary<string, object> entity2) => ReadInt(entity2, "CONTROLLER") == snapshot.LocalController && ReadString(entity2, "CARDTYPE") == "PLAYER");
		Dictionary<string, object> dictionary2 = FindEntity(array, (Dictionary<string, object> entity2) => ReadInt(entity2, "CONTROLLER") == snapshot.LocalController && ReadString(entity2, "CARDTYPE") == "HERO" && ReadString(entity2, "ZONE") == "PLAY");
		Dictionary<string, object> dictionary3 = FindEntity(array, (Dictionary<string, object> entity2) => ReadInt(entity2, "CONTROLLER") == snapshot.LocalController && ReadString(entity2, "CARDTYPE") == "HERO_POWER" && ReadString(entity2, "ZONE") == "PLAY");
		if (IsHeroChoice(state, snapshot))
		{
			lock (_sync)
			{
				_initialPlayerStates = PreferMoreCompletePlayerStates(_initialPlayerStates, BuildPlayerStates(array));
			}
			dictionary["mulligan"] = BuildMulligan(state, snapshot, array);
			dictionary["players"] = BuildRatings(state, snapshot, array);
			return dictionary;
		}
		state = PrepareStateHealthHistory(state, expectedTurn, dictionary2);
		dictionary["recommend_version"] = "1.1.1";
		dictionary["hero"] = new Dictionary<string, object>
		{
			["HERO_POWER"] = ReadString(dictionary3, "CARD_ID"),
			["HERO"] = ((!string.IsNullOrWhiteSpace(state.HeroCardId)) ? state.HeroCardId : ReadString(dictionary2, "CARD_ID"))
		};
		Dictionary<string, object> dictionary4 = BuildTurnHeader(state, expectedTurn, snapshot, array, dictionary2, dictionary3);
		Dictionary<string, object> value2;
		lock (_sync)
		{
			int num = ReadInt(entity, "NEXT_OPPONENT_PLAYER_ID");
			if (_opponentTrackingTurn != expectedTurn)
			{
				if (_opponentTrackingTurn > 0 && expectedTurn > _opponentTrackingTurn)
				{
					_lastOpponentPlayerId = _currentOpponentPlayerId;
				}
				_opponentTrackingTurn = expectedTurn;
			}
			if (num > 0)
			{
				_currentOpponentPlayerId = num;
			}
			Dictionary<string, object> dictionary5 = BuildPlayerStates(array);
			ApplyObservedOpponentStates(dictionary5, _observedOpponentStates);
			ApplyLivePlayerRaceCounts(dictionary5, state.Tags);
			ApplyObservedPlayerTierFallbacks(dictionary5, expectedTurn, snapshot.LocalPlayerId, state.TavernTier);
			if (_initialPlayerStatesTurn != expectedTurn)
			{
				if (dictionary5.Count >= 8)
				{
					_initialPlayerStates = dictionary5;
					_initialPlayerStatesTurn = expectedTurn;
				}
				else
				{
					_initialPlayerStates = PreferMoreCompletePlayerStates(_initialPlayerStates, dictionary5);
				}
			}
			else if (_initialPlayerStates != null)
			{
				MergePlayerStateInitHistory(_initialPlayerStates, dictionary5);
			}
			value2 = _initialPlayerStates ?? dictionary5;
			if (expectedTurn > 1 && dictionary4["LAST_OPPONENT_PLAYER_ID"] == null && _lastOpponentPlayerId > 0)
			{
				dictionary4["LAST_OPPONENT_PLAYER_ID"] = _lastOpponentPlayerId;
			}
		}
		dictionary4["HERO_NUM"] = CountBattlegroundsHeroes(array);
		dictionary4["PLAYERS_STATE_INIT"] = value2;
		dictionary["turns"] = new object[1]
		{
			new Dictionary<string, object>
			{
				["turn"] = dictionary4,
				["actions"] = new Dictionary<string, object>[1] { BuildActionState(state, expectedTurn, snapshot, array, dictionary2, dictionary3, ReadSelectedOptions()) }
			}
		};
		return dictionary;
	}

	private static Dictionary<string, object?> BuildMulligan(BattlegroundsGameState state, NeteaseBattlegroundsPowerSnapshot snapshot, IReadOnlyList<Dictionary<string, object>> entities)
	{
		Dictionary<string, object>[] array = SelectEntities(entities, (Dictionary<string, object> entity) => ReadString(entity, "CARDTYPE") == "GAME").Select(ProjectRawBoxEntity).ToArray();
		Dictionary<string, object>[] array2 = array;
		foreach (Dictionary<string, object> dictionary in array2)
		{
			if ((object)state.Duos != null && (!dictionary.ContainsKey("GAME_TYPE") || !dictionary.ContainsKey("FormatType")))
			{
				throw new NeteaseSnapshotRefreshRequiredException("AI3.0双人等待本局原生玩法与赛制元数据，撤销旧请求。");
			}
			dictionary.TryAdd("GAME_TYPE", "GT_BATTLEGROUNDS");
			dictionary.TryAdd("FormatType", "FT_WILD");
			dictionary.TryAdd("SCENARIO_ID", ReadInt(dictionary, "937"));
			dictionary["STEP"] = "BEGIN_MULLIGAN";
		}
		Dictionary<string, object>[] value = SelectEntities(entities, (Dictionary<string, object> entity) => ReadString(entity, "CARDTYPE") == "PLAYER" && ReadInt(entity, "CONTROLLER") == snapshot.LocalController).Select(ProjectRawBoxEntity).ToArray();
		Dictionary<int, BattlegroundsEntity> visibleChoices = state.DiscoverOptions.ToDictionary((BattlegroundsEntity entity) => ParseId(entity.EntityId), (BattlegroundsEntity entity) => entity);
		IReadOnlyDictionary<string, string> allChoiceNames = ReadHeroChoiceNames(state);
		int[] array3 = snapshot.ChoiceEntityIds.Where((int id) => id > 0).ToArray();
		IEnumerable<Dictionary<string, object>?> source;
		if (array3.Length == 0)
		{
			IEnumerable<Dictionary<string, object>> enumerable = SelectEntities(entities, (Dictionary<string, object> entity) => ReadInt(entity, "CONTROLLER") == snapshot.LocalController && ReadString(entity, "CARDTYPE") == "HERO" && ReadString(entity, "ZONE") == "HAND");
			source = enumerable;
		}
		else
		{
			source = from id in array3
				select FindById(entities, id) into entity
				where entity != null
				select entity;
		}
		Dictionary<string, object>[] source2 = source.Cast<Dictionary<string, object>>().ToArray();
		Dictionary<string, object>[] value2 = source2.OrderBy((Dictionary<string, object> entity) => ReadInt(entity, "ENTITY_ID")).Select(ProjectRawBoxEntity).ToArray();
		Dictionary<string, object>[] source3 = (from entity in source2
			orderby ReadInt(entity, "ZONE_POSITION"), ReadInt(entity, "ENTITY_ID")
			select entity).ToArray();
		int val = ReadInt(array.FirstOrDefault(), "4298");
		Dictionary<string, object> dictionary2 = new Dictionary<string, object>();
		dictionary2["states"] = new object[1]
		{
			new Dictionary<string, object>
			{
				["entities"] = new Dictionary<string, object>
				{
					["my_player"] = value,
					["game"] = array,
					["my_hand_heros"] = value2
				},
				["reroll_coins"] = Math.Max(0, val)
			}
		};
		dictionary2["choices"] = new Dictionary<string, object>
		{
			["type"] = "MULLIGAN",
			["source"] = new Dictionary<string, object>
			{
				["ENTITY_ID"] = ((snapshot.ChoiceSourceEntityId > 0) ? snapshot.ChoiceSourceEntityId : ReadInt(array.FirstOrDefault(), "ENTITY_ID")),
				["CARD_ID"] = null
			},
			["entities"] = source3.Select((Dictionary<string, object> rawEntity) =>
			{
				Dictionary<string, object> entity = ProjectRawBoxEntity(rawEntity);
				int num2 = ReadInt(entity, "ENTITY_ID");
				string value3 = ReadString(entity, "CARD_ID");
				visibleChoices.TryGetValue(num2, out var value4);
				return new Dictionary<string, object>
				{
					["ENTITY_ID"] = num2,
					["CARD_ID"] = value3,
					["ZONE_POSITION"] = ReadInt(entity, "ZONE_POSITION"),
					["ENTITY_NAME"] = value4?.Name ?? allChoiceNames.GetValueOrDefault(num2.ToString(CultureInfo.InvariantCulture), ""),
					["ATK"] = value4?.Attack ?? 0,
					["HEALTH"] = value4?.Health ?? ReadInt(entity, "HEALTH"),
					["ZONE_NAME"] = "choice_popup",
					["RARITY"] = ProjectHeroChoiceRarity(entity)
				};
			}).ToArray()
		};
		return dictionary2;
	}

	private static string ProjectHeroChoiceRarity(IReadOnlyDictionary<string, object> entity)
	{
		return ReadInt(entity, "RARITY") switch
		{
			1 => "COMMON", 
			3 => "RARE", 
			4 => "EPIC", 
			5 => "LEGENDARY", 
			_ => "FREE", 
		};
	}

	private static IReadOnlyDictionary<string, string> ReadHeroChoiceNames(BattlegroundsGameState state)
	{
		if (!state.Tags.TryGetValue("netease.heroChoiceNames", out string value) || string.IsNullOrWhiteSpace(value))
		{
			return new Dictionary<string, string>(StringComparer.Ordinal);
		}
		try
		{
			return JsonSerializer.Deserialize<Dictionary<string, string>>(value, JsonOptions) ?? new Dictionary<string, string>(StringComparer.Ordinal);
		}
		catch (JsonException)
		{
			return new Dictionary<string, string>(StringComparer.Ordinal);
		}
	}

	internal void InvalidateRecommendationAfterFailure()
	{
		lock (_sync)
		{
			_lastRequestFingerprint = "";
			_lastRequest = null;
			_lastCompletedPayloadFingerprint = "";
			_confirmedRearrangementContinuationKey = "";
		}
	}

	private static object[] BuildRatings(BattlegroundsGameState state, NeteaseBattlegroundsPowerSnapshot snapshot, IReadOnlyList<Dictionary<string, object>> entities)
	{
		IReadOnlyDictionary<int, int> observedRatings = ReadBattlegroundsPlayerRatings(state);
		Dictionary<string, object>[] array = (from playerId in Enumerable.Range(1, 7)
			select new Dictionary<string, object> { ["rating"] = observedRatings.GetValueOrDefault(playerId, 0) }).ToArray();
		Dictionary<string, object>[] array2 = SelectEntities(entities, (Dictionary<string, object> entity2) => ReadString(entity2, "CARDTYPE") == "PLAYER");
		foreach (Dictionary<string, object> entity in array2)
		{
			int num2 = ReadInt(entity, "PLAYER_ID");
			if ((num2 >= 1 && num2 <= 7) || 1 == 0)
			{
				int num3 = ReadInt(entity, "BACON_RATING_HIDDEN");
				if (num3 <= 0)
				{
					num3 = ReadInt(entity, "BACON_RATING");
				}
				Dictionary<string, object> dictionary = new Dictionary<string, object> { ["rating"] = ((num3 > 0) ? num3 : observedRatings.GetValueOrDefault(num2, 0)) };
				if (ReadInt(entity, "CONTROLLER") == snapshot.LocalController)
				{
					dictionary["rating"] = Math.Max(0, state.BattlegroundsRating);
					dictionary["btag"] = snapshot.BattleTag;
					dictionary["gameaccountid"] = ReadInt(entity, "_GAME_ACCOUNT_ID_LO");
				}
				array[num2 - 1] = dictionary;
			}
		}
		return array.Cast<object>().ToArray();
	}

	private static IReadOnlyDictionary<int, int> ReadBattlegroundsPlayerRatings(BattlegroundsGameState state)
	{
		if (!state.Tags.TryGetValue("netease.playerRatings", out string value) || string.IsNullOrWhiteSpace(value))
		{
			return new Dictionary<int, int>();
		}
		Dictionary<int, int> dictionary = new Dictionary<int, int>();
		string[] array = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		int result = default;
		int result2 = default;
		foreach (string text in array)
		{
			int num = text.IndexOf(':', StringComparison.Ordinal);
			int num3;
			if (num > 0 && int.TryParse(text.Substring(0, num), NumberStyles.Integer, CultureInfo.InvariantCulture, out result))
			{
				string text2 = text;
				int num2 = num + 1;
				num3 = ((!int.TryParse(text2.Substring(num2, text2.Length - num2), NumberStyles.Integer, CultureInfo.InvariantCulture, out result2)) ? 1 : 0);
			}
			else
			{
				num3 = 1;
			}
			bool flag = (byte)num3 != 0;
			if (!flag)
			{
				bool flag2 = ((result < 1 || result > 7) ? true : false);
				flag = flag2;
			}
			if (!flag && result2 > 0)
			{
				dictionary[result] = result2;
			}
		}
		return dictionary;
	}

	private static Dictionary<string, object?> BuildTurnHeader(BattlegroundsGameState state, int expectedTurn, NeteaseBattlegroundsPowerSnapshot snapshot, IReadOnlyList<Dictionary<string, object>> entities, Dictionary<string, object>? hero, Dictionary<string, object>? heroPower)
	{
		Dictionary<string, object> dictionary = FindEntity(entities, (Dictionary<string, object> entity) => ReadString(entity, "CARDTYPE") == "PLAYER" && ReadInt(entity, "CONTROLLER") == snapshot.LocalController);
		Dictionary<string, object> dictionary2 = new Dictionary<string, object>
		{
			["HERO_POWER"] = ReadString(heroPower, "CARD_ID"),
			["HERO_NUM"] = Math.Max(8, BuildPlayerStates(entities).Count),
			["TURN"] = expectedTurn
		};
		int num = ReadInt(hero, "PLAYER_LEADERBOARD_PLACE");
		dictionary2["MY_HERO_RANK"] = ((num > 0) ? num : ReadInt(dictionary, "PLAYER_LEADERBOARD_PLACE"));
		dictionary2["RESOURCES"] = ResolveTurnResources(state, dictionary);
		dictionary2["NEXT_OPPONENT_PLAYER_ID"] = ReadInt(dictionary, "NEXT_OPPONENT_PLAYER_ID");
		dictionary2["LAST_OPPONENT_PLAYER_ID"] = NullWhenZero(ReadInt(dictionary, "LAST_OPPONENT_PLAYER_ID"));
		dictionary2["BACON_PLAYER_NUM_HERO_BUDDIES_GAINED"] = ReadInt(dictionary, "BACON_PLAYER_NUM_HERO_BUDDIES_GAINED");
		dictionary2["BACON_HERO_BUDDY_PROGRESS"] = ReadInt(dictionary, "BACON_HERO_BUDDY_PROGRESS");
		dictionary2["MY_PLAYER_ID"] = snapshot.LocalPlayerId;
		dictionary2["PLAYERS_STATE_INIT"] = BuildPlayerStates(entities);
		Dictionary<string, object> dictionary3 = dictionary2;
		if (expectedTurn > 1)
		{
			dictionary3["LAST_WIN"] = ReadInt(dictionary, "BACON_WON_LAST_COMBAT") != 0;
		}
		return dictionary3;
	}

	private static Dictionary<string, object?> BuildActionState(BattlegroundsGameState state, int expectedTurn, NeteaseBattlegroundsPowerSnapshot snapshot, IReadOnlyList<Dictionary<string, object>> entities, Dictionary<string, object>? hero, Dictionary<string, object>? heroPower, IReadOnlyList<string> selectedOptions)
	{
		Dictionary<string, object> dictionary = FindEntity(entities, (Dictionary<string, object> entity) => ReadString(entity, "CARDTYPE") == "PLAYER" && ReadInt(entity, "CONTROLLER") == snapshot.LocalController);
		Dictionary<string, object>[] stateEntities = MergeStateEntitiesInPowerOrder(state.Board, entities);
		Dictionary<string, object>[] source = MergeStateEntitiesInPowerOrder(state.Hand, entities);
		Dictionary<string, object>[] source2 = MergeStateEntitiesInPowerOrder(state.Shop, entities);
		Dictionary<string, object>[] stateEntities2 = source2.Where((Dictionary<string, object> entity) => !IsBoxSpecialCard(entity)).ToArray();
		Dictionary<string, object>[] stateEntities3 = source2.Where(IsBoxSpecialCard).ToArray();
		Dictionary<string, object>[] stateEntities4 = source.Where((Dictionary<string, object> entity) => !IsBoxSpecialCard(entity)).ToArray();
		Dictionary<string, object>[] stateEntities5 = source.Where(IsBoxSpecialCard).ToArray();
		Dictionary<string, object> dictionary2 = new Dictionary<string, object>
		{
			["HERO_POWER_COST"] = NullWhenZero(ReadInt(heroPower, "COST")),
			["HEALTH"] = state.HeroHealth,
			["ARMOR"] = ReadInt(hero, "ARMOR"),
			["PLAYER_TECH_LEVEL"] = state.TavernTier,
			["TECH_UP_COST"] = ResolveTavernUpgradeCost(state, entities),
			["REFRESH_COST"] = ReadStateInt(state, "unity.refreshCost", 1),
			["REFRESH_COST_HEALTH"] = null,
			["BUY_COST"] = ResolveBuyCost(state),
			["RESOURCES"] = ResolveAvailableGold(state, dictionary),
			["HERO_POWER"] = ReadString(heroPower, "CARD_ID"),
			["HERO_POWER_MECHANISM"] = ProjectScriptData(heroPower),
			["MY_PLAYER"] = ((dictionary == null) ? null : ProjectRawBoxEntity(dictionary)),
			["HERO_POWERS"] = SelectEntities(entities, (Dictionary<string, object> entity) => ReadInt(entity, "CONTROLLER") == snapshot.LocalController && ReadString(entity, "CARDTYPE") == "HERO_POWER" && ReadString(entity, "ZONE") == "PLAY").Select(ProjectRawBoxEntity).ToArray(),
			["DARK_GIFT_DISCOVERY"] = NullWhenEmpty(ProjectDarkGiftDiscovery(state, entities, snapshot.LocalController)),
			["PLAYERS_STATE_REAL_TIME"] = BuildRealtimePlayerStates(entities)
		};
		if (ShouldIncludeHeroPowerError(state, heroPower))
		{
			dictionary2["HERO_POWER_ERROR"] = ResolveHeroPowerError(state, heroPower);
		}
		ApplyObservedPlayerTierFallbacks((Dictionary<string, object>)dictionary2["PLAYERS_STATE_REAL_TIME"], expectedTurn, snapshot.LocalPlayerId, state.TavernTier);
		AddWhenNotEmpty(dictionary2, "PLAYER_ENCHANTMENT", ProjectPlayerEnchantments(entities, dictionary));
		AddWhenNotEmpty(dictionary2, "TRINKETS", ProjectTrinkets(entities, snapshot.LocalController));
		AddWhenNotEmpty(dictionary2, "SPECIAL_CARDS_OF_BACONSHOP", ProjectSpecialStateEntities(stateEntities3, "baconshop", includeShopCost: true, entities));
		AddWhenNotEmpty(dictionary2, "MINIONS_OF_BACONSHOP", ProjectMinionStateEntities(stateEntities2, "baconshop", entities));
		AddWhenNotEmpty(dictionary2, "MINIONS_IN_HAND", ProjectMinionStateEntities(stateEntities4, "hand", entities));
		AddWhenNotEmpty(dictionary2, "SPECIAL_CARDS_IN_HAND", ProjectSpecialStateEntities(stateEntities5, "hand", includeShopCost: false, entities));
		AddWhenNotEmpty(dictionary2, "MINIONS_LINEUP", ProjectMinionStateEntities(stateEntities, "play", entities));
		Dictionary<string, object> dictionary3 = new Dictionary<string, object>
		{
			["state"] = dictionary2,
			["history"] = new Dictionary<string, object>
			{
				["HEALTH"] = ReadHealthHistory(state),
				["SELECTED_OPTION"] = selectedOptions
			}
		};
		if (state.Phase == BattlegroundsPhase.Discover && state.DiscoverOptions.Count > 0)
		{
			dictionary3["choices"] = BuildChoices(state, snapshot, entities);
		}
		else
		{
			dictionary3["options"] = BuildOptions(state, entities, heroPower);
		}
		return dictionary3;
	}

	private static Dictionary<string, object?> BuildOptions(BattlegroundsGameState state, IReadOnlyList<Dictionary<string, object>> entities, Dictionary<string, object>? heroPower)
	{
		Dictionary<string, object> dictionary = new Dictionary<string, object>();
		Dictionary<string, object> dictionary2 = new Dictionary<string, object>
		{
			["ENTITY_ID"] = null,
			["CARD_ID"] = null
		};
		if ((state.DarkGiftCost > 0 || state.CanBuyDarkGift) && IsNativeControlOptionAvailable(state, "darkGift"))
		{
			int num = ReadStateInt(state, "unity.darkGiftEntityId", 0);
			if (num > 0)
			{
				dictionary["dark_gift"] = new Dictionary<string, object>
				{
					["ENTITY_ID"] = num,
					["CARD_ID"] = state.Tags.GetValueOrDefault("unity.darkGiftCardId", "")
				};
			}
		}
		if (state.Board.Count > 0)
		{
			dictionary["rearrange"] = new Dictionary<string, object>(dictionary2);
		}
		AddControlOption(dictionary, state, "refresh", "refresh");
		AddControlOption(dictionary, state, "freeze", "freeze");
		if (state.CanUpgradeTavern)
		{
			AddControlOption(dictionary, state, "upgrade", "upgrade");
		}
		int num2 = ReadStateInt(state, "unity.dragSellEntityId", 0);
		if (num2 > 0 && state.Board.Count > 0 && IsNativeControlOptionAvailable(state, "dragSell"))
		{
			dictionary["sell"] = new Dictionary<string, object>
			{
				["ENTITY_ID"] = num2,
				["CARD_ID"] = state.Tags.GetValueOrDefault("unity.dragSellCardId", ""),
				["targets"] = (from entity in state.Board
					select ParseId(entity.EntityId) into id
					where id > 0
					select id).ToArray()
			};
		}
		var source = (from entity in state.Hand
			select new
			{
				Entity = entity,
				IsSpecial = IsBoxSpecialCard(MergeStateEntity(entity, FindById(entities, ParseId(entity.EntityId))))
			} into item
			where IsCurrentNativeOption(item.Entity)
			select item).ToArray();
		BattlegroundsEntity[] array = (from item in source
			where !item.IsSpecial
			select item.Entity).ToArray();
		if (array.Length != 0)
		{
			dictionary["play"] = new Dictionary<string, object>
			{
				["ENTITY_ID"] = null,
				["CARD_ID"] = null,
				["targets"] = array.Select((BattlegroundsEntity entity) => BuildOptionTarget(entity, includeCardId: true, includeStats: true)).ToArray()
			};
		}
		BattlegroundsEntity[] array2 = (from item in source
			where item.IsSpecial
			select item.Entity).ToArray();
		if (array2.Length != 0)
		{
			dictionary["special"] = new Dictionary<string, object>
			{
				["ENTITY_ID"] = null,
				["CARD_ID"] = null,
				["targets"] = array2.Select((BattlegroundsEntity entity) => BuildOptionTarget(entity, includeCardId: true, includeStats: false)).ToArray()
			};
		}
		BattlegroundsEntity[] array3 = state.Board.Where(IsCurrentNativeOption).ToArray();
		if (array3.Length == 0 && !HasNativeOptionSnapshot(state))
		{
			array3 = state.Board.Where((BattlegroundsEntity entity) => ReadInt(FindById(entities, ParseId(entity.EntityId)), "HAS_ACTIVATE_POWER") > 0).ToArray();
		}
		if (array3.Length != 0)
		{
			dictionary["activate"] = new Dictionary<string, object>
			{
				["ENTITY_ID"] = ParseId(array3[0].EntityId),
				["CARD_ID"] = null,
				["targets"] = array3.Select((BattlegroundsEntity entity) => BuildOptionTarget(entity, includeCardId: false, includeStats: false)).ToArray()
			};
		}
		bool result = default;
		var source2 = (((state.Tags.TryGetValue("unity.buyTargetSnapshotAvailable", out string value) && bool.TryParse(value, out result)) & result) ? state.Shop.Where((BattlegroundsEntity entity) =>
		{
			bool result2 = default;
			return (entity.Tags.TryGetValue("unity.currentBuyOption", out string value2) && bool.TryParse(value2, out result2)) & result2;
		}).ToArray() : state.Shop.ToArray()).Select((BattlegroundsEntity entity) => new
		{
			Entity = entity,
			IsSpecial = IsBoxSpecialCard(MergeStateEntity(entity, FindById(entities, ParseId(entity.EntityId))))
		}).ToArray();
		if (source2.Any(item => !item.IsSpecial))
		{
			dictionary["buy"] = BuildShopBuyOption(state, "buy", from item in source2
				where !item.IsSpecial
				select item.Entity);
		}
		if (source2.Any(item => item.IsSpecial))
		{
			dictionary["buy_special"] = BuildShopBuyOption(state, "buy", from item in source2
				where item.IsSpecial
				select item.Entity);
		}
		bool num3;
		if (!HasNativeOptionSnapshot(state))
		{
			if (heroPower == null || ReadInt(heroPower, "COST") > state.Gold || ReadInt(heroPower, "EXHAUSTED") != 0)
			{
				goto IL_06ad;
			}
			num3 = ReadInt(heroPower, "HIDE_COST") == 0;
		}
		else
		{
			num3 = ReadStateBool(state, "unity.heroPowerOptionAvailable");
		}
		if (num3)
		{
			int num4 = ReadStateInt(state, "unity.heroPowerOptionEntityId", 0);
			string valueOrDefault = state.Tags.GetValueOrDefault("unity.heroPowerOptionCardId", "");
			dictionary["hero_skill"] = new Dictionary<string, object>
			{
				["ENTITY_ID"] = ((num4 > 0) ? num4 : ReadInt(heroPower, "ENTITY_ID")),
				["CARD_ID"] = ((!string.IsNullOrWhiteSpace(valueOrDefault)) ? valueOrDefault : ReadString(heroPower, "CARD_ID")),
				["targets"] = ReadStateEntityIdList(state, "unity.heroPowerTargetEntityIds")
			};
		}
		goto IL_06ad;
		IL_06ad:
		dictionary["rearrange_baconshop"] = new Dictionary<string, object>(dictionary2);
		return dictionary;
	}

	private static bool IsStableRecruitPredictorPosition(BattlegroundsGameState state, IReadOnlyDictionary<string, object?> request)
	{
		return string.IsNullOrWhiteSpace(GetRecruitPredictorTransitionWaitReason(state, request, 0));
	}

	internal static string GetRecruitPredictorTransitionWaitReason(BattlegroundsGameState state, IReadOnlyDictionary<string, object?> request, int minimumShopMinionCountAfterRefresh, bool nativeAcquisition = false)
	{
		if (state.Phase != BattlegroundsPhase.Recruit)
		{
			return "";
		}
		bool flag = nativeAcquisition && state.Shop.Count == 0 && ReadStateBool(state, "unity.optionsPacketAvailable") && ReadStateInt(state, "unity.optionsPacketId", 0) > 0;
		if ((state.Shop.Count == 0 && !flag) || !request.TryGetValue("turns", out object value) || !(value is Array { Length: not 0 } array) || !(array.GetValue(0) is IReadOnlyDictionary<string, object> readOnlyDictionary) || !readOnlyDictionary.TryGetValue("actions", out var value2) || !(value2 is Array { Length: not 0 } array2) || !(array2.GetValue(0) is IReadOnlyDictionary<string, object> readOnlyDictionary2) || !readOnlyDictionary2.TryGetValue("options", out var value3) || !(value3 is IReadOnlyDictionary<string, object> readOnlyDictionary3))
		{
			return "等待酒馆对象与原生操作就绪";
		}
		if (!readOnlyDictionary2.TryGetValue("state", out var value4) || !(value4 is IReadOnlyDictionary<string, object> projectedState))
		{
			return "等待酒馆局面投影就绪";
		}
		int num = CountProjectedZoneEntities(projectedState, new _003C_003Ez__ReadOnlySingleElementList<string>("MINIONS_OF_BACONSHOP"));
		if (!IsPostRefreshShopRowComplete(num, minimumShopMinionCountAfterRefresh))
		{
			return $"等待刷新后的完整酒馆随从行生成（当前普通随从 {num}/{minimumShopMinionCountAfterRefresh}；酒馆法术槽位允许变化）";
		}
		if (!ProjectedZoneMatches(projectedState, new _003C_003Ez__ReadOnlyArray<string>(new string[2] { "MINIONS_OF_BACONSHOP", "SPECIAL_CARDS_OF_BACONSHOP" }), state.Shop.Count))
		{
			return "等待酒馆实体位置与 Power.log 稳定";
		}
		if (!ProjectedZoneMatches(projectedState, new _003C_003Ez__ReadOnlyArray<string>(new string[2] { "MINIONS_IN_HAND", "SPECIAL_CARDS_IN_HAND" }), state.Hand.Count))
		{
			return "等待手牌实体位置与 Power.log 稳定";
		}
		if (!ProjectedZoneMatches(projectedState, new _003C_003Ez__ReadOnlySingleElementList<string>("MINIONS_LINEUP"), state.Board.Count))
		{
			return "等待场面实体位置与 Power.log 稳定";
		}
		if (!flag && !readOnlyDictionary3.Keys.Any((string key) =>
		{
			bool flag2 = ((key == "rearrange" || key == "rearrange_baconshop") ? true : false);
			return !flag2;
		}))
		{
			return "等待酒馆原生操作就绪";
		}
		return "";
	}

	internal static bool IsPostRefreshShopRowComplete(int currentShopCount, int minimumShopCount)
	{
		if (minimumShopCount > 0)
		{
			return currentShopCount >= minimumShopCount;
		}
		return true;
	}

	private static int CountProjectedZoneEntities(IReadOnlyDictionary<string, object?> projectedState, IReadOnlyList<string> keys)
	{
		int num = 0;
		foreach (string key in keys)
		{
			if (projectedState.TryGetValue(key, out object value) && value != null)
			{
				if (!(value is Array array))
				{
					return 0;
				}
				num += array.Length;
			}
		}
		return num;
	}

	internal static int CountCurrentNativeShopMinions(BattlegroundsGameState state)
	{
		return Enumerable.Count(state.Shop, (BattlegroundsEntity entity) => !entity.IsSpell);
	}

	private void AcceptStablePostRefreshShopRowLocked(BattlegroundsGameState state)
	{
		if (_minimumShopMinionCountAfterRefresh <= 0 || state.Phase != BattlegroundsPhase.Recruit)
		{
			return;
		}
		int num = ReadStateInt(state, "unity.optionsPacketId", 0);
		int num2 = CountCurrentNativeShopMinions(state);
		if (num <= 0 || num == _postRefreshStartingOptionsPacketId || num2 >= _minimumShopMinionCountAfterRefresh)
		{
			ClearPostRefreshCandidateLocked();
			return;
		}
		bool flag = false;
		bool result = default;
		if ((state.Tags.TryGetValue("unity.buyTargetSnapshotAvailable", out string value) && bool.TryParse(value, out result)) & result)
		{
			HashSet<int> hashSet = ReadStateEntityIdList(state, "unity.buyMinionTargetEntityIds").ToHashSet();
			HashSet<int> hashSet2 = (from entity in state.Shop
				where !entity.IsSpell
				select ParseId(entity.EntityId) into entityId
				where entityId > 0
				select entityId).ToHashSet();
			flag = hashSet2.Count > 0 && hashSet.SetEquals(hashSet2);
			if (state.Gold >= ResolveBuyCost(state) && !flag)
			{
				ClearPostRefreshCandidateLocked();
				return;
			}
		}
		if (flag && (num2 >= ResolveStandardShopMinionCount(state.TavernTier) || _postRefreshShopMutationPending))
		{
			Log?.Invoke($"超强AI2.0 已由新 OptionsPacket #{num} 的完整原生购买目标确认刷新行：普通随从 {num2}，替代历史下限 {_minimumShopMinionCountAfterRefresh}。");
			_lastStableShopMinionCount = num2;
			_minimumShopMinionCountAfterRefresh = 0;
			_postRefreshShopMutationPending = false;
			ClearPostRefreshCandidateLocked();
			return;
		}
		if (num2 < ResolveStandardShopMinionCount(state.TavernTier))
		{
			ClearPostRefreshCandidateLocked();
			return;
		}
		string text = string.Join(',', from entity in state.Shop
			orderby ParseId(entity.EntityId)
			select $"{entity.EntityId}:{entity.IsSpell}");
		if (_postRefreshCandidateOptionsPacketId == num && string.Equals(_postRefreshCandidateShopKey, text, StringComparison.Ordinal))
		{
			_postRefreshCandidateObservationCount++;
		}
		else
		{
			_postRefreshCandidateOptionsPacketId = num;
			_postRefreshCandidateShopKey = text;
			_postRefreshCandidateObservationCount = 1;
			Interlocked.Increment(ref _postRefreshConfirmationRevision);
		}
		if (_postRefreshCandidateObservationCount >= 2)
		{
			Log?.Invoke($"超强AI2.0 已由新 OptionsPacket #{num} 连续稳定实体确认刷新行：普通随从 {num2}，替代历史下限 {_minimumShopMinionCountAfterRefresh}。");
			_lastStableShopMinionCount = num2;
			_minimumShopMinionCountAfterRefresh = 0;
			_postRefreshShopMutationPending = false;
			ClearPostRefreshCandidateLocked();
		}
	}

	internal static int ResolveStandardShopMinionCount(int tavernTier)
	{
		switch (Math.Clamp(tavernTier, 1, 6))
		{
		case 1:
			return 3;
		case 2:
		case 3:
			return 4;
		case 4:
		case 5:
			return 5;
		default:
			return 6;
		}
	}

	private void ClearPostRefreshCandidateLocked()
	{
		_postRefreshCandidateOptionsPacketId = 0;
		_postRefreshCandidateShopKey = "";
		_postRefreshCandidateObservationCount = 0;
	}

	private static bool ProjectedZoneMatches(IReadOnlyDictionary<string, object?> projectedState, IReadOnlyList<string> keys, int expectedCount)
	{
		List<int> list = new List<int>(Math.Max(0, expectedCount));
		foreach (string key in keys)
		{
			if (!projectedState.TryGetValue(key, out object value) || value == null)
			{
				continue;
			}
			if (!(value is Array array))
			{
				return false;
			}
			foreach (object item in array)
			{
				if (!(item is IReadOnlyDictionary<string, object> entity))
				{
					return false;
				}
				int num = ReadInt(entity, "ZONE_POSITION");
				if (num <= 0)
				{
					return false;
				}
				list.Add(num);
			}
		}
		if (list.Count != expectedCount)
		{
			return false;
		}
		list.Sort();
		for (int i = 0; i < list.Count; i++)
		{
			if (list[i] != i + 1)
			{
				return false;
			}
		}
		return true;
	}

	private void RememberStableRecruitShopRow(BattlegroundsGameState state)
	{
		if (state.Phase != BattlegroundsPhase.Recruit || state.Shop.Count <= 0)
		{
			return;
		}
		lock (_sync)
		{
			EnsureRecruitShopTrackingLocked(state.Turn);
			if (IsPostRefreshShopRowComplete(_lastStableShopMinionCount = CountCurrentNativeShopMinions(state), _minimumShopMinionCountAfterRefresh))
			{
				_minimumShopMinionCountAfterRefresh = 0;
				_postRefreshShopMutationPending = false;
			}
		}
	}

	private void EnsureRecruitShopTrackingLocked(int turn)
	{
		if (_stableRecruitShopTurn != turn)
		{
			_stableRecruitShopTurn = turn;
			_lastStableShopMinionCount = 0;
			_minimumShopMinionCountAfterRefresh = 0;
			_postRefreshStartingOptionsPacketId = 0;
			_postRefreshShopMutationPending = false;
			ClearPostRefreshCandidateLocked();
		}
	}

	private bool TryReleaseExecutedActionSynchronization(BattlegroundsGameState state, out string waitReason)
	{
		waitReason = "";
		lock (_sync)
		{
			if (string.IsNullOrWhiteSpace(_lastExecutedActionName))
			{
				return true;
			}
			if (state.Phase != BattlegroundsPhase.Recruit || state.Turn != _lastExecutedGameTurn)
			{
				_nativeShopBeforeRecovery = null;
				ClearExecutedActionSynchronizationLocked();
				return true;
			}
			if (_lastExecutedActionName == "end_turn")
			{
				waitReason = "等待上一动作 end_turn 进入战斗或下一回合";
				return false;
			}
			int num = ReadStateInt(state, "unity.optionsPacketId", 0);
			string[] oldShop = _nativeShopBeforeRecovery;
			if (oldShop != null)
			{
				if (num <= _lastExecutedOptionsPacketId || !state.Shop.Any((BattlegroundsEntity card) => !Enumerable.Contains(oldShop, card.EntityId)))
				{
					waitReason = "等待兜底刷新后的新选项包和新商店实体";
					return false;
				}
				_nativeShopBeforeRecovery = null;
			}
			if (_lastExecutedOptionsPacketId > 0 && num == _lastExecutedOptionsPacketId)
			{
				waitReason = $"等待上一动作 {_lastExecutedActionName} 后的新 OptionsPacket （当前={num}，上一包={_lastExecutedOptionsPacketId}）";
				return false;
			}
			BattlegroundsEntity battlegroundsEntity = ((_lastExecutedSourceEntityId > 0) ? state.Hand.FirstOrDefault((BattlegroundsEntity entity) => ParseId(entity.EntityId) == _lastExecutedSourceEntityId) : null);
			Ai3BattlegroundsStateSource? native = _native;
			bool flag = native != null && native.IncludesDuos && (object)battlegroundsEntity != null;
			if (flag)
			{
				bool flag2;
				switch (_lastExecutedActionName)
				{
				case "play":
				case "special":
				case "duos_pass":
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
				waitReason = $"等待上一动作 {_lastExecutedActionName} 的实体 {_lastExecutedSourceEntityId} 离开原生手牌区";
				return false;
			}
			string lastExecutedActionName = _lastExecutedActionName;
			flag = ((lastExecutedActionName == "buy" || lastExecutedActionName == "buy_special") ? true : false);
			if (flag && (object)battlegroundsEntity != null)
			{
				_lastExecutedBuySourceReachedHand = true;
			}
			lastExecutedActionName = _lastExecutedActionName;
			flag = ((lastExecutedActionName == "buy" || lastExecutedActionName == "buy_special") ? true : false);
			BattlegroundsEntity[] array = (flag ? (from entity in state.Hand.Where((BattlegroundsEntity entity) =>
				{
					int num2 = ParseId(entity.EntityId);
					return num2 > 0 && !_lastExecutedPreBuyHandEntityIds.Contains(num2) && num2 != _lastExecutedSourceEntityId;
				})
				group entity by ParseId(entity.EntityId) into @group
				select @group.First()).ToArray() : Array.Empty<BattlegroundsEntity>());
			lastExecutedActionName = _lastExecutedActionName;
			flag = ((lastExecutedActionName == "buy" || lastExecutedActionName == "buy_special") ? true : false);
			if (flag && _lastExecutedSourceEntityId > 0 && (object)battlegroundsEntity == null && !_lastExecutedBuySourceReachedHand && array.Length == 0)
			{
				waitReason = $"等待上一动作 {_lastExecutedActionName} 的购买实体 {_lastExecutedSourceEntityId} 进入手牌区";
				return false;
			}
			lastExecutedActionName = _lastExecutedActionName;
			flag = ((lastExecutedActionName == "buy" || lastExecutedActionName == "buy_special") ? true : false);
			if (flag && (object)battlegroundsEntity == null && !_lastExecutedBuySourceReachedHand && array.Length != 0)
			{
				if (HasNativeOptionSnapshot(state) && (_lastExecutedActionName == "buy_special" || (_lastExecutedActionName == "buy" && state.Board.Count < 7)) && !array.Any(IsCurrentNativeOption))
				{
					waitReason = $"等待上一动作 {_lastExecutedActionName} 的三连/变形替代手牌实体 [{string.Join(',', array.Select((BattlegroundsEntity entity) => entity.EntityId))}] 进入新原生操作包";
					return false;
				}
				Log?.Invoke($"超强AI2.0 已识别购买实体 {_lastExecutedSourceEntityId} 在同一结算包内被三连/变形替换为 [{string.Join(',', array.Select((BattlegroundsEntity entity) => entity.EntityId))}]，继续发送结算后的新局面。");
			}
			lastExecutedActionName = _lastExecutedActionName;
			flag = ((lastExecutedActionName == "buy" || lastExecutedActionName == "buy_special") ? true : false);
			if (flag && (object)battlegroundsEntity == null && _lastExecutedBuySourceReachedHand)
			{
				Log?.Invoke($"超强AI2.0 已识别购买实体 {_lastExecutedSourceEntityId} 入手后被三连/变形替换，" + "继续发送结算后的新局面。");
			}
			if ((object)battlegroundsEntity != null && HasNativeOptionSnapshot(state) && _lastExecutedActionName == "buy" && state.Board.Count < 7 && !IsCurrentNativeOption(battlegroundsEntity))
			{
				waitReason = $"等待上一动作 {_lastExecutedActionName} 的手牌实体 {_lastExecutedSourceEntityId} 进入新原生操作包";
				return false;
			}
			ClearExecutedActionSynchronizationLocked();
			return true;
		}
	}

	private void ClearExecutedActionSynchronizationLocked()
	{
		_lastExecutedOptionsPacketId = 0;
		_lastExecutedGameTurn = 0;
		_lastExecutedSourceEntityId = 0;
		_lastExecutedActionIndex = -1;
		_lastExecutedBuySourceReachedHand = false;
		_lastExecutedPreBuyHandEntityIds = new HashSet<int>();
		_lastExecutedActionName = "";
		_lastTransitionWaitKey = "";
	}

	private NeteaseBoxBattlegroundsReadResult ReadDeferredScene(int expectedTurn, string fingerprint)
	{
		lock (_sync)
		{
			if (_lastRequestFingerprint == fingerprint)
			{
				_deferredRequestFingerprint = fingerprint;
			}
			return ReadLastCompletedOrEmpty(expectedTurn);
		}
	}

	private NeteaseBoxBattlegroundsReadResult ReadLastCompletedOrEmpty(int expectedTurn)
	{
		lock (_sync)
		{
			return ((object)_lastCompletedRead != null && _lastCompletedExpectedTurn == expectedTurn) ? _lastCompletedRead : new NeteaseBoxBattlegroundsReadResult(Array.Empty<NeteaseBoxRecommendationObservation>(), Array.Empty<NeteaseBoxBattlegroundsRearrangeObservation>(), Volatile.Read(in _revision));
		}
	}

	private void LogTransitionWaitOnce(string waitReason)
	{
		if (string.IsNullOrWhiteSpace(waitReason))
		{
			return;
		}
		lock (_sync)
		{
			if (string.Equals(_lastTransitionWaitKey, waitReason, StringComparison.Ordinal))
			{
				return;
			}
			_lastTransitionWaitKey = waitReason;
		}
		Log?.Invoke("超强AI2.0 " + waitReason + "；旧操作推荐已退役，尚未发送半成品局面。");
	}

	private static bool RequiresNewOptionsPacket(string actionName)
	{
		switch (actionName)
		{
		case "buddy_meter":
		case "buy_special":
		case "play":
		case "sell":
		case "special":
		case "refresh":
		case "upgrade":
		case "activate":
		case "unfreeze":
		case "buy":
		case "freeze":
		case "hero_skill":
		case "hero_skill_1":
		case "dark_gift":
			return true;
		default:
			return false;
		}
	}

	private static bool CanChangePostRefreshShopCount(string actionName)
	{
		switch (actionName)
		{
		case "buddy_meter":
		case "buy_special":
		case "play":
		case "sell":
		case "buy":
		case "special":
		case "activate":
		case "hero_skill":
		case "hero_skill_1":
		case "dark_gift":
			return true;
		default:
			return false;
		}
	}

	private static void AddControlOption(IDictionary<string, object?> options, BattlegroundsGameState state, string optionName, string controlName)
	{
		int num = ReadStateInt(state, "unity." + controlName + "EntityId", 0);
		if (num > 0 && IsNativeControlOptionAvailable(state, controlName))
		{
			options[optionName] = new Dictionary<string, object>
			{
				["ENTITY_ID"] = num,
				["CARD_ID"] = state.Tags.GetValueOrDefault("unity." + controlName + "CardId", ""),
				["targets"] = Array.Empty<int>()
			};
		}
	}

	private static bool HasNativeOptionSnapshot(BattlegroundsGameState state)
	{
		return ReadStateBool(state, "unity.nativeOptionSnapshotAvailable");
	}

	private static bool IsNativeControlOptionAvailable(BattlegroundsGameState state, string controlName)
	{
		if (HasNativeOptionSnapshot(state))
		{
			return ReadStateBool(state, "unity." + controlName + "OptionAvailable");
		}
		return true;
	}

	private static bool ReadStateBool(BattlegroundsGameState state, string key)
	{
		string value;
		bool result = default;
		return (state.Tags.TryGetValue(key, out value) && bool.TryParse(value, out result)) & result;
	}

	private static int[] ReadStateEntityIdList(BattlegroundsGameState state, string key)
	{
		if (!state.Tags.TryGetValue(key, out string value))
		{
			return Array.Empty<int>();
		}
		return (from item in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			select int.TryParse(item, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : 0 into id
			where id > 0
			select id).Distinct().ToArray();
	}

	private static Dictionary<string, object?> BuildShopBuyOption(BattlegroundsGameState state, string controlPrefix, IEnumerable<BattlegroundsEntity> targets)
	{
		BattlegroundsEntity battlegroundsEntity = targets.First();
		return new Dictionary<string, object>
		{
			["ENTITY_ID"] = ReadEntityTagInt(battlegroundsEntity, "unity." + controlPrefix + "EntityId"),
			["CARD_ID"] = battlegroundsEntity.Tags.GetValueOrDefault("unity." + controlPrefix + "CardId", ""),
			["targets"] = (from entity in targets
				select ParseId(entity.EntityId) into id
				where id > 0
				select id).ToArray()
		};
	}

	private static Dictionary<string, object?> BuildChoices(BattlegroundsGameState state, NeteaseBattlegroundsPowerSnapshot snapshot, IReadOnlyList<Dictionary<string, object>> entities)
	{
		Dictionary<string, object> entity = FindById(entities, snapshot.ChoiceSourceEntityId);
		return new Dictionary<string, object>
		{
			["type"] = (string.IsNullOrWhiteSpace(snapshot.ChoiceType) ? "GENERAL" : snapshot.ChoiceType),
			["source"] = new Dictionary<string, object>
			{
				["ENTITY_ID"] = snapshot.ChoiceSourceEntityId,
				["CARD_ID"] = ReadString(entity, "CARD_ID")
			},
			["entities"] = state.DiscoverOptions.Select((BattlegroundsEntity battlegroundsEntity, int index) =>
			{
				Dictionary<string, object> dictionary = FindById(entities, ParseId(battlegroundsEntity.EntityId));
				Dictionary<string, object> dictionary2 = ProjectChoiceStateEntity(MergeStateEntity(battlegroundsEntity, dictionary), "choice_popup", entities);
				int num = ReadEntityTagInt(battlegroundsEntity, "unity.zonePos");
				int num2 = ReadInt(dictionary, "ZONE_POSITION");
				dictionary2["ZONE_POSITION"] = ((num > 0) ? num : ((num2 > 0) ? num2 : (index + 1)));
				if (dictionary == null || !dictionary.ContainsKey("COST"))
				{
					dictionary2.Remove("COST");
				}
				return dictionary2;
			}).ToArray()
		};
	}

	private static Dictionary<string, object> BuildOptionTarget(BattlegroundsEntity entity, bool includeCardId, bool includeStats)
	{
		Dictionary<string, object> dictionary = new Dictionary<string, object> { ["ENTITY_ID"] = ParseId(entity.EntityId) };
		if (includeCardId)
		{
			dictionary["CARD_ID"] = entity.CardId;
		}
		if (includeStats)
		{
			dictionary["ATK"] = entity.Attack;
			dictionary["HEALTH"] = entity.Health;
		}
		int[] array = ReadEntityIdList(entity, "unity.validTargetEntityIds");
		if (array.Length != 0)
		{
			dictionary["power_targets"] = array;
		}
		return dictionary;
	}

	private static bool IsCurrentNativeOption(BattlegroundsEntity entity)
	{
		string value;
		bool result = default;
		return (entity.Tags.TryGetValue("unity.currentNativeOption", out value) && bool.TryParse(value, out result)) & result;
	}

	private static int[] ReadEntityIdList(BattlegroundsEntity entity, string key)
	{
		if (!entity.Tags.TryGetValue(key, out string value))
		{
			return Array.Empty<int>();
		}
		return (from id in (from item in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
				select int.TryParse(item, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : 0 into id
				where id > 0
				select id).Distinct()
			orderby id
			select id).ToArray();
	}

	private static Dictionary<string, object>[] ProjectMinionStateEntities(IEnumerable<Dictionary<string, object>> stateEntities, string zoneName, IReadOnlyList<Dictionary<string, object>> allEntities)
	{
		return stateEntities.Select((Dictionary<string, object> entity) => ProjectMinionStateEntity(entity, zoneName, allEntities)).ToArray();
	}

	private static Dictionary<string, object> ProjectMinionStateEntity(Dictionary<string, object> entity, string zoneName, IReadOnlyList<Dictionary<string, object>> allEntities)
	{
		Dictionary<string, object> dictionary = new Dictionary<string, object>(StringComparer.Ordinal)
		{
			["ENTITY_ID"] = ReadInt(entity, "ENTITY_ID"),
			["CARD_ID"] = ReadString(entity, "CARD_ID"),
			["ZONE_POSITION"] = ReadInt(entity, "ZONE_POSITION"),
			["ATK"] = ReadInt(entity, "ATK"),
			["HEALTH"] = ReadInt(entity, "HEALTH"),
			["ZONE_NAME"] = zoneName,
			["TECH_LEVEL"] = Math.Max(1, ReadInt(entity, "TECH_LEVEL"))
		};
		AddNonEmptyString(dictionary, "ENTITY_NAME", ReadString(entity, "ENTITY_NAME"));
		CopyNonZeroTags(dictionary, entity, BoxMinionOptionalTags);
		CopyPowerTargets(dictionary, entity);
		CopyAttachmentCardIds(dictionary, entity, allEntities);
		return dictionary;
	}

	private static Dictionary<string, object>[] ProjectSpecialStateEntities(IEnumerable<Dictionary<string, object>> stateEntities, string zoneName, bool includeShopCost, IReadOnlyList<Dictionary<string, object>> allEntities)
	{
		return stateEntities.Select((Dictionary<string, object> entity) => ProjectSpecialStateEntity(entity, zoneName, includeShopCost, allEntities)).ToArray();
	}

	private static Dictionary<string, object> ProjectSpecialStateEntity(Dictionary<string, object> entity, string zoneName, bool includeShopCost, IReadOnlyList<Dictionary<string, object>> allEntities)
	{
		Dictionary<string, object> dictionary = new Dictionary<string, object>(StringComparer.Ordinal)
		{
			["ENTITY_ID"] = ReadInt(entity, "ENTITY_ID"),
			["CARD_ID"] = ReadString(entity, "CARD_ID"),
			["ZONE_POSITION"] = ReadInt(entity, "ZONE_POSITION")
		};
		if (includeShopCost)
		{
			dictionary["COST"] = ReadInt(entity, "COST");
		}
		else
		{
			dictionary["ATK"] = ReadInt(entity, "ATK");
			dictionary["HEALTH"] = ReadInt(entity, "HEALTH");
			dictionary["ZONE_NAME"] = zoneName;
			AddNonEmptyString(dictionary, "ENTITY_NAME", ReadString(entity, "ENTITY_NAME"));
			CopyPowerTargets(dictionary, entity);
			CopyAttachmentCardIds(dictionary, entity, allEntities);
			if (ReadInt(entity, "TECH_LEVEL") > 0 && !ReadString(entity, "CARD_ID").Equals("BG20_GEM", StringComparison.OrdinalIgnoreCase))
			{
				dictionary["TECH_LEVEL"] = ReadInt(entity, "TECH_LEVEL");
			}
		}
		CopyNonZeroTags(dictionary, entity, BoxSpecialOptionalTags);
		return dictionary;
	}

	private static Dictionary<string, object> ProjectChoiceStateEntity(Dictionary<string, object> entity, string zoneName, IReadOnlyList<Dictionary<string, object>> allEntities)
	{
		Dictionary<string, object> dictionary = (IsBoxSpecialCard(entity) ? ProjectSpecialStateEntity(entity, zoneName, includeShopCost: false, allEntities) : ProjectMinionStateEntity(entity, zoneName, allEntities));
		dictionary["COST"] = ReadInt(entity, "COST");
		return dictionary;
	}

	private static bool IsBoxSpecialCard(Dictionary<string, object> entity)
	{
		if (!ReadBool(entity, "IS_SPELL") && !ReadString(entity, "CARDTYPE").Equals("SPELL", StringComparison.OrdinalIgnoreCase) && ReadInt(entity, "CARDTYPE") != 5)
		{
			if (!string.IsNullOrWhiteSpace(ReadString(entity, "CARD_ID")) && ReadInt(entity, "COST") > 0 && ReadInt(entity, "ATK") == 0 && ReadInt(entity, "HEALTH") == 0)
			{
				return ReadInt(entity, "TAG_SCRIPT_DATA_NUM_2") > 0;
			}
			return false;
		}
		return true;
	}

	private static void AddWhenNotEmpty(IDictionary<string, object?> target, string property, Dictionary<string, object>[] values)
	{
		if (values.Length != 0)
		{
			target[property] = values;
		}
	}

	private static void AddNonEmptyString(IDictionary<string, object> target, string property, string value)
	{
		if (!string.IsNullOrWhiteSpace(value))
		{
			target[property] = value;
		}
	}

	private static void CopyNonZeroTags(IDictionary<string, object> target, IReadOnlyDictionary<string, object> source, IEnumerable<string> tags)
	{
		foreach (string tag in tags)
		{
			if (source.TryGetValue(tag, out object value) && (!(value is int) || (int)value != 0) && (!(value is long num) || num != 0L) && (!(value is string text) || (!string.IsNullOrWhiteSpace(text) && !(text == "0"))))
			{
				target[tag] = value;
			}
		}
	}

	private static void CopyPowerTargets(IDictionary<string, object> target, IReadOnlyDictionary<string, object> entity)
	{
		if (entity.TryGetValue("power_targets", out object value))
		{
			int[] array = ReadObjectEntityIds(value);
			if (array.Length != 0)
			{
				target["power_targets"] = array;
			}
		}
	}

	private static void CopyAttachmentCardIds(IDictionary<string, object> target, IReadOnlyDictionary<string, object> entity, IReadOnlyList<Dictionary<string, object>> allEntities)
	{
		if (entity.TryGetValue("_ATTACHMENTS", out object value))
		{
			string[] array = (from id in ReadObjectEntityIds(value)
				select ReadString(FindById(allEntities, id), "CARD_ID") into cardId
				where !string.IsNullOrWhiteSpace(cardId)
				where !cardId.Equals("TB_BaconShopBadsongE", StringComparison.Ordinal)
				select cardId).ToArray();
			if (array.Length != 0)
			{
				target["ENCHANTMENTS"] = array;
			}
		}
	}

	private static int[] ReadObjectEntityIds(object value)
	{
		if (value is JsonElement { ValueKind: JsonValueKind.Array } jsonElement)
		{
			return (from id in jsonElement.EnumerateArray().Select(ReadRawEntityId)
				where id > 0
				select id).ToArray();
		}
		if (value is IEnumerable<object> source)
		{
			return (from item in source
				select Convert.ToInt32(item, CultureInfo.InvariantCulture) into id
				where id > 0
				select id).ToArray();
		}
		if (value is Array source2)
		{
			return (from object item in source2
				select Convert.ToInt32(item, CultureInfo.InvariantCulture) into id
				where id > 0
				select id).ToArray();
		}
		return Array.Empty<int>();
	}

	private static Dictionary<string, object>[] ProjectPlayerEnchantments(IReadOnlyList<Dictionary<string, object>> entities, Dictionary<string, object>? player)
	{
		int playerEntityId = ReadInt(player, "ENTITY_ID");
		return (from entity in SelectEntities(entities, (Dictionary<string, object> entity) => playerEntityId > 0 && ReadString(entity, "CARDTYPE") == "ENCHANTMENT" && ReadString(entity, "ZONE") == "PLAY" && ReadInt(entity, "ATTACHED") == playerEntityId && IsPredictorPlayerEnchantment(entity))
			orderby ReadInt(entity, "ENTITY_ID")
			select entity).Select((Dictionary<string, object> entity) =>
		{
			Dictionary<string, object> dictionary = new Dictionary<string, object>(StringComparer.Ordinal);
			bool flag = ReadString(entity, "CARD_ID").Equals("BG35_150pe", StringComparison.Ordinal);
			string[] array = new string[4] { "BACON_FREE_REFRESH_COUNT", "TAG_SCRIPT_DATA_NUM_1", "TAG_SCRIPT_DATA_NUM_2", "TAG_SCRIPT_DATA_NUM_3" };
			foreach (string text in array)
			{
				if (entity.TryGetValue(text, out var value))
				{
					dictionary[text] = value;
				}
				else if (flag && text.StartsWith("TAG_SCRIPT_DATA_NUM_", StringComparison.Ordinal))
				{
					dictionary[text] = 0;
				}
			}
			return new Dictionary<string, object>(StringComparer.Ordinal)
			{
				["ENTITY_ID"] = ReadInt(entity, "ENTITY_ID"),
				["CARD_ID"] = ReadString(entity, "CARD_ID"),
				["TAG"] = dictionary
			};
		}).ToArray();
	}

	private static bool IsPredictorPlayerEnchantment(IReadOnlyDictionary<string, object> entity)
	{
		string text = ReadString(entity, "CARD_ID");
		if (!text.Equals("Bacon_Free_Refresh_Player_Ench", StringComparison.Ordinal))
		{
			return text.Equals("BG35_150pe", StringComparison.Ordinal);
		}
		return true;
	}

	private static Dictionary<string, object>[] ProjectTrinkets(IReadOnlyList<Dictionary<string, object>> entities, int localController)
	{
		return (from entity in SelectEntities(entities, (Dictionary<string, object> entity) => ReadInt(entity, "CONTROLLER") == localController && ReadString(entity, "ZONE").Equals("PLAY", StringComparison.OrdinalIgnoreCase) && ReadString(entity, "CARDTYPE").Equals("BATTLEGROUND_TRINKET", StringComparison.OrdinalIgnoreCase) && ReadString(entity, "CARD_ID").Contains("MagicItem", StringComparison.OrdinalIgnoreCase))
			orderby ReadInt(entity, "ENTITY_ID")
			select entity).Select((Dictionary<string, object> entity) =>
		{
			Dictionary<string, object> dictionary = new Dictionary<string, object>(StringComparer.Ordinal) { ["ENTITY_ID"] = ReadInt(entity, "ENTITY_ID") };
			string[] array = new string[4] { "TRIGGER_VISUAL", "TAG_SCRIPT_DATA_NUM_1", "TAG_SCRIPT_DATA_NUM_2", "TAG_SCRIPT_DATA_NUM_3" };
			foreach (string key in array)
			{
				if (entity.TryGetValue(key, out var value))
				{
					dictionary[key] = value;
				}
			}
			dictionary["CARD_ID"] = ReadString(entity, "CARD_ID");
			return dictionary;
		}).ToArray();
	}

	private static object? NullWhenEmpty<T>(T[] values)
	{
		if (values.Length != 0)
		{
			return values;
		}
		return null;
	}

	private static Dictionary<string, object?> BuildPlayerStates(IReadOnlyList<Dictionary<string, object>> entities)
	{
		Dictionary<int, Dictionary<string, object>> dictionary = (from entity in SelectEntities(entities, (Dictionary<string, object> entity) => ReadString(entity, "CARDTYPE") == "PLAYER")
			where ReadInt(entity, "PLAYER_ID") > 0
			group entity by ReadInt(entity, "PLAYER_ID")).ToDictionary((IGrouping<int, Dictionary<string, object>> group) => group.Key, (IGrouping<int, Dictionary<string, object>> group) => group.First());
		Dictionary<string, object>[] array = (from entity in SelectEntities(entities, (Dictionary<string, object> entity) =>
			{
				if (ReadString(entity, "CARDTYPE") == "HERO")
				{
					int num3 = ReadInt(entity, "PLAYER_ID");
					if (num3 >= 1)
					{
						return num3 <= 8;
					}
					return false;
				}
				return false;
			})
			group entity by ReadInt(entity, "PLAYER_ID") into @group
			select (from entity in @group
				orderby ReadString(entity, "ZONE") == "PLAY" descending, ReadInt(entity, "PLAYER_LEADERBOARD_PLACE") descending
				select entity).First() into entity
			orderby ReadInt(entity, "PLAYER_LEADERBOARD_PLACE"), ReadInt(entity, "PLAYER_ID")
			select entity).ToArray();
		Dictionary<string, object> dictionary2 = new Dictionary<string, object>(StringComparer.Ordinal);
		Dictionary<string, object>[] array2 = array;
		foreach (Dictionary<string, object> dictionary3 in array2)
		{
			int num2 = ReadInt(dictionary3, "PLAYER_ID");
			dictionary.TryGetValue(num2, out var value);
			Dictionary<string, object> dictionary4 = FindById(entities, ReadInt(dictionary3, "HERO_POWER_ENTITY"));
			if (dictionary4 == null)
			{
				int heroController = ReadInt(dictionary3, "CONTROLLER");
				dictionary4 = FindEntity(entities, (Dictionary<string, object> entity) => heroController > 0 && ReadInt(entity, "CONTROLLER") == heroController && ReadString(entity, "CARDTYPE") == "HERO_POWER" && ReadString(entity, "ZONE") == "PLAY");
			}
			dictionary2[num2.ToString(CultureInfo.InvariantCulture)] = new Dictionary<string, object>
			{
				["PLAYER_ID"] = num2,
				["PLAYER_TRIPLES"] = ReadObservedPlayerTag(dictionary3, value, "PLAYER_TRIPLES"),
				["WIN_STREAK"] = ReadObservedPlayerTag(dictionary3, value, "WIN_STREAK"),
				["PLAYER_TECH_LEVEL"] = ReadObservedPlayerTag(dictionary3, value, "PLAYER_TECH_LEVEL"),
				["IS_OUT"] = IsBattlegroundsPlayerOut(dictionary3, value),
				["PLAYER_LEADERBOARD_PLACE"] = ReadInt(dictionary3, "PLAYER_LEADERBOARD_PLACE"),
				["HERO"] = ReadString(dictionary3, "CARD_ID"),
				["HERO_POWER"] = ReadString(dictionary4, "CARD_ID"),
				["RACE_COUNTS"] = new Dictionary<string, int>(),
				["HISTORY_DAMAGE"] = Array.Empty<int>(),
				["BACON_PLAYER_NUM_HERO_BUDDIES_GAINED"] = ReadInt(value, "BACON_PLAYER_NUM_HERO_BUDDIES_GAINED")
			};
		}
		return dictionary2;
	}

	internal static Dictionary<string, object?> PreferMoreCompletePlayerStates(Dictionary<string, object?>? current, Dictionary<string, object?> candidate)
	{
		if (current != null && candidate.Count <= current.Count)
		{
			return current;
		}
		return candidate;
	}

	internal static void MergePlayerStateInitHistory(Dictionary<string, object?> frozen, IReadOnlyDictionary<string, object?> current)
	{
		string[] array = new string[4] { "HISTORY_DAMAGE", "RACE_COUNTS", "RECENT_LINEUP", "OPPONENT_TURN" };
		foreach (var (key, obj2) in current)
		{
			if (!(obj2 is Dictionary<string, object> dictionary))
			{
				continue;
			}
			if (!(frozen.GetValueOrDefault(key) is Dictionary<string, object> dictionary2))
			{
				frozen[key] = obj2;
				continue;
			}
			string[] array2 = array;
			foreach (string key2 in array2)
			{
				dictionary.TryGetValue(key2, out var value);
				dictionary2.TryGetValue(key2, out var value2);
				if (!IsEmptyPlayerStateValue(value) && IsEmptyPlayerStateValue(value2))
				{
					dictionary2[key2] = value;
				}
			}
		}
	}

	private static bool IsEmptyPlayerStateValue(object? value)
	{
		if (value != null)
		{
			if (!(value is string value2))
			{
				if (!(value is Array array))
				{
					if (!(value is IDictionary dictionary))
					{
						if (!(value is ICollection collection))
						{
							if (!(value is int num))
							{
								if (value is long num2)
								{
									return num2 <= 0;
								}
								return false;
							}
							return num <= 0;
						}
						return collection.Count == 0;
					}
					return dictionary.Count == 0;
				}
				return array.Length == 0;
			}
			return string.IsNullOrWhiteSpace(value2);
		}
		return true;
	}

	private static Dictionary<string, object?> BuildRealtimePlayerStates(IReadOnlyList<Dictionary<string, object>> entities, bool followNativePowerReplacement = false)
	{
		Dictionary<string, object>[] entities2 = (followNativePowerReplacement ? entities.Where((Dictionary<string, object> e) => ReadString(e, "CARDTYPE") == "HERO_POWER" && ReadString(e, "ZONE") == "PLAY").ToArray() : Array.Empty<Dictionary<string, object>>());
		Dictionary<int, Dictionary<string, object>> dictionary = (from entity in SelectEntities(entities, (Dictionary<string, object> entity) => ReadString(entity, "CARDTYPE") == "PLAYER")
			where ReadInt(entity, "PLAYER_ID") > 0
			group entity by ReadInt(entity, "PLAYER_ID")).ToDictionary((IGrouping<int, Dictionary<string, object>> group) => group.Key, (IGrouping<int, Dictionary<string, object>> group) => group.First());
		Dictionary<string, object>[] array = (from entity in SelectEntities(entities, (Dictionary<string, object> entity) =>
			{
				if (ReadString(entity, "CARDTYPE") == "HERO")
				{
					int num3 = ReadInt(entity, "PLAYER_ID");
					if (num3 >= 1)
					{
						return num3 <= 8;
					}
					return false;
				}
				return false;
			})
			group entity by ReadInt(entity, "PLAYER_ID") into @group
			select (from entity in @group
				orderby ReadString(entity, "ZONE") == "PLAY" descending, ReadInt(entity, "PLAYER_LEADERBOARD_PLACE") descending
				select entity).First() into entity
			orderby ReadInt(entity, "PLAYER_LEADERBOARD_PLACE"), ReadInt(entity, "PLAYER_ID")
			select entity).ToArray();
		Dictionary<string, object> dictionary2 = new Dictionary<string, object>(StringComparer.Ordinal);
		Dictionary<string, object>[] array2 = array;
		foreach (Dictionary<string, object> dictionary3 in array2)
		{
			int num2 = ReadInt(dictionary3, "PLAYER_ID");
			dictionary.TryGetValue(num2, out var value);
			Dictionary<string, object> dictionary4 = FindById(entities, ReadInt(dictionary3, "HERO_POWER_ENTITY"));
			if (dictionary4 == null)
			{
				int controller = ReadInt(dictionary3, "CONTROLLER");
				dictionary4 = FindEntity(entities, (Dictionary<string, object> entity) => controller > 0 && ReadInt(entity, "CONTROLLER") == controller && ReadString(entity, "CARDTYPE") == "HERO_POWER" && ReadString(entity, "ZONE") == "PLAY");
			}
			if (followNativePowerReplacement)
			{
				dictionary4 = ResolveNativeCurrentHeroPower(entities2, dictionary4);
			}
			dictionary2[num2.ToString(CultureInfo.InvariantCulture)] = new Dictionary<string, object>
			{
				["PLAYER_ID"] = num2,
				["PLAYER_TRIPLES"] = ReadObservedPlayerTag(dictionary3, value, "PLAYER_TRIPLES"),
				["PLAYER_TECH_LEVEL"] = ReadObservedPlayerTag(dictionary3, value, "PLAYER_TECH_LEVEL"),
				["HERO_POWER"] = ReadString(dictionary4, "CARD_ID")
			};
		}
		return dictionary2;
	}

	private static int ReadObservedPlayerTag(IReadOnlyDictionary<string, object> hero, IReadOnlyDictionary<string, object>? player, string tag)
	{
		if (!hero.ContainsKey(tag))
		{
			return ReadInt(player, tag);
		}
		return ReadInt(hero, tag);
	}

	private static bool IsBattlegroundsPlayerOut(IReadOnlyDictionary<string, object> hero, IReadOnlyDictionary<string, object>? player)
	{
		if (IsOutPlayState(player) || IsOutPlayState(hero))
		{
			return true;
		}
		if (hero.ContainsKey("HEALTH"))
		{
			return ReadInt(hero, "HEALTH") - Math.Max(0, ReadInt(hero, "DAMAGE")) <= 0;
		}
		return false;
	}

	private static bool IsOutPlayState(IReadOnlyDictionary<string, object>? entity)
	{
		if (entity == null || !entity.TryGetValue("PLAYSTATE", out object value))
		{
			return false;
		}
		if (value is int num)
		{
			return num == 8;
		}
		return Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim().ToUpperInvariant() == "CONCEDED";
	}

	private void CaptureObservedOpponentState(IReadOnlyList<Dictionary<string, object>> entities, int localController, int opponentPlayerId, int opponentTurn)
	{
		if (opponentPlayerId <= 0)
		{
			return;
		}
		Dictionary<string, object>[] array = entities.Select(NormalizePowerEntity).ToArray();
		if (ReadInt(FindEntity(array, (Dictionary<string, object> entity) => ReadInt(entity, "CONTROLLER") == localController && ReadString(entity, "CARDTYPE").Equals("PLAYER", StringComparison.OrdinalIgnoreCase)), "BACON_CURRENT_COMBAT_PLAYER_ID") <= 0)
		{
			return;
		}
		IGrouping<int, Dictionary<string, object>> grouping = (from entity in SelectEntities(array, (Dictionary<string, object> entity) =>
			{
				if (ReadInt(entity, "CONTROLLER") != localController && ReadString(entity, "CARDTYPE").Equals("MINION", StringComparison.OrdinalIgnoreCase) && ReadString(entity, "ZONE").Equals("PLAY", StringComparison.OrdinalIgnoreCase))
				{
					int num = ReadInt(entity, "ZONE_POSITION");
					if (num >= 1)
					{
						return num <= 7;
					}
					return false;
				}
				return false;
			})
			group entity by ReadInt(entity, "CONTROLLER") into @group
			orderby @group.Count() descending, @group.Max((Dictionary<string, object> entity) => ReadInt(entity, "ENTITY_ID")) descending
			select @group).FirstOrDefault();
		if (grouping != null)
		{
			CaptureObservedOpponentLineup(grouping.ToArray(), array, opponentPlayerId, opponentTurn);
		}
	}

	private void CaptureFrozenOpponentState(IReadOnlyList<Dictionary<string, object>> frozenLineup, IReadOnlyList<Dictionary<string, object>>? frozenEntities, int opponentPlayerId, int opponentTurn)
	{
		if (opponentPlayerId > 0 && (_native != null || frozenLineup.Count != 0))
		{
			Dictionary<string, object>[] lineupEntities = frozenLineup.Select(NormalizePowerEntity).ToArray();
			Dictionary<string, object>[] allEntities = ((frozenEntities != null && frozenEntities.Count > 0) ? frozenEntities : frozenLineup).Select(NormalizePowerEntity).ToArray();
			CaptureObservedOpponentLineup(lineupEntities, allEntities, opponentPlayerId, opponentTurn);
		}
	}

	private void CaptureObservedOpponentLineup(IReadOnlyList<Dictionary<string, object>> lineupEntities, IReadOnlyList<Dictionary<string, object>> allEntities, int opponentPlayerId, int opponentTurn)
	{
		if (opponentPlayerId <= 0 || (_native == null && lineupEntities.Count == 0))
		{
			return;
		}
		Dictionary<string, object>[] array = (from entity in lineupEntities
			group entity by ReadInt(entity, "ZONE_POSITION") into @group
			select @group.First()).Select((Dictionary<string, object> entity) =>
		{
			Dictionary<string, object> dictionary = ProjectMinionStateEntity(entity, "opponent_play", allEntities);
			if (_native != null)
			{
				CopyNonZeroTags(dictionary, entity, NativeBoxCardTags);
			}
			dictionary.Remove("ENTITY_NAME");
			dictionary.Remove("power_targets");
			return dictionary;
		}).ToArray();
		if (_native == null && array.Length == 0)
		{
			return;
		}
		if (_observedOpponentStates.TryGetValue(opponentPlayerId, out Dictionary<string, object> value) && Convert.ToInt32(value.GetValueOrDefault("OPPONENT_TURN", 0), CultureInfo.InvariantCulture) == opponentTurn && value.GetValueOrDefault("RECENT_LINEUP") is Dictionary<string, object>[] array2)
		{
			if (array2.Length >= array.Length)
			{
				return;
			}
			HashSet<int> existingEntityIds = (from entity in array2
				select ReadInt(entity, "ENTITY_ID") into entityId
				where entityId > 0
				select entityId).ToHashSet();
			if (!lineupEntities.Where((Dictionary<string, object> entity) => !existingEntityIds.Contains(ReadInt(entity, "ENTITY_ID"))).All((Dictionary<string, object> entity) => ReadInt(entity, "COPIED_FROM_ENTITY_ID") > 0))
			{
				return;
			}
		}
		Dictionary<string, int> value2 = (from race in lineupEntities.Select(ReadBattlegroundsRaceId)
			where race > 0
			group race by race).ToDictionary((IGrouping<int, int> group) => group.Key.ToString(CultureInfo.InvariantCulture), (IGrouping<int, int> group) => group.Count(), StringComparer.Ordinal);
		_observedOpponentStates[opponentPlayerId] = new Dictionary<string, object>(StringComparer.Ordinal)
		{
			["RACE_COUNTS"] = value2,
			["OPPONENT_TURN"] = opponentTurn,
			["RECENT_LINEUP"] = array
		};
		Log?.Invoke($"超强AI2.0 已记录盒子可见的对手阵容：玩家 {opponentPlayerId}，对手回合 {opponentTurn}，随从 {array.Length}。");
	}

	private static void ApplyObservedOpponentStates(Dictionary<string, object?> playerStates, IReadOnlyDictionary<int, Dictionary<string, object?>> observations)
	{
		foreach (var (num2, dictionary2) in observations)
		{
			if (!(playerStates.GetValueOrDefault(num2.ToString(CultureInfo.InvariantCulture)) is Dictionary<string, object> dictionary3))
			{
				continue;
			}
			foreach (var (key, value) in dictionary2)
			{
				dictionary3[key] = value;
			}
		}
	}

	private static void ApplyLivePlayerRaceCounts(Dictionary<string, object?> playerStates, IReadOnlyDictionary<string, string> tags)
	{
		if (!tags.TryGetValue("netease.playerRaceCounts", out string value) || string.IsNullOrWhiteSpace(value))
		{
			return;
		}
		string[] array = value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		int result = default;
		foreach (string text in array)
		{
			int num = text.IndexOf('=');
			bool flag = num <= 0 || !int.TryParse(text.Substring(0, num), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
			if (!flag)
			{
				bool flag2 = ((result < 1 || result > 8) ? true : false);
				flag = flag2;
			}
			if (flag || !(playerStates.GetValueOrDefault(result.ToString(CultureInfo.InvariantCulture)) is Dictionary<string, object> dictionary))
			{
				continue;
			}
			Dictionary<string, int> dictionary2 = new Dictionary<string, int>(StringComparer.Ordinal);
			string text2 = text;
			int num2 = num + 1;
			string[] array2 = text2.Substring(num2, text2.Length - num2).Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
			foreach (string text3 in array2)
			{
				int num3 = text3.IndexOf(':');
				if (num3 > 0 && int.TryParse(text3.Substring(0, num3), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result2))
				{
					text2 = text3;
					num2 = num3 + 1;
					if (int.TryParse(text2.Substring(num2, text2.Length - num2), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result3) && result2 > 0 && result3 > 0)
					{
						dictionary2[result2.ToString(CultureInfo.InvariantCulture)] = result3;
					}
				}
			}
			dictionary["RACE_COUNTS"] = dictionary2;
		}
	}

	private static int ReadBattlegroundsRaceId(IReadOnlyDictionary<string, object> entity)
	{
		if (!entity.TryGetValue("CARDRACE", out object value))
		{
			return 0;
		}
		if (value is int)
		{
			return (int)value;
		}
		switch (Convert.ToString(value, CultureInfo.InvariantCulture)?.ToUpperInvariant())
		{
		case "MURLOC":
			return 14;
		case "DEMON":
			return 15;
		case "MECHANICAL":
			return 17;
		case "ELEMENTAL":
			return 18;
		case "BEAST":
		case "PET":
			return 20;
		case "PIRATE":
			return 23;
		case "DRAGON":
			return 24;
		case "ALL":
			return 26;
		case "QUILBOAR":
			return 43;
		case "UNDEAD":
			return 11;
		case "NAGA":
			return 92;
		default:
			return 0;
		}
	}

	private static void ApplyObservedPlayerTierFallbacks(Dictionary<string, object?> playerStates, int expectedTurn, int localPlayerId, int localTavernTier)
	{
		int num = Math.Clamp((expectedTurn + 1) / 2, 1, 6);
		foreach (KeyValuePair<string, object> playerState in playerStates)
		{
			playerState.Deconstruct(out var _, out var value);
			if (!(value is Dictionary<string, object> dictionary))
			{
				continue;
			}
			int num2 = (dictionary.TryGetValue("PLAYER_ID", out var value2) ? Convert.ToInt32(value2, CultureInfo.InvariantCulture) : 0);
			int num3 = (dictionary.TryGetValue("PLAYER_TECH_LEVEL", out var value3) ? Convert.ToInt32(value3, CultureInfo.InvariantCulture) : 0);
			if (expectedTurn > 1)
			{
				if (num2 == localPlayerId && localTavernTier > 0)
				{
					dictionary["PLAYER_TECH_LEVEL"] = localTavernTier;
				}
				else if (num3 <= 0)
				{
					dictionary["PLAYER_TECH_LEVEL"] = num;
				}
			}
		}
	}

	private static string ResolveHeroPowerError(BattlegroundsGameState state, Dictionary<string, object>? heroPower)
	{
		if (ReadInt(heroPower, "EXHAUSTED") != 0)
		{
			return "REQ_NOT_EXHAUSTED_HERO_POWER";
		}
		if (ReadStateBool(state, "unity.heroPowerOptionAvailable"))
		{
			return "NONE";
		}
		if (Math.Max(0, ReadInt(heroPower, "COST")) <= ResolveAvailableGold(state, null))
		{
			return "NONE";
		}
		return "REQ_ENOUGH_MANA";
	}

	private static bool ShouldIncludeHeroPowerError(BattlegroundsGameState state, IReadOnlyDictionary<string, object>? heroPower)
	{
		if (!ReadStateBool(state, "unity.heroPowerOptionAvailable"))
		{
			return ReadInt(heroPower, "HAS_ACTIVATE_POWER") != 0;
		}
		return true;
	}

	private static int ResolveTavernUpgradeCost(BattlegroundsGameState state, IReadOnlyList<Dictionary<string, object>> entities)
	{
		int num = ReadStateInt(state, "unity.upgradeEntityId", 0);
		Dictionary<string, object> dictionary = ((num > 0) ? FindById(entities, num) : FindEntity(entities, (Dictionary<string, object> entity) => ReadString(entity, "CARD_ID").StartsWith("TB_BaconShopTechUp", StringComparison.OrdinalIgnoreCase) && ReadString(entity, "ZONE").Equals("PLAY", StringComparison.OrdinalIgnoreCase)));
		if (dictionary != null && dictionary.ContainsKey("COST"))
		{
			return Math.Max(0, ReadInt(dictionary, "COST"));
		}
		return Math.Max(0, state.TavernUpgradeCost);
	}

	private static int ResolveBuyCost(BattlegroundsGameState state)
	{
		if (state.Tags.GetValueOrDefault("hsauto.ai3") == "True" && int.TryParse(state.Tags.GetValueOrDefault("native.buyCost"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
		{
			return result;
		}
		int[] array = (from entity in state.Shop
			where !entity.IsSpell && entity.Cost > 0
			select entity.Cost).ToArray();
		if (array.Length != 0)
		{
			return Math.Clamp((from cost in array
				group cost by cost into @group
				orderby @group.Count() descending, @group.Key
				select @group).First().Key, 1, 10);
		}
		return 3;
	}

	private static void ApplyUnityShopRuntimeState(IReadOnlyList<Dictionary<string, object>> powerEntities, IReadOnlyList<BattlegroundsEntity> unityShop)
	{
		bool result2 = default;
		foreach (BattlegroundsEntity item in unityShop)
		{
			if (!int.TryParse(item.EntityId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
			{
				continue;
			}
			Dictionary<string, object> dictionary = FindById(powerEntities, result);
			if (dictionary != null)
			{
				if ((item.Tags.TryGetValue("unity.frozen", out string value) && bool.TryParse(value, out result2)) & result2)
				{
					dictionary["FROZEN"] = 1;
				}
				else
				{
					dictionary.Remove("FROZEN");
				}
			}
		}
	}

	private static int ResolveTurnResources(BattlegroundsGameState state, Dictionary<string, object>? player)
	{
		if (player != null && player.ContainsKey("RESOURCES"))
		{
			return Math.Clamp(ReadInt(player, "RESOURCES"), 0, 99);
		}
		return Math.Clamp(state.Gold, 0, 99);
	}

	private static int ResolveAvailableGold(BattlegroundsGameState state, Dictionary<string, object>? player)
	{
		if (player != null && player.ContainsKey("RESOURCES_USED"))
		{
			return Math.Clamp(ReadInt(player, "RESOURCES") - ReadInt(player, "RESOURCES_USED") + ReadInt(player, "TEMP_RESOURCES"), 0, 99);
		}
		if (state.Gold > 0 || state.Tags.ContainsKey("unity.manaReady"))
		{
			int num = ReadInt(player, "RESOURCES");
			if (state.Gold != 0 || num <= 0)
			{
				return Math.Clamp(state.Gold, 0, 99);
			}
			return Math.Clamp(num, 0, 99);
		}
		return Math.Clamp(ReadInt(player, "RESOURCES"), 0, 99);
	}

	internal static NeteaseBoxRecommendation MapRecommendation(IReadOnlyList<ZqAction> raw, BattlegroundsGameState state, int expectedTurn, NeteaseBattlegroundsPowerSnapshot snapshot, bool suppressRepeatedShopToggle = false, IReadOnlyDictionary<string, object?>? nativeHeroPowerOptions = null, bool? nativeShopFrozen = null)
	{
		List<NeteaseBoxRecommendedAction> list = new List<NeteaseBoxRecommendedAction>();
		foreach (ZqAction item in raw)
		{
			if (item == null)
			{
				continue;
			}
			string text = (item.Option ?? "").Trim().ToLowerInvariant();
			int num = ReadRawEntityId(item.Target);
			BattlegroundsEntity battlegroundsEntity = FindStateEntity(state, num);
			bool flag;
			switch (text)
			{
			case "hero_skill":
			case "hero_skill_1":
			case "buddy_meter":
				flag = true;
				break;
			default:
				flag = false;
				break;
			}
			bool flag2 = flag;
			int exactHeroPowerEntityId = (flag2 ? ((nativeHeroPowerOptions == null) ? ReadStateInt(state, "unity.heroPowerOptionEntityId", 0) : ((nativeHeroPowerOptions.GetValueOrDefault(text) is IReadOnlyDictionary<string, object> dictionary) ? Convert.ToInt32(dictionary.GetValueOrDefault("ENTITY_ID")) : 0)) : 0);
			string exactHeroPowerCardId;
			if (flag2)
			{
				if (nativeHeroPowerOptions == null)
				{
					exactHeroPowerCardId = state.Tags.GetValueOrDefault("unity.heroPowerOptionCardId", "");
				}
				else
				{
					exactHeroPowerCardId = ((nativeHeroPowerOptions.GetValueOrDefault(text) is IReadOnlyDictionary<string, object> dictionary2) ? (Convert.ToString(dictionary2.GetValueOrDefault("CARD_ID")) ?? "") : "");
				}
			}
			else
			{
				exactHeroPowerCardId = "";
			}
			Dictionary<string, object> dictionary3 = ((flag2 && (nativeHeroPowerOptions == null || exactHeroPowerEntityId > 0)) ? snapshot.Entities.Select(NormalizePowerEntity).FirstOrDefault((Dictionary<string, object> candidate) => ReadInt(candidate, "CONTROLLER") == snapshot.LocalController && ReadString(candidate, "CARDTYPE") == "HERO_POWER" && ReadString(candidate, "ZONE") == "PLAY" && ((exactHeroPowerEntityId <= 0) ? (string.IsNullOrWhiteSpace(exactHeroPowerCardId) || string.Equals(ReadString(candidate, "CARD_ID"), exactHeroPowerCardId, StringComparison.OrdinalIgnoreCase)) : (ReadInt(candidate, "ENTITY_ID") == exactHeroPowerEntityId))) : null);
			int num2 = ((exactHeroPowerEntityId > 0) ? exactHeroPowerEntityId : ReadInt(dictionary3, "ENTITY_ID"));
			if (num2 <= 0 && nativeHeroPowerOptions == null)
			{
				num2 = (from candidate in snapshot.Entities.Select(NormalizePowerEntity)
					where ReadInt(candidate, "CONTROLLER") == snapshot.LocalController && ReadString(candidate, "CARDTYPE") == "HERO_POWER" && ReadString(candidate, "ZONE") == "PLAY"
					select ReadInt(candidate, "ENTITY_ID")).FirstOrDefault((int candidate) => candidate > 0);
			}
			string text2;
			if (nativeHeroPowerOptions != null && dictionary3 != null)
			{
				text2 = ReadString(dictionary3, "CARD_ID");
			}
			else
			{
				text2 = ((!string.IsNullOrWhiteSpace(exactHeroPowerCardId)) ? exactHeroPowerCardId : ReadString(dictionary3, "CARD_ID"));
			}
			if (string.IsNullOrWhiteSpace(text2) && nativeHeroPowerOptions == null)
			{
				text2 = (from candidate in snapshot.Entities.Select(NormalizePowerEntity)
					where ReadInt(candidate, "CONTROLLER") == snapshot.LocalController && ReadString(candidate, "CARDTYPE") == "HERO_POWER" && ReadString(candidate, "ZONE") == "PLAY"
					select ReadString(candidate, "CARD_ID")).FirstOrDefault((string candidate) => !string.IsNullOrWhiteSpace(candidate)) ?? "";
			}
			JsonElement card = (flag2 ? BuildReference(num2, null, text2) : BuildReference(num, battlegroundsEntity));
			Dictionary<string, object> dictionary4 = FindById(snapshot.Entities, num);
			bool flag3 = ((object)battlegroundsEntity != null && battlegroundsEntity.IsSpell) || (dictionary4 != null && IsBoxSpecialCard(NormalizePowerEntity(dictionary4)));
			string text4;
			string text3;
			switch (text)
			{
			case "reroll":
				text4 = "replace";
				break;
			case "buy":
				if (flag3)
				{
					text4 = "buy_special";
					break;
				}
				goto default;
			case "end":
			case "endturn":
				text4 = "end_turn";
				break;
			case "unfreeze":
				if (nativeHeroPowerOptions != null)
				{
					bool? flag4 = nativeShopFrozen;
					bool num3;
					if (!flag4.HasValue)
					{
						if (state.IsShopFrozen)
						{
							goto IL_04c0;
						}
						num3 = state.Shop.Any((BattlegroundsEntity battlegroundsEntity2) => string.Equals(battlegroundsEntity2.Tags.GetValueOrDefault("unity.frozen"), "True", StringComparison.OrdinalIgnoreCase));
					}
					else
					{
						num3 = flag4 == true;
					}
					if (num3)
					{
						goto IL_04c0;
					}
					text3 = "end_turn";
					goto IL_04c5;
				}
				goto case "freeze";
			case "freeze":
				if (suppressRepeatedShopToggle)
				{
					text4 = "end_turn";
					break;
				}
				goto default;
			default:
				{
					text4 = text;
					break;
				}
				IL_04c5:
				text4 = text3;
				break;
				IL_04c0:
				text3 = "unfreeze";
				goto IL_04c5;
			}
			string text5 = text4;
			NeteaseBoxRecommendedAction neteaseBoxRecommendedAction = new NeteaseBoxRecommendedAction
			{
				ActionName = text5,
				Card = card,
				SubOption = item.ExtensionData.GetValueOrDefault("sub_option"),
				Target = ((text5 == "choice") ? default(JsonElement) : (flag2 ? FirstDefined(ReadSecondaryTarget(item, state), BuildReference(num, battlegroundsEntity)) : ResolveRecommendedTarget(item, text5, battlegroundsEntity, state, nativeHeroPowerOptions))),
				Position = item.Position,
				ExtensionData = new Dictionary<string, JsonElement>(item.ExtensionData, StringComparer.OrdinalIgnoreCase)
			};
			if (text5 == "play" && item.Position > 0)
			{
				neteaseBoxRecommendedAction.ExtensionData["boardPosition"] = JsonSerializer.SerializeToElement(item.Position);
			}
			list.Add(neteaseBoxRecommendedAction);
		}
		NeteaseBoxRecommendation neteaseBoxRecommendation = new NeteaseBoxRecommendation
		{
			ChoiceId = (int)((snapshot.ChoiceId > 0) ? snapshot.ChoiceId : Math.Clamp(snapshot.StateRevision, 1L, 2147483647L))
		};
		int num4 = ReadStateInt(state, "unity.optionsPacketId", -1);
		neteaseBoxRecommendation.OptionId = (int)((num4 > 0) ? num4 : Math.Clamp(snapshot.StateRevision, 1L, 2147483647L));
		neteaseBoxRecommendation.TurnNum = (IsHeroChoice(state, snapshot) ? (-1) : expectedTurn);
		neteaseBoxRecommendation.Status = 2;
		neteaseBoxRecommendation.Data = list;
		return neteaseBoxRecommendation;
	}

	private static IReadOnlyList<NeteaseBoxBattlegroundsRearrangeObservation> MapRearrangements(IReadOnlyList<IReadOnlyList<int>>? recommendations, BattlegroundsGameState state, int expectedTurn, NeteaseBattlegroundsPowerSnapshot snapshot)
	{
		if (recommendations == null)
		{
			return Array.Empty<NeteaseBoxBattlegroundsRearrangeObservation>();
		}
		int[] array = recommendations.FirstOrDefault((IReadOnlyList<int> item) => item.Count > 0)?.Where((int id) => id > 0).ToArray() ?? Array.Empty<int>();
		if (array.Length == 0)
		{
			return Array.Empty<NeteaseBoxBattlegroundsRearrangeObservation>();
		}
		Dictionary<int, int> copiedFrom = (from entity in snapshot.Entities.Select(NormalizePowerEntity)
			select new
			{
				EntityId = ReadInt(entity, "ENTITY_ID"),
				CopiedFromEntityId = ReadInt(entity, "COPIED_FROM_ENTITY_ID")
			} into item
			where item.EntityId > 0 && item.CopiedFromEntityId > 0
			group item by item.EntityId).ToDictionary(group => group.Key, group => group.First().CopiedFromEntityId);
		HashSet<int> currentBoardEntityIds = (from entity in state.Board
			select ParseId(entity.EntityId) into id
			where id > 0
			select id).ToHashSet();
		int[] array2 = (from id in array.Select((int id) =>
			{
				if (currentBoardEntityIds.Contains(id))
				{
					return id;
				}
				int num = ResolveOriginalEntityId(id, copiedFrom);
				return (currentBoardEntityIds.Count != 0 && !currentBoardEntityIds.Contains(num)) ? id : num;
			})
			where id > 0
			select id).Distinct().ToArray();
		if (array2.Length == 0)
		{
			return Array.Empty<NeteaseBoxBattlegroundsRearrangeObservation>();
		}
		return new _003C_003Ez__ReadOnlySingleElementList<NeteaseBoxBattlegroundsRearrangeObservation>(new NeteaseBoxBattlegroundsRearrangeObservation(expectedTurn, ReadStateInt(state, "unity.optionsPacketId", -1), array2, DateTimeOffset.UtcNow, 0, 0uL));
	}

	private static int ResolveOriginalEntityId(int entityId, IReadOnlyDictionary<int, int> copiedFrom)
	{
		int num = entityId;
		HashSet<int> hashSet = new HashSet<int>();
		int value;
		while (hashSet.Add(num) && copiedFrom.TryGetValue(num, out value) && value > 0)
		{
			num = value;
		}
		return num;
	}

	private int[] ReadAvailableRaces(BattlegroundsGameState state)
	{
		if (state.Tags.TryGetValue("netease.availableRaces", out string value))
		{
			int[] array = (from s in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
				select int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : 0 into num
				where num > 0
				select num).Distinct().ToArray();
			if (array.Length != 0)
			{
				return array;
			}
		}
		if (!_loggedRaceFallback)
		{
			_loggedRaceFallback = true;
			Log?.Invoke("超强AI2.0 尚未从客户端取得本局可用种族，暂用已抓包验证的当前赛季集合；下一版桥接元数据会覆盖该值。");
		}
		return SafeRaceFallback;
	}

	private async Task<HotStandbyRecovery?> TryRecoverFromHotStandbyAsync(NeteaseDirectRequestProfile profile, Dictionary<string, object?> requestObject, CancellationToken cancellationToken)
	{
		if (!_hotStandbySessionsEnabled)
		{
			return null;
		}
		string activeUuid;
		string[] array;
		lock (_sync)
		{
			activeUuid = _requestUuid;
			array = _hotStandbyRequestUuids.ToArray();
		}
		string[] array2 = array;
		foreach (string candidate in array2)
		{
			if (cancellationToken.IsCancellationRequested)
			{
				break;
			}
			requestObject["uuid"] = candidate;
			byte[] requestJson = JsonSerializer.SerializeToUtf8Bytes(requestObject, JsonOptions);
			byte[] compressed = NeteaseZlibCodec.Compress(requestJson);
			ZqPredictResponse zqPredictResponse;
			try
			{
				zqPredictResponse = await PostEncryptedAsync<ZqPredictResponse>(profile, "/hs/predict/zq_substep", requestJson, compressed, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			}
			catch (OperationCanceledException)
			{
				break;
			}
			catch (Exception ex2) when (!(ex2 is NeteaseDirectAuthenticationException) && !HsAuto.Core.Monitoring.MemoryFailure.Is(ex2))
			{
				Log?.Invoke("超强AI2.0 长期备用 " + ShortUuid(candidate) + " 本次请求失败，保留 UUID 等待新指纹：" + ex2.Message);
				continue;
			}
			if (zqPredictResponse.Status)
			{
				ZqPredictResult? result = zqPredictResponse.Result;
				if ((object)result != null && result.Status == 200)
				{
					lock (_sync)
					{
						_requestUuid = candidate;
						_hotStandbyRequestUuids.RemoveAll((string uuid) => string.Equals(uuid, candidate, StringComparison.Ordinal));
						if (!_hotStandbyRequestUuids.Contains(activeUuid, StringComparer.Ordinal))
						{
							_hotStandbyRequestUuids.Add(activeUuid);
						}
					}
					requestObject["uuid"] = candidate;
					return new HotStandbyRecovery(candidate, zqPredictResponse, requestJson, compressed);
				}
			}
			Log?.Invoke("超强AI2.0 长期备用 " + ShortUuid(candidate) + " 未接受当前局面；保留 UUID，仅在后续新指纹继续同步且本次返回绝不执行：" + $"{zqPredictResponse.Msg} (ret={zqPredictResponse.Ret})。");
		}
		requestObject["uuid"] = activeUuid;
		return null;
	}

	private async Task<FreshSessionRecoveryAttempt> TryRecoverFromFreshSessionsAsync(NeteaseDirectRequestProfile profile, Dictionary<string, object?> requestObject, string payloadFingerprint, NeteaseDirectBattlegroundsRequestBinding binding, CancellationToken cancellationToken)
	{
		if (!_hotStandbySessionsEnabled && _native == null)
		{
			return new FreshSessionRecoveryAttempt(null, 0);
		}
		string originalActiveUuid;
		lock (_sync)
		{
			bool flag = string.Equals(_freshSessionRecoveryPayloadFingerprint, payloadFingerprint, StringComparison.Ordinal);
			if (flag && (!_freshSessionRecoveryRetryScheduled || DateTimeOffset.UtcNow < _freshSessionRecoveryRetryNotBeforeUtc || _freshSessionRecoveryRound >= 3))
			{
				return new FreshSessionRecoveryAttempt(null, 0);
			}
			if (!flag)
			{
				ResetFreshSessionRecoveryLocked();
				_freshSessionRecoveryPayloadFingerprint = payloadFingerprint;
				_freshSessionRecoveryStateFingerprint = binding.StateFingerprint;
			}
			else if (!string.Equals(_freshSessionRecoveryStateFingerprint, binding.StateFingerprint, StringComparison.Ordinal))
			{
				return new FreshSessionRecoveryAttempt(null, 0);
			}
			_freshSessionRecoveryRound++;
			_freshSessionRecoveryRetryScheduled = false;
			_freshSessionRecoveryRetryNotBeforeUtc = DateTimeOffset.MinValue;
			originalActiveUuid = _requestUuid;
		}
		int attempts = 0;
		NativeJournal?.Battlegrounds("bg-session-recovery", new
		{
			Stage = "start",
			PredictorTurn = binding.PredictorTurn,
			PayloadFingerprint = payloadFingerprint
		});
		Stopwatch recoveryTimer = Stopwatch.StartNew();
		using CancellationTokenSource recoveryBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		recoveryBudget.CancelAfter(FreshSessionRecoveryMaxElapsed);
		try
		{
			string error;
			while (attempts < 24 && recoveryTimer.Elapsed < FreshSessionRecoveryMaxElapsed && !recoveryBudget.IsCancellationRequested && !recoveryBudget.IsCancellationRequested && IsBindingCurrent(binding, out error))
			{
				if (HasSuccessfulSameSceneBoxExchange(binding))
				{
					Log?.Invoke("超强AI2.0 同指纹盒子原包已在隔离会话恢复前到达；停止新 UUID 探测，交由实体及局面校验后的盒子备用通道执行。");
					break;
				}
				int num = Math.Min(3, 24 - attempts);
				using CancellationTokenSource waveBudget = CancellationTokenSource.CreateLinkedTokenSource(recoveryBudget.Token);
				Task<FreshSessionProbe>[] array = new Task<FreshSessionProbe>[num];
				for (int i = 0; i < num; i++)
				{
					string text = NewRequestUuid();
					byte[] array2 = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>(requestObject, StringComparer.Ordinal) { ["uuid"] = text }, JsonOptions);
					byte[] compressed = NeteaseZlibCodec.Compress(array2);
					array[i] = ProbeFreshSessionAsync(profile, text, array2, compressed, waveBudget.Token);
				}
				attempts += num;
				List<Task<FreshSessionProbe>> pending = array.ToList();
				FreshSessionProbe accepted = null;
				while (pending.Count > 0 && !waveBudget.IsCancellationRequested)
				{
					Task<FreshSessionProbe> task = await Task.WhenAny(pending).ConfigureAwait(continueOnCapturedContext: false);
					pending.Remove(task);
					FreshSessionProbe freshSessionProbe;
					try
					{
						freshSessionProbe = await task.ConfigureAwait(continueOnCapturedContext: false);
					}
					catch (OperationCanceledException)
					{
						continue;
					}
					if ((object)freshSessionProbe.Response != null)
					{
						PublishPredictExchange("/hs/predict/zq_substep", freshSessionProbe.RequestJson, freshSessionProbe.Response);
					}
					if (freshSessionProbe.Error != null)
					{
						Log?.Invoke($"超强AI2.0 新隔离会话 {ShortUuid(freshSessionProbe.RequestUuid)} 网络请求失败；不会执行其结果或复用该 UUID：{freshSessionProbe.Error.Message}");
						continue;
					}
					ZqPredictResponse response = freshSessionProbe.Response;
					if (response.Status)
					{
						ZqPredictResult? result = response.Result;
						if ((object)result != null && result.Status == 200)
						{
							if (!IsBindingCurrent(binding, out error))
							{
								Log?.Invoke("超强AI2.0 新隔离会话 " + ShortUuid(freshSessionProbe.RequestUuid) + " 返回时局面已变化；本波全部结果均已丢弃且不执行。");
								waveBudget.Cancel();
							}
							else
							{
								accepted = freshSessionProbe;
								waveBudget.Cancel();
							}
							break;
						}
					}
					Log?.Invoke($"超强AI2.0 新隔离会话 {ShortUuid(freshSessionProbe.RequestUuid)} 未接受当前局面；该 UUID 立即废弃且本指纹最多只尝试 {24} 条：{response.Msg} (ret={response.Ret})。");
				}
				if (pending.Count > 0)
				{
					try
					{
						await Task.WhenAll(pending).ConfigureAwait(continueOnCapturedContext: false);
					}
					catch (Exception ex2) when ((ex2 is OperationCanceledException || ex2 is HttpRequestException) && !(ex2 is NeteaseDirectAuthenticationException) && !HsAuto.Core.Monitoring.MemoryFailure.Is(ex2) && !cancellationToken.IsCancellationRequested)
					{
					}
				}
				if ((object)accepted != null)
				{
					ZqPredictResponse response2 = accepted.Response;
					lock (_sync)
					{
						_requestUuid = accepted.RequestUuid;
						_hotStandbyRequestUuids.Clear();
						int num2 = 0;
						while (_hotStandbySessionsEnabled && num2 < 2)
						{
							_hotStandbyRequestUuids.Add(NewRequestUuid());
							num2++;
						}
					}
					requestObject["uuid"] = accepted.RequestUuid;
					NativeJournal?.Battlegrounds("bg-session-recovery", new
					{
						Stage = "accepted",
						PredictorTurn = binding.PredictorTurn,
						PayloadFingerprint = payloadFingerprint,
						Attempts = attempts,
						Uuid = accepted.RequestUuid
					});
					return new FreshSessionRecoveryAttempt(new HotStandbyRecovery(accepted.RequestUuid, response2, accepted.RequestJson, accepted.Compressed), attempts);
				}
				if (!IsBindingCurrent(binding, out error) || HasSuccessfulSameSceneBoxExchange(binding))
				{
					break;
				}
				continue;
			}
		}
		finally
		{
			lock (_sync)
			{
				requestObject["uuid"] = _requestUuid;
			}
		}
		requestObject["uuid"] = originalActiveUuid;
		return new FreshSessionRecoveryAttempt(null, attempts);
	}

	private async Task<FreshSessionProbe> ProbeFreshSessionAsync(NeteaseDirectRequestProfile profile, string requestUuid, byte[] requestJson, byte[] compressed, CancellationToken cancellationToken)
	{
		try
		{
			return new FreshSessionProbe(requestUuid, await PostEncryptedAsync<ZqPredictResponse>(profile, "/hs/predict/zq_substep", requestJson, compressed, cancellationToken, publishExchange: false).ConfigureAwait(continueOnCapturedContext: false), requestJson, compressed, null);
		}
		catch (OperationCanceledException)
		{
			throw;
		}
		catch (Exception ex2) when (!(ex2 is NeteaseDirectAuthenticationException) && !HsAuto.Core.Monitoring.MemoryFailure.Is(ex2))
		{
			return new FreshSessionProbe(requestUuid, null, requestJson, compressed, ex2);
		}
	}

	private bool HasSuccessfulSameSceneBoxExchange(NeteaseDirectBattlegroundsRequestBinding binding)
	{
		if (_native != null)
		{
			return false;
		}
		string[] array;
		lock (_sync)
		{
			array = (from item in _boxPredictorExchanges
				where item.CapturedAt >= DateTimeOffset.UtcNow.AddSeconds(-6.0) && string.Equals(item.SceneSignature, binding.BoxSceneSignature, StringComparison.Ordinal)
				orderby item.CapturedAt descending
				select item.ResponseJson).ToArray();
		}
		string[] array2 = array;
		foreach (string json in array2)
		{
			try
			{
				ZqPredictResponse zqPredictResponse = JsonSerializer.Deserialize<ZqPredictResponse>(json, JsonOptions);
				if ((object)zqPredictResponse == null || !zqPredictResponse.Status)
				{
					continue;
				}
				ZqPredictResult? result = zqPredictResponse.Result;
				if ((object)result != null && result.Status == 200)
				{
					IReadOnlyList<ZqAction> rec = zqPredictResponse.Result.Rec;
					if (rec != null && rec.Count > 0)
					{
						return true;
					}
				}
			}
			catch (JsonException)
			{
			}
		}
		return false;
	}

	private async Task<HotStandbyRearrangementRecovery?> TryRecoverRearrangementFromHotStandbyAsync(NeteaseDirectRequestProfile profile, Dictionary<string, object?> requestObject, CancellationToken cancellationToken)
	{
		if (!_hotStandbySessionsEnabled)
		{
			return null;
		}
		string activeUuid;
		string[] array;
		lock (_sync)
		{
			activeUuid = _requestUuid;
			array = _hotStandbyRequestUuids.ToArray();
		}
		string[] array2 = array;
		foreach (string candidate in array2)
		{
			if (cancellationToken.IsCancellationRequested)
			{
				break;
			}
			requestObject["uuid"] = candidate;
			byte[] requestJson = JsonSerializer.SerializeToUtf8Bytes(requestObject, JsonOptions);
			byte[] compressed = NeteaseZlibCodec.Compress(requestJson);
			ZqRearrangeResponse zqRearrangeResponse;
			try
			{
				zqRearrangeResponse = await PostEncryptedAsync<ZqRearrangeResponse>(profile, "/hs/predict/zq_rearrange", requestJson, compressed, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			}
			catch (OperationCanceledException)
			{
				break;
			}
			catch (Exception ex2) when (!(ex2 is NeteaseDirectAuthenticationException) && !HsAuto.Core.Monitoring.MemoryFailure.Is(ex2))
			{
				Log?.Invoke("超强AI2.0 站位长期备用 " + ShortUuid(candidate) + " 本次请求失败，保留 UUID 等待新指纹：" + ex2.Message);
				continue;
			}
			if (zqRearrangeResponse.Status && (object)zqRearrangeResponse.Result != null)
			{
				lock (_sync)
				{
					_requestUuid = candidate;
					_hotStandbyRequestUuids.RemoveAll((string uuid) => string.Equals(uuid, candidate, StringComparison.Ordinal));
					if (!_hotStandbyRequestUuids.Contains(activeUuid, StringComparer.Ordinal))
					{
						_hotStandbyRequestUuids.Add(activeUuid);
					}
				}
				requestObject["uuid"] = candidate;
				return new HotStandbyRearrangementRecovery(candidate, zqRearrangeResponse, requestJson, compressed);
			}
			Log?.Invoke("超强AI2.0 站位长期备用 " + ShortUuid(candidate) + " 未接受当前局面；保留 UUID，仅在后续新指纹继续同步且本次返回绝不执行：" + $"{zqRearrangeResponse.Msg} (ret={zqRearrangeResponse.Ret})。");
		}
		requestObject["uuid"] = activeUuid;
		return null;
	}

	private async Task SynchronizeHotStandbySessionsAsync(NeteaseDirectRequestProfile profile, Dictionary<string, object?> requestObject, CancellationToken cancellationToken)
	{
		if (!_hotStandbySessionsEnabled)
		{
			return;
		}
		string activeUuid;
		string[] candidates;
		lock (_sync)
		{
			activeUuid = _requestUuid;
			candidates = _hotStandbyRequestUuids.ToArray();
		}
		try
		{
			foreach (string candidate in candidates)
			{
				if (cancellationToken.IsCancellationRequested)
				{
					Log?.Invoke("超强AI2.0 本回合时间预算已收紧；停止本指纹备用同步，长期 UUID 保留到下一新指纹。");
					break;
				}
				requestObject["uuid"] = candidate;
				byte[] array = JsonSerializer.SerializeToUtf8Bytes(requestObject, JsonOptions);
				byte[] compressed = NeteaseZlibCodec.Compress(array);
				try
				{
					ZqPredictResponse zqPredictResponse = await PostEncryptedAsync<ZqPredictResponse>(profile, "/hs/predict/zq_substep", array, compressed, cancellationToken, publishExchange: false).ConfigureAwait(continueOnCapturedContext: false);
					if (!zqPredictResponse.Status)
					{
						goto IL_0187;
					}
					ZqPredictResult? result = zqPredictResponse.Result;
					if ((object)result == null || result.Status != 200)
					{
						goto IL_0187;
					}
					continue;
					IL_0187:
					Log?.Invoke("超强AI2.0 长期备用 " + ShortUuid(candidate) + " 本指纹同步未成功；UUID 保留到下一新指纹且其返回绝不执行：" + $"{zqPredictResponse.Msg} (ret={zqPredictResponse.Ret})。");
				}
				catch (OperationCanceledException)
				{
					Log?.Invoke("超强AI2.0 长期备用同步被本回合预算取消；主推荐保持有效，UUID 保留到下一新指纹。");
					break;
				}
				catch (Exception ex2) when (!(ex2 is NeteaseDirectAuthenticationException) && !HsAuto.Core.Monitoring.MemoryFailure.Is(ex2))
				{
					Log?.Invoke("超强AI2.0 长期备用 " + ShortUuid(candidate) + " 同步异常，保留 UUID 且不影响主推荐：" + ex2.Message);
				}
			}
		}
		finally
		{
			requestObject["uuid"] = activeUuid;
		}
	}

	private async Task SynchronizeHotStandbyRearrangementSessionsAsync(NeteaseDirectRequestProfile profile, Dictionary<string, object?> requestObject, CancellationToken cancellationToken)
	{
		if (!_hotStandbySessionsEnabled)
		{
			return;
		}
		string activeUuid;
		string[] candidates;
		lock (_sync)
		{
			activeUuid = _requestUuid;
			candidates = _hotStandbyRequestUuids.ToArray();
		}
		try
		{
			foreach (string candidate in candidates)
			{
				if (cancellationToken.IsCancellationRequested)
				{
					break;
				}
				requestObject["uuid"] = candidate;
				byte[] array = JsonSerializer.SerializeToUtf8Bytes(requestObject, JsonOptions);
				byte[] compressed = NeteaseZlibCodec.Compress(array);
				try
				{
					ZqRearrangeResponse zqRearrangeResponse = await PostEncryptedAsync<ZqRearrangeResponse>(profile, "/hs/predict/zq_rearrange", array, compressed, cancellationToken, publishExchange: false).ConfigureAwait(continueOnCapturedContext: false);
					if (!zqRearrangeResponse.Status || (object)zqRearrangeResponse.Result == null)
					{
						Log?.Invoke("超强AI2.0 站位长期备用 " + ShortUuid(candidate) + " 本指纹同步未成功；UUID 保留到下一新指纹且其返回绝不执行：" + $"{zqRearrangeResponse.Msg} (ret={zqRearrangeResponse.Ret})。");
					}
				}
				catch (OperationCanceledException)
				{
					break;
				}
				catch (Exception ex2) when (!(ex2 is NeteaseDirectAuthenticationException) && !HsAuto.Core.Monitoring.MemoryFailure.Is(ex2))
				{
					Log?.Invoke("超强AI2.0 站位长期备用 " + ShortUuid(candidate) + " 同步异常，保留 UUID 且不影响主站位：" + ex2.Message);
				}
			}
		}
		finally
		{
			requestObject["uuid"] = activeUuid;
		}
	}

	private static string ShortUuid(string uuid)
	{
		if (uuid.Length > 8)
		{
			int length = uuid.Length;
			int num = length - 8;
			return uuid.Substring(num, length - num);
		}
		return uuid;
	}

	private async Task<T> PostEncryptedAsync<T>(NeteaseDirectRequestProfile profile, string endpointPath, byte[] requestJson, byte[] compressed, CancellationToken cancellationToken, bool publishExchange = true)
	{
		byte[] value = NeteaseDirectCipher.Apply(compressed, profile);
		using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, BuildEndpoint(profile, endpointPath))
		{
			Version = HttpVersion.Version11,
			VersionPolicy = HttpVersionPolicy.RequestVersionExact,
			Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["data"] = NeteaseDirectRecommendationSource.EncodeRequestCipher(value, _native != null) })
		};
		request.Headers.TryAddWithoutValidation("User-Agent", profile.UserAgent);
		request.Headers.TryAddWithoutValidation("Cookie", profile.Cookie);
		request.Headers.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9");
		request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
		request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("deflate"));
		long auditId = NativeJournal?.Request(requestJson, endpointPath) ?? 0;
		if (NativeJournal != null)
		{
			NativeJournal.Battlegrounds("bg-request-transport", new
			{
				RequestId = auditId,
				Path = request.RequestUri.AbsolutePath,
				Query = (from p in request.RequestUri.Query.TrimStart('?').Split('&')
					select p.Split('=', 2)).Where((string[] p) =>
				{
					switch (p[0])
					{
					case "compress":
					case "duoMode":
					case "client_type":
					case "version":
						return true;
					default:
						return false;
					}
				}).ToDictionary((string[] p) => p[0], (string[] p) => Uri.UnescapeDataString(p[1]))
			});
		}
		bool auditResponseRecorded = false;
		try
		{
			using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			string text = (await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(continueOnCapturedContext: false)).Trim();
			if (!response.IsSuccessStatusCode)
			{
				if (NeteaseDirectRecommendationSource.IsAuthenticationFailure(response.StatusCode, text))
				{
					throw new NeteaseDirectAuthenticationException($"超强AI2.0 共享鉴权已失效（HTTP {(int)response.StatusCode}）。");
				}
				throw new HttpRequestException($"超强AI2.0 接口返回 HTTP {(int)response.StatusCode}。");
			}
			try
			{
				byte[] array = NeteaseDirectCipher.Apply(Base64UrlDecode(text), profile);
				NativeJournal?.Response(auditId, array);
				auditResponseRecorded = true;
				if (publishExchange || _native != null)
				{
					PublishExchange(endpointPath, requestJson, array);
				}
				T val = JsonSerializer.Deserialize<T>(array, JsonOptions);
				if (val == null)
				{
					throw new JsonException("空响应");
				}
				return val;
			}
			catch (Exception ex) when ((ex is FormatException || ex is JsonException) && !HsAuto.Core.Monitoring.MemoryFailure.Is(ex))
			{
				throw new NeteaseDirectAuthenticationException("超强AI2.0 响应无法用共享会话键解密，需要重新启动盒子采集。", ex);
			}
		}
		catch (Exception error)
		{
			if (!auditResponseRecorded)
			{
				NativeJournal?.Failure(auditId, error);
			}
			throw;
		}
	}

	private void PublishExchange(string endpointPath, byte[] requestJson, byte[] responseJson)
	{
		Action<NeteaseDirectBattlegroundsExchange> action = ExchangeCompleted;
		if (action == null)
		{
			return;
		}
		try
		{
			action(new NeteaseDirectBattlegroundsExchange(DateTimeOffset.UtcNow, endpointPath, Encoding.UTF8.GetString(requestJson), Encoding.UTF8.GetString(responseJson)));
		}
		catch (Exception ex) when (!HsAuto.Core.Monitoring.MemoryFailure.Is(ex))
		{
			Log?.Invoke("超强AI2.0 诊断观察器异常，已隔离且不影响对局：" + ex.Message);
		}
	}

	private void PublishPredictExchange(string endpointPath, byte[] requestJson, ZqPredictResponse response)
	{
		if (_native != null)
		{
			return;
		}
		try
		{
			PublishExchange(endpointPath, requestJson, SerializeRecommendationResponseTrace(response.Status, response.Msg, response.Ret, response.Result?.Status, response.Result?.Rec));
		}
		catch (Exception ex) when (!HsAuto.Core.Monitoring.MemoryFailure.Is(ex))
		{
			Log?.Invoke("超强AI2.0 回包诊断序列化异常，已隔离且不影响推荐：" + ex.Message);
		}
	}

	private static void ThrowIfAuthenticationFailure(string message, int ret)
	{
		if (NeteaseDirectRecommendationSource.IsAuthenticationFailure(HttpStatusCode.OK, message, ret))
		{
			throw new NeteaseDirectAuthenticationException($"超强AI2.0 共享鉴权已失效：{message} (ret={ret})。");
		}
	}

	private Uri BuildEndpoint(NeteaseDirectRequestProfile profile, string endpointPath)
	{
		UriBuilder uriBuilder = new UriBuilder(profile.Endpoint);
		uriBuilder.Path = endpointPath;
		string[] array = new string[4]
		{
			"sid=" + Uri.EscapeDataString(profile.Sid),
			null,
			null,
			null
		};
		Ai3BattlegroundsStateSource? native = _native;
		array[1] = "compress=1" + ((native != null && native.IncludesDuos) ? "&duoMode=1" : "");
		array[2] = "client_type=" + Uri.EscapeDataString(profile.ClientType);
		array[3] = "version=" + Uri.EscapeDataString(profile.Version);
		uriBuilder.Query = string.Join('&', array);
		return uriBuilder.Uri;
	}

	private static string ComputeFingerprint(BattlegroundsGameState state, int expectedTurn)
	{
		return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
		{
			expectedTurn = expectedTurn,
			Phase = state.Phase,
			Gold = state.Gold,
			TavernTier = state.TavernTier,
			TavernUpgradeCost = state.TavernUpgradeCost,
			HeroHealth = state.HeroHealth,
			Options = state.Tags.GetValueOrDefault("unity.optionsPacketId", ""),
			FinalCountdown = IsFinalCountdown(state),
			Board = state.Board.Select(EntityFingerprint).ToArray(),
			Hand = state.Hand.Select(EntityFingerprint).ToArray(),
			Shop = state.Shop.Select(EntityFingerprint).ToArray(),
			Choices = state.DiscoverOptions.Select(EntityFingerprint).ToArray()
		}, JsonOptions)));
	}

	internal static string ComputePredictorPayloadFingerprint(IReadOnlyDictionary<string, object?> request)
	{
		return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>(request, StringComparer.Ordinal) { ["uuid"] = "" }, JsonOptions)));
	}

	private static object EntityFingerprint(BattlegroundsEntity entity)
	{
		return new
		{
			EntityId = entity.EntityId,
			CardId = entity.CardId,
			Zone = entity.Zone,
			Attack = entity.Attack,
			Health = entity.Health,
			Cost = entity.Cost,
			IsGolden = entity.IsGolden,
			IsSpell = entity.IsSpell,
			Position = entity.Tags.GetValueOrDefault("unity.zonePos", ""),
			NativeOption = entity.Tags.GetValueOrDefault("unity.currentNativeOption", ""),
			NativeBuyOption = entity.Tags.GetValueOrDefault("unity.currentBuyOption", "")
		};
	}

	private string[] ReadSelectedOptions()
	{
		lock (_sync)
		{
			return _selectedOptions.ToArray();
		}
	}

	private void RememberSelectedOptionLocked(string option)
	{
		if (!string.IsNullOrWhiteSpace(option))
		{
			while (_selectedOptions.Count >= 3)
			{
				_selectedOptions.Dequeue();
			}
			_selectedOptions.Enqueue(option);
		}
	}

	private void EnsureSelectedOptionTurnLocked(int expectedTurn)
	{
		if (expectedTurn <= 0 || _selectedOptionsTurn == expectedTurn)
		{
			return;
		}
		if (_selectedOptionsTurn <= 0)
		{
			_selectedOptionsTurn = expectedTurn;
			return;
		}
		for (int i = ((_native == null) ? (_selectedOptionsTurn + 1) : expectedTurn); i <= expectedTurn; i++)
		{
			RememberSelectedOptionLocked("end_turn");
		}
		_selectedOptionsTurn = expectedTurn;
	}

	private static string NormalizeHistoryOption(string option)
	{
		string text = option.Trim().ToLowerInvariant();
		switch (text)
		{
		case "reroll":
			return "replace";
		case "end":
		case "endturn":
			return "end_turn";
		case "freeze":
		case "unfreeze":
			return "";
		case "choice":
		case "activate":
		case "dark_gift":
		case "buy_dark_gift":
			return "";
		default:
			return text;
		}
	}

	private BattlegroundsGameState PrepareStateHealthHistory(BattlegroundsGameState state, int expectedTurn, Dictionary<string, object>? hero)
	{
		int num = ReadInt(hero, "HEALTH");
		int num2 = ((num > 0) ? Math.Max(0, num - Math.Max(0, ReadInt(hero, "DAMAGE"))) : state.HeroHealth);
		int[] values;
		lock (_sync)
		{
			Ai3BattlegroundsStateSource? native = _native;
			if (native != null && native.IncludesDuos && !_duosInitialHealthObserved && expectedTurn == 1 && num > 0)
			{
				_heroHealthHistory.Clear();
				for (int i = 0; i < 3; i++)
				{
					_heroHealthHistory.Enqueue(num2);
				}
				_currentTurnHealthHistory = _heroHealthHistory.ToArray();
				_duosInitialHealthObserved = true;
			}
			if (_healthHistoryTurn != expectedTurn)
			{
				_currentTurnHealthHistory = _heroHealthHistory.ToArray();
				while (_heroHealthHistory.Count >= 3)
				{
					_heroHealthHistory.Dequeue();
				}
				_heroHealthHistory.Enqueue(num2);
				_healthHistoryTurn = expectedTurn;
			}
			values = _currentTurnHealthHistory.ToArray();
		}
		Dictionary<string, string> tags = new Dictionary<string, string>(state.Tags, StringComparer.OrdinalIgnoreCase) { ["netease.healthHistory"] = string.Join(',', values) };
		return state with
		{
			HeroHealth = num2,
			Tags = tags
		};
	}

	private static int[] ReadHealthHistory(BattlegroundsGameState state)
	{
		if (state.Tags.TryGetValue("netease.healthHistory", out string value))
		{
			int[] array = (from item in value.Split(',', StringSplitOptions.RemoveEmptyEntries)
				select (!int.TryParse(item, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)) ? (-1) : Math.Max(0, result) into health
				where health >= 0
				select health).Take(3).ToArray();
			if (array.Length == 3)
			{
				return array;
			}
		}
		return new int[3] { state.HeroHealth, state.HeroHealth, state.HeroHealth };
	}

	private static int CountBattlegroundsHeroes(IReadOnlyList<Dictionary<string, object>> entities)
	{
		Dictionary<int, Dictionary<string, object>> players = (from entity in SelectEntities(entities, (Dictionary<string, object> entity) => ReadString(entity, "CARDTYPE") == "PLAYER").Where((Dictionary<string, object> entity) =>
			{
				int num = ReadInt(entity, "PLAYER_ID");
				return num >= 1 && num <= 8;
			})
			group entity by ReadInt(entity, "PLAYER_ID")).ToDictionary((IGrouping<int, Dictionary<string, object>> group) => group.Key, (IGrouping<int, Dictionary<string, object>> group) => group.First());
		Dictionary<string, object>[] source = SelectEntities(entities, (Dictionary<string, object> entity) =>
		{
			if (ReadString(entity, "CARDTYPE") == "HERO")
			{
				int num = ReadInt(entity, "PLAYER_ID");
				if (num >= 1)
				{
					return num <= 8;
				}
				return false;
			}
			return false;
		}).ToArray();
		HashSet<int> outPlayerIds = (from @group in (from entity in source
				group entity by ReadInt(entity, "PLAYER_ID")).Where((IGrouping<int, Dictionary<string, object>> @group) =>
			{
				Dictionary<string, object> hero = (from entity in @group
					orderby ReadInt(entity, "COPIED_FROM_ENTITY_ID") > 0, ReadInt(entity, "CONTROLLER") > 8, ReadString(entity, "ZONE") == "PLAY" descending
					select entity).First();
				players.TryGetValue(@group.Key, out var value);
				return IsBattlegroundsPlayerOut(hero, value);
			})
			select @group.Key).ToHashSet();
		return Math.Max(8, source.Count((Dictionary<string, object> entity) => !outPlayerIds.Contains(ReadInt(entity, "PLAYER_ID"))));
	}

	internal static bool IsHeroChoice(BattlegroundsGameState state, NeteaseBattlegroundsPowerSnapshot snapshot)
	{
		if (state.Phase != BattlegroundsPhase.Discover || state.Turn > 1 || state.DiscoverOptions.Count == 0 || !snapshot.ChoiceType.Equals("MULLIGAN", StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}
		IReadOnlyList<Dictionary<string, object>> entities = snapshot.Entities;
		int num = ReadInt(FindEntity(entities, (Dictionary<string, object> entity) => ReadString(entity, "CARDTYPE") == "GAME"), "ENTITY_ID");
		if (num <= 0 || (snapshot.ChoiceSourceEntityId > 0 && snapshot.ChoiceSourceEntityId != num))
		{
			return false;
		}
		return state.DiscoverOptions.All((BattlegroundsEntity option) =>
		{
			Dictionary<string, object> dictionary = FindById(entities, ParseId(option.EntityId));
			return dictionary != null && ReadString(dictionary, "CARDTYPE").Equals("HERO", StringComparison.OrdinalIgnoreCase);
		});
	}

	internal static bool IsNonRetryableRequestRejection(string message)
	{
		if (!message.Contains("Input error", StringComparison.OrdinalIgnoreCase))
		{
			return message.Contains("Invalid request data", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private static Dictionary<string, object> NormalizePowerEntity(Dictionary<string, object> entity)
	{
		Dictionary<string, object> dictionary = new Dictionary<string, object>(entity, StringComparer.Ordinal);
		if (dictionary.Remove("_CARD_ID", out var value))
		{
			dictionary["CARD_ID"] = value;
		}
		return dictionary;
	}

	private static Dictionary<string, object> ProjectRawBoxEntity(Dictionary<string, object> entity)
	{
		bool preserveZeroTags = ReadString(entity, "CARDTYPE").Equals("PLAYER", StringComparison.OrdinalIgnoreCase);
		Dictionary<string, object> dictionary = (from pair in entity
			where preserveZeroTags || !(pair.Value is int num) || num != 0
			where !pair.Key.Equals("_ATTACHMENTS", StringComparison.Ordinal)
			select pair).ToDictionary((KeyValuePair<string, object> pair) => pair.Key, (KeyValuePair<string, object> pair) => pair.Value, StringComparer.Ordinal);
		string text = ReadString(entity, "CARDTYPE");
		if ((!(text == "GAME") && !(text == "PLAYER")) || 1 == 0)
		{
			ConvertEnumTag(dictionary, "CARDTYPE", new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
			{
				["GAME"] = 1,
				["PLAYER"] = 2,
				["HERO"] = 3,
				["MINION"] = 4,
				["SPELL"] = 5,
				["ENCHANTMENT"] = 6,
				["WEAPON"] = 7,
				["ITEM"] = 8,
				["TOKEN"] = 9,
				["HERO_POWER"] = 10,
				["GAME_MODE_BUTTON"] = 12,
				["LOCATION"] = 39
			});
			ConvertEnumTag(dictionary, "ZONE", new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
			{
				["PLAY"] = 1,
				["DECK"] = 2,
				["HAND"] = 3,
				["GRAVEYARD"] = 4,
				["REMOVEDFROMGAME"] = 5,
				["SETASIDE"] = 6,
				["SECRET"] = 7
			});
		}
		ConvertEnumTag(dictionary, "CLASS", new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
		{
			["DEATHKNIGHT"] = 1,
			["DRUID"] = 2,
			["HUNTER"] = 3,
			["MAGE"] = 4,
			["PALADIN"] = 5,
			["PRIEST"] = 6,
			["ROGUE"] = 7,
			["SHAMAN"] = 8,
			["WARLOCK"] = 9,
			["WARRIOR"] = 10,
			["DREAM"] = 11,
			["NEUTRAL"] = 12,
			["WHIZBANG"] = 13,
			["DEMONHUNTER"] = 14
		});
		ConvertEnumTag(dictionary, "FACTION", new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
		{
			["HORDE"] = 1,
			["ALLIANCE"] = 2,
			["NEUTRAL"] = 3
		});
		ConvertEnumTag(dictionary, "RARITY", new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
		{
			["COMMON"] = 1,
			["FREE"] = 2,
			["RARE"] = 3,
			["EPIC"] = 4,
			["LEGENDARY"] = 5
		});
		return dictionary;
	}

	private static void ConvertEnumTag(Dictionary<string, object> entity, string tag, IReadOnlyDictionary<string, int> values)
	{
		if (entity.TryGetValue(tag, out object value) && value is string key && values.TryGetValue(key, out var value2))
		{
			entity[tag] = value2;
		}
	}

	private static Dictionary<string, object> MergeStateEntity(BattlegroundsEntity stateEntity, Dictionary<string, object>? powerEntity)
	{
		Dictionary<string, object> dictionary = ((powerEntity == null) ? new Dictionary<string, object>(StringComparer.Ordinal) : new Dictionary<string, object>(powerEntity, StringComparer.Ordinal));
		dictionary.TryAdd("ENTITY_ID", ParseId(stateEntity.EntityId));
		AddStringWhenMissing(dictionary, "CARD_ID", stateEntity.CardId);
		AddStringWhenMissing(dictionary, "ENTITY_NAME", stateEntity.Name);
		dictionary.TryAdd("ATK", stateEntity.Attack);
		dictionary.TryAdd("HEALTH", stateEntity.Health);
		dictionary.TryAdd("COST", stateEntity.Cost);
		if (stateEntity.TavernTier > 0)
		{
			dictionary.TryAdd("TECH_LEVEL", stateEntity.TavernTier);
		}
		dictionary.TryAdd("ZONE_POSITION", ReadEntityTagInt(stateEntity, "unity.zonePos"));
		dictionary["IS_SPELL"] = stateEntity.IsSpell;
		if (stateEntity.IsGolden)
		{
			dictionary["PREMIUM"] = 1;
		}
		foreach (var (key, text3) in stateEntity.Tags.Where((KeyValuePair<string, string> pair) => !pair.Key.StartsWith("unity.", StringComparison.OrdinalIgnoreCase) && !pair.Key.Equals("source", StringComparison.OrdinalIgnoreCase)))
		{
			dictionary.TryAdd(key, int.TryParse(text3, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? ((object)result) : text3);
		}
		int[] array = ReadEntityIdList(stateEntity, "unity.validTargetEntityIds");
		if (array.Length != 0)
		{
			dictionary["power_targets"] = array;
		}
		return dictionary;
	}

	private static Dictionary<string, object>[] MergeStateEntitiesInPowerOrder(IReadOnlyList<BattlegroundsEntity> stateEntities, IReadOnlyList<Dictionary<string, object>> powerEntities)
	{
		Dictionary<int, int> powerOrder = (from item in powerEntities.Select((Dictionary<string, object> entity, int index) => (EntityId: ReadInt(entity, "ENTITY_ID"), Index: index))
			where item.EntityId > 0
			group item by item.EntityId).ToDictionary((IGrouping<int, (int EntityId, int Index)> group) => group.Key, (IGrouping<int, (int EntityId, int Index)> group) => group.First().Index);
		return (from item in stateEntities.Select((BattlegroundsEntity entity, int index) => new
			{
				Entity = entity,
				StateIndex = index,
				PowerIndex = powerOrder.GetValueOrDefault(ParseId(entity.EntityId), int.MaxValue)
			})
			orderby item.PowerIndex, item.StateIndex
			select MergeStateEntity(item.Entity, FindById(powerEntities, ParseId(item.Entity.EntityId)))).ToArray();
	}

	private static void AddStringWhenMissing(Dictionary<string, object> entity, string tag, string value)
	{
		if (!string.IsNullOrWhiteSpace(value) && (!entity.TryGetValue(tag, out object value2) || string.IsNullOrWhiteSpace(Convert.ToString(value2, CultureInfo.InvariantCulture))))
		{
			entity[tag] = value;
		}
	}

	private static Dictionary<string, object?> ProjectScriptData(Dictionary<string, object>? entity)
	{
		if (entity != null)
		{
			return entity.Where((KeyValuePair<string, object> pair) =>
			{
				string key = pair.Key;
				return (key == "TAG_SCRIPT_DATA_NUM_1" || key == "TAG_SCRIPT_DATA_NUM_2") ? true : false;
			}).ToDictionary((KeyValuePair<string, object> pair) => pair.Key, (KeyValuePair<string, object> pair) => pair.Value, StringComparer.Ordinal);
		}
		return new Dictionary<string, object>();
	}

	private static Dictionary<string, object>[] FindControlEntity(BattlegroundsGameState state, IReadOnlyList<Dictionary<string, object>> entities, string name)
	{
		int id = ReadStateInt(state, "unity." + name + "EntityId", 0);
		Dictionary<string, object> dictionary = FindById(entities, id);
		if (dictionary != null)
		{
			return new Dictionary<string, object>[1] { ProjectRawBoxEntity(dictionary) };
		}
		return Array.Empty<Dictionary<string, object>>();
	}

	private static Dictionary<string, object>[] ProjectDarkGiftDiscovery(BattlegroundsGameState state, IReadOnlyList<Dictionary<string, object>> entities, int localController)
	{
		Dictionary<string, object>[] array = FindControlEntity(state, entities, "darkGift");
		if (array.Length != 0)
		{
			return array;
		}
		return SelectEntities(entities, (Dictionary<string, object> entity) => ReadInt(entity, "CONTROLLER") == localController && ReadString(entity, "ZONE").Equals("PLAY", StringComparison.OrdinalIgnoreCase) && ReadString(entity, "CARDTYPE").Equals("GAME_MODE_BUTTON", StringComparison.OrdinalIgnoreCase) && ReadString(entity, "CARD_ID").Contains("DarkGift", StringComparison.OrdinalIgnoreCase)).Select(ProjectRawBoxEntity).ToArray();
	}

	private static JsonElement BuildReference(int entityId, BattlegroundsEntity? entity, string? rawCardId = null)
	{
		if (entityId <= 0 && (object)entity == null && string.IsNullOrWhiteSpace(rawCardId))
		{
			return default;
		}
		return JsonSerializer.SerializeToElement(new Dictionary<string, object>
		{
			["ENTITY_ID"] = ((entityId > 0) ? entityId : (((object)entity != null) ? ParseId(entity.EntityId) : 0)),
			["CARD_ID"] = entity?.CardId ?? rawCardId,
			["ZONE_POSITION"] = (((object)entity != null) ? ReadEntityTagInt(entity, "unity.zonePos") : 0)
		}, JsonOptions);
	}

	private static JsonElement FirstDefined(JsonElement first, JsonElement second)
	{
		JsonValueKind valueKind = first.ValueKind;
		if ((valueKind == JsonValueKind.Undefined || valueKind == JsonValueKind.Null) ? true : false)
		{
			return second;
		}
		return first;
	}

	private static JsonElement ReadSecondaryTarget(ZqAction item, BattlegroundsGameState state)
	{
		string[] array = new string[5] { "power_target", "target_card", "target_entity_id", "opp_target", "selected_target" };
		foreach (string key in array)
		{
			if (item.ExtensionData.TryGetValue(key, out var value))
			{
				int num = ReadRawEntityId(value);
				if (num > 0)
				{
					return BuildReference(num, FindStateEntity(state, num));
				}
			}
		}
		return default;
	}

	private static JsonElement ResolveRecommendedTarget(ZqAction item, string actionName, BattlegroundsEntity? source, BattlegroundsGameState state, IReadOnlyDictionary<string, object?>? nativeOptions)
	{
		JsonElement jsonElement = ReadSecondaryTarget(item, state);
		int subOptionEntityId = ReadRawEntityId(item.ExtensionData.GetValueOrDefault("sub_option"));
		if (subOptionEntityId <= 0)
		{
			return FirstDefined(jsonElement, ResolveExactRequiredTarget(actionName, source, state));
		}
		if (((nativeOptions != null) ? nativeOptions.GetValueOrDefault(actionName) : null) is IReadOnlyDictionary<string, object> readOnlyDictionary)
		{
			int sourceEntityId = ReadRawEntityId(item.Target);
			IReadOnlyDictionary<string, object> readOnlyDictionary3;
			if (ReadInt(readOnlyDictionary, "ENTITY_ID") != sourceEntityId)
			{
				Dictionary<string, object>[] obj = readOnlyDictionary.GetValueOrDefault("targets") as Dictionary<string, object>[];
				IReadOnlyDictionary<string, object> readOnlyDictionary2 = ((obj != null) ? obj.FirstOrDefault((Dictionary<string, object> candidate) => ReadInt(candidate, "ENTITY_ID") == sourceEntityId) : null);
				readOnlyDictionary3 = readOnlyDictionary2;
			}
			else
			{
				readOnlyDictionary3 = readOnlyDictionary;
			}
			Dictionary<string, object>[] obj2 = readOnlyDictionary3?.GetValueOrDefault("sub_options") as Dictionary<string, object>[];
			Dictionary<string, object> dictionary = ((obj2 != null) ? obj2.FirstOrDefault((Dictionary<string, object> candidate) => ReadInt(candidate, "ENTITY_ID") == subOptionEntityId) : null);
			if (dictionary != null && (!dictionary.TryGetValue("power_targets", out var value) || (value is int[] array && array.Length == 0)))
			{
				return default;
			}
		}
		return jsonElement;
	}

	private static JsonElement ResolveExactRequiredTarget(string actionName, BattlegroundsEntity? source, BattlegroundsGameState state)
	{
		bool flag = (object)source == null;
		if (!flag)
		{
			bool flag2;
			switch (actionName)
			{
			case "play":
			case "special":
			case "activate":
				flag2 = true;
				break;
			default:
				flag2 = false;
				break;
			}
			flag = !flag2;
		}
		if (flag)
		{
			return default;
		}
		if (source.Tags.TryGetValue("unity.requiresTarget", out string value) && bool.TryParse(value, out var result) && !result)
		{
			return default;
		}
		int num = ReadEntityIdList(source, "unity.validTargetEntityIds").FirstOrDefault();
		if (num <= 0)
		{
			return default;
		}
		return BuildReference(num, FindStateEntity(state, num));
	}

	private static BattlegroundsEntity? FindStateEntity(BattlegroundsGameState state, int id)
	{
		return state.Board.Concat(state.Hand).Concat(state.Shop).Concat(state.DiscoverOptions)
			.FirstOrDefault((BattlegroundsEntity entity) => ParseId(entity.EntityId) == id);
	}

	private static int ReadRawEntityId(JsonElement value)
	{
		if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var value2))
		{
			return value2;
		}
		if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value2))
		{
			return value2;
		}
		if (value.ValueKind == JsonValueKind.Object)
		{
			string[] array = new string[4] { "ENTITY_ID", "entity_id", "target", "id" };
			foreach (string propertyName in array)
			{
				if (value.TryGetProperty(propertyName, out var value3))
				{
					int num = ReadRawEntityId(value3);
					if (num > 0)
					{
						return num;
					}
				}
			}
		}
		return 0;
	}

	private static Dictionary<string, object>? FindById(IReadOnlyList<Dictionary<string, object>> entities, int id)
	{
		if (id > 0)
		{
			return entities.FirstOrDefault((Dictionary<string, object> entity) => ReadInt(entity, "ENTITY_ID") == id);
		}
		return null;
	}

	private static Dictionary<string, object>? FindEntity(IEnumerable<Dictionary<string, object>> entities, Func<Dictionary<string, object>, bool> predicate)
	{
		return entities.FirstOrDefault(predicate);
	}

	private static Dictionary<string, object>[] SelectEntities(IEnumerable<Dictionary<string, object>> entities, Func<Dictionary<string, object>, bool> predicate)
	{
		return entities.Where(predicate).ToArray();
	}

	private static int ReadStateInt(BattlegroundsGameState state, string key, int fallback)
	{
		if (!state.Tags.TryGetValue(key, out string value) || !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
		{
			return fallback;
		}
		return result;
	}

	private static double ReadStateDouble(BattlegroundsGameState state, string key, double fallback)
	{
		if (!state.Tags.TryGetValue(key, out string value) || !double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result) || !double.IsFinite(result))
		{
			return fallback;
		}
		return result;
	}

	private static int TryReadActionParameterInt(BotAction action, string key, int fallback)
	{
		if (!action.Parameters.TryGetValue(key, out string value) || !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
		{
			return fallback;
		}
		return result;
	}

	private static int ReadEntityTagInt(BattlegroundsEntity entity, string key)
	{
		if (!entity.Tags.TryGetValue(key, out string value) || !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
		{
			return 0;
		}
		return result;
	}

	private static int ReadInt(IReadOnlyDictionary<string, object>? entity, string key)
	{
		if (entity == null || !entity.TryGetValue(key, out object value) || value == null)
		{
			return 0;
		}
		object obj = value;
		if (!(obj is int result))
		{
			if (!(obj is long num))
			{
				if (obj is JsonElement jsonElement)
				{
					JsonElement jsonElement2 = jsonElement;
					if (jsonElement2.TryGetInt32(out var value2))
					{
						return value2;
					}
				}
				if (int.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), out var result2))
				{
					return result2;
				}
				return 0;
			}
			return checked((int)num);
		}
		return result;
	}

	private static string ReadString(IReadOnlyDictionary<string, object>? entity, string key)
	{
		if (entity == null || !entity.TryGetValue(key, out object value))
		{
			return "";
		}
		return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
	}

	private static bool ReadBool(IReadOnlyDictionary<string, object> entity, string key)
	{
		bool flag = entity.TryGetValue(key, out object value);
		if (flag)
		{
			bool flag3;
			if (value is bool flag2)
			{
				flag3 = flag2;
			}
			else
			{
				flag3 = ((!(value is int num)) ? (bool.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), out var result) & result) : (num != 0));
			}
			flag = flag3;
		}
		return flag;
	}

	private static int ParseId(string? text)
	{
		if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
		{
			return 0;
		}
		return result;
	}

	private static object? NullWhenZero(int value)
	{
		if (value != 0)
		{
			return value;
		}
		return null;
	}

	private static byte[] Base64UrlDecode(string value)
	{
		string text = Uri.UnescapeDataString(value).Replace('-', '+').Replace('_', '/');
		text = text.PadRight(text.Length + (4 - text.Length % 4) % 4, '=');
		return Convert.FromBase64String(text);
	}

	private static string NewRequestUuid()
	{
		return $"{DateTime.Now:yyyyMMdd}_{Guid.NewGuid()}";
	}

	internal static bool IsHotStandbyOrdinal(int standbyOrdinal)
	{
		if (standbyOrdinal > 0)
		{
			return standbyOrdinal <= 2;
		}
		return false;
	}

	private void ResetRequestSessionsLocked()
	{
		_requestUuid = NewRequestUuid();
		_hotStandbyRequestUuids.Clear();
		if (_hotStandbySessionsEnabled)
		{
			for (int i = 0; i < 2; i++)
			{
				_hotStandbyRequestUuids.Add(NewRequestUuid());
			}
		}
	}

	private void ResetTypeErrorRecoveryLocked()
	{
		_typeErrorPayloadFingerprint = "";
		_typeErrorCountForPayload = 0;
	}

	private void ResetFreshSessionRecoveryLocked()
	{
		_freshSessionRecoveryPayloadFingerprint = "";
		_freshSessionRecoveryStateFingerprint = "";
		_freshSessionRecoveryRound = 0;
		_freshSessionRecoveryRetryNotBeforeUtc = DateTimeOffset.MinValue;
		_freshSessionRecoveryRetryScheduled = false;
	}

	private void ResetMatchLocked()
	{
		_nativeGoldRecoveryTurn = 0;
		_nativeSentTurn = 0;
		_nativeGoldRecoveryPacket = 0;
		_nativeGoldRecheckPacket = 0;
		_nativeShopBeforeRecovery = null;
		_nativeCountdownStation = null;
		_nativeInitialTurn = 0;
		_nativeInitialEpoch = "";
		_nativeInitialPlayers = null;
		_nativeRatingsEpoch = "";
		_nativeRatings.Clear();
		_selectedOptions.Clear();
		_selectedOptions.Enqueue("end_turn");
		_selectedOptions.Enqueue("end_turn");
		_selectedOptions.Enqueue("end_turn");
		_selectedOptionsTurn = 0;
		_heroHealthHistory.Clear();
		_heroHealthHistory.Enqueue(30);
		_heroHealthHistory.Enqueue(30);
		_heroHealthHistory.Enqueue(30);
		_healthHistoryTurn = 0;
		_duosInitialHealthObserved = false;
		_currentTurnHealthHistory = new int[3] { 30, 30, 30 };
		ResetRequestSessionsLocked();
		_lastRequestFingerprint = "";
		_deferredRequestFingerprint = "";
		_postRefreshConfirmationRevision = 0L;
		_lastRequest = null;
		_lastCompletedPayloadFingerprint = "";
		_lastCompletedRead = null;
		_lastCompletedExpectedTurn = 0;
		_loggedRaceFallback = false;
		_openingProfileReloaded = false;
		_initialPlayerStates = null;
		_initialPlayerStatesTurn = 0;
		ClearExecutedActionSynchronizationLocked();
		_lastSuccessfulShopToggleTurn = 0;
		_stableRecruitShopTurn = 0;
		_lastStableShopMinionCount = 0;
		_minimumShopMinionCountAfterRefresh = 0;
		_postRefreshStartingOptionsPacketId = 0;
		_postRefreshShopMutationPending = false;
		ClearPostRefreshCandidateLocked();
		_lastRearrangementRequestTurn = 0;
		_acceptedBinding = null;
		_sameSceneBoxFallbackBinding = null;
		_confirmedRearrangementContinuationKey = "";
		_pipelineContinuationEligible = false;
		_lastReadUsedPipelineContinuation = false;
		ResetTypeErrorRecoveryLocked();
		ResetFreshSessionRecoveryLocked();
		_opponentTrackingTurn = 0;
		_currentOpponentPlayerId = 0;
		_lastOpponentPlayerId = 0;
		_lastObservedCombatSequence = 0L;
		_lastObservedCombatLineupCount = 0;
		_observedOpponentStates.Clear();
	}

	public async ValueTask DisposeAsync()
	{
		IDisposable boxPredictorExchangeTap;
		lock (_sync)
		{
			boxPredictorExchangeTap = _boxPredictorExchangeTap;
			_boxPredictorExchangeTap = null;
			_boxPredictorExchanges.Clear();
		}
		boxPredictorExchangeTap?.Dispose();
		if (_native == null)
		{
			await _tracker.DisposeAsync().ConfigureAwait(continueOnCapturedContext: false);
		}
		else
		{
			_httpClient.CancelPendingRequests();
			Task lastRequest;
			lock (_sync)
			{
				lastRequest = _lastRequest;
			}
			if (lastRequest != null)
			{
				try
				{
					await lastRequest.ConfigureAwait(continueOnCapturedContext: false);
				}
				catch (Exception ex) when (!HsAuto.Core.Monitoring.MemoryFailure.Is(ex))
				{
				}
			}
			await _native.DisposeAsync().ConfigureAwait(continueOnCapturedContext: false);
		}
		_httpClient.Dispose();
		_requestGate.Dispose();
	}

	internal static Dictionary<string, object?> ProjectNativeTeammate(NativeBattlegroundsTeammate teammate, Func<string, int, string> enumName)
	{
		return new Dictionary<string, object>
		{
			["GOLD"] = teammate.Gold,
			["MAX_GOLD"] = teammate.MaxGold,
			["REFRESH_COST"] = teammate.RefreshCost,
			["TAVERN_TIER_COST"] = teammate.TavernTierCost,
			["PLAYER"] = Tags(teammate.PlayerTags),
			["HERO"] = Card(teammate.Hero),
			["HERO_POWERS"] = teammate.HeroPowers.Select(Card).ToArray(),
			["HAND_CARDS"] = teammate.Hand.Select(Card).ToArray(),
			["LINE_UP"] = teammate.Board.Select(Card).ToArray()
		};
		Dictionary<string, object?> Card(NativeEntity entity)
		{
			Dictionary<string, object?> dictionary = Tags(entity.Tags);
			dictionary["_CARD_ID"] = entity.CardId;
			return dictionary;
		}
		Dictionary<string, object?> Tags(IReadOnlyDictionary<int, int> tags)
		{
			Dictionary<string, object> dictionary = new Dictionary<string, object>();
			foreach (var (tag, num3) in tags)
			{
				string text = BattlegroundsDuosProtocolTags.Name(tag, enumName);
				string text2 = text switch
				{
					"CARDTYPE" => "TAG_CARDTYPE", 
					"CLASS" => "TAG_CLASS", 
					"CARDRACE" => "TAG_RACE", 
					"RARITY" => "TAG_RARITY", 
					"ZONE" => "TAG_ZONE", 
					"FACTION" => "TAG_FACTION", 
					_ => null, 
				};
				Dictionary<string, object> dictionary2 = dictionary;
				string key = text;
				object value;
				if (text == "CARDRACE" && num3 == 20)
				{
					value = "PET";
				}
				else
				{
					value = ((text2 == null) ? ((object)num3) : enumName(text2, num3));
				}
				dictionary2[key] = value;
			}
			return dictionary;
		}
	}

	private void RememberCountdownOrderLocked(BattlegroundsGameState state, IReadOnlyList<NeteaseBoxBattlegroundsRearrangeObservation> observations)
	{
		Ai3BattlegroundsStateSource native = _native;
		if (native == null || native.IncludesDuos)
		{
			return;
		}
		NeteaseBoxBattlegroundsRearrangeObservation station = observations.FirstOrDefault();
		if ((object)station == null)
		{
			return;
		}
		IReadOnlyList<int> entityOrder = station.EntityOrder;
		if (entityOrder == null || entityOrder.Count <= 1)
		{
			return;
		}
		int[] array = state.Board.Select((BattlegroundsEntity c) => ParseId(c.EntityId)).ToArray();
		if (station.EntityOrder.All(((IEnumerable<int>)array).Contains))
		{
			int[] array2 = station.EntityOrder.Concat(array.Where((int id) => !station.EntityOrder.Contains(id))).ToArray();
			_nativeCountdownStation = new CountdownStation(state.MatchId, state.Turn, station.OptionId, array2, !Enumerable.SequenceEqual(array, array2));
		}
	}

	private void ResumeAfterStationLocked(CountdownStation station)
	{
		_nativeCountdownStation = station with
		{
			Resumed = true
		};
		_lastRequest = null;
		_lastRequestFingerprint = "";
		_lastCompletedPayloadFingerprint = "";
		_lastCompletedRead = null;
		_acceptedBinding = null;
		_confirmedRearrangementContinuationKey = "";
		_pipelineContinuationEligible = false;
	}

	private void RecordNativeStationRequest(BattlegroundsGameState state, int expectedTurn)
	{
		if (_native != null)
		{
			lock (_sync)
			{
				_lastRearrangementRequestTurn = expectedTurn;
			}
			NativeJournal?.Battlegrounds("bg-station-request", new
			{
				Turn = state.Turn,
				Gold = state.Gold,
				RemainingSeconds = ReadStateDouble(state, "unity.turnTimerRemainingSec", -1.0),
				OptionsId = ReadStateInt(state, "unity.optionsPacketId", 0),
				Board = state.Board.Select((BattlegroundsEntity c) => c.EntityId).ToArray()
			});
		}
	}

	internal static bool CanRecoverNativeUnspentGold(BattlegroundsGameState state, NeteaseBoxRecommendation recommendation, bool recoveryStarted)
	{
		if (state.Phase == BattlegroundsPhase.Recruit && (state.Turn + 1) / 2 >= 8 && state.Gold >= (recoveryStarted ? 1 : 3) && !state.IsShopFrozen && state.DiscoverOptions.Count == 0 && ReadStateDouble(state, "unity.turnTimerRemainingSec", -1.0) > 12.0 && ReadStateBool(state, "unity.refreshOptionAvailable") && ReadStateInt(state, "unity.refreshCost", -1) >= 0 && state.Gold >= ReadStateInt(state, "unity.refreshCost", -1))
		{
			return StartsWithEndTurn(recommendation);
		}
		return false;
	}

	internal static bool IsNativeTerminalResponse(IReadOnlyList<ZqAction> raw)
	{
		switch (raw.FirstOrDefault((ZqAction a) =>
		{
			bool flag = a != null && !string.IsNullOrWhiteSpace(a.Option);
			if (flag)
			{
				string text = a.Option.Trim().ToLowerInvariant();
				bool flag2 = ((text == "reroll" || text == "replace") ? true : false);
				flag = !flag2;
			}
			return flag;
		})?.Option.Trim().ToLowerInvariant())
		{
		case "end_turn":
		case "end":
		case "endturn":
		case "pass":
			return true;
		default:
			return false;
		}
	}

	internal static bool IsNativeGoldRecoverySceneCurrent(BattlegroundsGameState execution, BattlegroundsGameState original, BattlegroundsGameState current, double elapsedSeconds)
	{
		int num = ReadStateInt(execution, "unity.refreshCost", -1);
		if (ReadStateDouble(execution, "unity.turnTimerRemainingSec", -1.0) - elapsedSeconds > 12.0 && !execution.IsShopFrozen && !current.IsShopFrozen && !original.IsShopFrozen && !execution.Shop.Any((BattlegroundsEntity c) => bool.TryParse(c.Tags.GetValueOrDefault("unity.frozen"), out var result) & result) && !ReadStateBool(execution, "unity.hasChoicePrompt") && !ReadStateBool(current, "unity.hasChoicePrompt") && current.Phase == BattlegroundsPhase.Recruit && current.Turn % 2 == 1 && current.DiscoverOptions.Count == 0 && current.MatchId == original.MatchId && ReadStateInt(current, "unity.optionsPacketId", 0) > 0 && ReadStateBool(current, "unity.refreshOptionAvailable") && ReadStateBool(execution, "unity.refreshOptionAvailable") && num >= 0 && num <= current.Gold && ReadStateInt(current, "unity.refreshCost", -1) == num && ReadStateInt(original, "unity.refreshCost", -1) == num && IsNativeExecutionSnapshotSynchronized(current, execution, finalStationOnly: false))
		{
			return ComputeFingerprint(current, current.Turn) == ComputeFingerprint(original, original.Turn);
		}
		return false;
	}

	private async Task<IReadOnlyList<ZqAction>?> RecheckNativeEndTurnAsync(NeteaseDirectRequestProfile profile, BattlegroundsGameState state, BattlegroundsGameState original, NeteaseDirectBattlegroundsRequestBinding binding, byte[] json, byte[] compressed, long started, CancellationToken budget, CancellationToken cancellationToken)
	{
		if (!Current())
		{
			return null;
		}
		_nativeGoldRecheckPacket = binding.OptionsPacketId;
		NativeJournal?.Battlegrounds("bg-gold-recheck", new
		{
			Turn = state.Turn,
			Gold = state.Gold,
			OptionsId = binding.OptionsPacketId,
			PayloadFingerprint = binding.PayloadFingerprint
		});
		Log?.Invoke($"超强AI3.0 第 {binding.PredictorTurn} 回合尚有 {state.Gold} 枚铸币，推荐结束回合，按同一局面再请求一次。");
		ZqPredictResponse zqPredictResponse;
		try
		{
			zqPredictResponse = await ExecutePrimaryTransportAttemptAsync((CancellationToken token) => PostEncryptedAsync<ZqPredictResponse>(profile, "/hs/predict/zq_substep", json, compressed, token), budget).ConfigureAwait(continueOnCapturedContext: false);
		}
		catch (Exception ex) when (((ex is HttpRequestException || ex is OperationCanceledException)) && !cancellationToken.IsCancellationRequested && !(ex is NeteaseDirectAuthenticationException) && !HsAuto.Core.Monitoring.MemoryFailure.Is(ex))
		{
			Log?.Invoke("超强AI3.0 二次推荐未收到有效响应，取消本次兜底刷新。");
			return null;
		}
		cancellationToken.ThrowIfCancellationRequested();
		if (zqPredictResponse?.Status == true)
		{
			ZqPredictResult? result = zqPredictResponse.Result;
			if ((object)result != null && result.Status == 200)
			{
				IReadOnlyList<ZqAction> rec = zqPredictResponse.Result.Rec;
				if (rec != null && rec.Count > 0)
				{
					if (!Current())
					{
						return null;
					}
					Log?.Invoke($"超强AI3.0 二次推荐首步为 {rec[0]?.Option ?? ""}，选项包 #{binding.OptionsPacketId}。");
					return rec;
				}
			}
		}
		ThrowIfAuthenticationFailure(zqPredictResponse?.Msg ?? "", zqPredictResponse?.Ret ?? 0);
		Log?.Invoke("超强AI3.0 二次推荐无有效动作，取消本次兜底刷新。");
		return null;
		bool Current()
		{
			if (IsBindingCurrent(binding, out string _))
			{
				return IsNativeGoldRecoverySceneCurrent(state, original, _native.GetSnapshot().State, Stopwatch.GetElapsedTime(started).TotalSeconds);
			}
			return false;
		}
	}

	private NeteaseBoxRecommendation RecoverNativeUnspentGold(BattlegroundsGameState state, NeteaseBoxRecommendation recommendation, int expectedTurn)
	{
		int num = ReadStateInt(state, "unity.optionsPacketId", 0);
		if (!CanRecoverNativeUnspentGold(state, recommendation, _nativeGoldRecoveryTurn == expectedTurn) || num <= 0 || num == _nativeGoldRecoveryPacket)
		{
			return recommendation;
		}
		_nativeGoldRecoveryTurn = expectedTurn;
		_nativeGoldRecoveryPacket = num;
		NativeJournal?.Battlegrounds("bg-optimization", new
		{
			Reason = "premature-end-turn-with-gold",
			Turn = state.Turn,
			Gold = state.Gold,
			OptionsId = num,
			RemainingSeconds = ReadStateDouble(state, "unity.turnTimerRemainingSec", -1.0),
			RefreshCost = ReadStateInt(state, "unity.refreshCost", -1),
			Original = recommendation.Data.Select((NeteaseBoxRecommendedAction a) => a.ActionName).ToArray(),
			Replacement = "refresh"
		});
		Log?.Invoke($"超强AI3.0 后期推荐过早结束，尚有 {state.Gold} 枚铸币，按当前合法选项刷新一次，再请求新局面推荐。");
		return recommendation with
		{
			Data = new _003C_003Ez__ReadOnlySingleElementList<NeteaseBoxRecommendedAction>(new NeteaseBoxRecommendedAction
			{
				ActionName = "refresh"
			})
		};
	}

	private async Task<(Dictionary<string, object?> Request, BattlegroundsGameState State)> BuildNativeRequestAsync(BattlegroundsGameState executionState, int expectedTurn, NeteaseDirectRequestProfile profile, bool finalStationOnly, CancellationToken token)
	{
		var (state, snapshot, frame) = _native.GetSnapshot(finalStationOnly);
		if (!IsNativeExecutionSnapshotSynchronized(state, executionState, finalStationOnly))
		{
			throw new NeteaseSnapshotRefreshRequiredException("超强AI3.0 原生局面与执行器尚未同步，撤销旧请求。");
		}
		if (finalStationOnly && (!state.Hand.Select((BattlegroundsEntity e) => e.EntityId).ToHashSet().SetEquals(executionState.Hand.Select((BattlegroundsEntity e) => e.EntityId)) || !state.Shop.Select((BattlegroundsEntity e) => e.EntityId).ToHashSet().SetEquals(executionState.Shop.Select((BattlegroundsEntity e) => e.EntityId))))
		{
			NativeJournal?.Battlegrounds("bg-station-nonboard-transition", new
			{
				Turn = state.Turn,
				Gold = state.Gold,
				OptionsId = ReadStateInt(state, "unity.optionsPacketId", 0),
				NativeHand = state.Hand.Select((BattlegroundsEntity e) => e.EntityId).ToArray(),
				ExecutionHand = executionState.Hand.Select((BattlegroundsEntity e) => e.EntityId).ToArray(),
				NativeShop = state.Shop.Select((BattlegroundsEntity e) => e.EntityId).ToArray(),
				ExecutionShop = executionState.Shop.Select((BattlegroundsEntity e) => e.EntityId).ToArray()
			});
		}
		if (IsHeroChoice(state, snapshot))
		{
			if (frame.RerollBalance < 0 || frame.Rating < 0 || frame.Identities.Length < 8)
			{
				throw new NeteaseSnapshotRefreshRequiredException("超强AI3.0 等待本账号重选余额、评分及参赛玩家。");
			}
			if (_nativeRatingsEpoch != frame.Inputs.Epoch)
			{
				_nativeRatings = await ReadNativeOpponentRatingsAsync(frame, snapshot.LocalPlayerId, profile, token).ConfigureAwait(continueOnCapturedContext: false);
				_nativeRatingsEpoch = frame.Inputs.Epoch;
			}
		}
		Dictionary<string, object> item = BuildNativeProjectedRequest(state, expectedTurn, snapshot, frame, profile);
		NativeJournal?.Battlegrounds("bg-request-native", new
		{
			Frame = frame,
			StateRevision = snapshot.StateRevision,
			FinalStationOnly = finalStationOnly
		});
		return (Request: item, State: state);
	}

	internal static bool IsNativeExecutionSnapshotSynchronized(BattlegroundsGameState native, BattlegroundsGameState execution, bool finalStationOnly)
	{
		bool flag = finalStationOnly && native.Phase == BattlegroundsPhase.Recruit && native.DiscoverOptions.Count == 0 && execution.DiscoverOptions.Count == 0 && ReadStateInt(native, "unity.optionsPacketId", 0) > 0;
		if (native.Turn == execution.Turn && native.Phase == execution.Phase && ReadStateInt(native, "unity.optionsPacketId", 0) == ReadStateInt(execution, "unity.optionsPacketId", 0) && native.Gold == execution.Gold && native.Board.Select((BattlegroundsEntity e) => e.EntityId).ToHashSet().SetEquals(execution.Board.Select((BattlegroundsEntity e) => e.EntityId)))
		{
			if (!flag)
			{
				if (native.Shop.Select((BattlegroundsEntity e) => e.EntityId).ToHashSet().SetEquals(execution.Shop.Select((BattlegroundsEntity e) => e.EntityId)))
				{
					return native.Hand.Select((BattlegroundsEntity e) => e.EntityId).ToHashSet().SetEquals(execution.Hand.Select((BattlegroundsEntity e) => e.EntityId));
				}
				return false;
			}
			return true;
		}
		return false;
	}

	internal Dictionary<string, object?> BuildNativeProjectedRequest(BattlegroundsGameState state, int expectedTurn, NeteaseBattlegroundsPowerSnapshot snapshot, NativeBattlegroundsFrame frame, NeteaseDirectRequestProfile profile)
	{
		if (_nativeCardRuntimeEpoch != frame.Inputs.Epoch)
		{
			_nativeCardRuntimeEpoch = frame.Inputs.Epoch;
			_nativeCardRuntime.Clear();
			_nativeRuntimeCardIds.Clear();
			_nativeTransformedCardIds.Clear();
			_nativeOptionCosts.Clear();
			_nativeInitialHero = null;
		}
		if ((object)frame.Inputs.Options == null)
		{
			Ai3BattlegroundsStateSource? native = _native;
			if (native == null || !native.IncludesDuos)
			{
				goto IL_00d1;
			}
		}
		object value = _sync;
		bool lockTaken = false;
		try
		{
			Monitor.Enter(value, ref lockTaken);
			EnsureSelectedOptionTurnLocked(expectedTurn);
		}
		finally
		{
			if (lockTaken)
			{
				Monitor.Exit(value);
			}
		}
		goto IL_00d1;
		IL_00d1:
		HashSet<int> namedInputs = (frame.Inputs.Options?.Options ?? Array.Empty<NativeOption>()).Where((NativeOption o) => o.Main.Error == 0).SelectMany((NativeOption o) => from s in o.Subs.Prepend(o.Main)
			where s.Error == 0
			select s).SelectMany((NativeSubOption s) => (from t in s.Targets
			where t.Error == 0
			select t.Id).Append(s.EntityId))
			.Concat(frame.Inputs.Choices.SelectMany((NativeChoice c) => c.Entities))
			.Where((int key8) =>
			{
				Ai3BattlegroundsStateSource? native2 = _native;
				return (native2 != null && native2.IncludesDuos) || snapshot.OptionEntityNames == null || snapshot.OptionEntityNames.ContainsKey(key8);
			})
			.ToHashSet();
		foreach (int id in namedInputs)
		{
			if (frame.Names.TryGetValue(id, out string value2) && !string.IsNullOrWhiteSpace(value2) && !value2.StartsWith("UNKNOWN ENTITY", StringComparison.Ordinal))
			{
				_nativeCardRuntime[id] = (value2, _nativeCardRuntime.GetValueOrDefault(id).Targets ?? "", frame.Entities.FirstOrDefault((NativeEntity e) => e.Id == id)?.CardId ?? "");
			}
		}
		if (_nativeCardRuntime.Count > 20000)
		{
			throw new InvalidDataException("超强AI3.0 实体运行记录超出边界。");
		}
		state = state with
		{
			Board = state.Board.Select(WithRuntime).ToArray(),
			Hand = state.Hand.Select(WithRuntime).ToArray(),
			Shop = state.Shop.Select(WithRuntime).ToArray()
		};
		if (snapshot.CombatSnapshotReady && snapshot.CombatSequence > _lastObservedCombatSequence)
		{
			CaptureFrozenOpponentState(snapshot.InitialCombatOpponentLineup ?? Array.Empty<Dictionary<string, object>>(), snapshot.InitialCombatOpponentEntities, snapshot.CombatOpponentPlayerId, snapshot.CombatRound);
			_lastObservedCombatSequence = snapshot.CombatSequence;
		}
		Dictionary<string, object> dictionary = BuildRequest(state, expectedTurn, snapshot, profile);
		if (dictionary.GetValueOrDefault("mulligan") is Dictionary<string, object> dictionary2)
		{
			Dictionary<string, object> dictionary3 = (Dictionary<string, object>)((object[])dictionary2["states"])[0];
			dictionary3["reroll_coins"] = frame.RerollBalance;
			ApplyNativeEntityOrder((Dictionary<string, object>)dictionary3["entities"], snapshot);
			dictionary["players"] = ProjectNativeHeroPlayers(frame.Identities, _nativeRatings, snapshot.LocalPlayerId, snapshot.BattleTag);
			return dictionary;
		}
		Dictionary<string, object> dictionary4 = (Dictionary<string, object>)((object[])dictionary["turns"])[0];
		Dictionary<string, object> dictionary5 = (Dictionary<string, object>)dictionary4["turn"];
		Dictionary<string, object> dictionary6 = ((Dictionary<string, object>[])dictionary4["actions"])[0];
		if ((object)state.Duos != null)
		{
			BattlegroundsDuosState duos = frame.Duos;
			if ((object)duos == null || !duos.Ready || (object)frame.Teammate == null || _native == null)
			{
				throw new NeteaseSnapshotRefreshRequiredException("AI3.0双人等待本局队友原生局面，撤销旧请求。");
			}
			dictionary6["teammate_state"] = ProjectNativeTeammate(frame.Teammate, _native.EnumName);
		}
		Dictionary<string, object> dictionary7 = (Dictionary<string, object>)dictionary6["state"];
		Dictionary<string, object>[] array = snapshot.Entities.Select(NormalizePowerEntity).ToArray();
		int num;
		if (dictionary7.GetValueOrDefault("TRINKETS") is Dictionary<string, object>[] array2)
		{
			Dictionary<string, object>[] array3 = array2;
			for (num = 0; num < array3.Length; num++)
			{
				array3[num].Remove("TAG_SCRIPT_DATA_NUM_3");
			}
		}
		if (_nativeInitialHero == null)
		{
			_nativeInitialHero = BuildNativeInitialHero((Dictionary<string, object>)dictionary["hero"], array, snapshot.LocalController);
		}
		dictionary["hero"] = new Dictionary<string, object>(_nativeInitialHero);
		ApplyNativeHeroPowerOptions(dictionary7, dictionary6.GetValueOrDefault("options") as Dictionary<string, object>, frame, snapshot.LocalController, snapshot.OptionCardIds);
		if (dictionary6.GetValueOrDefault("options") is Dictionary<string, object> dictionary8)
		{
			value = dictionary8.GetValueOrDefault("sell");
			Dictionary<string, object?> sell = value as Dictionary<string, object>;
			if (sell != null)
			{
				NativeOption nativeOption = frame.Inputs.Options?.Options.FirstOrDefault((NativeOption o) => o.Main.EntityId == Convert.ToInt32(sell["ENTITY_ID"]));
				if ((object)nativeOption != null)
				{
					sell["targets"] = (from t in nativeOption.Main.Targets
						where t.Error == 0
						select t.Id).ToArray();
				}
			}
		}
		ApplyNativeHeroPowerState(dictionary7, array, snapshot.LocalController, _native?.IncludesDuos ?? false);
		if (dictionary7.GetValueOrDefault("HERO_POWER") == null && string.IsNullOrEmpty(Convert.ToString(dictionary5.GetValueOrDefault("HERO_POWER"))))
		{
			dictionary5["HERO_POWER"] = null;
		}
		dictionary5["HERO_NUM"] = array.Count((Dictionary<string, object> e) =>
		{
			if (ReadString(e, "CARDTYPE") == "HERO")
			{
				int num5 = ReadInt(e, "PLAYER_ID");
				if (num5 >= 1 && num5 <= 8)
				{
					if (e.ContainsKey("HEALTH"))
					{
						return ReadInt(e, "HEALTH") - Math.Max(0, ReadInt(e, "DAMAGE")) > 0;
					}
					return true;
				}
			}
			return false;
		});
		string[] array4;
		if ((object)frame.Inputs.Options != null)
		{
			Dictionary<string, object> dictionary9 = dictionary7;
			object? value4;
			if (state.Tags.TryGetValue("native.buyCost", out string value3))
			{
				value4 = ((int.TryParse(value3, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) && result >= 0) ? ((object)result) : null);
			}
			else
			{
				value4 = _nativeOptionCosts.GetValueOrDefault("BUY_COST");
			}
			dictionary9["BUY_COST"] = value4;
			if (!frame.Entities.Any((NativeEntity e) => e.CardId.StartsWith("TB_BaconShopTechUp", StringComparison.Ordinal)))
			{
				Dictionary<string, object> dictionary10 = (from e in array
					where ReadInt(e, "CONTROLLER") == snapshot.LocalController && ReadString(e, "CARD_ID").StartsWith("TB_BaconShopTechUp", StringComparison.Ordinal) && e.ContainsKey("COST")
					orderby ReadInt(e, "ENTITY_ID") descending
					select e).FirstOrDefault();
				if (dictionary10 != null)
				{
					dictionary7["TECH_UP_COST"] = ReadInt(dictionary10, "COST");
				}
			}
			array4 = new string[3] { "TECH_UP_COST", "REFRESH_COST", "BUY_COST" };
			for (num = 0; num < array4.Length; num++)
			{
				string key = array4[num];
				_nativeOptionCosts[key] = dictionary7.GetValueOrDefault(key);
			}
		}
		else
		{
			array4 = new string[3] { "TECH_UP_COST", "REFRESH_COST", "BUY_COST" };
			for (num = 0; num < array4.Length; num++)
			{
				string key2 = array4[num];
				dictionary7[key2] = _nativeOptionCosts.GetValueOrDefault(key2);
			}
		}
		Dictionary<string, object> dictionary11 = (from e in array
			where ReadInt(e, "CONTROLLER") == snapshot.LocalController && ReadString(e, "CARD_ID") == "TB_BaconShopTechUp06_Button" && e.ContainsKey("COST")
			orderby ReadInt(e, "ENTITY_ID") descending
			select e).FirstOrDefault();
		if (dictionary11 != null)
		{
			value = (_nativeOptionCosts["TECH_UP_COST"] = (dictionary7["TECH_UP_COST"] = ReadInt(dictionary11, "COST")));
		}
		Dictionary<string, object> dictionary12 = array.FirstOrDefault((Dictionary<string, object> e) => ReadString(e, "CARDTYPE") == "PLAYER" && ReadInt(e, "CONTROLLER") == snapshot.LocalController);
		dictionary5["RESOURCES"] = Math.Clamp(ReadInt(dictionary12, "RESOURCES") + ReadInt(dictionary12, "TEMP_RESOURCES"), 0, 99);
		if (dictionary12 != null)
		{
			dictionary7.Remove("PLAYER_ENCHANTMENT");
			AddWhenNotEmpty(dictionary7, "PLAYER_ENCHANTMENT", ProjectNativePlayerEnchantments(array, ReadInt(dictionary12, "ENTITY_ID")));
		}
		Dictionary<string, object>[] array5;
		if (snapshot.InitialRecruitTurn == state.Turn)
		{
			IReadOnlyList<Dictionary<string, object>> initialRecruitEntities = snapshot.InitialRecruitEntities;
			if (initialRecruitEntities != null && initialRecruitEntities.Count > 0)
			{
				array5 = snapshot.InitialRecruitEntities.Select(NormalizePowerEntity).ToArray();
				goto IL_0a3b;
			}
		}
		array5 = array;
		goto IL_0a3b;
		IL_0b68:
		Dictionary<string, object>[] array7;
		Dictionary<string, object>[] array6 = (Dictionary<string, object>[])array7;
		Dictionary<string, object> dictionary13 = BuildPlayerStates(array);
		Dictionary<string, object> dictionary14 = BuildRealtimePlayerStates(array, followNativePowerReplacement: true);
		ApplyNativeReplacementHeroUpdates(dictionary13, dictionary14, array, snapshot.HeroTagUpdates);
		Dictionary<string, object> dictionary15;
		string key3;
		foreach (KeyValuePair<string, object> item3 in dictionary15)
		{
			item3.Deconstruct(out key3, out value);
			string key4 = key3;
			if (value is Dictionary<string, object> dictionary16)
			{
				if (dictionary13.GetValueOrDefault(key4) is Dictionary<string, object> dictionary17)
				{
					dictionary16["PLAYER_LEADERBOARD_PLACE"] = dictionary17["PLAYER_LEADERBOARD_PLACE"];
				}
				if (dictionary14.GetValueOrDefault(key4) is Dictionary<string, object> dictionary18)
				{
					dictionary16["HERO_POWER"] = dictionary18["HERO_POWER"];
				}
			}
		}
		ApplyObservedOpponentStates(dictionary15, _observedOpponentStates);
		NativeBattlegroundsLeaderboard[] leaderboard = frame.Leaderboard;
		foreach (NativeBattlegroundsLeaderboard nativeBattlegroundsLeaderboard in leaderboard)
		{
			if (dictionary15.GetValueOrDefault(nativeBattlegroundsLeaderboard.PlayerId.ToString(CultureInfo.InvariantCulture)) is Dictionary<string, object> dictionary19)
			{
				dictionary19["RACE_COUNTS"] = nativeBattlegroundsLeaderboard.Races.ToDictionary((KeyValuePair<int, int> p) => p.Key.ToString(CultureInfo.InvariantCulture), (KeyValuePair<int, int> p) => p.Value);
				dictionary19["HISTORY_DAMAGE"] = nativeBattlegroundsLeaderboard.DamageHistory;
				dictionary19["WIN_STREAK"] = nativeBattlegroundsLeaderboard.WinStreak;
			}
		}
		if (_nativeInitialEpoch != frame.Inputs.Epoch || _nativeInitialTurn != expectedTurn || _nativeInitialPlayers == null)
		{
			if (dictionary15.Count < 8)
			{
				throw new NeteaseSnapshotRefreshRequiredException("超强AI3.0 等待八名玩家的回合初始状态。");
			}
			_nativeInitialEpoch = frame.Inputs.Epoch;
			_nativeInitialTurn = expectedTurn;
			_nativeInitialPlayers = dictionary15;
			dictionary5["PLAYERS_STATE_INIT"] = dictionary15;
			_nativeInitialHeader = new Dictionary<string, object>(dictionary5);
		}
		dictionary4["turn"] = new Dictionary<string, object>(_nativeInitialHeader);
		Dictionary<string, object>[] array8;
		Dictionary<string, object>[] entities = ((_nativeSentTurn != expectedTurn) ? array8 : array6);
		Dictionary<string, object> dictionary20 = BuildRealtimePlayerStates(entities);
		ApplyNativePlayerTiers(dictionary20, entities);
		if (_nativeSentTurn != expectedTurn)
		{
			foreach (KeyValuePair<string, object> nativeInitialPlayer in _nativeInitialPlayers)
			{
				nativeInitialPlayer.Deconstruct(out key3, out value);
				string key5 = key3;
				if (value is Dictionary<string, object> dictionary21 && dictionary20.GetValueOrDefault(key5) is Dictionary<string, object> dictionary22)
				{
					dictionary22["PLAYER_TRIPLES"] = dictionary21["PLAYER_TRIPLES"];
				}
			}
		}
		if (_nativeSentTurn == expectedTurn)
		{
			foreach (NativeEntity item4 in frame.Entities.Where((NativeEntity e) => e.Tags.GetValueOrDefault(202) == 3))
			{
				int valueOrDefault = item4.Tags.GetValueOrDefault(30);
				lockTaken = ((valueOrDefault < 1 || valueOrDefault > 8) ? true : false);
				if (!lockTaken && dictionary20.GetValueOrDefault(valueOrDefault.ToString(CultureInfo.InvariantCulture)) is Dictionary<string, object> dictionary23)
				{
					dictionary23["PLAYER_TECH_LEVEL"] = item4.Tags.GetValueOrDefault(1377);
				}
			}
		}
		int? localTriplesAtOptions = frame.LocalTriplesAtOptions;
		if (localTriplesAtOptions.HasValue)
		{
			int valueOrDefault2 = localTriplesAtOptions.GetValueOrDefault();
			if (dictionary20.GetValueOrDefault(snapshot.LocalPlayerId.ToString(CultureInfo.InvariantCulture)) is Dictionary<string, object> dictionary24)
			{
				dictionary24["PLAYER_TRIPLES"] = valueOrDefault2;
			}
		}
		foreach (KeyValuePair<string, object> item5 in dictionary20)
		{
			item5.Deconstruct(out key3, out value);
			string key6 = key3;
			if (value is Dictionary<string, object> dictionary25 && dictionary14.GetValueOrDefault(key6) is Dictionary<string, object> dictionary26)
			{
				dictionary25["HERO_POWER"] = dictionary26["HERO_POWER"];
			}
		}
		dictionary7["PLAYERS_STATE_REAL_TIME"] = dictionary20;
		Dictionary<string, object>[] array9 = array.Where((Dictionary<string, object> e) => ReadInt(e, "CONTROLLER") == snapshot.LocalController && ReadString(e, "ZONE") == "SECRET").Select(ProjectRawBoxEntity).ToArray();
		if (array9.Length != 0)
		{
			dictionary7["SPECIAL_CARDS_IN_SECRET"] = array9;
		}
		array4 = new string[5] { "MINIONS_LINEUP", "MINIONS_IN_HAND", "MINIONS_OF_BACONSHOP", "SPECIAL_CARDS_OF_BACONSHOP", "SPECIAL_CARDS_IN_HAND" };
		foreach (string key7 in array4)
		{
			if (!(dictionary7.GetValueOrDefault(key7) is Dictionary<string, object>[] array10))
			{
				continue;
			}
			Dictionary<string, object>[] array3 = array10;
			foreach (Dictionary<string, object> dictionary27 in array3)
			{
				Dictionary<string, object> dictionary28 = FindById(array, ReadInt(dictionary27, "ENTITY_ID"));
				if (dictionary28 != null)
				{
					CopyNonZeroTags(dictionary27, dictionary28, NativeBoxCardTags);
					CopyAttachmentCardIds(dictionary27, dictionary28, array);
				}
			}
		}
		if (dictionary6.GetValueOrDefault("choices") is Dictionary<string, object> dictionary29 && dictionary29.GetValueOrDefault("entities") is Dictionary<string, object>[] array11)
		{
			Dictionary<string, object>[] array3 = array11;
			foreach (Dictionary<string, object> dictionary30 in array3)
			{
				int id2 = ReadInt(dictionary30, "ENTITY_ID");
				if (ReadInt(dictionary30, "COST") == 0)
				{
					dictionary30.Remove("COST");
				}
				Dictionary<string, object> dictionary31 = FindById(array, id2);
				if (dictionary31 != null)
				{
					CopyNonZeroTags(dictionary30, dictionary31, NativeBoxCardTags);
					if (ReadInt(dictionary31, "TECH_LEVEL") == 0)
					{
						dictionary30.Remove("TECH_LEVEL");
					}
					if (dictionary31.ContainsKey("BACON_TIMEWARPED"))
					{
						dictionary30.Remove("ZONE_POSITION");
					}
				}
				string[] array12 = (from e in array
					where ReadInt(e, "ATTACHED") == id2 && ReadString(e, "ZONE") == "PLAY"
					select ReadString(e, "CARD_ID") into c
					where c.Length > 0 && c != "TB_BaconShopBadsongE"
					select c).ToArray();
				if (array12.Length != 0)
				{
					dictionary30["ENCHANTMENTS"] = array12;
				}
			}
		}
		ApplyNativeEntityOrder(dictionary7, snapshot);
		if (dictionary6.GetValueOrDefault("options") is Dictionary<string, object> dictionary32)
		{
			(string, string)[] array13 = new (string, string)[2]
			{
				("play", "MINIONS_IN_HAND"),
				("special", "SPECIAL_CARDS_IN_HAND")
			};
			for (int num2 = 0; num2 < array13.Length; num2++)
			{
				(string, string) tuple = array13[num2];
				string item = tuple.Item1;
				string item2 = tuple.Item2;
				if (dictionary32.GetValueOrDefault(item) is Dictionary<string, object> dictionary33 && dictionary33.GetValueOrDefault("targets") is Dictionary<string, object>[] array14 && dictionary7.GetValueOrDefault(item2) is Dictionary<string, object>[] source)
				{
					Dictionary<int, Dictionary<string, object>> targetById = array14.ToDictionary((Dictionary<string, object> t) => ReadInt(t, "ENTITY_ID"));
					Dictionary<string, object>[] array15 = (from key8 in source.Select((Dictionary<string, object> c) => ReadInt(c, "ENTITY_ID")).Where(targetById.ContainsKey)
						select targetById[key8]).ToArray();
					if (array15.Length != array14.Length)
					{
						throw new NeteaseSnapshotRefreshRequiredException("超强AI3.0 选项实体与区域尚未同步。");
					}
					dictionary33["targets"] = array15;
				}
			}
		}
		if (dictionary6.GetValueOrDefault("options") is Dictionary<string, object> dictionary34)
		{
			if (!(dictionary7.GetValueOrDefault("MINIONS_OF_BACONSHOP") is Dictionary<string, object>[] array16) || array16.Length <= 0)
			{
				dictionary34.Remove("rearrange_baconshop");
			}
			ApplyNativeBuyOptionOrder(dictionary34, frame);
			ApplyNativeActivationOption(dictionary34, frame);
			ApplyNativeSubOptions(dictionary34, frame);
		}
		return dictionary;
		IL_0a3b:
		array8 = array5;
		dictionary15 = BuildPlayerStates(array8);
		ApplyNativePlayerTiers(dictionary15, array8);
		if (snapshot.PresentedRecruitTurn == state.Turn)
		{
			IReadOnlyDictionary<int, int> initialPresentedTriples = snapshot.InitialPresentedTriples;
			if (initialPresentedTriples != null)
			{
				foreach (KeyValuePair<int, int> item6 in initialPresentedTriples)
				{
					item6.Deconstruct(out num, out var num2);
					int num3 = num;
					int num4 = num2;
					if (dictionary15.GetValueOrDefault(num3.ToString(CultureInfo.InvariantCulture)) is Dictionary<string, object> dictionary35)
					{
						dictionary35["PLAYER_TRIPLES"] = num4;
					}
				}
			}
		}
		if ((object)frame.Inputs.Options != null && snapshot.OptionsPacketId == frame.Inputs.Options.Id)
		{
			IReadOnlyList<Dictionary<string, object>> initialRecruitEntities = snapshot.OptionsPlayers;
			if (initialRecruitEntities != null && initialRecruitEntities.Count > 0)
			{
				array7 = snapshot.OptionsPlayers.Select(NormalizePowerEntity).ToArray();
				goto IL_0b68;
			}
		}
		array7 = array;
		goto IL_0b68;
		BattlegroundsEntity WithRuntime(BattlegroundsEntity card)
		{
			int id3 = ParseId(card.EntityId);
			(string, string, string) valueOrDefault3 = _nativeCardRuntime.GetValueOrDefault(id3);
			IReadOnlySet<int>? transformedEntityIds = snapshot.TransformedEntityIds;
			if ((transformedEntityIds != null && transformedEntityIds.Contains(id3)) || (_nativeRuntimeCardIds.TryGetValue(id3, out string value5) && value5 != card.CardId))
			{
				_nativeTransformedCardIds.Add(id3);
			}
			_nativeRuntimeCardIds[id3] = card.CardId;
			NativeEntity nativeEntity = frame.Entities.FirstOrDefault((NativeEntity e) => e.Id == id3);
			if (_nativeTransformedCardIds.Contains(id3) && nativeEntity?.CardId != card.CardId)
			{
				throw new NeteaseSnapshotRefreshRequiredException("超强AI3.0 变形卡牌的原生名称尚未同步，撤销旧请求。");
			}
			string text = valueOrDefault3.Item1 ?? snapshot.OptionEntityNames?.GetValueOrDefault(id3) ?? "";
			string text2 = valueOrDefault3.Item3 ?? "";
			if ((namedInputs.Contains(id3) || _nativeTransformedCardIds.Contains(id3)) && nativeEntity?.CardId == card.CardId && frame.Names.TryGetValue(id3, out string value6) && !string.IsNullOrWhiteSpace(value6) && !value6.StartsWith("UNKNOWN ENTITY", StringComparison.Ordinal))
			{
				text = value6;
				text2 = card.CardId;
			}
			if (_nativeTransformedCardIds.Contains(id3) && text2 != card.CardId)
			{
				throw new NeteaseSnapshotRefreshRequiredException("超强AI3.0 变形卡牌的原生名称尚未同步，撤销旧请求。");
			}
			valueOrDefault3 = (((object)frame.Inputs.Options == null) ? (text, valueOrDefault3.Item2 ?? "", text2) : (text, card.Tags.GetValueOrDefault("unity.validTargetEntityIds", ""), text2));
			_nativeCardRuntime[id3] = valueOrDefault3;
			return card with
			{
				Name = text,
				Tags = new Dictionary<string, string>(card.Tags) { ["unity.validTargetEntityIds"] = valueOrDefault3.Item2 ?? "" }
			};
		}
	}

	internal static void ApplyNativeReplacementHeroUpdates(Dictionary<string, object?> ranks, Dictionary<string, object?> powers, IReadOnlyList<Dictionary<string, object>> entities, IReadOnlyDictionary<int, BattlegroundsHeroTagUpdates>? updates)
	{
		if (updates == null || updates.Count == 0)
		{
			return;
		}
		foreach (Dictionary<string, object> entity in entities)
		{
			Dictionary<string, object> hero = entity;
			bool flag = ReadString(hero, "CARDTYPE") != "HERO" || ReadInt(hero, "REPLACEMENT_ENTITY") != 1;
			if (!flag)
			{
				string text = ReadString(hero, "ZONE");
				bool flag2 = ((text == "PLAY" || text == "SETASIDE") ? true : false);
				flag = !flag2;
			}
			if (flag)
			{
				continue;
			}
			int num = ReadInt(hero, "PLAYER_ID");
			Dictionary<string, object> previous = FindById(entities, ReadInt(hero, "COPIED_FROM_ENTITY_ID"));
			if (!updates.TryGetValue(num, out BattlegroundsHeroTagUpdates value) || previous == null || ReadString(previous, "CARDTYPE") != "HERO" || ReadString(previous, "ZONE") != "REMOVEDFROMGAME" || ReadInt(previous, "PLAYER_ID") != num || ReadInt(previous, "CONTROLLER") != ReadInt(hero, "CONTROLLER"))
			{
				continue;
			}
			string key = num.ToString(CultureInfo.InvariantCulture);
			int? rank = value.Rank;
			if (rank.HasValue)
			{
				int valueOrDefault = rank.GetValueOrDefault();
				if (LinkedSource(value.RankSource) && ranks.GetValueOrDefault(key) is Dictionary<string, object> dictionary)
				{
					dictionary["PLAYER_LEADERBOARD_PLACE"] = valueOrDefault;
				}
			}
			rank = value.Power;
			if (rank.HasValue)
			{
				int valueOrDefault2 = rank.GetValueOrDefault();
				if (LinkedSource(value.PowerSource) && powers.GetValueOrDefault(key) is Dictionary<string, object> dictionary2)
				{
					dictionary2["HERO_POWER"] = ReadString(ResolveNativeCurrentHeroPower(entities, FindById(entities, valueOrDefault2)), "CARD_ID");
				}
			}
			bool LinkedSource(int source)
			{
				if (source != ReadInt(hero, "ENTITY_ID"))
				{
					return source == ReadInt(previous, "ENTITY_ID");
				}
				return true;
			}
		}
	}

	internal static Dictionary<string, object>? ResolveNativeCurrentHeroPower(IReadOnlyList<Dictionary<string, object>> entities, Dictionary<string, object>? referenced)
	{
		if (referenced == null || ReadString(referenced, "CARDTYPE") != "HERO_POWER" || ReadString(referenced, "ZONE") != "SETASIDE")
		{
			return referenced;
		}
		int num = ReadInt(referenced, "ENTITY_ID");
		int num2 = ReadInt(referenced, "CONTROLLER");
		if (num <= 0 || num2 <= 0)
		{
			return referenced;
		}
		Dictionary<string, object> dictionary = null;
		foreach (Dictionary<string, object> entity in entities)
		{
			if (!(ReadString(entity, "CARDTYPE") != "HERO_POWER") && !(ReadString(entity, "ZONE") != "PLAY") && ReadInt(entity, "CONTROLLER") == num2 && ReadInt(entity, "CREATOR") == num && ReadInt(entity, "LINKED_ENTITY") == num)
			{
				if (dictionary != null)
				{
					throw new NeteaseSnapshotRefreshRequiredException("超强AI3.0 当前英雄技能替换尚未唯一确定。");
				}
				dictionary = entity;
			}
		}
		return dictionary ?? referenced;
	}

	internal static Dictionary<string, object?> BuildNativeInitialHero(Dictionary<string, object?> current, IReadOnlyList<Dictionary<string, object>> entities, int localController)
	{
		Dictionary<string, object> dictionary = new Dictionary<string, object>(current);
		Dictionary<string, object> entity = entities.FirstOrDefault((Dictionary<string, object> e) => ReadString(e, "CARDTYPE") == "HERO" && ReadString(e, "ZONE") == "PLAY" && ReadInt(e, "CONTROLLER") == localController && ReadString(e, "CARD_ID") == Convert.ToString(current.GetValueOrDefault("HERO")));
		Dictionary<string, object> dictionary2 = FindById(entities, ReadInt(entity, "HERO_POWER_ENTITY"));
		HashSet<int> hashSet = new HashSet<int>();
		while (dictionary2 != null && ReadString(dictionary2, "CARDTYPE") == "HERO_POWER" && ReadInt(dictionary2, "CONTROLLER") == localController)
		{
			if (!hashSet.Add(ReadInt(dictionary2, "ENTITY_ID")))
			{
				throw new NeteaseSnapshotRefreshRequiredException("超强AI3.0 初始英雄技能来源出现循环。");
			}
			if (!string.IsNullOrWhiteSpace(ReadString(dictionary2, "CARD_ID")))
			{
				dictionary["HERO_POWER"] = ReadString(dictionary2, "CARD_ID");
			}
			int num = ReadInt(dictionary2, "CREATOR");
			if (num <= 0 || num != ReadInt(dictionary2, "LINKED_ENTITY"))
			{
				break;
			}
			dictionary2 = FindById(entities, num);
		}
		return dictionary;
	}

	internal static void ApplyNativeBuyOptionOrder(Dictionary<string, object?> options, NativeBattlegroundsFrame frame)
	{
		if ((object)frame.Inputs.Options == null)
		{
			return;
		}
		Dictionary<int, string> dictionary = frame.Entities.ToDictionary((NativeEntity e) => e.Id, (NativeEntity e) => e.CardId);
		(string, string)[] array = new (string, string)[2]
		{
			("buy", "TB_BaconShop_DragBuy"),
			("buy_special", "TB_BaconShop_DragBuy_Spell")
		};
		for (int num = 0; num < array.Length; num++)
		{
			var (key, text) = array[num];
			if (!(options.GetValueOrDefault(key) is Dictionary<string, object> dictionary2) || !(dictionary2.GetValueOrDefault("targets") is int[] array2))
			{
				continue;
			}
			List<int> list = new List<int>();
			HashSet<int> hashSet = new HashSet<int>();
			int num2 = 0;
			NativeOption[] options2 = frame.Inputs.Options.Options;
			foreach (NativeOption nativeOption in options2)
			{
				if (nativeOption.Main.Error != 0 || dictionary.GetValueOrDefault(nativeOption.Main.EntityId) != text)
				{
					continue;
				}
				NativeTarget[] targets = nativeOption.Main.Targets;
				foreach (NativeTarget nativeTarget in targets)
				{
					if (nativeTarget.Error == 0 && nativeTarget.Id > 0 && hashSet.Add(nativeTarget.Id))
					{
						if (num2 == 0)
						{
							num2 = nativeOption.Main.EntityId;
						}
						list.Add(nativeTarget.Id);
					}
				}
			}
			if (array2.Length != list.Count || !hashSet.SetEquals(array2))
			{
				throw new NeteaseSnapshotRefreshRequiredException("超强AI3.0 购买目标与当前原生选项尚未同步。");
			}
			if (num2 > 0)
			{
				dictionary2["ENTITY_ID"] = num2;
			}
			dictionary2["targets"] = list.ToArray();
		}
	}

	internal static void ApplyNativeHeroPowerOptions(Dictionary<string, object?> payload, Dictionary<string, object?>? options, NativeBattlegroundsFrame frame, int localController, IReadOnlyDictionary<int, string>? optionCardIds = null)
	{
		payload.Remove("HERO_POWER_ERROR");
		options?.Remove("hero_skill");
		options?.Remove("hero_skill_1");
		Dictionary<int, NativeEntity> dictionary = frame.Entities.ToDictionary((NativeEntity e) => e.Id);
		NativeOption[] array = frame.Inputs.Options?.Options ?? Array.Empty<NativeOption>();
		foreach (NativeOption nativeOption in array)
		{
			if (!dictionary.TryGetValue(nativeOption.Main.EntityId, out var value) || value.Tags.GetValueOrDefault(202) != 10 || value.Tags.GetValueOrDefault(50) != localController)
			{
				continue;
			}
			IReadOnlyDictionary<int, string>? optionErrors = frame.OptionErrors;
			if (optionErrors == null || !optionErrors.TryGetValue(nativeOption.Main.Error, out string value2))
			{
				throw new NeteaseSnapshotRefreshRequiredException("超强AI3.0 等待原生英雄技能错误枚举。");
			}
			payload["HERO_POWER_ERROR"] = value2;
			if (options != null && nativeOption.Main.Error == 0)
			{
				string value3 = ((optionCardIds == null) ? value.CardId : optionCardIds.GetValueOrDefault(value.Id));
				if (string.IsNullOrWhiteSpace(value3))
				{
					throw new NeteaseSnapshotRefreshRequiredException("超强AI3.0 等待当前选项包的英雄技能身份。");
				}
				string key = ((value.Tags.GetValueOrDefault(3919) == 1) ? "hero_skill_1" : "hero_skill");
				options[key] = new Dictionary<string, object>
				{
					["ENTITY_ID"] = value.Id,
					["CARD_ID"] = value3,
					["targets"] = (from t in nativeOption.Main.Targets
						where t.Error == 0
						select t.Id).ToArray()
				};
			}
		}
	}

	internal static int ResolveNativeDetectiveGuess(BattlegroundsGameState state, Dictionary<string, object?> request)
	{
		if (state.Phase != BattlegroundsPhase.Discover || state.DiscoverOptions.Count != 2 || !(request.GetValueOrDefault("turns") is object[] array) || array.Length != 1 || !(array[0] is Dictionary<string, object> dictionary) || !(dictionary.GetValueOrDefault("turn") is Dictionary<string, object> dictionary2) || !(dictionary.GetValueOrDefault("actions") is Dictionary<string, object>[] array2) || array2.Length != 1 || !(array2[0].GetValueOrDefault("choices") is Dictionary<string, object> dictionary3) || !(dictionary3.GetValueOrDefault("type") is string text) || !(text == "GENERAL") || !(dictionary3.GetValueOrDefault("source") is Dictionary<string, object> dictionary4) || !(dictionary4.GetValueOrDefault("CARD_ID") is string text2) || !(text2 == "BG23_HERO_303p2") || !(dictionary3.GetValueOrDefault("entities") is Dictionary<string, object>[] array3) || array3.Length != 2)
		{
			return 0;
		}
		int[] ids = array3.Select((Dictionary<string, object> c) => ReadInt(c, "ENTITY_ID")).ToArray();
		if (ids[0] == ids[1] || ids.Any((int id) => id <= 0))
		{
			return 0;
		}
		int i = 0;
		while (i < array3.Length)
		{
			string cardId = ReadString(array3[i], "CARD_ID");
			if (string.IsNullOrEmpty(cardId) || !state.DiscoverOptions.Any((BattlegroundsEntity option) => ParseId(option.EntityId) == ids[i] && option.CardId == cardId))
			{
				return 0;
			}
			int num = i + 1;
			i = num;
		}
		string text3 = Convert.ToString(dictionary2.GetValueOrDefault("NEXT_OPPONENT_PLAYER_ID"), CultureInfo.InvariantCulture);
		Dictionary<string, object?> opponent;
		Dictionary<string, object>[] lineup;
		if (text3 != null && dictionary2.GetValueOrDefault("PLAYERS_STATE_INIT") is Dictionary<string, object> dictionary5)
		{
			object valueOrDefault = dictionary5.GetValueOrDefault(text3);
			opponent = valueOrDefault as Dictionary<string, object>;
			if (opponent != null)
			{
				lineup = opponent.GetValueOrDefault("RECENT_LINEUP") as Dictionary<string, object>[];
				return ids[(Score(array3[1]) > Score(array3[0])) ? 1u : 0u];
			}
		}
		return 0;
		int Score(Dictionary<string, object> candidate)
		{
			Dictionary<string, object>[] array4 = lineup;
			if (array4 == null || !array4.Any((Dictionary<string, object> c) => ReadString(c, "CARD_ID") == ReadString(candidate, "CARD_ID")))
			{
				if (!(opponent.GetValueOrDefault("HERO_POWER") is string text4) || !(text4 == "BG27_HERO_801p2") || ReadInt(candidate, "TECH_LEVEL") != 7)
				{
					return 0;
				}
				return 1;
			}
			return 2;
		}
	}

	private static IReadOnlyDictionary<string, object?> GetNativeProjectedOptions(Dictionary<string, object?> request)
	{
		if (!(request.GetValueOrDefault("turns") is object[] source) || !(source.FirstOrDefault() is Dictionary<string, object> dictionary) || !(dictionary.GetValueOrDefault("actions") is Dictionary<string, object>[] source2) || !(source2.FirstOrDefault()?.GetValueOrDefault("options") is Dictionary<string, object> result))
		{
			return new Dictionary<string, object>();
		}
		return result;
	}

	internal static void ApplyNativeActivationOption(Dictionary<string, object?> projected, NativeBattlegroundsFrame frame)
	{
		if (!(projected.GetValueOrDefault("activate") is Dictionary<string, object> dictionary))
		{
			return;
		}
		object valueOrDefault = dictionary.GetValueOrDefault("targets");
		Dictionary<string, object>[] targets = valueOrDefault as Dictionary<string, object>[];
		if (targets == null)
		{
			return;
		}
		Dictionary<int, NativeEntity> entities = frame.Entities.ToDictionary((NativeEntity e) => e.Id);
		Dictionary<int, NativeOption> legal = (frame.Inputs.Options?.Options ?? Array.Empty<NativeOption>()).Where(IsGroupedOption).ToDictionary((NativeOption o) => o.Index);
		HashSet<int> eligible = (from o in legal.Values
			where o.Main.PowerKeyword == 4089
			select o.Main.EntityId).ToHashSet();
		int[] source = BoxEntityOrder.Enumerate(from i in BoxEntityOrder.Enumerate(legal.Keys)
			select legal[i].Main.EntityId);
		int first = source.FirstOrDefault((int id) => eligible.Contains(id) && targets.Any((Dictionary<string, object> t) => ReadInt(t, "ENTITY_ID") == id));
		if (first <= 0)
		{
			throw new NeteaseSnapshotRefreshRequiredException("超强AI3.0 激活实体与原生选项尚未同步。");
		}
		dictionary["ENTITY_ID"] = first;
		dictionary["targets"] = targets.Where((Dictionary<string, object> t) => ReadInt(t, "ENTITY_ID") == first).ToArray();
		bool IsGroupedOption(NativeOption option)
		{
			if (option.Main.Error != 0 || !entities.TryGetValue(option.Main.EntityId, out var value))
			{
				return false;
			}
			string cardId = value.CardId;
			int valueOrDefault2 = value.Tags.GetValueOrDefault(202);
			bool flag = ((valueOrDefault2 == 10 || valueOrDefault2 == 24) ? true : false);
			bool flag2 = !flag;
			if (flag2)
			{
				bool flag3;
				switch (cardId)
				{
				case "TB_BaconShop_8p_Reroll_Button":
				case "TB_BaconShopLockAll_Button":
				case "TB_BaconShop_DragSell":
				case "BG36_Button_DarkGift":
					flag3 = true;
					break;
				default:
					flag3 = false;
					break;
				}
				flag2 = !flag3;
			}
			if (flag2 && !cardId.StartsWith("TB_BaconShopTechUp", StringComparison.Ordinal))
			{
				return !cardId.StartsWith("TB_BaconShop_DragBuy", StringComparison.Ordinal);
			}
			return false;
		}
	}

	internal static void ApplyNativeSubOptions(Dictionary<string, object?> projected, NativeBattlegroundsFrame frame)
	{
		Dictionary<int, NativeEntity> entities = frame.Entities.ToDictionary((NativeEntity e) => e.Id);
		NativeOption[] array = frame.Inputs.Options?.Options ?? Array.Empty<NativeOption>();
		foreach (NativeOption native in array)
		{
			if (native.Main.Error != 0 || native.Subs.Length == 0)
			{
				continue;
			}
			Dictionary<string, object>[] array2 = (from p in native.Subs.Select((NativeSubOption sub, int index) => (sub: sub, index: index))
				where p.sub.Error == 0
				select p).Select(((NativeSubOption sub, int index) p) =>
			{
				if (!entities.TryGetValue(p.sub.EntityId, out var entity))
				{
					throw new NeteaseSnapshotRefreshRequiredException("超强AI3.0 等待原生抉择子选项实体。");
				}
				Dictionary<string, object> dictionary = new Dictionary<string, object>
				{
					["CARD_ID"] = entity.CardId,
					["ENTITY_NAME"] = frame.Names.GetValueOrDefault(entity.Id, ""),
					["ENTITY_ID"] = entity.Id,
					["ID"] = p.index
				};
				int[] array3 = (from t in p.sub.Targets
					where t.Error == 0 && t.Id != entity.Id
					select t.Id).Order().ToArray();
				if (array3.Length != 0)
				{
					dictionary["power_targets"] = array3;
				}
				return dictionary;
			}).ToArray();
			if (array2.Length == 0)
			{
				continue;
			}
			foreach (Dictionary<string, object> item in projected.Values.OfType<Dictionary<string, object>>())
			{
				if (Convert.ToInt32(item.GetValueOrDefault("ENTITY_ID")) == native.Main.EntityId)
				{
					item["sub_options"] = array2;
				}
				if (!(item.GetValueOrDefault("targets") is Dictionary<string, object>[] source))
				{
					continue;
				}
				foreach (Dictionary<string, object> item2 in source.Where((Dictionary<string, object> t) => ReadInt(t, "ENTITY_ID") == native.Main.EntityId))
				{
					item2["sub_options"] = array2;
				}
			}
		}
	}

	internal static Dictionary<string, object>[] ProjectNativePlayerEnchantments(IReadOnlyList<Dictionary<string, object>> entities, int playerId)
	{
		return (from e in entities
			where playerId > 0 && ReadString(e, "CARDTYPE") == "ENCHANTMENT" && ReadString(e, "ZONE") == "PLAY" && ReadInt(e, "ATTACHED") == playerId && NativeBoxPlayerEnchantments.ContainsKey(ReadString(e, "CARD_ID"))
			orderby ReadInt(e, "ENTITY_ID")
			select e).Select((Dictionary<string, object> e) =>
		{
			string text = ReadString(e, "CARD_ID");
			Dictionary<string, object> dictionary = new Dictionary<string, object>
			{
				["ENTITY_ID"] = ReadInt(e, "ENTITY_ID"),
				["CARD_ID"] = text
			};
			string[] array = NativeBoxPlayerEnchantments[text];
			if (array.Length != 0)
			{
				Dictionary<string, object> dictionary2 = new Dictionary<string, object>(StringComparer.Ordinal);
				string[] array2 = array;
				foreach (string key in array2)
				{
					if (e.TryGetValue(key, out var value))
					{
						dictionary2[key] = value;
					}
					else if (text == "BG35_150pe")
					{
						dictionary2[key] = 0;
					}
				}
				dictionary["TAG"] = dictionary2;
			}
			return dictionary;
		}).ToArray();
	}

	internal static void ApplyNativeHeroPowerState(Dictionary<string, object?> payload, IReadOnlyList<Dictionary<string, object>> entities, int controller, bool useDuosPrimaryPower = false)
	{
		Dictionary<string, object> dictionary = entities.FirstOrDefault((Dictionary<string, object> e) => ReadInt(e, "CONTROLLER") == controller && ReadString(e, "CARDTYPE") == "HERO_POWER" && ReadString(e, "ZONE") == "PLAY" && ReadString(e, "CARD_ID") == Convert.ToString(payload.GetValueOrDefault("HERO_POWER")));
		if (useDuosPrimaryPower || ReadInt(dictionary, "ADDITIONAL_HERO_POWER_INDEX") > 0)
		{
			Dictionary<string, object> entity = entities.FirstOrDefault((Dictionary<string, object> e) => ReadInt(e, "CONTROLLER") == controller && ReadString(e, "CARDTYPE") == "PLAYER");
			Dictionary<string, object> dictionary2 = FindById(entities, ReadInt(entity, "HERO_ENTITY"));
			if (dictionary2 != null && ReadInt(dictionary2, "CONTROLLER") == controller && ReadString(dictionary2, "CARDTYPE") == "HERO" && ReadString(dictionary2, "ZONE") == "PLAY")
			{
				Dictionary<string, object> dictionary3 = ResolveNativeCurrentHeroPower(entities, FindById(entities, ReadInt(dictionary2, "HERO_POWER_ENTITY")));
				if (dictionary3 != null && ReadInt(dictionary3, "CONTROLLER") == controller && ReadString(dictionary3, "CARDTYPE") == "HERO_POWER" && ReadString(dictionary3, "ZONE") == "PLAY" && ReadInt(dictionary3, "ADDITIONAL_HERO_POWER_INDEX") == 0)
				{
					dictionary = dictionary3;
					payload["HERO_POWER"] = ReadString(dictionary3, "CARD_ID");
					payload.Remove("HERO_POWER_ENCHANTMENT");
				}
			}
		}
		if (dictionary == null)
		{
			if (string.IsNullOrEmpty(Convert.ToString(payload.GetValueOrDefault("HERO_POWER"))) && !entities.Any((Dictionary<string, object> e) => ReadInt(e, "CONTROLLER") == controller && ReadString(e, "CARDTYPE") == "HERO_POWER" && ReadString(e, "ZONE") == "PLAY"))
			{
				payload["HERO_POWER"] = null;
				payload["HERO_POWER_COST"] = null;
				payload.Remove("HERO_POWERS");
				payload.Remove("HERO_POWER_MECHANISM");
				payload.Remove("HERO_POWER_ENCHANTMENT");
			}
			return;
		}
		payload["HERO_POWER_COST"] = (dictionary.ContainsKey("COST") ? ((object)ReadInt(dictionary, "COST")) : null);
		Dictionary<string, object> dictionary4 = new Dictionary<string, object>(StringComparer.Ordinal);
		CopyNonZeroTags(dictionary4, dictionary, NativeBoxHeroPowerTags);
		payload["HERO_POWER_MECHANISM"] = dictionary4;
		int powerId = ReadInt(dictionary, "ENTITY_ID");
		AddWhenNotEmpty(payload, "HERO_POWER_ENCHANTMENT", (from e in entities
			where ReadString(e, "CARDTYPE") == "ENCHANTMENT" && ReadString(e, "ZONE") == "PLAY" && ReadInt(e, "ATTACHED") == powerId && ReadString(e, "CARD_ID") == "TB_BaconShop_HP_022e"
			orderby ReadInt(e, "ENTITY_ID")
			select new Dictionary<string, object>
			{
				["ENTITY_ID"] = ReadInt(e, "ENTITY_ID"),
				["CARD_ID"] = ReadString(e, "CARD_ID")
			}).ToArray());
	}

	private static void ApplyNativePlayerTiers(Dictionary<string, object?> players, IReadOnlyList<Dictionary<string, object>> entities)
	{
		foreach (IGrouping<int, Dictionary<string, object>> item in from e in entities.Where((Dictionary<string, object> e) =>
			{
				if (ReadString(e, "CARDTYPE") == "HERO")
				{
					int num = ReadInt(e, "PLAYER_ID");
					if (num >= 1)
					{
						return num <= 8;
					}
					return false;
				}
				return false;
			})
			group e by ReadInt(e, "PLAYER_ID"))
		{
			Dictionary<string, object> entity = (from e in item
				orderby ReadString(e, "ZONE") == "PLAY" descending, ReadInt(e, "PLAYER_LEADERBOARD_PLACE") descending
				select e).First();
			if (players.GetValueOrDefault(item.Key.ToString(CultureInfo.InvariantCulture)) is Dictionary<string, object> dictionary)
			{
				dictionary["PLAYER_TECH_LEVEL"] = ReadInt(entity, "PLAYER_TECH_LEVEL");
			}
		}
	}

	internal static void ApplyNativeEntityOrder(Dictionary<string, object?> payload, NeteaseBattlegroundsPowerSnapshot snapshot)
	{
		if (snapshot.EntityCreationOrder == null)
		{
			return;
		}
		Dictionary<int, Dictionary<string, object>> entities = snapshot.Entities.ToDictionary((Dictionary<string, object> e) => ReadInt(e, "ENTITY_ID"));
		int[] source = BoxEntityOrder.Enumerate(snapshot.EntityCreationOrder);
		(string, string)[] array = new (string, string)[8]
		{
			("my_hand_heros", "HAND"),
			("MINIONS_LINEUP", "PLAY"),
			("MINIONS_IN_HAND", "HAND"),
			("SPECIAL_CARDS_IN_HAND", "HAND"),
			("MINIONS_OF_BACONSHOP", "PLAY"),
			("SPECIAL_CARDS_OF_BACONSHOP", "PLAY"),
			("TRINKETS", "PLAY"),
			("SPECIAL_CARDS_IN_SECRET", "SECRET")
		};
		for (int num = 0; num < array.Length; num++)
		{
			(string, string) tuple = array[num];
			string name = tuple.Item1;
			string zone = tuple.Item2;
			if (payload.GetValueOrDefault(name) is Dictionary<string, object>[] array2 && array2.Length >= 2)
			{
				int[] source2 = BoxEntityOrder.Enumerate(source.Where((int id) => entities.TryGetValue(id, out var value) && ReadString(value, "ZONE") == zone && (name != "TRINKETS" || ReadInt(value, "CONTROLLER") == snapshot.LocalController)));
				Dictionary<int, Dictionary<string, object>> byId = array2.ToDictionary((Dictionary<string, object> c) => ReadInt(c, "ENTITY_ID"));
				Dictionary<string, object>[] array3 = (from id in source2.Where(byId.ContainsKey)
					select byId[id]).ToArray();
				if (array3.Length != array2.Length)
				{
					throw new NeteaseSnapshotRefreshRequiredException("超强AI3.0 实体分组顺序尚未同步。");
				}
				payload[name] = array3;
			}
		}
	}

	internal static Dictionary<string, object?>[] ProjectNativeHeroPlayers(IReadOnlyList<NativeBattlegroundsIdentity> identities, IReadOnlyDictionary<ulong, int> ratings, int localPlayerId, string battleTag)
	{
		return (from i in identities
			where i.AccountId != 0
			orderby i.PlayerId
			select i).Select((NativeBattlegroundsIdentity identity) =>
		{
			Dictionary<string, object> dictionary = new Dictionary<string, object> { ["rating"] = ratings.GetValueOrDefault(identity.AccountId) };
			if (identity.PlayerId == localPlayerId)
			{
				dictionary["btag"] = battleTag;
				dictionary["gameaccountid"] = identity.GameAccountId;
			}
			return dictionary;
		}).ToArray();
	}

	private async Task<Dictionary<ulong, int>> ReadNativeOpponentRatingsAsync(NativeBattlegroundsFrame frame, int localPlayerId, NeteaseDirectRequestProfile profile, CancellationToken token)
	{
		ulong[] array = (from i in frame.Identities
			select i.AccountId into id
			where id != 0
			select id).Distinct().Order().ToArray();
		if (array.Length == 0 || !frame.Identities.Any((NativeBattlegroundsIdentity i) => i.PlayerId == localPlayerId && i.AccountId != 0))
		{
			throw new NeteaseSnapshotRefreshRequiredException("超强AI3.0 等待本局账号身份。");
		}
		UriBuilder uriBuilder = new UriBuilder(profile.Endpoint)
		{
			Path = "/hs/combat_static/jgzq_user_score_info",
			Query = "sid=" + Uri.EscapeDataString(profile.Sid) + "&user_list=" + string.Join(',', array)
		};
		using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, uriBuilder.Uri)
		{
			Version = HttpVersion.Version11
		};
		request.Headers.TryAddWithoutValidation("User-Agent", profile.UserAgent);
		request.Headers.TryAddWithoutValidation("Cookie", profile.Cookie);
		request.Headers.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9");
		using HttpResponseMessage response = await _httpClient.SendAsync(request, token).ConfigureAwait(continueOnCapturedContext: false);
		response.EnsureSuccessStatusCode();
		using JsonDocument jsonDocument = JsonDocument.Parse(NeteaseDirectCipher.Apply(Base64UrlDecode((await response.Content.ReadAsStringAsync(token).ConfigureAwait(continueOnCapturedContext: false)).Trim()), profile));
		if (!jsonDocument.RootElement.GetProperty("status").GetBoolean())
		{
			throw new HttpRequestException("超强AI3.0 对手评分接口暂未就绪。");
		}
		return jsonDocument.RootElement.GetProperty("result").EnumerateObject().ToDictionary((JsonProperty p) => ulong.Parse(p.Name, CultureInfo.InvariantCulture), (JsonProperty p) => p.Value.GetInt32());
	}
}
