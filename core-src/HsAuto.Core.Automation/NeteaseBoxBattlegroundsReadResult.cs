using System.Collections.Generic;
using HsAuto.Core.Strategy;

namespace HsAuto.Core.Automation;

public sealed record NeteaseBoxBattlegroundsReadResult(IReadOnlyList<NeteaseBoxRecommendationObservation> Actions, IReadOnlyList<NeteaseBoxBattlegroundsRearrangeObservation> Rearrangements, long Revision = 0L);
