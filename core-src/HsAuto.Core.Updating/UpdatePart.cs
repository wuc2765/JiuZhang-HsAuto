namespace HsAuto.Core.Updating;

public sealed record UpdatePart
{
	public string Name { get; set; } = "";

	public string Url { get; set; } = "";

	public string Sha256 { get; set; } = "";

	public long Size { get; set; }
}
