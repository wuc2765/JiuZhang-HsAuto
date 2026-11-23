namespace HsAuto.Remote;

public sealed class LoginProxyQuery
{
	public string Search { get; set; } = "";

	public string Status { get; set; } = "all";

	public int Page { get; set; } = 1;

	public int PageSize { get; set; } = 50;
}
