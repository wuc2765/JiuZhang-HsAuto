using System;

namespace HsAuto.Runtime;

internal sealed class OpponentEmoteReplyBudget
{
	private object? _match;

	public int Limit { get; private set; }

	public int Sent { get; private set; }

	public bool ResetForMatch(object match, int limit)
	{
		if (match == null || match == _match)
		{
			return false;
		}
		_match = match;
		Limit = Math.Max(2, Math.Min(5, limit));
		Sent = 0;
		return true;
	}

	public bool TryConsume(object match)
	{
		if (match == null || match != _match || Sent >= Limit)
		{
			return false;
		}
		Sent++;
		return true;
	}
}
