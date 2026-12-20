using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using HsAuto.Core.Automation.Native;
using HsAuto.Core.Bot;
using HsAuto.Core.Configuration;
using HsAuto.Core.Models;
using HsAuto.Core.Strategy;

namespace HsAuto.Core.Automation;

public sealed class NeteaseDirectRecommendationSource : INeteaseBoxRecommendationSource, IAsyncDisposable
{
	private sealed record ArenaAnimationRequest(long Generation, int OptionsId, byte[] Json, NeteaseDirectRequestProfile Profile);

	private readonly record struct RequestKey(int OptionId, long Revision);

	private enum FreshSessionRetryReason
	{
		None,
		PredictorNotReady,
		ChoiceStepMismatch
	}

	private readonly record struct PredictPairResult(PredictResponse Response, bool Successful, bool AllNotReady);

	private readonly record struct BootstrapCandidate(PredictResponse Response, string Uuid, byte[] Json);

	private readonly record struct BootstrapResult(PredictResponse Response, int RequestCount, string Uuid, byte[] Json);

	private sealed record PrefetchedChoiceResult(int ChoiceId, long StateRevision, string StateFingerprint, byte[] Json, PredictResponse Response, int RequestCount, string? BootstrapUuid, DateTimeOffset CompletedAt)
	{
		public TimeSpan LeadTime => DateTimeOffset.UtcNow - CompletedAt;
	}

	private sealed record PredictResponse
	{
		[JsonPropertyName("status")]
		public bool Status { get; set; }

		[JsonPropertyName("msg")]
		public string Msg { get; set; } = "";

		[JsonPropertyName("ret")]
		public int Ret { get; set; }

		[JsonPropertyName("result")]
		public PredictResult? Result { get; set; }
	}

	private sealed record PredictResult
	{
		[JsonPropertyName("status")]
		public int Status { get; set; }

		[JsonPropertyName("rec")]
		public IReadOnlyList<PredictAction>? Rec { get; set; }

		[JsonPropertyName("winrate_data")]
		public JsonElement WinRateData { get; set; }
	}

	internal sealed record PredictAction
	{
		[JsonPropertyName("using_disguised")]
		public int UsingDisguised { get; set; }

		[JsonPropertyName("option_id")]
		public int OptionId { get; set; }

		[JsonPropertyName("option_entity_id")]
		public int OptionEntityId { get; set; }

		[JsonPropertyName("target_entity_id")]
		public int TargetEntityId { get; set; }

		[JsonPropertyName("sub_option_id")]
		public int SubOptionId { get; set; }

		[JsonPropertyName("sub_option_entity_id")]
		public int SubOptionEntityId { get; set; }

		[JsonPropertyName("position")]
		public int Position { get; set; }

		[JsonPropertyName("chosen")]
		public IReadOnlyList<int> Chosen { get; set; } = Array.Empty<int>();

		[JsonPropertyName("magnetic_target_entity_id")]
		public int MagneticTargetEntityId { get; set; }

		[JsonExtensionData]
		public Dictionary<string, JsonElement> Extra { get; set; } = new Dictionary<string, JsonElement>();
	}

	private Channel<ArenaAnimationRequest>? _arenaAnimationRequests;

	private Task? _arenaAnimationWorker;

	private long _arenaAnimationGeneration = -1L;

	private long _arenaActionGeneration = -1L;

	private int _arenaLastActionOptionsId;

	private int _arenaAnimationQueuedOptionsId;

	private int _arenaChoiceRewindSequence;

	private int _arenaAnimationQueuedRewindSequence;

	private ArenaAnimationRequest? _arenaAnsweredRewindRequest;

	internal const string BoxPredictionTasks = "rec,winrate";

	internal const string BoxAcceptLanguage = "zh-CN,en,*";

	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
	{
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
	};

	private readonly object _sync = new object();

	private readonly object _prefetchSync = new object();

	private SemaphoreSlim _stableSessionRequestGate = new SemaphoreSlim(1, 1);

	private readonly Dictionary<string, string> _deckCardGroups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

	private readonly SemaphoreSlim _cardGroupLoadSync = new SemaphoreSlim(1, 1);

	private readonly HttpClient _httpClient;

	private readonly INeteasePredictStateSource _tracker;

	private ArenaVariant? _arenaVariant;

	private readonly Ai3ExchangeJournal? _ai3Journal;

	private readonly Ai3ExactRequestCache<PredictResponse>? _ai3RequestCache;

	private long _ai3HttpRequestCount;

	private int _ai3BoxSamplingWaitMs = 1200;

	private readonly CancellationTokenSource _lifetimeCancellation = new CancellationTokenSource();

	private NeteaseDirectRequestProfile? _profile;

	private ConstructedGameState? _state;

	private long _stateRevision;

	private RequestKey _lastKey;

	private Task<IReadOnlyList<NeteaseBoxRecommendationObservation>>? _lastRequest;

	private Task<IReadOnlyList<NeteaseBoxRecommendationObservation>>? _mulliganRequest;

	private DateTimeOffset _lastRequestStartedAt;

	private Task? _activePrefetch;

	private long _activePrefetchRevision;

	private long _lastPrefetchRevision;

	private string _activePrefetchFingerprint = "";

	private string _lastPrefetchFingerprint = "";

	private DateTimeOffset _lastPrefetchSucceededAt = DateTimeOffset.MinValue;

	private DateTimeOffset _lastPrefetchErrorLoggedAt = DateTimeOffset.MinValue;

	private Task? _prefetchLoop;

	private Task? _postActionPrefetch;

	private Task<PrefetchedChoiceResult?>? _activeChoicePrefetch;

	private int _activeChoicePrefetchId;

	private PrefetchedChoiceResult? _prefetchedChoice;

	private long _choicePrefetchEpoch;

	private Dictionary<string, object?>? _lastAcceptedActionStatePayload;

	private string _lastAcceptedActionCardGroup = "";

	private string _requestMatchKey = "";

	private string _requestUuid = NewRequestUuid();

	private bool _predictorSessionBootstrapped;

	private string _requestedDeckName = "";

	private string _matchCardGroup = "";

	private UnityBridgeClient? _unityBridgeClient;

	private int _lastExecutedOptionsPacketId;

	private int _lastExecutedSourceEntityId;

	private int _lastExecutedPriorityEntityId;

	private long _lastExecutedPriorityEntityBaseline;

	private ConstructedActionType _lastExecutedActionType = ConstructedActionType.Wait;

	private readonly NativeAttackSamplingPacing _attackSamplingPacing = new NativeAttackSamplingPacing();

	private IReadOnlyDictionary<int, long> _lastRecommendationActionSequences = new Dictionary<int, long>();

	private IReadOnlyList<PredictAction> _pendingRawActions = Array.Empty<PredictAction>();

	private int _pendingRawOptionId;

	private int _pendingRawChoiceId;

	private DateTimeOffset _pendingRawExpiresAt = DateTimeOffset.MinValue;

	private bool _pendingRawDiagnosticRecorded;

	private long _requestGeneration;

	private bool _turnWinRateCaptureEnabled;

	private string _winRateFingerprint = "";

	private double? _cachedWinRate;

	private DateTimeOffset _winRateCapturedAt;

	private long _winRateGeneration;

	private string _formalWinRateStateKey = "";

	private double? _formalWinRate;

	private long _formalWinRateGeneration;

	private DateTimeOffset _formalWinRateCapturedAt;

	private static readonly TimeSpan FormalRequestDeadline = TimeSpan.FromSeconds(6.0);

	private static readonly TimeSpan PowerLogSettleQuietPeriod = TimeSpan.FromMilliseconds(75.0);

	private static readonly TimeSpan PrefetchPollInterval = TimeSpan.FromMilliseconds(60.0);

	private const int PowerLogSettlePollDelayMs = 25;

	internal bool HasAuthoritativeGameOver
	{
		get
		{
			if (_tracker is Ai3PredictStateSource ai3PredictStateSource)
			{
				return ai3PredictStateSource.HasAuthoritativeGameOver;
			}
			return false;
		}
	}

	internal PowerLogTerminalState? AuthoritativeTerminalState => (_tracker as Ai3PredictStateSource)?.AuthoritativeTerminalState;

	internal string CurrentRequestUuid
	{
		get
		{
			lock (_sync)
			{
				return _requestUuid;
			}
		}
	}

	public event Action<string>? Log;

	private void InitializeArenaAnimationPrefetch(Ai3PredictStateSource native)
	{
		native.EnableArenaRewindCapture();
		_arenaAnimationRequests = Channel.CreateBounded<ArenaAnimationRequest>(new BoundedChannelOptions(4)
		{
			SingleReader = true,
			SingleWriter = true,
			FullMode = BoundedChannelFullMode.Wait
		});
		native.InputsObserved += ObserveArenaAnimationInputs;
		_arenaAnimationWorker = RunArenaAnimationRequestsAsync(_lifetimeCancellation.Token);
	}

	private void ObserveArenaAnimationAction(ConstructedGameState state, ConstructedAction action)
	{
		bool flag = _arenaAnimationRequests == null;
		if (!flag)
		{
			ConstructedActionType type = action.Type;
			bool flag2 = (((uint)type <= 1u || type == ConstructedActionType.CancelPendingInput) ? true : false);
			flag = flag2;
		}
		if (flag)
		{
			return;
		}
		lock (_sync)
		{
			if (_arenaActionGeneration != _requestGeneration)
			{
				_arenaActionGeneration = _requestGeneration;
				_arenaLastActionOptionsId = 0;
			}
			_arenaAnimationGeneration = -1L;
			_arenaAnsweredRewindRequest = null;
			if (action.Type == ConstructedActionType.ChooseOption)
			{
				((Ai3PredictStateSource)_tracker).BeginArenaRewindInputWindow();
				_arenaAnimationQueuedOptionsId = _arenaLastActionOptionsId;
				_arenaAnimationQueuedRewindSequence = _arenaChoiceRewindSequence;
				_arenaAnimationGeneration = _requestGeneration;
			}
			else if (state.Phase == ConstructedPhase.LocalTurn)
			{
				_arenaLastActionOptionsId = Math.Max(_arenaLastActionOptionsId, ReadTagInt(state, "unity.optionsPacketId", 0));
			}
		}
	}

	private void ObserveArenaAnimationInputs(NativeInputs inputs)
	{
		try
		{
			lock (_sync)
			{
				if (_arenaAnimationGeneration != _requestGeneration || !_predictorSessionBootstrapped || (object)inputs.Options == null || inputs.Options.Id <= _arenaAnimationQueuedOptionsId || string.IsNullOrEmpty(_matchCardGroup))
				{
					return;
				}
			}
			if (((Ai3PredictStateSource)_tracker).RewindSequence > Volatile.Read(in _arenaAnimationQueuedRewindSequence))
			{
				NeteasePredictStateSnapshot firstArenaRewindSnapshot = ((Ai3PredictStateSource)_tracker).GetFirstArenaRewindSnapshot(Volatile.Read(in _arenaAnimationQueuedRewindSequence));
				if ((object)firstArenaRewindSnapshot != null)
				{
					QueueArenaAnimationSnapshot(firstArenaRewindSnapshot);
				}
			}
		}
		catch (InvalidOperationException)
		{
		}
		catch (Exception ex2) when (!HsAuto.Core.Monitoring.MemoryFailure.Is(ex2))
		{
			LogPrefetchError("AI3.0 回溯动画包采集暂未就绪：" + ex2.GetType().Name);
		}
	}

	internal void QueueArenaAnimationSnapshot(NeteasePredictStateSnapshot snapshot)
	{
		if (!CanPrefetchArenaAnimation(snapshot, snapshot.NativeOptionsId, DateTimeOffset.UtcNow))
		{
			return;
		}
		NeteaseDirectRequestProfile profile;
		ConstructedGameState state;
		string matchCardGroup;
		string requestUuid;
		long requestGeneration;
		lock (_sync)
		{
			if (_arenaAnimationRequests == null || _arenaAnimationGeneration != _requestGeneration || !_predictorSessionBootstrapped || (object)_profile == null || (object)_state == null || snapshot.NativeOptionsId <= _arenaAnimationQueuedOptionsId || snapshot.RewindSequence <= _arenaAnimationQueuedRewindSequence || string.IsNullOrEmpty(_matchCardGroup))
			{
				return;
			}
			profile = _profile;
			state = _state;
			matchCardGroup = _matchCardGroup;
			requestUuid = _requestUuid;
			requestGeneration = _requestGeneration;
		}
		Dictionary<string, object> statePayload = BuildActionStatePayload(BuildBaseStatePayload(snapshot, state, profile), "options_id", snapshot.NativeOptionsId, "options", snapshot.NativeOptions);
		byte[] json = JsonSerializer.SerializeToUtf8Bytes(BuildRequestObject(statePayload, matchCardGroup, profile, requestUuid), JsonOptions);
		lock (_sync)
		{
			if (_arenaAnimationGeneration == requestGeneration && _requestGeneration == requestGeneration && _predictorSessionBootstrapped && snapshot.NativeOptionsId > _arenaAnimationQueuedOptionsId && snapshot.RewindSequence > _arenaAnimationQueuedRewindSequence && _arenaAnimationRequests.Writer.TryWrite(new ArenaAnimationRequest(requestGeneration, snapshot.NativeOptionsId, json, profile)))
			{
				_arenaAnimationQueuedOptionsId = snapshot.NativeOptionsId;
				_arenaAnimationQueuedRewindSequence = snapshot.RewindSequence;
			}
		}
	}

	internal static bool CanPrefetchArenaAnimation(NeteasePredictStateSnapshot snapshot, int optionId, DateTimeOffset now)
	{
		if (snapshot.IsBoxCompatible && snapshot.RewindSequence > 0 && optionId > 0 && snapshot.NativeOptionsId == optionId)
		{
			IReadOnlyList<Dictionary<string, object>> nativeOptions = snapshot.NativeOptions;
			if (nativeOptions != null && nativeOptions.Count > 0 && snapshot.ChoiceId == 0 && ReadMapInt(FirstEntity(snapshot.Entities, "my_player"), "CURRENT_PLAYER") == 1 && ReadMapInt(FirstEntity(snapshot.Entities, "game"), "TURN") > 0 && snapshot.LastMutationAt != DateTimeOffset.MinValue)
			{
				if (!snapshot.IsFrozenRewindOption)
				{
					return now - snapshot.LastMutationAt >= PowerLogSettleQuietPeriod;
				}
				return true;
			}
		}
		return false;
	}

	private async Task RunArenaAnimationRequestsAsync(CancellationToken token)
	{
		await foreach (ArenaAnimationRequest item in _arenaAnimationRequests.Reader.ReadAllAsync(token).ConfigureAwait(continueOnCapturedContext: false))
		{
			try
			{
				using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
				deadline.CancelAfter(FormalRequestDeadline);
				SemaphoreSlim requestGate = Volatile.Read(in _stableSessionRequestGate);
				await requestGate.WaitAsync(deadline.Token).ConfigureAwait(continueOnCapturedContext: false);
				try
				{
					lock (_sync)
					{
						if (item.Generation != _requestGeneration || _arenaAnimationGeneration != item.Generation || !_predictorSessionBootstrapped)
						{
							continue;
						}
						goto IL_018b;
					}
					IL_018b:
					if (!IsSuccessfulResponse(await SendPayloadAsync(item.Json, item.Profile, "rec,winrate", deadline.Token).ConfigureAwait(continueOnCapturedContext: false), requireRecommendation: true))
					{
						throw new InvalidOperationException("接口拒绝当前局面参数：动画包 " + item.OptionsId);
					}
					lock (_sync)
					{
						if (item.Generation == _requestGeneration)
						{
							_arenaAnsweredRewindRequest = item;
						}
					}
					Log?.Invoke($"{(_arenaVariant.HasValue ? "更强AI3.0" : "最强AI3.0")} 已提前请求回溯动画期间的原生 OptionsPacket {item.OptionsId}；等待界面稳定，执行前继续核对最新输入。");
					continue;
				}
				finally
				{
					requestGate.Release();
				}
			}
			catch (OperationCanceledException) when (token.IsCancellationRequested)
			{
				break;
			}
			catch (Exception ex2) when (!HsAuto.Core.Monitoring.MemoryFailure.Is(ex2))
			{
				LogPrefetchError("AI3.0 回溯动画包提前请求失败：" + ex2.Message);
			}
		}
	}

	private void EnsureArenaRewindRequestIsCurrent(byte[] json)
	{
		ArenaAnimationRequest arenaAnimationRequest;
		lock (_sync)
		{
			arenaAnimationRequest = ((_arenaAnsweredRewindRequest?.Generation == _requestGeneration) ? _arenaAnsweredRewindRequest : null);
		}
		if ((object)arenaAnimationRequest == null || json.AsSpan().SequenceEqual(arenaAnimationRequest.Json))
		{
			return;
		}
		using JsonDocument jsonDocument = JsonDocument.Parse(json);
		if (jsonDocument.RootElement.GetProperty("data").GetProperty("turns")[0].GetProperty("processes")[0].GetProperty("state").TryGetProperty("options_id", out var value) && value.GetInt32() == arenaAnimationRequest.OptionsId)
		{
			throw new NeteaseSnapshotRefreshRequiredException("AI3.0 回溯包已被客户端自动重放后的局面取代，等待新输入，不重复请求或执行旧推荐。");
		}
		lock (_sync)
		{
			if ((object)arenaAnimationRequest == _arenaAnsweredRewindRequest)
			{
				_arenaAnsweredRewindRequest = null;
			}
		}
	}

	internal void RecordBridgeTiming(UnityBridgeCallTiming timing)
	{
		_ai3Journal?.BridgeTiming(timing);
	}

	public NeteaseDirectRecommendationSource(HttpMessageHandler? handler = null)
		: this(new NeteasePowerLogStateTracker(), handler)
	{
	}

	internal NeteaseDirectRecommendationSource(INeteasePredictStateSource stateSource, HttpMessageHandler? handler = null, ArenaVariant? arenaVariant = null)
	{
		_tracker = stateSource ?? throw new ArgumentNullException("stateSource");
		if (arenaVariant.HasValue && !(stateSource is Ai3PredictStateSource))
		{
			throw new ArgumentException("Arena AI3 requires native process inputs and bound Power.log history.", "stateSource");
		}
		_arenaVariant = arenaVariant;
		if (!(stateSource is Ai3PredictStateSource))
		{
			string environmentVariable = Environment.GetEnvironmentVariable("HSAUTO_AI2_CAPTURE_DIRECTORY");
			if (environmentVariable != null && environmentVariable.Length > 0)
			{
				_ai3Journal = Ai3ExchangeJournal.OpenForAcceptance(environmentVariable);
			}
		}
		if (stateSource is Ai3PredictStateSource ai3PredictStateSource)
		{
			_ai3Journal = Ai3ExchangeJournal.OpenForAcceptance();
			_ai3RequestCache = new Ai3ExactRequestCache<PredictResponse>();
			ai3PredictStateSource.TerminalObserved += (PowerLogTerminalState terminal, NativeInputs? inputs) =>
			{
				_ai3RequestCache.Clear();
				_ai3Journal?.Terminal(terminal, inputs);
			};
			if (_ai3Journal != null)
			{
				ai3PredictStateSource.ReadMeasured += _ai3Journal.NativeRead;
			}
		}
		if (handler == null)
		{
			handler = new SocketsHttpHandler
			{
				AutomaticDecompression = (DecompressionMethods.GZip | DecompressionMethods.Deflate),
				AllowAutoRedirect = false,
				PooledConnectionLifetime = TimeSpan.FromMinutes(10.0),
				ConnectTimeout = TimeSpan.FromSeconds(5.0),
				MaxConnectionsPerServer = 2,
				UseProxy = false
			};
		}
		_httpClient = new HttpClient(handler, disposeHandler: true)
		{
			Timeout = TimeSpan.FromSeconds(12.0)
		};
		_tracker.Log += (string message) =>
		{
			Log?.Invoke(message);
		};
		if (stateSource is Ai3PredictStateSource native)
		{
			InitializeArenaAnimationPrefetch(native);
		}
	}

	internal void SetTurnWinRateCaptureEnabled(bool enabled)
	{
		lock (_sync)
		{
			_turnWinRateCaptureEnabled = enabled;
			if (!enabled)
			{
				_cachedWinRate = null;
				_winRateFingerprint = "";
				_formalWinRate = null;
			}
		}
	}

	internal double? ReadAttachedWinRate(ConstructedGameState state)
	{
		double? result;
		lock (_sync)
		{
			result = _formalWinRate;
			if (!result.HasValue)
			{
				goto IL_0078;
			}
			double valueOrDefault = result.GetValueOrDefault();
			if (_formalWinRateGeneration != _requestGeneration || !(DateTimeOffset.UtcNow - _formalWinRateCapturedAt < TimeSpan.FromSeconds(5.0)) || !(_formalWinRateStateKey == NeteaseDirectTurnWinRateCheck.StateKey(state)))
			{
				goto IL_0078;
			}
			result = valueOrDefault;
			goto end_IL_0009;
			IL_0078:
			result = null;
			end_IL_0009:;
		}
		return result;
	}

	internal async Task<double?> ReadTurnStartWinRateAsync(ConstructedGameState state, CancellationToken cancellationToken, int maximumAttempts = 3)
	{
		double? num = ReadAttachedWinRate(state);
		if (num.HasValue)
		{
			return num.GetValueOrDefault();
		}
		NeteaseDirectRequestProfile profile;
		string cardGroup;
		lock (_sync)
		{
			profile = _profile;
			cardGroup = ((_arenaVariant.HasValue || !string.IsNullOrWhiteSpace(_requestedDeckName)) ? _matchCardGroup : (profile?.CardGroup ?? ""));
		}
		if ((object)profile == null || string.IsNullOrWhiteSpace(cardGroup))
		{
			return null;
		}
		int num2 = ReadTagInt(state, "unity.optionsPacketId", 0);
		if (state.Phase != ConstructedPhase.LocalTurn || num2 <= 0)
		{
			return null;
		}
		NeteasePredictStateSnapshot snapshot = _tracker.GetSnapshot();
		EnsureSnapshotSynchronized(snapshot, state, num2, 0, 0);
		Dictionary<string, object?> payload = BuildBaseStatePayload(snapshot, state, profile, LastExecutedSourceEntityId());
		string text = ComputeStateFingerprint(payload, cardGroup);
		lock (_sync)
		{
			if (_winRateFingerprint == text && _winRateGeneration == _requestGeneration && DateTimeOffset.UtcNow - _winRateCapturedAt < TimeSpan.FromSeconds(5.0))
			{
				num = _cachedWinRate;
				if (num.HasValue)
				{
					return num.GetValueOrDefault();
				}
			}
		}
		payload = BuildActionStatePayload(payload, "options_id", num2, "options", ResolveOptions(snapshot, state, num2, (snapshot.PriorityEntityId > 0) ? snapshot.PriorityEntityId : LastExecutedPriorityEntityId()));
		int attempt = 0;
		return await RetryOptionalWinRateAsync(async (CancellationToken token) =>
		{
			attempt++;
			byte[] json = JsonSerializer.SerializeToUtf8Bytes(BuildRequestObject(payload, cardGroup, profile, NewRequestUuid()), JsonOptions);
			PredictResponse predictResponse = await SendPayloadAsync(json, profile, "rec,winrate", token).ConfigureAwait(continueOnCapturedContext: false);
			if (!ReadWinRatePercent(predictResponse).HasValue)
			{
				Log?.Invoke($"最强AI2.0 胜率补充请求第 {attempt}/{maximumAttempts} 次未返回有效胜率（ret={predictResponse.Ret}，status={predictResponse.Result?.Status ?? 0}）。");
			}
			return ReadWinRatePercent(predictResponse);
		}, cancellationToken, maximumAttempts).ConfigureAwait(continueOnCapturedContext: false);
	}

	internal static async Task<double?> RetryOptionalWinRateAsync(Func<CancellationToken, Task<double?>> send, CancellationToken cancellationToken, int maximumAttempts = 3)
	{
		using CancellationTokenSource budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		budget.CancelAfter(NeteaseDirectTurnWinRateCheck.Budget);
		for (int attempt = 0; attempt < Math.Clamp(maximumAttempts, 1, 3); attempt++)
		{
			if (budget.IsCancellationRequested)
			{
				break;
			}
			using CancellationTokenSource request = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
			request.CancelAfter(TimeSpan.FromMilliseconds(280.0));
			try
			{
				double? num = await send(request.Token).WaitAsync(request.Token).ConfigureAwait(continueOnCapturedContext: false);
				if (num.HasValue)
				{
					double valueOrDefault = num.GetValueOrDefault();
					if (double.IsFinite(valueOrDefault) && valueOrDefault >= 0.0 && valueOrDefault <= 100.0)
					{
						return valueOrDefault;
					}
				}
			}
			catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
			{
			}
			catch (Exception ex2) when (!(ex2 is OperationCanceledException) && !HsAuto.Core.Monitoring.MemoryFailure.Is(ex2))
			{
			}
		}
		cancellationToken.ThrowIfCancellationRequested();
		return null;
	}

	private void CacheWinRate(PredictResponse response, string fingerprint, long generation)
	{
		lock (_sync)
		{
			if (_turnWinRateCaptureEnabled && generation == _requestGeneration)
			{
				_cachedWinRate = ReadWinRatePercent(response);
				_winRateFingerprint = fingerprint;
				_winRateCapturedAt = DateTimeOffset.UtcNow;
				_winRateGeneration = generation;
			}
		}
	}

	internal static double? ParseWinRatePercent(string json)
	{
		return ReadWinRatePercent(JsonSerializer.Deserialize<PredictResponse>(json, JsonOptions));
	}

	private static double? ReadWinRatePercent(PredictResponse? response)
	{
		if ((object)response != null && response.Status && response.Ret == 0)
		{
			PredictResult result = response.Result;
			if ((object)result != null && result.Status == 200)
			{
				JsonElement winRateData = response.Result.WinRateData;
				if (winRateData.ValueKind != JsonValueKind.Object || !winRateData.TryGetProperty("status", out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var value2) || value2 != 200 || !winRateData.TryGetProperty("winrate", out var value3) || value3.ValueKind != JsonValueKind.Number || !value3.TryGetDouble(out var value4) || !double.IsFinite(value4) || !(value4 >= 0.0) || !(value4 <= 1.0))
				{
					return null;
				}
				return value4 * 100.0;
			}
		}
		return null;
	}

	public void ConfigureUnityBridge(string pipeName, int matchFileProcessId = 0)
	{
		lock (_sync)
		{
			_unityBridgeClient = new UnityBridgeClient(pipeName)
			{
				MatchFileProcessId = matchFileProcessId
			};
		}
	}

	public void UpdateDeckName(string? deckName)
	{
		if (_arenaVariant.HasValue)
		{
			return;
		}
		string text = (deckName ?? "").Trim();
		lock (_sync)
		{
			if (!string.Equals(text, _requestedDeckName, StringComparison.OrdinalIgnoreCase))
			{
				_requestedDeckName = text;
				_matchCardGroup = _deckCardGroups.GetValueOrDefault(text, "");
				_lastPrefetchRevision = 0L;
				_lastPrefetchFingerprint = "";
				ClearPrefetchedChoiceLocked();
			}
		}
	}

	internal void SetHumanizedVisualsEnabled(bool enabled)
	{
		lock (_sync)
		{
			_attackSamplingPacing.Configure(enabled);
		}
	}

	internal void SetAi3BoxSamplingWait(bool enabled, int milliseconds)
	{
		int num = (enabled ? BotSettingsPolicy.NormalizeAi3BoxSamplingWaitMs(milliseconds) : 0);
		if (Interlocked.Exchange(ref _ai3BoxSamplingWaitMs, num) != num && _tracker is Ai3PredictStateSource)
		{
			Log?.Invoke((num > 0) ? $"最强AI3.0 盒子采样等待已调整为 {num}ms。" : "最强AI3.0 盒子采样等待已关闭。");
		}
	}

	public void UpdateGameState(ConstructedGameState state)
	{
		_tracker.SetAuthoritativeLocalPlayerId(ReadTagInt(state, "localPlayerId", 0));
		lock (_sync)
		{
			_attackSamplingPacing.ObserveState(state);
			string text = PredictorMatchKey(state.MatchId);
			if (!string.IsNullOrWhiteSpace(text) && !string.Equals(text, _requestMatchKey, StringComparison.Ordinal))
			{
				_requestMatchKey = text;
				_requestUuid = NewRequestUuid();
				_requestGeneration++;
				_ai3RequestCache?.Clear();
				_cachedWinRate = null;
				_winRateFingerprint = "";
				_predictorSessionBootstrapped = false;
				_lastRequest = null;
				_mulliganRequest = null;
				_lastAcceptedActionStatePayload = null;
				_lastAcceptedActionCardGroup = "";
				_lastExecutedOptionsPacketId = 0;
				_lastExecutedSourceEntityId = 0;
				_lastExecutedPriorityEntityId = 0;
				_lastExecutedPriorityEntityBaseline = 0L;
				_lastExecutedActionType = ConstructedActionType.Wait;
				_lastRecommendationActionSequences = new Dictionary<int, long>();
				ClearPendingRawRecommendationLocked();
				ClearPrefetchedChoiceLocked();
				_lastPrefetchRevision = 0L;
				_lastPrefetchFingerprint = "";
				_matchCardGroup = (_arenaVariant.HasValue ? "" : _deckCardGroups.GetValueOrDefault(_requestedDeckName, ""));
			}
			ConstructedPhase phase = state.Phase;
			if ((phase == ConstructedPhase.Queue || phase == ConstructedPhase.GameOver) ? true : false)
			{
				_requestMatchKey = "";
				_predictorSessionBootstrapped = false;
				_mulliganRequest = null;
				_lastAcceptedActionStatePayload = null;
				_lastAcceptedActionCardGroup = "";
				_lastExecutedOptionsPacketId = 0;
				_lastExecutedSourceEntityId = 0;
				_lastExecutedPriorityEntityId = 0;
				_lastExecutedPriorityEntityBaseline = 0L;
				_lastExecutedActionType = ConstructedActionType.Wait;
				_lastRecommendationActionSequences = new Dictionary<int, long>();
				ClearPendingRawRecommendationLocked();
				ClearPrefetchedChoiceLocked();
				_lastPrefetchRevision = 0L;
				_lastPrefetchFingerprint = "";
			}
			long num = ComputeStateSignature(state);
			if ((object)_state == null || num != ComputeStateSignature(_state))
			{
				_stateRevision++;
			}
			_state = state;
		}
	}

	internal static async Task<string> ReadOwnLogSessionAsync(int processId, Func<CancellationToken, Task<BridgeResponse>> read, CancellationToken cancellationToken)
	{
		using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		deadline.CancelAfter(TimeSpan.FromSeconds(30.0));
		try
		{
			while (true)
			{
				BridgeResponse bridgeResponse = await read(deadline.Token).ConfigureAwait(continueOnCapturedContext: false);
				if (bridgeResponse.Ok)
				{
					if (bridgeResponse.Data.ValueKind != JsonValueKind.Object || !bridgeResponse.Data.TryGetProperty("processId", out var value) || !value.TryGetInt32(out var value2) || value2 != processId)
					{
						throw new InvalidOperationException("最强AI2.1 的炉石进程绑定已改变。");
					}
					if (bridgeResponse.Data.TryGetProperty("directory", out var value3) && value3.ValueKind == JsonValueKind.String)
					{
						string text = value3.GetString();
						if (text != null && !string.IsNullOrWhiteSpace(text))
						{
							return text;
						}
					}
				}
				else
				{
					string? error = bridgeResponse.Error;
					if (error == null || !error.Contains("timed out", StringComparison.OrdinalIgnoreCase))
					{
						break;
					}
				}
				await Task.Delay(TimeSpan.FromSeconds(1.0), deadline.Token).ConfigureAwait(continueOnCapturedContext: false);
			}
			throw new InvalidOperationException("最强AI2.1 读取本账号炉石日志目录失败。");
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
		{
			throw new TimeoutException("最强AI2.1 等待本账号炉石日志目录就绪超时。");
		}
	}

	public async Task InitializeAsync(int hearthstoneProcessId, CancellationToken cancellationToken)
	{
		_profile = await Task.Run(() => NeteaseDirectRequestProfileStore.Load().AuthenticationOnly(), cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		await Task.Run((Action)NeteaseZlibCodec.WarmUp, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		UnityBridgeClient client = _unityBridgeClient;
		if (client == null || client.MatchFileProcessId <= 0)
		{
			await _tracker.InitializeAsync(hearthstoneProcessId, _profile.BattleTag, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		}
		else
		{
			if (client.MatchFileProcessId != hearthstoneProcessId)
			{
				throw new InvalidOperationException("最强AI2.1 的炉石进程绑定已改变。");
			}
			string sessionDirectory = await ReadOwnLogSessionAsync(hearthstoneProcessId, (CancellationToken token) => client.SendAsync("matchLogSession", null, 5000, token), cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			using Process process = Process.GetProcessById(hearthstoneProcessId);
			string powerLogPath = HearthstoneNativeReader.BindPowerLogPath(Path.GetDirectoryName(process.MainModule.FileName), sessionDirectory);
			await ((NeteasePowerLogStateTracker)_tracker).InitializeBoundAsync(hearthstoneProcessId, _profile.BattleTag, powerLogPath, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		}
		if (!(_tracker is Ai3PredictStateSource))
		{
			_prefetchLoop = Task.Run(() => PrefetchLoopAsync(_lifetimeCancellation.Token), CancellationToken.None);
		}
		Log?.Invoke($"最强AI2.0 已加载当前用户 DPAPI 鉴权：协议=HTTPS/HTTP1.1，接口=/hs/predict/{(_arenaVariant.HasValue ? "arena_substep" : "standard_substep")}，编解码={((_profile.Rc4Key.Length == 16 || _profile.Rc4State.Length == 256) ? "RC4可扩展流" : $"兼容密钥流{_profile.XorStream.Length}字节")}，采集时间={_profile.CapturedAt:yyyy-MM-dd HH:mm:ss}；未输出 cookie/sid/会话键。");
	}

	public void SuspendForAuthenticationRecovery()
	{
		lock (_sync)
		{
			_profile = null;
			_requestGeneration++;
			_lastRequest = null;
			_mulliganRequest = null;
			ClearPendingRawRecommendationLocked();
			ClearPrefetchedChoiceLocked();
		}
	}

	public async Task ReloadProfileAsync(CancellationToken cancellationToken)
	{
		_ai3RequestCache?.Clear();
		NeteaseDirectRequestProfile neteaseDirectRequestProfile = await Task.Run(() => NeteaseDirectRequestProfileStore.Load().AuthenticationOnly(), cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		lock (_sync)
		{
			_profile = neteaseDirectRequestProfile;
			_requestGeneration++;
			_requestUuid = NewRequestUuid();
			_predictorSessionBootstrapped = false;
			_lastRequest = null;
			_mulliganRequest = null;
			_lastRequestStartedAt = DateTimeOffset.MinValue;
			_lastAcceptedActionStatePayload = null;
			_lastAcceptedActionCardGroup = "";
			_lastExecutedOptionsPacketId = 0;
			_lastExecutedSourceEntityId = 0;
			_lastExecutedPriorityEntityId = 0;
			_lastExecutedPriorityEntityBaseline = 0L;
			_lastExecutedActionType = ConstructedActionType.Wait;
			_lastRecommendationActionSequences = new Dictionary<int, long>();
			_lastPrefetchRevision = 0L;
			_lastPrefetchFingerprint = "";
			_activePrefetchRevision = 0L;
			_activePrefetchFingerprint = "";
			ClearPendingRawRecommendationLocked();
			ClearPrefetchedChoiceLocked();
			_stableSessionRequestGate = new SemaphoreSlim(1, 1);
		}
		Log?.Invoke($"最强AI2.0 已热重载盒子新鉴权并重建预测会话；采集时间={neteaseDirectRequestProfile.CapturedAt:yyyy-MM-dd HH:mm:ss}，" + "未输出 cookie/sid/会话键。");
	}

	public Task<IReadOnlyList<NeteaseBoxRecommendationObservation>> ReadAsync(int desiredOptionId, CancellationToken cancellationToken)
	{
		lock (_sync)
		{
			ConstructedGameState? state = _state;
			if ((object)state != null && state.Phase == ConstructedPhase.Mulligan && _mulliganRequest != null)
			{
				return _mulliganRequest;
			}
			ConstructedGameState? state2 = _state;
			if ((object)state2 != null && state2.Phase == ConstructedPhase.LocalTurn && _pendingRawActions.Count > 0)
			{
				if (_pendingRawOptionId == desiredOptionId && !(DateTimeOffset.UtcNow >= _pendingRawExpiresAt))
				{
					NeteaseBoxRecommendation neteaseBoxRecommendation = MapRecommendation(_pendingRawActions, _state, _pendingRawOptionId, _pendingRawChoiceId, null, int.MaxValue, _arenaVariant.HasValue || _tracker is Ai3PredictStateSource);
					NeteaseBoxRecommendationObservation item = new NeteaseBoxRecommendationObservation(neteaseBoxRecommendation, DateTimeOffset.UtcNow, 0, 0uL);
					_lastKey = new RequestKey(desiredOptionId, _stateRevision);
					_lastRequestStartedAt = DateTimeOffset.UtcNow;
					_lastRequest = Task.FromResult((IReadOnlyList<NeteaseBoxRecommendationObservation>)new _003C_003Ez__ReadOnlySingleElementList<NeteaseBoxRecommendationObservation>(item));
					if (neteaseBoxRecommendation.Data.Count > 0)
					{
						_lastRecommendationActionSequences = SnapshotActionSequences(_tracker.GetSnapshot());
						ClearPendingRawRecommendationLocked();
						Log?.Invoke($"最强AI2.0 已在客户端动作投影补齐后直接复用 optionId={desiredOptionId} 的首次 A 打法；网络重请=0。");
						if (string.Equals(Environment.GetEnvironmentVariable("HSAUTO_AI2_COMPARE_BOX"), "1", StringComparison.Ordinal))
						{
							Log?.Invoke("AI2_COMPARE_DIRECT " + SerializeComparisonRecommendation(neteaseBoxRecommendation));
						}
					}
					else if (_ai3Journal != null && !_pendingRawDiagnosticRecorded && _pendingRawExpiresAt - DateTimeOffset.UtcNow < TimeSpan.FromSeconds(7.0))
					{
						_pendingRawDiagnosticRecorded = true;
						_ai3Journal.Unmapped(desiredOptionId, _pendingRawActions, _state, deferred: true);
					}
					return _lastRequest;
				}
				ClearPendingRawRecommendationLocked();
			}
			RequestKey requestKey = new RequestKey(desiredOptionId, _stateRevision);
			if (_lastRequest != null && requestKey == _lastKey && (!_lastRequest.IsCompleted || _lastRequest.IsCompletedSuccessfully || (DateTimeOffset.UtcNow - _lastRequestStartedAt < TimeSpan.FromMilliseconds(1200.0) && !NeteaseSnapshotRefreshRequiredException.IsRefreshFailure(_lastRequest))))
			{
				return _lastRequest;
			}
			_lastKey = requestKey;
			_lastRequestStartedAt = DateTimeOffset.UtcNow;
			long requestGeneration = _requestGeneration;
			_lastRequest = RequestWithDeadlineAsync(desiredOptionId, _state ?? throw new InvalidOperationException("最强AI2.0 尚未收到客户端局面。"), requestGeneration, cancellationToken);
			if (_state.Phase == ConstructedPhase.Mulligan)
			{
				_mulliganRequest = _lastRequest;
				ClearFailedMulliganRequestAsync(_lastRequest);
			}
			return _lastRequest;
		}
	}

	private async Task ClearFailedMulliganRequestAsync(Task<IReadOnlyList<NeteaseBoxRecommendationObservation>> request)
	{
		try
		{
			await request.ConfigureAwait(continueOnCapturedContext: false);
		}
		catch (Exception ex) when (!HsAuto.Core.Monitoring.MemoryFailure.Is(ex))
		{
			lock (_sync)
			{
				if (_mulliganRequest == request)
				{
					_mulliganRequest = null;
				}
			}
		}
	}

	public Task<IReadOnlyList<NeteaseBoxRecommendationObservation>> RefreshAsync(int desiredOptionId, CancellationToken cancellationToken)
	{
		return ReadAsync(desiredOptionId, cancellationToken);
	}

	private async Task<IReadOnlyList<NeteaseBoxRecommendationObservation>> RequestWithDeadlineAsync(int desiredOptionId, ConstructedGameState state, long requestGeneration, CancellationToken cancellationToken)
	{
		await YieldBeforeRequestBodyAsync();
		using CancellationTokenSource requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCancellation.Token);
		requestCancellation.CancelAfter(FormalRequestDeadline);
		Task<IReadOnlyList<NeteaseBoxRecommendationObservation>> request = RequestAsync(desiredOptionId, state, requestGeneration, requestCancellation.Token);
		try
		{
			return await WaitForRequestDeadlineAsync(request, FormalRequestDeadline, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		}
		catch (Exception ex) when (!HsAuto.Core.Monitoring.MemoryFailure.Is(ex) && ((Func<bool>)delegate
		{
			// Could not convert BlockContainer to single expression
			bool flag = !cancellationToken.IsCancellationRequested;
			if (flag)
			{
				flag = ((ex is TimeoutException || ex is OperationCanceledException) ? true : false);
			}
			return flag;
		}).Invoke())
		{
			requestCancellation.Cancel();
			RecoverTimedOutRequest(requestGeneration, desiredOptionId);
			throw new InvalidOperationException($"最强AI2.0 optionId={desiredOptionId} 正式请求超过 {FormalRequestDeadline.TotalSeconds:0} 秒，" + "已取消阻塞任务并切换全新预测会话；下一轮立即重试当前客户端局面。", ex);
		}
	}

	internal static async Task<T> WaitForRequestDeadlineAsync<T>(Task<T> request, TimeSpan deadline, CancellationToken cancellationToken)
	{
		return await request.WaitAsync(deadline, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
	}

	internal static ConfiguredTaskAwaitable YieldBeforeRequestBodyAsync()
	{
		return Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
	}

	private void RecoverTimedOutRequest(long requestGeneration, int desiredOptionId)
	{
		lock (_sync)
		{
			if (requestGeneration != _requestGeneration)
			{
				return;
			}
			_requestGeneration++;
			_ai3RequestCache?.Clear();
			_requestUuid = NewRequestUuid();
			_predictorSessionBootstrapped = false;
			_lastRequest = null;
			_mulliganRequest = null;
			_lastAcceptedActionStatePayload = null;
			_lastAcceptedActionCardGroup = "";
			_lastPrefetchRevision = 0L;
			_lastPrefetchFingerprint = "";
			_activePrefetchRevision = 0L;
			_activePrefetchFingerprint = "";
			ClearPendingRawRecommendationLocked();
			ClearPrefetchedChoiceLocked();
			_stableSessionRequestGate = new SemaphoreSlim(1, 1);
		}
		Log?.Invoke($"最强AI2.0 optionId={desiredOptionId} 请求看门狗已恢复：取消旧会话并启用新的串行请求通道。");
	}

	public void NotifyActionExecutionSucceeded(ConstructedGameState state, ConstructedAction action)
	{
		lock (_sync)
		{
			_attackSamplingPacing.RecordSuccess(state, action, DateTimeOffset.UtcNow);
		}
		_ai3Journal?.Executed(CurrentRequestUuid, state, action);
		ConstructedActionType type = action.Type;
		if (((uint)type > 1u && type != ConstructedActionType.CancelPendingInput) || 1 == 0)
		{
			_ai3RequestCache?.Clear();
		}
		ObserveArenaAnimationAction(state, action);
		if (ShouldClearLastActionSynchronization(action.Type))
		{
			lock (_sync)
			{
				_lastExecutedOptionsPacketId = 0;
				_lastExecutedSourceEntityId = 0;
				_lastExecutedPriorityEntityId = 0;
				_lastExecutedPriorityEntityBaseline = 0L;
				_lastExecutedActionType = ConstructedActionType.Wait;
				ClearPrefetchedChoiceLocked();
			}
		}
		else if (state.Phase == ConstructedPhase.LocalTurn)
		{
			lock (_sync)
			{
				_lastExecutedOptionsPacketId = ReadTagInt(state, "unity.optionsPacketId", 0);
				_lastExecutedSourceEntityId = ParseEntityId(action.SourceEntityId ?? "");
				_lastExecutedActionType = action.Type;
				int num = ParseEntityId(action.TargetEntityId ?? "");
				_lastExecutedPriorityEntityId = ((num > 0) ? num : _lastExecutedSourceEntityId);
				_lastExecutedPriorityEntityBaseline = _lastRecommendationActionSequences.GetValueOrDefault(_lastExecutedPriorityEntityId, 0L);
			}
		}
		Log?.Invoke("最强AI2.0 已完成本次 A打法首步；等待新的 OptionsPacket 后按盒子节奏重新请求当前局面。");
		if (action.Type == ConstructedActionType.EndTurn && !(_tracker is Ai3PredictStateSource))
		{
			NeteaseDirectRequestProfile profile;
			Dictionary<string, object> lastAcceptedActionStatePayload;
			string lastAcceptedActionCardGroup;
			lock (_sync)
			{
				profile = _profile;
				lastAcceptedActionStatePayload = _lastAcceptedActionStatePayload;
				lastAcceptedActionCardGroup = _lastAcceptedActionCardGroup;
			}
			if ((object)profile != null && lastAcceptedActionStatePayload != null && !string.IsNullOrWhiteSpace(lastAcceptedActionCardGroup))
			{
				_postActionPrefetch = RunPostActionTransitionAsync(state, lastAcceptedActionStatePayload, lastAcceptedActionCardGroup, profile, _lifetimeCancellation.Token);
			}
		}
	}

	public async ValueTask DisposeAsync()
	{
		await _lifetimeCancellation.CancelAsync().ConfigureAwait(continueOnCapturedContext: false);
		if (_arenaAnimationWorker != null)
		{
			try
			{
				await _arenaAnimationWorker.ConfigureAwait(continueOnCapturedContext: false);
			}
			catch (OperationCanceledException)
			{
			}
		}
		if (_prefetchLoop != null)
		{
			try
			{
				await _prefetchLoop.ConfigureAwait(continueOnCapturedContext: false);
			}
			catch (OperationCanceledException)
			{
			}
		}
		if (_postActionPrefetch != null)
		{
			try
			{
				await _postActionPrefetch.ConfigureAwait(continueOnCapturedContext: false);
			}
			catch (OperationCanceledException)
			{
			}
		}
		if (_activeChoicePrefetch != null)
		{
			try
			{
				await _activeChoicePrefetch.ConfigureAwait(continueOnCapturedContext: false);
			}
			catch (OperationCanceledException)
			{
			}
		}
		await _tracker.DisposeAsync().ConfigureAwait(continueOnCapturedContext: false);
		if (_ai3Journal != null)
		{
			await _ai3Journal.DisposeAsync().ConfigureAwait(continueOnCapturedContext: false);
		}
		_httpClient.Dispose();
		_cardGroupLoadSync.Dispose();
		_stableSessionRequestGate.Dispose();
		_lifetimeCancellation.Dispose();
	}

	private async Task<IReadOnlyList<NeteaseBoxRecommendationObservation>> RequestAsync(int desiredOptionId, ConstructedGameState state, long requestGeneration, CancellationToken cancellationToken)
	{
		NeteaseDirectRequestProfile profile = _profile ?? throw new InvalidOperationException("最强AI2.0 未初始化。");
		ConstructedPhase phase = state.Phase;
		if (((uint)(phase - 2) > 1u && (uint)(phase - 5) > 1u) || 1 == 0)
		{
			throw new InvalidOperationException($"最强AI2.0 不会在 {state.Phase} 阶段发送推荐请求。");
		}
		if (state.Phase == ConstructedPhase.LocalTurn && ReadTagInt(state, "unity.optionsPacketId", desiredOptionId) <= 0)
		{
			throw new InvalidOperationException("最强AI2.0 等待当前 OptionsPacket，尚未向接口发送旧局面。");
		}
		string cardGroup = await EnsureCardGroupAsync(profile, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		NeteasePredictStateSnapshot snapshot = await WaitForSettledSnapshotAsync(state, desiredOptionId, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		Dictionary<string, object?> statePayload = BuildBaseStatePayload(snapshot, state, profile, LastExecutedSourceEntityId());
		string stateFingerprint = ComputeStateFingerprint(statePayload, cardGroup);
		int requestedChoiceId = 0;
		if (state.Phase == ConstructedPhase.Mulligan)
		{
			if (snapshot.ChoiceId <= 0 || !string.Equals(snapshot.ChoiceType, "MULLIGAN", StringComparison.OrdinalIgnoreCase))
			{
				throw new InvalidOperationException("最强AI2.0 等待 Power.log 补齐当前起手 choiceId，尚未发送请求。");
			}
			if (snapshot.IsBoxCompatible)
			{
				statePayload = BuildChoiceStatePayload(statePayload, snapshot);
				Log?.Invoke($"最强AI3.0 原生起手包：choiceId={snapshot.ChoiceId}，候选={string.Join(',', snapshot.ChoiceEntityIds ?? Array.Empty<int>())}。");
			}
			else
			{
				IReadOnlyList<ConstructedEntity> readOnlyList = OrderCardsByPredictorGroup(MulliganChoiceCards(state), snapshot.Entities, "my_hands");
				Dictionary<string, object> input = new Dictionary<string, object>
				{
					["source_entity_id"] = ((snapshot.ChoiceSourceEntityId > 0) ? snapshot.ChoiceSourceEntityId : FindGameEntityId(snapshot)),
					["entities"] = (from entity in readOnlyList
						select ParseEntityId(entity.EntityId) into id
						where id > 0
						select id).ToArray(),
					["count_max"] = readOnlyList.Count,
					["count_min"] = 0,
					["choice_type"] = "MULLIGAN"
				};
				statePayload = BuildActionStatePayload(statePayload, "choices_id", snapshot.ChoiceId, "choices", input);
				Log?.Invoke($"最强AI2.0 起手请求：choiceId={snapshot.ChoiceId}，source={snapshot.ChoiceSourceEntityId}，候选实体={string.Join(',', readOnlyList.Select((ConstructedEntity entity) => entity.EntityId))}，count=0..{readOnlyList.Count}。");
			}
		}
		else
		{
			phase = state.Phase;
			if ((uint)(phase - 5) <= 1u)
			{
				IReadOnlyList<ConstructedEntity> source = ((state.ChoiceOptions.Count > 0) ? state.ChoiceOptions : state.DiscoverOptions);
				int num = ReadTagInt(state, "unity.targetChoiceId", 0);
				int num2 = ((num > 0) ? num : snapshot.ChoiceId);
				if (num2 <= 0 || snapshot.ChoiceId != num2 || snapshot.ChoiceSourceEntityId <= 0)
				{
					throw new InvalidOperationException($"最强AI2.0 等待 Power.log 补齐当前选择包：客户端={num}，日志={snapshot.ChoiceId}/{snapshot.ChoiceSourceEntityId}/{snapshot.ChoiceType}，尚未发送请求。");
				}
				requestedChoiceId = num2;
				if (_arenaAnimationRequests != null)
				{
					lock (_sync)
					{
						_arenaChoiceRewindSequence = snapshot.RewindSequence;
					}
				}
				statePayload = BuildChoiceStatePayload(statePayload, snapshot, (from entity in source
					select ParseEntityId(entity.EntityId) into id
					where id > 0
					select id).ToArray());
			}
			else
			{
				if (!snapshot.IsBoxCompatible && state.Phase == ConstructedPhase.LocalTurn && state.Turn > 1 && IsPredictorSessionBootstrapped())
				{
					await EnsureStatePrefetchedAsync(statePayload, snapshot.StateRevision, stateFingerprint, cardGroup, profile, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
				}
				statePayload = BuildActionStatePayload(statePayload, "options_id", desiredOptionId, "options", ResolveOptions(snapshot, state, desiredOptionId, (snapshot.PriorityEntityId > 0) ? snapshot.PriorityEntityId : LastExecutedPriorityEntityId()));
			}
		}
		Stopwatch stopwatch = Stopwatch.StartNew();
		long ai3HttpBefore = Interlocked.Read(in _ai3HttpRequestCount);
		string bootstrapUuid = null;
		long acceptedStateRevision = snapshot.StateRevision;
		string acceptedStateFingerprint = stateFingerprint;
		PrefetchedChoiceResult prefetchedChoiceResult = ((requestedChoiceId <= 0) ? null : (await WaitForPrefetchedChoiceAsync(requestedChoiceId, cancellationToken).ConfigureAwait(continueOnCapturedContext: false)));
		PrefetchedChoiceResult prefetchedChoiceResult2 = prefetchedChoiceResult;
		byte[] json;
		PredictResponse wrapper;
		int requestCount;
		if ((object)prefetchedChoiceResult2 != null)
		{
			json = prefetchedChoiceResult2.Json;
			wrapper = prefetchedChoiceResult2.Response;
			requestCount = 0;
			bootstrapUuid = prefetchedChoiceResult2.BootstrapUuid;
			acceptedStateRevision = prefetchedChoiceResult2.StateRevision;
			acceptedStateFingerprint = prefetchedChoiceResult2.StateFingerprint;
			Log?.Invoke($"最强AI2.0 已复用 Power.log 选择包 choiceId={requestedChoiceId} 的盒子时序后台结果；界面阶段网络重请=0，提前 {prefetchedChoiceResult2.LeadTime.TotalMilliseconds:0}ms。");
		}
		else if (!IsPredictorSessionBootstrapped())
		{
			BootstrapResult bootstrapResult = await BootstrapPredictorSessionAsync(statePayload, cardGroup, profile, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			json = bootstrapResult.Json;
			wrapper = bootstrapResult.Response;
			requestCount = bootstrapResult.RequestCount;
			bootstrapUuid = bootstrapResult.Uuid;
		}
		else
		{
			json = JsonSerializer.SerializeToUtf8Bytes(BuildRequestObject(statePayload, cardGroup, profile), JsonOptions);
			SemaphoreSlim requestGate = Volatile.Read(in _stableSessionRequestGate);
			await requestGate.WaitAsync(cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			try
			{
				(wrapper, requestCount) = await SendRecommendationWithBoxCadenceAsync(json, profile, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			}
			finally
			{
				requestGate.Release();
			}
			FreshSessionRetryReason retryReason = ClassifyFreshSessionRetry(wrapper, state.Phase);
			if (!IsSuccessfulResponse(wrapper, requireRecommendation: true) && retryReason != FreshSessionRetryReason.None)
			{
				BootstrapResult bootstrapResult2 = await BootstrapPredictorSessionAsync(statePayload, cardGroup, profile, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
				json = bootstrapResult2.Json;
				wrapper = bootstrapResult2.Response;
				requestCount += bootstrapResult2.RequestCount;
				bootstrapUuid = bootstrapResult2.Uuid;
				if (IsSuccessfulResponse(wrapper, requireRecommendation: true))
				{
					Log?.Invoke((retryReason == FreshSessionRetryReason.ChoiceStepMismatch) ? "最强AI2.0 当前预测会话未接入本次选择步骤，已切换健康会话并成功重发同一选择。" : "最强AI2.0 当前预测工作节点异常，已立即切换健康会话并成功重发同一局面。");
				}
			}
		}
		IReadOnlyList<PredictAction> actions = wrapper.Result?.Rec ?? Array.Empty<PredictAction>();
		if (IsSuccessfulResponse(wrapper, requireRecommendation: true) && !(_tracker is Ai3PredictStateSource) && ShouldVerifyUnexpectedEndTurn(state, ReturnsOnlyEndTurn(actions)))
		{
			Log?.Invoke($"最强AI2.0 检测到接口在 optionId={desiredOptionId} 仍有客户端合法动作时返回空过，" + "立即用全新预测会话复核同一局面。");
			BootstrapResult bootstrapResult3 = await BootstrapPredictorSessionAsync(statePayload, cardGroup, profile, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			requestCount += bootstrapResult3.RequestCount;
			IReadOnlyList<PredictAction> actions2 = bootstrapResult3.Response.Result?.Rec ?? Array.Empty<PredictAction>();
			if (IsSuccessfulResponse(bootstrapResult3.Response, requireRecommendation: true) && !ReturnsOnlyEndTurn(actions2))
			{
				json = bootstrapResult3.Json;
				wrapper = bootstrapResult3.Response;
				bootstrapUuid = bootstrapResult3.Uuid;
				Log?.Invoke("最强AI2.0 新会话复核返回了可执行 A 打法，已拒绝错误空过并切换到该会话。");
			}
			else
			{
				Log?.Invoke("最强AI2.0 新会话对同一完整局面仍返回空过，保留原会话并接受该 A 打法。");
			}
		}
		SavePayloadDiagnostic(json);
		SaveComparisonRequestDiagnostic(json, desiredOptionId, state);
		int value = NeteaseZlibCodec.Compress(json).Length;
		if (wrapper.Status)
		{
			PredictResult? result = wrapper.Result;
			if ((object)result != null && result.Status == 200)
			{
				lock (_sync)
				{
					if (requestGeneration != _requestGeneration)
					{
						throw new InvalidOperationException($"最强AI2.0 已丢弃 optionId={desiredOptionId} 的过期请求结果。");
					}
					if (!string.IsNullOrWhiteSpace(bootstrapUuid))
					{
						_requestUuid = bootstrapUuid;
					}
					_predictorSessionBootstrapped = true;
					_lastPrefetchRevision = acceptedStateRevision;
					_lastPrefetchFingerprint = acceptedStateFingerprint;
					_lastPrefetchSucceededAt = DateTimeOffset.UtcNow;
					if (state.Phase == ConstructedPhase.LocalTurn)
					{
						_lastAcceptedActionStatePayload = statePayload;
						_lastAcceptedActionCardGroup = cardGroup;
					}
				}
				SaveStateDiagnostic(statePayload, successful: true);
				CacheWinRate(wrapper, stateFingerprint, requestGeneration);
				lock (_sync)
				{
					if (_turnWinRateCaptureEnabled && requestGeneration == _requestGeneration && state.Phase == ConstructedPhase.LocalTurn)
					{
						_formalWinRate = ReadWinRatePercent(wrapper);
						_formalWinRateStateKey = NeteaseDirectTurnWinRateCheck.StateKey(state);
						_formalWinRateGeneration = requestGeneration;
						_formalWinRateCapturedAt = DateTimeOffset.UtcNow;
					}
				}
				actions = wrapper.Result.Rec ?? Array.Empty<PredictAction>();
				NeteaseBoxRecommendation neteaseBoxRecommendation = MapRecommendation(actions, state, desiredOptionId, snapshot.ChoiceId, snapshot.Entities, snapshot.ChoiceCountMax, _arenaVariant.HasValue || _tracker is Ai3PredictStateSource);
				if (state.Phase == ConstructedPhase.LocalTurn && actions.Count > 0 && neteaseBoxRecommendation.Data.Count == 0)
				{
					_ai3Journal?.Unmapped(desiredOptionId, actions, state, deferred: false);
					lock (_sync)
					{
						_pendingRawActions = actions.ToArray();
						_pendingRawOptionId = desiredOptionId;
						_pendingRawChoiceId = snapshot.ChoiceId;
						_pendingRawExpiresAt = DateTimeOffset.UtcNow.AddSeconds(15.0);
						_pendingRawDiagnosticRecorded = false;
					}
					Log?.Invoke($"最强AI2.0 已缓存 optionId={desiredOptionId} 的首次 A 打法，等待客户端可执行动作投影；暂不重发请求。");
				}
				else if (state.Phase == ConstructedPhase.LocalTurn)
				{
					lock (_sync)
					{
						if (_pendingRawOptionId == desiredOptionId)
						{
							ClearPendingRawRecommendationLocked();
						}
					}
				}
				if (state.Phase == ConstructedPhase.Mulligan && neteaseBoxRecommendation.Data.Count == 0)
				{
					throw new InvalidOperationException(neteaseBoxRecommendation.Error);
				}
				stopwatch.Stop();
				Log?.Invoke($"最强AI2.0 直接推荐 optionId={desiredOptionId}：HTTP {stopwatch.Elapsed.TotalMilliseconds:0}ms，正式请求={((_ai3RequestCache == null) ? requestCount : (Interlocked.Read(in _ai3HttpRequestCount) - ai3HttpBefore))}，局面={json.Length}/{value}字节，原始动作={actions.Count}，A打法映射={neteaseBoxRecommendation.Data.Count}；盒子内存读取=0。");
				Log?.Invoke("最强AI2.0 A打法原始序列：" + string.Join(" -> ", actions.Select((PredictAction action) => $"option={action.OptionId}/source={action.OptionEntityId}/target={action.TargetEntityId}/subId={action.SubOptionId}/subEntity={action.SubOptionEntityId}/pos={action.Position}/targetSide={DescribeRawTargetSide(state, action.TargetEntityId)}/chosen={string.Join(',', action.Chosen)}")));
				if (neteaseBoxRecommendation.Data.Count > 0 && string.Equals(Environment.GetEnvironmentVariable("HSAUTO_AI2_COMPARE_BOX"), "1", StringComparison.Ordinal))
				{
					Log?.Invoke("AI2_COMPARE_DIRECT " + SerializeComparisonRecommendation(neteaseBoxRecommendation));
				}
				if (actions.Any((PredictAction action) => action.Extra.Count > 0))
				{
					Log?.Invoke("最强AI2.0 A打法扩展字段：" + JsonSerializer.Serialize(actions, JsonOptions));
				}
				NeteaseBoxRecommendationObservation item = new NeteaseBoxRecommendationObservation(neteaseBoxRecommendation, DateTimeOffset.UtcNow, 0, 0uL);
				if (neteaseBoxRecommendation.Data.Count > 0)
				{
					lock (_sync)
					{
						_lastRecommendationActionSequences = SnapshotActionSequences(snapshot);
					}
				}
				return new _003C_003Ez__ReadOnlySingleElementList<NeteaseBoxRecommendationObservation>(item);
			}
		}
		SaveStateDiagnostic(statePayload, successful: false);
		throw new InvalidOperationException($"最强AI2.0 接口拒绝当前局面参数：{wrapper.Msg} (ret={wrapper.Ret})。");
	}

	private static string SerializeComparisonRecommendation(NeteaseBoxRecommendation recommendation)
	{
		return JsonSerializer.Serialize(new
		{
			ChoiceId = recommendation.ChoiceId,
			OptionId = recommendation.OptionId,
			TurnNum = recommendation.TurnNum,
			Status = recommendation.Status,
			Error = recommendation.Error,
			Data = recommendation.Data.Select((NeteaseBoxRecommendedAction action) => new
			{
				ActionName = action.ActionName,
				Card = SafeRawTextOrNull(action.Card),
				Target = SafeRawTextOrNull(action.Target),
				OppTarget = SafeRawTextOrNull(action.OppTarget),
				TargetHero = SafeRawTextOrNull(action.TargetHero),
				OppTargetHero = SafeRawTextOrNull(action.OppTargetHero),
				HyphenTarget = SafeRawTextOrNull(action.HyphenTarget),
				HyphenOppTarget = SafeRawTextOrNull(action.HyphenOppTarget),
				HyphenTargetHero = SafeRawTextOrNull(action.HyphenTargetHero),
				HyphenOppTargetHero = SafeRawTextOrNull(action.HyphenOppTargetHero),
				SubOption = SafeRawTextOrNull(action.SubOption),
				Position = action.Position,
				UsingDisguised = action.UsingDisguised
			})
		}, JsonOptions);
	}

	private static string? SafeRawTextOrNull(JsonElement element)
	{
		if (element.ValueKind != JsonValueKind.Undefined)
		{
			return element.GetRawText();
		}
		return null;
	}

	private static void SaveComparisonRequestDiagnostic(byte[] requestJson, int desiredOptionId, ConstructedGameState state)
	{
		if (!string.Equals(Environment.GetEnvironmentVariable("HSAUTO_AI2_COMPARE_BOX"), "1", StringComparison.Ordinal))
		{
			return;
		}
		try
		{
			string text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HsAuto", "research", $"ai2-direct-wire-{Environment.ProcessId}");
			Directory.CreateDirectory(text);
			long value = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
			string value2 = state.Phase.ToString().Replace(' ', '_');
			File.WriteAllBytes(Path.Combine(text, $"{value}-option-{desiredOptionId}-turn-{state.Turn}-{value2}.json"), requestJson);
		}
		catch (Exception ex) when (!HsAuto.Core.Monitoring.MemoryFailure.Is(ex))
		{
		}
	}

	internal static Dictionary<string, object?> BuildBaseStatePayload(NeteasePredictStateSnapshot snapshot, ConstructedGameState state, NeteaseDirectRequestProfile profile, int lastExecutedSourceEntityId = 0)
	{
		IReadOnlyDictionary<string, object> value = (snapshot.IsBoxCompatible ? snapshot.Entities : NormalizeEntities(snapshot.Entities, state, profile.HearthstoneBuildNumber, snapshot.ChoiceSourceEntityId, snapshot.ChoiceType, lastExecutedSourceEntityId));
		return new Dictionary<string, object>
		{
			["entities"] = value,
			["played_cards"] = snapshot.PlayedCards,
			["deck_card_counter"] = snapshot.DeckCardCounter
		};
	}

	internal static Dictionary<string, object?> BuildActionStatePayload(Dictionary<string, object?> baseState, string inputIdName, object inputId, string inputName, object input)
	{
		return new Dictionary<string, object>
		{
			[inputIdName] = inputId,
			["entities"] = baseState["entities"],
			[inputName] = input,
			["played_cards"] = baseState["played_cards"],
			["deck_card_counter"] = baseState["deck_card_counter"]
		};
	}

	internal static Dictionary<string, object?> BuildChoiceStatePayload(Dictionary<string, object?> baseState, NeteasePredictStateSnapshot snapshot, IReadOnlyList<int>? fallbackEntityIds = null)
	{
		IReadOnlyList<int> choiceEntityIds = snapshot.ChoiceEntityIds;
		int[] value = ((choiceEntityIds != null && choiceEntityIds.Count > 0) ? snapshot.ChoiceEntityIds.Where((int id) => id > 0).Distinct().ToArray() : (fallbackEntityIds ?? Array.Empty<int>()).Where((int id) => id > 0).Distinct().ToArray());
		Dictionary<string, object> input = new Dictionary<string, object>
		{
			["source_entity_id"] = snapshot.ChoiceSourceEntityId,
			["entities"] = value,
			["count_max"] = (snapshot.IsBoxCompatible ? snapshot.ChoiceCountMax : ((snapshot.ChoiceCountMax <= 0) ? 1 : snapshot.ChoiceCountMax)),
			["count_min"] = (snapshot.IsBoxCompatible ? snapshot.ChoiceCountMin : ((snapshot.ChoiceCountMin <= 0) ? 1 : snapshot.ChoiceCountMin)),
			["choice_type"] = (string.IsNullOrWhiteSpace(snapshot.ChoiceType) ? "GENERAL" : snapshot.ChoiceType)
		};
		return BuildActionStatePayload(baseState, "choices_id", snapshot.ChoiceId, "choices", input);
	}

	internal static bool CanPrefetchChoicePacket(NeteasePredictStateSnapshot snapshot)
	{
		if (snapshot.ChoiceId > 0 && snapshot.ChoiceSourceEntityId > 0 && !string.Equals(snapshot.ChoiceType, "MULLIGAN", StringComparison.OrdinalIgnoreCase))
		{
			IReadOnlyList<int> choiceEntityIds = snapshot.ChoiceEntityIds;
			if (choiceEntityIds != null)
			{
				return choiceEntityIds.Count > 0;
			}
			return false;
		}
		return false;
	}

	private async Task PrefetchLoopAsync(CancellationToken cancellationToken)
	{
		using PeriodicTimer timer = new PeriodicTimer(PrefetchPollInterval);
		while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(continueOnCapturedContext: false))
		{
			NeteaseDirectRequestProfile profile = _profile;
			ConstructedGameState state;
			lock (_sync)
			{
				state = _state;
			}
			if ((object)profile == null || (object)state == null || !ShouldPrefetchPredictorState(state.Phase) || !IsPredictorSessionBootstrapped())
			{
				continue;
			}
			NeteasePredictStateSnapshot snapshot;
			try
			{
				snapshot = _tracker.GetSnapshot();
			}
			catch (InvalidOperationException)
			{
				continue;
			}
			if (snapshot.StateRevision == _lastPrefetchRevision || (snapshot.LastMutationAt != DateTimeOffset.MinValue && DateTimeOffset.UtcNow - snapshot.LastMutationAt < PowerLogSettleQuietPeriod))
			{
				continue;
			}
			try
			{
				string cardGroup = await EnsureCardGroupAsync(profile, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
				Dictionary<string, object> dictionary = BuildBaseStatePayload(snapshot, state, profile, LastExecutedSourceEntityId());
				string text = ComputeStateFingerprint(dictionary, cardGroup);
				if (CanPrefetchChoicePacket(snapshot))
				{
					await StartChoicePrefetch(snapshot, dictionary, text, cardGroup, profile).ConfigureAwait(continueOnCapturedContext: false);
				}
				else if (!string.Equals(text, _lastPrefetchFingerprint, StringComparison.Ordinal) && !string.Equals(text, _activePrefetchFingerprint, StringComparison.Ordinal))
				{
					await StartStatePrefetch(dictionary, snapshot.StateRevision, text, cardGroup, profile).ConfigureAwait(continueOnCapturedContext: false);
					goto IL_0329;
				}
			}
			catch (Exception ex2) when (!(ex2 is OperationCanceledException) && !HsAuto.Core.Monitoring.MemoryFailure.Is(ex2))
			{
				LogPrefetchError(ex2.Message);
				goto IL_0329;
			}
			continue;
			IL_0329:
			state = null;
		}
	}

	private async Task EnsureStatePrefetchedAsync(Dictionary<string, object?> statePayload, long revision, string fingerprint, string cardGroup, NeteaseDirectRequestProfile profile, CancellationToken cancellationToken)
	{
		DateTimeOffset deadline = DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(700.0);
		while (!string.Equals(_lastPrefetchFingerprint, fingerprint, StringComparison.Ordinal) && DateTimeOffset.UtcNow < deadline)
		{
			Task task = StartStatePrefetch(statePayload, revision, fingerprint, cardGroup, profile);
			TimeSpan timeSpan = deadline - DateTimeOffset.UtcNow;
			if (timeSpan <= TimeSpan.Zero)
			{
				break;
			}
			try
			{
				await task.WaitAsync(timeSpan, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			}
			catch (TimeoutException)
			{
				break;
			}
			catch (Exception ex2) when (!(ex2 is OperationCanceledException) && !HsAuto.Core.Monitoring.MemoryFailure.Is(ex2))
			{
				if (ex2 is NeteaseDirectAuthenticationException)
				{
					throw;
				}
				LogPrefetchError(ex2.Message);
				if (DateTimeOffset.UtcNow < deadline)
				{
					await Task.Delay(40, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
				}
			}
		}
	}

	private Task StartStatePrefetch(Dictionary<string, object?> statePayload, long revision, string fingerprint, string cardGroup, NeteaseDirectRequestProfile profile)
	{
		lock (_prefetchSync)
		{
			if (string.Equals(_lastPrefetchFingerprint, fingerprint, StringComparison.Ordinal))
			{
				return Task.CompletedTask;
			}
			Task activePrefetch = _activePrefetch;
			if (activePrefetch != null && !activePrefetch.IsCompleted)
			{
				return _activePrefetch;
			}
			_activePrefetchRevision = revision;
			_activePrefetchFingerprint = fingerprint;
			_activePrefetch = RunStatePrefetchAsync(statePayload, revision, fingerprint, cardGroup, profile, _lifetimeCancellation.Token);
			return _activePrefetch;
		}
	}

	private async Task RunStatePrefetchAsync(Dictionary<string, object?> statePayload, long revision, string fingerprint, string cardGroup, NeteaseDirectRequestProfile profile, CancellationToken cancellationToken)
	{
		await Task.Yield();
		long winRateGeneration;
		lock (_sync)
		{
			winRateGeneration = _requestGeneration;
		}
		try
		{
			Dictionary<string, object> value = BuildRequestObject(statePayload, cardGroup, profile);
			byte[] json = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
			Stopwatch stopwatch = Stopwatch.StartNew();
			SemaphoreSlim requestGate = Volatile.Read(in _stableSessionRequestGate);
			await requestGate.WaitAsync(cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			PredictResponse predictResponse;
			try
			{
				predictResponse = await SendPayloadAsync(json, profile, "winrate", cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			}
			finally
			{
				requestGate.Release();
			}
			stopwatch.Stop();
			_lastPrefetchRevision = revision;
			_lastPrefetchFingerprint = fingerprint;
			_lastPrefetchSucceededAt = DateTimeOffset.UtcNow;
			CacheWinRate(predictResponse, fingerprint, winRateGeneration);
			if (predictResponse.Status)
			{
				PredictResult? result = predictResponse.Result;
				if ((object)result != null && result.Status == 200)
				{
					Log?.Invoke($"最强AI2.0 后台局面预热 rev={revision}：HTTP {stopwatch.Elapsed.TotalMilliseconds:0}ms，单连接=1，局面={json.Length}字节；本次不等待 options、不执行动作。");
					return;
				}
			}
			LogPrefetchError($"已按盒子节奏单次提交 rev={revision}，服务端未生成动作：{predictResponse.Msg} (ret={predictResponse.Ret})；保留当前 UUID，等待下一份正式 OptionsPacket");
		}
		finally
		{
			lock (_prefetchSync)
			{
				if (string.Equals(_activePrefetchFingerprint, fingerprint, StringComparison.Ordinal))
				{
					_activePrefetch = null;
					_activePrefetchRevision = 0L;
					_activePrefetchFingerprint = "";
				}
			}
		}
	}

	private async Task RunPostActionTransitionAsync(ConstructedGameState state, Dictionary<string, object?> acceptedState, string cardGroup, NeteaseDirectRequestProfile profile, CancellationToken cancellationToken)
	{
		_ = 2;
		try
		{
			long beforeRevision = _tracker.GetSnapshot().StateRevision;
			DateTimeOffset deadline = DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(260.0);
			NeteasePredictStateSnapshot snapshot;
			do
			{
				await Task.Delay(25, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
				snapshot = _tracker.GetSnapshot();
			}
			while (snapshot.StateRevision == beforeRevision && DateTimeOffset.UtcNow < deadline);
			Dictionary<string, object> baseState = BuildBaseStatePayload(snapshot, state, profile, LastExecutedSourceEntityId());
			acceptedState.TryGetValue("options_id", out object optionsId);
			acceptedState.TryGetValue("options", out object value);
			baseState = BuildActionStatePayload(baseState, "options_id", optionsId ?? ((object)0), "options", value ?? Array.Empty<object>());
			byte[] json = JsonSerializer.SerializeToUtf8Bytes(BuildRequestObject(baseState, cardGroup, profile), JsonOptions);
			Stopwatch stopwatch = Stopwatch.StartNew();
			SemaphoreSlim requestGate = Volatile.Read(in _stableSessionRequestGate);
			await requestGate.WaitAsync(cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			PredictResponse predictResponse;
			try
			{
				predictResponse = await SendPayloadAsync(json, profile, "rec,winrate", cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			}
			finally
			{
				requestGate.Release();
			}
			stopwatch.Stop();
			if (predictResponse.Status)
			{
				PredictResult? result = predictResponse.Result;
				if ((object)result != null && result.Status == 200)
				{
					Log?.Invoke($"最强AI2.0 结束回合会话过渡：HTTP {stopwatch.Elapsed.TotalMilliseconds:0}ms，保留 options_id={optionsId}；随后仅发送对手局面。");
					return;
				}
			}
			LogPrefetchError($"结束回合过渡已单次提交，服务端未生成动作：{predictResponse.Msg} (ret={predictResponse.Ret})；" + "保留当前 UUID，继续发送后续局面");
		}
		catch (Exception ex) when (!(ex is OperationCanceledException) && !HsAuto.Core.Monitoring.MemoryFailure.Is(ex))
		{
			LogPrefetchError(ex.Message);
		}
	}

	internal static string ComputeStateFingerprint(Dictionary<string, object?> statePayload, string cardGroup = "")
	{
		return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new object[2] { statePayload, cardGroup }, JsonOptions)));
	}

	private Dictionary<string, object?> BuildRequestObject(Dictionary<string, object?> statePayload, string cardGroup, NeteaseDirectRequestProfile profile, string? explicitUuid = null)
	{
		string value;
		lock (_sync)
		{
			value = explicitUuid ?? _requestUuid;
		}
		Dictionary<string, object> dictionary = new Dictionary<string, object>();
		dictionary["type"] = "netreloaded";
		dictionary["uuid"] = value;
		dictionary["btag"] = _tracker.ResolveLocalBattleTag(profile.BattleTag);
		dictionary["data"] = new Dictionary<string, object>
		{
			["turns"] = new object[1]
			{
				new Dictionary<string, object> { ["processes"] = new object[1]
				{
					new Dictionary<string, object> { ["state"] = statePayload }
				} }
			},
			["extra_infos"] = new Dictionary<string, object> { ["cardgroup"] = cardGroup }
		};
		return dictionary;
	}

	private async Task<string> EnsureCardGroupAsync(NeteaseDirectRequestProfile profile, CancellationToken cancellationToken)
	{
		if (_arenaVariant.HasValue)
		{
			return await EnsureArenaCardGroupAsync(cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		}
		string deckName;
		string matchCardGroup;
		UnityBridgeClient bridgeClient;
		lock (_sync)
		{
			deckName = _requestedDeckName;
			matchCardGroup = _matchCardGroup;
			bridgeClient = _unityBridgeClient;
		}
		if (!string.IsNullOrWhiteSpace(matchCardGroup))
		{
			return matchCardGroup;
		}
		if (string.IsNullOrWhiteSpace(deckName))
		{
			if (bridgeClient != null)
			{
				throw new InvalidOperationException("最强AI2.0 尚未确认当前账号实际选中的套牌，请在大厅选定套牌后启动；已阻止发送空 cardgroup。");
			}
			return profile.CardGroup;
		}
		if (bridgeClient == null)
		{
			throw new InvalidOperationException("最强AI2.0 尚未绑定当前账号 UnityBridge，无法读取套牌 cardgroup。");
		}
		await _cardGroupLoadSync.WaitAsync(cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		try
		{
			lock (_sync)
			{
				if (_deckCardGroups.TryGetValue(deckName, out string value))
				{
					if (string.Equals(deckName, _requestedDeckName, StringComparison.OrdinalIgnoreCase))
					{
						_matchCardGroup = value;
					}
					return value;
				}
			}
			BridgeResponse bridgeResponse = await bridgeClient.SendAsync("constructedDeckCardGroup", new { deckName }, 5000, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			if (!bridgeResponse.Ok)
			{
				throw new InvalidOperationException("最强AI2.0 无法读取套牌 " + deckName + " 的 cardgroup：" + bridgeResponse.Error);
			}
			string text = ((bridgeResponse.Data.TryGetProperty("cardGroup", out var value2) && value2.ValueKind == JsonValueKind.String) ? (value2.GetString() ?? "") : "");
			int num = ((bridgeResponse.Data.TryGetProperty("deckSize", out var value3) && value3.TryGetInt32(out var value4)) ? value4 : 0);
			bool flag = string.IsNullOrWhiteSpace(text);
			if (!flag)
			{
				bool flag2 = ((num == 20 || num == 30 || num == 40) ? true : false);
				flag = !flag2;
			}
			if (flag)
			{
				throw new InvalidDataException("最强AI2.0 套牌 " + deckName + " 的 cardgroup 不完整。");
			}
			lock (_sync)
			{
				_deckCardGroups[deckName] = text;
				if (string.Equals(deckName, _requestedDeckName, StringComparison.OrdinalIgnoreCase))
				{
					_matchCardGroup = text;
				}
			}
			Log?.Invoke($"最强AI2.0 已从当前客户端读取套牌 {deckName}：{num} 张；cardgroup 已缓存且不输出内容。");
			return text;
		}
		finally
		{
			_cardGroupLoadSync.Release();
		}
	}

	internal void SetArenaVariant(ArenaVariant variant)
	{
		lock (_sync)
		{
			if (!_arenaVariant.HasValue)
			{
				throw new InvalidOperationException("This source is not an Arena strategy.");
			}
			if (_arenaVariant != variant)
			{
				_arenaVariant = variant;
				_matchCardGroup = "";
				_requestGeneration++;
				_ai3RequestCache?.Clear();
				_lastRequest = null;
				_mulliganRequest = null;
				ClearPendingRawRecommendationLocked();
			}
		}
	}

	private async Task<string> EnsureArenaCardGroupAsync(CancellationToken token)
	{
		await _cardGroupLoadSync.WaitAsync(token).ConfigureAwait(continueOnCapturedContext: false);
		try
		{
			UnityBridgeClient unityBridgeClient;
			ArenaVariant variant;
			string match;
			lock (_sync)
			{
				if (!string.IsNullOrWhiteSpace(_matchCardGroup))
				{
					return _matchCardGroup;
				}
				unityBridgeClient = _unityBridgeClient ?? throw new InvalidOperationException("更强AI3.0 尚未绑定当前账号的 UnityBridge。");
				variant = _arenaVariant.Value;
				match = _requestMatchKey;
			}
			BridgeResponse bridgeResponse = await unityBridgeClient.SendAsync("arenaDeckCardGroup", new
			{
				underground = (variant == ArenaVariant.Underground)
			}, 5000, token).ConfigureAwait(continueOnCapturedContext: false);
			if (!bridgeResponse.Ok)
			{
				throw new InvalidOperationException("更强AI3.0 竞技场套牌尚未就绪：" + bridgeResponse.Error);
			}
			string text = ((bridgeResponse.Data.TryGetProperty("cardGroup", out var value) && value.ValueKind == JsonValueKind.String) ? (value.GetString() ?? "") : "");
			if (string.IsNullOrWhiteSpace(text) || !bridgeResponse.Data.TryGetProperty("deckSize", out var value2) || !value2.TryGetInt32(out var value3) || value3 != 30)
			{
				throw new InvalidDataException("更强AI3.0 竞技场套牌尚未完整，等待补牌和弃牌完成。");
			}
			lock (_sync)
			{
				if (_arenaVariant != variant || _requestMatchKey != match)
				{
					throw new NeteaseSnapshotRefreshRequiredException("更强AI3.0 已丢弃上一场的竞技场套牌。");
				}
				_matchCardGroup = text;
			}
			Log?.Invoke("更强AI3.0 已读取本场竞技场的完整30张套牌；补牌弃牌后下一场重新读取。");
			return text;
		}
		finally
		{
			_cardGroupLoadSync.Release();
		}
	}

	private static string NewRequestUuid()
	{
		return $"{DateTime.Now:yyyyMMdd}_{Guid.NewGuid()}";
	}

	internal static bool ShouldPrefetchPredictorState(ConstructedPhase phase)
	{
		if ((uint)(phase - 3) <= 3u)
		{
			return true;
		}
		return false;
	}

	internal static bool ShouldVerifyUnexpectedEndTurn(ConstructedGameState state, bool returnsOnlyEndTurn)
	{
		if (!returnsOnlyEndTurn || state.Phase != ConstructedPhase.LocalTurn)
		{
			return false;
		}
		if (state.PredictorOptions.Any((ConstructedPredictorOption option) => string.Equals(option.Error, "NONE", StringComparison.OrdinalIgnoreCase) && !string.Equals(option.Type, "END_TURN", StringComparison.OrdinalIgnoreCase)))
		{
			return true;
		}
		return state.CurrentPlayableActions.Any((ConstructedAction action) =>
		{
			ConstructedActionType type = action.Type;
			bool flag = ((type == ConstructedActionType.Wait || (uint)(type - 15) <= 1u) ? true : false);
			return !flag;
		});
	}

	private static bool ReturnsOnlyEndTurn(IReadOnlyList<PredictAction> actions)
	{
		if (actions.Count == 1 && actions[0].OptionId == 0 && actions[0].OptionEntityId == 0 && actions[0].TargetEntityId == 0)
		{
			return actions[0].SubOptionEntityId == 0;
		}
		return false;
	}

	private async Task<PredictResponse> SendPayloadAsync(byte[] json, NeteaseDirectRequestProfile profile, string tasks, CancellationToken cancellationToken)
	{
		if (_tracker is Ai3PredictStateSource ai3PredictStateSource)
		{
			ai3PredictStateSource.ThrowIfMatchEnded();
		}
		if (_arenaAnimationRequests != null)
		{
			EnsureArenaRewindRequestIsCurrent(json);
		}
		long cacheGeneration = -1L;
		PredictResponse predictResponse = _ai3RequestCache?.Begin(json, tasks, out cacheGeneration);
		if ((object)predictResponse != null)
		{
			Log?.Invoke("最强AI3.0 原生局面和请求内容未变化，复用尚未执行的推荐；网络重请=0，执行前继续重新校验。");
			return predictResponse;
		}
		PredictResponse predictResponse2 = await SendPayloadUncachedAsync(json, profile, tasks, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		bool assemblyCompatibilityTried = false;
		if (_arenaVariant.HasValue && !predictResponse2.Status && predictResponse2.Ret == -1 && ArenaAssemblyCompatibility.TryBuildRequest(json, predictResponse2.Msg, out byte[] compatible))
		{
			assemblyCompatibilityTried = true;
			if (_tracker is Ai3PredictStateSource ai3PredictStateSource2)
			{
				ai3PredictStateSource2.ThrowIfMatchEnded();
			}
			Log?.Invoke("更强AI3.0 拼装接口仍限制五个附加实体，已保留四个部件与拼装本体，移除额外法术上下文后单次重试；此回退不计盒子推荐一致性通过。");
			predictResponse2 = await SendPayloadUncachedAsync(compatible, profile, tasks, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		}
		if (IsSuccessfulResponse(predictResponse2, requireRecommendation: true) || (assemblyCompatibilityTried && !predictResponse2.Status && predictResponse2.Ret == -1))
		{
			_ai3RequestCache?.Store(cacheGeneration, predictResponse2);
		}
		return predictResponse2;
	}

	private async Task<PredictResponse> SendPayloadUncachedAsync(byte[] json, NeteaseDirectRequestProfile profile, string tasks, CancellationToken cancellationToken)
	{
		if (_ai3RequestCache != null)
		{
			Interlocked.Increment(ref _ai3HttpRequestCount);
		}
		string value = EncodeRequestCipher(NeteaseDirectCipher.Apply(NeteaseZlibCodec.Compress(json), profile), boxCompatible: true);
		long captureId = _ai3Journal?.Request(json, tasks) ?? 0;
		try
		{
			using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, BuildEndpoint(profile, _arenaVariant.HasValue))
			{
				Version = HttpVersion.Version11,
				VersionPolicy = HttpVersionPolicy.RequestVersionExact,
				Content = new FormUrlEncodedContent(new Dictionary<string, string>
				{
					["data"] = value,
					["tasks"] = tasks
				})
			};
			request.Headers.TryAddWithoutValidation("User-Agent", profile.UserAgent);
			request.Headers.TryAddWithoutValidation("Cookie", profile.Cookie);
			request.Headers.AcceptLanguage.ParseAdd("zh-CN,en,*");
			request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
			request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("deflate"));
			using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			string text = (await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(continueOnCapturedContext: false)).Trim();
			bool flag = response.IsSuccessStatusCode && (text.StartsWith('{') || text.StartsWith('<') || text.StartsWith("unauthorized", StringComparison.OrdinalIgnoreCase) || text.StartsWith("forbidden", StringComparison.OrdinalIgnoreCase)) && IsAuthenticationFailure(response.StatusCode, text);
			if (IsAuthenticationFailure(response.StatusCode, response.IsSuccessStatusCode ? null : text) | flag)
			{
				throw new NeteaseDirectAuthenticationException($"最强AI2.0 鉴权已失效（HTTP {(int)response.StatusCode}），需要重新启动盒子采集。");
			}
			if (!response.IsSuccessStatusCode)
			{
				throw new HttpRequestException($"最强AI2.0 接口返回 HTTP {(int)response.StatusCode}。");
			}
			byte[] array = NeteaseDirectCipher.Apply(DecodeResponseCipherOrThrow(response.StatusCode, text), profile);
			PredictResponse predictResponse;
			try
			{
				predictResponse = JsonSerializer.Deserialize<PredictResponse>(array, JsonOptions) ?? throw new JsonException("最强AI2.0 接口返回空响应。");
			}
			catch (JsonException innerException)
			{
				throw new NeteaseDirectAuthenticationException("最强AI2.0 鉴权响应无法解密，需要重新从盒子采集。", innerException);
			}
			if (IsAuthenticationFailure(response.StatusCode, predictResponse.Msg, predictResponse.Ret, predictResponse.Result?.Status ?? 0))
			{
				throw new NeteaseDirectAuthenticationException("最强AI2.0 接口拒绝当前盒子鉴权，需要重新启动盒子采集。");
			}
			_ai3Journal?.Response(captureId, array);
			return predictResponse;
		}
		catch (Exception error)
		{
			_ai3Journal?.Failure(captureId, error);
			throw;
		}
	}

	internal static byte[] DecodeResponseCipherOrThrow(HttpStatusCode statusCode, string responseText)
	{
		try
		{
			return Base64UrlDecode(responseText);
		}
		catch (FormatException innerException)
		{
			throw new NeteaseDirectAuthenticationException($"最强AI2.0 鉴权返回格式已失效（HTTP {(int)statusCode}），需要重新从盒子采集。", innerException);
		}
	}

	internal static bool IsAuthenticationFailure(HttpStatusCode statusCode, string? message, int ret = 0, int resultStatus = 0)
	{
		int num;
		if ((statusCode != HttpStatusCode.Unauthorized && statusCode != HttpStatusCode.Forbidden) || 1 == 0)
		{
			num = ((statusCode >= HttpStatusCode.MultipleChoices && statusCode < HttpStatusCode.BadRequest) ? 1 : 0);
		}
		else
		{
			num = 1;
		}
		bool flag = (byte)num != 0;
		if (!flag)
		{
			bool flag2 = ((ret == 401 || ret == 403) ? true : false);
			flag = flag2;
		}
		bool flag3 = flag;
		if (!flag3)
		{
			bool flag2 = ((resultStatus == 401 || resultStatus == 403) ? true : false);
			flag3 = flag2;
		}
		if (flag3)
		{
			return true;
		}
		if (string.IsNullOrWhiteSpace(message))
		{
			return false;
		}
		if (!message.Contains("unauthorized", StringComparison.OrdinalIgnoreCase) && !message.Contains("forbidden", StringComparison.OrdinalIgnoreCase) && !message.Contains("cookie", StringComparison.OrdinalIgnoreCase) && !message.Contains("\"sid\"", StringComparison.OrdinalIgnoreCase) && !message.Contains("sid=", StringComparison.OrdinalIgnoreCase) && !message.Contains("sid:", StringComparison.OrdinalIgnoreCase) && !message.Contains("sid expired", StringComparison.OrdinalIgnoreCase) && !message.Contains("invalid sid", StringComparison.OrdinalIgnoreCase) && !message.Contains("sid invalid", StringComparison.OrdinalIgnoreCase) && !message.Contains("sid verify", StringComparison.OrdinalIgnoreCase) && !message.Contains("sid 过期", StringComparison.OrdinalIgnoreCase) && !message.Contains("token", StringComparison.OrdinalIgnoreCase) && !message.Contains("login", StringComparison.OrdinalIgnoreCase) && !message.Contains("auth", StringComparison.OrdinalIgnoreCase) && !message.Contains("未登录", StringComparison.Ordinal) && !message.Contains("登录失效", StringComparison.Ordinal) && !message.Contains("登录过期", StringComparison.Ordinal) && !message.Contains("鉴权", StringComparison.Ordinal) && !message.Contains("认证失败", StringComparison.Ordinal))
		{
			return message.Contains("认证过期", StringComparison.Ordinal);
		}
		return true;
	}

	private async Task<(PredictResponse Response, int RequestCount)> SendRecommendationWithBoxCadenceAsync(byte[] json, NeteaseDirectRequestProfile profile, CancellationToken cancellationToken)
	{
		return (Response: await SendPayloadAsync(json, profile, "rec,winrate", cancellationToken).ConfigureAwait(continueOnCapturedContext: false), RequestCount: 1);
	}

	private async Task<BootstrapResult> BootstrapPredictorSessionAsync(Dictionary<string, object?> statePayload, string cardGroup, NeteaseDirectRequestProfile profile, CancellationToken cancellationToken)
	{
		if (_tracker is Ai3PredictStateSource)
		{
			BootstrapCandidate bootstrapCandidate = await SendBootstrapCandidateAsync(NewRequestUuid(), statePayload, cardGroup, profile, TimeSpan.Zero, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			return new BootstrapResult(bootstrapCandidate.Response, 1, bootstrapCandidate.Uuid, bootstrapCandidate.Json);
		}
		BootstrapCandidate? last = null;
		Exception lastException = null;
		int requestCount = 0;
		for (int batch = 0; batch < 6; batch++)
		{
			Task<BootstrapCandidate> item = SendBootstrapCandidateAsync(NewRequestUuid(), statePayload, cardGroup, profile, TimeSpan.Zero, cancellationToken);
			Task<BootstrapCandidate> item2 = SendBootstrapCandidateAsync(NewRequestUuid(), statePayload, cardGroup, profile, TimeSpan.FromMilliseconds(30.0), cancellationToken);
			List<Task<BootstrapCandidate>> pending = new List<Task<BootstrapCandidate>> { item, item2 };
			requestCount += 2;
			while (pending.Count > 0)
			{
				Task<BootstrapCandidate> task = await Task.WhenAny(pending).ConfigureAwait(continueOnCapturedContext: false);
				pending.Remove(task);
				BootstrapCandidate value;
				try
				{
					value = await task.ConfigureAwait(continueOnCapturedContext: false);
				}
				catch (Exception ex) when (!(ex is OperationCanceledException) && !HsAuto.Core.Monitoring.MemoryFailure.Is(ex))
				{
					if (ex is NeteaseDirectAuthenticationException)
					{
						throw;
					}
					lastException = ex;
					continue;
				}
				last = value;
				if (!IsSuccessfulResponse(value.Response, requireRecommendation: true))
				{
					continue;
				}
				foreach (Task<BootstrapCandidate> item3 in pending)
				{
					ObserveTrailingBootstrapAsync(item3);
				}
				return new BootstrapResult(value.Response, requestCount, value.Uuid, value.Json);
			}
			await Task.Delay(40, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		}
		BootstrapCandidate bootstrapCandidate2 = last ?? throw lastException ?? new InvalidDataException("最强AI2.0 首个正式请求没有返回响应。");
		return new BootstrapResult(bootstrapCandidate2.Response, requestCount, bootstrapCandidate2.Uuid, bootstrapCandidate2.Json);
	}

	private async Task<BootstrapCandidate> SendBootstrapCandidateAsync(string uuid, Dictionary<string, object?> statePayload, string cardGroup, NeteaseDirectRequestProfile profile, TimeSpan delay, CancellationToken cancellationToken)
	{
		if (delay > TimeSpan.Zero)
		{
			await Task.Delay(delay, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		}
		byte[] json = JsonSerializer.SerializeToUtf8Bytes(BuildRequestObject(statePayload, cardGroup, profile, uuid), JsonOptions);
		return new BootstrapCandidate(await SendPayloadAsync(json, profile, "rec,winrate", cancellationToken).ConfigureAwait(continueOnCapturedContext: false), uuid, json);
	}

	private static async Task ObserveTrailingBootstrapAsync(Task<BootstrapCandidate> request)
	{
		try
		{
			await request.ConfigureAwait(continueOnCapturedContext: false);
		}
		catch (Exception ex) when (!HsAuto.Core.Monitoring.MemoryFailure.Is(ex))
		{
		}
	}

	private static void SavePayloadDiagnostic(byte[] json)
	{
		if (string.Equals(Environment.GetEnvironmentVariable("HSAUTO_AI2_DIAGNOSTICS"), "1", StringComparison.Ordinal))
		{
			string text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HsAuto", "research");
			Directory.CreateDirectory(text);
			File.WriteAllBytes(Path.Combine(text, "ai2-last-payload.json"), json);
		}
	}

	private bool IsPredictorSessionBootstrapped()
	{
		lock (_sync)
		{
			return _predictorSessionBootstrapped;
		}
	}

	private static string PredictorMatchKey(string matchId)
	{
		if (string.IsNullOrWhiteSpace(matchId))
		{
			return "";
		}
		if (matchId.StartsWith("constructed-", StringComparison.OrdinalIgnoreCase))
		{
			int num = matchId.LastIndexOf('-');
			if (num > "constructed-".Length)
			{
				int num2 = num + 1;
				if (int.TryParse(matchId.Substring(num2, matchId.Length - num2), NumberStyles.Integer, CultureInfo.InvariantCulture, out var _))
				{
					return matchId.Substring(0, num);
				}
			}
		}
		return matchId;
	}

	private static async Task<PredictPairResult> AwaitFirstSuccessfulAsync(Task<PredictResponse> first, Task<PredictResponse> second, bool requireRecommendation)
	{
		List<Task<PredictResponse>> pending = new List<Task<PredictResponse>> { first, second };
		List<PredictResponse> responses = new List<PredictResponse>(2);
		Exception lastException = null;
		while (pending.Count > 0)
		{
			Task<PredictResponse> task = await Task.WhenAny(pending).ConfigureAwait(continueOnCapturedContext: false);
			pending.Remove(task);
			try
			{
				PredictResponse predictResponse = await task.ConfigureAwait(continueOnCapturedContext: false);
				responses.Add(predictResponse);
				if (!IsSuccessfulResponse(predictResponse, requireRecommendation))
				{
					continue;
				}
				foreach (Task<PredictResponse> item in pending)
				{
					ObserveTrailingRequestAsync(item);
				}
				return new PredictPairResult(predictResponse, Successful: true, AllNotReady: false);
			}
			catch (Exception ex) when (!HsAuto.Core.Monitoring.MemoryFailure.Is(ex))
			{
				if (ex is NeteaseDirectAuthenticationException)
				{
					throw;
				}
				lastException = ex;
			}
		}
		if (responses.Count == 0)
		{
			throw lastException ?? new InvalidDataException("最强AI2.0 双连接没有返回响应。");
		}
		return new PredictPairResult(responses[responses.Count - 1], Successful: false, responses.All(IsPredictorNotReadyResponse));
	}

	private static async Task ObserveTrailingRequestAsync(Task<PredictResponse> request)
	{
		try
		{
			await request.ConfigureAwait(continueOnCapturedContext: false);
		}
		catch (Exception ex) when (!HsAuto.Core.Monitoring.MemoryFailure.Is(ex))
		{
		}
	}

	private async Task<PredictResponse> SendDelayedPayloadAsync(byte[] json, NeteaseDirectRequestProfile profile, string tasks, TimeSpan delay, CancellationToken cancellationToken)
	{
		await Task.Delay(delay, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		return await SendPayloadAsync(json, profile, tasks, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
	}

	private static bool IsPredictorNotReadyResponse(PredictResponse response)
	{
		if (response.Status)
		{
			PredictResult? result = response.Result;
			if ((object)result != null && result.Status == 200 && response.Result.Rec == null)
			{
				return true;
			}
		}
		if (!response.Status)
		{
			if (!response.Msg.Contains("TypeError", StringComparison.OrdinalIgnoreCase))
			{
				return response.Msg.Contains("None", StringComparison.OrdinalIgnoreCase);
			}
			return true;
		}
		return false;
	}

	private static FreshSessionRetryReason ClassifyFreshSessionRetry(PredictResponse response, ConstructedPhase phase)
	{
		if (IsPredictorNotReadyResponse(response))
		{
			return FreshSessionRetryReason.PredictorNotReady;
		}
		if (response.Status || !ShouldRetryChoiceOnFreshSession(phase, response.Msg))
		{
			return FreshSessionRetryReason.None;
		}
		return FreshSessionRetryReason.ChoiceStepMismatch;
	}

	internal static bool ShouldRetryChoiceOnFreshSession(ConstructedPhase phase, string message)
	{
		if ((uint)(phase - 5) <= 1u)
		{
			return message.Contains("Invalid output action index", StringComparison.OrdinalIgnoreCase);
		}
		return false;
	}

	private static bool IsSuccessfulResponse(PredictResponse response, bool requireRecommendation)
	{
		if (response.Status)
		{
			PredictResult? result = response.Result;
			if ((object)result != null && result.Status == 200)
			{
				if (requireRecommendation)
				{
					return response.Result.Rec != null;
				}
				return true;
			}
		}
		return false;
	}

	private void LogPrefetchError(string message)
	{
		DateTimeOffset utcNow = DateTimeOffset.UtcNow;
		if (!(utcNow - _lastPrefetchErrorLoggedAt < TimeSpan.FromSeconds(5.0)))
		{
			_lastPrefetchErrorLoggedAt = utcNow;
			Log?.Invoke("最强AI2.0 后台局面预热暂未完成：" + message);
		}
	}

	private static void SaveStateDiagnostic(Dictionary<string, object?> statePayload, bool successful)
	{
		if (!string.Equals(Environment.GetEnvironmentVariable("HSAUTO_AI2_DIAGNOSTICS"), "1", StringComparison.Ordinal))
		{
			return;
		}
		try
		{
			string text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HsAuto", "research", "direct-probes");
			Directory.CreateDirectory(text);
			File.WriteAllBytes(Path.Combine(text, successful ? "ai2-last-success-state.json" : "ai2-last-rejected-state.json"), JsonSerializer.SerializeToUtf8Bytes(statePayload, JsonOptions));
		}
		catch (Exception ex) when (!HsAuto.Core.Monitoring.MemoryFailure.Is(ex))
		{
		}
	}

	internal static NeteaseBoxRecommendation MapRecommendation(IReadOnlyList<PredictAction> rawActions, ConstructedGameState state, int desiredOptionId, int predictorChoiceId, IReadOnlyDictionary<string, object?>? predictorEntities = null, int predictorChoiceCountMax = int.MaxValue, bool allowPrepareSibling = false)
	{
		if (state.Phase == ConstructedPhase.Mulligan)
		{
			if ((object)rawActions.FirstOrDefault() == null)
			{
				return new NeteaseBoxRecommendation
				{
					Status = 0,
					Error = "起手接口没有返回 chosen 保留列表，等待重试",
					OptionId = desiredOptionId,
					TurnNum = state.Turn,
					ChoiceId = -1,
					Data = Array.Empty<NeteaseBoxRecommendedAction>()
				};
			}
			HashSet<int> keptEntityIds = (from id in rawActions.SelectMany((PredictAction action) => action.Chosen ?? Array.Empty<int>())
				where id > 0
				select id).ToHashSet();
			Dictionary<string, object>[] value = OrderCardsByPredictorGroup(MulliganReplacementCards(state, keptEntityIds), predictorEntities, "my_hands").Select(EntityReference).ToArray();
			return new NeteaseBoxRecommendation
			{
				Status = 2,
				OptionId = desiredOptionId,
				TurnNum = state.Turn,
				ChoiceId = -1,
				Data = new _003C_003Ez__ReadOnlySingleElementList<NeteaseBoxRecommendedAction>(new NeteaseBoxRecommendedAction
				{
					ActionName = "replace",
					Card = JsonSerializer.SerializeToElement(value, JsonOptions)
				})
			};
		}
		ConstructedPhase phase = state.Phase;
		if ((uint)(phase - 5) <= 1u)
		{
			IReadOnlyList<ConstructedEntity> options = ((state.ChoiceOptions.Count > 0) ? state.ChoiceOptions : state.DiscoverOptions);
			List<NeteaseBoxRecommendedAction> list = new List<NeteaseBoxRecommendedAction>();
			int num = ((predictorChoiceCountMax <= 0) ? 1 : predictorChoiceCountMax);
			List<int> list2 = new List<int>();
			NeteaseBoxRecommendedAction neteaseBoxRecommendedAction = null;
			foreach (PredictAction rawAction in rawActions)
			{
				if (TryBuildJail319RerollChoice(rawAction, options.Count, predictorEntities, out NeteaseBoxRecommendedAction choice))
				{
					neteaseBoxRecommendedAction = choice;
					break;
				}
				int[] array = (from id in (from id in rawAction.Chosen.Concat(new int[3] { rawAction.OptionEntityId, rawAction.TargetEntityId, rawAction.SubOptionEntityId })
						where id > 0
						select id).Distinct()
					where options.Any((ConstructedEntity entity) => ParseEntityId(entity.EntityId) == id)
					select id).ToArray();
				if (array.Length == 0 && rawAction.OptionId >= 0 && rawAction.OptionId < options.Count)
				{
					array = new int[1] { ParseEntityId(options[rawAction.OptionId].EntityId) };
				}
				int[] array2 = array;
				foreach (int num3 in array2)
				{
					if (num3 > 0 && !list2.Contains(num3))
					{
						list2.Add(num3);
					}
					if (list2.Count >= num)
					{
						break;
					}
				}
				if (list2.Count >= num)
				{
					break;
				}
			}
			if ((object)neteaseBoxRecommendedAction != null)
			{
				list.Add(neteaseBoxRecommendedAction);
			}
			else
			{
				foreach (int entityId in list2)
				{
					ConstructedEntity constructedEntity = options.First((ConstructedEntity entity) => ParseEntityId(entity.EntityId) == entityId);
					Dictionary<string, object> dictionary = EntityReference(constructedEntity);
					int num4 = -1;
					for (int num5 = 0; num5 < options.Count; num5++)
					{
						if (string.Equals(options[num5].EntityId, constructedEntity.EntityId, StringComparison.OrdinalIgnoreCase))
						{
							num4 = num5;
							break;
						}
					}
					if (num4 >= 0)
					{
						dictionary["ZONE_POSITION"] = num4 + 1;
					}
					list.Add(new NeteaseBoxRecommendedAction
					{
						ActionName = "choice",
						Target = JsonSerializer.SerializeToElement(dictionary, JsonOptions)
					});
				}
			}
			NeteaseBoxRecommendation neteaseBoxRecommendation = new NeteaseBoxRecommendation
			{
				Status = ((list.Count > 0) ? 2 : 0),
				Error = ((list.Count > 0) ? "" : "服务端选择结果未匹配当前候选实体"),
				OptionId = -1,
				TurnNum = state.Turn
			};
			int num6 = ReadTagInt(state, "unity.targetChoiceId", 0);
			neteaseBoxRecommendation.ChoiceId = ((num6 > 0) ? num6 : predictorChoiceId);
			neteaseBoxRecommendation.Data = list;
			return neteaseBoxRecommendation;
		}
		List<NeteaseBoxRecommendedAction> list3 = new List<NeteaseBoxRecommendedAction>();
		foreach (PredictAction rawAction2 in rawActions)
		{
			ConstructedAction constructedAction = MatchLegalAction(rawAction2, state, allowPrepareSibling);
			NeteaseBoxRecommendedAction instruction;
			int num7;
			int num8;
			if ((object)constructedAction == null)
			{
				if (list3.Count <= 0)
				{
					break;
				}
				instruction = new NeteaseBoxRecommendedAction();
				if (predictorEntities != null)
				{
					num7 = (TryMapPredictorInstruction(rawAction2, predictorEntities, out instruction) ? 1 : 0);
					if (num7 != 0)
					{
						num8 = 0;
						goto IL_04cd;
					}
				}
				else
				{
					num7 = 0;
				}
				num8 = (TryMapLiveStateInstruction(rawAction2, state, out instruction) ? 1 : 0);
				goto IL_04cd;
			}
			list3.Add(ToInstruction(constructedAction, state, rawAction2, predictorEntities));
			continue;
			IL_04cd:
			if ((num7 | num8) != 0)
			{
				list3.Add(instruction);
				continue;
			}
			break;
		}
		return new NeteaseBoxRecommendation
		{
			Status = ((list3.Count > 0) ? 2 : 0),
			Error = ((list3.Count > 0) ? "" : "服务端 A 打法首指令未唯一匹配当前 OptionsPacket"),
			OptionId = desiredOptionId,
			TurnNum = state.Turn,
			ChoiceId = -1,
			Data = list3
		};
	}

	internal static IReadOnlyList<Dictionary<string, object>> ResolveOptions(NeteasePredictStateSnapshot snapshot, ConstructedGameState state, int optionId, int prioritizedEntityId = 0)
	{
		if (!snapshot.IsBoxCompatible)
		{
			return BuildOptions(state, prioritizedEntityId);
		}
		if (optionId <= 0 || snapshot.NativeOptionsId != optionId || snapshot.NativeOptions == null)
		{
			throw new NeteaseSnapshotRefreshRequiredException("最强AI3.0 等待原生选项与当前执行状态同步，尚未发送请求。");
		}
		return snapshot.NativeOptions;
	}

	internal static IReadOnlyList<Dictionary<string, object>> BuildOptions(ConstructedGameState state, int prioritizedEntityId = 0)
	{
		if (state.PredictorOptions.Count > 0)
		{
			return (from item in state.PredictorOptions.Select((ConstructedPredictorOption option, int index) => new
				{
					Option = option,
					Index = index
				})
				orderby (prioritizedEntityId <= 0 || item.Option.EntityId != prioritizedEntityId) ? 1 : 0, item.Index
				select item.Option).Select((ConstructedPredictorOption option) =>
			{
				Dictionary<string, object> dictionary = new Dictionary<string, object>
				{
					["id"] = option.Id,
					["type"] = option.Type,
					["error"] = (string.IsNullOrWhiteSpace(option.Error) ? "INVALID" : option.Error)
				};
				if (option.EntityId > 0)
				{
					dictionary["entity_id"] = option.EntityId;
				}
				if (option.PlayerId > 0)
				{
					dictionary["player_id"] = option.PlayerId;
				}
				if (option.TargetEntityIds.Count > 0)
				{
					dictionary["targets"] = option.TargetEntityIds.Select((int entityId, int index) => new Dictionary<string, object>
					{
						["id"] = index,
						["entity_id"] = entityId
					}).ToArray();
				}
				if (option.SubOptions.Count > 0)
				{
					dictionary["sub_options"] = option.SubOptions.Select((ConstructedPredictorSubOption subOption) =>
					{
						Dictionary<string, object> dictionary2 = new Dictionary<string, object>
						{
							["id"] = subOption.Id,
							["entity_id"] = subOption.EntityId,
							["error"] = (string.IsNullOrWhiteSpace(subOption.Error) ? "INVALID" : subOption.Error),
							["card_id"] = subOption.CardId
						};
						if (subOption.TargetEntityIds.Count > 0)
						{
							dictionary2["targets"] = subOption.TargetEntityIds.Select((int entityId, int index) => new Dictionary<string, object>
							{
								["entity_id"] = entityId,
								["id"] = index
							}).ToArray();
						}
						return dictionary2;
					}).ToArray();
				}
				return dictionary;
			}).ToArray();
		}
		int localPlayerId = ((!state.Tags.TryGetValue("localPlayerId", out string value) || !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)) ? 1 : result);
		List<Dictionary<string, object>> list = (from action in state.CurrentPlayableActions
			group action by action.OptionIndex ?? int.MinValue).Select((IGrouping<int, ConstructedAction> group, int index) =>
		{
			ConstructedAction constructedAction = group.OrderBy((ConstructedAction item) => (item.Type == ConstructedActionType.InternalOption) ? 1 : 0).First();
			Dictionary<string, object> dictionary = new Dictionary<string, object>
			{
				["id"] = constructedAction.OptionIndex ?? (index + 1),
				["entity_id"] = ParseEntityId(constructedAction.SourceEntityId ?? ""),
				["player_id"] = localPlayerId,
				["type"] = ((constructedAction.Type == ConstructedActionType.EndTurn) ? "END_TURN" : "POWER"),
				["error"] = "NONE"
			};
			Dictionary<string, object>[] array = (from item in @group
				select ParseEntityId(item.TargetEntityId ?? "") into id
				where id > 0
				select id).Distinct().Select((int id, int targetIndex) => new Dictionary<string, object>
			{
				["id"] = targetIndex,
				["entity_id"] = id
			}).ToArray();
			if (array.Length != 0)
			{
				dictionary["targets"] = array;
			}
			return dictionary;
		}).ToList();
		if (!list.Any((Dictionary<string, object> option) => option.TryGetValue("type", out var value2) && string.Equals(value2 as string, "END_TURN", StringComparison.Ordinal)))
		{
			list.Insert(0, new Dictionary<string, object>
			{
				["id"] = 0,
				["type"] = "END_TURN",
				["error"] = "INVALID"
			});
		}
		return list;
	}

	private static IReadOnlyDictionary<string, object?> NormalizeEntities(IReadOnlyDictionary<string, object?> source, ConstructedGameState state, int buildNumber, int choiceSourceEntityId, string choiceType, int lastExecutedSourceEntityId)
	{
		Dictionary<string, object> dictionary = new Dictionary<string, object>(source, StringComparer.Ordinal);
		Dictionary<string, object> dictionary2 = FirstEntity(dictionary, "game");
		if (dictionary2 != null)
		{
			dictionary2.TryAdd("BUILD_NUMBER", (buildNumber > 0) ? buildNumber : 246003);
			dictionary2.TryAdd("GAME_TYPE", (state.Format == ConstructedFormat.Casual) ? "GT_CASUAL" : "GT_RANKED");
			dictionary2.TryAdd("FormatType", (state.Format == ConstructedFormat.Wild) ? "FT_WILD" : "FT_STANDARD");
			dictionary2.TryAdd("SCENARIO_ID", 2);
			dictionary2.Remove("_CARD_ID");
		}
		string[] array = new string[2] { "my_player", "opp_player" };
		foreach (string text in array)
		{
			Dictionary<string, object> dictionary3 = FirstEntity(dictionary, text);
			if (dictionary3 != null)
			{
				if (state.Phase != ConstructedPhase.Mulligan)
				{
					dictionary3["MULLIGAN_STATE"] = "DONE";
				}
				dictionary3.Remove("_CARD_ID");
			}
		}
		AddMissingPredictorOptionEntities(dictionary, state, lastExecutedSourceEntityId);
		MergeConstructedGameplayTags(dictionary, state);
		AddChoiceEntities(dictionary, state, choiceSourceEntityId, choiceType);
		RemoveEmptyEntityGroups(dictionary);
		return dictionary;
	}

	private static void RemoveEmptyEntityGroups(Dictionary<string, object?> entities)
	{
		string[] array = entities.Keys.ToArray();
		foreach (string key in array)
		{
			if (entities[key] is IEnumerable<object> source && !source.Any())
			{
				entities.Remove(key);
			}
		}
	}

	internal static void AddMissingPredictorOptionEntities(Dictionary<string, object?> entities, ConstructedGameState state, int lastExecutedSourceEntityId = 0)
	{
		if (state.PredictorOptions.Count == 0)
		{
			return;
		}
		HashSet<int> hashSet = (from id in state.PredictorOptions.SelectMany((ConstructedPredictorOption option) => option.TargetEntityIds.Concat(option.SubOptions.SelectMany((ConstructedPredictorSubOption subOption) => subOption.TargetEntityIds)))
			where id > 0
			select id).ToHashSet();
		HashSet<int> hashSet2 = new HashSet<int>(hashSet);
		foreach (ConstructedPredictorOption predictorOption in state.PredictorOptions)
		{
			if (predictorOption.EntityId > 0 && (string.Equals(predictorOption.Error, "NONE", StringComparison.OrdinalIgnoreCase) || predictorOption.TargetEntityIds.Count > 0))
			{
				hashSet2.Add(predictorOption.EntityId);
			}
		}
		if (hashSet2.Count == 0)
		{
			return;
		}
		Dictionary<int, ConstructedEntity> dictionary = (from entity in EnumerateConstructedEntities(state)
			where ParseEntityId(entity.EntityId) > 0
			group entity by ParseEntityId(entity.EntityId)).ToDictionary((IGrouping<int, ConstructedEntity> grouping) => grouping.Key, (IGrouping<int, ConstructedEntity> source) => source.First());
		foreach (int entityId in hashSet2)
		{
			if (!dictionary.TryGetValue(entityId, out var value) || !TryResolvePredictorEntityGroup(state, value, out string group, out int controller, out int position))
			{
				continue;
			}
			string text = null;
			Dictionary<string, object> dictionary2 = null;
			string[] array = entities.Keys.ToArray();
			foreach (string text2 in array)
			{
				Dictionary<string, object> dictionary3 = EntityGroup(entities, text2).FirstOrDefault((Dictionary<string, object> item) => ReadMapInt(item, "ENTITY_ID") == entityId);
				if (dictionary3 != null)
				{
					if (text == null)
					{
						text = text2;
					}
					if (dictionary2 == null)
					{
						dictionary2 = dictionary3;
					}
				}
			}
			bool flag = IsSingletonPredictorEntityGroup(group);
			if ((string.Equals(text, group, StringComparison.Ordinal) && (!flag || EntityGroup(entities, group).Count() == 1)) || (hashSet.Contains(entityId) && text != null && IsPredictorTargetableEntityGroup(text)) || (entityId == lastExecutedSourceEntityId && string.Equals(group, "my_hands", StringComparison.Ordinal) && text != null && IsPredictorTargetableEntityGroup(text)))
			{
				continue;
			}
			if (dictionary2 != null)
			{
				array = entities.Keys.ToArray();
				foreach (string text3 in array)
				{
					Dictionary<string, object>[] value2 = (from item in EntityGroup(entities, text3)
						where ReadMapInt(item, "ENTITY_ID") != entityId
						select item).ToArray();
					entities[text3] = value2;
				}
			}
			Dictionary<string, object> dictionary4 = ((dictionary2 == null) ? new Dictionary<string, object>(StringComparer.Ordinal) : new Dictionary<string, object>(dictionary2, StringComparer.Ordinal));
			foreach (KeyValuePair<string, string> tag in value.Tags)
			{
				dictionary4[tag.Key] = (int.TryParse(tag.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? ((object)result) : tag.Value);
			}
			dictionary4["ENTITY_ID"] = entityId;
			dictionary4["CONTROLLER"] = controller;
			dictionary4["CARDTYPE"] = PredictorCardType(value);
			dictionary4["ZONE"] = ((value.Zone == ConstructedZone.Hand) ? "HAND" : "PLAY");
			dictionary4["ZONE_POSITION"] = position;
			dictionary4["COST"] = value.Cost;
			if (value.Attack != 0)
			{
				dictionary4["ATK"] = value.Attack;
			}
			if (value.Health != 0)
			{
				dictionary4["HEALTH"] = value.Health;
			}
			if (value.Damage != 0)
			{
				dictionary4["DAMAGE"] = value.Damage;
			}
			dictionary4["_CARD_ID"] = value.CardId;
			List<Dictionary<string, object>> list = (flag ? new List<Dictionary<string, object>>() : EntityGroup(entities, group).ToList());
			int index = ((position > 0) ? Math.Clamp(position - 1, 0, list.Count) : list.Count);
			list.Insert(index, dictionary4);
			entities[group] = list.ToArray();
		}
	}

	private Task<PrefetchedChoiceResult?> StartChoicePrefetch(NeteasePredictStateSnapshot snapshot, Dictionary<string, object?> baseStatePayload, string baseStateFingerprint, string cardGroup, NeteaseDirectRequestProfile profile)
	{
		lock (_sync)
		{
			if (_prefetchedChoice?.ChoiceId == snapshot.ChoiceId)
			{
				return Task.FromResult(_prefetchedChoice);
			}
			if (_activeChoicePrefetchId == snapshot.ChoiceId && _activeChoicePrefetch != null)
			{
				return _activeChoicePrefetch;
			}
			long choicePrefetchEpoch = _choicePrefetchEpoch;
			_activeChoicePrefetchId = snapshot.ChoiceId;
			_activeChoicePrefetch = RunChoicePrefetchAsync(snapshot, baseStatePayload, baseStateFingerprint, cardGroup, profile, choicePrefetchEpoch, _lifetimeCancellation.Token);
			return _activeChoicePrefetch;
		}
	}

	private async Task<PrefetchedChoiceResult?> RunChoicePrefetchAsync(NeteasePredictStateSnapshot snapshot, Dictionary<string, object?> baseStatePayload, string baseStateFingerprint, string cardGroup, NeteaseDirectRequestProfile profile, long epoch, CancellationToken cancellationToken)
	{
		await Task.Yield();
		try
		{
			Dictionary<string, object?> choiceState = BuildChoiceStatePayload(baseStatePayload, snapshot);
			string choiceFingerprint = ComputeStateFingerprint(choiceState, cardGroup);
			byte[] json = JsonSerializer.SerializeToUtf8Bytes(BuildRequestObject(choiceState, cardGroup, profile), JsonOptions);
			Stopwatch stopwatch = Stopwatch.StartNew();
			SemaphoreSlim requestGate = Volatile.Read(in _stableSessionRequestGate);
			await requestGate.WaitAsync(cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			PredictResponse predictResponse;
			int requestCount;
			try
			{
				(predictResponse, requestCount) = await SendRecommendationWithBoxCadenceAsync(json, profile, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			}
			finally
			{
				requestGate.Release();
			}
			string text = null;
			if (!IsSuccessfulResponse(predictResponse, requireRecommendation: true) && ClassifyFreshSessionRetry(predictResponse, ConstructedPhase.Choice) != FreshSessionRetryReason.None)
			{
				BootstrapResult bootstrapResult = await BootstrapPredictorSessionAsync(choiceState, cardGroup, profile, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
				predictResponse = bootstrapResult.Response;
				requestCount += bootstrapResult.RequestCount;
				json = bootstrapResult.Json;
				text = bootstrapResult.Uuid;
			}
			stopwatch.Stop();
			if (!IsSuccessfulResponse(predictResponse, requireRecommendation: true))
			{
				LogPrefetchError($"选择包 choiceId={snapshot.ChoiceId} 提前请求未生成动作：{predictResponse.Msg} (ret={predictResponse.Ret})；界面出现后按正式路径重试");
				return null;
			}
			PrefetchedChoiceResult prefetchedChoiceResult = new PrefetchedChoiceResult(snapshot.ChoiceId, snapshot.StateRevision, choiceFingerprint, json, predictResponse, requestCount, text, DateTimeOffset.UtcNow);
			lock (_sync)
			{
				if (_choicePrefetchEpoch != epoch)
				{
					return null;
				}
				if (!string.IsNullOrWhiteSpace(text))
				{
					_requestUuid = text;
				}
				_predictorSessionBootstrapped = true;
				_lastPrefetchRevision = snapshot.StateRevision;
				_lastPrefetchFingerprint = baseStateFingerprint;
				_lastPrefetchSucceededAt = DateTimeOffset.UtcNow;
				_prefetchedChoice = prefetchedChoiceResult;
			}
			Log?.Invoke($"最强AI2.0 已按盒子时序提前完成选择包 choiceId={snapshot.ChoiceId}：HTTP {stopwatch.Elapsed.TotalMilliseconds:0}ms，正式请求={requestCount}，候选={string.Join(',', snapshot.ChoiceEntityIds ?? Array.Empty<int>())}；等待 Unity 界面可点击后执行。");
			return prefetchedChoiceResult;
		}
		catch (Exception ex) when (!(ex is OperationCanceledException) && !HsAuto.Core.Monitoring.MemoryFailure.Is(ex))
		{
			LogPrefetchError($"选择包 choiceId={snapshot.ChoiceId} 提前请求失败：{ex.Message}；界面出现后按正式路径重试");
			return null;
		}
		finally
		{
			lock (_sync)
			{
				if (_choicePrefetchEpoch == epoch && _activeChoicePrefetchId == snapshot.ChoiceId)
				{
					_activeChoicePrefetchId = 0;
					_activeChoicePrefetch = null;
				}
			}
		}
	}

	private async Task<PrefetchedChoiceResult?> WaitForPrefetchedChoiceAsync(int choiceId, CancellationToken cancellationToken)
	{
		Task<PrefetchedChoiceResult> task;
		lock (_sync)
		{
			PrefetchedChoiceResult? prefetchedChoice = _prefetchedChoice;
			if ((object)prefetchedChoice != null && prefetchedChoice.ChoiceId == choiceId)
			{
				return _prefetchedChoice;
			}
			task = ((_activeChoicePrefetchId == choiceId) ? _activeChoicePrefetch : null);
		}
		if (task == null)
		{
			return null;
		}
		try
		{
			PrefetchedChoiceResult prefetchedChoiceResult = await task.WaitAsync(TimeSpan.FromMilliseconds(900.0), cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			return ((object)prefetchedChoiceResult != null && prefetchedChoiceResult.ChoiceId == choiceId) ? prefetchedChoiceResult : null;
		}
		catch (TimeoutException)
		{
			return null;
		}
	}

	private static bool IsSingletonPredictorEntityGroup(string group)
	{
		switch (group)
		{
		case "my_hero":
		case "opp_hero":
		case "my_weapon":
		case "opp_weapon":
			return true;
		default:
			return false;
		}
	}

	private static bool IsPredictorTargetableEntityGroup(string group)
	{
		switch (group)
		{
		case "my_lineup":
		case "opp_lineup":
		case "my_hero":
		case "opp_hero":
			return true;
		default:
			return false;
		}
	}

	internal static void MergeConstructedGameplayTags(Dictionary<string, object?> entities, ConstructedGameState state)
	{
		Dictionary<int, ConstructedEntity> dictionary = (from entity in EnumerateConstructedEntities(state)
			where ParseEntityId(entity.EntityId) > 0
			group entity by ParseEntityId(entity.EntityId)).ToDictionary((IGrouping<int, ConstructedEntity> group) => group.Key, (IGrouping<int, ConstructedEntity> group) => group.First());
		foreach (Dictionary<string, object> item in entities.Values.SelectMany((object obj) => (!(obj is IEnumerable<object> source)) ? Array.Empty<Dictionary<string, object>>() : source.OfType<Dictionary<string, object>>()))
		{
			int key = ReadMapInt(item, "ENTITY_ID");
			if (dictionary.TryGetValue(key, out var value))
			{
				if (!string.IsNullOrWhiteSpace(value.CardId) && (!item.TryGetValue("_CARD_ID", out var value2) || string.IsNullOrWhiteSpace(Convert.ToString(value2, CultureInfo.InvariantCulture))))
				{
					item["_CARD_ID"] = value.CardId;
				}
				AddLiveKeyword(item, "TAUNT", value.HasTaunt);
				AddLiveKeyword(item, "DIVINE_SHIELD", value.HasDivineShield);
				AddLiveKeyword(item, "RUSH", value.HasRush);
				AddLiveKeyword(item, "CHARGE", value.HasCharge);
				AddLiveKeyword(item, "STEALTH", value.HasStealth);
				AddLiveKeyword(item, "IMMUNE", value.HasImmune);
			}
		}
	}

	private static void AddLiveKeyword(IDictionary<string, object> payload, string tag, bool enabled)
	{
		if (enabled)
		{
			payload.TryAdd(tag, 1);
		}
	}

	private static IEnumerable<ConstructedEntity> EnumerateConstructedEntities(ConstructedGameState state)
	{
		if ((object)state.LocalHero != null)
		{
			yield return state.LocalHero;
		}
		if ((object)state.OpponentHero != null)
		{
			yield return state.OpponentHero;
		}
		foreach (ConstructedEntity localHeroPower in state.GetLocalHeroPowers())
		{
			yield return localHeroPower;
		}
		if ((object)state.FriendlyWeapon != null)
		{
			yield return state.FriendlyWeapon;
		}
		if ((object)state.EnemyWeapon != null)
		{
			yield return state.EnemyWeapon;
		}
		foreach (ConstructedEntity item in state.Hand)
		{
			yield return item;
		}
		foreach (ConstructedEntity item2 in state.FriendlyBoard)
		{
			yield return item2;
		}
		foreach (ConstructedEntity item3 in state.EnemyBoard)
		{
			yield return item3;
		}
		foreach (ConstructedEntity choiceOption in state.ChoiceOptions)
		{
			yield return choiceOption;
		}
		foreach (ConstructedEntity discoverOption in state.DiscoverOptions)
		{
			yield return discoverOption;
		}
	}

	private static bool TryResolvePredictorEntityGroup(ConstructedGameState state, ConstructedEntity entity, out string group, out int controller, out int position)
	{
		int num = FirstEntityController(state, "localPlayerId", 1);
		int num2 = ((num != 1) ? 1 : 2);
		position = 0;
		if (entity.IsHeroPower && state.GetLocalHeroPowers().Any((ConstructedEntity heroPower) => string.Equals(heroPower.EntityId, entity.EntityId, StringComparison.OrdinalIgnoreCase)))
		{
			group = "my_hero_power";
			controller = num;
			return true;
		}
		switch (entity.Zone)
		{
		case ConstructedZone.Hand:
			group = "my_hands";
			controller = num;
			position = IndexOfEntity(state.Hand, entity) + 1;
			return true;
		case ConstructedZone.FriendlyBoard:
			group = "my_lineup";
			controller = num;
			position = IndexOfEntity(state.FriendlyBoard, entity) + 1;
			return true;
		case ConstructedZone.EnemyBoard:
			group = "opp_lineup";
			controller = num2;
			position = IndexOfEntity(state.EnemyBoard, entity) + 1;
			return true;
		case ConstructedZone.FriendlyHero:
			group = "my_hero";
			controller = num;
			return true;
		case ConstructedZone.EnemyHero:
			group = "opp_hero";
			controller = num2;
			return true;
		case ConstructedZone.FriendlyWeapon:
			group = "my_weapon";
			controller = num;
			return true;
		case ConstructedZone.EnemyWeapon:
			group = "opp_weapon";
			controller = num2;
			return true;
		default:
			group = "";
			controller = 0;
			return false;
		}
	}

	private static int FirstEntityController(ConstructedGameState state, string tag, int fallback)
	{
		if (!state.Tags.TryGetValue(tag, out string value) || !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
		{
			return fallback;
		}
		return result;
	}

	private static int IndexOfEntity(IReadOnlyList<ConstructedEntity> entities, ConstructedEntity target)
	{
		int num = ParseEntityId(target.EntityId);
		for (int i = 0; i < entities.Count; i++)
		{
			if (ParseEntityId(entities[i].EntityId) == num)
			{
				return i;
			}
		}
		return 0;
	}

	private static string PredictorCardType(ConstructedEntity entity)
	{
		if (entity.IsMinion)
		{
			return "MINION";
		}
		if (entity.IsLocation)
		{
			return "LOCATION";
		}
		if (entity.IsSpell)
		{
			return "SPELL";
		}
		if (entity.IsWeapon)
		{
			return "WEAPON";
		}
		if (entity.IsHeroPower)
		{
			return "HERO_POWER";
		}
		ConstructedZone zone = entity.Zone;
		if ((uint)(zone - 4) <= 1u)
		{
			return "HERO";
		}
		if (!string.IsNullOrWhiteSpace(entity.CardType))
		{
			return entity.CardType.ToUpperInvariant();
		}
		return "INVALID";
	}

	internal static void AddChoiceEntities(Dictionary<string, object?> entities, ConstructedGameState state, int choiceSourceEntityId, string choiceType)
	{
		if (state.Phase == ConstructedPhase.Mulligan || string.Equals(choiceType, "MULLIGAN", StringComparison.OrdinalIgnoreCase))
		{
			return;
		}
		ConstructedEntity[] array = ((state.ChoiceOptions.Count > 0) ? state.ChoiceOptions : state.DiscoverOptions).Where((ConstructedEntity entity) => ParseEntityId(entity.EntityId) > 0 && !string.IsNullOrWhiteSpace(entity.CardId)).ToArray();
		if (array.Length == 0)
		{
			return;
		}
		int num = ((!state.Tags.TryGetValue("localPlayerId", out string value) || !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)) ? 1 : result);
		HashSet<int> choiceIds = array.Select((ConstructedEntity entity) => ParseEntityId(entity.EntityId)).ToHashSet();
		if (!string.Equals(choiceType, "GENERAL", StringComparison.OrdinalIgnoreCase))
		{
			Dictionary<string, object>[] array2 = (from entity in EntityGroup(entities, "others")
				where !choiceIds.Contains(ReadMapInt(entity, "ENTITY_ID"))
				select entity).ToArray();
			if (array2.Length != 0)
			{
				entities["others"] = array2;
			}
			else
			{
				entities.Remove("others");
			}
			return;
		}
		Dictionary<int, Dictionary<string, object>> dictionary = (from entity in entities.Keys.SelectMany((string @group) => EntityGroup(entities, @group))
			where choiceIds.Contains(ReadMapInt(entity, "ENTITY_ID"))
			group entity by ReadMapInt(entity, "ENTITY_ID")).ToDictionary((IGrouping<int, Dictionary<string, object>> group) => group.Key, (IGrouping<int, Dictionary<string, object>> group) => group.First());
		string[] array3 = entities.Keys.Where((string group) => !string.Equals(group, "others", StringComparison.Ordinal)).ToArray();
		foreach (string text in array3)
		{
			Dictionary<string, object>[] source = EntityGroup(entities, text).ToArray();
			if (source.Any((Dictionary<string, object> entity) => choiceIds.Contains(ReadMapInt(entity, "ENTITY_ID"))))
			{
				entities[text] = source.Where((Dictionary<string, object> entity) => !choiceIds.Contains(ReadMapInt(entity, "ENTITY_ID"))).ToArray();
			}
		}
		List<Dictionary<string, object>> list = (from entity in EntityGroup(entities, "others")
			where !choiceIds.Contains(ReadMapInt(entity, "ENTITY_ID"))
			select entity).ToList();
		ConstructedEntity[] array4 = array;
		foreach (ConstructedEntity constructedEntity in array4)
		{
			int num3 = ParseEntityId(constructedEntity.EntityId);
			Dictionary<string, object> dictionary2 = (dictionary.TryGetValue(num3, out var value2) ? new Dictionary<string, object>(value2, StringComparer.Ordinal) : new Dictionary<string, object>());
			dictionary2["ENTITY_ID"] = num3;
			dictionary2.TryAdd("CONTROLLER", num);
			dictionary2.TryAdd("CARDTYPE", ChoiceCardType(constructedEntity));
			dictionary2.TryAdd("COST", constructedEntity.Cost);
			dictionary2["ZONE"] = "SETASIDE";
			dictionary2["_CARD_ID"] = constructedEntity.CardId;
			if (choiceSourceEntityId > 0)
			{
				dictionary2["CREATOR"] = choiceSourceEntityId;
			}
			if (constructedEntity.Attack != 0)
			{
				dictionary2.TryAdd("ATK", constructedEntity.Attack);
			}
			if (constructedEntity.Health != 0)
			{
				dictionary2.TryAdd("HEALTH", constructedEntity.Health);
			}
			list.Add(dictionary2);
		}
		if (list.Count > 0)
		{
			entities["others"] = list.ToArray();
		}
	}

	private static string ChoiceCardType(ConstructedEntity entity)
	{
		if (entity.IsSpell)
		{
			return "SPELL";
		}
		if (entity.IsMinion)
		{
			return "MINION";
		}
		if (entity.IsWeapon)
		{
			return "WEAPON";
		}
		if (entity.IsLocation)
		{
			return "LOCATION";
		}
		if (entity.IsHeroPower)
		{
			return "HERO_POWER";
		}
		if (!string.IsNullOrWhiteSpace(entity.CardType))
		{
			return entity.CardType.ToUpperInvariant();
		}
		return "SPELL";
	}

	private static Dictionary<string, object>? FirstEntity(IReadOnlyDictionary<string, object?> entities, string group)
	{
		return EntityGroup(entities, group).FirstOrDefault();
	}

	private static IEnumerable<Dictionary<string, object>> EntityGroup(IReadOnlyDictionary<string, object?> entities, string group)
	{
		if (!entities.TryGetValue(group, out object value) || !(value is IEnumerable<object> source))
		{
			return Array.Empty<Dictionary<string, object>>();
		}
		return source.OfType<Dictionary<string, object>>();
	}

	private static int FindGameEntityId(NeteasePredictStateSnapshot snapshot)
	{
		if (snapshot.Entities.TryGetValue("game", out object value) && value is IEnumerable<object> source)
		{
			Dictionary<string, object> dictionary = source.OfType<Dictionary<string, object>>().FirstOrDefault();
			if (dictionary != null && dictionary.TryGetValue("ENTITY_ID", out var value2))
			{
				object obj = value2;
				if (!(obj is int result))
				{
					if (obj is long num)
					{
						return (int)num;
					}
					if (int.TryParse(Convert.ToString(value2, CultureInfo.InvariantCulture), out var result2))
					{
						return result2;
					}
					return 1;
				}
				return result;
			}
		}
		return 1;
	}

	private static int ReadTagInt(ConstructedGameState state, string key, int fallback)
	{
		if (!state.Tags.TryGetValue(key, out string value) || !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
		{
			return fallback;
		}
		return result;
	}

	private static int ParseEntityId(string value)
	{
		if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
		{
			return 0;
		}
		return result;
	}

	internal static IReadOnlyList<ConstructedEntity> MulliganChoiceCards(ConstructedGameState state)
	{
		return state.Hand.ToArray();
	}

	internal static IReadOnlyList<ConstructedEntity> MulliganCards(ConstructedGameState state)
	{
		return state.Hand.Where((ConstructedEntity entity) => !ConstructedMulliganCardIdentity.IsCoin(entity)).ToArray();
	}

	internal static IReadOnlyList<ConstructedEntity> MulliganReplacementCards(ConstructedGameState state, IEnumerable<int> keptEntityIds)
	{
		HashSet<int> kept = keptEntityIds.Where((int id) => id > 0).ToHashSet();
		return (from entity in MulliganCards(state)
			where !string.Equals(entity.CardId, "END_017", StringComparison.OrdinalIgnoreCase)
			where !kept.Contains(ParseEntityId(entity.EntityId))
			select entity).ToArray();
	}

	internal static IReadOnlyList<ConstructedEntity> OrderCardsByPredictorGroup(IReadOnlyList<ConstructedEntity> cards, IReadOnlyDictionary<string, object?>? predictorEntities, string group)
	{
		if (cards.Count <= 1 || predictorEntities == null)
		{
			return cards;
		}
		Dictionary<int, ConstructedEntity> dictionary = cards.Where((ConstructedEntity card) => ParseEntityId(card.EntityId) > 0).ToDictionary((ConstructedEntity card) => ParseEntityId(card.EntityId));
		List<ConstructedEntity> list = new List<ConstructedEntity>(cards.Count);
		HashSet<int> hashSet = new HashSet<int>();
		foreach (Dictionary<string, object> item in EntityGroup(predictorEntities, group))
		{
			int num = ReadMapInt(item, "ENTITY_ID");
			if (num > 0 && hashSet.Add(num) && dictionary.TryGetValue(num, out var value))
			{
				list.Add(value);
			}
		}
		foreach (ConstructedEntity card in cards)
		{
			int num2 = ParseEntityId(card.EntityId);
			if (num2 <= 0 || hashSet.Add(num2))
			{
				list.Add(card);
			}
		}
		return list;
	}

	private static ConstructedAction? MatchLegalAction(PredictAction raw, ConstructedGameState state, bool allowPrepareSibling)
	{
		if (raw.OptionId == 0 && raw.OptionEntityId == 0)
		{
			return new ConstructedAction
			{
				Type = ConstructedActionType.EndTurn,
				OptionIndex = 0,
				Reason = "最强AI2.0 A打法结束回合"
			};
		}
		string sourceId = ((raw.OptionEntityId != 0) ? raw.OptionEntityId.ToString(CultureInfo.InvariantCulture) : null);
		string targetId = ((raw.TargetEntityId != 0) ? raw.TargetEntityId.ToString(CultureInfo.InvariantCulture) : null);
		IEnumerable<ConstructedAction> source = state.CurrentPlayableActions.AsEnumerable();
		ConstructedAction[] array = source.Where((ConstructedAction action) => action.OptionIndex == raw.OptionId).ToArray();
		if (array.Length != 0)
		{
			source = array;
		}
		source = ((sourceId == null) ? source.Where((ConstructedAction action) => string.IsNullOrWhiteSpace(action.SourceEntityId) || action.Type == ConstructedActionType.EndTurn) : source.Where((ConstructedAction action) => action.SourceEntityId == sourceId));
		if (sourceId != null && targetId == sourceId)
		{
			ConstructedAction constructedAction = source.FirstOrDefault((ConstructedAction action) => action.Type == ConstructedActionType.TradeCard);
			if ((object)constructedAction != null)
			{
				return constructedAction;
			}
			ConstructedAction constructedAction2 = source.Where((ConstructedAction action) => action.Type == ConstructedActionType.InternalOption).FirstOrDefault((ConstructedAction action) => LegalActionPreference(action, state) == 0);
			if ((object)constructedAction2 != null)
			{
				return constructedAction2;
			}
			if (raw.SubOptionId == -1 && raw.SubOptionEntityId == 0)
			{
				ConstructedEntity? constructedEntity = FindEntity(state, sourceId);
				if ((object)constructedEntity != null && constructedEntity.Zone == ConstructedZone.Hand && source.Any((ConstructedAction action) => action.OptionIndex == raw.OptionId && action.Type == ConstructedActionType.PlayCard && string.IsNullOrWhiteSpace(action.TargetEntityId)) && !source.Any((ConstructedAction action) => action.TargetEntityId == sourceId))
				{
					ConstructedEntity? constructedEntity2 = FindEntity(state, sourceId);
					if ((object)constructedEntity2 != null && constructedEntity2.IsTradeable)
					{
						IGrouping<int?, ConstructedAction>[] array2 = (from action in state.CurrentPlayableActions
							where action.Type == ConstructedActionType.TradeCard && action.SourceEntityId == sourceId && action.OptionIndex.HasValue && string.IsNullOrWhiteSpace(action.TargetEntityId) && action.Parameters.GetValueOrDefault("unity.optionPowerKeyword") == "TRADEABLE" && action.Parameters.GetValueOrDefault("unity.subOptionCount", "0") == "0"
							group action by action.OptionIndex).ToArray();
						if (array2.Length == 1)
						{
							return array2[0].First();
						}
					}
					IGrouping<int?, ConstructedAction>[] array3 = (from action in state.CurrentPlayableActions
						where action.Type == ConstructedActionType.InternalOption && action.SourceEntityId == sourceId && action.OptionIndex.HasValue && string.IsNullOrWhiteSpace(action.TargetEntityId) && (action.Parameters.GetValueOrDefault("unity.optionPowerKeyword") == "FORGE" || (allowPrepareSibling && action.Parameters.GetValueOrDefault("unity.optionPowerKeyword") == "PREPARE")) && action.Parameters.GetValueOrDefault("unity.subOptionCount", "0") == "0"
						group action by action.OptionIndex).ToArray();
					if (array3.Length == 1)
					{
						return array3[0].First();
					}
				}
			}
		}
		if (TryResolveSubOptionTargetCount(source, raw, out var targetCount))
		{
			if (targetCount > 0)
			{
				if (targetId == null)
				{
					return null;
				}
			}
			else
			{
				targetId = null;
				ConstructedAction[] source2 = source.ToArray();
				ConstructedAction constructedAction3 = (from action in source2
					where action.Type == ConstructedActionType.InternalOption
					orderby LegalActionPreference(action, state)
					select action).FirstOrDefault() ?? source2.OrderBy((ConstructedAction action) => LegalActionPreference(action, state)).FirstOrDefault();
				if ((object)constructedAction3 != null)
				{
					return constructedAction3 with
					{
						Type = ConstructedActionType.InternalOption,
						TargetEntityId = null
					};
				}
			}
		}
		if (targetId != null)
		{
			source = source.Where((ConstructedAction action) => action.TargetEntityId == targetId);
		}
		else
		{
			ConstructedAction[] array4 = source.Where((ConstructedAction action) => string.IsNullOrWhiteSpace(action.TargetEntityId)).ToArray();
			if (array4.Length != 0)
			{
				source = array4;
			}
		}
		ConstructedAction[] array5 = source.OrderBy((ConstructedAction action) => LegalActionPreference(action, state)).ToArray();
		if (array5.Length == 0)
		{
			return state.CurrentPlayableActions.FirstOrDefault((ConstructedAction action) => action.Type == ConstructedActionType.EndTurn && raw.OptionEntityId == 0);
		}
		return array5[0];
	}

	private static NeteaseBoxRecommendedAction ToInstruction(ConstructedAction action, ConstructedGameState state, PredictAction raw, IReadOnlyDictionary<string, object?>? predictorEntities)
	{
		ConstructedEntity constructedEntity = FindEntity(state, action.SourceEntityId);
		ConstructedEntity target;
		if (action.Type == ConstructedActionType.TradeCard)
		{
			target = constructedEntity;
		}
		else
		{
			target = ((raw.MagneticTargetEntityId > 0) ? FindEntity(state, raw.MagneticTargetEntityId) : FindEntity(state, action.TargetEntityId));
		}
		JsonElement subOption = ResolveSubOptionReference(action, state, raw);
		bool flag = TryResolveSubOptionTargetCount(new _003C_003Ez__ReadOnlySingleElementList<ConstructedAction>(action), raw, out var targetCount) && targetCount == 0;
		string text = ActionName(action, constructedEntity);
		NeteaseBoxRecommendedAction neteaseBoxRecommendedAction = new NeteaseBoxRecommendedAction
		{
			ActionName = text,
			Card = (((object)constructedEntity == null) ? default(JsonElement) : JsonSerializer.SerializeToElement(EntityReference(constructedEntity), JsonOptions)),
			Position = BoxRecommendationPosition(text, raw.Position),
			UsingDisguised = raw.UsingDisguised,
			SubOption = subOption
		};
		if ((object)target != null)
		{
			JsonElement jsonElement = JsonSerializer.SerializeToElement(EntityReference(target), JsonOptions);
			if (target == state.LocalHero)
			{
				neteaseBoxRecommendedAction = neteaseBoxRecommendedAction with
				{
					TargetHero = jsonElement
				};
			}
			else if (target == state.OpponentHero)
			{
				neteaseBoxRecommendedAction = neteaseBoxRecommendedAction with
				{
					OppTargetHero = jsonElement
				};
			}
			else
			{
				neteaseBoxRecommendedAction = (state.EnemyBoard.Any((ConstructedEntity entity) => entity.EntityId == target.EntityId) ? neteaseBoxRecommendedAction with
				{
					OppTarget = jsonElement
				} : neteaseBoxRecommendedAction with
				{
					Target = jsonElement
				});
			}
		}
		if (predictorEntities != null && TryMapPredictorInstruction(raw, predictorEntities, out NeteaseBoxRecommendedAction instruction))
		{
			string actionName = ((action.Type == ConstructedActionType.InternalOption || string.IsNullOrWhiteSpace(instruction.ActionName)) ? neteaseBoxRecommendedAction.ActionName : instruction.ActionName);
			neteaseBoxRecommendedAction = neteaseBoxRecommendedAction with
			{
				ActionName = actionName,
				Card = (HasRecommendationReference(instruction.Card) ? instruction.Card : neteaseBoxRecommendedAction.Card),
				Position = BoxRecommendationPosition(actionName, raw.Position),
				SubOption = (HasRecommendationReference(instruction.SubOption) ? instruction.SubOption : neteaseBoxRecommendedAction.SubOption)
			};
			if (!flag && HasAnyRecommendationTarget(instruction))
			{
				neteaseBoxRecommendedAction = neteaseBoxRecommendedAction with
				{
					Target = instruction.Target,
					OppTarget = instruction.OppTarget,
					TargetHero = instruction.TargetHero,
					OppTargetHero = instruction.OppTargetHero,
					HyphenTarget = instruction.HyphenTarget,
					HyphenOppTarget = instruction.HyphenOppTarget,
					HyphenTargetHero = instruction.HyphenTargetHero,
					HyphenOppTargetHero = instruction.HyphenOppTargetHero
				};
			}
		}
		if (string.Equals(text, "titan_power", StringComparison.OrdinalIgnoreCase) && raw.Chosen.Count > 0)
		{
			ConstructedEntity[] source = (from entityId in raw.Chosen
				select FindEntity(state, entityId.ToString(CultureInfo.InvariantCulture)) into entity
				where (object)entity != null
				select (entity)).DistinctBy((ConstructedEntity entity) => entity.EntityId, StringComparer.OrdinalIgnoreCase).ToArray();
			Dictionary<string, object>[] array = source.Where((ConstructedEntity entity) => state.FriendlyBoard.Any((ConstructedEntity candidate) => candidate.EntityId == entity.EntityId)).Select(EntityReference).ToArray();
			Dictionary<string, object>[] array2 = source.Where((ConstructedEntity entity) => state.EnemyBoard.Any((ConstructedEntity candidate) => candidate.EntityId == entity.EntityId)).Select(EntityReference).ToArray();
			neteaseBoxRecommendedAction = neteaseBoxRecommendedAction with
			{
				Target = ((array.Length == 0) ? default(JsonElement) : JsonSerializer.SerializeToElement(array, JsonOptions)),
				OppTarget = ((array2.Length == 0) ? default(JsonElement) : JsonSerializer.SerializeToElement(array2, JsonOptions)),
				TargetHero = default,
				OppTargetHero = default
			};
		}
		return neteaseBoxRecommendedAction;
	}

	private static bool HasAnyRecommendationTarget(NeteaseBoxRecommendedAction action)
	{
		if (!HasRecommendationReference(action.Target) && !HasRecommendationReference(action.OppTarget) && !HasRecommendationReference(action.TargetHero) && !HasRecommendationReference(action.OppTargetHero) && !HasRecommendationReference(action.HyphenTarget) && !HasRecommendationReference(action.HyphenOppTarget) && !HasRecommendationReference(action.HyphenTargetHero))
		{
			return HasRecommendationReference(action.HyphenOppTargetHero);
		}
		return true;
	}

	private static bool HasRecommendationReference(JsonElement element)
	{
		long value;
		return element.ValueKind switch
		{
			JsonValueKind.Object => element.EnumerateObject().Any(), 
			JsonValueKind.Array => element.GetArrayLength() > 0, 
			JsonValueKind.String => !string.IsNullOrWhiteSpace(element.GetString()), 
			JsonValueKind.Number => !element.TryGetInt64(out value) || value != 0, 
			JsonValueKind.True => true, 
			_ => false, 
		};
	}

	private static JsonElement ResolveSubOptionReference(ConstructedAction action, ConstructedGameState state, PredictAction raw)
	{
		ConstructedEntity constructedEntity = FindEntity(state, raw.SubOptionEntityId);
		if ((object)constructedEntity != null)
		{
			return JsonSerializer.SerializeToElement(EntityReference(constructedEntity), JsonOptions);
		}
		if (!TryResolveNativeSubOptionIndex(action, raw, out var index))
		{
			return default;
		}
		string text = $"unity.subOption.{index}";
		if (!action.Parameters.TryGetValue(text + ".cardId", out string value) || string.IsNullOrWhiteSpace(value))
		{
			return default;
		}
		Dictionary<string, object> dictionary = new Dictionary<string, object> { ["cardId"] = value };
		if (action.Parameters.TryGetValue(text + ".entityId", out string value2) && int.TryParse(value2, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) && result > 0)
		{
			dictionary["ENTITY_ID"] = result;
		}
		if (action.Parameters.TryGetValue(text + ".zonePosition", out string value3) && int.TryParse(value3, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result2) && result2 > 0)
		{
			dictionary["ZONE_POSITION"] = result2;
		}
		return JsonSerializer.SerializeToElement(dictionary, JsonOptions);
	}

	private static bool TryResolveSubOptionTargetCount(IEnumerable<ConstructedAction> candidates, PredictAction raw, out int targetCount)
	{
		targetCount = 0;
		foreach (ConstructedAction candidate in candidates)
		{
			if (TryResolveNativeSubOptionIndex(candidate, raw, out var index) && candidate.Parameters.TryGetValue($"unity.subOption.{index}.targetCount", out string value) && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out targetCount))
			{
				return true;
			}
		}
		return false;
	}

	private static bool TryResolveNativeSubOptionIndex(ConstructedAction action, PredictAction raw, out int index)
	{
		index = -1;
		if (!action.Parameters.TryGetValue("unity.subOptionCount", out string value) || !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) || result <= 0)
		{
			return false;
		}
		if (raw.SubOptionEntityId > 0)
		{
			for (int i = 0; i < result; i++)
			{
				if (action.Parameters.TryGetValue($"unity.subOption.{i}.entityId", out string value2) && int.TryParse(value2, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result2) && result2 == raw.SubOptionEntityId)
				{
					index = i;
					return true;
				}
			}
			return false;
		}
		index = ((raw.SubOptionId >= 0) ? raw.SubOptionId : 0);
		if (index >= 0)
		{
			return index < result;
		}
		return false;
	}

	internal static bool TryMapPredictorInstruction(PredictAction raw, IReadOnlyDictionary<string, object?> entities, out NeteaseBoxRecommendedAction instruction)
	{
		instruction = new NeteaseBoxRecommendedAction();
		if (raw.OptionId == 0 && raw.OptionEntityId == 0)
		{
			instruction = new NeteaseBoxRecommendedAction
			{
				ActionName = "end_turn",
				Position = raw.Position,
				UsingDisguised = raw.UsingDisguised
			};
			return true;
		}
		if (!TryFindPredictorEntity(entities, raw.OptionEntityId, out string group, out Dictionary<string, object> entity))
		{
			return false;
		}
		string text = Convert.ToString(entity.GetValueOrDefault("CARDTYPE"), CultureInfo.InvariantCulture) ?? "";
		string text2 = group switch
		{
			"my_hero_power" => "hero_skill", 
			"my_hero" => "hero_attack", 
			"my_lineup" => (!text.Equals("LOCATION", StringComparison.OrdinalIgnoreCase)) ? "minion_attack" : "location_power", 
			"my_hands" => (raw.TargetEntityId != raw.OptionEntityId) ? ((!text.Equals("MINION", StringComparison.OrdinalIgnoreCase)) ? ((!text.Equals("WEAPON", StringComparison.OrdinalIgnoreCase)) ? ((!text.Equals("LOCATION", StringComparison.OrdinalIgnoreCase)) ? ((!text.Equals("HERO", StringComparison.OrdinalIgnoreCase)) ? "play_special" : "play_hero") : "play_location") : "play_weapon") : "play_minion") : "trade", 
			_ => (!text.Equals("HERO_POWER", StringComparison.OrdinalIgnoreCase)) ? "common_action" : "hero_skill", 
		};
		instruction = new NeteaseBoxRecommendedAction
		{
			ActionName = text2,
			Card = PredictorEntityReference(entity),
			Position = BoxRecommendationPosition(text2, raw.Position),
			UsingDisguised = raw.UsingDisguised
		};
		if (text2 == "trade")
		{
			instruction = instruction with
			{
				Target = PredictorEntityReference(entity)
			};
		}
		if (raw.SubOptionEntityId > 0 && TryFindPredictorEntity(entities, raw.SubOptionEntityId, out string group2, out Dictionary<string, object> entity2))
		{
			instruction = instruction with
			{
				SubOption = PredictorEntityReference(entity2)
			};
		}
		if (raw.TargetEntityId <= 0 || raw.TargetEntityId == raw.OptionEntityId || !TryFindPredictorEntity(entities, raw.TargetEntityId, out string group3, out Dictionary<string, object> entity3))
		{
			return true;
		}
		JsonElement jsonElement = PredictorEntityReference(entity3);
		group2 = group3;
		NeteaseBoxRecommendedAction neteaseBoxRecommendedAction;
		if (group2 == "my_hero")
		{
			neteaseBoxRecommendedAction = instruction with
			{
				TargetHero = jsonElement
			};
		}
		else if (group2 == "opp_hero")
		{
			neteaseBoxRecommendedAction = instruction with
			{
				OppTargetHero = jsonElement
			};
		}
		else
		{
			neteaseBoxRecommendedAction = ((!group3.StartsWith("opp_", StringComparison.Ordinal)) ? instruction with
			{
				Target = jsonElement
			} : instruction with
			{
				OppTarget = jsonElement
			});
		}
		instruction = neteaseBoxRecommendedAction;
		return true;
	}

	private static bool TryMapLiveStateInstruction(PredictAction raw, ConstructedGameState state, out NeteaseBoxRecommendedAction instruction)
	{
		instruction = new NeteaseBoxRecommendedAction();
		ConstructedEntity constructedEntity = FindEntity(state, raw.OptionEntityId);
		if ((object)constructedEntity == null)
		{
			return false;
		}
		bool flag = constructedEntity.Zone == ConstructedZone.Hand && raw.TargetEntityId == raw.OptionEntityId;
		string actionName;
		if (constructedEntity.IsHeroPower)
		{
			actionName = "hero_skill";
		}
		else if (constructedEntity.Zone == ConstructedZone.FriendlyHero)
		{
			actionName = "hero_attack";
		}
		else if (constructedEntity.Zone != ConstructedZone.FriendlyBoard)
		{
			if (constructedEntity.Zone != ConstructedZone.Hand)
			{
				actionName = "common_action";
			}
			else if (flag)
			{
				actionName = "trade";
			}
			else if (constructedEntity.IsMinion)
			{
				actionName = "play_minion";
			}
			else if (constructedEntity.IsWeapon)
			{
				actionName = "play_weapon";
			}
			else if (constructedEntity.IsLocation)
			{
				actionName = "play_location";
			}
			else
			{
				actionName = (string.Equals(constructedEntity.CardType, "HERO", StringComparison.OrdinalIgnoreCase) ? "play_hero" : "play_special");
			}
		}
		else
		{
			actionName = (constructedEntity.IsLocation ? "location_power" : "minion_attack");
		}
		instruction = new NeteaseBoxRecommendedAction
		{
			ActionName = actionName,
			Card = JsonSerializer.SerializeToElement(EntityReference(constructedEntity), JsonOptions),
			Position = BoxRecommendationPosition(actionName, raw.Position),
			UsingDisguised = raw.UsingDisguised
		};
		if (flag)
		{
			instruction = instruction with
			{
				Target = JsonSerializer.SerializeToElement(EntityReference(constructedEntity), JsonOptions)
			};
			return true;
		}
		ConstructedEntity constructedEntity2 = FindEntity(state, raw.SubOptionEntityId);
		if ((object)constructedEntity2 != null)
		{
			instruction = instruction with
			{
				SubOption = JsonSerializer.SerializeToElement(EntityReference(constructedEntity2), JsonOptions)
			};
		}
		ConstructedEntity target = FindEntity(state, raw.TargetEntityId);
		if ((object)target == null)
		{
			return true;
		}
		JsonElement jsonElement = JsonSerializer.SerializeToElement(EntityReference(target), JsonOptions);
		ref NeteaseBoxRecommendedAction reference = ref instruction;
		NeteaseBoxRecommendedAction neteaseBoxRecommendedAction;
		if (target == state.LocalHero)
		{
			neteaseBoxRecommendedAction = instruction with
			{
				TargetHero = jsonElement
			};
		}
		else if (target == state.OpponentHero)
		{
			neteaseBoxRecommendedAction = instruction with
			{
				OppTargetHero = jsonElement
			};
		}
		else
		{
			neteaseBoxRecommendedAction = (state.EnemyBoard.Any((ConstructedEntity entity) => entity.EntityId == target.EntityId) ? instruction with
			{
				OppTarget = jsonElement
			} : instruction with
			{
				Target = jsonElement
			});
		}
		reference = neteaseBoxRecommendedAction;
		return true;
	}

	private static bool TryBuildJail319RerollChoice(PredictAction raw, int visibleChoiceCount, IReadOnlyDictionary<string, object?>? predictorEntities, out NeteaseBoxRecommendedAction choice)
	{
		choice = new NeteaseBoxRecommendedAction();
		if (visibleChoiceCount != 3 || raw.OptionId != 3 || predictorEntities == null)
		{
			return false;
		}
		foreach (int item in (from id in raw.Chosen.Concat(new int[3] { raw.OptionEntityId, raw.TargetEntityId, raw.SubOptionEntityId })
			where id > 0
			select id).Distinct())
		{
			if (TryFindPredictorEntity(predictorEntities, item, out string _, out Dictionary<string, object> entity) && string.Equals(Convert.ToString(entity.GetValueOrDefault("_CARD_ID"), CultureInfo.InvariantCulture), "JAIL_319t", StringComparison.OrdinalIgnoreCase))
			{
				Dictionary<string, object> value = new Dictionary<string, object>
				{
					["cardId"] = "JAIL_319t",
					["ENTITY_ID"] = 0,
					["ZONE_POSITION"] = 4
				};
				choice = new NeteaseBoxRecommendedAction
				{
					ActionName = "choice",
					Target = JsonSerializer.SerializeToElement(value, JsonOptions)
				};
				return true;
			}
		}
		return false;
	}

	private static bool TryFindPredictorEntity(IReadOnlyDictionary<string, object?> entities, int entityId, out string group, out Dictionary<string, object> entity)
	{
		foreach (string key in entities.Keys)
		{
			Dictionary<string, object> dictionary = EntityGroup(entities, key).FirstOrDefault((Dictionary<string, object> item) => ReadMapInt(item, "ENTITY_ID") == entityId);
			if (dictionary != null)
			{
				group = key;
				entity = dictionary;
				return true;
			}
		}
		group = "";
		entity = null;
		return false;
	}

	private static JsonElement PredictorEntityReference(IReadOnlyDictionary<string, object> entity)
	{
		Dictionary<string, object> dictionary = new Dictionary<string, object>();
		string value = Convert.ToString(entity.GetValueOrDefault("_CARD_ID"), CultureInfo.InvariantCulture);
		if (!string.IsNullOrWhiteSpace(value))
		{
			dictionary["cardId"] = value;
		}
		int num = ReadMapInt(entity, "ENTITY_ID");
		if (num > 0)
		{
			dictionary["ENTITY_ID"] = num;
		}
		int num2 = ReadMapInt(entity, "ZONE_POSITION");
		if (num2 > 0)
		{
			dictionary["ZONE_POSITION"] = num2;
		}
		return JsonSerializer.SerializeToElement(dictionary, JsonOptions);
	}

	private static int LegalActionPreference(ConstructedAction action, ConstructedGameState state)
	{
		if (action.Type != ConstructedActionType.InternalOption)
		{
			return 1;
		}
		ConstructedEntity source = FindEntity(state, action.SourceEntityId);
		if (string.Equals(InternalActionName(action, source), "common_action", StringComparison.Ordinal))
		{
			return 2;
		}
		return 0;
	}

	private static string ActionName(ConstructedAction action, ConstructedEntity? source)
	{
		switch (action.Type)
		{
		case ConstructedActionType.EndTurn:
			return "end_turn";
		case ConstructedActionType.Attack:
			return ((object)source != null && source.Zone == ConstructedZone.FriendlyHero) ? "hero_attack" : "minion_attack";
		case ConstructedActionType.TradeCard:
			return "trade";
		case ConstructedActionType.UseHeroPower:
		case ConstructedActionType.UseHeroPowerWithTarget:
			return "hero_skill";
		case ConstructedActionType.UseLocation:
		case ConstructedActionType.UseLocationWithTarget:
			return "location_power";
		case ConstructedActionType.ChooseOption:
			return "choice";
		case ConstructedActionType.InternalOption:
			return InternalActionName(action, source);
		default:
			if ((object)source != null && source.IsMinion)
			{
				return "play_minion";
			}
			if ((object)source != null && source.IsWeapon)
			{
				return "play_weapon";
			}
			if ((object)source != null && source.IsLocation)
			{
				return "play_location";
			}
			if (string.Equals(source?.CardType, "HERO", StringComparison.OrdinalIgnoreCase))
			{
				return "play_hero";
			}
			return "play_special";
		}
	}

	private static string InternalActionName(ConstructedAction action, ConstructedEntity? source)
	{
		string[] source2 = (from pair in action.Parameters
			where pair.Key.Contains("powerKeyword", StringComparison.OrdinalIgnoreCase)
			select pair.Value).ToArray();
		if (source2.Any((string text) => text.Contains("TITAN", StringComparison.OrdinalIgnoreCase)))
		{
			return "titan_power";
		}
		if (source2.Any((string text) => text.Contains("FORGE", StringComparison.OrdinalIgnoreCase)))
		{
			return "forge";
		}
		if (source2.Any((string text) => text.Contains("PREPARE", StringComparison.OrdinalIgnoreCase)))
		{
			return "prepare";
		}
		if (source2.Any((string text) => text.Contains("STARSHIP", StringComparison.OrdinalIgnoreCase) || text.Contains("LAUNCH", StringComparison.OrdinalIgnoreCase)))
		{
			return "launch_starship";
		}
		if (source2.Any((string text) => text.Contains("DISCARD", StringComparison.OrdinalIgnoreCase)))
		{
			return "discard";
		}
		if ((object)source != null && source.Zone == ConstructedZone.Hand && action.Parameters.TryGetValue("unity.subOptionCount", out string value) && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) && result > 0)
		{
			if (!source.IsMinion)
			{
				if (!source.IsWeapon)
				{
					if (!source.IsLocation)
					{
						if (!string.Equals(source.CardType, "HERO", StringComparison.OrdinalIgnoreCase))
						{
							return "play_special";
						}
						return "play_hero";
					}
					return "play_location";
				}
				return "play_weapon";
			}
			return "play_minion";
		}
		if ((object)source != null && source.Zone == ConstructedZone.FriendlyBoard && action.Parameters.TryGetValue("unity.subOptionCount", out string value2) && int.TryParse(value2, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result2) && result2 > 0)
		{
			return "titan_power";
		}
		return "common_action";
	}

	private static int BoxRecommendationPosition(string actionName, int rawPosition)
	{
		if (!actionName.Equals("location_power", StringComparison.OrdinalIgnoreCase))
		{
			return rawPosition;
		}
		return 0;
	}

	private static ConstructedEntity? FindEntity(ConstructedGameState state, int id)
	{
		return FindEntity(state, (id == 0) ? null : id.ToString(CultureInfo.InvariantCulture));
	}

	internal static string DescribeRawTargetSide(ConstructedGameState state, int targetEntityId)
	{
		if (targetEntityId <= 0)
		{
			return "无";
		}
		string entityId = targetEntityId.ToString(CultureInfo.InvariantCulture);
		if (state.LocalHero?.EntityId == entityId || state.GetLocalHeroPowers().Any((ConstructedEntity heroPower) => heroPower.EntityId == entityId) || state.FriendlyWeapon?.EntityId == entityId || state.Hand.Any((ConstructedEntity entity) => entity.EntityId == entityId) || state.FriendlyBoard.Any((ConstructedEntity entity) => entity.EntityId == entityId))
		{
			return "我方";
		}
		if (state.OpponentHero?.EntityId == entityId || state.EnemyWeapon?.EntityId == entityId || state.EnemyBoard.Any((ConstructedEntity entity) => entity.EntityId == entityId))
		{
			return "敌方";
		}
		return "其它";
	}

	private static ConstructedEntity? FindEntity(ConstructedGameState state, string? entityId)
	{
		if (string.IsNullOrWhiteSpace(entityId))
		{
			return null;
		}
		return EnumerateEntities(state).FirstOrDefault((ConstructedEntity entity) => entity.EntityId == entityId);
	}

	private static IEnumerable<ConstructedEntity> EnumerateEntities(ConstructedGameState state)
	{
		if ((object)state.LocalHero != null)
		{
			yield return state.LocalHero;
		}
		if ((object)state.OpponentHero != null)
		{
			yield return state.OpponentHero;
		}
		foreach (ConstructedEntity localHeroPower in state.GetLocalHeroPowers())
		{
			yield return localHeroPower;
		}
		if ((object)state.FriendlyWeapon != null)
		{
			yield return state.FriendlyWeapon;
		}
		if ((object)state.EnemyWeapon != null)
		{
			yield return state.EnemyWeapon;
		}
		foreach (ConstructedEntity item in state.Hand.Concat(state.FriendlyBoard).Concat(state.EnemyBoard).Concat(state.DiscoverOptions)
			.Concat(state.ChoiceOptions))
		{
			yield return item;
		}
	}

	private static Dictionary<string, object> EntityReference(ConstructedEntity entity)
	{
		Dictionary<string, object> dictionary = new Dictionary<string, object>
		{
			["cardId"] = entity.CardId,
			["ENTITY_ID"] = (int.TryParse(entity.EntityId, out var result) ? ((object)result) : entity.EntityId)
		};
		if (entity.Tags.TryGetValue("unity.zonePos", out string value) && int.TryParse(value, out var result2))
		{
			dictionary["ZONE_POSITION"] = result2;
		}
		return dictionary;
	}

	private static long ComputeStateSignature(ConstructedGameState state)
	{
		HashCode hashCode = default;
		hashCode.Add(state.MatchId);
		hashCode.Add(state.Turn);
		hashCode.Add(state.Phase);
		foreach (ConstructedAction currentPlayableAction in state.CurrentPlayableActions)
		{
			hashCode.Add(currentPlayableAction.Type);
			hashCode.Add(currentPlayableAction.SourceEntityId);
			hashCode.Add(currentPlayableAction.TargetEntityId);
			hashCode.Add(currentPlayableAction.OptionIndex);
		}
		foreach (ConstructedEntity item in state.Hand.Concat(state.FriendlyBoard).Concat(state.EnemyBoard).Concat(state.ChoiceOptions)
			.Concat(state.DiscoverOptions))
		{
			hashCode.Add(item.EntityId);
			hashCode.Add(item.CardId);
			hashCode.Add(item.Tags.GetValueOrDefault("unity.zonePos", ""));
		}
		return hashCode.ToHashCode();
	}

	private static void EnsureSnapshotSynchronized(NeteasePredictStateSnapshot snapshot, ConstructedGameState state, int desiredOptionId, int lastExecutedOptionsPacketId, int lastExecutedSourceEntityId)
	{
		int num = ReadMapInt(FirstEntity(snapshot.Entities, "game"), "TURN");
		if (num > 0 && state.Turn > 0 && num != state.Turn)
		{
			throw new InvalidOperationException($"最强AI2.0 等待回合状态同步（日志={num}，客户端={state.Turn}，{((num > state.Turn) ? "客户端状态落后" : "Power.log落后")}），尚未发送请求。");
		}
		HashSet<int> hashSet = (from entity in EntityGroup(snapshot.Entities, "my_hands").ToArray()
			select ReadMapInt(entity, "ENTITY_ID") into id
			where id > 0
			select id).ToHashSet();
		HashSet<int> hashSet2 = (from entity in state.Hand
			select ParseEntityId(entity.EntityId) into id
			where id > 0
			select id).ToHashSet();
		if ((hashSet.Count != hashSet2.Count || !hashSet.SetEquals(hashSet2)) && !CanUsePowerLogHandSnapshot(state.Phase, hashSet2, hashSet, desiredOptionId, lastExecutedOptionsPacketId, lastExecutedSourceEntityId))
		{
			throw new NeteaseSnapshotRefreshRequiredException("最强AI2.0 等待 Power.log 手牌与客户端局面同步，尚未发送请求。");
		}
		if (!HasContiguousLineupZonePositions(snapshot.Entities))
		{
			throw new InvalidOperationException("最强AI2.0 等待 Power.log 场面位置补齐为连续 1..N，尚未发送请求。");
		}
		if (state.Phase == ConstructedPhase.Mulligan)
		{
			int num2 = ((ReadMapInt(FirstEntity(snapshot.Entities, "my_player"), "FIRST_PLAYER") == 1) ? 3 : 5);
			if (state.Hand.Count < num2)
			{
				throw new InvalidOperationException($"最强AI2.0 等待完整起手牌（当前={state.Hand.Count}，期望={num2}），尚未发送请求。");
			}
		}
	}

	internal static bool CanUsePowerLogHandSnapshot(ConstructedPhase phase, IReadOnlySet<int> unityHandIds, IReadOnlySet<int> powerLogHandIds, int desiredOptionId, int lastExecutedOptionsPacketId, int lastExecutedSourceEntityId)
	{
		if (phase != ConstructedPhase.LocalTurn)
		{
			return false;
		}
		if (unityHandIds.Count < powerLogHandIds.Count && unityHandIds.IsSubsetOf(powerLogHandIds))
		{
			int[] source = powerLogHandIds.Where((int id) => !unityHandIds.Contains(id)).ToArray();
			if (desiredOptionId > lastExecutedOptionsPacketId && lastExecutedSourceEntityId > 0)
			{
				return !Enumerable.Contains(source, lastExecutedSourceEntityId);
			}
			return true;
		}
		if (desiredOptionId <= lastExecutedOptionsPacketId || lastExecutedSourceEntityId <= 0)
		{
			return false;
		}
		int[] array = unityHandIds.Where((int id) => !powerLogHandIds.Contains(id)).ToArray();
		if (array.Length == 1)
		{
			return array[0] == lastExecutedSourceEntityId;
		}
		return false;
	}

	internal static bool HasContiguousLineupZonePositions(IReadOnlyDictionary<string, object?> entities)
	{
		string[] array = new string[2] { "my_lineup", "opp_lineup" };
		foreach (string text in array)
		{
			Dictionary<string, object>[] array2 = EntityGroup(entities, text).ToArray();
			if (array2.Length != 0)
			{
				int[] array3 = (from entity in array2
					select ReadMapInt(entity, "ZONE_POSITION") into position
					orderby position
					select position).ToArray();
				if (array3.Length != array2.Length || array3.Where((int position, int index) => position != index + 1).Any())
				{
					return false;
				}
			}
		}
		return true;
	}

	internal static bool HasPowerLogObservedLastAction(ConstructedPhase phase, int desiredOptionId, int lastExecutedOptionsPacketId, int lastExecutedPriorityEntityId, long lastExecutedPriorityEntityBaseline, long powerLogPriorityEntitySequence)
	{
		if (phase == ConstructedPhase.LocalTurn && desiredOptionId > lastExecutedOptionsPacketId && lastExecutedPriorityEntityId > 0)
		{
			return powerLogPriorityEntitySequence > lastExecutedPriorityEntityBaseline;
		}
		return true;
	}

	internal static bool HasPowerLogAppliedLastActionZoneChange(ConstructedPhase phase, int desiredOptionId, int lastExecutedOptionsPacketId, ConstructedActionType lastExecutedActionType, int lastExecutedSourceEntityId, IReadOnlySet<int> powerLogHandIds)
	{
		bool flag = phase != ConstructedPhase.LocalTurn || desiredOptionId <= lastExecutedOptionsPacketId || lastExecutedSourceEntityId <= 0;
		if (!flag)
		{
			bool flag2 = (((uint)(lastExecutedActionType - 5) <= 1u || lastExecutedActionType == ConstructedActionType.TradeCard) ? true : false);
			flag = !flag2;
		}
		if (!flag)
		{
			return !powerLogHandIds.Contains(lastExecutedSourceEntityId);
		}
		return true;
	}

	private static IReadOnlyDictionary<int, long> SnapshotActionSequences(NeteasePredictStateSnapshot snapshot)
	{
		IReadOnlyDictionary<int, long> actionSequenceByPriorityEntity = snapshot.ActionSequenceByPriorityEntity;
		if (actionSequenceByPriorityEntity == null || actionSequenceByPriorityEntity.Count <= 0)
		{
			return new Dictionary<int, long>();
		}
		return new Dictionary<int, long>(actionSequenceByPriorityEntity);
	}

	private async Task<NeteasePredictStateSnapshot> WaitForSettledSnapshotAsync(ConstructedGameState state, int desiredOptionId, CancellationToken cancellationToken)
	{
		DateTimeOffset deadline = DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(2800.0);
		DateTimeOffset refreshAfter = DateTimeOffset.UtcNow + NeteaseSnapshotRefreshRequiredException.RefreshAfter;
		NeteasePredictStateSnapshot? failedSnapshot = null;
		InvalidOperationException ex;
		while (true)
		{
			failedSnapshot = null;
			try
			{
				NeteasePredictStateSnapshot snapshot = (failedSnapshot = _tracker.GetSnapshot());
				bool flag;
				int lastExecutedOptionsPacketId;
				int lastExecutedSourceEntityId;
				int lastExecutedPriorityEntityId;
				long lastExecutedPriorityEntityBaseline;
				ConstructedActionType lastExecutedActionType;
				lock (_sync)
				{
					flag = _attackSamplingPacing.CanSkipComparisonWindow(state, desiredOptionId, DateTimeOffset.UtcNow);
					lastExecutedOptionsPacketId = _lastExecutedOptionsPacketId;
					lastExecutedSourceEntityId = _lastExecutedSourceEntityId;
					lastExecutedPriorityEntityId = _lastExecutedPriorityEntityId;
					lastExecutedPriorityEntityBaseline = _lastExecutedPriorityEntityBaseline;
					lastExecutedActionType = _lastExecutedActionType;
				}
				EnsureSnapshotSynchronized(snapshot, state, desiredOptionId, lastExecutedOptionsPacketId, lastExecutedSourceEntityId);
				if (_tracker is Ai3PredictStateSource ai3PredictStateSource)
				{
					ai3PredictStateSource.ResetOpeningRecovery();
				}
				HashSet<int> powerLogHandIds = (from entity in EntityGroup(snapshot.Entities, "my_hands")
					select ReadMapInt(entity, "ENTITY_ID") into entityId
					where entityId > 0
					select entityId).ToHashSet();
				if (!HasPowerLogAppliedLastActionZoneChange(state.Phase, desiredOptionId, lastExecutedOptionsPacketId, lastExecutedActionType, lastExecutedSourceEntityId, powerLogHandIds))
				{
					throw new InvalidOperationException($"最强AI2.0 等待 Power.log 将上一动作实体 {lastExecutedSourceEntityId} 移出手牌区，" + "尚未发送请求。");
				}
				if (!HasPowerLogObservedLastAction(state.Phase, desiredOptionId, lastExecutedOptionsPacketId, lastExecutedPriorityEntityId, lastExecutedPriorityEntityBaseline, snapshot.ActionSequenceByPriorityEntity?.GetValueOrDefault(lastExecutedPriorityEntityId, 0L) ?? 0))
				{
					throw new InvalidOperationException($"最强AI2.0 等待 Power.log 记录上一动作实体 {lastExecutedPriorityEntityId}（基线={lastExecutedPriorityEntityBaseline}，当前序号={snapshot.ActionSequenceByPriorityEntity?.GetValueOrDefault(lastExecutedPriorityEntityId, 0L) ?? 0}），" + "尚未发送请求。");
				}
				TimeSpan timeSpan = DateTimeOffset.UtcNow - snapshot.LastMutationAt;
				if (snapshot.LastMutationAt == DateTimeOffset.MinValue || timeSpan >= PowerLogSettleQuietPeriod)
				{
					int num = Volatile.Read(in _ai3BoxSamplingWaitMs);
					if (num > 0 && snapshot.IsBoxCompatible && state.Phase == ConstructedPhase.LocalTurn && !ConstructedHumanizedPacingScheduler.IsRopeActive(state) && DateTimeOffset.UtcNow - snapshot.NativeOptionsObservedAt < TimeSpan.FromMilliseconds(num))
					{
						if (!flag)
						{
							throw new InvalidOperationException("最强AI3.0 等待本次原生 OptionsPacket 完成盒子采样周期。");
						}
						Log?.Invoke($"最强AI2.0 连续随从攻击：新局面同步完成，省略额外采样等待（optionId={desiredOptionId}）。");
					}
					return snapshot;
				}
				ex = new InvalidOperationException("最强AI2.0 等待 Power.log 本次动画局面稳定，尚未发送请求。");
			}
			catch (InvalidOperationException ex2)
			{
				if (ex2 is NeteaseSnapshotRefreshRequiredException && DateTimeOffset.UtcNow >= refreshAfter)
				{
					throw;
				}
				ex = ex2;
			}
			if (DateTimeOffset.UtcNow >= deadline)
			{
				break;
			}
			await Task.Delay(25, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		}
		cancellationToken.ThrowIfCancellationRequested();
		if (failedSnapshot != null && _tracker is Ai3PredictStateSource ai3PredictStateSource2)
		{
			ai3PredictStateSource2.ObserveOpeningTimeout(state, ReadMapInt(FirstEntity(failedSnapshot.Entities, "game"), "TURN"));
		}
		throw ex ?? new InvalidOperationException("最强AI2.0 等待局面同步超时，尚未发送请求。");
	}

	private static int ReadMapInt(IReadOnlyDictionary<string, object>? map, string key)
	{
		if (map == null || !map.TryGetValue(key, out object value))
		{
			return 0;
		}
		object obj = value;
		if (!(obj is int result))
		{
			if (obj is long num)
			{
				return checked((int)num);
			}
			if (int.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result2))
			{
				return result2;
			}
			return 0;
		}
		return result;
	}

	private int LastExecutedSourceEntityId()
	{
		lock (_sync)
		{
			return _lastExecutedSourceEntityId;
		}
	}

	private int LastExecutedPriorityEntityId()
	{
		lock (_sync)
		{
			return _lastExecutedPriorityEntityId;
		}
	}

	internal static bool ShouldClearLastActionSynchronization(ConstructedActionType actionType)
	{
		return actionType == ConstructedActionType.ChooseOption;
	}

	private void ClearPendingRawRecommendationLocked()
	{
		_pendingRawActions = Array.Empty<PredictAction>();
		_pendingRawOptionId = 0;
		_pendingRawChoiceId = 0;
		_pendingRawExpiresAt = DateTimeOffset.MinValue;
		_pendingRawDiagnosticRecorded = false;
	}

	private void ClearPrefetchedChoiceLocked()
	{
		_choicePrefetchEpoch++;
		_activeChoicePrefetch = null;
		_activeChoicePrefetchId = 0;
		_prefetchedChoice = null;
	}

	internal static Uri BuildEndpoint(NeteaseDirectRequestProfile profile, bool arena = false)
	{
		if (arena)
		{
			return new Uri("https://hs-api.lushi.163.com/hs/predict/arena_substep?sid=" + Uri.EscapeDataString(profile.Sid) + "&compress=1&client_type=" + Uri.EscapeDataString(profile.ClientType) + "&version=" + Uri.EscapeDataString(profile.Version));
		}
		char c = (profile.Endpoint.Contains('?') ? '&' : '?');
		return new Uri(profile.Endpoint + c + "sid=" + Uri.EscapeDataString(profile.Sid) + "&compress=1&rank=0&client_type=" + Uri.EscapeDataString(profile.ClientType) + "&version=" + Uri.EscapeDataString(profile.Version));
	}

	internal static string EncodeRequestCipher(byte[] value, bool boxCompatible)
	{
		string text = Convert.ToBase64String(value).Replace('+', '-').Replace('/', '_');
		if (!boxCompatible)
		{
			return text.TrimEnd('=');
		}
		return text;
	}

	private static byte[] Base64UrlDecode(string value)
	{
		string text = value.Replace('-', '+').Replace('_', '/');
		text = text.PadRight(text.Length + (4 - text.Length % 4) % 4, '=');
		return Convert.FromBase64String(text);
	}
}
