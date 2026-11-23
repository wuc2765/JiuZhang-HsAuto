using System;

namespace HsAuto.Updating;

public sealed record AutomaticUpdateRetryState
{
	public bool Required { get; init; }

	public bool StaggerEnabled { get; init; }

	public string TargetDirectory { get; init; } = "";

	public int Attempt { get; init; } = 1;

	public string ManifestJson { get; init; } = "";

	public string LastError { get; init; } = "";

	public DateTimeOffset UpdatedAtUtc { get; init; }

	public DateTimeOffset NextAttemptAtUtc { get; init; }

	public const int MaximumAttempts = 3;

	public static readonly TimeSpan AttemptTimeout = TimeSpan.FromMinutes(20.0);

	public static bool ShouldRetry(bool required, int attempt)
	{
		if (!required)
		{
			return attempt < 3;
		}
		return true;
	}

	public static int NextAttempt(int attempt)
	{
		if (attempt < int.MaxValue)
		{
			return Math.Max(1, attempt + 1);
		}
		return int.MaxValue;
	}
}
