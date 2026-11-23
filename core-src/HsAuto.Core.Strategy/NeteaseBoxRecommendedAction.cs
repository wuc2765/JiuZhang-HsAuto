using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HsAuto.Core.Strategy;

public sealed record NeteaseBoxRecommendedAction
{
	[JsonPropertyName("actionName")]
	public string ActionName { get; set; } = "";

	[JsonPropertyName("card")]
	public JsonElement Card { get; set; }

	[JsonPropertyName("target")]
	public JsonElement Target { get; set; }

	[JsonPropertyName("oppTarget")]
	public JsonElement OppTarget { get; set; }

	[JsonPropertyName("targetHero")]
	public JsonElement TargetHero { get; set; }

	[JsonPropertyName("oppTargetHero")]
	public JsonElement OppTargetHero { get; set; }

	[JsonPropertyName("target-card")]
	public JsonElement HyphenTarget { get; set; }

	[JsonPropertyName("opp-target")]
	public JsonElement HyphenOppTarget { get; set; }

	[JsonPropertyName("target-hero")]
	public JsonElement HyphenTargetHero { get; set; }

	[JsonPropertyName("opp-target-hero")]
	public JsonElement HyphenOppTargetHero { get; set; }

	[JsonPropertyName("subOption")]
	public JsonElement SubOption { get; set; }

	[JsonPropertyName("position")]
	public int Position { get; set; }

	[JsonPropertyName("using_disguised")]
	public int UsingDisguised { get; set; } = -1;

	[JsonExtensionData]
	public Dictionary<string, JsonElement> ExtensionData { get; set; } = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
}
