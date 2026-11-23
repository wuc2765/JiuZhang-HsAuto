using System;

namespace HsAuto.Core.Automation;

internal sealed class HumanizedPacingTelemetry
{
	private string _matchId = "";

	private int _scheduled;

	private int _staleCanceled;

	private int _ropeBypassed;

	private int _executionSucceeded;

	private int _executionUnconfirmed;

	public void RecordScheduled(string matchId)
	{
		EnsureMatch(matchId);
		_scheduled++;
	}

	public void RecordStaleCanceled(string matchId)
	{
		EnsureMatch(matchId);
		_staleCanceled++;
	}

	public void RecordRopeBypassed(string matchId)
	{
		EnsureMatch(matchId);
		_ropeBypassed++;
	}

	public void RecordExecution(string matchId, bool attempted, bool succeeded)
	{
		if (attempted)
		{
			EnsureMatch(matchId);
			if (succeeded)
			{
				_executionSucceeded++;
			}
			else
			{
				_executionUnconfirmed++;
			}
		}
	}

	public HumanizedPacingTelemetrySnapshot Complete(string matchId)
	{
		EnsureMatch(matchId);
		HumanizedPacingTelemetrySnapshot result = new HumanizedPacingTelemetrySnapshot(_matchId, _scheduled, _staleCanceled, _ropeBypassed, _executionSucceeded, _executionUnconfirmed);
		Reset();
		return result;
	}

	private void EnsureMatch(string matchId)
	{
		string text = (string.IsNullOrWhiteSpace(matchId) ? "unknown" : matchId);
		if (string.IsNullOrWhiteSpace(_matchId))
		{
			_matchId = text;
		}
		else if (!string.Equals(_matchId, text, StringComparison.Ordinal))
		{
			Reset();
			_matchId = text;
		}
	}

	private void Reset()
	{
		_matchId = "";
		_scheduled = 0;
		_staleCanceled = 0;
		_ropeBypassed = 0;
		_executionSucceeded = 0;
		_executionUnconfirmed = 0;
	}
}
