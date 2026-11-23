using System;
using System.Collections.Generic;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public sealed record ConstructedTurnPlan
{
	public double TotalScore { get; set; }

	public IReadOnlyList<ConstructedAction> Actions { get; set; } = Array.Empty<ConstructedAction>();

	public IReadOnlyList<ConstructedPlanCandidate> TopCandidates { get; set; } = Array.Empty<ConstructedPlanCandidate>();

	public TimeSpan Elapsed { get; set; }

	public bool TimedOut { get; set; }

	public string Summary { get; set; } = "";
}
