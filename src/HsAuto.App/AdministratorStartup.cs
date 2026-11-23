using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Windows.Forms;

namespace HsAuto.App;

internal static class AdministratorStartup
{
	public static bool EnsureElevated(string[] args)
	{
		using WindowsIdentity ntIdentity = WindowsIdentity.GetCurrent();
		if (new WindowsPrincipal(ntIdentity).IsInRole(WindowsBuiltInRole.Administrator))
		{
			return true;
		}
		try
		{
			string? text = Environment.ProcessPath ?? throw new InvalidOperationException("无法定位脚本启动程序。");
			ProcessStartInfo processStartInfo = new ProcessStartInfo(text)
			{
				UseShellExecute = true,
				Verb = "runas",
				WorkingDirectory = Environment.CurrentDirectory
			};
			if (Path.GetFileNameWithoutExtension(text).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
			{
				processStartInfo.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
			}
			foreach (string item in args)
			{
				processStartInfo.ArgumentList.Add(item);
			}
			using (Process.Start(processStartInfo))
			{
			}
		}
		catch (Exception ex) when ((ex is Win32Exception || ex is InvalidOperationException) ? true : false)
		{
			MessageBox.Show("脚本需要管理员权限才能启动，请允许 Windows 的管理员权限请求。\n" + ex.Message, "HsAuto 启动失败", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
		}
		return false;
	}
}
