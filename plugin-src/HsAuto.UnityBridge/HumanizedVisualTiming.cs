using System;

namespace HsAuto.UnityBridge;

internal sealed class HumanizedVisualTiming
{
	private readonly Random _random;

	internal HumanizedVisualTiming(int seed)
	{
		_random = new Random(seed);
	}

	internal double Between(double min, double max)
	{
		return min + _random.NextDouble() * (max - min);
	}

	internal int Pick(int count)
	{
		return _random.Next(count);
	}

	internal int ObservationCount()
	{
		return _random.Next(2, 4);
	}

	internal int ChoiceCount(int available)
	{
		return Math.Min(available, (!(_random.NextDouble() < 0.46)) ? 1 : 2);
	}

	internal bool ObserveChoice()
	{
		return _random.NextDouble() < 0.8;
	}

	internal double NextObservationDelay()
	{
		double num = _random.NextDouble();
		if (!(num < 0.28))
		{
			if (!(num < 0.78))
			{
				return Between(14.0, 22.0);
			}
			return Between(7.0, 13.0);
		}
		return Between(3.0, 5.5);
	}

	internal double FirstObservationDelay()
	{
		return Between(2.5, 8.0) + ((_random.NextDouble() < 0.18) ? Between(5.0, 9.0) : 0.0);
	}

	internal double HoverDuration()
	{
		double num = _random.NextDouble();
		if (!(num < 0.2))
		{
			if (!(num < 0.75))
			{
				return Between(2.8, 3.3);
			}
			return Between(1.6, 2.7);
		}
		return Between(0.9, 1.4);
	}

	internal double TravelDuration()
	{
		return Between(0.23, 0.43);
	}

	internal double DragDuration()
	{
		return Between(0.48, 0.86);
	}

	internal double AttackMoveDuration(bool consecutive)
	{
		if (!consecutive)
		{
			return Between(0.18, 0.27);
		}
		return Between(0.04, 0.07);
	}

	internal double AttackAimDuration(bool consecutive)
	{
		if (!consecutive)
		{
			return Between(0.28, 0.44);
		}
		return Between(0.08, 0.12);
	}

	internal static float RemainingSeconds(float seconds)
	{
		if (!float.IsInfinity(seconds) && !float.IsNaN(seconds))
		{
			return Math.Max(-1f, seconds);
		}
		return -1f;
	}

	internal static bool IsUrgent(bool rope, bool timedOut, double seconds)
	{
		if (!(rope | timedOut))
		{
			if (seconds > 0.0)
			{
				return seconds <= 12.0;
			}
			return false;
		}
		return true;
	}

	internal static double Ease(double t)
	{
		t = Math.Max(0.0, Math.Min(1.0, t));
		return t * t * t * (t * (t * 6.0 - 15.0) + 10.0);
	}

	internal static bool SameActionContext(object expectedGame, object currentGame, int expectedTurn, int currentTurn, object expectedOptions, object currentOptions, object expectedChoices, object currentChoices, bool mainPhase, bool localTurn, bool gameOver)
	{
		if ((expectedGame == currentGame && expectedTurn == currentTurn && expectedOptions == currentOptions && expectedChoices == currentChoices) & mainPhase & localTurn)
		{
			return !gameOver;
		}
		return false;
	}
}
