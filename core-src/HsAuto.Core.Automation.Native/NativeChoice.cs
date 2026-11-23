namespace HsAuto.Core.Automation.Native;

internal sealed record NativeChoice(int Id, int PlayerId, int Source, int Type, int Min, int Max, int[] Entities);
