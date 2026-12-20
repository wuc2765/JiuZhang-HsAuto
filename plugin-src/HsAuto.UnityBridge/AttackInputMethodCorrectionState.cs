using System;
using System.Diagnostics;
using System.Threading;

namespace HsAuto.UnityBridge;

internal sealed class AttackInputMethodCorrectionState
{
	private readonly struct PendingCandidate
	{
		public long Token { get; }

		public int SourceEntityId { get; }

		public int TargetEntityId { get; }

		public long ObservedAtTicks { get; }

		public PendingCandidate(long token, int sourceEntityId, int targetEntityId, long observedAtTicks)
		{
			Token = token;
			SourceEntityId = sourceEntityId;
			TargetEntityId = targetEntityId;
			ObservedAtTicks = observedAtTicks;
		}
	}

	private const int MaximumPendingCandidates = 16;

	private static readonly long DefaultCandidateLifetimeTicks = Math.Max(1L, (long)((double)Stopwatch.Frequency * 5.0));

	private readonly object _sync = new object();

	private readonly PendingCandidate[] _pending = new PendingCandidate[16];

	private readonly long _candidateLifetimeTicks;

	private int _pendingCount;

	private int _visiblePendingCount;

	private long _nextToken;

	private long _currentGameHandle;

	private long _confirmedAttacks;

	private long _registeredCandidates;

	private long _matchedCandidates;

	private long _cancelledCandidates;

	private long _expiredCandidates;

	private long _overflowedCandidates;

	private long _abandonedConfirmedAttacks;

	private long _consumedMatches;

	private long _lastConsumedAttackCount;

	public bool HasPendingCandidates => Volatile.Read(ref _visiblePendingCount) > 0;

	public AttackInputMethodCorrectionState(long candidateLifetimeTicks = 0L)
	{
		_candidateLifetimeTicks = ((candidateLifetimeTicks > 0) ? candidateLifetimeTicks : DefaultCandidateLifetimeTicks);
	}

	public long RegisterCandidate(int sourceEntityId, int targetEntityId, long observedAtTicks)
	{
		if (sourceEntityId <= 0 || targetEntityId <= 0)
		{
			return 0L;
		}
		lock (_sync)
		{
			RemoveExpiredCandidates(observedAtTicks);
			if (_pendingCount == 16)
			{
				RemoveCandidateAt(0);
				_overflowedCandidates++;
			}
			long num = ++_nextToken;
			if (num <= 0)
			{
				_nextToken = 1L;
				num = 1L;
			}
			_pending[_pendingCount++] = new PendingCandidate(num, sourceEntityId, targetEntityId, observedAtTicks);
			_registeredCandidates++;
			PublishPendingCount();
			return num;
		}
	}

	public void CancelCandidate(long token)
	{
		if (token <= 0)
		{
			return;
		}
		lock (_sync)
		{
			for (int i = 0; i < _pendingCount; i++)
			{
				if (_pending[i].Token == token)
				{
					RemoveCandidateAt(i);
					_cancelledCandidates++;
					PublishPendingCount();
					break;
				}
			}
		}
	}

	public bool ConfirmAttack(int sourceEntityId, int targetEntityId, long observedAtTicks)
	{
		if (sourceEntityId <= 0 || targetEntityId <= 0 || Volatile.Read(ref _visiblePendingCount) <= 0)
		{
			return false;
		}
		lock (_sync)
		{
			RemoveExpiredCandidates(observedAtTicks);
			for (int i = 0; i < _pendingCount; i++)
			{
				PendingCandidate pendingCandidate = _pending[i];
				if (pendingCandidate.SourceEntityId == sourceEntityId && pendingCandidate.TargetEntityId == targetEntityId)
				{
					RemoveCandidateAt(i);
					_confirmedAttacks++;
					_matchedCandidates++;
					PublishPendingCount();
					return true;
				}
			}
			PublishPendingCount();
			return false;
		}
	}

	public void ObserveGameHandle(long gameHandle)
	{
		if (gameHandle <= 0)
		{
			return;
		}
		lock (_sync)
		{
			if (_currentGameHandle == 0L)
			{
				_currentGameHandle = gameHandle;
			}
			else if (_currentGameHandle != gameHandle)
			{
				_abandonedConfirmedAttacks += _confirmedAttacks;
				ClearCurrentMatchState();
				_currentGameHandle = gameHandle;
			}
		}
	}

	public bool TryConsumeConfirmedAttacks(out long confirmedAttacks)
	{
		lock (_sync)
		{
			confirmedAttacks = _confirmedAttacks;
			ClearCurrentMatchState();
			if (confirmedAttacks <= 0)
			{
				return false;
			}
			_consumedMatches++;
			_lastConsumedAttackCount = confirmedAttacks;
			return true;
		}
	}

	public AttackInputMethodCorrectionSnapshot Snapshot()
	{
		lock (_sync)
		{
			return new AttackInputMethodCorrectionSnapshot
			{
				GameHandle = _currentGameHandle,
				PendingCandidates = _pendingCount,
				ConfirmedAttacks = _confirmedAttacks,
				RegisteredCandidates = _registeredCandidates,
				MatchedCandidates = _matchedCandidates,
				CancelledCandidates = _cancelledCandidates,
				ExpiredCandidates = _expiredCandidates,
				OverflowedCandidates = _overflowedCandidates,
				AbandonedConfirmedAttacks = _abandonedConfirmedAttacks,
				ConsumedMatches = _consumedMatches,
				LastConsumedAttackCount = _lastConsumedAttackCount
			};
		}
	}

	public static AttackInputTelemetryValues MergeConfirmedDragAttacks(AttackInputTelemetryValues original, long confirmedScriptAttacks)
	{
		if (confirmedScriptAttacks <= 0)
		{
			return original;
		}
		long num = Math.Max(0L, original.TotalClickAttacks);
		long num2 = SaturatingAdd(Math.Max(0L, original.TotalDragAttacks), confirmedScriptAttacks);
		long num3 = SaturatingAdd(num, num2);
		int percentClickAttacks = CalculatePercent(num, num3);
		int percentDragAttacks = CalculatePercent(num2, num3);
		return new AttackInputTelemetryValues(num3, num, percentClickAttacks, num2, percentDragAttacks);
	}

	private static long SaturatingAdd(long left, long right)
	{
		if (right > 0 && left > long.MaxValue - right)
		{
			return long.MaxValue;
		}
		return left + right;
	}

	private static int CalculatePercent(long count, long total)
	{
		if (count <= 0 || total <= 0)
		{
			return 0;
		}
		return Math.Max(0, Math.Min(100, (int)((double)count * 100.0 / (double)total)));
	}

	private void RemoveExpiredCandidates(long observedAtTicks)
	{
		for (int num = _pendingCount - 1; num >= 0; num--)
		{
			long num2 = observedAtTicks - _pending[num].ObservedAtTicks;
			if (num2 < 0 || num2 > _candidateLifetimeTicks)
			{
				RemoveCandidateAt(num);
				_expiredCandidates++;
			}
		}
		PublishPendingCount();
	}

	private void RemoveCandidateAt(int index)
	{
		for (int i = index + 1; i < _pendingCount; i++)
		{
			_pending[i - 1] = _pending[i];
		}
		if (_pendingCount > 0)
		{
			_pending[--_pendingCount] = default;
		}
	}

	private void ClearCurrentMatchState()
	{
		Array.Clear(_pending, 0, _pending.Length);
		_pendingCount = 0;
		_confirmedAttacks = 0L;
		PublishPendingCount();
	}

	private void PublishPendingCount()
	{
		Volatile.Write(ref _visiblePendingCount, _pendingCount);
	}
}
