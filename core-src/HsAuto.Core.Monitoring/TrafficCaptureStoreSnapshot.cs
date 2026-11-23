namespace HsAuto.Core.Monitoring;

public sealed record TrafficCaptureStoreSnapshot(bool Enabled, string DatabasePath, long ReceivedCount, long PersistedCount, long DroppedCount);
