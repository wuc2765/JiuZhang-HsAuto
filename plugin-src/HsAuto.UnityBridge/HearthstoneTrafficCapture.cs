using BepInEx.Logging;

namespace HsAuto.UnityBridge;

internal static class HearthstoneTrafficCapture
{
	public static void Initialize(ManualLogSource logger, string accountId)
	{
	}

	public static void Shutdown()
	{
	}

	public static bool Configure(bool enabled, string pipeName, bool automationActive, string automationSessionId, out string error)
	{
		error = (enabled ? "traffic-capture-disabled" : "");
		return !enabled;
	}

	public static object BuildStatus()
	{
		return new
		{
			enabled = false,
			pipeName = "",
			queued = 0,
			dropped = 0,
			httpPatched = false,
			t5Patched = false,
			utilPatched = false,
			automationActive = false,
			captureMode = "disabled",
			automationSessionId = ""
		};
	}
}
