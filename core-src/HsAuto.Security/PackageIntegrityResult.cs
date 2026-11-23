namespace HsAuto.Security;

public sealed record PackageIntegrityResult(bool Success, string Message)
{
	public static PackageIntegrityResult Passed()
	{
		return new PackageIntegrityResult(Success: true, "本地启动检查通过。");
	}

	public static PackageIntegrityResult Failed(string message)
	{
		return new PackageIntegrityResult(Success: false, message);
	}
}
