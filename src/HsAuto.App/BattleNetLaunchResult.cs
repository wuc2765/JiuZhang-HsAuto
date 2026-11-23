namespace HsAuto.App;

internal sealed record BattleNetLaunchResult(bool Started, bool AlreadyRunning, string ExecutablePath);
