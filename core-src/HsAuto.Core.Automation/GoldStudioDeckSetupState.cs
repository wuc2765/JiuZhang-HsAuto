using System.Collections.Generic;

namespace HsAuto.Core.Automation;

public sealed class GoldStudioDeckSetupState
{
	public int Schema { get; set; } = 1;

	public bool ResetPlanned { get; set; }

	public bool ResetCompleted { get; set; }

	public bool Initialized { get; set; }

	public List<StudioManagedDeck> OriginalDecks { get; set; } = new List<StudioManagedDeck>();

	public string PendingCode { get; set; } = "";

	public string PendingName { get; set; } = "";

	public List<long> BeforeImportIds { get; set; } = new List<long>();
}
