using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Automation;

public sealed class StartupConnectionGuard
{
	private readonly Func<string, CancellationToken, Task<BridgeResponse>> _send;

	private readonly TimeProvider _time;

	private DateTimeOffset _nextProbe;

	private DateTimeOffset? _reconnectingSince;

	private StartupConnectionStatus _status;

	public StartupConnectionGuard(UnityBridgeClient client)
		: this((string command, CancellationToken ct) => client.SendAsync(command, new { }, 1500, ct), TimeProvider.System)
	{
	}

	internal StartupConnectionGuard(Func<string, CancellationToken, Task<BridgeResponse>> send, TimeProvider time)
	{
		_send = send;
		_time = time;
	}

	public async Task<StartupConnectionStatus> CheckAsync(CancellationToken ct)
	{
		ct.ThrowIfCancellationRequested();
		DateTimeOffset now = _time.GetUtcNow();
		if (now < _nextProbe)
		{
			return _status;
		}
		_nextProbe = now.AddSeconds(5.0);
		BridgeResponse bridgeResponse;
		try
		{
			bridgeResponse = await _send("reconnectState", ct);
		}
		catch (DuplicateClientLoginException)
		{
			return _status = StartupConnectionStatus.RestartRequired;
		}
		catch (Exception ex2) when ((ex2 is IOException || ex2 is TimeoutException) ? true : false)
		{
			return Unconfirmed(now);
		}
		if (bridgeResponse.Error == "HSAUTO_DUPLICATE_LOGIN")
		{
			return _status = StartupConnectionStatus.RestartRequired;
		}
		if (!bridgeResponse.Ok || bridgeResponse.Data.ValueKind != JsonValueKind.Object)
		{
			return Unconfirmed(now);
		}
		JsonElement data = bridgeResponse.Data;
		bool? flag = Bool(data, "visible");
		bool? loggedIn = Bool(data, "networkLoggedIn");
		string text = ((data.TryGetProperty("state", out var value) && value.ValueKind == JsonValueKind.String) ? (value.GetString() ?? "") : "");
		if (text.Contains("ERROR", StringComparison.OrdinalIgnoreCase) || text.Contains("RESTART_REQUIRED", StringComparison.OrdinalIgnoreCase))
		{
			return _status = StartupConnectionStatus.RestartRequired;
		}
		if (flag == false && loggedIn == true)
		{
			_reconnectingSince = null;
			return _status = StartupConnectionStatus.Connected;
		}
		if (_reconnectingSince.HasValue)
		{
			return Unconfirmed(now);
		}
		if (flag != true)
		{
			return _status = StartupConnectionStatus.Unknown;
		}
		_reconnectingSince = now;
		BridgeResponse bridgeResponse2;
		try
		{
			bridgeResponse2 = await _send("attemptReconnect", ct);
		}
		catch (DuplicateClientLoginException)
		{
			return _status = StartupConnectionStatus.RestartRequired;
		}
		catch (Exception ex4) when ((ex4 is IOException || ex4 is TimeoutException) ? true : false)
		{
			return _status = StartupConnectionStatus.Reconnecting;
		}
		if (bridgeResponse2.Error == "HSAUTO_DUPLICATE_LOGIN")
		{
			return _status = StartupConnectionStatus.RestartRequired;
		}
		if (bridgeResponse2.Ok && bridgeResponse2.Data.ValueKind == JsonValueKind.Object && Bool(bridgeResponse2.Data, "attempted") == false && (loggedIn == false || Bool(bridgeResponse2.Data, "visible") == true))
		{
			return _status = StartupConnectionStatus.RestartRequired;
		}
		return _status = StartupConnectionStatus.Reconnecting;
	}

	private StartupConnectionStatus Unconfirmed(DateTimeOffset now)
	{
		DateTimeOffset? reconnectingSince = _reconnectingSince;
		int num;
		if (reconnectingSince.HasValue)
		{
			DateTimeOffset valueOrDefault = reconnectingSince.GetValueOrDefault();
			num = ((now - valueOrDefault >= TimeSpan.FromSeconds(20.0)) ? 3 : 2);
		}
		else
		{
			num = 0;
		}
		StartupConnectionStatus result = (StartupConnectionStatus)num;
		_status = (StartupConnectionStatus)num;
		return result;
	}

	private static bool? Bool(JsonElement data, string name)
	{
		if (!data.TryGetProperty(name, out var value))
		{
			return null;
		}
		if (value.ValueKind != JsonValueKind.True)
		{
			if (value.ValueKind != JsonValueKind.False)
			{
				return null;
			}
			return false;
		}
		return true;
	}
}
