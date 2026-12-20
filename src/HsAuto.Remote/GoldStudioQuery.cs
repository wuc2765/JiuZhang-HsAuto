namespace HsAuto.Remote;

public sealed class GoldStudioQuery
{
	public string Search { get; set; } = "";

	public string Status { get; set; } = "all";

	public bool UnexportedOnly { get; set; }

	public int Page { get; set; } = 1;

	public int PageSize { get; set; } = 50;

	public string SortBy { get; set; } = "sequence";

	public string SortDirection { get; set; } = "asc";

	public string TimeField { get; set; } = "claimed";

	public string Format { get; set; } = "txt";

	public bool SimpleExport { get; set; }
}
