using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace HsAuto.Core.Automation;

public sealed class AccountProgressCacheStore
{
	private sealed class AccountProgressCacheDocument
	{
		public int SchemaVersion { get; set; } = 5;

		public string LastSelectedAccountId { get; set; } = "";

		public List<AccountProgressCacheEntry> Entries { get; set; } = new List<AccountProgressCacheEntry>();
	}

	private sealed class AccountProgressCacheEntry
	{
		public string AccountId { get; set; } = "";

		public string BattleTag { get; set; } = "";

		public int TrackId { get; set; }

		public string TrackName { get; set; } = "";

		public DateOnly? TrackEndDate { get; set; }

		public int Season { get; set; }

		public int CurrentLevel { get; set; }

		public long CurrentLevelExperience { get; set; }

		public long NextLevelExperience { get; set; }

		public long TotalExperience { get; set; }

		public long MaximumExperience { get; set; }

		public int LevelSoftCap { get; set; }

		public int LevelHardCap { get; set; }

		public long Gold { get; set; }

		public bool DustAvailable { get; set; }

		public long SpendableDust { get; set; }

		public long MassDisenchantDust { get; set; }

		public long TotalDust { get; set; }

		public bool ArenaTicketsAvailable { get; set; }

		public long ArenaTickets { get; set; }

		public long? CardPackCount { get; set; }

		public ExpansionCollectionProgress? ExpansionCollection { get; set; }

		public bool? UndergroundArenaUnlocked { get; set; }

		public HearthstoneConstructedRankSnapshot? StandardRank { get; set; }

		public HearthstoneConstructedRankSnapshot? WildRank { get; set; }

		public bool BattlegroundsRatingAvailable { get; set; }

		public int BattlegroundsRating { get; set; }

		public DateOnly ActiveDate { get; set; }

		public long TodayExperienceGained { get; set; }

		public DateOnly? ExperienceAverageStartDate { get; set; }

		public long ExperienceAverageStartDayBaseline { get; set; }

		public long TodayGoldGained { get; set; }

		public DateOnly? YesterdayDate { get; set; }

		public long? YesterdayExperienceGained { get; set; }

		public long LastObservedTotalExperience { get; set; }

		public long LastObservedGold { get; set; }

		public DateTimeOffset LastOnlineAt { get; set; }

		public bool HasSample { get; set; }

		public bool BaselinePending { get; set; }

		public long TodayRuntimeSeconds { get; set; }

		public long TotalRuntimeSeconds { get; set; }

		public long LastSessionRuntimeSeconds { get; set; }

		public string RuntimeSessionId { get; set; } = "";

		public DateTimeOffset? RuntimeLastObservedAt { get; set; }

		public DateTimeOffset? CurrentSessionStartedAt { get; set; }

		public string LastCompletedRuntimeSessionId { get; set; } = "";

		public List<AccountProgressDayRecord>? DailyHistory { get; set; } = new List<AccountProgressDayRecord>();

		public List<AccountQuestProgress>? Quests { get; set; } = new List<AccountQuestProgress>();

		public DateTimeOffset QuestsLastUpdatedAt { get; set; }
	}

	private sealed class AccountProgressDayRecord
	{
		public DateOnly Date { get; set; }

		public long ExperienceGained { get; set; }

		public long GoldGained { get; set; }

		public long RuntimeSeconds { get; set; }
	}

	private const int CurrentSchemaVersion = 5;

	private const int MaximumHistoryDays = 180;

	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
	{
		WriteIndented = true,
		PropertyNameCaseInsensitive = true
	};

	private readonly object _sync = new object();

	private readonly string _path;

	public static string DefaultPath { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HsAuto", "account-details-cache.json");

	public AccountProgressCacheStore(string? path = null)
	{
		_path = Path.GetFullPath(string.IsNullOrWhiteSpace(path) ? DefaultPath : path);
	}

	public AccountProgressSummary? Load(string accountId, DateTimeOffset now)
	{
		if (string.IsNullOrWhiteSpace(accountId))
		{
			return null;
		}
		lock (_sync)
		{
			AccountProgressCacheDocument document = ReadDocument();
			AccountProgressCacheEntry accountProgressCacheEntry = FindEntry(document, accountId);
			if (accountProgressCacheEntry == null)
			{
				return null;
			}
			if (NormalizeDate(accountProgressCacheEntry, DateOnly.FromDateTime(now.LocalDateTime)))
			{
				WriteDocument(document);
			}
			return ToSummary(accountProgressCacheEntry);
		}
	}

	public AccountProgressSummary SaveExpansionCollection(string accountId, ExpansionCollectionProgress progress)
	{
		lock (_sync)
		{
			AccountProgressCacheDocument document = ReadDocument();
			AccountProgressCacheEntry orCreateEntry = GetOrCreateEntry(document, accountId, DateTimeOffset.Now);
			if (orCreateEntry.ExpansionCollection == null || orCreateEntry.ExpansionCollection.UpdatedAtUtc < progress.UpdatedAtUtc)
			{
				orCreateEntry.ExpansionCollection = progress;
				WriteDocument(document);
			}
			return ToSummary(orCreateEntry);
		}
	}

	public string? LoadLastSelectedAccountId()
	{
		lock (_sync)
		{
			string lastSelectedAccountId = ReadDocument().LastSelectedAccountId;
			return string.IsNullOrWhiteSpace(lastSelectedAccountId) ? null : lastSelectedAccountId.Trim();
		}
	}

	public AccountProgressSummary? ResetExperienceAverage(string accountId, DateTimeOffset now)
	{
		if (string.IsNullOrWhiteSpace(accountId))
		{
			return null;
		}
		lock (_sync)
		{
			AccountProgressCacheDocument document = ReadDocument();
			AccountProgressCacheEntry accountProgressCacheEntry = FindEntry(document, accountId);
			if (accountProgressCacheEntry == null)
			{
				return null;
			}
			NormalizeDate(accountProgressCacheEntry, DateOnly.FromDateTime(now.LocalDateTime));
			accountProgressCacheEntry.ExperienceAverageStartDate = accountProgressCacheEntry.ActiveDate;
			accountProgressCacheEntry.ExperienceAverageStartDayBaseline = accountProgressCacheEntry.TodayExperienceGained;
			WriteDocument(document);
			return ToSummary(accountProgressCacheEntry);
		}
	}

	public void RestoreBackup(string accountId, AccountProgressSummary summary, DateTimeOffset now)
	{
		if (string.IsNullOrWhiteSpace(accountId))
		{
			throw new ArgumentException("Account id is required.", "accountId");
		}
		lock (_sync)
		{
			AccountProgressCacheDocument accountProgressCacheDocument = ReadDocument();
			AccountProgressCacheEntry accountProgressCacheEntry = FindEntry(accountProgressCacheDocument, accountId);
			if (accountProgressCacheEntry == null || !(accountProgressCacheEntry.LastOnlineAt > summary.LastOnlineAt))
			{
				AccountProgressCacheEntry accountProgressCacheEntry2 = JsonSerializer.Deserialize<AccountProgressCacheEntry>(JsonSerializer.Serialize(summary, JsonOptions), JsonOptions);
				accountProgressCacheEntry2.AccountId = accountId;
				if (accountProgressCacheEntry?.UndergroundArenaUnlocked ?? false)
				{
					accountProgressCacheEntry2.UndergroundArenaUnlocked = true;
				}
				accountProgressCacheEntry2.HasSample = summary.LastOnlineAt != default(DateTimeOffset);
				accountProgressCacheEntry2.BaselinePending = true;
				accountProgressCacheEntry2.LastObservedGold = summary.Gold;
				accountProgressCacheEntry2.LastObservedTotalExperience = summary.TotalExperience;
				accountProgressCacheEntry2.DailyHistory = accountProgressCacheEntry?.DailyHistory ?? new List<AccountProgressDayRecord>();
				NormalizeDate(accountProgressCacheEntry2, DateOnly.FromDateTime(now.LocalDateTime));
				if (accountProgressCacheEntry != null)
				{
					accountProgressCacheDocument.Entries.Remove(accountProgressCacheEntry);
				}
				accountProgressCacheDocument.Entries.Add(accountProgressCacheEntry2);
				WriteDocument(accountProgressCacheDocument);
			}
		}
	}

	public void SaveLastSelectedAccountId(string accountId)
	{
		if (string.IsNullOrWhiteSpace(accountId))
		{
			return;
		}
		lock (_sync)
		{
			AccountProgressCacheDocument accountProgressCacheDocument = ReadDocument();
			string text = accountId.Trim();
			if (!string.Equals(accountProgressCacheDocument.LastSelectedAccountId, text, StringComparison.Ordinal))
			{
				accountProgressCacheDocument.LastSelectedAccountId = text;
				WriteDocument(accountProgressCacheDocument);
			}
		}
	}

	public AccountProgressSummary Merge(string accountId, HearthstoneAccountDetailsSnapshot snapshot, DateTimeOffset now)
	{
		if (string.IsNullOrWhiteSpace(accountId))
		{
			throw new ArgumentException("Account id is required.", "accountId");
		}
		if (!snapshot.Ready)
		{
			throw new ArgumentException("Only ready account-detail snapshots can be cached.", "snapshot");
		}
		lock (_sync)
		{
			AccountProgressCacheDocument document = ReadDocument();
			AccountProgressCacheEntry orCreateEntry = GetOrCreateEntry(document, accountId, now);
			NormalizeDate(orCreateEntry, DateOnly.FromDateTime(now.LocalDateTime));
			bool flag = orCreateEntry.HasSample && (orCreateEntry.TrackId != snapshot.TrackId || orCreateEntry.Season != snapshot.Season);
			int num;
			if (orCreateEntry.HasSample)
			{
				num = (orCreateEntry.BaselinePending ? 1 : 0);
				if (num == 0 && !flag && snapshot.TotalExperience > orCreateEntry.LastObservedTotalExperience)
				{
					orCreateEntry.TodayExperienceGained += snapshot.TotalExperience - orCreateEntry.LastObservedTotalExperience;
				}
			}
			else
			{
				num = 1;
			}
			if (num == 0 && snapshot.Gold > orCreateEntry.LastObservedGold)
			{
				orCreateEntry.TodayGoldGained += snapshot.Gold - orCreateEntry.LastObservedGold;
			}
			if (flag || !orCreateEntry.HasSample || snapshot.TotalExperience >= orCreateEntry.LastObservedTotalExperience)
			{
				orCreateEntry.LastObservedTotalExperience = snapshot.TotalExperience;
				orCreateEntry.TotalExperience = snapshot.TotalExperience;
			}
			orCreateEntry.LastObservedGold = snapshot.Gold;
			orCreateEntry.TrackId = snapshot.TrackId;
			orCreateEntry.TrackName = snapshot.TrackName;
			orCreateEntry.TrackEndDate = snapshot.TrackEndDate;
			orCreateEntry.Season = snapshot.Season;
			orCreateEntry.CurrentLevel = snapshot.CurrentLevel;
			if (!string.IsNullOrWhiteSpace(snapshot.BattleTag))
			{
				orCreateEntry.BattleTag = snapshot.BattleTag;
			}
			orCreateEntry.CurrentLevelExperience = snapshot.CurrentLevelExperience;
			orCreateEntry.NextLevelExperience = snapshot.NextLevelExperience;
			orCreateEntry.MaximumExperience = snapshot.MaximumExperience;
			orCreateEntry.LevelSoftCap = snapshot.LevelSoftCap;
			orCreateEntry.LevelHardCap = snapshot.LevelHardCap;
			orCreateEntry.Gold = snapshot.Gold;
			if (snapshot.DustAvailable)
			{
				orCreateEntry.DustAvailable = true;
				orCreateEntry.SpendableDust = snapshot.SpendableDust;
				orCreateEntry.MassDisenchantDust = snapshot.MassDisenchantDust;
				orCreateEntry.TotalDust = snapshot.TotalDust;
			}
			if (snapshot.ArenaTicketsAvailable)
			{
				orCreateEntry.ArenaTicketsAvailable = true;
				orCreateEntry.ArenaTickets = snapshot.ArenaTickets;
			}
			orCreateEntry.CardPackCount = snapshot.CardPackCount ?? orCreateEntry.CardPackCount;
			orCreateEntry.UndergroundArenaUnlocked = ((orCreateEntry.UndergroundArenaUnlocked ?? false) ? new bool?(true) : (snapshot.UndergroundArenaUnlocked ?? orCreateEntry.UndergroundArenaUnlocked));
			if (snapshot.RankedPlayAvailable)
			{
				orCreateEntry.StandardRank = snapshot.StandardRank;
				orCreateEntry.WildRank = snapshot.WildRank;
			}
			if (snapshot.BattlegroundsRatingAvailable)
			{
				orCreateEntry.BattlegroundsRatingAvailable = true;
				orCreateEntry.BattlegroundsRating = snapshot.BattlegroundsRating;
			}
			orCreateEntry.LastOnlineAt = now;
			orCreateEntry.HasSample = true;
			orCreateEntry.BaselinePending = false;
			if (snapshot.QuestsReady)
			{
				orCreateEntry.Quests = snapshot.Quests.Select((HearthstoneAccountQuestSnapshot quest) => new AccountQuestProgress(quest.QuestId, quest.PoolType, quest.Name, quest.Description, quest.Progress, quest.Quota, quest.RewardTrackExperience, quest.IsChainQuest)).ToList();
				orCreateEntry.QuestsLastUpdatedAt = now;
			}
			WriteDocument(document);
			return ToSummary(orCreateEntry);
		}
	}

	public AccountProgressSummary ObserveRuntime(string accountId, string sessionId, DateTimeOffset startedAt, DateTimeOffset now)
	{
		return UpdateRuntime(accountId, sessionId, startedAt, now, complete: false);
	}

	public AccountProgressSummary CompleteRuntime(string accountId, string sessionId, DateTimeOffset startedAt, DateTimeOffset now)
	{
		return UpdateRuntime(accountId, sessionId, startedAt, now, complete: true);
	}

	public static long? EstimateDaysToMaximum(AccountProgressSummary summary)
	{
		long num = Math.Max(0L, summary.MaximumExperience - summary.TotalExperience);
		if (num == 0L)
		{
			return 0L;
		}
		if (!(summary.AverageDailyExperience > 0.0))
		{
			return null;
		}
		return (long)Math.Ceiling((double)num / summary.AverageDailyExperience);
	}

	private AccountProgressSummary UpdateRuntime(string accountId, string sessionId, DateTimeOffset startedAt, DateTimeOffset now, bool complete)
	{
		if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(sessionId))
		{
			throw new ArgumentException("Account id and session id are required.");
		}
		lock (_sync)
		{
			AccountProgressCacheDocument document = ReadDocument();
			AccountProgressCacheEntry orCreateEntry = GetOrCreateEntry(document, accountId, now);
			bool flag = NormalizeDate(orCreateEntry, DateOnly.FromDateTime(now.LocalDateTime));
			string text = sessionId.Trim();
			if (string.Equals(orCreateEntry.LastCompletedRuntimeSessionId, text, StringComparison.Ordinal))
			{
				if (flag)
				{
					WriteDocument(document);
				}
				return ToSummary(orCreateEntry);
			}
			DateTimeOffset dateTimeOffset = ((string.Equals(orCreateEntry.RuntimeSessionId, text, StringComparison.Ordinal) && orCreateEntry.RuntimeLastObservedAt.HasValue) ? orCreateEntry.RuntimeLastObservedAt.Value : startedAt);
			if (dateTimeOffset < startedAt)
			{
				dateTimeOffset = startedAt;
			}
			if (now > dateTimeOffset)
			{
				AddRuntimeSpan(orCreateEntry, dateTimeOffset, now);
			}
			orCreateEntry.RuntimeSessionId = text;
			orCreateEntry.RuntimeLastObservedAt = now;
			orCreateEntry.CurrentSessionStartedAt = startedAt;
			if (complete)
			{
				orCreateEntry.LastSessionRuntimeSeconds = Math.Max(0L, (long)Math.Round((now - startedAt).TotalSeconds, MidpointRounding.AwayFromZero));
				orCreateEntry.RuntimeSessionId = "";
				orCreateEntry.RuntimeLastObservedAt = null;
				orCreateEntry.CurrentSessionStartedAt = null;
				orCreateEntry.LastCompletedRuntimeSessionId = text;
			}
			WriteDocument(document);
			return ToSummary(orCreateEntry);
		}
	}

	private static void AddRuntimeSpan(AccountProgressCacheEntry entry, DateTimeOffset from, DateTimeOffset to)
	{
		DateTimeOffset dateTimeOffset = from;
		while (dateTimeOffset < to)
		{
			DateTimeOffset dateTimeOffset2 = new DateTimeOffset(dateTimeOffset.LocalDateTime.Date.AddDays(1.0), dateTimeOffset.Offset);
			DateTimeOffset dateTimeOffset3 = ((dateTimeOffset2 < to) ? dateTimeOffset2 : to);
			long num = Math.Max(0L, (long)Math.Round((dateTimeOffset3 - dateTimeOffset).TotalSeconds, MidpointRounding.AwayFromZero));
			DateOnly dateOnly = DateOnly.FromDateTime(dateTimeOffset.LocalDateTime);
			if (dateOnly == entry.ActiveDate)
			{
				entry.TodayRuntimeSeconds += num;
			}
			else
			{
				UpsertDailyHistory(entry, dateOnly, 0L, 0L, num);
			}
			entry.TotalRuntimeSeconds += num;
			dateTimeOffset = dateTimeOffset3;
		}
	}

	private static AccountProgressCacheEntry GetOrCreateEntry(AccountProgressCacheDocument document, string accountId, DateTimeOffset now)
	{
		string accountId2 = accountId.Trim();
		AccountProgressCacheEntry accountProgressCacheEntry = FindEntry(document, accountId2);
		if (accountProgressCacheEntry != null)
		{
			return accountProgressCacheEntry;
		}
		accountProgressCacheEntry = new AccountProgressCacheEntry
		{
			AccountId = accountId2,
			ActiveDate = DateOnly.FromDateTime(now.LocalDateTime),
			BaselinePending = true
		};
		document.Entries.Add(accountProgressCacheEntry);
		return accountProgressCacheEntry;
	}

	private static AccountProgressCacheEntry? FindEntry(AccountProgressCacheDocument document, string accountId)
	{
		return document.Entries.FirstOrDefault((AccountProgressCacheEntry entry) => string.Equals(entry.AccountId, accountId.Trim(), StringComparison.Ordinal));
	}

	private static bool NormalizeDate(AccountProgressCacheEntry entry, DateOnly today)
	{
		AccountProgressCacheEntry accountProgressCacheEntry = entry;
		if (accountProgressCacheEntry.DailyHistory == null)
		{
			List<AccountProgressDayRecord> list = (accountProgressCacheEntry.DailyHistory = new List<AccountProgressDayRecord>());
		}
		accountProgressCacheEntry = entry;
		if (accountProgressCacheEntry.Quests == null)
		{
			List<AccountQuestProgress> list3 = (accountProgressCacheEntry.Quests = new List<AccountQuestProgress>());
		}
		if (entry.ActiveDate == default(DateOnly))
		{
			entry.ActiveDate = today;
			entry.BaselinePending = true;
			return true;
		}
		if (entry.ActiveDate == today)
		{
			return false;
		}
		UpsertDailyHistory(entry, entry.ActiveDate, entry.TodayExperienceGained, entry.TodayGoldGained, entry.TodayRuntimeSeconds);
		if (entry.ActiveDate == today.AddDays(-1))
		{
			entry.YesterdayDate = entry.ActiveDate;
			entry.YesterdayExperienceGained = entry.TodayExperienceGained;
		}
		else
		{
			entry.YesterdayDate = null;
			entry.YesterdayExperienceGained = null;
		}
		entry.ActiveDate = today;
		entry.TodayExperienceGained = 0L;
		entry.TodayGoldGained = 0L;
		entry.TodayRuntimeSeconds = 0L;
		entry.BaselinePending = true;
		return true;
	}

	private static void UpsertDailyHistory(AccountProgressCacheEntry entry, DateOnly date, long experienceGained = 0L, long goldGained = 0L, long runtimeSeconds = 0L)
	{
		if (!(date == default(DateOnly)))
		{
			if (entry.DailyHistory == null)
			{
				List<AccountProgressDayRecord> list = (entry.DailyHistory = new List<AccountProgressDayRecord>());
			}
			AccountProgressDayRecord accountProgressDayRecord = entry.DailyHistory.FirstOrDefault((AccountProgressDayRecord item) => item.Date == date);
			if (accountProgressDayRecord == null)
			{
				accountProgressDayRecord = new AccountProgressDayRecord
				{
					Date = date
				};
				entry.DailyHistory.Add(accountProgressDayRecord);
			}
			accountProgressDayRecord.ExperienceGained = Math.Max(accountProgressDayRecord.ExperienceGained, experienceGained);
			accountProgressDayRecord.GoldGained = Math.Max(accountProgressDayRecord.GoldGained, goldGained);
			accountProgressDayRecord.RuntimeSeconds += Math.Max(0L, runtimeSeconds);
			entry.DailyHistory = (from item in entry.DailyHistory.OrderByDescending((AccountProgressDayRecord item) => item.Date).Take(180)
				orderby item.Date
				select item).ToList();
		}
	}

	private AccountProgressCacheDocument ReadDocument()
	{
		AccountProgressCacheDocument accountProgressCacheDocument = TryReadDocument(_path);
		if (accountProgressCacheDocument == null)
		{
			accountProgressCacheDocument = TryReadDocument(_path + ".bak");
			if (accountProgressCacheDocument != null)
			{
				try
				{
					Directory.CreateDirectory(Path.GetDirectoryName(_path));
					File.Copy(_path + ".bak", _path, overwrite: true);
				}
				catch (Exception ex) when (!HsAuto.Core.Monitoring.MemoryFailure.Is(ex))
				{
				}
			}
		}
		if (accountProgressCacheDocument == null)
		{
			accountProgressCacheDocument = new AccountProgressCacheDocument();
		}
		MigrateDocument(accountProgressCacheDocument);
		return accountProgressCacheDocument;
	}

	private static AccountProgressCacheDocument? TryReadDocument(string path)
	{
		try
		{
			if (!File.Exists(path))
			{
				return null;
			}
			AccountProgressCacheDocument accountProgressCacheDocument = JsonSerializer.Deserialize<AccountProgressCacheDocument>(File.ReadAllText(path), JsonOptions);
			object result;
			if (accountProgressCacheDocument != null)
			{
				int schemaVersion = accountProgressCacheDocument.SchemaVersion;
				if (schemaVersion >= 1 && schemaVersion <= 5 && accountProgressCacheDocument.Entries != null)
				{
					result = accountProgressCacheDocument;
					goto IL_003b;
				}
			}
			result = null;
			goto IL_003b;
			IL_003b:
			return (AccountProgressCacheDocument?)result;
		}
		catch (Exception ex) when (!(ex is OperationCanceledException) && !HsAuto.Core.Monitoring.MemoryFailure.Is(ex))
		{
			return null;
		}
	}

	private static void MigrateDocument(AccountProgressCacheDocument document)
	{
		foreach (AccountProgressCacheEntry entry in document.Entries)
		{
			AccountProgressCacheEntry accountProgressCacheEntry = entry;
			if (accountProgressCacheEntry.DailyHistory == null)
			{
				List<AccountProgressDayRecord> list = (accountProgressCacheEntry.DailyHistory = new List<AccountProgressDayRecord>());
			}
			accountProgressCacheEntry = entry;
			if (accountProgressCacheEntry.Quests == null)
			{
				List<AccountQuestProgress> list3 = (accountProgressCacheEntry.Quests = new List<AccountQuestProgress>());
			}
			if (document.SchemaVersion == 1 && entry.YesterdayDate.HasValue && entry.YesterdayExperienceGained.HasValue)
			{
				UpsertDailyHistory(entry, entry.YesterdayDate.Value, entry.YesterdayExperienceGained.Value, 0L, 0L);
			}
		}
		document.SchemaVersion = 5;
	}

	private void WriteDocument(AccountProgressCacheDocument document)
	{
		document.SchemaVersion = 5;
		Directory.CreateDirectory(Path.GetDirectoryName(_path) ?? throw new InvalidOperationException("Account-detail cache directory is unavailable."));
		string text = _path + ".tmp";
		try
		{
			File.WriteAllText(text, JsonSerializer.Serialize(document, JsonOptions));
			File.Move(text, _path, overwrite: true);
			try
			{
				File.Copy(_path, _path + ".bak", overwrite: true);
			}
			catch (Exception ex) when (!HsAuto.Core.Monitoring.MemoryFailure.Is(ex))
			{
			}
		}
		finally
		{
			if (File.Exists(text))
			{
				File.Delete(text);
			}
		}
	}

	private static AccountProgressSummary ToSummary(AccountProgressCacheEntry entry)
	{
		AccountProgressDayRecord[] array = (from item in entry.DailyHistory ?? new List<AccountProgressDayRecord>()
			where item.Date < entry.ActiveDate
			group item by item.Date into @group
			select new AccountProgressDayRecord
			{
				Date = @group.Key,
				ExperienceGained = @group.Max((AccountProgressDayRecord item) => item.ExperienceGained),
				GoldGained = @group.Max((AccountProgressDayRecord item) => item.GoldGained),
				RuntimeSeconds = @group.Sum((AccountProgressDayRecord item) => item.RuntimeSeconds)
			}).ToArray();
		int num = array.Length;
		AccountProgressDayRecord[] array2 = array.Where((AccountProgressDayRecord item) => !entry.ExperienceAverageStartDate.HasValue || item.Date >= entry.ExperienceAverageStartDate.Value).ToArray();
		double averageDailyExperience = ((array2.Length != 0) ? ((double)array2.Sum((AccountProgressDayRecord item) =>
		{
			long val = 0L;
			long experienceGained = item.ExperienceGained;
			DateOnly date = item.Date;
			DateOnly? experienceAverageStartDate = entry.ExperienceAverageStartDate;
			return Math.Max(val, experienceGained - ((date == experienceAverageStartDate) ? entry.ExperienceAverageStartDayBaseline : 0));
		}) / (double)array2.Length) : 0.0);
		double averageDailyRuntimeSeconds = ((num > 0) ? ((double)array.Sum((AccountProgressDayRecord item) => item.RuntimeSeconds) / (double)num) : 0.0);
		return new AccountProgressSummary(entry.AccountId, entry.TrackId, entry.TrackName, entry.Season, entry.CurrentLevel, entry.CurrentLevelExperience, entry.NextLevelExperience, entry.TotalExperience, entry.MaximumExperience, entry.LevelSoftCap, entry.LevelHardCap, entry.Gold, entry.ActiveDate, entry.TodayExperienceGained, entry.TodayGoldGained, entry.YesterdayDate, entry.YesterdayExperienceGained, entry.LastOnlineAt, entry.TodayRuntimeSeconds, entry.TotalRuntimeSeconds, entry.LastSessionRuntimeSeconds, averageDailyRuntimeSeconds, averageDailyExperience, num, (entry.Quests ?? new List<AccountQuestProgress>()).ToArray(), entry.QuestsLastUpdatedAt)
		{
			ExperienceTrackedDayCount = array2.Length,
			ExperienceAverageStartDate = entry.ExperienceAverageStartDate,
			ExperienceAverageStartDayBaseline = entry.ExperienceAverageStartDayBaseline,
			DustAvailable = entry.DustAvailable,
			TrackEndDate = entry.TrackEndDate,
			BattleTag = entry.BattleTag,
			SpendableDust = entry.SpendableDust,
			MassDisenchantDust = entry.MassDisenchantDust,
			TotalDust = entry.TotalDust,
			ArenaTicketsAvailable = entry.ArenaTicketsAvailable,
			ArenaTickets = entry.ArenaTickets,
			CardPackCount = entry.CardPackCount,
			ExpansionCollection = entry.ExpansionCollection,
			UndergroundArenaUnlocked = entry.UndergroundArenaUnlocked,
			StandardRank = (entry.StandardRank ?? HearthstoneConstructedRankSnapshot.Unavailable("Standard")),
			WildRank = (entry.WildRank ?? HearthstoneConstructedRankSnapshot.Unavailable("Wild")),
			BattlegroundsRatingAvailable = entry.BattlegroundsRatingAvailable,
			BattlegroundsRating = entry.BattlegroundsRating
		};
	}
}
