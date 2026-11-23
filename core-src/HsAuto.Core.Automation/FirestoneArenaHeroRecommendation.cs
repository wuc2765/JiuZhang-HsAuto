using System;
using System.Collections.Generic;

namespace HsAuto.Core.Automation;

public sealed record FirestoneArenaHeroRecommendation(FirestoneArenaHeroCandidate Selected, DateTimeOffset LastUpdated, IReadOnlyList<FirestoneArenaHeroCandidate> Candidates);
