using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HsAuto.Core.Statistics;

public static class RemoteMatchStatistics
{
	public sealed record Snapshot(string Revision, string Json);

	private static readonly JsonSerializerOptions Options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

	public static Snapshot Empty { get; } = ForAccount(Array.Empty<MatchHistoryEntry>());

	public static IReadOnlyDictionary<string, Snapshot> Build(IReadOnlyList<MatchHistoryEntry> history)
	{
		return history.GroupBy((MatchHistoryEntry e) => e.AccountId, StringComparer.Ordinal).ToDictionary((IGrouping<string, MatchHistoryEntry> g) => g.Key, (IGrouping<string, MatchHistoryEntry> g) => ForAccount(g), StringComparer.Ordinal);
	}

	private static Snapshot ForAccount(IEnumerable<MatchHistoryEntry> source)
	{
		MatchHistoryEntry[] source2 = (from e in source
			where !e.IsArenaRound
			orderby e.CompletedAt descending
			select e).ToArray();
		IGrouping<(MatchHistoryMode, string), MatchHistoryEntry>[] array = (from e in source2.Where((MatchHistoryEntry e) =>
			{
				MatchHistoryMode mode = e.Mode;
				return (uint)mode <= 1u;
			})
			group e by (Mode: e.Mode, DeckName: e.DeckName) into g
			orderby g.Max((MatchHistoryEntry e) => e.CompletedAt) descending
			select g).ToArray();
		string text = JsonSerializer.Serialize(new
		{
			schemaVersion = 1,
			scope = "localRecordedHistory",
			lastMatchAt = source2.FirstOrDefault()?.CompletedAt,
			totals = Counts(source2),
			modes = (from e in source2
				group e by e.Mode into g
				select new
				{
					mode = g.Key.ToString(),
					totals = Counts(g)
				}).ToArray(),
			recentMatches = (from e in source2.Take(5)
				select new
				{
					id = e.Id,
					mode = e.Mode.ToString(),
					completedAt = e.CompletedAt,
					outcome = e.Outcome.ToString(),
					deckName = Limit(e.DeckName),
					localClass = Limit(e.LocalClass),
					opponentClass = Limit(e.OpponentClass),
					heroName = Limit(e.HeroName),
					placement = ((e.Placement > 0) ? new int?(e.Placement) : ((int?)null)),
					ratingBefore = ((e.RatingBefore >= 0) ? new int?(e.RatingBefore) : ((int?)null)),
					ratingAfter = ((e.RatingAuthoritative && e.RatingAfter >= 0) ? new int?(e.RatingAfter) : ((int?)null)),
					durationSeconds = e.DurationSeconds,
					experienceGained = e.ExperienceGained,
					arenaVariant = ((e.Mode == MatchHistoryMode.Arena) ? e.ArenaVariant.ToString() : null)
				}).ToArray(),
			decks = array.Take(20).Select((IGrouping<(MatchHistoryMode Mode, string DeckName), MatchHistoryEntry> g) => new
			{
				mode = g.Key.Mode.ToString(),
				deckName = Limit(g.Key.DeckName),
				lastPlayedAt = g.Max((MatchHistoryEntry e) => e.CompletedAt),
				totals = Counts(g)
			}).ToArray(),
			deckCount = array.Length,
			decksTruncated = (array.Length > 20)
		}, Options);
		return new Snapshot(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))), text);
	}

	private static object Counts(IEnumerable<MatchHistoryEntry> source)
	{
		MatchHistoryEntry[] array = source.ToArray();
		int num = array.Count((MatchHistoryEntry e) => e.Outcome == MatchHistoryOutcome.Win);
		int num2 = array.Count((MatchHistoryEntry e) => e.Outcome == MatchHistoryOutcome.Loss);
		return new
		{
			games = array.Length,
			wins = num,
			losses = num2,
			draws = array.Count((MatchHistoryEntry e) => e.Outcome == MatchHistoryOutcome.Draw),
			unknown = array.Count((MatchHistoryEntry e) => e.Outcome == MatchHistoryOutcome.Unknown),
			winRatePercent = ((num + num2 > 0) ? new double?(Math.Round((double)num * 100.0 / (double)(num + num2), 2)) : ((double?)null))
		};
	}

	private static string Limit(string? value)
	{
		string text;
		if (value == null || value.Length <= 80)
		{
			text = value;
			if (text == null)
			{
				return "";
			}
		}
		else
		{
			text = value.Substring(0, 80);
		}
		return text;
	}
}
