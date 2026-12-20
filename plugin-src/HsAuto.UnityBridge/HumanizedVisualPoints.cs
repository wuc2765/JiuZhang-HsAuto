using System;

namespace HsAuto.UnityBridge;

internal sealed class HumanizedVisualPoints
{
	private readonly Random _random;

	internal HumanizedVisualPoints(int seed)
	{
		_random = new Random(seed);
	}

	internal (float x, float y) Sample(VisualContact contact, float width, float height, float handSpacing, float roomX, float roomY)
	{
		if (!(width > 0f) || !(height > 0f) || !(roomX > 0f) || !(roomY > 0f) || float.IsInfinity(width) || float.IsInfinity(height))
		{
			return default;
		}
		var (num, num2) = contact switch
		{
			VisualContact.HandDrag => (0.12f, 0.08f),
			VisualContact.MinionAttack => (0.1f, 0.1f),
			VisualContact.HeroAttack => (0.08f, 0.08f),
			VisualContact.HandHover => (0.12f, 0.12f),
			VisualContact.MinionHover => (0.15f, 0.15f),
			_ => (0f, 0f),
		};
		if (contact == VisualContact.HandDrag || contact == VisualContact.HandHover)
		{
			if (!(handSpacing > 0f))
			{
				return default;
			}
			width = Math.Min(width, handSpacing);
		}
		float num3 = Math.Min(roomX, width * num);
		float num4 = Math.Min(roomY, height * num2);
		double num5 = Math.Min(_random.NextDouble(), _random.NextDouble());
		double num6 = Math.PI * 2.0 * _random.NextDouble();
		return (x: (float)((double)num3 * num5 * Math.Cos(num6)), y: (float)((double)num4 * num5 * Math.Sin(num6)));
	}
}
