using System;
using HsAuto.Core.Models;

namespace HsAuto.Core.Automation;

internal sealed class Ai3OpeningLogRecovery
{
	private (string Epoch, int Turn, int LogTurn) _key;

	private DateTimeOffset _first;

	private DateTimeOffset _last;

	private int _failures;

	internal OpeningLogAction Observe(string epoch, ConstructedGameState state, int logTurn, DateTimeOffset now)
	{
		bool invalid = string.IsNullOrEmpty(epoch) || state.Result != ConstructedGameResult.Unknown;
		if (!invalid)
		{
			ConstructedPhase phase = state.Phase;
			invalid = phase != ConstructedPhase.Mulligan && phase != ConstructedPhase.LocalTurn;
		}
		bool openingTurn = !invalid;
		if (openingTurn)
		{
			int turn = state.Turn;
			openingTurn = turn == 1 || turn == 2;
		}
		if (!openingTurn || logTurn - state.Turn < 4)
		{
			Reset();
			return OpeningLogAction.Wait;
		}
		(string Epoch, int Turn, int LogTurn) tuple = (epoch, state.Turn, logTurn);
		if (_failures != 0
			&& _key.Epoch == tuple.Epoch && _key.Turn == tuple.Turn && _key.LogTurn == tuple.LogTurn
			&& !(now - _last > TimeSpan.FromSeconds(12.0)))
		{
			_last = now;
			if (++_failures < 3 || !(now - _first >= TimeSpan.FromSeconds(5.0)))
			{
				return OpeningLogAction.Wait;
			}
			return OpeningLogAction.RecoverClient;
		}
		_key = tuple;
		_first = (_last = now);
		_failures = 1;
		return OpeningLogAction.Replay;
	}

	internal void Reset()
	{
		_failures = 0;
	}
}
