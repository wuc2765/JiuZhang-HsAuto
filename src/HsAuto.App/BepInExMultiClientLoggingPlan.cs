namespace HsAuto.App;

internal sealed record BepInExMultiClientLoggingPlan(bool RequiresUpdate, string ConfigPath, string UpdatedText, bool HasUtf8Bom, bool SharedDiskLoggingEnabled);
