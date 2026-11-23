using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using HsAuto.Core.Maintenance;

namespace HsAuto.Core.Statistics;

public sealed class MatchHistoryStore
{
	private sealed class MatchHistoryDocument
	{
		public int SchemaVersion { get; set; } = 1;

		public List<MatchHistoryEntry> Entries { get; set; } = new List<MatchHistoryEntry>();
	}

	private const int CurrentSchemaVersion = 1;

	private static readonly ConcurrentDictionary<string, object> FileLocks = new ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase);

	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
	{
		PropertyNameCaseInsensitive = true,
		WriteIndented = true
	};

	private readonly object _fileLock;

	public static string DefaultPath => ApplicationStoragePaths.GetPackageDataPath("match-history.json");

	public static string LegacyDefaultPath { get; } = System.IO.Path.Combine(ApplicationStoragePaths.LegacyLocalDataDirectory, "match-history.json");

	public string Path { get; }

	public string BackupPath => Path + ".bak";

	public MatchHistoryStore(string path)
	{
		if (string.IsNullOrWhiteSpace(path))
		{
			throw new ArgumentException("战绩数据库路径不能为空。", "path");
		}
		Path = System.IO.Path.GetFullPath(path);
		if (string.Equals(Path, DefaultPath, StringComparison.OrdinalIgnoreCase))
		{
			ApplicationStoragePaths.MigrateFileIfNeeded(LegacyDefaultPath, Path);
			ApplicationStoragePaths.MigrateFileIfNeeded(LegacyDefaultPath + ".bak", Path + ".bak");
		}
		_fileLock = FileLocks.GetOrAdd(Path, (string _) => new object());
	}

	public IReadOnlyList<MatchHistoryEntry> Query(string accountId, MatchHistoryMode mode, DateTimeOffset? fromInclusive = null, DateTimeOffset? toExclusive = null)
	{
		return Query(accountId, new _003C_003Ez__ReadOnlySingleElementList<MatchHistoryMode>(mode), fromInclusive, toExclusive);
	}

	public IReadOnlyList<MatchHistoryEntry> Query(string accountId, IReadOnlyCollection<MatchHistoryMode> modes, DateTimeOffset? fromInclusive = null, DateTimeOffset? toExclusive = null)
	{
		ArgumentNullException.ThrowIfNull(modes, "modes");
		if (modes.Count == 0)
		{
			return Array.Empty<MatchHistoryEntry>();
		}
		HashSet<MatchHistoryMode> selectedModes = modes.ToHashSet();
		lock (_fileLock)
		{
			return (from entry in LoadDocument().Entries
				where string.Equals(entry.AccountId, accountId, StringComparison.Ordinal)
				where selectedModes.Contains(entry.Mode)
				where !fromInclusive.HasValue || entry.CompletedAt >= fromInclusive.Value
				where !toExclusive.HasValue || entry.CompletedAt < toExclusive.Value
				orderby entry.CompletedAt descending
				select entry).ToArray();
		}
	}

	public IReadOnlyList<MatchHistoryEntry> ReadAll()
	{
		lock (_fileLock)
		{
			return LoadDocument().Entries.OrderByDescending((MatchHistoryEntry entry) => entry.CompletedAt).ToArray();
		}
	}

	public bool Append(MatchHistoryEntry entry)
	{
		ArgumentNullException.ThrowIfNull(entry, "entry");
		Validate(entry);
		lock (_fileLock)
		{
			MatchHistoryDocument matchHistoryDocument = LoadDocument();
			int num = matchHistoryDocument.Entries.FindIndex((MatchHistoryEntry existing) => string.Equals(existing.Id, entry.Id, StringComparison.Ordinal) || (!string.IsNullOrWhiteSpace(entry.MatchKey) && string.Equals(existing.AccountId, entry.AccountId, StringComparison.Ordinal) && existing.Mode == entry.Mode && string.Equals(existing.MatchKey, entry.MatchKey, StringComparison.Ordinal) && (existing.StartedAt == entry.StartedAt || (entry.IsArenaRound && !string.IsNullOrEmpty(entry.ArenaRunId) && existing.ArenaRunId == entry.ArenaRunId))));
			if (num >= 0)
			{
				MatchHistoryEntry matchHistoryEntry = matchHistoryDocument.Entries[num];
				if (!matchHistoryEntry.ExperienceGained.HasValue)
				{
					long? experienceGained = entry.ExperienceGained;
					if (experienceGained.HasValue && experienceGained.GetValueOrDefault() >= 0)
					{
						matchHistoryDocument.Entries[num] = matchHistoryEntry with
						{
							ExperienceGained = entry.ExperienceGained
						};
						AggregateArenaRounds(matchHistoryDocument, entry);
						SaveDocument(matchHistoryDocument);
						return true;
					}
				}
				return false;
			}
			matchHistoryDocument.Entries.Add(entry);
			AggregateArenaRounds(matchHistoryDocument, entry);
			SaveDocument(matchHistoryDocument);
			return true;
		}
	}

	public int Clear(string accountId, MatchHistoryMode? mode = null)
	{
		if (string.IsNullOrWhiteSpace(accountId))
		{
			return 0;
		}
		lock (_fileLock)
		{
			MatchHistoryDocument matchHistoryDocument = LoadDocument();
			int num = matchHistoryDocument.Entries.RemoveAll((MatchHistoryEntry entry) => string.Equals(entry.AccountId, accountId, StringComparison.Ordinal) && (!mode.HasValue || entry.Mode == mode.Value));
			if (num > 0)
			{
				SaveDocument(matchHistoryDocument);
			}
			return num;
		}
	}

	public int Clear(string accountId, IReadOnlyCollection<MatchHistoryMode> modes)
	{
		ArgumentNullException.ThrowIfNull(modes, "modes");
		if (string.IsNullOrWhiteSpace(accountId) || modes.Count == 0)
		{
			return 0;
		}
		HashSet<MatchHistoryMode> selectedModes = modes.ToHashSet();
		lock (_fileLock)
		{
			MatchHistoryDocument matchHistoryDocument = LoadDocument();
			int num = matchHistoryDocument.Entries.RemoveAll((MatchHistoryEntry entry) => string.Equals(entry.AccountId, accountId, StringComparison.Ordinal) && selectedModes.Contains(entry.Mode));
			if (num > 0)
			{
				SaveDocument(matchHistoryDocument);
			}
			return num;
		}
	}

	public int ClearAll()
	{
		lock (_fileLock)
		{
			MatchHistoryDocument matchHistoryDocument = LoadDocument();
			int count = matchHistoryDocument.Entries.Count;
			if (count == 0)
			{
				return 0;
			}
			matchHistoryDocument.Entries.Clear();
			SaveDocument(matchHistoryDocument);
			File.Copy(Path, BackupPath, overwrite: true);
			return count;
		}
	}

	public int ClearWhere(Func<MatchHistoryEntry, bool> predicate)
	{
		ArgumentNullException.ThrowIfNull(predicate, "predicate");
		lock (_fileLock)
		{
			MatchHistoryDocument matchHistoryDocument = LoadDocument();
			int num = matchHistoryDocument.Entries.RemoveAll((MatchHistoryEntry entry) => predicate(entry));
			if (num > 0)
			{
				SaveDocument(matchHistoryDocument);
			}
			return num;
		}
	}

	private MatchHistoryDocument LoadDocument()
	{
		if (TryLoad(Path, out MatchHistoryDocument document))
		{
			return document;
		}
		if (TryLoad(BackupPath, out document))
		{
			return document;
		}
		return new MatchHistoryDocument();
	}

	private static void AggregateArenaRounds(MatchHistoryDocument document, MatchHistoryEntry changed)
	{
		if (changed.Mode != MatchHistoryMode.Arena || string.IsNullOrEmpty(changed.ArenaRunId))
		{
			return;
		}
		MatchHistoryEntry[] array = document.Entries.Where((MatchHistoryEntry e) => e.AccountId == changed.AccountId && e.Mode == MatchHistoryMode.Arena && e.ArenaVariant == changed.ArenaVariant && e.ArenaRunId == changed.ArenaRunId && !e.IsArenaRound).ToArray();
		for (int num = 0; num < document.Entries.Count; num++)
		{
			MatchHistoryEntry matchHistoryEntry = document.Entries[num];
			if (matchHistoryEntry.IsArenaRound && !(matchHistoryEntry.AccountId != changed.AccountId) && matchHistoryEntry.ArenaVariant == changed.ArenaVariant && !(matchHistoryEntry.ArenaRunId != changed.ArenaRunId))
			{
				bool flag = array.Length != 0 && array.Length >= matchHistoryEntry.ArenaWins + Math.Max(0, matchHistoryEntry.ArenaLosses);
				document.Entries[num] = matchHistoryEntry with
				{
					LocalClass = (array.LastOrDefault((MatchHistoryEntry e) => !string.IsNullOrWhiteSpace(e.LocalClass))?.LocalClass ?? matchHistoryEntry.LocalClass),
					PlayedSeconds = ((flag && array.All((MatchHistoryEntry e) => e.DurationSeconds.HasValue)) ? new double?(array.Sum((MatchHistoryEntry e) => e.DurationSeconds.Value)) : ((double?)null)),
					ExperienceGained = ((flag && array.All((MatchHistoryEntry e) => e.ExperienceGained.HasValue)) ? new long?(array.Sum((MatchHistoryEntry e) => e.ExperienceGained.Value)) : ((long?)null))
				};
			}
		}
	}

	private static bool TryLoad(string path, out MatchHistoryDocument document)
	{
		document = new MatchHistoryDocument();
		if (!File.Exists(path))
		{
			return false;
		}
		try
		{
			MatchHistoryDocument matchHistoryDocument = JsonSerializer.Deserialize<MatchHistoryDocument>(File.ReadAllText(path), JsonOptions);
			if (matchHistoryDocument == null || matchHistoryDocument.SchemaVersion <= 0 || matchHistoryDocument.Entries == null)
			{
				return false;
			}
			document = matchHistoryDocument;
			return true;
		}
		catch
		{
			return false;
		}
	}

	private void SaveDocument(MatchHistoryDocument document)
	{
		document.SchemaVersion = 1;
		string? directoryName = System.IO.Path.GetDirectoryName(Path);
		Directory.CreateDirectory(directoryName);
		string text = System.IO.Path.Combine(directoryName, $".{System.IO.Path.GetFileName(Path)}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
		try
		{
			string value = JsonSerializer.Serialize(document, JsonOptions);
			using (FileStream fileStream = new FileStream(text, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
			{
				using StreamWriter streamWriter = new StreamWriter(fileStream);
				streamWriter.Write(value);
				streamWriter.Flush();
				fileStream.Flush(flushToDisk: true);
			}
			if (File.Exists(Path))
			{
				try
				{
					File.Replace(text, Path, BackupPath, ignoreMetadataErrors: true);
					return;
				}
				catch (PlatformNotSupportedException)
				{
					File.Copy(Path, BackupPath, overwrite: true);
				}
				catch (IOException)
				{
					File.Copy(Path, BackupPath, overwrite: true);
				}
			}
			File.Move(text, Path, overwrite: true);
		}
		finally
		{
			if (File.Exists(text))
			{
				File.Delete(text);
			}
		}
	}

	private static void Validate(MatchHistoryEntry entry)
	{
		if (string.IsNullOrWhiteSpace(entry.Id) || string.IsNullOrWhiteSpace(entry.AccountId))
		{
			throw new InvalidOperationException("战绩必须包含记录 ID 和账号 ID。");
		}
		if (entry.CompletedAt == default(DateTimeOffset))
		{
			throw new InvalidOperationException("战绩必须包含结算时间。");
		}
	}
}
