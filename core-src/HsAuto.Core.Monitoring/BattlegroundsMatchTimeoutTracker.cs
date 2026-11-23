using System;
using HsAuto.Core.Bot;
using HsAuto.Core.Models;

namespace HsAuto.Core.Monitoring;

internal sealed class BattlegroundsMatchTimeoutTracker
{
	private long _startSequence;

	private DateTimeOffset? _heroSelectionSince;

	public bool TopFourConcedeIssued { get; private set; }

	public void MarkTopFourConcedeIssued()
	{
		TopFourConcedeIssued = true;
	}

	public bool HasExceededThirtyMinutes(DateTimeOffset now)
	{
		if (_heroSelectionSince.HasValue)
		{
			return now - _heroSelectionSince.Value > TimeSpan.FromMinutes(30.0);
		}
		return false;
	}

	public void ObserveNavigation(long startSequence)
	{
		if (_startSequence != startSequence)
		{
			_startSequence = startSequence;
			_heroSelectionSince = null;
			TopFourConcedeIssued = false;
		}
	}

	public void ObserveState(BattlegroundsGameState state, DateTimeOffset now)
	{
		if (state.Phase == BattlegroundsPhase.GameOver)
		{
			_heroSelectionSince = null;
			TopFourConcedeIssued = false;
		}
		else if (BattlegroundsOpeningHeroSelectionGate.IsOpeningHeroChoice(state))
		{
			DateTimeOffset valueOrDefault = _heroSelectionSince.GetValueOrDefault();
			if (!_heroSelectionSince.HasValue)
			{
				valueOrDefault = now;
				_heroSelectionSince = valueOrDefault;
			}
		}
	}

	public bool TryGetRecovery(DateTimeOffset now, int maxMatchMinutes, out string status)
	{
		status = "";
		if (maxMatchMinutes <= 0 || !_heroSelectionSince.HasValue)
		{
			return false;
		}
		TimeSpan timeSpan = now - _heroSelectionSince.Value;
		if (timeSpan < TimeSpan.FromMinutes(maxMatchMinutes))
		{
			return false;
		}
		status = $"对局超时请求恢复：酒馆战棋从选择英雄已运行 {timeSpan.TotalMinutes:0.0} 分钟，达到设置的 {maxMatchMinutes} 分钟";
		return true;
	}
}
