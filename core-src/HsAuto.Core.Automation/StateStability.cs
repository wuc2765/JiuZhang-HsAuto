namespace HsAuto.Core.Automation;

internal sealed record StateStability(int PhaseStableMs, int HandStableMs, int BoardStableMs, int ActionStableMs, int ChoiceStableMs);
