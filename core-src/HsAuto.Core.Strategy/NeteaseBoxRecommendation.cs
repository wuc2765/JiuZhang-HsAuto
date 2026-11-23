using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace HsAuto.Core.Strategy;

public sealed record NeteaseBoxRecommendation
{
	[JsonPropertyName("choiceId")]
	public int ChoiceId { get; set; }

	[JsonPropertyName("optionId")]
	public int OptionId { get; set; }

	[JsonPropertyName("turnNum")]
	public int TurnNum { get; set; }

	[JsonPropertyName("status")]
	public int Status { get; set; }

	[JsonPropertyName("error")]
	public string Error { get; set; } = "";

	[JsonPropertyName("data")]
	public IReadOnlyList<NeteaseBoxRecommendedAction> Data { get; set; } = Array.Empty<NeteaseBoxRecommendedAction>();
}
