using System;

namespace HsAuto.Core.Updating;

public sealed record PackageInfo
{
	public int Schema { get; set; } = 1;

	public string Version { get; set; } = "0.0.0";

	public string Runtime { get; set; } = "win-x64";

	public DateTimeOffset BuiltAtUtc { get; set; } = DateTimeOffset.UtcNow;
}
