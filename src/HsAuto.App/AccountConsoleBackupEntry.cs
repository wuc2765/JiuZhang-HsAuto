using System.Collections.Generic;
using System.Text.Json;
using HsAuto.Core.Automation;
using HsAuto.Login;

namespace HsAuto.App;

public sealed class AccountConsoleBackupEntry
{
	public LoginCredential Configuration { get; set; } = new LoginCredential();

	public AccountProgressSummary? Progress { get; set; }

	public Dictionary<string, JsonElement> Columns { get; set; } = new Dictionary<string, JsonElement>();

	public bool ConfigurationOnly { get; set; }
}
