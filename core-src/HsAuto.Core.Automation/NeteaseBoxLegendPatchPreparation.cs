using System;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Models;

namespace HsAuto.Core.Automation;

public sealed class NeteaseBoxLegendPatchPreparation
{
	private bool _rebindPending;

	public static bool AppliesTo(string? strategy, ConstructedFormat? format)
	{
		if (string.Equals(strategy, "NeteaseBoxConstructed", StringComparison.OrdinalIgnoreCase))
		{
			return format == ConstructedFormat.Standard;
		}
		return false;
	}

	public static bool RequiresInspection(string? strategy, ConstructedFormat? format, HearthstoneConstructedRankSnapshot rank)
	{
		if (AppliesTo(strategy, format) && rank.Available)
		{
			return rank.IsLegend;
		}
		return false;
	}

	public async Task PrepareAsync(NeteaseBoxLegendRankPatchState state, Func<CancellationToken, Task> install, Func<CancellationToken, Task> rebind, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		if (state == NeteaseBoxLegendRankPatchState.Original)
		{
			_rebindPending = true;
			await install(cancellationToken);
		}
		else if (state != NeteaseBoxLegendRankPatchState.CompatiblePatched)
		{
			throw new InvalidOperationException((state == NeteaseBoxLegendRankPatchState.LegacyPatched) ? "检测到旧版传说补丁，无法确认与当前盒子的兼容性，请先还原原版盒子后重试。" : "无法确认盒子为支持的原版或已安装兼容传说补丁，已停止匹配，请检查盒子版本。");
		}
		if (_rebindPending)
		{
			cancellationToken.ThrowIfCancellationRequested();
			await rebind(cancellationToken);
			cancellationToken.ThrowIfCancellationRequested();
			_rebindPending = false;
		}
	}
}
