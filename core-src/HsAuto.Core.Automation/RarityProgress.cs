using System;
using System.Text.Json.Serialization;

namespace HsAuto.Core.Automation;

public sealed record RarityProgress([property: JsonPropertyName("owned")] int Owned, [property: JsonPropertyName("total")] int Total)
{
	[JsonPropertyName("percent")]
	public decimal Percent
	{
		get
		{
			if (Total != 0)
			{
				return Math.Round(100m * (decimal)Owned / (decimal)Total, 1, MidpointRounding.AwayFromZero);
			}
			return 0m;
		}
	}

	public string Format(string label)
	{
		return $"{label} {Owned}/{Total} ({Percent:0.#}%)";
	}
}
