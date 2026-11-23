using System;
using System.Collections.Generic;

namespace HsAuto.Core.Models;

public sealed record BattlegroundsDuosState
{
	public bool Ready { get; set; }

	public int TeammatePlayerId { get; set; }

	public int TeamId { get; set; }

	public int OptionsPacketId { get; set; }

	public int TeammateHandCount { get; set; }

	public IReadOnlyList<BattlegroundsEntity> Board { get; set; } = Array.Empty<BattlegroundsEntity>();

	public IReadOnlyList<BattlegroundsEntity> Hand { get; set; } = Array.Empty<BattlegroundsEntity>();

	public IReadOnlyList<BattlegroundsDuosPassOption> PassOptions { get; set; } = Array.Empty<BattlegroundsDuosPassOption>();
}
