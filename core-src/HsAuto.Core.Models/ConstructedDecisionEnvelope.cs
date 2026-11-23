using System;
using System.Collections.Generic;

namespace HsAuto.Core.Models;

public sealed record ConstructedDecisionEnvelope
{
	public string MatchId { get; set; } = "local";

	public long ObservedStateSequence { get; set; }

	public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

	public string StrategyName { get; set; } = "Unknown";

	public bool DryRun { get; set; }

	public IReadOnlyList<ConstructedAction> Actions { get; set; } = Array.Empty<ConstructedAction>();

	public string Summary { get; set; } = "";
}
