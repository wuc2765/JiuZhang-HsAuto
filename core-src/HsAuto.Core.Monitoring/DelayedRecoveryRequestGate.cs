namespace HsAuto.Core.Monitoring;

public sealed class DelayedRecoveryRequestGate
{
	private readonly object _sync = new object();

	private int _generation;

	private bool _pending;

	public bool TrySchedule(out int generation)
	{
		lock (_sync)
		{
			if (_pending)
			{
				generation = _generation;
				return false;
			}
			_pending = true;
			generation = ++_generation;
			return true;
		}
	}

	public bool IsCurrent(int generation)
	{
		lock (_sync)
		{
			return _pending && generation == _generation;
		}
	}

	public void Cancel()
	{
		lock (_sync)
		{
			if (_pending)
			{
				_pending = false;
				_generation++;
			}
		}
	}
}
