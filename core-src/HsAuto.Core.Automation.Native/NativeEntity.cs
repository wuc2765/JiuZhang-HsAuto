using System.Collections.Generic;

namespace HsAuto.Core.Automation.Native;

internal sealed record NativeEntity(int Id, string CardId, IReadOnlyDictionary<int, int> Tags);
