using System;
using System.Collections.Generic;

namespace HsAuto.Core.Automation;

public sealed record NeteaseBoxBattlegroundsRearrangeObservation(int TurnNum, int OptionId, IReadOnlyList<int> EntityOrder, DateTimeOffset CapturedAt, int ProcessId, ulong Address);
