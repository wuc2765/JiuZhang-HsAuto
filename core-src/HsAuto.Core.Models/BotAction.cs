using System.Collections.Generic;

namespace HsAuto.Core.Models;

public sealed record BotAction
{
	public BotActionType Type { get; set; }

	public string? SourceEntityId { get; set; }

	public string? TargetEntityId { get; set; }

	public int? BoardPosition { get; set; }

	public int? OptionIndex { get; set; }

	public double Confidence { get; set; } = 1.0;

	public string Reason { get; set; } = "";

	public IReadOnlyDictionary<string, string> Parameters { get; set; } = new Dictionary<string, string>();

	public override string ToString()
	{
		string value = ((TargetEntityId == null) ? "" : (" -> " + TargetEntityId));
		string value2 = ((SourceEntityId == null) ? "" : (" " + SourceEntityId));
		return $"{Type}{value2}{value}: {Reason}";
	}
}
