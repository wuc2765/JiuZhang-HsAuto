using System;
using System.Collections.Generic;

namespace HsAuto.App;

public sealed class AccountConsoleBackup
{
	public string Format { get; set; } = "HsAuto.AccountConsoleBackup";

	public int Version { get; set; } = 1;

	public DateTimeOffset ExportedAt { get; set; } = DateTimeOffset.Now;

	public Dictionary<string, string> ColumnHeaders { get; set; } = new Dictionary<string, string>();

	public List<AccountConsoleBackupEntry> Accounts { get; set; } = new List<AccountConsoleBackupEntry>();
}
