using System;
using HsAuto.Core.Configuration;
using HsAuto.Core.Models;

namespace HsAuto.Core.Bot;

public sealed class ConstructedConcedePolicy
{
	private bool _gameActive;

	private bool _concedeIssuedForCurrentGame;

	private bool _resultProcessedForCurrentGame;

	private int _winsAccumulated;

	private int _concedesRemaining;

	public bool ConcedeNextGame => _concedesRemaining > 0;

	public void ObservePhase(ConstructedPhase phase)
	{
		bool flag;
		switch (phase)
		{
		case ConstructedPhase.Queue:
			_gameActive = false;
			return;
		case ConstructedPhase.Mulligan:
		case ConstructedPhase.LocalTurn:
		case ConstructedPhase.OpponentTurn:
		case ConstructedPhase.Discover:
		case ConstructedPhase.Choice:
			flag = true;
			break;
		default:
			flag = false;
			break;
		}
		if (flag && !_gameActive)
		{
			_gameActive = true;
			_concedeIssuedForCurrentGame = false;
			_resultProcessedForCurrentGame = false;
		}
	}

	public bool RecordResult(ConstructedGameResult result, ConstructedSettings settings)
	{
		if (result == ConstructedGameResult.Unknown || _resultProcessedForCurrentGame)
		{
			return false;
		}
		_resultProcessedForCurrentGame = true;
		_gameActive = false;
		if (!settings.WinThenConcede)
		{
			ResetWinConcedeCycle();
		}
		else if (result == ConstructedGameResult.Win && _concedesRemaining <= 0)
		{
			_winsAccumulated++;
			if (_winsAccumulated >= NormalizeCount(settings.WinsBeforeConcede))
			{
				_concedesRemaining = NormalizeCount(settings.ConcedesAfterWins);
			}
		}
		return true;
	}

	public bool TryGetConcedeReason(ConstructedPhase phase, ConstructedSettings settings, out AutomaticConcedeReason reason)
	{
		reason = AutomaticConcedeReason.None;
		ObservePhase(phase);
		if (!settings.WinThenConcede)
		{
			ResetWinConcedeCycle();
		}
		bool flag = _concedeIssuedForCurrentGame;
		if (!flag)
		{
			bool flag2 = (uint)(phase - 2) <= 1u;
			flag = !flag2;
		}
		if (flag)
		{
			return false;
		}
		if (settings.AutoConcede)
		{
			reason = AutomaticConcedeReason.Always;
			return true;
		}
		if (settings.RankControlConcedeNextMatch)
		{
			reason = AutomaticConcedeReason.RankControl;
			return true;
		}
		if (settings.WinThenConcede && _concedesRemaining > 0)
		{
			reason = AutomaticConcedeReason.AfterWin;
			return true;
		}
		return false;
	}

	public void MarkConcedeSucceeded(AutomaticConcedeReason reason)
	{
		_concedeIssuedForCurrentGame = true;
		if (reason == AutomaticConcedeReason.AfterWin)
		{
			_concedesRemaining = Math.Max(0, _concedesRemaining - 1);
			if (_concedesRemaining == 0)
			{
				_winsAccumulated = 0;
			}
		}
	}

	private void ResetWinConcedeCycle()
	{
		_winsAccumulated = 0;
		_concedesRemaining = 0;
	}

	private static int NormalizeCount(int value)
	{
		return Math.Clamp((value <= 0) ? 1 : value, 1, 999);
	}
}
