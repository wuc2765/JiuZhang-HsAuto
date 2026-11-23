using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using HsAuto.Login;

namespace HsAuto.App;

public static class AccountConsoleBackupCodec
{
	private static readonly JsonSerializerOptions Options = new JsonSerializerOptions
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		PropertyNameCaseInsensitive = true,
		WriteIndented = true,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
	};

	public static byte[] Serialize(AccountConsoleBackup backup)
	{
		return JsonSerializer.SerializeToUtf8Bytes(backup, Options);
	}

	public static bool IsJson(string input)
	{
		string text = input.TrimStart('\ufeff', ' ', '\r', '\n', '\t');
		if (!text.StartsWith('{'))
		{
			return text.StartsWith('[');
		}
		return true;
	}

	public static AccountConsoleBackup Parse(string input)
	{
		if (input.Length > 16777216)
		{
			throw new InvalidDataException("JSON 超过 16 MB，请分批导入。");
		}
		try
		{
			input = input.TrimStart('\ufeff', ' ', '\r', '\n', '\t');
			using JsonDocument jsonDocument = JsonDocument.Parse(input);
			AccountConsoleBackup accountConsoleBackup;
			if (jsonDocument.RootElement.ValueKind == JsonValueKind.Array)
			{
				accountConsoleBackup = new AccountConsoleBackup();
				foreach (JsonElement item in jsonDocument.RootElement.EnumerateArray())
				{
					LoginCredential configuration = item.Deserialize<LoginCredential>(Options) ?? throw new InvalidDataException("JSON 账号记录为空。");
					accountConsoleBackup.Accounts.Add(new AccountConsoleBackupEntry
					{
						Configuration = configuration,
						ConfigurationOnly = true
					});
				}
			}
			else
			{
				if (!jsonDocument.RootElement.TryGetProperty("format", out var value) || value.GetString() != "HsAuto.AccountConsoleBackup" || !jsonDocument.RootElement.TryGetProperty("version", out var value2) || value2.GetInt32() != 1)
				{
					throw new InvalidDataException("不支持的账号 JSON 格式或版本，请粘贴“导出所有账号信息”生成的完整内容。");
				}
				accountConsoleBackup = jsonDocument.RootElement.Deserialize<AccountConsoleBackup>(Options) ?? throw new InvalidDataException("JSON 备份为空。");
			}
			bool flag = accountConsoleBackup.Accounts == null;
			if (!flag)
			{
				int count = accountConsoleBackup.Accounts.Count;
				bool flag2 = ((count > 10000 || count == 0) ? true : false);
				flag = flag2;
			}
			if (flag)
			{
				throw new InvalidDataException("JSON 必须包含 1 至 10000 个账号。");
			}
			foreach (AccountConsoleBackupEntry account in accountConsoleBackup.Accounts)
			{
				if (account?.Configuration == null)
				{
					throw new InvalidDataException("JSON 账号配置缺失。");
				}
				Validate(account.Configuration);
			}
			return accountConsoleBackup;
		}
		catch (Exception ex) when ((ex is JsonException || ex is InvalidOperationException || ex is FormatException || ex is OverflowException) ? true : false)
		{
			throw new InvalidDataException("JSON 格式无效，请粘贴完整的账号备份内容。");
		}
	}

	public static LoginCredential PrepareImport(AccountConsoleBackupEntry entry, IReadOnlyList<LoginCredential> current)
	{
		Validate(entry.Configuration);
		LoginCredential imported = JsonSerializer.Deserialize<LoginCredential>(JsonSerializer.Serialize(entry.Configuration, Options), Options);
		imported.Account = imported.Account.Trim();
		imported.Region = LoginCredentialStore.ResolveRegion(imported.Region, imported.Token);
		LoginCredential loginCredential = current.FirstOrDefault((LoginCredential a) => a.Account.Equals(imported.Account, StringComparison.OrdinalIgnoreCase) && a.Region.Equals(imported.Region, StringComparison.OrdinalIgnoreCase));
		string tokenOwnerKey = LoginCredentialStore.GetTokenOwnerKey(imported.Token);
		if (loginCredential != null && loginCredential.HasToken && tokenOwnerKey.Length > 0 && !tokenOwnerKey.Equals(LoginCredentialStore.GetTokenOwnerKey(loginCredential.Token), StringComparison.OrdinalIgnoreCase))
		{
			throw new InvalidDataException("Token 与该账号原有身份不一致，已跳过。");
		}
		if (tokenOwnerKey.Length > 0 && LoginCredentialStore.HasTokenOwnerConflict(current, loginCredential?.Id, imported.Account, imported.Region, tokenOwnerKey))
		{
			throw new InvalidDataException("Token 已属于另一个账号，已跳过。");
		}
		if (entry.ConfigurationOnly && loginCredential != null)
		{
			string token = imported.Token;
			imported = JsonSerializer.Deserialize<LoginCredential>(JsonSerializer.Serialize(loginCredential, Options), Options);
			if (!string.IsNullOrWhiteSpace(token))
			{
				imported.Token = token;
			}
		}
		else
		{
			imported.Id = loginCredential?.Id ?? Guid.NewGuid().ToString("N");
			imported.RemoteAccountId = loginCredential?.RemoteAccountId ?? "";
			imported.GoldStudioMetadata = loginCredential?.GoldStudioMetadata ?? "";
			if (string.IsNullOrWhiteSpace(imported.Token) && loginCredential != null)
			{
				imported.Token = loginCredential.Token;
			}
		}
		if (GameAccountRestrictionClassifier.IsRestrictedState(imported.GameAccountRestrictionState))
		{
			imported.AutoRunEnabled = false;
		}
		return imported;
	}

	private static void Validate(LoginCredential account)
	{
		bool flag = string.IsNullOrWhiteSpace(account.Account) || account.Account.Length > 512 || account.Token == null;
		if (!flag)
		{
			bool flag2;
			switch (account.Region?.Trim().ToUpperInvariant())
			{
			case "CN":
			case "US":
			case "EU":
			case "KR":
				flag2 = true;
				break;
			default:
				flag2 = false;
				break;
			}
			flag = !flag2;
		}
		if (flag)
		{
			throw new InvalidDataException("账号名称或区域无效。");
		}
		if (account.HasToken && string.IsNullOrEmpty(LoginCredentialStore.GetTokenOwnerKey(account.Token)))
		{
			throw new InvalidDataException("账号 Token 格式无效。");
		}
		if (account.AccountExpiresAtUtcTicks < 0 || account.AccountExpiresAtUtcTicks > DateTime.MaxValue.Ticks)
		{
			throw new InvalidDataException("账号到期时间无效。");
		}
		if (!ValidTime(account.RunStartTime) || !ValidTime(account.RunEndTime) || account.SchedulePeriods == null || account.SchedulePeriods.Count > 100 || account.SchedulePeriods.Any((LoginSchedulePeriod p) => p == null || !ValidTime(p.StartTime) || !ValidTime(p.EndTime)))
		{
			throw new InvalidDataException("账号启停时间或多时段配置无效。");
		}
		static bool ValidTime(string? value)
		{
			if (TimeSpan.TryParseExact(value, new string[2] { "hh\\:mm\\:ss", "hh\\:mm" }, CultureInfo.InvariantCulture, out var result) && result >= TimeSpan.Zero)
			{
				return result < TimeSpan.FromDays(1.0);
			}
			return false;
		}
	}
}
