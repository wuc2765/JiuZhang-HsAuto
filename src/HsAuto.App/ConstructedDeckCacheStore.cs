using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using HsAuto.Core.Maintenance;
using HsAuto.Core.Models;

namespace HsAuto.App;

public sealed class ConstructedDeckCacheStore
{
	private sealed class ConstructedDeckCacheDocument
	{
		public int SchemaVersion { get; set; } = 1;

		public List<ConstructedDeckCacheEntry> Entries { get; set; } = new List<ConstructedDeckCacheEntry>();
	}

	private sealed class ConstructedDeckCacheEntry
	{
		public string AccountId { get; set; } = "";

		public ConstructedFormat Format { get; set; }

		public List<string> DeckNames { get; set; } = new List<string>();

		public DateTimeOffset UpdatedAtUtc { get; set; }
	}

	private const int CurrentSchemaVersion = 1;

	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
	{
		WriteIndented = true,
		PropertyNameCaseInsensitive = true
	};

	private readonly object _sync = new object();

	private readonly string _path;

	public static string DefaultPath { get; } = ResolveDefaultPath();

	public ConstructedDeckCacheStore(string path)
	{
		if (string.IsNullOrWhiteSpace(path))
		{
			throw new ArgumentException("A cache path is required.", "path");
		}
		_path = Path.GetFullPath(path);
	}

	private static string ResolveDefaultPath()
	{
		string text = Path.Combine(ApplicationStoragePaths.LegacyLocalDataDirectory, "constructed-decks.json");
		if (File.Exists(text))
		{
			return text;
		}
		string[] array = new string[2]
		{
			ApplicationStoragePaths.GetPackageDataPath("cache", "constructed-decks-cache.json"),
			Path.Combine(ApplicationStoragePaths.LegacyLocalDataDirectory, "constructed-decks-cache.json")
		}.Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).ToArray();
		if (array.Length != 0)
		{
			ApplicationStoragePaths.MigrateFileIfNeeded(array[0], text);
		}
		return text;
	}

	public IReadOnlyList<string> Load(string accountId, ConstructedFormat format)
	{
		if (string.IsNullOrWhiteSpace(accountId))
		{
			return Array.Empty<string>();
		}
		lock (_sync)
		{
			List<string> list = ReadDocument().Entries.FirstOrDefault((ConstructedDeckCacheEntry candidate) => string.Equals(candidate.AccountId, accountId.Trim(), StringComparison.Ordinal) && candidate.Format == format)?.DeckNames;
			IEnumerable<string> deckNames;
			if (list == null)
			{
				IEnumerable<string> enumerable = Array.Empty<string>();
				deckNames = enumerable;
			}
			else
			{
				IEnumerable<string> enumerable = list;
				deckNames = enumerable;
			}
			return NormalizeDeckNames(deckNames);
		}
	}

	public IReadOnlyList<string> MergeAndSave(string accountId, ConstructedFormat format, IEnumerable<string> deckNames)
	{
		if (string.IsNullOrWhiteSpace(accountId))
		{
			return Array.Empty<string>();
		}
		lock (_sync)
		{
			string normalizedAccountId = accountId.Trim();
			ConstructedDeckCacheDocument constructedDeckCacheDocument = ReadDocument();
			ConstructedDeckCacheEntry constructedDeckCacheEntry = constructedDeckCacheDocument.Entries.FirstOrDefault((ConstructedDeckCacheEntry candidate) => string.Equals(candidate.AccountId, normalizedAccountId, StringComparison.Ordinal) && candidate.Format == format);
			if (constructedDeckCacheEntry == null)
			{
				constructedDeckCacheEntry = new ConstructedDeckCacheEntry
				{
					AccountId = normalizedAccountId,
					Format = format
				};
				constructedDeckCacheDocument.Entries.Add(constructedDeckCacheEntry);
			}
			constructedDeckCacheEntry.DeckNames = NormalizeDeckNames((constructedDeckCacheEntry.DeckNames ?? new List<string>()).Concat(deckNames ?? Array.Empty<string>())).ToList();
			constructedDeckCacheEntry.UpdatedAtUtc = DateTimeOffset.UtcNow;
			WriteDocument(constructedDeckCacheDocument);
			return constructedDeckCacheEntry.DeckNames.ToArray();
		}
	}

	public IReadOnlyList<string> ReplaceAndSave(string accountId, ConstructedFormat format, IEnumerable<string> deckNames)
	{
		if (string.IsNullOrWhiteSpace(accountId))
		{
			return Array.Empty<string>();
		}
		lock (_sync)
		{
			string normalizedAccountId = accountId.Trim();
			ConstructedDeckCacheDocument constructedDeckCacheDocument = ReadDocument();
			ConstructedDeckCacheEntry constructedDeckCacheEntry = constructedDeckCacheDocument.Entries.FirstOrDefault((ConstructedDeckCacheEntry candidate) => string.Equals(candidate.AccountId, normalizedAccountId, StringComparison.Ordinal) && candidate.Format == format);
			if (constructedDeckCacheEntry == null)
			{
				constructedDeckCacheEntry = new ConstructedDeckCacheEntry
				{
					AccountId = normalizedAccountId,
					Format = format
				};
				constructedDeckCacheDocument.Entries.Add(constructedDeckCacheEntry);
			}
			constructedDeckCacheEntry.DeckNames = NormalizeDeckNames(deckNames ?? Array.Empty<string>()).ToList();
			constructedDeckCacheEntry.UpdatedAtUtc = DateTimeOffset.UtcNow;
			WriteDocument(constructedDeckCacheDocument);
			return constructedDeckCacheEntry.DeckNames.ToArray();
		}
	}

	private ConstructedDeckCacheDocument ReadDocument()
	{
		try
		{
			if (!File.Exists(_path))
			{
				return new ConstructedDeckCacheDocument();
			}
			ConstructedDeckCacheDocument constructedDeckCacheDocument = JsonSerializer.Deserialize<ConstructedDeckCacheDocument>(File.ReadAllText(_path), JsonOptions);
			return (constructedDeckCacheDocument != null && constructedDeckCacheDocument.SchemaVersion == 1 && constructedDeckCacheDocument.Entries != null) ? constructedDeckCacheDocument : new ConstructedDeckCacheDocument();
		}
		catch
		{
			return new ConstructedDeckCacheDocument();
		}
	}

	private void WriteDocument(ConstructedDeckCacheDocument document)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(_path) ?? throw new InvalidOperationException("The cache directory could not be resolved."));
		string text = _path + ".tmp";
		try
		{
			File.WriteAllText(text, JsonSerializer.Serialize(document, JsonOptions));
			File.Move(text, _path, overwrite: true);
		}
		finally
		{
			if (File.Exists(text))
			{
				File.Delete(text);
			}
		}
	}

	private static string[] NormalizeDeckNames(IEnumerable<string> deckNames)
	{
		return (from deckName in deckNames
			select deckName?.Trim() ?? "" into deckName
			where deckName.Length > 0
			where !Regex.IsMatch(deckName, "^\\d+\\s*/\\s*\\d+$", RegexOptions.CultureInvariant)
			select deckName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
	}
}
