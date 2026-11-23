using System;

namespace HsAuto.Core.Updating;

public sealed record UpdateSourceOptions
{
	public int Schema { get; set; } = 1;

	public bool Enabled { get; set; } = true;

	public string[] ManifestUrls { get; set; } = Array.Empty<string>();
}
