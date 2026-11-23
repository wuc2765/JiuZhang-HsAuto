namespace HsAuto.Core.Monitoring;

public sealed record ClientConcurrencyAdmission(bool Allowed, int DeviceCount, int LocalCount, int ServerLimit);
