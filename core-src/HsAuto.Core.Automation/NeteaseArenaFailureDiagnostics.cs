using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using HsAuto.Core.Models;

namespace HsAuto.Core.Automation;

internal static class NeteaseArenaFailureDiagnostics
{
	private sealed record Record(DateTimeOffset At, int ProcessId, int OptionId, int Turn, string Error, byte[] Json);

	private static readonly Channel<Record> Queue;

	private static long _nextNormalizationDiagnostic;

	static NeteaseArenaFailureDiagnostics()
	{
		Queue = Channel.CreateBounded<Record>(new BoundedChannelOptions(8)
		{
			SingleReader = true,
			FullMode = BoundedChannelFullMode.DropWrite
		});
		Task.Run((Func<Task?>)WriteAsync);
	}

	internal static void Save(int processId, int optionId, int turn, string error, byte[] requestJson)
	{
		if (requestJson.Length <= 1048576)
		{
			Queue.Writer.TryWrite(new Record(DateTimeOffset.UtcNow, processId, optionId, turn, error, requestJson));
		}
	}

	internal static void SaveNormalization(IReadOnlyDictionary<string, object?> before, IReadOnlyDictionary<string, object?> after, ConstructedGameState state)
	{
		long tickCount = Environment.TickCount64;
		long num = Interlocked.Read(in _nextNormalizationDiagnostic);
		if (tickCount < num || Interlocked.CompareExchange(ref _nextNormalizationDiagnostic, tickCount + 10000, num) != num)
		{
			return;
		}
		try
		{
			int.TryParse(state.Tags.GetValueOrDefault("unity.optionsPacketId"), out var result);
			Save(0, result, state.Turn, "Normalized lineup differs from authoritative positions", JsonSerializer.SerializeToUtf8Bytes(new
			{
				Before = before,
				After = after,
				State = state
			}));
		}
		catch (Exception)
		{
		}
	}

	private static async Task WriteAsync()
	{
		await foreach (Record item in Queue.Reader.ReadAllAsync())
		{
			try
			{
				string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HsAuto", "Ai2", "Diagnostics");
				Directory.CreateDirectory(directory);
				string path = Path.Combine(directory, $"arena-{Environment.ProcessId}-{item.ProcessId}-{item.At:yyyyMMddHHmmssfffffff}.json");
				using JsonDocument payload = JsonDocument.Parse(item.Json);
				await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
				{
					At = item.At,
					ProcessId = item.ProcessId,
					OptionId = item.OptionId,
					Turn = item.Turn,
					Error = item.Error,
					Request = payload.RootElement
				}));
				foreach (FileInfo item2 in (from file in new DirectoryInfo(directory).EnumerateFiles("arena-*.json")
					orderby file.LastWriteTimeUtc descending
					select file).Skip(12))
				{
					item2.Delete();
				}
			}
			catch (Exception)
			{
			}
		}
	}
}
