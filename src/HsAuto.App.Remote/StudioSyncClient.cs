using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.App.Local;
using HsAuto.Remote;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace HsAuto.App.Remote;

internal sealed class StudioSyncClient : IAsyncDisposable
{
	private sealed class InfiniteRetryPolicy : IRetryPolicy
	{
		public TimeSpan? NextRetryDelay(RetryContext retryContext)
		{
			long previousRetryCount = retryContext.PreviousRetryCount;
			if ((ulong)previousRetryCount > 2uL)
			{
				goto IL_004e;
			}
			switch ((int)previousRetryCount)
			{
			case 0:
				break;
			case 1:
				goto IL_002c;
			case 2:
				goto IL_003d;
			default:
				goto IL_004e;
			}
			TimeSpan value = TimeSpan.Zero;
			goto IL_005d;
			IL_004e:
			value = TimeSpan.FromSeconds(15.0);
			goto IL_005d;
			IL_005d:
			return value;
			IL_002c:
			value = TimeSpan.FromSeconds(2.0);
			goto IL_005d;
			IL_003d:
			value = TimeSpan.FromSeconds(5.0);
			goto IL_005d;
		}
	}

	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
	{
		PropertyNameCaseInsensitive = true
	};

	private readonly HttpClient _httpClient;

	private readonly Func<bool, RemoteDeviceSyncRequest> _syncFactory;

	private readonly Action<IReadOnlyList<RemoteAccountMapping>> _mappingHandler;

	private readonly Action<string> _statusChanged;

	private readonly SemaphoreSlim _lifecycleGate = new SemaphoreSlim(1, 1);

	private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();

	private HubConnection? _connection;

	private Task _syncLoop = Task.CompletedTask;

	private CancellationTokenSource? _connectionLoopCancellation;

	private StudioSyncSettings _settings = StudioSyncSettingsStore.Load();

	private LocalRuntimeSession? _session;

	private int _syncRunning;

	private string _lastAccountPayloadHash = "";

	private DateTime _lastDatabaseTouchUtc = DateTime.MinValue;

	private readonly ConcurrentDictionary<string, (string? Connection, string Revision, DateTime SentAt)> _sentMatchStatistics = new ConcurrentDictionary<string, (string, string, DateTime)>();

	private DateTime _lastGoldStudioSyncUtc = DateTime.MinValue;

	private DateTime _nextGoldStudioAttemptUtc = DateTime.MinValue;

	private DateTime _lastGoldStudioDiagnosticUtc = DateTime.MinValue;

	private string _lastGoldStudioFailureCode = "";

	private int _goldStudioFailures;

	private volatile bool _goldStudioAuthorizationRejected;

	private int _goldStudioSyncRequested;

	public Func<GoldStudioDeviceRequest>? GoldStudioRequest { get; set; }

	public Func<GoldStudioDeviceResponse, Task>? GoldStudioResponse { get; set; }

	public Action? EmailLoginRequested { get; set; }

	public Action<string>? DiagnosticLog { get; set; }

	public bool Enabled => _settings.Enabled;

	public bool Connected
	{
		get
		{
			HubConnection? connection = _connection;
			if (connection == null)
			{
				return false;
			}
			return connection.State == HubConnectionState.Connected;
		}
	}

	public bool GoldStudioAuthorizationRejected => _goldStudioAuthorizationRejected;

	public string DeviceId => _settings.DeviceId;

	public string DeviceName => _settings.DeviceName;

	public async Task<EmailLoginLease?> TakeEmailLoginAsync(EmailLoginLeaseRequest request)
	{
		request.ShadowsocksCiphers = ShadowsocksAeadStream.SupportedCiphers;
		HubConnection connection = _connection;
		if (connection == null || connection.State != HubConnectionState.Connected)
		{
			throw new InvalidOperationException("请等待工作室云端连接恢复。");
		}
		using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
		timeout.CancelAfter(TimeSpan.FromSeconds(20.0));
		return await connection.InvokeAsync<EmailLoginLease>("TakeEmailLogin", request, timeout.Token);
	}

	public async Task<string?> FinishEmailLoginAsync(EmailLoginOutcome outcome)
	{
		HubConnection connection = _connection;
		if (connection == null || connection.State != HubConnectionState.Connected)
		{
			return null;
		}
		using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
		timeout.CancelAfter(TimeSpan.FromSeconds(20.0));
		string result = await connection.InvokeAsync<string>("FinishEmailLogin", outcome, timeout.Token);
		RequestGoldStudioSync();
		return result;
	}

	public StudioSyncClient(HttpClient httpClient, Func<bool, RemoteDeviceSyncRequest> syncFactory, Action<IReadOnlyList<RemoteAccountMapping>> mappingHandler, Action<string> statusChanged)
	{
		_httpClient = httpClient;
		_syncFactory = syncFactory;
		_mappingHandler = mappingHandler;
		_statusChanged = statusChanged;
	}

	public void SetDeviceName(string name)
	{
		string text = (name ?? "").Trim();
		int length = text.Length;
		if ((length < 2 || length > 50) ? true : false)
		{
			throw new InvalidOperationException("设备名称需为 2 至 50 个字符。");
		}
		_settings.DeviceName = text;
		_lastAccountPayloadHash = "";
		StudioSyncSettingsStore.Save(_settings);
	}

	public async Task InitializeAsync(LocalRuntimeSession? session)
	{
		_session = session;
		if (!(session == null))
		{
			if (!session.IsOnline || (!_settings.Enabled && !session.GoldStudioEnabled))
			{
				await StopConnectionAsync();
			}
			else
			{
				await EnableAsync(session, showReadyStatus: false);
			}
		}
	}

	public async Task<RemoteDeviceBootstrapResponse> EnableAsync(LocalRuntimeSession session, bool showReadyStatus = true)
	{
		await _lifecycleGate.WaitAsync();
		try
		{
			_session = session;
			RemoteDeviceBootstrapResponse response = await BootstrapAsync(session, enabled: true, _lifetime.Token);
			if (!response.Success)
			{
				_statusChanged(response.Message);
				return response;
			}
			_settings.Enabled = true;
			_settings.DeviceId = response.DeviceId;
			_settings.DeviceToken = response.DeviceToken;
			if (string.IsNullOrWhiteSpace(_settings.DeviceName))
			{
				_settings.DeviceName = Environment.MachineName;
			}
			_settings.LicenseKeyHash = StudioSyncSettingsStore.HashLicenseKey(session.SyncKey);
			StudioSyncSettingsStore.Save(_settings);
			await ConnectAsync(_lifetime.Token);
			if (showReadyStatus)
			{
				_statusChanged(Connected ? "远程控制已连接" : "远程控制正在重连");
			}
			return response;
		}
		finally
		{
			_lifecycleGate.Release();
		}
	}

	public async Task DisableAsync()
	{
		await _lifecycleGate.WaitAsync();
		try
		{
			LocalRuntimeSession session = _session;
			if (session != null && session.IsOnline)
			{
				try
				{
					await BootstrapAsync(session, enabled: false, CancellationToken.None);
				}
				catch
				{
				}
			}
			await StopConnectionAsync();
			_settings.Enabled = false;
			_settings.DeviceToken = "";
			StudioSyncSettingsStore.Save(_settings);
			_statusChanged("远程控制已关闭");
			_session = null;
		}
		finally
		{
			_lifecycleGate.Release();
		}
	}

	public async Task<RemoteCredentialDownload> DownloadCredentialAsync(string remoteAccountId, CancellationToken cancellationToken)
	{
		if (string.IsNullOrWhiteSpace(_settings.DeviceToken))
		{
			return new RemoteCredentialDownload
			{
				Message = "设备尚未连接。"
			};
		}
		using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, _session.ServerUrl.TrimEnd('/') + "/api/client/remote/credentials/" + Uri.EscapeDataString(remoteAccountId));
		request.Headers.Add("X-HsAuto-Device-Token", _settings.DeviceToken);
		using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken);
		return (await response.Content.ReadFromJsonAsync<RemoteCredentialDownload>(JsonOptions, cancellationToken)) ?? new RemoteCredentialDownload
		{
			Message = "服务器返回为空。"
		};
	}

	public Task ForceSyncAsync(bool includeAccounts = true)
	{
		return SyncOnceAsync(includeAccounts, _lifetime.Token);
	}

	public void RequestGoldStudioSync()
	{
		Interlocked.Exchange(ref _goldStudioSyncRequested, 1);
	}

	private async Task<RemoteDeviceBootstrapResponse> BootstrapAsync(LocalRuntimeSession session, bool enabled, CancellationToken cancellationToken)
	{
		if (!session.IsOnline || string.IsNullOrWhiteSpace(session.SessionToken))
		{
			return new RemoteDeviceBootstrapResponse
			{
				Message = "本地会话尚未登录。",
				Status = "session_invalid"
			};
		}
		RemoteDeviceBootstrapRequest value = new RemoteDeviceBootstrapRequest
		{
			LicenseKey = session.SyncKey,
			SessionToken = session.SessionToken,
			ClientInstanceId = session.ClientInstanceId,
			DeviceId = _settings.DeviceId,
			DeviceName = (string.IsNullOrWhiteSpace(_settings.DeviceName) ? Environment.MachineName : _settings.DeviceName),
			AppVersion = (Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown"),
			Enabled = enabled
		};
		using HttpResponseMessage response = await _httpClient.PostAsJsonAsync(session.ServerUrl.TrimEnd('/') + "/api/client/remote/bootstrap", value, JsonOptions, cancellationToken);
		return (await response.Content.ReadFromJsonAsync<RemoteDeviceBootstrapResponse>(JsonOptions, cancellationToken)) ?? new RemoteDeviceBootstrapResponse
		{
			Message = $"远程服务器响应异常（HTTP {(int)response.StatusCode}）。"
		};
	}

	private async Task ConnectAsync(CancellationToken cancellationToken)
	{
		await StopConnectionAsync();
		if (_session == null || string.IsNullOrWhiteSpace(_settings.DeviceToken))
		{
			return;
		}
		_nextGoldStudioAttemptUtc = DateTime.MinValue;
		Interlocked.Exchange(ref _goldStudioSyncRequested, 1);
		HubConnection connection = ((IHubConnectionBuilder)new HubConnectionBuilder()).WithUrl(_session.ServerUrl.TrimEnd('/') + "/hubs/remote", (Action<HttpConnectionOptions>)((HttpConnectionOptions options) =>
		{
			options.Headers["X-HsAuto-Device-Token"] = _settings.DeviceToken;
		})).WithAutomaticReconnect(new InfiniteRetryPolicy()).Build();
		connection.On("goldStudioChanged", async () =>
		{
			Interlocked.Exchange(ref _goldStudioSyncRequested, 1);
			await ForceSyncAsync();
		});
		connection.Reconnecting += (Exception? _) =>
		{
			DiagnosticLog?.Invoke("[远程连接] state=Reconnecting deviceId=" + DeviceId);
			_statusChanged("远程连接中断，正在重连");
			return Task.CompletedTask;
		};
		connection.Reconnected += async (string? _) =>
		{
			_nextGoldStudioAttemptUtc = DateTime.MinValue;
			Interlocked.Exchange(ref _goldStudioSyncRequested, 1);
			DiagnosticLog?.Invoke("[远程连接] state=Connected deviceId=" + DeviceId);
			_statusChanged("远程控制已连接");
			await SyncOnceAsync(includeAccounts: true, _lifetime.Token);
		};
		connection.Closed += (Exception? _) =>
		{
			if (!_lifetime.IsCancellationRequested)
			{
				_statusChanged("远程连接已断开");
			}
			return Task.CompletedTask;
		};
		_connection = connection;
		CancellationTokenSource loopCancellation = (_connectionLoopCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token));
		try
		{
			await connection.StartAsync(cancellationToken);
			await SyncOnceAsync(includeAccounts: true, cancellationToken);
			_syncLoop = RunSyncLoopAsync(connection, loopCancellation.Token);
		}
		catch when (!cancellationToken.IsCancellationRequested)
		{
			_statusChanged("远程服务器暂时不可达，客户端将在后台持续重连");
			_syncLoop = RetryInitialConnectionAsync(connection, loopCancellation.Token);
		}
	}

	private async Task RetryInitialConnectionAsync(HubConnection connection, CancellationToken cancellationToken)
	{
		while (!cancellationToken.IsCancellationRequested && _connection == connection)
		{
			try
			{
				await Task.Delay(TimeSpan.FromSeconds(15.0), cancellationToken);
				await connection.StartAsync(cancellationToken);
				_statusChanged("远程控制已连接");
				await SyncOnceAsync(includeAccounts: true, cancellationToken);
				await RunSyncLoopAsync(connection, cancellationToken);
				break;
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				break;
			}
			catch (Exception ex2)
			{
				_statusChanged("数据连接暂不可用，稍后自动重试：" + ex2.Message);
			}
		}
	}

	private async Task RunSyncLoopAsync(HubConnection connection, CancellationToken cancellationToken)
	{
		using PeriodicTimer timer = new PeriodicTimer(TimeSpan.FromSeconds(5.0));
		int cycle = 0;
		while (!cancellationToken.IsCancellationRequested)
		{
			try
			{
				if (!(await timer.WaitForNextTickAsync(cancellationToken)))
				{
					break;
				}
				if (connection.State == HubConnectionState.Connected)
				{
					cycle++;
					RemoteDeviceSyncRequest remoteDeviceSyncRequest = _syncFactory(arg: false);
					remoteDeviceSyncRequest.DeviceId = _settings.DeviceId;
					remoteDeviceSyncRequest.DeviceName = _settings.DeviceName;
					await SendRuntimeBatchesAsync(connection, remoteDeviceSyncRequest, cancellationToken);
					if (cycle % 6 == 0 || GoldStudioSyncDue())
					{
						await SyncOnceAsync(includeAccounts: true, cancellationToken);
					}
				}
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				break;
			}
			catch (Exception ex2)
			{
				_statusChanged("远程同步暂时失败，下一周期自动重试：" + ex2.Message);
			}
		}
	}

	private bool GoldStudioSyncDue()
	{
		if (DateTime.UtcNow >= _nextGoldStudioAttemptUtc)
		{
			if (Volatile.Read(in _goldStudioSyncRequested) == 0)
			{
				return DateTime.UtcNow - _lastGoldStudioSyncUtc >= TimeSpan.FromSeconds(25.0);
			}
			return true;
		}
		return false;
	}

	private void RecordGoldStudioFailure(Exception error)
	{
		string message = error.Message;
		bool flag = error is HubException && message.Contains("SyncGoldStudio", StringComparison.OrdinalIgnoreCase) && (message.Contains("Unknown hub method", StringComparison.OrdinalIgnoreCase) || message.Contains("Method does not exist", StringComparison.OrdinalIgnoreCase));
		bool flag2 = error is HubException && (message.Contains("device_token_invalid", StringComparison.Ordinal) || message.Contains("device_authentication_required", StringComparison.Ordinal));
		if (flag2)
		{
			_goldStudioAuthorizationRejected = true;
		}
		string text;
		if (flag)
		{
			text = "method_unavailable";
		}
		else if (flag2)
		{
			text = "authorization_rejected";
		}
		else if (message.Contains("studio_sync_temporarily_unavailable", StringComparison.Ordinal))
		{
			text = "server_busy";
		}
		else if (error is OperationCanceledException)
		{
			text = "timeout";
		}
		else
		{
			text = ((error is HubException) ? "hub_error" : "transport_error");
		}
		_goldStudioFailures = Math.Min(30, _goldStudioFailures + 1);
		int num = (flag ? 60 : Math.Min(20, 5 * _goldStudioFailures));
		_nextGoldStudioAttemptUtc = DateTime.UtcNow.AddSeconds((double)num + Random.Shared.NextDouble() * 2.0);
		Interlocked.Exchange(ref _goldStudioSyncRequested, 1);
		if (text != _lastGoldStudioFailureCode || DateTime.UtcNow - _lastGoldStudioDiagnosticUtc >= TimeSpan.FromSeconds(30.0))
		{
			_lastGoldStudioFailureCode = text;
			_lastGoldStudioDiagnosticUtc = DateTime.UtcNow;
			double value = ((_lastGoldStudioSyncUtc == DateTime.MinValue) ? (-1.0) : (DateTime.UtcNow - _lastGoldStudioSyncUtc).TotalSeconds);
			DiagnosticLog?.Invoke($"[工作室同步] result=failed reason={text} deviceId={DeviceId} attempts={_goldStudioFailures} lastSuccessAgeSeconds={value:0} retrySeconds={num}");
			Action<string> statusChanged = _statusChanged;
			string obj;
			if (flag)
			{
				obj = "服务器暂不支持工作室同步，已暂停新任务";
			}
			else
			{
				obj = (flag2 ? "工作室设备授权不可用，正在等待在线验证" : "工作室同步暂时失败，保留炉石并自动重试");
			}
			statusChanged(obj);
		}
	}

	private async Task SyncOnceAsync(bool includeAccounts, CancellationToken cancellationToken)
	{
		HubConnection connection = _connection;
		if (connection == null || connection.State != HubConnectionState.Connected || Interlocked.Exchange(ref _syncRunning, 1) != 0)
		{
			return;
		}
		try
		{
			if (GoldStudioRequest != null && GoldStudioResponse != null && GoldStudioSyncDue())
			{
				Interlocked.Exchange(ref _goldStudioSyncRequested, 0);
				try
				{
					using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
					deadline.CancelAfter(TimeSpan.FromSeconds(20.0));
					GoldStudioDeviceResponse studio = await connection.InvokeAsync<GoldStudioDeviceResponse>("SyncGoldStudio", GoldStudioRequest(), deadline.Token);
					if (_connection != connection || cancellationToken.IsCancellationRequested)
					{
						return;
					}
					await GoldStudioResponse(studio);
					_lastGoldStudioSyncUtc = DateTime.UtcNow;
					_nextGoldStudioAttemptUtc = DateTime.MinValue;
					_goldStudioAuthorizationRejected = false;
					if (_goldStudioFailures > 0)
					{
						DiagnosticLog?.Invoke($"[工作室同步] result=recovered deviceId={DeviceId} failedAttempts={_goldStudioFailures}");
						_statusChanged("工作室同步已恢复");
					}
					_goldStudioFailures = 0;
					_lastGoldStudioFailureCode = "";
					if (studio.Enabled)
					{
						EmailLoginRequested?.Invoke();
					}
				}
				catch (Exception error) when (!cancellationToken.IsCancellationRequested)
				{
					if (_connection != connection)
					{
						return;
					}
					RecordGoldStudioFailure(error);
				}
			}
			RemoteDeviceSyncRequest request = _syncFactory(includeAccounts);
			request.DeviceId = _settings.DeviceId;
			request.DeviceName = _settings.DeviceName;
			if (includeAccounts)
			{
				string a = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { request.Accounts, request.ClientSettings, request.DeviceName }, JsonOptions))));
				if (string.Equals(a, _lastAccountPayloadHash, StringComparison.Ordinal) && DateTime.UtcNow - _lastDatabaseTouchUtc < TimeSpan.FromMinutes(2.0))
				{
					return;
				}
				if (string.Equals(a, _lastAccountPayloadHash, StringComparison.Ordinal))
				{
					request.Accounts.Clear();
				}
			}
			RemoteRuntimeState[] runtimeStates = request.States.ToArray();
			request.States = runtimeStates.Select((RemoteRuntimeState s) => s.WithoutMatchStatistics()).ToList();
			RemoteDeviceSyncResponse remoteDeviceSyncResponse = await connection.InvokeAsync<RemoteDeviceSyncResponse>("SyncDevice", request, cancellationToken);
			if (request.Accounts.Count > 0 || request.States.Count == 0)
			{
				_lastAccountPayloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { request.Accounts, request.ClientSettings, request.DeviceName }, JsonOptions))));
			}
			_lastDatabaseTouchUtc = DateTime.UtcNow;
			if (remoteDeviceSyncResponse.AccountMappings.Count > 0)
			{
				_mappingHandler(remoteDeviceSyncResponse.AccountMappings);
			}
			Dictionary<string, string> dictionary = remoteDeviceSyncResponse.AccountMappings.ToDictionary((RemoteAccountMapping m) => m.LocalAccountId, (RemoteAccountMapping m) => m.RemoteAccountId, StringComparer.Ordinal);
			RemoteRuntimeState[] array = runtimeStates;
			foreach (RemoteRuntimeState remoteRuntimeState in array)
			{
				if (dictionary.TryGetValue(remoteRuntimeState.LocalAccountId, out var value))
				{
					remoteRuntimeState.RemoteAccountId = value;
				}
			}
			request.Accounts.Clear();
			request.States = runtimeStates.ToList();
			await SendRuntimeBatchesAsync(connection, request, cancellationToken);
		}
		finally
		{
			Interlocked.Exchange(ref _syncRunning, 0);
		}
	}

	private async Task SendRuntimeBatchesAsync(HubConnection connection, RemoteDeviceSyncRequest source, CancellationToken ct)
	{
		(string, string, DateTime) value;
		if (_sentMatchStatistics.Count > source.States.Count)
		{
			HashSet<string> hashSet = source.States.Select((RemoteRuntimeState s) => s.LocalAccountId).ToHashSet(StringComparer.Ordinal);
			foreach (string key in _sentMatchStatistics.Keys)
			{
				if (!hashSet.Contains(key))
				{
					_sentMatchStatistics.TryRemove(key, out value);
				}
			}
		}
		List<RemoteRuntimeState> states = new List<RemoteRuntimeState>();
		int num = 0;
		foreach (RemoteRuntimeState state2 in source.States)
		{
			if (!string.IsNullOrEmpty(state2.RemoteAccountId))
			{
				RemoteRuntimeState state = state2;
				if (!state.ScriptRunning)
				{
					_sentMatchStatistics.TryRemove(state.LocalAccountId, out value);
				}
				string matchStatisticsRevision = state.MatchStatisticsRevision;
				if (matchStatisticsRevision != null && _sentMatchStatistics.TryGetValue(state.LocalAccountId, out (string, string, DateTime) value2) && value2.Item1 == connection.ConnectionId && value2.Item2 == matchStatisticsRevision && DateTime.UtcNow - value2.Item3 < TimeSpan.FromMinutes(1.0))
				{
					state = state.WithoutMatchStatistics();
				}
				int size = JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions).Length + 64;
				if (states.Count > 0 && num + size > 524288)
				{
					await SendAsync();
					states.Clear();
					num = 0;
				}
				states.Add(state);
				num += size;
			}
		}
		if (states.Count > 0)
		{
			await SendAsync();
		}
		async Task SendAsync()
		{
			string connectionId = connection.ConnectionId;
			RemoteDeviceSyncRequest arg = new RemoteDeviceSyncRequest
			{
				DeviceId = source.DeviceId,
				Sequence = source.Sequence,
				States = states.ToList()
			};
			await connection.InvokeAsync("UpdateRuntimeStates", arg, ct);
			foreach (RemoteRuntimeState item in states)
			{
				if (item.MatchStatisticsJson != null)
				{
					string matchStatisticsRevision2 = item.MatchStatisticsRevision;
					if (matchStatisticsRevision2 != null)
					{
						_sentMatchStatistics[item.LocalAccountId] = (connectionId, matchStatisticsRevision2, DateTime.UtcNow);
					}
				}
			}
		}
	}

	private async Task StopConnectionAsync()
	{
		CancellationTokenSource loopCancellation = Interlocked.Exchange(ref _connectionLoopCancellation, null);
		loopCancellation?.Cancel();
		HubConnection connection = Interlocked.Exchange(ref _connection, null);
		if (connection != null)
		{
			try
			{
				await connection.StopAsync();
			}
			catch
			{
			}
			await connection.DisposeAsync();
		}
		try
		{
			await _syncLoop;
		}
		catch
		{
		}
		_syncLoop = Task.CompletedTask;
		loopCancellation?.Dispose();
	}

	public async ValueTask DisposeAsync()
	{
		_lifetime.Cancel();
		await StopConnectionAsync();
		try
		{
			await _syncLoop;
		}
		catch
		{
		}
		_lifetime.Dispose();
		_lifecycleGate.Dispose();
	}
}
