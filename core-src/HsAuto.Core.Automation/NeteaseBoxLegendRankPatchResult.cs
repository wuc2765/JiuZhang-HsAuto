namespace HsAuto.Core.Automation;

public sealed record NeteaseBoxLegendRankPatchResult(string InstallationDirectory, NeteaseBoxLegendRankPatchState State, bool Changed, bool BoxRestarted, string FileMd5, string Message);
