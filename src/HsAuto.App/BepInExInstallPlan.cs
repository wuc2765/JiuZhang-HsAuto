using System.Collections.Generic;

namespace HsAuto.App;

internal sealed record BepInExInstallPlan(bool RequiresInstall, string PreviousStatus, IReadOnlyList<BepInExFileCopy> Files);
