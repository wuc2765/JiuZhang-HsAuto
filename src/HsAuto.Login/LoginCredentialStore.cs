using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace HsAuto.Login;

public static class LoginCredentialStore
{
	private sealed class CredentialState
	{
		public string ActiveAccountId { get; set; } = "";

		public List<LoginCredential> Accounts { get; set; } = new List<LoginCredential>();
	}

	private struct DataBlob
	{
		public int Size;

		public nint Data;
	}

	private const string FileMagic = "HsAuto.LoginCredential";

	private const int CurrentFileVersion = 14;

	private const uint CryptProtectUiForbidden = 1u;

	private const string StoreMutexName = "Local\\HsAuto.LoginCredentialStore";

	// Legacy entropy and filename stay unchanged so existing DPAPI credential files remain readable (D8).
	private static readonly byte[] OptionalEntropy = Encoding.UTF8.GetBytes("HsAuto.TokenLogin.v1");

	public static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HsAuto", "login-credential.bin");

	public static LoginCredential? Load()
	{
		return WithStoreLock(() =>
		{
			CredentialState state = LoadStateUnsafe();
			return Clone(state.Accounts.FirstOrDefault((LoginCredential item) => string.Equals(item.Id, state.ActiveAccountId, StringComparison.Ordinal)));
		});
	}

	public static IReadOnlyList<LoginCredential> LoadAll()
	{
		return WithStoreLock(() => LoadStateUnsafe().Accounts.Select(Clone).OfType<LoginCredential>().ToArray());
	}

	public static LoginCredential? LoadById(string accountId)
	{
		if (string.IsNullOrWhiteSpace(accountId))
		{
			return null;
		}
		return WithStoreLock(() => Clone(LoadStateUnsafe().Accounts.FirstOrDefault((LoginCredential item) => string.Equals(item.Id, accountId, StringComparison.Ordinal))));
	}

	public static string GetActiveAccountId()
	{
		return WithStoreLock(() => LoadStateUnsafe().ActiveAccountId);
	}

	public static LoginCredential SaveAccount(string account, string region, string? token = null, string? accountId = null, bool? autoRunEnabled = null, string? runStartTime = null, string? runEndTime = null, string? runMode = null, string? strategyName = null, string? constructedFormat = null, string? constructedDeckName = null, int? constructedDeckIndex = null, string? constructedStrategyName = null, string? arenaStrategyName = null, bool? constructedAutoQueue = null, bool? constructedDryRun = null, bool? newcomerTutorialEnabled = null, string? note = null, string? hearthstonePath = null, IEnumerable<LoginSchedulePeriod>? schedulePeriods = null, long? accountExpiresAtUtcTicks = null)
	{
		if (string.IsNullOrWhiteSpace(account))
		{
			throw new ArgumentException("Account cannot be empty.", "account");
		}
		return WithStoreLock(() =>
		{
			CredentialState credentialState = LoadStateUnsafe();
			string normalizedAccount = account.Trim();
			string text = token?.Trim();
			string normalizedRegion = ResolveRegion(region, text);
			LoginCredential loginCredential = credentialState.Accounts.FirstOrDefault((LoginCredential item) => (!string.IsNullOrWhiteSpace(accountId) && string.Equals(item.Id, accountId, StringComparison.Ordinal)) || (string.Equals(item.Account, normalizedAccount, StringComparison.OrdinalIgnoreCase) && string.Equals(item.Region, normalizedRegion, StringComparison.OrdinalIgnoreCase)));
			EnsureTokenOwnerIsAvailable(credentialState, loginCredential?.Id, normalizedAccount, normalizedRegion, text);
			bool flag = loginCredential == null;
			if (loginCredential == null)
			{
				loginCredential = new LoginCredential
				{
					Id = Guid.NewGuid().ToString("N"),
					Account = normalizedAccount,
					Region = normalizedRegion
				};
				credentialState.Accounts.Add(loginCredential);
			}
			loginCredential.Account = normalizedAccount;
			loginCredential.Region = normalizedRegion;
			if (token != null)
			{
				bool flag2 = !string.Equals(loginCredential.Token, text, StringComparison.Ordinal);
				loginCredential.Token = text ?? "";
				if (!string.IsNullOrWhiteSpace(loginCredential.Token) && ((flag | flag2) || loginCredential.TokenUpdatedAtUtcTicks <= 0))
				{
					loginCredential.TokenUpdatedAtUtcTicks = DateTime.UtcNow.Ticks;
				}
			}
			if (note != null)
			{
				loginCredential.Note = note.Trim();
			}
			if (hearthstonePath != null)
			{
				loginCredential.HearthstonePath = hearthstonePath.Trim().Trim('"');
			}
			if (autoRunEnabled.HasValue)
			{
				loginCredential.AutoRunEnabled = autoRunEnabled.Value;
			}
			bool flag3 = runStartTime != null || runEndTime != null;
			if (runStartTime != null)
			{
				loginCredential.RunStartTime = NormalizeTime(runStartTime);
			}
			if (runEndTime != null)
			{
				loginCredential.RunEndTime = NormalizeTime(runEndTime);
			}
			if (schedulePeriods != null)
			{
				loginCredential.SchedulePeriods = NormalizeSchedulePeriods(schedulePeriods, loginCredential.RunStartTime, loginCredential.RunEndTime, loginCredential);
				SyncLegacySchedule(loginCredential);
			}
			else if (flag3)
			{
				LoginCredential loginCredential2 = loginCredential;
				int num = 1;
				List<LoginSchedulePeriod> list = new List<LoginSchedulePeriod>(num);
				CollectionsMarshal.SetCount(list, num);
				Span<LoginSchedulePeriod> span = CollectionsMarshal.AsSpan(list);
				int index = 0;
				span[index] = new LoginSchedulePeriod
				{
					StartTime = loginCredential.RunStartTime,
					EndTime = loginCredential.RunEndTime
				};
				loginCredential2.SchedulePeriods = list;
			}
			if (runMode != null)
			{
				string text2 = NormalizeRunMode(runMode);
				if (text2 != loginCredential.RunMode)
				{
					loginCredential.ArenaUndergroundPending = false;
				}
				loginCredential.RunMode = text2;
			}
			if (strategyName != null)
			{
				loginCredential.StrategyName = strategyName.Trim();
			}
			if (constructedFormat != null)
			{
				loginCredential.ConstructedFormat = NormalizeConstructedFormat(constructedFormat);
			}
			if (constructedDeckName != null)
			{
				loginCredential.ConstructedDeckName = constructedDeckName.Trim();
			}
			if (constructedDeckIndex.HasValue)
			{
				loginCredential.ConstructedDeckIndex = constructedDeckIndex.Value;
			}
			if (constructedStrategyName != null)
			{
				loginCredential.ConstructedStrategyName = constructedStrategyName.Trim();
			}
			if (arenaStrategyName != null)
			{
				loginCredential.ArenaStrategyName = arenaStrategyName.Trim();
			}
			if (constructedAutoQueue.HasValue)
			{
				loginCredential.ConstructedAutoQueue = constructedAutoQueue.Value;
			}
			if (constructedDryRun.HasValue)
			{
				loginCredential.ConstructedDryRun = constructedDryRun.Value;
			}
			if (newcomerTutorialEnabled.HasValue)
			{
				loginCredential.NewcomerTutorialEnabled = newcomerTutorialEnabled.Value;
			}
			if (accountExpiresAtUtcTicks.HasValue)
			{
				loginCredential.AccountExpiresAtUtcTicks = Math.Max(0L, accountExpiresAtUtcTicks.Value);
			}
			loginCredential.UpdatedAtUtcTicks = DateTime.UtcNow.Ticks;
			if (string.IsNullOrWhiteSpace(credentialState.ActiveAccountId))
			{
				credentialState.ActiveAccountId = loginCredential.Id;
			}
			SaveStateUnsafe(credentialState);
			return Clone(loginCredential);
		});
	}

	public static LoginCredential RenameAccount(string accountId, string name)
	{
		name = (name ?? "").Trim();
		int length = name.Length;
		bool flag = ((length < 2 || length > 200) ? true : false);
		if (flag || name.Any(char.IsControl))
		{
			throw new ArgumentException("账号名称需为 2 至 200 个字符，不能包含换行。");
		}
		return WithStoreLock(() =>
		{
			CredentialState credentialState = LoadStateUnsafe();
			LoginCredential account = credentialState.Accounts.FirstOrDefault((LoginCredential a) => a.Id == accountId) ?? throw new InvalidOperationException("账号已不存在。");
			if (credentialState.Accounts.Any((LoginCredential a) => a.Id != accountId && string.Equals(a.Account, name, StringComparison.OrdinalIgnoreCase) && string.Equals(a.Region, account.Region, StringComparison.OrdinalIgnoreCase)))
			{
				throw new ArgumentException("同一区服已有此账号名称，请使用其他名称。");
			}
			account.Account = name;
			account.UpdatedAtUtcTicks = DateTime.UtcNow.Ticks;
			SaveStateUnsafe(credentialState);
			return Clone(account);
		});
	}

	public static void Save(LoginCredential credential, long? expectedUpdatedAtUtcTicks = null)
	{
		if (credential == null)
		{
			throw new ArgumentNullException("credential");
		}
		WithStoreLock(() =>
		{
			CredentialState credentialState = LoadStateUnsafe();
			LoginCredential loginCredential = credentialState.Accounts.FirstOrDefault((LoginCredential item) => !string.IsNullOrWhiteSpace(credential.Id) && string.Equals(item.Id, credential.Id, StringComparison.Ordinal));
			if (expectedUpdatedAtUtcTicks.HasValue && (loginCredential == null || loginCredential.UpdatedAtUtcTicks != expectedUpdatedAtUtcTicks.Value))
			{
				throw new InvalidOperationException("账号配置已在其他窗口或远程更新，请重新打开时段设置后编辑。");
			}
			if (loginCredential == null)
			{
				loginCredential = new LoginCredential
				{
					Id = (string.IsNullOrWhiteSpace(credential.Id) ? Guid.NewGuid().ToString("N") : credential.Id)
				};
				credentialState.Accounts.Add(loginCredential);
			}
			string account = (credential.Account ?? "").Trim();
			string region = ResolveRegion(credential.Region, credential.Token);
			EnsureTokenOwnerIsAvailable(credentialState, loginCredential.Id, account, region, credential.Token);
			loginCredential.Account = account;
			loginCredential.RemoteAccountId = (credential.RemoteAccountId ?? "").Trim();
			loginCredential.GoldStudioMetadata = credential.GoldStudioMetadata ?? "";
			loginCredential.Region = region;
			loginCredential.Token = (credential.Token ?? "").Trim();
			loginCredential.TokenUpdatedAtUtcTicks = credential.TokenUpdatedAtUtcTicks;
			loginCredential.AccountExpiresAtUtcTicks = Math.Max(0L, credential.AccountExpiresAtUtcTicks);
			loginCredential.Note = (credential.Note ?? "").Trim();
			loginCredential.HearthstonePath = (credential.HearthstonePath ?? "").Trim().Trim('"');
			loginCredential.AutoRunEnabled = credential.AutoRunEnabled;
			loginCredential.RunStartTime = NormalizeTime(credential.RunStartTime);
			loginCredential.RunEndTime = NormalizeTime(credential.RunEndTime);
			loginCredential.SchedulePeriods = NormalizeSchedulePeriods(credential.SchedulePeriods, loginCredential.RunStartTime, loginCredential.RunEndTime, credential);
			SyncLegacySchedule(loginCredential);
			loginCredential.RunMode = NormalizeRunMode(credential.RunMode);
			loginCredential.StrategyName = (credential.StrategyName ?? "").Trim();
			loginCredential.ConstructedFormat = NormalizeConstructedFormat(credential.ConstructedFormat);
			loginCredential.ConstructedDeckName = (credential.ConstructedDeckName ?? "").Trim();
			loginCredential.ConstructedDeckIndex = credential.ConstructedDeckIndex;
			loginCredential.ConstructedStrategyName = (credential.ConstructedStrategyName ?? "").Trim();
			loginCredential.ArenaStrategyName = (credential.ArenaStrategyName ?? "").Trim();
			loginCredential.ArenaUndergroundPending = credential.ArenaUndergroundPending;
			loginCredential.ConstructedAutoQueue = credential.ConstructedAutoQueue;
			loginCredential.ConstructedDryRun = credential.ConstructedDryRun;
			loginCredential.NewcomerTutorialEnabled = credential.NewcomerTutorialEnabled;
			loginCredential.GameAccountRestrictionState = credential.GameAccountRestrictionState ?? "";
			loginCredential.GameAccountRestrictionErrorCode = credential.GameAccountRestrictionErrorCode;
			loginCredential.GameAccountRestrictionErrorName = credential.GameAccountRestrictionErrorName ?? "";
			loginCredential.GameAccountRestrictionDetectedAtUtcTicks = credential.GameAccountRestrictionDetectedAtUtcTicks;
			loginCredential.UpdatedAtUtcTicks = DateTime.UtcNow.Ticks;
			if (string.IsNullOrWhiteSpace(credentialState.ActiveAccountId))
			{
				credentialState.ActiveAccountId = loginCredential.Id;
			}
			SaveStateUnsafe(credentialState);
			return 0;
		});
	}

	public static void SetAutomaticArenaMode(string accountId, string runMode, bool pendingUnderground)
	{
		WithStoreLock(() =>
		{
			CredentialState credentialState = LoadStateUnsafe();
			LoginCredential loginCredential = credentialState.Accounts.SingleOrDefault((LoginCredential a) => a.Id == accountId);
			bool flag = loginCredential == null;
			if (!flag)
			{
				string runMode2 = loginCredential.RunMode;
				bool flag2 = ((runMode2 == "ArenaNormal" || runMode2 == "ArenaUnderground") ? true : false);
				flag = !flag2;
			}
			if (flag)
			{
				return false;
			}
			loginCredential.RunMode = runMode;
			loginCredential.ArenaUndergroundPending = pendingUnderground;
			loginCredential.UpdatedAtUtcTicks = DateTime.UtcNow.Ticks;
			SaveStateUnsafe(credentialState);
			return true;
		});
	}

	public static string ResolvePendingArenaMode(LoginCredential account, string requestedMode)
	{
		if (!account.ArenaUndergroundPending || !(requestedMode == "ArenaUnderground"))
		{
			return requestedMode;
		}
		return "ArenaNormal";
	}

	public static bool ConfigureForClaimedShamanLoanerDeck(LoginCredential credential, string deckName, string constructedStrategyName = "BuiltInConstructedBasic")
	{
		if (credential == null)
		{
			throw new ArgumentNullException("credential");
		}
		string normalizedDeckName = (deckName ?? "").Trim();
		if (string.IsNullOrWhiteSpace(normalizedDeckName))
		{
			throw new ArgumentException("Deck name cannot be empty.", "deckName");
		}
		string normalizedStrategy = (string.IsNullOrWhiteSpace(constructedStrategyName) ? "BuiltInConstructedBasic" : constructedStrategyName.Trim());
		IReadOnlyList<LoginSchedulePeriod> schedulePeriods = GetSchedulePeriods(credential);
		bool result = credential.NewcomerTutorialEnabled || !string.Equals(credential.RunMode, "Constructed", StringComparison.OrdinalIgnoreCase) || !string.Equals(credential.ConstructedFormat, "Standard", StringComparison.OrdinalIgnoreCase) || !string.Equals(credential.ConstructedDeckName, normalizedDeckName, StringComparison.Ordinal) || credential.ConstructedDeckIndex != -1 || !string.Equals(credential.ConstructedStrategyName, normalizedStrategy, StringComparison.Ordinal) || credential.ConstructedAutoQueue != true || credential.ConstructedDryRun != false || schedulePeriods.Any((LoginSchedulePeriod period) => !string.Equals(period.RunMode, "Constructed", StringComparison.OrdinalIgnoreCase) || !string.Equals(period.ConstructedFormat, "Standard", StringComparison.OrdinalIgnoreCase) || !string.Equals(period.ConstructedDeckName, normalizedDeckName, StringComparison.Ordinal) || period.ConstructedDeckIndex != -1 || !string.Equals(period.ConstructedStrategyName, normalizedStrategy, StringComparison.Ordinal));
		credential.NewcomerTutorialEnabled = false;
		credential.RunMode = "Constructed";
		credential.ConstructedFormat = "Standard";
		credential.ConstructedDeckName = normalizedDeckName;
		credential.ConstructedDeckIndex = -1;
		credential.ConstructedStrategyName = normalizedStrategy;
		credential.ConstructedAutoQueue = true;
		credential.ConstructedDryRun = false;
		credential.SchedulePeriods = schedulePeriods.Select((LoginSchedulePeriod period) => new LoginSchedulePeriod
		{
			StartTime = period.StartTime,
			EndTime = period.EndTime,
			RunMode = "Constructed",
			StrategyName = period.StrategyName,
			ConstructedFormat = "Standard",
			ConstructedDeckName = normalizedDeckName,
			ConstructedDeckIndex = -1,
			ConstructedStrategyName = normalizedStrategy,
			ArenaStrategyName = period.ArenaStrategyName
		}).ToList();
		SyncLegacySchedule(credential);
		return result;
	}

	public static bool SelectAccount(string accountId)
	{
		return WithStoreLock(() =>
		{
			CredentialState credentialState = LoadStateUnsafe();
			if (!credentialState.Accounts.Any((LoginCredential item) => string.Equals(item.Id, accountId, StringComparison.Ordinal)))
			{
				return false;
			}
			credentialState.ActiveAccountId = accountId;
			SaveStateUnsafe(credentialState);
			return true;
		});
	}

	public static bool SetRemoteAccountId(string accountId, string? remoteAccountId)
	{
		if (string.IsNullOrWhiteSpace(accountId))
		{
			return false;
		}
		return WithStoreLock(() =>
		{
			CredentialState credentialState = LoadStateUnsafe();
			LoginCredential loginCredential = credentialState.Accounts.FirstOrDefault((LoginCredential item) => string.Equals(item.Id, accountId, StringComparison.Ordinal));
			if (loginCredential == null)
			{
				return false;
			}
			string text = (remoteAccountId ?? "").Trim();
			if (string.Equals(loginCredential.RemoteAccountId, text, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
			loginCredential.RemoteAccountId = text;
			loginCredential.UpdatedAtUtcTicks = DateTime.UtcNow.Ticks;
			SaveStateUnsafe(credentialState);
			return true;
		});
	}

	public static int SetRemoteAccountIds(IReadOnlyDictionary<string, string> mappings)
	{
		if (mappings == null || mappings.Count == 0)
		{
			return 0;
		}
		return WithStoreLock(() =>
		{
			CredentialState credentialState = LoadStateUnsafe();
			int num = 0;
			foreach (LoginCredential account in credentialState.Accounts)
			{
				if (mappings.TryGetValue(account.Id, out string value))
				{
					string text = (value ?? "").Trim();
					if (!string.Equals(account.RemoteAccountId, text, StringComparison.OrdinalIgnoreCase))
					{
						account.RemoteAccountId = text;
						account.UpdatedAtUtcTicks = DateTime.UtcNow.Ticks;
						num++;
					}
				}
			}
			if (num > 0)
			{
				SaveStateUnsafe(credentialState);
			}
			return num;
		});
	}

	public static bool ReorderAccounts(IEnumerable<string> orderedAccountIds)
	{
		if (orderedAccountIds == null)
		{
			throw new ArgumentNullException("orderedAccountIds");
		}
		string[] requestedOrder = (from accountId in orderedAccountIds
			where !string.IsNullOrWhiteSpace(accountId)
			select accountId.Trim()).Distinct(StringComparer.Ordinal).ToArray();
		if (requestedOrder.Length == 0)
		{
			return false;
		}
		return WithStoreLock(() =>
		{
			CredentialState credentialState = LoadStateUnsafe();
			if (!ApplyAccountOrder(credentialState.Accounts, requestedOrder))
			{
				return false;
			}
			SaveStateUnsafe(credentialState);
			return true;
		});
	}

	public static LoginCredential? MarkGameAccountRestricted(string accountId, int errorCode, string? errorName)
	{
		if (string.IsNullOrWhiteSpace(accountId) || !GameAccountRestrictionClassifier.TryClassify(errorCode, errorName, out string restrictionState))
		{
			return null;
		}
		return WithStoreLock(() =>
		{
			CredentialState credentialState = LoadStateUnsafe();
			bool flag = ApplyGameAccountRestriction(credentialState.Accounts, accountId, restrictionState, errorCode, errorName ?? "", DateTime.UtcNow.Ticks);
			LoginCredential loginCredential = credentialState.Accounts.FirstOrDefault((LoginCredential item) => string.Equals(item.Id, accountId, StringComparison.Ordinal));
			if (loginCredential == null)
			{
				return (LoginCredential)null;
			}
			if (flag)
			{
				SaveStateUnsafe(credentialState);
			}
			return Clone(loginCredential);
		});
	}

	public static bool ClearGameAccountRestriction(string accountId)
	{
		if (string.IsNullOrWhiteSpace(accountId))
		{
			return false;
		}
		return WithStoreLock(() =>
		{
			CredentialState credentialState = LoadStateUnsafe();
			LoginCredential loginCredential = credentialState.Accounts.FirstOrDefault((LoginCredential item) => string.Equals(item.Id, accountId, StringComparison.Ordinal));
			if (loginCredential == null)
			{
				return false;
			}
			if (!GameAccountRestrictionClassifier.IsRestrictedState(loginCredential.GameAccountRestrictionState))
			{
				return false;
			}
			loginCredential.GameAccountRestrictionState = "";
			loginCredential.GameAccountRestrictionErrorCode = 0;
			loginCredential.GameAccountRestrictionErrorName = "";
			loginCredential.GameAccountRestrictionDetectedAtUtcTicks = 0L;
			loginCredential.UpdatedAtUtcTicks = DateTime.UtcNow.Ticks;
			SaveStateUnsafe(credentialState);
			return true;
		});
	}

	internal static bool ApplyGameAccountRestriction(List<LoginCredential> accounts, string accountId, string restrictionState, int errorCode, string errorName, long detectedAtUtcTicks)
	{
		if (accounts == null)
		{
			throw new ArgumentNullException("accounts");
		}
		int num = accounts.FindIndex((LoginCredential item) => string.Equals(item.Id, accountId, StringComparison.Ordinal));
		if (num < 0 || !GameAccountRestrictionClassifier.TryClassify(errorCode, errorName, out string restrictionState2) || !string.Equals(restrictionState2, restrictionState, StringComparison.Ordinal))
		{
			return false;
		}
		LoginCredential loginCredential = accounts[num];
		bool flag = !string.Equals(loginCredential.GameAccountRestrictionState, restrictionState, StringComparison.Ordinal) || loginCredential.GameAccountRestrictionErrorCode != errorCode || !string.Equals(loginCredential.GameAccountRestrictionErrorName, errorName, StringComparison.Ordinal);
		bool num2 = (loginCredential.AutoRunEnabled | flag) || loginCredential.GameAccountRestrictionDetectedAtUtcTicks <= 0 || num != 0;
		loginCredential.AutoRunEnabled = false;
		loginCredential.GameAccountRestrictionState = restrictionState;
		loginCredential.GameAccountRestrictionErrorCode = errorCode;
		loginCredential.GameAccountRestrictionErrorName = errorName;
		if (flag || loginCredential.GameAccountRestrictionDetectedAtUtcTicks <= 0)
		{
			loginCredential.GameAccountRestrictionDetectedAtUtcTicks = detectedAtUtcTicks;
		}
		if (!num2)
		{
			return false;
		}
		loginCredential.UpdatedAtUtcTicks = detectedAtUtcTicks;
		if (num > 0)
		{
			accounts.RemoveAt(num);
			accounts.Insert(0, loginCredential);
		}
		return true;
	}

	internal static bool ApplyAccountOrder(List<LoginCredential> accounts, IEnumerable<string> orderedAccountIds)
	{
		if (accounts == null)
		{
			throw new ArgumentNullException("accounts");
		}
		if (orderedAccountIds == null)
		{
			throw new ArgumentNullException("orderedAccountIds");
		}
		Dictionary<string, LoginCredential> dictionary = accounts.Where((LoginCredential account) => !string.IsNullOrWhiteSpace(account.Id)).ToDictionary((LoginCredential account) => account.Id, StringComparer.Ordinal);
		List<LoginCredential> list = new List<LoginCredential>(accounts.Count);
		HashSet<string> hashSet = new HashSet<string>(StringComparer.Ordinal);
		foreach (string orderedAccountId in orderedAccountIds)
		{
			string text = orderedAccountId?.Trim() ?? "";
			if (text.Length != 0 && hashSet.Add(text) && dictionary.TryGetValue(text, out var value))
			{
				list.Add(value);
			}
		}
		foreach (LoginCredential account in accounts)
		{
			if (hashSet.Add(account.Id))
			{
				list.Add(account);
			}
		}
		if (list.Count != accounts.Count || list.Select((LoginCredential account) => account.Id).SequenceEqual(accounts.Select((LoginCredential account) => account.Id), StringComparer.Ordinal))
		{
			return false;
		}
		accounts.Clear();
		accounts.AddRange(list);
		return true;
	}

	public static bool UpdateToken(string accountId, string token)
	{
		return TryUpdateToken(accountId, token) == TokenUpdateResult.Updated;
	}

	public static TokenUpdateResult TryUpdateToken(string accountId, string token)
	{
		if (string.IsNullOrWhiteSpace(token))
		{
			return TokenUpdateResult.InvalidToken;
		}
		return WithStoreLock(() =>
		{
			CredentialState credentialState = LoadStateUnsafe();
			LoginCredential loginCredential = credentialState.Accounts.FirstOrDefault((LoginCredential item) => string.Equals(item.Id, accountId, StringComparison.Ordinal));
			if (loginCredential == null)
			{
				return TokenUpdateResult.AccountNotFound;
			}
			string token2 = token.Trim();
			string tokenOwnerKey = GetTokenOwnerKey(token2);
			if (string.IsNullOrWhiteSpace(tokenOwnerKey))
			{
				return TokenUpdateResult.InvalidToken;
			}
			string tokenOwnerKey2 = GetTokenOwnerKey(loginCredential.Token);
			if (!string.IsNullOrWhiteSpace(tokenOwnerKey2) && !string.Equals(tokenOwnerKey2, tokenOwnerKey, StringComparison.OrdinalIgnoreCase))
			{
				return TokenUpdateResult.TokenOwnerMismatch;
			}
			if (HasTokenOwnerConflict(credentialState.Accounts, accountId, loginCredential.Account, loginCredential.Region, tokenOwnerKey))
			{
				return TokenUpdateResult.TokenOwnerConflict;
			}
			loginCredential.Token = token2;
			loginCredential.Region = ResolveRegion(loginCredential.Region, loginCredential.Token);
			loginCredential.UpdatedAtUtcTicks = DateTime.UtcNow.Ticks;
			loginCredential.TokenUpdatedAtUtcTicks = loginCredential.UpdatedAtUtcTicks;
			SaveStateUnsafe(credentialState);
			return TokenUpdateResult.Updated;
		});
	}

	public static bool ClearToken(string accountId)
	{
		if (string.IsNullOrWhiteSpace(accountId))
		{
			return false;
		}
		return WithStoreLock(() =>
		{
			CredentialState credentialState = LoadStateUnsafe();
			LoginCredential loginCredential = credentialState.Accounts.FirstOrDefault((LoginCredential item) => string.Equals(item.Id, accountId, StringComparison.Ordinal));
			if (loginCredential == null)
			{
				return false;
			}
			loginCredential.Token = "";
			loginCredential.UpdatedAtUtcTicks = DateTime.UtcNow.Ticks;
			loginCredential.TokenUpdatedAtUtcTicks = 0L;
			SaveStateUnsafe(credentialState);
			return true;
		});
	}

	public static bool DeleteAccount(string accountId)
	{
		return WithStoreLock(() =>
		{
			CredentialState credentialState = LoadStateUnsafe();
			if (credentialState.Accounts.RemoveAll((LoginCredential item) => string.Equals(item.Id, accountId, StringComparison.Ordinal)) <= 0)
			{
				return false;
			}
			if (string.Equals(credentialState.ActiveAccountId, accountId, StringComparison.Ordinal))
			{
				credentialState.ActiveAccountId = credentialState.Accounts.FirstOrDefault()?.Id ?? "";
			}
			if (credentialState.Accounts.Count == 0)
			{
				DeleteFilesUnsafe();
			}
			else
			{
				SaveStateUnsafe(credentialState);
			}
			return true;
		});
	}

	public static void Delete()
	{
		WithStoreLock(() =>
		{
			DeleteFilesUnsafe();
			return 0;
		});
	}

	public static string InferRegion(string token)
	{
		if (string.IsNullOrWhiteSpace(token))
		{
			return "CN";
		}
		int num = token.IndexOf('-');
		if (num <= 0)
		{
			return "CN";
		}
		return token.Substring(0, num).Trim().ToUpperInvariant();
	}

	public static string ResolveRegion(string? selectedRegion, string? token)
	{
		string text = (selectedRegion ?? "").Trim().ToUpperInvariant();
		if (!string.IsNullOrWhiteSpace(text))
		{
			return text;
		}
		return InferRegion(token ?? "");
	}

	public static bool SynchronizeEditedProfile(LoginCredential previous, LoginCredential current, TimeSpan? time = null)
	{
		bool mode = previous.RunMode != current.RunMode;
		bool format = previous.ConstructedFormat != current.ConstructedFormat;
		bool deck = previous.ConstructedDeckName != current.ConstructedDeckName || previous.ConstructedDeckIndex != current.ConstructedDeckIndex;
		bool battlegrounds = previous.StrategyName != current.StrategyName;
		bool constructed = previous.ConstructedStrategyName != current.ConstructedStrategyName;
		bool arena = previous.ArenaStrategyName != current.ArenaStrategyName;
		if (!mode && !format && !deck && !battlegrounds && !constructed && !arena)
		{
			return false;
		}
		TimeSpan now = time ?? DateTime.Now.TimeOfDay;
		IReadOnlyList<LoginSchedulePeriod> schedulePeriods = GetSchedulePeriods(current);
		bool single = schedulePeriods.Count == 1;
		LoginSchedulePeriod active = (single ? schedulePeriods[0] : schedulePeriods.FirstOrDefault((LoginSchedulePeriod period) => IsWithinPeriod(period, now)));
		if (active == null)
		{
			return false;
		}
		current.SchedulePeriods = schedulePeriods.Select((LoginSchedulePeriod period) => (period == active) ? new LoginSchedulePeriod
		{
			StartTime = period.StartTime,
			EndTime = period.EndTime,
			RunMode = ((single | mode) ? current.RunMode : period.RunMode),
			ConstructedFormat = ((single | format) ? current.ConstructedFormat : period.ConstructedFormat),
			ConstructedDeckName = ((single | deck) ? current.ConstructedDeckName : period.ConstructedDeckName),
			ConstructedDeckIndex = ((single | deck) ? current.ConstructedDeckIndex : period.ConstructedDeckIndex),
			StrategyName = ((single | battlegrounds) ? current.StrategyName : period.StrategyName),
			ConstructedStrategyName = ((single | constructed) ? current.ConstructedStrategyName : period.ConstructedStrategyName),
			ArenaStrategyName = ((single | arena) ? current.ArenaStrategyName : period.ArenaStrategyName)
		} : period).ToList();
		return true;
	}

	public static bool SynchronizeSingleScheduleDefaults(LoginCredential current)
	{
		IReadOnlyList<LoginSchedulePeriod> schedulePeriods = GetSchedulePeriods(current);
		if (schedulePeriods.Count != 1)
		{
			return false;
		}
		LoginSchedulePeriod loginSchedulePeriod = schedulePeriods[0];
		current.RunMode = loginSchedulePeriod.RunMode;
		current.StrategyName = loginSchedulePeriod.StrategyName;
		current.ConstructedFormat = loginSchedulePeriod.ConstructedFormat;
		current.ConstructedDeckName = loginSchedulePeriod.ConstructedDeckName;
		current.ConstructedDeckIndex = loginSchedulePeriod.ConstructedDeckIndex;
		current.ConstructedStrategyName = loginSchedulePeriod.ConstructedStrategyName;
		current.ArenaStrategyName = loginSchedulePeriod.ArenaStrategyName;
		return true;
	}

	public static bool SynchronizeRemoteProfile(LoginCredential previous, LoginCredential current, TimeSpan? time = null)
	{
		IReadOnlyList<LoginSchedulePeriod> schedulePeriods = GetSchedulePeriods(previous);
		List<LoginSchedulePeriod> after = NormalizeSchedulePeriods(current.SchedulePeriods, current.RunStartTime, current.RunEndTime, previous);
		if (schedulePeriods.Count != after.Count || schedulePeriods.Where((LoginSchedulePeriod period, int index) => period.StartTime != after[index].StartTime || period.EndTime != after[index].EndTime || period.RunMode != after[index].RunMode || period.StrategyName != after[index].StrategyName || period.ConstructedFormat != after[index].ConstructedFormat || period.ConstructedDeckName != after[index].ConstructedDeckName || period.ConstructedDeckIndex != after[index].ConstructedDeckIndex || period.ConstructedStrategyName != after[index].ConstructedStrategyName || period.ArenaStrategyName != after[index].ArenaStrategyName).Any())
		{
			return SynchronizeSingleScheduleDefaults(current);
		}
		return SynchronizeEditedProfile(previous, current, time);
	}

	public static LoginCredential GetEffectiveProfile(LoginCredential credential, TimeSpan now)
	{
		if (!string.IsNullOrEmpty(credential.GoldStudioMetadata))
		{
			return credential;
		}
		IReadOnlyList<LoginSchedulePeriod> schedulePeriods = GetSchedulePeriods(credential);
		LoginSchedulePeriod loginSchedulePeriod = schedulePeriods.FirstOrDefault((LoginSchedulePeriod item) => IsWithinPeriod(item, now)) ?? ((schedulePeriods.Count > 1) ? GetCurrentOrNextSchedulePeriod(credential, now) : null);
		if (loginSchedulePeriod == null)
		{
			return credential;
		}
		LoginCredential? loginCredential = Clone(credential);
		loginCredential.RunMode = ResolvePendingArenaMode(credential, loginSchedulePeriod.RunMode);
		loginCredential.StrategyName = loginSchedulePeriod.StrategyName;
		loginCredential.ConstructedFormat = loginSchedulePeriod.ConstructedFormat;
		loginCredential.ConstructedDeckName = loginSchedulePeriod.ConstructedDeckName;
		loginCredential.ConstructedDeckIndex = loginSchedulePeriod.ConstructedDeckIndex;
		loginCredential.ConstructedStrategyName = loginSchedulePeriod.ConstructedStrategyName;
		loginCredential.ArenaStrategyName = loginSchedulePeriod.ArenaStrategyName;
		return loginCredential;
	}

	public static IReadOnlyList<LoginSchedulePeriod> GetSchedulePeriods(LoginCredential credential)
	{
		if (credential == null)
		{
			throw new ArgumentNullException("credential");
		}
		return NormalizeSchedulePeriods(credential.SchedulePeriods, credential.RunStartTime, credential.RunEndTime, credential);
	}

	public static LoginSchedulePeriod GetCurrentOrNextSchedulePeriod(LoginCredential credential, TimeSpan now)
	{
		IReadOnlyList<LoginSchedulePeriod> schedulePeriods = GetSchedulePeriods(credential);
		return schedulePeriods.FirstOrDefault((LoginSchedulePeriod period) => IsWithinPeriod(period, now)) ?? schedulePeriods.OrderBy((LoginSchedulePeriod period) =>
		{
			TimeSpan timeSpan = TimeSpan.Parse(period.StartTime);
			return (!(timeSpan >= now)) ? (TimeSpan.FromDays(1.0) - now + timeSpan) : (timeSpan - now);
		}).First();
	}

	public static LoginSchedulePeriod? GetActiveSchedulePeriod(LoginCredential credential, TimeSpan now)
	{
		if (credential == null)
		{
			throw new ArgumentNullException("credential");
		}
		return GetSchedulePeriods(credential).FirstOrDefault((LoginSchedulePeriod period) => IsWithinPeriod(period, now));
	}

	public static void ValidateSchedulePeriods(IReadOnlyList<LoginSchedulePeriod> periods)
	{
		int count = periods.Count;
		if ((count < 1 || count > 32) ? true : false)
		{
			throw new ArgumentException("请设置 1 至 32 个时段。");
		}
		List<(TimeSpan, TimeSpan, int)> list = new List<(TimeSpan, TimeSpan, int)>();
		for (int i = 0; i < periods.Count; i++)
		{
			if (!TimeSpan.TryParse(periods[i].StartTime, out var result) || !TimeSpan.TryParse(periods[i].EndTime, out var result2) || result < TimeSpan.Zero || result2 < TimeSpan.Zero || result >= TimeSpan.FromDays(1.0) || result2 >= TimeSpan.FromDays(1.0))
			{
				throw new ArgumentException($"第 {i + 1} 个时段时间无效。");
			}
			if (result == result2)
			{
				list.Add((TimeSpan.Zero, TimeSpan.FromDays(1.0), i));
				continue;
			}
			if (result < result2)
			{
				list.Add((result, result2, i));
				continue;
			}
			list.Add((result, TimeSpan.FromDays(1.0), i));
			list.Add((TimeSpan.Zero, result2, i));
		}
		for (int j = 0; j < list.Count; j++)
		{
			for (int k = j + 1; k < list.Count; k++)
			{
				if (list[j].Item3 != list[k].Item3 && list[j].Item1 < list[k].Item2 && list[k].Item1 < list[j].Item2)
				{
					throw new ArgumentException($"第 {list[j].Item3 + 1} 与第 {list[k].Item3 + 1} 个时段重叠，请调整后保存。");
				}
			}
		}
	}

	public static bool IsWithinSchedule(LoginCredential credential, TimeSpan now)
	{
		if (credential == null)
		{
			throw new ArgumentNullException("credential");
		}
		if (!credential.AutoRunEnabled)
		{
			return false;
		}
		return GetActiveSchedulePeriod(credential, now) != null;
	}

	private static bool IsWithinPeriod(LoginSchedulePeriod period, TimeSpan now)
	{
		TimeSpan timeSpan = (TimeSpan.TryParse(period.StartTime, out var result) ? result : TimeSpan.Zero);
		TimeSpan timeSpan2 = (TimeSpan.TryParse(period.EndTime, out var result2) ? result2 : TimeSpan.Zero);
		if (timeSpan == timeSpan2)
		{
			return true;
		}
		if (!(timeSpan < timeSpan2))
		{
			if (!(now >= timeSpan))
			{
				return now < timeSpan2;
			}
			return true;
		}
		if (now >= timeSpan)
		{
			return now < timeSpan2;
		}
		return false;
	}

	public static string GetTokenOwnerKey(string token)
	{
		if (string.IsNullOrWhiteSpace(token))
		{
			return "";
		}
		string text = token.Trim();
		int num = text.IndexOf('-');
		int num2 = text.LastIndexOf('-');
		if (num <= 0 || num2 <= num || num2 >= text.Length - 1)
		{
			return "";
		}
		string text2 = text.Substring(num2 + 1);
		if (text2.Any((char character) => !char.IsDigit(character)))
		{
			return "";
		}
		string text3 = text.Substring(0, num).Trim().ToUpperInvariant();
		if (!string.IsNullOrWhiteSpace(text3))
		{
			return text3 + ":" + text2;
		}
		return "";
	}

	private static void EnsureTokenOwnerIsAvailable(CredentialState state, string? accountId, string account, string region, string? token)
	{
		string tokenOwnerKey = GetTokenOwnerKey(token ?? "");
		if (string.IsNullOrWhiteSpace(tokenOwnerKey) || !HasTokenOwnerConflict(state.Accounts, accountId, account, region, tokenOwnerKey))
		{
			return;
		}
		throw new InvalidOperationException("This token belongs to another saved account and cannot be assigned twice.");
	}

	internal static bool HasTokenOwnerConflict(IEnumerable<LoginCredential> accounts, string? accountId, string account, string region, string ownerKey)
	{
		string normalizedAccount = (account ?? "").Trim();
		string normalizedRegion = ResolveRegion(region, null);
		return accounts.Any((LoginCredential item) => !string.Equals(item.Id, accountId, StringComparison.Ordinal) && string.Equals(GetTokenOwnerKey(item.Token), ownerKey, StringComparison.OrdinalIgnoreCase) && (!string.Equals(item.Account, normalizedAccount, StringComparison.OrdinalIgnoreCase) || string.Equals(ResolveRegion(item.Region, item.Token), normalizedRegion, StringComparison.OrdinalIgnoreCase)));
	}

	private static CredentialState LoadStateUnsafe()
	{
		try
		{
			if (!File.Exists(FilePath))
			{
				return new CredentialState();
			}
			using MemoryStream input = new MemoryStream(Unprotect(File.ReadAllBytes(FilePath)), writable: false);
			using BinaryReader binaryReader = new BinaryReader(input, Encoding.UTF8);
			if (!string.Equals(binaryReader.ReadString(), "HsAuto.LoginCredential", StringComparison.Ordinal))
			{
				return new CredentialState();
			}
			int num = binaryReader.ReadInt32();
			switch (num)
			{
			case 1:
			{
				LoginCredential loginCredential2 = new LoginCredential
				{
					Id = Guid.NewGuid().ToString("N"),
					Account = binaryReader.ReadString(),
					Region = binaryReader.ReadString(),
					Token = binaryReader.ReadString(),
					UpdatedAtUtcTicks = binaryReader.ReadInt64()
				};
				CredentialState credentialState2 = new CredentialState
				{
					ActiveAccountId = loginCredential2.Id,
					Accounts = new List<LoginCredential> { loginCredential2 }
				};
				SaveStateUnsafe(credentialState2);
				return credentialState2;
			}
			default:
				return new CredentialState();
			case 2:
			case 3:
			case 4:
			case 5:
			case 6:
			case 7:
			case 8:
			case 9:
			case 10:
			case 11:
			case 12:
			case 13:
			case 14:
			{
				CredentialState credentialState = new CredentialState
				{
					ActiveAccountId = binaryReader.ReadString()
				};
				int num2 = binaryReader.ReadInt32();
				for (int i = 0; i < num2; i++)
				{
					LoginCredential loginCredential = new LoginCredential
					{
						Id = binaryReader.ReadString(),
						Account = binaryReader.ReadString(),
						Region = binaryReader.ReadString(),
						Token = binaryReader.ReadString(),
						UpdatedAtUtcTicks = binaryReader.ReadInt64()
					};
					if (num >= 3)
					{
						loginCredential.AutoRunEnabled = binaryReader.ReadBoolean();
						loginCredential.RunStartTime = NormalizeTime(binaryReader.ReadString());
						loginCredential.RunEndTime = NormalizeTime(binaryReader.ReadString());
					}
					if (num >= 4)
					{
						loginCredential.RunMode = NormalizeRunMode(binaryReader.ReadString());
						loginCredential.ConstructedFormat = NormalizeConstructedFormat(binaryReader.ReadString());
						loginCredential.ConstructedDeckName = binaryReader.ReadString();
						loginCredential.ConstructedDeckIndex = binaryReader.ReadInt32();
						loginCredential.ConstructedStrategyName = binaryReader.ReadString();
						loginCredential.ConstructedAutoQueue = ReadNullableBool(binaryReader);
						loginCredential.ConstructedDryRun = ReadNullableBool(binaryReader);
					}
					if (num >= 5)
					{
						loginCredential.TokenUpdatedAtUtcTicks = binaryReader.ReadInt64();
						loginCredential.Note = binaryReader.ReadString();
						loginCredential.HearthstonePath = binaryReader.ReadString();
						loginCredential.StrategyName = binaryReader.ReadString();
					}
					else
					{
						loginCredential.TokenUpdatedAtUtcTicks = (loginCredential.HasToken ? loginCredential.UpdatedAtUtcTicks : 0);
					}
					if (num >= 6)
					{
						int num3 = binaryReader.ReadInt32();
						for (int j = 0; j < num3; j++)
						{
							LoginSchedulePeriod loginSchedulePeriod = new LoginSchedulePeriod
							{
								StartTime = NormalizeTime(binaryReader.ReadString()),
								EndTime = NormalizeTime(binaryReader.ReadString())
							};
							if (num >= 7)
							{
								loginSchedulePeriod.RunMode = NormalizeRunMode(binaryReader.ReadString());
								loginSchedulePeriod.StrategyName = binaryReader.ReadString();
								loginSchedulePeriod.ConstructedFormat = NormalizeConstructedFormat(binaryReader.ReadString());
								loginSchedulePeriod.ConstructedDeckName = binaryReader.ReadString();
								loginSchedulePeriod.ConstructedDeckIndex = binaryReader.ReadInt32();
								loginSchedulePeriod.ConstructedStrategyName = binaryReader.ReadString();
								if (num >= 9)
								{
									loginSchedulePeriod.ArenaStrategyName = binaryReader.ReadString();
								}
							}
							loginCredential.SchedulePeriods.Add(loginSchedulePeriod);
						}
					}
					if (num >= 8)
					{
						loginCredential.NewcomerTutorialEnabled = binaryReader.ReadBoolean();
					}
					if (num >= 9)
					{
						loginCredential.ArenaStrategyName = binaryReader.ReadString();
					}
					if (num >= 10)
					{
						loginCredential.GameAccountRestrictionState = binaryReader.ReadString();
						loginCredential.GameAccountRestrictionErrorCode = binaryReader.ReadInt32();
						loginCredential.GameAccountRestrictionErrorName = binaryReader.ReadString();
						loginCredential.GameAccountRestrictionDetectedAtUtcTicks = binaryReader.ReadInt64();
					}
					if (num >= 11)
					{
						loginCredential.RemoteAccountId = binaryReader.ReadString();
					}
					if (num >= 12)
					{
						loginCredential.AccountExpiresAtUtcTicks = Math.Max(0L, binaryReader.ReadInt64());
					}
					if (num >= 13)
					{
						loginCredential.ArenaUndergroundPending = binaryReader.ReadBoolean();
					}
					if (num >= 14)
					{
						loginCredential.GoldStudioMetadata = binaryReader.ReadString();
					}
					loginCredential.ConstructedStrategyName = NormalizeRetiredConstructedStrategy(loginCredential.ConstructedStrategyName);
					loginCredential.SchedulePeriods = NormalizeSchedulePeriods(loginCredential.SchedulePeriods, loginCredential.RunStartTime, loginCredential.RunEndTime, loginCredential);
					SyncLegacySchedule(loginCredential);
					credentialState.Accounts.Add(loginCredential);
				}
				if (num < 14)
				{
					SaveStateUnsafe(credentialState);
				}
				return credentialState;
			}
			}
		}
		catch
		{
			return new CredentialState();
		}
	}

	private static void SaveStateUnsafe(CredentialState state)
	{
		byte[] clearBytes;
		using (MemoryStream memoryStream = new MemoryStream())
		{
			using (BinaryWriter binaryWriter = new BinaryWriter(memoryStream, Encoding.UTF8, leaveOpen: true))
			{
				binaryWriter.Write("HsAuto.LoginCredential");
				binaryWriter.Write(14);
				binaryWriter.Write(state.ActiveAccountId ?? "");
				binaryWriter.Write(state.Accounts.Count);
				foreach (LoginCredential account in state.Accounts)
				{
					account.SchedulePeriods = NormalizeSchedulePeriods(account.SchedulePeriods, account.RunStartTime, account.RunEndTime, account);
					SyncLegacySchedule(account);
					binaryWriter.Write(account.Id ?? "");
					binaryWriter.Write(account.Account ?? "");
					binaryWriter.Write(account.Region ?? "CN");
					binaryWriter.Write(account.Token ?? "");
					binaryWriter.Write(account.UpdatedAtUtcTicks);
					binaryWriter.Write(account.AutoRunEnabled);
					binaryWriter.Write(NormalizeTime(account.RunStartTime));
					binaryWriter.Write(NormalizeTime(account.RunEndTime));
					binaryWriter.Write(NormalizeRunMode(account.RunMode));
					binaryWriter.Write(NormalizeConstructedFormat(account.ConstructedFormat));
					binaryWriter.Write(account.ConstructedDeckName ?? "");
					binaryWriter.Write(account.ConstructedDeckIndex);
					binaryWriter.Write(NormalizeRetiredConstructedStrategy(account.ConstructedStrategyName));
					WriteNullableBool(binaryWriter, account.ConstructedAutoQueue);
					WriteNullableBool(binaryWriter, account.ConstructedDryRun);
					binaryWriter.Write(account.TokenUpdatedAtUtcTicks);
					binaryWriter.Write(account.Note ?? "");
					binaryWriter.Write(account.HearthstonePath ?? "");
					binaryWriter.Write(account.StrategyName ?? "");
					binaryWriter.Write(account.SchedulePeriods.Count);
					foreach (LoginSchedulePeriod schedulePeriod in account.SchedulePeriods)
					{
						binaryWriter.Write(NormalizeTime(schedulePeriod.StartTime));
						binaryWriter.Write(NormalizeTime(schedulePeriod.EndTime));
						binaryWriter.Write(NormalizeRunMode(schedulePeriod.RunMode));
						binaryWriter.Write(schedulePeriod.StrategyName ?? "");
						binaryWriter.Write(NormalizeConstructedFormat(schedulePeriod.ConstructedFormat));
						binaryWriter.Write(schedulePeriod.ConstructedDeckName ?? "");
						binaryWriter.Write(schedulePeriod.ConstructedDeckIndex);
						binaryWriter.Write(NormalizeRetiredConstructedStrategy(schedulePeriod.ConstructedStrategyName));
						binaryWriter.Write(schedulePeriod.ArenaStrategyName ?? "");
					}
					binaryWriter.Write(account.NewcomerTutorialEnabled);
					binaryWriter.Write(account.ArenaStrategyName ?? "");
					binaryWriter.Write(account.GameAccountRestrictionState ?? "");
					binaryWriter.Write(account.GameAccountRestrictionErrorCode);
					binaryWriter.Write(account.GameAccountRestrictionErrorName ?? "");
					binaryWriter.Write(account.GameAccountRestrictionDetectedAtUtcTicks);
					binaryWriter.Write(account.RemoteAccountId ?? "");
					binaryWriter.Write(Math.Max(0L, account.AccountExpiresAtUtcTicks));
					binaryWriter.Write(account.ArenaUndergroundPending);
					binaryWriter.Write(account.GoldStudioMetadata ?? "");
				}
			}
			clearBytes = memoryStream.ToArray();
		}
		string directoryName = Path.GetDirectoryName(FilePath);
		if (!string.IsNullOrEmpty(directoryName))
		{
			Directory.CreateDirectory(directoryName);
		}
		string text = FilePath + ".tmp";
		File.WriteAllBytes(text, Protect(clearBytes));
		if (File.Exists(FilePath))
		{
			File.Delete(FilePath);
		}
		File.Move(text, FilePath);
	}

	private static LoginCredential? Clone(LoginCredential? credential)
	{
		if (credential != null)
		{
			return new LoginCredential
			{
				Id = credential.Id,
				RemoteAccountId = (credential.RemoteAccountId ?? ""),
				GoldStudioMetadata = (credential.GoldStudioMetadata ?? ""),
				Account = credential.Account,
				Region = credential.Region,
				Token = credential.Token,
				UpdatedAtUtcTicks = credential.UpdatedAtUtcTicks,
				TokenUpdatedAtUtcTicks = credential.TokenUpdatedAtUtcTicks,
				AccountExpiresAtUtcTicks = Math.Max(0L, credential.AccountExpiresAtUtcTicks),
				Note = (credential.Note ?? ""),
				HearthstonePath = (credential.HearthstonePath ?? ""),
				AutoRunEnabled = credential.AutoRunEnabled,
				RunStartTime = NormalizeTime(credential.RunStartTime),
				RunEndTime = NormalizeTime(credential.RunEndTime),
				SchedulePeriods = NormalizeSchedulePeriods(credential.SchedulePeriods, credential.RunStartTime, credential.RunEndTime, credential),
				RunMode = NormalizeRunMode(credential.RunMode),
				StrategyName = (credential.StrategyName ?? ""),
				ConstructedFormat = NormalizeConstructedFormat(credential.ConstructedFormat),
				ConstructedDeckName = (credential.ConstructedDeckName ?? ""),
				ConstructedDeckIndex = credential.ConstructedDeckIndex,
				ConstructedStrategyName = NormalizeRetiredConstructedStrategy(credential.ConstructedStrategyName),
				ArenaStrategyName = (credential.ArenaStrategyName ?? ""),
				ArenaUndergroundPending = credential.ArenaUndergroundPending,
				ConstructedAutoQueue = credential.ConstructedAutoQueue,
				ConstructedDryRun = credential.ConstructedDryRun,
				NewcomerTutorialEnabled = credential.NewcomerTutorialEnabled,
				GameAccountRestrictionState = (credential.GameAccountRestrictionState ?? ""),
				GameAccountRestrictionErrorCode = credential.GameAccountRestrictionErrorCode,
				GameAccountRestrictionErrorName = (credential.GameAccountRestrictionErrorName ?? ""),
				GameAccountRestrictionDetectedAtUtcTicks = credential.GameAccountRestrictionDetectedAtUtcTicks
			};
		}
		return null;
	}

	public static string NormalizeRetiredConstructedStrategy(string? value)
	{
		switch (value?.Trim())
		{
		case "狂野快攻暗牧策略":
		case "BuiltInWildAggroShadowPriest":
		case "BuiltInHbEvenShaman":
		case "狂野暗牧":
		case "偶数萨":
			return "BuiltInConstructedBasic";
		case "最强AI 2.1":
		case "最强AI2.1":
		case "最强AI4.0":
			return "NeteaseFileConstructed";
		default:
			return value ?? "";
		}
	}

	private static List<LoginSchedulePeriod> NormalizeSchedulePeriods(IEnumerable<LoginSchedulePeriod>? periods, string? fallbackStart, string? fallbackEnd, LoginCredential? profileDefaults = null)
	{
		List<LoginSchedulePeriod> list = (from @group in (from period in periods ?? Enumerable.Empty<LoginSchedulePeriod>()
				where period != null
				select new LoginSchedulePeriod
				{
					StartTime = NormalizeTime(period.StartTime),
					EndTime = NormalizeTime(period.EndTime),
					RunMode = NormalizeRunMode((!string.IsNullOrWhiteSpace(period.RunMode)) ? period.RunMode : profileDefaults?.RunMode),
					StrategyName = ((!string.IsNullOrWhiteSpace(period.StrategyName)) ? period.StrategyName.Trim() : (profileDefaults?.StrategyName ?? "")),
					ConstructedFormat = NormalizeConstructedFormat((!string.IsNullOrWhiteSpace(period.ConstructedFormat)) ? period.ConstructedFormat : profileDefaults?.ConstructedFormat),
					ConstructedDeckName = ((!string.IsNullOrWhiteSpace(period.ConstructedDeckName)) ? period.ConstructedDeckName.Trim() : ((period.ConstructedDeckIndex >= 0) ? "" : (profileDefaults?.ConstructedDeckName ?? ""))),
					ConstructedDeckIndex = ((!string.IsNullOrWhiteSpace(period.ConstructedDeckName)) ? (-1) : ((period.ConstructedDeckIndex >= 0) ? period.ConstructedDeckIndex : (profileDefaults?.ConstructedDeckIndex ?? (-1)))),
					ConstructedStrategyName = NormalizeRetiredConstructedStrategy((!string.IsNullOrWhiteSpace(period.ConstructedStrategyName)) ? period.ConstructedStrategyName.Trim() : (profileDefaults?.ConstructedStrategyName ?? "")),
					ArenaStrategyName = ((!string.IsNullOrWhiteSpace(period.ArenaStrategyName)) ? period.ArenaStrategyName.Trim() : (profileDefaults?.ArenaStrategyName ?? ""))
				}).GroupBy((LoginSchedulePeriod period) => period.StartTime + "|" + period.EndTime, StringComparer.Ordinal)
			select @group.First()).Take(32).ToList();
		if (list.Count == 0)
		{
			list.Add(new LoginSchedulePeriod
			{
				StartTime = NormalizeTime(fallbackStart),
				EndTime = NormalizeTime(fallbackEnd),
				RunMode = NormalizeRunMode(profileDefaults?.RunMode),
				StrategyName = (profileDefaults?.StrategyName ?? ""),
				ConstructedFormat = NormalizeConstructedFormat(profileDefaults?.ConstructedFormat),
				ConstructedDeckName = (profileDefaults?.ConstructedDeckName ?? ""),
				ConstructedDeckIndex = (profileDefaults?.ConstructedDeckIndex ?? (-1)),
				ConstructedStrategyName = (profileDefaults?.ConstructedStrategyName ?? ""),
				ArenaStrategyName = (profileDefaults?.ArenaStrategyName ?? "")
			});
		}
		return list;
	}

	private static void SyncLegacySchedule(LoginCredential credential)
	{
		LoginSchedulePeriod loginSchedulePeriod = credential.SchedulePeriods.First();
		credential.RunStartTime = NormalizeTime(loginSchedulePeriod.StartTime);
		credential.RunEndTime = NormalizeTime(loginSchedulePeriod.EndTime);
	}

	private static bool? ReadNullableBool(BinaryReader reader)
	{
		return reader.ReadByte() switch
		{
			1 => (bool?)true, 
			2 => false, 
			_ => null, 
		};
	}

	private static void WriteNullableBool(BinaryWriter writer, bool? value)
	{
		writer.Write((byte)(value.HasValue ? ((byte)(value.Value ? 1u : 2u)) : 0));
	}

	private static string NormalizeTime(string? value)
	{
		if (!TimeSpan.TryParse(value, out var result))
		{
			return "00:00:00";
		}
		return result.ToString("hh\\:mm\\:ss");
	}

	private static string NormalizeRunMode(string? value)
	{
		string text = (value ?? "").Trim();
		bool flag = text.Equals("BattlegroundsDuos", StringComparison.OrdinalIgnoreCase);
		if (!flag)
		{
			bool flag2 = ((text == "酒馆双人" || text == "酒馆战棋（双人）") ? true : false);
			flag = flag2;
		}
		if (flag)
		{
			return "BattlegroundsDuos";
		}
		if (text.Equals("Constructed", StringComparison.OrdinalIgnoreCase) || text.Equals("传统对战", StringComparison.OrdinalIgnoreCase))
		{
			return "Constructed";
		}
		if (text.Equals("Battlegrounds", StringComparison.OrdinalIgnoreCase) || text.Equals("酒馆战棋", StringComparison.OrdinalIgnoreCase))
		{
			return "Battlegrounds";
		}
		if (text.Equals("ArenaUnderground", StringComparison.OrdinalIgnoreCase) || text.Equals("UndergroundArena", StringComparison.OrdinalIgnoreCase) || text.Equals("地下竞技场", StringComparison.OrdinalIgnoreCase))
		{
			return "ArenaUnderground";
		}
		if (text.Equals("ArenaNormal", StringComparison.OrdinalIgnoreCase) || text.Equals("NormalArena", StringComparison.OrdinalIgnoreCase) || text.Equals("Arena", StringComparison.OrdinalIgnoreCase) || text.Equals("地上竞技场", StringComparison.OrdinalIgnoreCase))
		{
			return "ArenaNormal";
		}
		return "";
	}

	private static string NormalizeConstructedFormat(string? value)
	{
		string text = (value ?? "").Trim();
		if (text.Equals("Wild", StringComparison.OrdinalIgnoreCase) || text.Equals("狂野", StringComparison.OrdinalIgnoreCase) || text.Equals("狂野模式", StringComparison.OrdinalIgnoreCase))
		{
			return "Wild";
		}
		if (text.Equals("Casual", StringComparison.OrdinalIgnoreCase) || text.Equals("休闲", StringComparison.OrdinalIgnoreCase) || text.Equals("休闲模式", StringComparison.OrdinalIgnoreCase))
		{
			return "Casual";
		}
		if (text.Equals("Standard", StringComparison.OrdinalIgnoreCase) || text.Equals("标准", StringComparison.OrdinalIgnoreCase) || text.Equals("标准模式", StringComparison.OrdinalIgnoreCase))
		{
			return "Standard";
		}
		return "";
	}

	private static T WithStoreLock<T>(Func<T> action)
	{
		using Mutex mutex = new Mutex(initiallyOwned: false, "Local\\HsAuto.LoginCredentialStore");
		bool flag = false;
		try
		{
			try
			{
				flag = mutex.WaitOne(TimeSpan.FromSeconds(5.0));
			}
			catch (AbandonedMutexException)
			{
				flag = true;
			}
			if (!flag)
			{
				throw new TimeoutException("Timed out waiting for the login credential store.");
			}
			return action();
		}
		finally
		{
			if (flag)
			{
				mutex.ReleaseMutex();
			}
		}
	}

	private static void DeleteFilesUnsafe()
	{
		if (File.Exists(FilePath))
		{
			File.Delete(FilePath);
		}
		string path = FilePath + ".tmp";
		if (File.Exists(path))
		{
			File.Delete(path);
		}
	}

	private static byte[] Protect(byte[] clearBytes)
	{
		DataBlob dataIn = CreateBlob(clearBytes);
		DataBlob optionalEntropy = CreateBlob(OptionalEntropy);
		try
		{
			if (!CryptProtectData(ref dataIn, "HsAuto login credential", ref optionalEntropy, IntPtr.Zero, IntPtr.Zero, 1u, out var dataOut))
			{
				throw new CryptographicException(Marshal.GetLastWin32Error());
			}
			try
			{
				byte[] array = new byte[dataOut.Size];
				Marshal.Copy(dataOut.Data, array, 0, dataOut.Size);
				return array;
			}
			finally
			{
				LocalFree(dataOut.Data);
			}
		}
		finally
		{
			FreeBlob(dataIn);
			FreeBlob(optionalEntropy);
		}
	}

	private static byte[] Unprotect(byte[] protectedBytes)
	{
		DataBlob dataIn = CreateBlob(protectedBytes);
		DataBlob optionalEntropy = CreateBlob(OptionalEntropy);
		try
		{
			if (!CryptUnprotectData(ref dataIn, IntPtr.Zero, ref optionalEntropy, IntPtr.Zero, IntPtr.Zero, 1u, out var dataOut))
			{
				throw new CryptographicException(Marshal.GetLastWin32Error());
			}
			try
			{
				byte[] array = new byte[dataOut.Size];
				Marshal.Copy(dataOut.Data, array, 0, dataOut.Size);
				return array;
			}
			finally
			{
				LocalFree(dataOut.Data);
			}
		}
		finally
		{
			FreeBlob(dataIn);
			FreeBlob(optionalEntropy);
		}
	}

	private static DataBlob CreateBlob(byte[] bytes)
	{
		DataBlob result = new DataBlob
		{
			Size = bytes.Length,
			Data = Marshal.AllocHGlobal(bytes.Length)
		};
		Marshal.Copy(bytes, 0, result.Data, bytes.Length);
		return result;
	}

	private static void FreeBlob(DataBlob blob)
	{
		if (blob.Data != IntPtr.Zero)
		{
			Marshal.FreeHGlobal(blob.Data);
		}
	}

	[DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool CryptProtectData(ref DataBlob dataIn, string dataDescription, ref DataBlob optionalEntropy, nint reserved, nint prompt, uint flags, out DataBlob dataOut);

	[DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool CryptUnprotectData(ref DataBlob dataIn, nint dataDescription, ref DataBlob optionalEntropy, nint reserved, nint prompt, uint flags, out DataBlob dataOut);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern nint LocalFree(nint memory);
}
