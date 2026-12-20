namespace HsAuto.Core.Maintenance;

public readonly record struct LegacyRuntimeCleanupResult(int DeletedDirectories, int SkippedDirectories, int FailedDirectories);
