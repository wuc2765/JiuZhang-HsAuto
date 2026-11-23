namespace HsAuto.Core.Hearthstone;

public sealed record HearthstoneProcessInfo(int ProcessId, string WindowTitle, string? ExecutablePath, bool IsRunning);
