using System.Text.Json;
using HsAuto.Core.Statistics;

namespace HsAuto.Core.Automation;

public sealed record BridgeResponse(bool Ok, string? Error, JsonElement Data)
{
	public MatchExperienceReceipt? Experience { get; set; }
}
