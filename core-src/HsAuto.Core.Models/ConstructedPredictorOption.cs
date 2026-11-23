using System;
using System.Collections.Generic;

namespace HsAuto.Core.Models;

public sealed record ConstructedPredictorOption
{
	public int Id { get; set; }

	public int EntityId { get; set; }

	public int PlayerId { get; set; }

	public string Type { get; set; } = "";

	public string Error { get; set; } = "INVALID";

	public IReadOnlyList<int> TargetEntityIds { get; set; } = Array.Empty<int>();

	public IReadOnlyList<ConstructedPredictorSubOption> SubOptions { get; set; } = Array.Empty<ConstructedPredictorSubOption>();
}
