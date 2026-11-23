namespace HsAuto.Core.Configuration;

public sealed record ConstructedRankControlDecision(bool ShouldConcede, ConstructedRankControlTarget EffectiveTarget, bool TargetAdjusted, string Reason);
