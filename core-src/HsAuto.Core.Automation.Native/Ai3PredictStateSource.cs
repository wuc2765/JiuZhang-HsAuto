using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Models;

namespace HsAuto.Core.Automation.Native;

internal sealed class Ai3PredictStateSource : INeteasePredictStateSource, IAsyncDisposable
{
	private readonly NeteasePowerLogStateTracker _history;

	private Exception? _fatalReaderFailure;

	private readonly Ai3OpeningLogRecovery _openingRecovery = new Ai3OpeningLogRecovery();

	private string? _recheckEpoch;

	private CancellationTokenSource? _stop;

	private Task? _worker;

	private NativeInputs? _inputs;

	private NativeEnumCatalog? _enums;

	private string _error = "等待原生输入对象";

	private long _optionsObservedAtUnixMs;

	private PeriodicTimer? _nativeTimer;

	private long _arenaBurstUntilUnixMs;

	private readonly object _arenaInputsSync = new object();

	private readonly List<NativeInputs> _arenaRecentInputs = new List<NativeInputs>();

	public bool HasAuthoritativeGameOver => (object)_history.TerminalState != null;

	internal PowerLogTerminalState? AuthoritativeTerminalState => _history.TerminalState;

	internal int RewindSequence => _history.RewindSequence;

	public event Action<string>? Log;

	public event Action<PowerLogTerminalState, NativeInputs?>? TerminalObserved;

	public event Action<Ai3NativeReadTiming>? ReadMeasured;

	internal event Action<NativeInputs>? InputsObserved;

	internal void ResetOpeningRecovery()
	{
		_openingRecovery.Reset();
	}

	internal void ObserveOpeningTimeout(ConstructedGameState state, int logTurn)
	{
		NativeInputs nativeInputs = Volatile.Read(in _inputs);
		if (nativeInputs != null && !HasAuthoritativeGameOver && !(DateTimeOffset.UtcNow - nativeInputs.CapturedAt > TimeSpan.FromSeconds(2.0)))
		{
			switch (_openingRecovery.Observe(nativeInputs.Epoch, state, logTurn, DateTimeOffset.UtcNow))
			{
			case OpeningLogAction.Replay:
				Volatile.Write(ref _recheckEpoch, nativeInputs.Epoch);
				Log?.Invoke($"开局回合不同步（日志={logTurn}，客户端={state.Turn}），重新核对本进程的 Power.log。");
				break;
			case OpeningLogAction.RecoverClient:
				throw new Ai3OpeningLogRecoveryException(logTurn, state.Turn);
			}
		}
	}

	public Ai3PredictStateSource()
		: this(CreateConstructedHistory())
	{
	}

	internal static NeteasePowerLogStateTracker CreateConstructedHistory()
	{
		return new NeteasePowerLogStateTracker(preferLocalChoiceHeaderWithoutController: false, boxNativeOrder: true, omitEmptyDeckPops: true, arenaEntityGroups: false, deferInferredPlayerTag: true, preserveRewindPlayerTags: true, captureBattlegroundsBoundaries: false, freezePlayedCardIdsAtFirstBlockEnd: true, applyDormantCachedTags: true, deferInferredPlayerTagBatch: true, includeSecretParentAttachments: true, captureBattlegroundsDuosMetadata: false, limitGraveyardTo100: true);
	}

	internal static NeteasePowerLogStateTracker CreateArenaHistory()
	{
		return new NeteasePowerLogStateTracker(preferLocalChoiceHeaderWithoutController: false, boxNativeOrder: true, omitEmptyDeckPops: true, arenaEntityGroups: true, deferInferredPlayerTag: true, preserveRewindPlayerTags: true, captureBattlegroundsBoundaries: false, freezePlayedCardIdsAtFirstBlockEnd: false, applyDormantCachedTags: true);
	}

	internal Ai3PredictStateSource(NeteasePowerLogStateTracker history)
	{
		_history = history;
		_history.Log += (string message) =>
		{
			Log?.Invoke(message);
		};
		_history.TerminalStateObserved += (PowerLogTerminalState terminal) =>
		{
			TerminalObserved?.Invoke(terminal, Volatile.Read(in _inputs));
		};
	}

	internal void EnableArenaRewindCapture()
	{
		_history.CaptureRewindOptionBoundaries = true;
	}

	internal void BeginArenaRewindInputWindow()
	{
		if (!_history.CaptureRewindOptionBoundaries)
		{
			return;
		}
		lock (_arenaInputsSync)
		{
			_arenaBurstUntilUnixMs = DateTimeOffset.UtcNow.AddSeconds(2.0).ToUnixTimeMilliseconds();
			PeriodicTimer nativeTimer = _nativeTimer;
			if (nativeTimer != null)
			{
				nativeTimer.Period = TimeSpan.FromMilliseconds(10.0);
			}
		}
	}

	internal void RecordArenaNativeInputs(NativeInputs inputs)
	{
		if (!_history.CaptureRewindOptionBoundaries)
		{
			return;
		}
		lock (_arenaInputsSync)
		{
			if (_arenaRecentInputs.Count > 0)
			{
				List<NativeInputs> arenaRecentInputs = _arenaRecentInputs;
				if (arenaRecentInputs[arenaRecentInputs.Count - 1].Epoch != inputs.Epoch)
				{
					_arenaRecentInputs.Clear();
				}
			}
			if ((object)inputs.Options != null && !_arenaRecentInputs.Any((NativeInputs i) => i.Options?.Id == inputs.Options.Id))
			{
				_arenaRecentInputs.Add(inputs);
				if (_arenaRecentInputs.Count > 4)
				{
					_arenaRecentInputs.RemoveAt(0);
				}
			}
		}
	}

	internal NeteasePredictStateSnapshot? GetFirstArenaRewindSnapshot(int afterSequence)
	{
		NeteasePredictStateSnapshot snapshot = _history.GetFirstRewindOptions(afterSequence);
		if ((object)snapshot == null)
		{
			return null;
		}
		NativeInputs nativeInputs;
		lock (_arenaInputsSync)
		{
			nativeInputs = _arenaRecentInputs.FirstOrDefault((NativeInputs i) => i.Options?.Id == snapshot.NativeOptionsId);
		}
		if ((object)nativeInputs == null)
		{
			return null;
		}
		return BindNativeOptions(snapshot, nativeInputs);
	}

	public void ThrowIfMatchEnded()
	{
		if (HasAuthoritativeGameOver)
		{
			throw new NeteaseSnapshotRefreshRequiredException("最强AI3.0 已从权威日志确认终局，取消推荐请求并等待结算。");
		}
	}

	public async Task InitializeAsync(int hearthstoneProcessId, string battleTag, CancellationToken cancellationToken)
	{
		if (_worker != null)
		{
			throw new InvalidOperationException("AI3 source is already running.");
		}
		cancellationToken.ThrowIfCancellationRequested();
		Process process = Process.GetProcessById(hearthstoneProcessId);
		try
		{
			DateTime started = process.StartTime.ToUniversalTime();
			string directoryName = Path.GetDirectoryName(process.MainModule.FileName);
			_enums = new NativeEnumCatalog(Path.Combine(directoryName, "Hearthstone_Data", "Managed"));
			var (reader, sessionDirectory) = await Ai3ReaderStartup.OpenAsync(() => new HearthstoneNativeReader(hearthstoneProcessId), (HearthstoneNativeReader candidate) =>
			{
				if (!(candidate.Runtime.ProcessStartTimeUtc == started))
				{
					throw new InvalidOperationException("最强AI3.0 目标炉石进程已更换。");
				}
				return candidate.ReadLogSessionDirectory();
			}, () => !process.HasExited, Log, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			try
			{
				string text = HearthstoneNativeReader.BindPowerLogPath(directoryName, sessionDirectory);
				Log?.Invoke("最强AI3.0 已绑定原生 Power.log：" + text);
				await _history.InitializeBoundAsync(hearthstoneProcessId, battleTag, text, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			}
			catch
			{
				reader.Dispose();
				throw;
			}
			_stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			_worker = Task.Run(async () =>
			{
				(string Epoch, int Id) previousPacket = (Epoch: "", Id: 0);
				using (reader)
				{
					using PeriodicTimer timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100.0));
					lock (_arenaInputsSync)
					{
						_nativeTimer = timer;
					}
					try
					{
						while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(continueOnCapturedContext: false))
						{
							try
							{
								if (_history.CaptureRewindOptionBoundaries)
								{
									lock (_arenaInputsSync)
									{
										if (timer.Period != TimeSpan.FromMilliseconds(100.0) && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= _arenaBurstUntilUnixMs)
										{
											timer.Period = TimeSpan.FromMilliseconds(100.0);
										}
									}
								}
								long timestamp = Stopwatch.GetTimestamp();
								long readCalls = reader.Runtime.ReadCalls;
								NativeInputs nativeInputs = reader.ReadInputs();
								if (Volatile.Read(in _recheckEpoch) != null)
								{
									string text2 = Interlocked.Exchange(ref _recheckEpoch, null);
									if (text2 != null && nativeInputs?.Epoch == text2)
									{
										try
										{
											string text3 = reader.ReadLogSessionDirectory();
											if (text3 != null)
											{
												_history.RequestOpeningReplay(HearthstoneNativeReader.BindPowerLogPath(directoryName, text3));
											}
										}
										catch (Exception ex) when ((ex is IOException || ex is InvalidOperationException || ex is InvalidDataException || ex is ArgumentException) ? true : false)
										{
											Log?.Invoke("开局日志目录暂时不可用：" + ex.GetType().Name);
										}
									}
								}
								ReadMeasured?.Invoke(new Ai3NativeReadTiming(DateTimeOffset.UtcNow, Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds, reader.Runtime.ReadCalls - readCalls, (nativeInputs?.Options?.Id).GetValueOrDefault()));
								(string, int) tuple = (nativeInputs?.Epoch ?? "", (nativeInputs?.Options?.Id).GetValueOrDefault());
								(string, int) tuple2 = tuple;
								(string, int) tuple3 = previousPacket;
								if (tuple2.Item1 != tuple3.Item1 || tuple2.Item2 != tuple3.Item2)
								{
									previousPacket = tuple;
									Volatile.Write(ref _optionsObservedAtUnixMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
								}
								NativePlayer nativePlayer = nativeInputs?.Players.SingleOrDefault((NativePlayer p) => p.Local);
								if ((object)nativePlayer != null)
								{
									_history.SetAuthoritativeLocalPlayerId(nativePlayer.Id);
								}
								Volatile.Write(ref _inputs, nativeInputs);
								Volatile.Write(ref _error, "");
								if ((object)nativeInputs != null)
								{
									RecordArenaNativeInputs(nativeInputs);
								}
								if ((object)nativeInputs != null)
								{
									InputsObserved?.Invoke(nativeInputs);
								}
							}
							catch (Exception ex) when ((ex is IOException || ex is InvalidDataException) && !HsAuto.Core.Monitoring.MemoryFailure.Is(ex))
							{
								Volatile.Write(ref _inputs, null);
								Volatile.Write(ref _error, ex.Message);
							}
							catch (InvalidOperationException ex2) when (!HsAuto.Core.Monitoring.MemoryFailure.Is(ex2))
							{
								Volatile.Write(ref _inputs, null);
								Volatile.Write(ref _error, ex2.Message);
								if (ex2.Message == "目标炉石已退出。")
								{
									break;
								}
							}
							catch (Exception ex3)
							{
								if (HsAuto.Core.Monitoring.MemoryFailure.Is(ex3))
								{
									Volatile.Write(ref _fatalReaderFailure, ex3);
									break;
								}
								Volatile.Write(ref _inputs, null);
								Volatile.Write(ref _error, ex3.GetType().Name + ": " + ex3.Message);
								Log?.Invoke("最强AI3.0 原生读取停止：" + _error);
								break;
							}
						}
					}
					catch (OperationCanceledException) when (_stop.IsCancellationRequested)
					{
					}
					finally
					{
						lock (_arenaInputsSync)
						{
							_nativeTimer = null;
						}
					}
				}
			}, CancellationToken.None);
			Log?.Invoke("最强AI3.0 已启动独立跨进程读取器；Power.log 提供连续事件历史，游戏内没有新增队列。");
		}
		finally
		{
			process.Dispose();
		}
	}

	public NeteasePredictStateSnapshot GetSnapshot()
	{
		if (Volatile.Read(ref _fatalReaderFailure) is Exception failure)
		{
			ExceptionDispatchInfo.Capture(failure).Throw();
		}
		if (_history.ReplayingOpening)
		{
			throw new InvalidOperationException("等待本账号开局日志重建。");
		}
		int replayGen = _history.OpeningReplayGeneration;
		ThrowIfMatchEnded();
		NativeInputs nativeInputs = Volatile.Read(in _inputs);
		if ((object)nativeInputs == null || DateTimeOffset.UtcNow - nativeInputs.CapturedAt > TimeSpan.FromSeconds(2.0))
		{
			throw new InvalidOperationException("最强AI3.0 原生输入尚未同步：" + Volatile.Read(in _error));
		}
		NativePlayer local = nativeInputs.Players.SingleOrDefault((NativePlayer p) => p.Local) ?? throw new InvalidOperationException("最强AI3.0 无法确认原生本方玩家。");
		_history.SetAuthoritativeLocalPlayerId(local.Id);
		NeteasePredictStateSnapshot neteasePredictStateSnapshot = _history.GetSnapshot();
		if (_history.ReplayingOpening || _history.OpeningReplayGeneration != replayGen)
		{
			throw new InvalidOperationException("等待本账号开局日志重建。");
		}
		NativeChoice nativeChoice = nativeInputs.Choices.SingleOrDefault((NativeChoice c) => c.PlayerId == local.Id);
		if (neteasePredictStateSnapshot.ChoiceType == "MULLIGAN")
		{
			var mulligan = _history.GetReceivedMulliganSnapshot(neteasePredictStateSnapshot.ChoiceId);
			if (_history.ReplayingOpening || _history.OpeningReplayGeneration != replayGen)
			{
				throw new InvalidOperationException("等待本账号开局日志重建。");
			}
			neteasePredictStateSnapshot = mulligan ?? throw new InvalidOperationException("最强AI3.0 等待起手选择包接收完成。");
		}
		if (neteasePredictStateSnapshot.ChoiceId > 0 && ((object)nativeChoice == null || nativeChoice.Id != neteasePredictStateSnapshot.ChoiceId || nativeChoice.Source != neteasePredictStateSnapshot.ChoiceSourceEntityId || nativeChoice.Min != neteasePredictStateSnapshot.ChoiceCountMin || nativeChoice.Max != neteasePredictStateSnapshot.ChoiceCountMax || _enums.Name("CHOICE_TYPE", nativeChoice.Type) != neteasePredictStateSnapshot.ChoiceType || !nativeChoice.Entities.SequenceEqual(neteasePredictStateSnapshot.ChoiceEntityIds ?? Array.Empty<int>())))
		{
			throw new InvalidOperationException($"最强AI3.0 日志选择包与原生选择对象尚未一致：日志 {neteasePredictStateSnapshot.ChoiceId}/{neteasePredictStateSnapshot.ChoiceSourceEntityId}/{neteasePredictStateSnapshot.ChoiceCountMin}..{neteasePredictStateSnapshot.ChoiceCountMax}，原生 {nativeChoice?.Id}/{nativeChoice?.Source}/{nativeChoice?.Min}..{nativeChoice?.Max}。");
		}
		return BindNativeOptions(neteasePredictStateSnapshot, nativeInputs);
	}

	private NeteasePredictStateSnapshot BindNativeOptions(NeteasePredictStateSnapshot snapshot, NativeInputs inputs)
	{
		IReadOnlyList<Dictionary<string, object>> readOnlyList = (((object)inputs.Options == null) ? null : BuildOptions(inputs.Options, inputs.OptionEntities, _enums, snapshot.BoxEntityCardIds));
		if (readOnlyList != null)
		{
			BindHistoryControllers(readOnlyList, snapshot.BoxEntityControllers);
		}
		return snapshot with
		{
			NativeOptionsId = (inputs.Options?.Id ?? 0),
			NativeOptions = readOnlyList,
			NativeOptionsObservedAt = DateTimeOffset.FromUnixTimeMilliseconds(Volatile.Read(in _optionsObservedAtUnixMs))
		};
	}

	public void SetAuthoritativeLocalPlayerId(int playerId)
	{
		NativePlayer nativePlayer = Volatile.Read(in _inputs)?.Players.SingleOrDefault((NativePlayer p) => p.Local);
		if ((object)nativePlayer != null && playerId > 0 && playerId != nativePlayer.Id)
		{
			throw new InvalidOperationException("最强AI3.0 原生玩家与执行器账号状态不一致。");
		}
	}

	public string ResolveLocalBattleTag(string fallbackBattleTag)
	{
		return _history.ResolveLocalBattleTag(Volatile.Read(in _inputs)?.Players.SingleOrDefault((NativePlayer p) => p.Local)?.Name ?? fallbackBattleTag);
	}

	internal static void BindHistoryControllers(IReadOnlyList<Dictionary<string, object>> options, IReadOnlyDictionary<int, int>? controllers)
	{
		foreach (Dictionary<string, object> option in options)
		{
			if (option.TryGetValue("entity_id", out var value) && value is int num && num > 0)
			{
				if (controllers == null || !controllers.TryGetValue(num, out var value2))
				{
					throw new NeteaseSnapshotRefreshRequiredException("最强AI3.0 等待原生选项对应的日志实体。");
				}
				option["player_id"] = value2;
			}
		}
	}

	internal static IReadOnlyList<Dictionary<string, object>> BuildOptions(NativeOptions packet, NativeEntity[] entities, NativeEnumCatalog enums, IReadOnlyDictionary<int, string>? historyCardIds = null)
	{
		Dictionary<int, NativeEntity> byId = entities.ToDictionary((NativeEntity e) => e.Id);
		int key = enums.Types["GAME_TAG"].Single((KeyValuePair<int, string> p) => p.Value == "CONTROLLER").Key;
		Dictionary<int, Dictionary<string, object>> options = new Dictionary<int, Dictionary<string, object>>();
		NativeOption[] options2 = packet.Options;
		foreach (NativeOption nativeOption in options2)
		{
			Dictionary<string, object> dictionary = new Dictionary<string, object>
			{
				["id"] = nativeOption.Index,
				["type"] = enums.Name("Option.OptionType", nativeOption.Type),
				["error"] = enums.Name("PlayErrors.ErrorType", nativeOption.Main.Error)
			};
			if (nativeOption.Main.EntityId > 0)
			{
				dictionary["entity_id"] = nativeOption.Main.EntityId;
				if (!byId.TryGetValue(nativeOption.Main.EntityId, out var value))
				{
					throw new InvalidOperationException("原生选项实体尚不可用。");
				}
				int valueOrDefault = value.Tags.GetValueOrDefault(key);
				if (valueOrDefault > 0)
				{
					dictionary["player_id"] = valueOrDefault;
				}
			}
			AddTargets(dictionary, nativeOption.Main.Targets);
			if (nativeOption.Subs.Length != 0)
			{
				Dictionary<string, object>[] subs = nativeOption.Subs.Select((NativeSubOption sub, int index) =>
				{
					string text = byId.GetValueOrDefault(sub.EntityId)?.CardId;
					if (string.IsNullOrWhiteSpace(text))
					{
						text = historyCardIds?.GetValueOrDefault(sub.EntityId);
					}
					if (sub.EntityId > 0 && string.IsNullOrWhiteSpace(text))
					{
						throw new NeteaseSnapshotRefreshRequiredException("最强AI3.0 等待抉择子选项卡牌身份同步，尚未发送请求。");
					}
					Dictionary<string, object> dictionary2 = new Dictionary<string, object>
					{
						["id"] = index,
						["entity_id"] = sub.EntityId,
						["error"] = enums.Name("PlayErrors.ErrorType", sub.Error),
						["card_id"] = text ?? ""
					};
					AddTargets(dictionary2, sub.Targets);
					return dictionary2;
				}).ToArray();
				dictionary["sub_options"] = (from i in BoxEntityOrder.Enumerate(Enumerable.Range(0, subs.Length))
					select subs[i]).ToArray();
			}
			options.Add(nativeOption.Index, dictionary);
		}
		return (from id in BoxEntityOrder.Enumerate(options.Keys)
			select options[id]).ToArray();
	}

	private static void AddTargets(Dictionary<string, object> entry, NativeTarget[] targets)
	{
		(NativeTarget, int)[] array = (from t in targets.Select((NativeTarget target, int index) => (target: target, index: index))
			where t.target.Error == 0 && t.target.Id > 0
			select t).ToArray();
		if (array.Length != 0)
		{
			Dictionary<int, Dictionary<string, object>> byId = array.ToDictionary(((NativeTarget target, int index) t) => t.index, ((NativeTarget target, int index) t) => new Dictionary<string, object>
			{
				["id"] = t.index,
				["entity_id"] = t.target.Id
			});
			entry["targets"] = (from id in BoxEntityOrder.Enumerate(byId.Keys)
				select byId[id]).ToArray();
		}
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
		await _history.DisposeAsync().ConfigureAwait(continueOnCapturedContext: false);
		_stop?.Dispose();
	}
}
