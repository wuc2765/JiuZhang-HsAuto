namespace HsAuto.App;

internal sealed record RuntimeImageLaunchPreparation(bool ShouldExit, string[] Arguments, string? Error, string? RuntimeCode);
