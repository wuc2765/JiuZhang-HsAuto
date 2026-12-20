using System.Threading;

namespace HsAuto.UnityBridge;

internal sealed class LoginLegalChallengeGate
{
	private int _pending;
	private int _continued;
	public int PendingId => Volatile.Read(ref _pending);

	public void Observe(int id)
	{
		if (id != 0 && id != _continued)
			Volatile.Write(ref _pending, id);
	}

	public bool TryContinue(int id, string expectedAccount, string account, int expectedPid, int pid,
		string state, string scene, bool playing, bool ready)
	{
		if (id == 0 || string.IsNullOrWhiteSpace(account) || account != expectedAccount || pid <= 0 || pid != expectedPid
			|| state != "native" || scene != "LOGIN" || playing || !ready || Interlocked.CompareExchange(ref _pending, 0, id) != id)
			return false;
		_continued = id;
		return true;
	}
}
