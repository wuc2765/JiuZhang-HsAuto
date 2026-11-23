using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

internal sealed class ConstructedMulliganSubmissionLatch
{
	private bool _hasLeftSubmittedMulligan;

	public bool IsSubmitted { get; private set; }

	public void MarkSubmitted()
	{
		IsSubmitted = true;
		_hasLeftSubmittedMulligan = false;
	}

	public bool ObservePhase(ConstructedPhase phase)
	{
		if ((phase == ConstructedPhase.Queue || phase == ConstructedPhase.GameOver) ? true : false)
		{
			return Reset();
		}
		if (IsSubmitted && phase != ConstructedPhase.Mulligan)
		{
			_hasLeftSubmittedMulligan = true;
			return false;
		}
		if (phase != ConstructedPhase.Mulligan || !IsSubmitted || !_hasLeftSubmittedMulligan)
		{
			return false;
		}
		return Reset();
	}

	private bool Reset()
	{
		bool result = IsSubmitted || _hasLeftSubmittedMulligan;
		IsSubmitted = false;
		_hasLeftSubmittedMulligan = false;
		return result;
	}
}
