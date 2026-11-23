using System;

namespace HsAuto.Core.Monitoring;

public static class GoldStudioRunPolicy
{
	public static readonly TimeSpan SynchronizationLifetime = TimeSpan.FromSeconds(90.0);

	public static GoldStudioRunState Evaluate(bool journalReady, bool assignmentValid, bool licenseUsable, bool remoteEnabled, bool authorizationRejected, bool hasSynchronized, bool studioEnabled, bool runningEnabled, bool withinTimeSlot, bool connected, TimeSpan synchronizationAge)
	{
		if (!journalReady)
		{
			return GoldStudioRunState.JournalUnavailable;
		}
		if (!assignmentValid)
		{
			return GoldStudioRunState.AssignmentUnavailable;
		}
		if (!licenseUsable | authorizationRejected)
		{
			return GoldStudioRunState.AuthorizationUnavailable;
		}
		if (hasSynchronized && (!studioEnabled || !runningEnabled || !remoteEnabled))
		{
			return GoldStudioRunState.Paused;
		}
		if (hasSynchronized && !withinTimeSlot)
		{
			return GoldStudioRunState.ScheduleEnded;
		}
		if (!hasSynchronized || !remoteEnabled || !connected || synchronizationAge < TimeSpan.Zero || synchronizationAge >= SynchronizationLifetime)
		{
			return GoldStudioRunState.SynchronizationPending;
		}
		return GoldStudioRunState.Ready;
	}

	public static bool ShouldCloseClient(GoldStudioRunState state)
	{
		if ((uint)(state - 2) <= 1u || state == GoldStudioRunState.AssignmentUnavailable)
		{
			return true;
		}
		return false;
	}

	public static string Describe(GoldStudioRunState state)
	{
		return state switch
		{
			GoldStudioRunState.Ready => "工作室同步正常", 
			GoldStudioRunState.SynchronizationPending => "工作室同步暂时不可用，保留炉石并等待同步恢复", 
			GoldStudioRunState.ScheduleEnded => "工作室运行时段已结束", 
			GoldStudioRunState.Paused => "工作室已暂停或关闭", 
			GoldStudioRunState.AuthorizationUnavailable => "工作室在线授权不可用，保留炉石并暂停脚本", 
			GoldStudioRunState.AssignmentUnavailable => "工作室账号分配已结束或不属于当前设备会话",
			GoldStudioRunState.Finalizing => "金币已达标，保留炉石并等待最终账号数据同步确认", 
			GoldStudioRunState.DeckCompatibilityUnavailable => "工作室建卡组接口不兼容，请更新脚本后重启", 
			_ => "工作室本地记录不可用，保留炉石并暂停脚本", 
		};
	}
}
