namespace HsAuto.Remote;

public static class RemoteCommandTypes
{
	public const string StartScript = "start_script";

	public const string StopScript = "stop_script";

	public const string StopAfterCurrentGame = "stop_after_current_game";

	public const string ImportDeck = "import_deck";

	public const string DelegateStartScript = "delegate_start_script";

	public const string DelegateStopScript = "delegate_stop_script";

	public const string DelegateSetAutoRun = "delegate_set_auto_run";

	public const string StartClient = "start_client";

	public const string StopClient = "stop_client";

	public const string UpdateAccount = "update_account";

	public const string DeleteAccount = "delete_account";

	public const string MigrateAccount = "migrate_account";

	public const string ImportAccounts = "import_accounts";

	public const string ProvisionServiceAccount = "provision_service_account";

	public const string BeginWebLogin = "begin_web_login";

	public const string RefreshSnapshot = "refresh_snapshot";

	public const string RenameDevice = "rename_device";

	public const string UpdateClientSettings = "update_client_settings";

	public const string UpdateApplication = "update_application";

	public const string LaunchBattleNet = "launch_battlenet";

	public const string LaunchBattleNetOnce = "launch_battlenet_once";

	public static bool IsSupported(string? value)
	{
		switch (value)
		{
		case "start_client":
		case "start_script":
		case "stop_client":
		case "stop_script":
		case "import_deck":
		case "delegate_start_script":
		case "launch_battlenet_once":
		case "delete_account":
		case "update_account":
		case "begin_web_login":
		case "import_accounts":
		case "migrate_account":
		case "launch_battlenet":
		case "refresh_snapshot":
		case "stop_after_current_game":
		case "delegate_stop_script":
		case "provision_service_account":
		case "rename_device":
		case "update_client_settings":
		case "update_application":
			return true;
		default:
			return false;
		}
	}
}
