using System;
using System.Text.Json.Serialization;

namespace HsAuto.Remote;

public sealed class GoldStudioCompletionSnapshot
{
	public int Schema { get; set; } = 1;

	public long ConfigurationRevision { get; set; }

	public DateTime CapturedAtUtc { get; set; }

	public long Gold { get; set; } = -1L;

	public long Level { get; set; } = -1L;

	public long Dust { get; set; } = -1L;

	public long ArenaTickets { get; set; } = -1L;

	public long CardPackCount { get; set; } = -1L;

	public bool? UndergroundArenaUnlocked { get; set; }

	public string StandardRank { get; set; } = "";

	public string WildRank { get; set; } = "";

	public int StandardRankLevel { get; set; } = -1;

	public int WildRankLevel { get; set; } = -1;

	public long BattlegroundsRating { get; set; } = -1L;

	public long TotalRuntimeSeconds { get; set; } = -1L;

	public string Mode { get; set; } = "";

	public string Strategy { get; set; } = "";

	public string StrategyKey { get; set; } = "";

	public string Deck { get; set; } = "";

	public bool AutoRunEnabled { get; set; }

	public DateTime? AccountExpiresAtUtc { get; set; }

	[JsonIgnore]
	public bool IsComplete
	{
		get
		{
			if (Schema == 1 && ConfigurationRevision >= 0 && CapturedAtUtc != default(DateTime) && Gold >= 0 && Level > 0 && Dust >= 0 && ArenaTickets >= 0 && CardPackCount >= 0 && UndergroundArenaUnlocked.HasValue && BattlegroundsRating >= 0 && TotalRuntimeSeconds >= 0 && !string.IsNullOrWhiteSpace(StandardRank) && StandardRank.Length <= 200 && !string.IsNullOrWhiteSpace(WildRank) && WildRank.Length <= 200 && !string.IsNullOrWhiteSpace(Mode) && Mode.Length <= 64 && Strategy.Length <= 200 && StrategyKey.Length <= 200)
			{
				return Deck.Length <= 200;
			}
			return false;
		}
	}
}
