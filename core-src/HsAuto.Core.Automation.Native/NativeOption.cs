namespace HsAuto.Core.Automation.Native;

internal sealed record NativeOption(int Index, int Type, NativeSubOption Main, NativeSubOption[] Subs);
