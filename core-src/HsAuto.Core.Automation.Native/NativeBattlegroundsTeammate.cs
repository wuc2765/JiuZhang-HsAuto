using System.Collections.Generic;

namespace HsAuto.Core.Automation.Native;

internal sealed record NativeBattlegroundsTeammate(int Gold, int MaxGold, int RefreshCost, int TavernTierCost, IReadOnlyDictionary<int, int> PlayerTags, NativeEntity Hero, NativeEntity[] HeroPowers, NativeEntity[] Hand, NativeEntity[] Board);
