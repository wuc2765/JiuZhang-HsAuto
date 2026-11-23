using System.Collections.Generic;

namespace HsAuto.Remote;

public sealed class GoldStudioSnapshot
{
	public GoldStudioSettings Settings { get; set; } = new GoldStudioSettings();

	public int Total { get; set; }

	public List<GoldStudioAccountRow> Accounts { get; set; } = new List<GoldStudioAccountRow>();

	public GoldStudioCounts Counts { get; set; } = new GoldStudioCounts();
}
