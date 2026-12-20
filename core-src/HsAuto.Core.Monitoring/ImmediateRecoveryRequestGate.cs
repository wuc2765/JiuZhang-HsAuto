using System;
using System.Threading;

namespace HsAuto.Core.Monitoring;

public sealed class ImmediateRecoveryRequestGate
{
	public const string ConstructedEntryRecoveryStatusMarker = "传统入场超时请求恢复";

	public const string OpeningLogRecoveryStatusMarker = "开局日志失步请求恢复";

	public const string ConstructedTerminalRecoveryStatusMarker = "权威终局等待超时请求恢复";

	public const string Max10BoxRecoveryStatusMarker = "超强AI盒子恢复升级请求";

	public const string ConstructedBoxRecoveryStatusMarker = "传统最强AI盒子恢复升级请求";

	public const string StartScreenDismissRecoveryStatusMarker = "启动页关闭超限请求恢复";

	public const string StartupMatchmakingRecoveryStatusMarker = "启动匹配超时请求恢复";

	public const string ArenaDiscardRecoveryStatusMarker = "竞技场弃牌卡死请求恢复";

	public const string ArenaRewardRecoveryStatusMarker = "竞技场终极奖励超时请求恢复";

	private int _requested;

	public bool TryRequest(string? status)
	{
		if (IsImmediateRecoveryStatus(status))
		{
			return Interlocked.CompareExchange(ref _requested, 1, 0) == 0;
		}
		return false;
	}

	public void Reset()
	{
		Interlocked.Exchange(ref _requested, 0);
	}

	public static bool IsImmediateRecoveryStatus(string? status)
	{
		if (!ClientRecoveryPolicy.IsDelayedClientDisconnectStatus(status) && !string.IsNullOrWhiteSpace(status))
		{
			if (!status.Contains("客户端离线", StringComparison.Ordinal) && !status.Contains("等待网络重连", StringComparison.Ordinal) && !status.Contains("匹配超时请求恢复", StringComparison.Ordinal) && !status.Contains("菜单入口长时间无响应", StringComparison.Ordinal) && !status.Contains("对局超时请求恢复", StringComparison.Ordinal) && !status.Contains("赛后卡死请求恢复", StringComparison.Ordinal) && !status.Contains("传统入场超时请求恢复", StringComparison.Ordinal) && !status.Contains("开局日志失步请求恢复", StringComparison.Ordinal) && !status.Contains("权威终局等待超时请求恢复", StringComparison.Ordinal) && !status.Contains("学徒跳过完成请求重启", StringComparison.Ordinal) && !status.Contains("成就奖励收尾超时请求恢复", StringComparison.Ordinal) && !status.Contains("通行证奖励收尾超时请求恢复", StringComparison.Ordinal) && !status.Contains("主界面奖励收尾超时请求恢复", StringComparison.Ordinal) && !status.Contains("启动页关闭超限请求恢复", StringComparison.Ordinal) && !status.Contains("启动匹配超时请求恢复", StringComparison.Ordinal) && !status.Contains("新手进局超时请求恢复", StringComparison.Ordinal) && !status.Contains("匹配前数据超时请求恢复", StringComparison.Ordinal) && !status.Contains("竞技场弃牌卡死请求恢复", StringComparison.Ordinal) && !status.Contains("竞技场终极奖励超时请求恢复", StringComparison.Ordinal) && !status.Contains("超强AI盒子恢复升级请求", StringComparison.Ordinal))
			{
				return status.Contains("传统最强AI盒子恢复升级请求", StringComparison.Ordinal);
			}
			return true;
		}
		return false;
	}
}
