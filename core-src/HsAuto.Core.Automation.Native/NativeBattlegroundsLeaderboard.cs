using System.Collections.Generic;

namespace HsAuto.Core.Automation.Native;

internal sealed record NativeBattlegroundsLeaderboard(int PlayerId, IReadOnlyDictionary<int, int> Races, int[] DamageHistory, int WinStreak);
