using HsAuto.Core.Models;

namespace HsAuto.Core.Bot;

internal sealed record HumanizedPacingSchedule(ConstructedAction Action, int DelayMs);
