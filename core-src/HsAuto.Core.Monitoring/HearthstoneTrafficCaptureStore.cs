using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using HsAuto.Core.Maintenance;
using Microsoft.Data.Sqlite;

namespace HsAuto.Core.Monitoring;

public sealed class HearthstoneTrafficCaptureStore : IAsyncDisposable
{
	internal sealed class TrafficCaptureEnvelope
	{
		public string? RecordedAtLocal { get; set; }

		public string? RecordedAtUtc { get; set; }

		public int TimezoneOffsetMinutes { get; set; }

		public string? AccountId { get; set; }

		public int ProcessId { get; set; }

		public string? ClientSessionId { get; set; }

		public bool AutomationActive { get; set; }

		public string? CaptureMode { get; set; }

		public string? AutomationSessionId { get; set; }

		public string? Direction { get; set; }

		public string? Transport { get; set; }

		public string? CaptureLayer { get; set; }

		public string? CorrelationId { get; set; }

		public string? Method { get; set; }

		public string? Url { get; set; }

		public string? RemoteEndpoint { get; set; }

		public int? PacketType { get; set; }

		public long? StatusCode { get; set; }

		public double? DurationMs { get; set; }

		public string? HeadersJson { get; set; }

		public string? BodyBase64 { get; set; }

		public int OriginalBodyLength { get; set; }

		public bool IsTruncated { get; set; }

		public string? Error { get; set; }

		public string? MetadataJson { get; set; }
	}

	public const int SchemaVersion = 2;

	public const int QueueCapacity = 8192;

	public const string DefaultFileName = "hearthstone-traffic.sqlite";

	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
	{
		PropertyNameCaseInsensitive = true
	};

	private readonly string _pipeName;

	private readonly Channel<TrafficCaptureEnvelope> _events = Channel.CreateBounded<TrafficCaptureEnvelope>(new BoundedChannelOptions(8192)
	{
		SingleReader = true,
		SingleWriter = false,
		FullMode = BoundedChannelFullMode.Wait
	});

	private readonly CancellationTokenSource _cancellation = new CancellationTokenSource();

	private readonly ConcurrentDictionary<int, Task> _connections = new ConcurrentDictionary<int, Task>();

	private readonly object _configurationLock = new object();

	private readonly Task _acceptTask;

	private readonly Task _writerTask;

	private string _databasePath = DefaultDatabasePath;

	private bool _enabled;

	private long _receivedCount;

	private long _persistedCount;

	private long _droppedCount;

	private int _connectionSequence;

	private int _disposed;

	public static string DefaultDatabasePath => Path.Combine(ApplicationStoragePaths.LegacyLocalDataDirectory, "captures", "hearthstone-traffic.sqlite");

	public string PipeName => _pipeName;

	public bool Enabled
	{
		get
		{
			lock (_configurationLock)
			{
				return _enabled;
			}
		}
	}

	public string DatabasePath
	{
		get
		{
			lock (_configurationLock)
			{
				return _databasePath;
			}
		}
	}

	public TrafficCaptureStoreSnapshot Snapshot => new TrafficCaptureStoreSnapshot(Enabled, DatabasePath, Interlocked.Read(in _receivedCount), Interlocked.Read(in _persistedCount), Interlocked.Read(in _droppedCount));

	public HearthstoneTrafficCaptureStore(string pipeName)
	{
		if (string.IsNullOrWhiteSpace(pipeName))
		{
			throw new ArgumentException("A capture pipe name is required.", "pipeName");
		}
		_pipeName = pipeName.Trim();
		_acceptTask = Task.Run((Func<Task?>)AcceptLoopAsync);
		_writerTask = Task.Run((Func<Task?>)WriterLoopAsync);
	}

	public void Configure(bool enabled, string? databasePath)
	{
		ThrowIfDisposed();
		string databasePath2 = NormalizeDatabasePath(databasePath);
		if (enabled)
		{
			InitializeDatabase(databasePath2);
		}
		lock (_configurationLock)
		{
			_databasePath = databasePath2;
			_enabled = enabled;
		}
	}

	public static string NormalizeDatabasePath(string? databasePath)
	{
		string text = Path.GetFullPath(string.IsNullOrWhiteSpace(databasePath) ? DefaultDatabasePath : Environment.ExpandEnvironmentVariables(databasePath.Trim()));
		if (Directory.Exists(text))
		{
			text = Path.Combine(text, "hearthstone-traffic.sqlite");
		}
		return text;
	}

	internal async Task<bool> IngestJsonForTestAsync(string json, CancellationToken cancellationToken = default(CancellationToken))
	{
		TrafficCaptureEnvelope trafficCaptureEnvelope = DeserializeEnvelope(json);
		if (trafficCaptureEnvelope == null || !Enabled)
		{
			return false;
		}
		Interlocked.Increment(ref _receivedCount);
		await _events.Writer.WriteAsync(trafficCaptureEnvelope, cancellationToken);
		return true;
	}

	internal async Task FlushForTestAsync(CancellationToken cancellationToken = default(CancellationToken))
	{
		long target = Interlocked.Read(in _receivedCount) - Interlocked.Read(in _droppedCount);
		while (Interlocked.Read(in _persistedCount) < target)
		{
			cancellationToken.ThrowIfCancellationRequested();
			await Task.Delay(20, cancellationToken);
		}
	}

	private async Task AcceptLoopAsync()
	{
		while (!_cancellation.IsCancellationRequested)
		{
			NamedPipeServerStream server = null;
			try
			{
				server = new NamedPipeServerStream(_pipeName, PipeDirection.In, -1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
				await server.WaitForConnectionAsync(_cancellation.Token).ConfigureAwait(continueOnCapturedContext: false);
				int connectionId = Interlocked.Increment(ref _connectionSequence);
				Task task = ProcessConnectionAsync(connectionId, server);
				_connections[connectionId] = task;
				task.ContinueWith((Task completedTask) =>
				{
					_connections.TryRemove(connectionId, out Task _);
				}, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
				server = null;
			}
			catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
			{
				break;
			}
			catch (IOException) when (!_cancellation.IsCancellationRequested)
			{
				await Task.Delay(100, _cancellation.Token).ConfigureAwait(continueOnCapturedContext: false);
			}
			finally
			{
				server?.Dispose();
			}
		}
	}

	private async Task ProcessConnectionAsync(int connectionId, NamedPipeServerStream pipe)
	{
		using (pipe)
		{
			using StreamReader reader = new StreamReader(pipe, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), false, 65536, false);
			while (!_cancellation.IsCancellationRequested && pipe.IsConnected)
			{
				string text;
				try
				{
					text = await reader.ReadLineAsync(_cancellation.Token).ConfigureAwait(continueOnCapturedContext: false);
				}
				catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
				{
					break;
				}
				if (text == null)
				{
					break;
				}
				TrafficCaptureEnvelope trafficCaptureEnvelope = DeserializeEnvelope(text);
				if (trafficCaptureEnvelope != null && Enabled)
				{
					Interlocked.Increment(ref _receivedCount);
					if (!_events.Writer.TryWrite(trafficCaptureEnvelope))
					{
						Interlocked.Increment(ref _droppedCount);
					}
				}
			}
		}
	}

	private static TrafficCaptureEnvelope? DeserializeEnvelope(string json)
	{
		try
		{
			return JsonSerializer.Deserialize<TrafficCaptureEnvelope>(json, JsonOptions);
		}
		catch (JsonException)
		{
			return null;
		}
	}

	private async Task WriterLoopAsync()
	{
		List<TrafficCaptureEnvelope> batch = new List<TrafficCaptureEnvelope>(100);
		try
		{
			while (await _events.Reader.WaitToReadAsync(_cancellation.Token).ConfigureAwait(continueOnCapturedContext: false))
			{
				batch.Clear();
				TrafficCaptureEnvelope item;
				while (batch.Count < 100 && _events.Reader.TryRead(out item))
				{
					batch.Add(item);
				}
				if (batch.Count == 0)
				{
					continue;
				}
				(bool, string) configuration = GetConfiguration();
				if (!configuration.Item1)
				{
					Interlocked.Add(ref _droppedCount, batch.Count);
					continue;
				}
				try
				{
					PersistBatch(configuration.Item2, batch);
					Interlocked.Add(ref _persistedCount, batch.Count);
				}
				catch
				{
					Interlocked.Add(ref _droppedCount, batch.Count);
				}
			}
		}
		catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
		{
			TrafficCaptureEnvelope item2;
			while (_events.Reader.TryRead(out item2))
			{
				batch.Add(item2);
				if (batch.Count >= 100)
				{
					TryPersistShutdownBatch(batch);
					batch.Clear();
				}
			}
			if (batch.Count > 0)
			{
				TryPersistShutdownBatch(batch);
			}
		}
	}

	private void TryPersistShutdownBatch(IReadOnlyList<TrafficCaptureEnvelope> batch)
	{
		(bool, string) configuration = GetConfiguration();
		if (!configuration.Item1)
		{
			return;
		}
		try
		{
			PersistBatch(configuration.Item2, batch);
			Interlocked.Add(ref _persistedCount, batch.Count);
		}
		catch
		{
			Interlocked.Add(ref _droppedCount, batch.Count);
		}
	}

	private (bool Enabled, string DatabasePath) GetConfiguration()
	{
		lock (_configurationLock)
		{
			return (Enabled: _enabled, DatabasePath: _databasePath);
		}
	}

	private static void InitializeDatabase(string databasePath)
	{
		string? directoryName = Path.GetDirectoryName(databasePath);
		if (string.IsNullOrWhiteSpace(directoryName))
		{
			throw new InvalidOperationException("The capture database directory could not be resolved.");
		}
		Directory.CreateDirectory(directoryName);
		using SqliteConnection sqliteConnection = OpenConnection(databasePath);
		using SqliteCommand sqliteCommand = sqliteConnection.CreateCommand();
		sqliteCommand.CommandText = "CREATE TABLE IF NOT EXISTS capture_metadata (\r\n    key TEXT PRIMARY KEY,\r\n    value TEXT NOT NULL\r\n);\r\nINSERT INTO capture_metadata(key, value)\r\nVALUES ('schema_version', $schemaVersion)\r\nON CONFLICT(key) DO UPDATE SET value = excluded.value;\r\n\r\nCREATE TABLE IF NOT EXISTS traffic_packets (\r\n    id INTEGER PRIMARY KEY AUTOINCREMENT,\r\n    recorded_at_local TEXT NOT NULL,\r\n    recorded_at_utc TEXT NOT NULL,\r\n    timezone_offset_minutes INTEGER NOT NULL,\r\n    account_id TEXT NOT NULL,\r\n    process_id INTEGER NOT NULL,\r\n    client_session_id TEXT NOT NULL,\r\n    automation_active INTEGER NOT NULL DEFAULT 0,\r\n    capture_mode TEXT NOT NULL DEFAULT 'manual',\r\n    automation_session_id TEXT,\r\n    direction TEXT NOT NULL,\r\n    transport TEXT NOT NULL,\r\n    capture_layer TEXT NOT NULL,\r\n    correlation_id TEXT,\r\n    method TEXT,\r\n    url TEXT,\r\n    remote_endpoint TEXT,\r\n    packet_type INTEGER,\r\n    status_code INTEGER,\r\n    duration_ms REAL,\r\n    headers_json TEXT,\r\n    body BLOB,\r\n    body_text TEXT,\r\n    original_body_length INTEGER NOT NULL,\r\n    captured_body_length INTEGER NOT NULL,\r\n    is_truncated INTEGER NOT NULL,\r\n    error TEXT,\r\n    metadata_json TEXT\r\n);\r\n\r\nCREATE INDEX IF NOT EXISTS idx_traffic_packets_time\r\n    ON traffic_packets(recorded_at_utc);\r\nCREATE INDEX IF NOT EXISTS idx_traffic_packets_account_time\r\n    ON traffic_packets(account_id, recorded_at_utc);\r\nCREATE INDEX IF NOT EXISTS idx_traffic_packets_correlation\r\n    ON traffic_packets(correlation_id);\r\nCREATE INDEX IF NOT EXISTS idx_traffic_packets_direction_transport\r\n    ON traffic_packets(direction, transport);";
		sqliteCommand.Parameters.AddWithValue("$schemaVersion", 2.ToString(CultureInfo.InvariantCulture));
		sqliteCommand.ExecuteNonQuery();
		EnsureColumnExists(sqliteConnection, "traffic_packets", "automation_active", "INTEGER NOT NULL DEFAULT 0");
		EnsureColumnExists(sqliteConnection, "traffic_packets", "capture_mode", "TEXT NOT NULL DEFAULT 'manual'");
		EnsureColumnExists(sqliteConnection, "traffic_packets", "automation_session_id", "TEXT");
		using SqliteCommand sqliteCommand2 = sqliteConnection.CreateCommand();
		sqliteCommand2.CommandText = "CREATE INDEX IF NOT EXISTS idx_traffic_packets_automation_time\r\n    ON traffic_packets(automation_active, recorded_at_utc);";
		sqliteCommand2.ExecuteNonQuery();
	}

	private static void EnsureColumnExists(SqliteConnection connection, string tableName, string columnName, string columnDefinition)
	{
		using SqliteCommand sqliteCommand = connection.CreateCommand();
		sqliteCommand.CommandText = "PRAGMA table_info(" + tableName + ");";
		using SqliteDataReader sqliteDataReader = sqliteCommand.ExecuteReader();
		while (sqliteDataReader.Read())
		{
			if (string.Equals(sqliteDataReader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
			{
				return;
			}
		}
		sqliteDataReader.Close();
		using SqliteCommand sqliteCommand2 = connection.CreateCommand();
		sqliteCommand2.CommandText = $"ALTER TABLE {tableName} ADD COLUMN {columnName} {columnDefinition};";
		sqliteCommand2.ExecuteNonQuery();
	}

	private static SqliteConnection OpenConnection(string databasePath)
	{
		SqliteConnection sqliteConnection = new SqliteConnection(new SqliteConnectionStringBuilder
		{
			DataSource = databasePath,
			Mode = SqliteOpenMode.ReadWriteCreate,
			Cache = SqliteCacheMode.Shared,
			Pooling = true
		}.ToString());
		sqliteConnection.Open();
		using SqliteCommand sqliteCommand = sqliteConnection.CreateCommand();
		sqliteCommand.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
		sqliteCommand.ExecuteNonQuery();
		return sqliteConnection;
	}

	private static void PersistBatch(string databasePath, IReadOnlyList<TrafficCaptureEnvelope> batch)
	{
		using SqliteConnection sqliteConnection = OpenConnection(databasePath);
		using SqliteTransaction sqliteTransaction = sqliteConnection.BeginTransaction();
		using SqliteCommand sqliteCommand = sqliteConnection.CreateCommand();
		sqliteCommand.Transaction = sqliteTransaction;
		sqliteCommand.CommandText = "INSERT INTO traffic_packets (\r\n    recorded_at_local, recorded_at_utc, timezone_offset_minutes,\r\n    account_id, process_id, client_session_id, automation_active, capture_mode,\r\n    automation_session_id, direction, transport,\r\n    capture_layer, correlation_id, method, url, remote_endpoint,\r\n    packet_type, status_code, duration_ms, headers_json, body, body_text,\r\n    original_body_length, captured_body_length, is_truncated, error, metadata_json\r\n) VALUES (\r\n    $recordedAtLocal, $recordedAtUtc, $timezoneOffsetMinutes,\r\n    $accountId, $processId, $clientSessionId, $automationActive, $captureMode,\r\n    $automationSessionId, $direction, $transport,\r\n    $captureLayer, $correlationId, $method, $url, $remoteEndpoint,\r\n    $packetType, $statusCode, $durationMs, $headersJson, $body, $bodyText,\r\n    $originalBodyLength, $capturedBodyLength, $isTruncated, $error, $metadataJson\r\n);";
		Dictionary<string, SqliteParameter> dictionary = new Dictionary<string, SqliteParameter>(StringComparer.Ordinal);
		string[] array = new string[27]
		{
			"$recordedAtLocal", "$recordedAtUtc", "$timezoneOffsetMinutes", "$accountId", "$processId", "$clientSessionId", "$automationActive", "$captureMode", "$automationSessionId", "$direction",
			"$transport", "$captureLayer", "$correlationId", "$method", "$url", "$remoteEndpoint", "$packetType", "$statusCode", "$durationMs", "$headersJson",
			"$body", "$bodyText", "$originalBodyLength", "$capturedBodyLength", "$isTruncated", "$error", "$metadataJson"
		};
		foreach (string text in array)
		{
			SqliteParameter sqliteParameter = sqliteCommand.CreateParameter();
			sqliteParameter.ParameterName = text;
			sqliteCommand.Parameters.Add(sqliteParameter);
			dictionary[text] = sqliteParameter;
		}
		foreach (TrafficCaptureEnvelope item in batch)
		{
			byte[] array2 = DecodeBody(item.BodyBase64);
			dictionary["$recordedAtLocal"].Value = item.RecordedAtLocal ?? "";
			dictionary["$recordedAtUtc"].Value = item.RecordedAtUtc ?? "";
			dictionary["$timezoneOffsetMinutes"].Value = item.TimezoneOffsetMinutes;
			dictionary["$accountId"].Value = item.AccountId ?? "";
			dictionary["$processId"].Value = item.ProcessId;
			dictionary["$clientSessionId"].Value = item.ClientSessionId ?? "";
			dictionary["$automationActive"].Value = (item.AutomationActive ? 1 : 0);
			dictionary["$captureMode"].Value = (item.AutomationActive ? "automation" : "manual");
			dictionary["$automationSessionId"].Value = (item.AutomationActive ? DbValue(item.AutomationSessionId) : DBNull.Value);
			dictionary["$direction"].Value = item.Direction ?? "unknown";
			dictionary["$transport"].Value = item.Transport ?? "unknown";
			dictionary["$captureLayer"].Value = item.CaptureLayer ?? "unknown";
			dictionary["$correlationId"].Value = DbValue(item.CorrelationId);
			dictionary["$method"].Value = DbValue(item.Method);
			dictionary["$url"].Value = DbValue(item.Url);
			dictionary["$remoteEndpoint"].Value = DbValue(item.RemoteEndpoint);
			dictionary["$packetType"].Value = (item.PacketType.HasValue ? ((object)item.PacketType.Value) : DBNull.Value);
			dictionary["$statusCode"].Value = (item.StatusCode.HasValue ? ((object)item.StatusCode.Value) : DBNull.Value);
			dictionary["$durationMs"].Value = (item.DurationMs.HasValue ? ((object)item.DurationMs.Value) : DBNull.Value);
			dictionary["$headersJson"].Value = DbValue(item.HeadersJson);
			dictionary["$body"].Value = ((array2.Length == 0) ? ((object)DBNull.Value) : ((object)array2));
			dictionary["$bodyText"].Value = DbValue(TryDecodeReadableText(array2, item.HeadersJson));
			dictionary["$originalBodyLength"].Value = item.OriginalBodyLength;
			dictionary["$capturedBodyLength"].Value = array2.Length;
			dictionary["$isTruncated"].Value = (item.IsTruncated ? 1 : 0);
			dictionary["$error"].Value = DbValue(item.Error);
			dictionary["$metadataJson"].Value = DbValue(item.MetadataJson);
			sqliteCommand.ExecuteNonQuery();
		}
		sqliteTransaction.Commit();
	}

	private static object DbValue(string? value)
	{
		if (!string.IsNullOrWhiteSpace(value))
		{
			return value;
		}
		return DBNull.Value;
	}

	private static byte[] DecodeBody(string? bodyBase64)
	{
		if (string.IsNullOrWhiteSpace(bodyBase64))
		{
			return Array.Empty<byte>();
		}
		try
		{
			return Convert.FromBase64String(bodyBase64);
		}
		catch (FormatException)
		{
			return Array.Empty<byte>();
		}
	}

	private static string? TryDecodeReadableText(byte[] body, string? headersJson)
	{
		if (body.Length == 0)
		{
			return null;
		}
		bool num = (headersJson != null && headersJson.Contains("json", StringComparison.OrdinalIgnoreCase)) || (headersJson != null && headersJson.Contains("text/", StringComparison.OrdinalIgnoreCase)) || (headersJson != null && headersJson.Contains("xml", StringComparison.OrdinalIgnoreCase)) || (headersJson?.Contains("form-urlencoded", StringComparison.OrdinalIgnoreCase) ?? false);
		string text = Encoding.UTF8.GetString(body);
		if (num)
		{
			return text;
		}
		int num2 = Math.Min(text.Length, 4096);
		if (num2 == 0)
		{
			return null;
		}
		int num3 = 0;
		for (int i = 0; i < num2; i++)
		{
			char c = text[i];
			bool flag = !char.IsControl(c);
			if (!flag)
			{
				bool flag2;
				switch (c)
				{
				case '\t':
				case '\n':
				case '\r':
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
				num3++;
			}
		}
		if (!((double)num3 >= (double)num2 * 0.9))
		{
			return null;
		}
		return text;
	}

	private void ThrowIfDisposed()
	{
		ObjectDisposedException.ThrowIf(Volatile.Read(in _disposed) != 0, this);
	}

	public async ValueTask DisposeAsync()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0)
		{
			return;
		}
		_events.Writer.TryComplete();
		_cancellation.Cancel();
		try
		{
			await _acceptTask.WaitAsync(TimeSpan.FromSeconds(2.0)).ConfigureAwait(continueOnCapturedContext: false);
		}
		catch
		{
		}
		Task[] array = _connections.Values.ToArray();
		if (array.Length != 0)
		{
			try
			{
				await Task.WhenAll(array).WaitAsync(TimeSpan.FromSeconds(2.0)).ConfigureAwait(continueOnCapturedContext: false);
			}
			catch
			{
			}
		}
		try
		{
			await _writerTask.WaitAsync(TimeSpan.FromSeconds(3.0)).ConfigureAwait(continueOnCapturedContext: false);
		}
		catch
		{
		}
		_cancellation.Dispose();
	}
}
