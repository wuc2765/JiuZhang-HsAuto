using System;
using System.Text.Json;

namespace HsAuto.Core.Automation;

internal sealed class AchievementAcknowledgementWait
{
	private string? _waiting;

	private TimeSpan _since;

	private TimeSpan _last;

	public void Reset()
	{
		_waiting = null;
	}

	public bool CanDefer(JsonElement state, TimeSpan elapsed)
	{
		if (state.ValueKind != JsonValueKind.Object || !state.TryGetProperty("awaitingOnly", out var value) || value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()) || !state.TryGetProperty("pendingCount", out var pending) || pending.ValueKind != JsonValueKind.Number || !pending.TryGetInt32(out var pendingCount) || pendingCount <= 0 || !state.TryGetProperty("inFlightCount", out var inFlight) || inFlight.ValueKind != JsonValueKind.Number || !inFlight.TryGetInt32(out var inFlightCount) || pendingCount != inFlightCount)
		{
			Reset();
			return false;
		}
		if (_waiting != value.GetString() || elapsed - _last > TimeSpan.FromSeconds(5.0))
		{
			_waiting = value.GetString();
			_since = elapsed;
		}
		_last = elapsed;
		return elapsed - _since >= TimeSpan.FromSeconds(30.0);
	}
}
