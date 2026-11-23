using System;
using System.Threading.Tasks;

namespace HsAuto.Core.Automation;

internal sealed class NeteaseSnapshotRefreshRequiredException : InvalidOperationException
{
	internal static readonly TimeSpan RefreshAfter = TimeSpan.FromMilliseconds(100.0);

	public NeteaseSnapshotRefreshRequiredException(string message)
		: base(message)
	{
	}

	internal static bool IsRefreshFailure(Task task)
	{
		if (task.IsFaulted)
		{
			return task.Exception?.InnerException is NeteaseSnapshotRefreshRequiredException;
		}
		return false;
	}
}
