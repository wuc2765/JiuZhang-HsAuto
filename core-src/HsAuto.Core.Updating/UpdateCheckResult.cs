using System;

namespace HsAuto.Core.Updating;

public sealed record UpdateCheckResult(bool UpdateAvailable, string CurrentVersion, UpdateManifest? Manifest, string? ManifestUrl, string Message)
{
	public TimeSpan? RetryAfter { get; set; }

	public static UpdateCheckResult Disabled(string message, string currentVersion)
	{
		return new UpdateCheckResult(UpdateAvailable: false, currentVersion, null, null, message);
	}
}
