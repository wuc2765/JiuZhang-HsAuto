using System;

namespace HsAuto.Core.Statistics;

public sealed class MatchExperienceTracker(Action<CompletedGameSummary> publish, Action<CompletedGameSummary>? update = null)
{
	private readonly object _gate = new object();

	private CompletedGameSummary? _pending;

	private MatchExperienceReceipt? _receipt;

	private long _consumedSequence;

	public void BeginSettlement()
	{
		lock (_gate)
		{
			_pending = null;
		}
	}

	public void Record(CompletedGameSummary summary)
	{
		lock (_gate)
		{
			_pending = summary;
			publish(Enrich(summary));
		}
	}

	public void Observe(MatchExperienceReceipt receipt)
	{
		lock (_gate)
		{
			if (receipt.Sequence <= _consumedSequence || receipt.ExperienceGained < 0)
			{
				return;
			}
			_receipt = receipt;
			CompletedGameSummary pending = _pending;
			if ((object)pending != null && !pending.ExperienceGained.HasValue)
			{
				CompletedGameSummary completedGameSummary = Enrich(pending);
				if (completedGameSummary.ExperienceGained.HasValue)
				{
					(update ?? publish)(completedGameSummary);
				}
			}
		}
	}

	private CompletedGameSummary Enrich(CompletedGameSummary summary)
	{
		if (_receipt == null || _receipt.Sequence <= _consumedSequence || summary.ArenaWins >= 0)
		{
			return summary;
		}
		DateTimeOffset dateTimeOffset = DateTimeOffset.FromUnixTimeMilliseconds(_receipt.CapturedAtUnixMs);
		MatchHistoryMode mode = summary.Mode;
		bool flag = ((mode == MatchHistoryMode.Battlegrounds || mode == MatchHistoryMode.BattlegroundsDuos) ? true : false);
		DateTimeOffset dateTimeOffset2 = (flag ? summary.StartedAt : summary.CompletedAt.AddSeconds(-20.0));
		if (dateTimeOffset < summary.StartedAt || dateTimeOffset < dateTimeOffset2 || dateTimeOffset > summary.CompletedAt.AddMinutes(2.0))
		{
			return summary;
		}
		_consumedSequence = _receipt.Sequence;
		return _pending = summary with
		{
			ExperienceGained = _receipt.ExperienceGained
		};
	}
}
