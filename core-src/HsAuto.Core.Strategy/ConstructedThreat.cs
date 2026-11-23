using System.Collections.Generic;

namespace HsAuto.Core.Strategy;

public sealed record ConstructedThreat(int Score, string Tier, IReadOnlyList<string> Reasons);
