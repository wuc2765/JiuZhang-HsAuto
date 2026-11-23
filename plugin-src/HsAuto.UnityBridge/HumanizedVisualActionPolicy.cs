using System;

namespace HsAuto.UnityBridge;

internal sealed class HumanizedVisualActionPolicy
{
	private object? _game;

	private int _turn;

	private double _acceptedAt;

	internal static bool RequiresDirectHandSubmission(string powerKeyword)
	{
		if (!string.Equals(powerKeyword, "FORGE", StringComparison.OrdinalIgnoreCase))
		{
			return string.Equals(powerKeyword, "PREPARE", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	internal bool IsConsecutiveMinionAttack(object game, int turn, double now)
	{
		if (_game != null && _game == game && _turn == turn && now >= _acceptedAt)
		{
			return now - _acceptedAt <= 8.0;
		}
		return false;
	}

	internal void RecordMinionAttack(object game, int turn, double now)
	{
		_game = game;
		_turn = turn;
		_acceptedAt = now;
	}

	internal void Reset()
	{
		_game = null;
	}
}
