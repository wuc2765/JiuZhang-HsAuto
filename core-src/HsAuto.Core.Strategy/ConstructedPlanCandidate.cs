using System.Collections.Generic;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public sealed record ConstructedPlanCandidate(double Score, int EnemyHeroDamage, int SelfDamage, int ManaSpent, IReadOnlyList<ConstructedAction> Actions, string Summary);
