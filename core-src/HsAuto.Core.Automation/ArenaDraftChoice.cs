using System;
using System.Collections.Generic;

namespace HsAuto.Core.Automation;

public sealed record ArenaDraftChoice(int Index, string CardId, string Premium, bool Valid, bool ActorReady)
{
	public IReadOnlyList<string> PackageCards { get; set; } = Array.Empty<string>();
}
