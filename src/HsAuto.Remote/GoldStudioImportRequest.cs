namespace HsAuto.Remote;

public sealed class GoldStudioImportRequest
{
	public string Text { get; set; } = "";

	public GoldStudioSettings Settings { get; set; } = new GoldStudioSettings();
}
