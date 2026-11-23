using System.Collections.Generic;
using HsAuto.Core.Models;

namespace HsAuto.Core.Automation.Native;

internal sealed record NativeBattlegroundsFrame(NativeInputs Inputs, NativeEntity[] Entities, NativeBattlegroundsZone[] Zones, IReadOnlyDictionary<int, string> Names, NativeBattlegroundsIdentity[] Identities, int[] Races, int Rating, long RerollBalance, NativeBattlegroundsLeaderboard[] Leaderboard, double ReadMs, long ReadCalls = 0L, IReadOnlyDictionary<int, string>? OptionErrors = null, int? LocalTriplesAtOptions = null, BattlegroundsDuosState? Duos = null, NativeBattlegroundsTeammate? Teammate = null);
