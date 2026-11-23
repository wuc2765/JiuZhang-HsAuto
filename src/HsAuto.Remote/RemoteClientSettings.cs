namespace HsAuto.Remote;

public sealed class RemoteClientSettings
{
	public bool AutoManageQuests { get; set; } = true;

	public bool ShrinkHearthstoneWindowOnLaunch { get; set; }

	public bool? SoftwareAutoUpdateEnabled { get; set; }

	public bool? BattleNetMaintenanceEnabled { get; set; }
}
