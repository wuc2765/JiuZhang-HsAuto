using System;

namespace HsAuto.UnityBridge;

internal sealed class PackBatchLimits
{
	public int Standard { get; }

	public int Golden { get; }

	public int Catchup { get; }

	public int Minimum { get; }

	public PackBatchLimits(bool enabled, int standard, int golden, bool catchupEnabled, int catchup, int minimum)
	{
		Standard = ((!enabled) ? 1 : Math.Max(1, Math.Min(40, standard)));
		Golden = Math.Max(1, Math.Min(Standard, golden));
		Catchup = ((!catchupEnabled) ? 1 : Math.Max(1, Math.Min(Standard, catchup)));
		Minimum = Math.Max(2, minimum);
	}

	public int Next(int count, bool golden, bool catchup)
	{
		if (count <= 0)
		{
			return 0;
		}
		int val = count;
		int val2;
		if (catchup)
		{
			val2 = Catchup;
		}
		else
		{
			val2 = (golden ? Golden : Standard);
		}
		int num = Math.Min(val, val2);
		if (num < Minimum)
		{
			return 1;
		}
		return num;
	}
}
