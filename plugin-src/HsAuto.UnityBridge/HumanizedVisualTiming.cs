using System;

namespace HsAuto.UnityBridge;

internal sealed class HumanizedVisualTiming
{
	private readonly Random _random;

	private double _movementTempo = 0.5;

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

	internal void BeginMovementSequence()
	{
		_movementTempo = _movementTempo * 0.85 + _random.NextDouble() * 0.15;
	}

	internal double MovementDuration(double min, double max, double distance)
	{
		if (double.IsNaN(distance) || double.IsInfinity(distance))
		{
			distance = 0.35;
		}
		double num = Math.Sqrt(Math.Max(0.0, Math.Min(1.0, distance)));
		double num2 = 0.55 * num + 0.35 * _movementTempo + 0.1 * _random.NextDouble();
		return min + (max - min) * num2;
	}

	internal double TravelDuration(double distance = 0.35)
	{
		return MovementDuration(0.23, 0.43, distance);
	}

	internal double DragDuration(double distance = 0.35)
	{
		return MovementDuration(0.48, 0.86, distance);
	}

	internal double AttackMoveDuration(bool consecutive, double distance = 0.35)
	{
		if (!consecutive)
		{
			return MovementDuration(0.18, 0.27, distance);
		}
		return MovementDuration(0.04, 0.07, distance);
	}

	internal double AttackAimDuration(bool consecutive, double distance = 0.35)
	{
		if (!consecutive)
		{
			return MovementDuration(0.28, 0.44, distance);
		}
		return MovementDuration(0.08, 0.12, distance);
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

	internal static bool IsLocalUrgency(bool localTurn, bool rope, bool timedOut, double seconds, object game, int turn, object timedOutGame, int timedOutTurn)
	{
		if (localTurn)
		{
			return IsUrgent(rope, timedOut && timedOutGame != null && game == timedOutGame && turn == timedOutTurn, seconds);
		}
		return false;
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
