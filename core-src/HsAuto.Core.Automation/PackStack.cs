namespace HsAuto.Core.Automation;

public sealed record PackStack(int Id, int Count, string Name, int BatchSize = 1, bool IsCatchup = false);
