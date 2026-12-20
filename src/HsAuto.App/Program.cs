using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using HsAuto.App.Local;
using HsAuto.Core.Automation;
using HsAuto.Core.Maintenance;
using HsAuto.Security;

namespace HsAuto.App;

internal static class Program
{
	[STAThread]
	private static void Main(string[] args)
	{
		if (args.Length == 6 && args[0] == "--watchdog")
		{
			IndependentWatchdog.Run(args[1], args[2], int.Parse(args[3]), int.Parse(args[4]), int.Parse(args[5]));
			return;
		}
		if (!AdministratorStartup.EnsureElevated(args))
		{
			return;
		}
		ApplicationConfiguration.Initialize();
		PackageIntegrityResult packageIntegrityResult = PackageIntegrityResult.Passed();
		if (!packageIntegrityResult.Success)
		{
			MessageBox.Show(packageIntegrityResult.Message, "HsAuto 安全校验失败", MessageBoxButtons.OK, MessageBoxIcon.Hand);
		}
		else
		{
			if (TryExecuteSinglePurposeCommand(args))
			{
				return;
			}
			RuntimeImageLaunchPreparation runtimeImageLaunchPreparation = RuntimeImageLauncher.Prepare(args);
			if (runtimeImageLaunchPreparation.ShouldExit)
			{
				if (!string.IsNullOrWhiteSpace(runtimeImageLaunchPreparation.Error))
				{
					MessageBox.Show(runtimeImageLaunchPreparation.Error, "HsAuto 启动失败", MessageBoxButtons.OK, MessageBoxIcon.Hand);
				}
				return;
			}
			args = runtimeImageLaunchPreparation.Arguments;
			if (TryExecuteSinglePurposeCommand(args))
			{
				return;
			}
			string text = null;
			for (int i = 0; i + 1 < args.Length; i++)
			{
				if (string.Equals(args[i], "--recover-account", StringComparison.OrdinalIgnoreCase))
				{
					text = args[i + 1];
					break;
				}
			}
			string name = "Local\\HsAuto.Controller." + ComputeInstanceScope();
			bool createdNew;
			using (new Mutex(initiallyOwned: true, name, out createdNew))
			{
				if (!createdNew)
				{
					if (string.IsNullOrWhiteSpace(text))
					{
						MessageBox.Show("HsAuto 控制台已经在运行中，请在当前窗口里管理多账号。", "HsAuto 已启动", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
					}
					return;
				}
				RetiredPackageCleanup.TryRemoveLegacyProxyRuntime(AppContext.BaseDirectory);
				LogCleanupResult startupLogCleanup = StartupLogMaintenance.CleanupApplicationLogs(DateTime.UtcNow);
				LocalRuntimeSession localSession = LocalRuntimeSession.Create();
				Application.Run(new Form1(text, updatePluginOnStartup: true, startRuntimeServices: true, localSession, startupLogCleanup));
			}
		}
	}

	private static bool TryExecuteSinglePurposeCommand(string[] args)
	{
		for (int i = 0; i < args.Length; i++)
		{
			if (string.Equals(args[i], NeteaseDirectAuthenticationWorker.Command, StringComparison.OrdinalIgnoreCase))
			{
				Environment.ExitCode = NeteaseDirectAuthenticationWorker.Run();
				return true;
			}
		}
		if (ScriptRepairCommand.TryExecute(args, out var exitCode))
		{
			Environment.ExitCode = exitCode;
			return true;
		}
		if (!NeteaseBoxLegendRankPatchCommand.TryExecute(args, out var exitCode2))
		{
			return false;
		}
		Environment.ExitCode = exitCode2;
		return true;
	}

	private static string ComputeInstanceScope()
	{
		string s = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();
		return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).Substring(0, 16);
	}

}
