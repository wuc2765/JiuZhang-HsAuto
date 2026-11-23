using System;

namespace HsAuto.Core.Automation;

internal sealed record PowerLogTerminalState(DateTimeOffset At, int GameEntityId, int Turn, long StateRevision);
