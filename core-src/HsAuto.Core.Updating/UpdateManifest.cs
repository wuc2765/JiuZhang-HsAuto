using System;

namespace HsAuto.Core.Updating;

public sealed record UpdateManifest
{
	public int Schema { get; set; } = 1;

	public string Version { get; set; } = "";

	public string Runtime { get; set; } = "win-x64";

	public bool Mandatory { get; set; }

	public string ReleaseNotes { get; set; } = "";

	public string PackageSha256 { get; set; } = "";

	public long PackageSize { get; set; }

	public UpdateAssetSource[] Sources { get; set; } = Array.Empty<UpdateAssetSource>();

	public string SignatureKeyId { get; set; } = "";

	public string Signature { get; set; } = "";
}
