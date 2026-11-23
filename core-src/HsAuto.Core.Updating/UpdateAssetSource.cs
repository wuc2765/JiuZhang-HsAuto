using System;

namespace HsAuto.Core.Updating;

public sealed record UpdateAssetSource
{
	public string Name { get; set; } = "";

	public string Type { get; set; } = "zip";

	public string? Url { get; set; }

	public UpdatePart[] Parts { get; set; } = Array.Empty<UpdatePart>();
}
