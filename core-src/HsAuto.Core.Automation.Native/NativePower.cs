using System.Collections.Generic;

namespace HsAuto.Core.Automation.Native;

internal sealed record NativePower(int Type, IReadOnlyDictionary<string, object?> Data);
