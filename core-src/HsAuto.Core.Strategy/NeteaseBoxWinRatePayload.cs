using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace HsAuto.Core.Strategy;

public sealed record NeteaseBoxWinRatePayload
{
	[JsonPropertyName("myWinRate")]
	public double MyWinRate { get; set; } = double.NaN;

	[JsonPropertyName("myPlayer")]
	public NeteaseBoxWinRatePlayer? MyPlayer { get; set; }

	[JsonPropertyName("oppPlayer")]
	public NeteaseBoxWinRatePlayer? OpponentPlayer { get; set; }

	[JsonPropertyName("turns")]
	public IReadOnlyList<NeteaseBoxWinRateTurn> Turns { get; set; } = Array.Empty<NeteaseBoxWinRateTurn>();
}
