using System.Text.Json.Serialization;

namespace HsAuto.Core.Strategy;

public sealed record NeteaseBoxWinRateTurn
{
	[JsonPropertyName("turnId")]
	public int TurnId { get; set; }

	[JsonPropertyName("timestamp")]
	public string Timestamp { get; set; } = "";

	[JsonPropertyName("winRate")]
	public double WinRate { get; set; } = double.NaN;
}
