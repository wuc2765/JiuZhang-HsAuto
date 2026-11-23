using System;

namespace HsAuto.Core.Automation;

public sealed class GoldStudioPresetUnavailableException : InvalidOperationException
{
	public GoldStudioPresetUnavailableException()
		: base("全部预设卡组均缺失、不完整或不符合当前模式，已停止该账号；请补齐卡组后重试。")
	{
	}
}
