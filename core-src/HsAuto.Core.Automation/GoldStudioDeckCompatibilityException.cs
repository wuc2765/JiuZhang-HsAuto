using System;

namespace HsAuto.Core.Automation;

public sealed class GoldStudioDeckCompatibilityException : InvalidOperationException
{
	public const string ErrorCode = "STUDIO_DECK_API_UNSUPPORTED";

	public GoldStudioDeckCompatibilityException(string details)
		: base("当前炉石版本的工作室建卡组接口不兼容，已暂停该账号；请更新脚本后重启。" + details)
	{
	}
}
