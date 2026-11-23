using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using HsAuto.Core.Models;

namespace HsAuto.Core.Automation.Native;

internal sealed class Ai3ExchangeJournal : IAsyncDisposable
{
	[JsonConverter(typeof(RawJsonConverter))]
	private sealed record RawJson(byte[] Utf8);

	private sealed class RawJsonConverter : JsonConverter<RawJson>
	{
		public override RawJson Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
		{
			throw new NotSupportedException();
		}

		public override void Write(Utf8JsonWriter writer, RawJson value, JsonSerializerOptions options)
		{
			writer.WriteRawValue(value.Utf8);
		}
	}

	private readonly Channel<object> _records = Channel.CreateBounded<object>(new BoundedChannelOptions(256)
	{
		SingleReader = true,
		FullMode = BoundedChannelFullMode.Wait
	});

	private readonly Task _writer;

	private long _sequence;

	private int _dropped;

	private int _nativeReads;

	private double _nativeReadTotalMs;

	private double _nativeReadMaxMs;

	private long _nativeReadCalls;

	private Ai3ExchangeJournal(string directory)
	{
		Ai3ExchangeJournal ai3ExchangeJournal = this;
		_writer = Task.Run(async () =>
		{
			Directory.CreateDirectory(directory);
			string path = Path.Combine(directory, $"ai3-{Environment.ProcessId}-{Guid.NewGuid():N}.jsonl");
			await using FileStream stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65536, FileOptions.Asynchronous);
			await using StreamWriter writer = new StreamWriter(stream)
			{
				AutoFlush = true
			};
			await foreach (object item in ai3ExchangeJournal._records.Reader.ReadAllAsync())
			{
				await writer.WriteLineAsync(JsonSerializer.Serialize(item)).ConfigureAwait(continueOnCapturedContext: false);
			}
			await writer.WriteLineAsync(JsonSerializer.Serialize(new
			{
				Kind = "closed",
				Dropped = ai3ExchangeJournal._dropped
			})).ConfigureAwait(continueOnCapturedContext: false);
		});
	}

	public static Ai3ExchangeJournal? OpenForAcceptance(string? directory = null)
	{
		if (directory == null)
		{
			directory = Environment.GetEnvironmentVariable("HSAUTO_AI3_CAPTURE_DIRECTORY");
		}
		if (string.IsNullOrWhiteSpace(directory))
		{
			return null;
		}
		if (!Path.IsPathFullyQualified(directory))
		{
			throw new ArgumentException("AI3 capture directory must be absolute.");
		}
		return new Ai3ExchangeJournal(directory);
	}

	public long Request(byte[] json, string tasks)
	{
		long num = Interlocked.Increment(ref _sequence);
		Enqueue(new
		{
			Kind = "request",
			Id = num,
			At = DateTimeOffset.UtcNow,
			Tasks = tasks,
			Json = new RawJson(json)
		});
		return num;
	}

	public void Response(long id, byte[] json)
	{
		Enqueue(new
		{
			Kind = "response",
			Id = id,
			At = DateTimeOffset.UtcNow,
			Json = new RawJson(json)
		});
	}

	public void Failure(long id, Exception error)
	{
		Enqueue(new
		{
			Kind = "failure",
			Id = id,
			At = DateTimeOffset.UtcNow,
			Error = error.GetType().Name
		});
	}

	public void Battlegrounds(string kind, object data)
	{
		Enqueue(new
		{
			Kind = kind,
			At = DateTimeOffset.UtcNow,
			Data = data
		});
	}

	public void Unmapped(int optionsId, object recommendation, ConstructedGameState state, bool deferred)
	{
		Enqueue(new
		{
			Kind = "unmapped",
			At = DateTimeOffset.UtcNow,
			OptionsId = optionsId,
			Deferred = deferred,
			Recommendation = recommendation,
			State = state
		});
	}

	public void Terminal(PowerLogTerminalState terminal, NativeInputs? inputs)
	{
		Enqueue(new
		{
			Kind = "terminal",
			At = terminal.At,
			GameEntityId = terminal.GameEntityId,
			Turn = terminal.Turn,
			StateRevision = terminal.StateRevision,
			Source = "Power.log",
			State = "COMPLETE",
			OptionsId = (inputs?.Options?.Id).GetValueOrDefault(),
			ChoiceIds = (inputs?.Choices.Select((NativeChoice c) => c.Id).ToArray() ?? Array.Empty<int>()),
			InputAt = inputs?.CapturedAt,
			Epoch = inputs?.Epoch
		});
	}

	public void BridgeTiming(UnityBridgeCallTiming timing)
	{
		Enqueue(new
		{
			Kind = "bridge-timing",
			At = DateTimeOffset.UtcNow,
			TotalMs = timing.Elapsed.TotalMilliseconds,
			StateBuildMs = timing.StateBuildMs,
			GameFrame = timing.GameFrame,
			EntityMapCount = timing.EntityMapCount,
			ResponseBytes = timing.ResponseBytes,
			StateBuildPhases = timing.StateBuildPhases
		});
	}

	public void NativeRead(Ai3NativeReadTiming timing)
	{
		_nativeReads++;
		_nativeReadTotalMs += timing.Milliseconds;
		_nativeReadMaxMs = Math.Max(_nativeReadMaxMs, timing.Milliseconds);
		_nativeReadCalls += timing.ReadCalls;
		if (_nativeReads >= 100)
		{
			Enqueue(new
			{
				Kind = "native-timing",
				At = timing.At,
				Count = _nativeReads,
				TotalMs = _nativeReadTotalMs,
				MaxMs = _nativeReadMaxMs,
				Calls = _nativeReadCalls
			});
			_nativeReads = 0;
			_nativeReadTotalMs = 0.0;
			_nativeReadMaxMs = 0.0;
			_nativeReadCalls = 0L;
		}
	}

	public void Executed(string uuid, ConstructedGameState state, ConstructedAction action)
	{
		Enqueue(new
		{
			Kind = "executed",
			At = DateTimeOffset.UtcNow,
			Uuid = uuid,
			MatchId = state.MatchId,
			Turn = state.Turn,
			Phase = state.Phase.ToString(),
			OptionsId = state.Tags.GetValueOrDefault("unity.optionsPacketId"),
			Action = action
		});
	}

	private void Enqueue(object item)
	{
		if (!_records.Writer.TryWrite(item) || _writer.IsFaulted)
		{
			Interlocked.Increment(ref _dropped);
		}
	}

	public async ValueTask DisposeAsync()
	{
		_records.Writer.TryComplete();
		await _writer.ConfigureAwait(continueOnCapturedContext: false);
		if (_dropped != 0)
		{
			throw new IOException($"AI3 acceptance journal lost {_dropped} records.");
		}
	}
}
