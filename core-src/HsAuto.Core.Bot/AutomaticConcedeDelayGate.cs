using System;

namespace HsAuto.Core.Bot;

public sealed class AutomaticConcedeDelayGate
{
	public const int MinimumDelayMs = 1000;

	public const int MaximumDelayMs = 3000;

	private readonly Func<int> _delayFactory;

	private string _matchKey = "";

	private DateTimeOffset? _readyAt;

	public AutomaticConcedeDelayGate(Func<int>? delayFactory = null)
	{
		_delayFactory = delayFactory ?? ((Func<int>)(() => Random.Shared.Next(1000, 3001)));
	}

	public bool IsReady(string? matchKey, bool bothHeroesVisible, DateTimeOffset now, out int delayMs, out bool scheduledNow)
	{
		delayMs = 0;
		scheduledNow = false;
		if (!bothHeroesVisible)
		{
			return false;
		}
		string text = (string.IsNullOrWhiteSpace(matchKey) ? "active" : matchKey.Trim());
		DateTimeOffset? readyAt = _readyAt;
		if (!readyAt.HasValue || !string.Equals(_matchKey, text, StringComparison.Ordinal))
		{
			_matchKey = text;
			delayMs = Math.Clamp(_delayFactory(), 1000, 3000);
			_readyAt = now.AddMilliseconds(delayMs);
			scheduledNow = true;
			return false;
		}
		delayMs = Math.Clamp((int)Math.Round((_readyAt.Value - now).TotalMilliseconds), 0, 3000);
		return now >= _readyAt.Value;
	}

	public void Reset()
	{
		_matchKey = "";
		_readyAt = null;
	}
}
