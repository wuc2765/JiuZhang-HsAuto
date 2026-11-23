using System;
using HsAuto.Core.Updating;
using HsAuto.Updating;

namespace HsAuto.App;

/// <summary>
/// 自动更新已移除：保留方法签名以兼容旧调用点，但不再启动任何更新器、
/// 不读写更新清单，也不访问网络。
/// </summary>
internal static class AppUpdateLauncher
{
	public static bool TryLaunch(UpdateManifest manifest, int parentProcessId, out string error, int attempt = 1, bool automaticRetry = true, bool required = false, DateTimeOffset nextAttemptAtUtc = default(DateTimeOffset), bool staggerEnabled = false)
	{
		_ = manifest;
		_ = parentProcessId;
		_ = attempt;
		_ = automaticRetry;
		_ = required;
		_ = nextAttemptAtUtc;
		_ = staggerEnabled;
		AutomaticUpdateRetryStateStore.Clear();
		error = "自动更新已移除。";
		return false;
	}

	public static bool TryContinuePendingUpdate(int parentProcessId, out string error)
	{
		_ = parentProcessId;
		AutomaticUpdateRetryStateStore.Clear();
		error = "";
		return false;
	}
}
