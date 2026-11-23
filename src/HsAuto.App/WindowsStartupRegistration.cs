using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Xml.Linq;
using Microsoft.Win32;

namespace HsAuto.App;

internal static class WindowsStartupRegistration
{
	internal const string ValueName = "HsAuto.Client";

	private const string RunKeyPath = "Software\\Microsoft\\Windows\\CurrentVersion\\Run";

	private const string PreferenceKeyPath = "Software\\HsAuto";

	public static bool DefaultEnabled
	{
		get
		{
			RegistryKey registryKey = Registry.CurrentUser.OpenSubKey("Software\\HsAuto");
			if (registryKey != null)
			{
				return ReadDefault(registryKey);
			}
			return true;
		}
	}

	private static bool ReadDefault(RegistryKey key)
	{
		using (key)
		{
			return !(key.GetValue("StartWithWindows") is int num) || num != 0;
		}
	}

	public static void SetEnabled(bool enabled, string executablePath, bool preserveOtherInstallation = false)
	{
		if (!OperatingSystem.IsWindows())
		{
			return;
		}
		using WindowsIdentity windowsIdentity = WindowsIdentity.GetCurrent();
		string text = windowsIdentity.User?.Value ?? throw new InvalidOperationException("无法读取当前 Windows 用户。");
		string text2 = "HsAuto.Client." + text;
		dynamic val = null;
		dynamic val2 = null;
		object obj = null;
		try
		{
			val = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", throwOnError: true));
			val.Connect();
			val2 = val.GetFolder("\\");
			if (preserveOtherInstallation)
			{
				dynamic val3 = null;
				try
				{
					val3 = val2.GetTask(text2);
					string text3 = XDocument.Parse((string)val3.Xml).Descendants().FirstOrDefault((XElement e) => e.Name.LocalName == "Command")?.Value;
					if (!string.IsNullOrEmpty(text3) && !string.Equals(Path.GetFullPath(text3), Path.GetFullPath(executablePath), StringComparison.OrdinalIgnoreCase))
					{
						return;
					}
				}
				catch (Exception ex) when (ex.HResult == -2147024894)
				{
				}
				finally
				{
					if ((object)val3 != null)
					{
						Marshal.FinalReleaseComObject((object)val3);
					}
				}
			}
			if (enabled)
			{
				string fullPath = Path.GetFullPath(executablePath);
				if (!File.Exists(fullPath))
				{
					throw new FileNotFoundException("找不到脚本启动程序。", fullPath);
				}
				obj = val2.RegisterTask(text2, BuildTaskXml(fullPath, text), 6, text, null, 3, null);
			}
			else
			{
				try
				{
					val2.DeleteTask(text2, 0);
				}
				catch (Exception ex2) when (ex2.HResult == -2147024894)
				{
				}
			}
			using RegistryKey registryKey = Registry.CurrentUser.OpenSubKey("Software\\Microsoft\\Windows\\CurrentVersion\\Run", writable: true);
			registryKey?.DeleteValue("HsAuto.Client", throwOnMissingValue: false);
			using RegistryKey registryKey2 = Registry.CurrentUser.CreateSubKey("Software\\HsAuto", writable: true);
			registryKey2.SetValue("StartWithWindows", enabled ? 1 : 0, RegistryValueKind.DWord);
		}
		finally
		{
			if (obj != null)
			{
				Marshal.FinalReleaseComObject(obj);
			}
			if ((object)val2 != null)
			{
				Marshal.FinalReleaseComObject((object)val2);
			}
			if ((object)val != null)
			{
				Marshal.FinalReleaseComObject((object)val);
			}
		}
	}

	internal static string BuildTaskXml(string executablePath, string sid)
	{
		XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
		return Element("Task", new object[6]
		{
			new XAttribute("version", "1.2"),
			Element("RegistrationInfo", new object[1] { Element("Description", new object[1] { "当前用户登录后以管理员权限启动 HsAuto。" }) }),
			Element("Triggers", new object[1] { Element("LogonTrigger", new object[2]
			{
				Element("Enabled", new object[1] { "true" }),
				Element("UserId", new object[1] { sid })
			}) }),
			Element("Principals", new object[1] { Element("Principal", new object[4]
			{
				new XAttribute("id", "Author"),
				Element("UserId", new object[1] { sid }),
				Element("LogonType", new object[1] { "InteractiveToken" }),
				Element("RunLevel", new object[1] { "HighestAvailable" })
			}) }),
			Element("Settings", new object[5]
			{
				Element("MultipleInstancesPolicy", new object[1] { "IgnoreNew" }),
				Element("DisallowStartIfOnBatteries", new object[1] { "false" }),
				Element("StopIfGoingOnBatteries", new object[1] { "false" }),
				Element("StartWhenAvailable", new object[1] { "true" }),
				Element("ExecutionTimeLimit", new object[1] { "PT0S" })
			}),
			Element("Actions", new object[2]
			{
				new XAttribute("Context", "Author"),
				Element("Exec", new object[2]
				{
					Element("Command", new object[1] { executablePath }),
					Element("WorkingDirectory", new object[1] { Path.GetDirectoryName(executablePath) })
				})
			})
		}).ToString(SaveOptions.DisableFormatting);
		XElement Element(string name, params object[] content)
		{
			return new XElement(ns + name, content);
		}
	}
}
