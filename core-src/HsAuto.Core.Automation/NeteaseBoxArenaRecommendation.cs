using System;
using System.Collections.Generic;

namespace HsAuto.Core.Automation;

public sealed record NeteaseBoxArenaRecommendation(IReadOnlyList<string> ChooseCardIds, IReadOnlyList<string> DiscardCardIds, string DiscardType, DateTimeOffset CapturedAt, int ProcessId, ulong Address);
