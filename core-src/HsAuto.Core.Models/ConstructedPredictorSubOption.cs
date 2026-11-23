using System;
using System.Collections.Generic;

namespace HsAuto.Core.Models;

public sealed record ConstructedPredictorSubOption
{
	public int Id { get; set; }

	public int EntityId { get; set; }

	public string CardId { get; set; } = "";

	public string Error { get; set; } = "INVALID";

	public IReadOnlyList<int> TargetEntityIds { get; set; } = Array.Empty<int>();
}
