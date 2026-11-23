using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public sealed record ConstructedActionEvaluation(bool Legal, double Score, int EnemyHeroDamage, int SelfDamage, int ManaSpent, ConstructedAction Action, string RejectReason = "");
