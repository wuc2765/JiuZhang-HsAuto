using System;
using System.Diagnostics;
using System.IO;
using BepInEx;
using BepInEx.Logging;

namespace HsAuto.UnityBridge;

internal sealed class HsAutoProcessLogListener : ILogListener, IDisposable
{
	private const LogLevel PersistedLevels = LogLevel.Fatal | LogLevel.Error | LogLevel.Warning;

	private readonly BoundedAsyncLogWriter _writer;
	private readonly ILogSource _source;

	public string Path => _writer.Path;

	private HsAutoProcessLogListener(BoundedAsyncLogWriter writer, ILogSource source)
	{
		_writer = writer;
		_source = source;
	}

	public static HsAutoProcessLogListener TryCreate(ILogSource source)
	{
		try
		{
			int id = Process.GetCurrentProcess().Id;
			string path = $"UnityBridge-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-pid{id}.log";
			return new HsAutoProcessLogListener(new BoundedAsyncLogWriter(System.IO.Path.Combine(Paths.BepInExRootPath, "HsAutoLogs", path), 512, 4194304L), source);
		}
		catch
		{
			return null;
		}
	}

	public void WriteStartup(string message)
	{
		_writer.TryEnqueue($"[{DateTimeOffset.Now:O}] [Startup] {message}");
	}

	public void LogEvent(object sender, LogEventArgs eventArgs)
	{
		if (eventArgs != null && ReferenceEquals(eventArgs.Source, _source) && (eventArgs.Level & PersistedLevels) != 0)
		{
			_writer.TryEnqueue($"[{DateTimeOffset.Now:O}] {eventArgs}");
		}
	}

	public void Dispose()
	{
		_writer.Dispose();
	}
}
