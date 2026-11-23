using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using HsAuto.Core.Maintenance;

namespace HsAuto.Core.Automation;

internal sealed class QuestAutomationStateStore
{
	private const int CurrentSchemaVersion = 1;

	private static readonly ConcurrentDictionary<string, object> FileLocks = new ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase);

	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
	{
		WriteIndented = true,
		PropertyNameCaseInsensitive = true
	};

	private readonly string _accountId;

	private readonly string _path;

	private readonly object _fileLock;

	public QuestAutomationStateStore(string accountId)
	{
		_accountId = accountId;
		string packageDataPath = ApplicationStoragePaths.GetPackageDataPath("quest-automation");
		ApplicationStoragePaths.MigrateDirectoryIfNeeded(Path.Combine(ApplicationStoragePaths.LegacyLocalDataDirectory, "quest-automation"), packageDataPath);
		_path = Path.Combine(packageDataPath, accountId + ".json");
		_fileLock = FileLocks.GetOrAdd(_path, (string _) => new object());
	}

	public QuestAutomationAccountState Load()
	{
		lock (_fileLock)
		{
			try
			{
				if (!File.Exists(_path))
				{
					return CreateNew();
				}
				QuestAutomationAccountState questAutomationAccountState = JsonSerializer.Deserialize<QuestAutomationAccountState>(File.ReadAllText(_path), JsonOptions);
				return (questAutomationAccountState != null && questAutomationAccountState.SchemaVersion == 1 && string.Equals(questAutomationAccountState.AccountId, _accountId, StringComparison.Ordinal)) ? questAutomationAccountState : CreateNew();
			}
			catch
			{
				return CreateNew();
			}
		}
	}

	public void Save(QuestAutomationAccountState state)
	{
		lock (_fileLock)
		{
			Directory.CreateDirectory(Path.GetDirectoryName(_path) ?? throw new InvalidOperationException("Quest state directory is unavailable."));
			string text = _path + ".tmp";
			try
			{
				File.WriteAllText(text, JsonSerializer.Serialize(state, JsonOptions));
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
	}

	private QuestAutomationAccountState CreateNew()
	{
		return new QuestAutomationAccountState
		{
			SchemaVersion = 1,
			AccountId = _accountId
		};
	}
}
