using System.Text.Json.Serialization;

namespace HsAuto.Core.Strategy;

public sealed record NeteaseBoxWinRatePlayer
{
	[JsonPropertyName("name")]
	public string Name { get; set; } = "";

	[JsonPropertyName("job")]
	public int Job { get; set; }
}
