using System.Threading;

namespace HsAuto.Core.Automation;

public sealed class OneGameStopRequest(bool activeGameplay = false)
{
	private int _state = (activeGameplay ? 1 : 0);

	public bool Completed => Volatile.Read(in _state) == 2;

	public void ObserveGameplay(bool active)
	{
		if (active)
		{
			Interlocked.CompareExchange(ref _state, 1, 0);
		}
	}

	public bool TryComplete()
	{
		return Interlocked.CompareExchange(ref _state, 2, 1) == 1;
	}

	public void Cancel()
	{
		Interlocked.Exchange(ref _state, 3);
	}
}
