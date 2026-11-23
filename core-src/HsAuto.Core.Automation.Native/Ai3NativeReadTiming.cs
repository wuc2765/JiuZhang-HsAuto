using System;

namespace HsAuto.Core.Automation.Native;

internal sealed record Ai3NativeReadTiming(DateTimeOffset At, double Milliseconds, long ReadCalls, int OptionsId);
