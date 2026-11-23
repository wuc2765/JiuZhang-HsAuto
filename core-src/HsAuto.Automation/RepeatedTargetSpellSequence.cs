namespace HsAuto.Automation;

internal sealed class RepeatedTargetSpellSequence
{
	private object? _game;

	private int _turn;

	private string _cardId = "";

	private string _sourceId = "";

	private string _targetId = "";

	private double _acceptedAt;

	internal bool IsContinuation(object game, int turn, string cardId, string sourceId, string targetId, double now)
	{
		if (_game != null && object.Equals(_game, game) && _turn == turn && !string.IsNullOrEmpty(cardId) && !string.IsNullOrEmpty(sourceId) && !string.IsNullOrEmpty(targetId) && _cardId == cardId && _targetId == targetId && _sourceId != sourceId && now - _acceptedAt >= 0.0)
		{
			return now - _acceptedAt <= 8.0;
		}
		return false;
	}

	internal void Record(object game, int turn, string cardId, string sourceId, string targetId, double now)
	{
		_game = game;
		_turn = turn;
		_cardId = cardId;
		_sourceId = sourceId;
		_targetId = targetId;
		_acceptedAt = now;
	}

	internal void Reset()
	{
		_game = null;
	}
}
