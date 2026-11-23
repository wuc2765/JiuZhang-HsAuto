using System;
using System.Collections.Generic;

namespace HsAuto.Remote;

public sealed class GoldStudioDeviceResponse
{
	public bool LocalAdoptionPaused { get; set; }

	public int PerSlotCapacity { get; set; }

	public bool Enabled { get; set; }

	public bool RunningEnabled { get; set; } = true;

	public DateTime ServerTimeUtc { get; set; }

	public List<GoldStudioAssignment> Assignments { get; set; } = new List<GoldStudioAssignment>();

	public List<string> RemovedClaimIds { get; set; } = new List<string>();
}
