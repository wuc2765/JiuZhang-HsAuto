using System;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace HsAuto.App.Bai;

internal static class BaiChannel
{
	public const string Origin = "https://hskeeper.local";

	public static bool SoftwareUpdatesEnabled => false;

	public static string DisplayVersion => typeof(Form1).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
		?? typeof(Form1).Assembly.GetName().Version.ToString(3);

	public static string WebRoot => Path.Combine(AppContext.BaseDirectory, "Bai", "Web");

	public static bool IsTrustedDocument(string source)
	{
		bool flag = Uri.TryCreate(source, UriKind.Absolute, out Uri result) && result.Scheme == "https" && result.Host == "hskeeper.local" && result.IsDefaultPort;
		if (flag)
		{
			string absolutePath = result.AbsolutePath;
			flag = absolutePath == "/index.html";
		}
		return flag;
	}

	public static async Task InitializeAsync(WebView2 view, string page)
	{
		if (!File.Exists(Path.Combine(WebRoot, page)))
		{
			throw new FileNotFoundException("界面文件缺失，请重新解压完整酒章安装包。");
		}
		string userDataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HsAuto", "Bai", "WebView2");
		CoreWebView2Environment environment = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
		if (view.IsDisposed)
		{
			return;
		}
		await view.EnsureCoreWebView2Async(environment);
		if (!view.IsDisposed)
		{
			CoreWebView2 coreWebView = view.CoreWebView2;
			coreWebView.SetVirtualHostNameToFolderMapping("hskeeper.local", WebRoot, CoreWebView2HostResourceAccessKind.DenyCors);
			coreWebView.Settings.AreHostObjectsAllowed = false;
			coreWebView.Settings.AreDefaultContextMenusEnabled = false;
			coreWebView.Settings.IsStatusBarEnabled = false;
			coreWebView.Settings.IsZoomControlEnabled = false;
			coreWebView.Settings.AreDevToolsEnabled = false;
			coreWebView.Settings.IsNonClientRegionSupportEnabled = true;
			coreWebView.NavigationStarting += (object? _, CoreWebView2NavigationStartingEventArgs e) =>
			{
				e.Cancel = !IsTrustedDocument(e.Uri);
			};
			coreWebView.FrameNavigationStarting += (object? _, CoreWebView2NavigationStartingEventArgs e) =>
			{
				e.Cancel = true;
			};
			coreWebView.NewWindowRequested += (object? _, CoreWebView2NewWindowRequestedEventArgs e) =>
			{
				e.Handled = true;
			};
			coreWebView.PermissionRequested += (object? _, CoreWebView2PermissionRequestedEventArgs e) =>
			{
				e.State = CoreWebView2PermissionState.Deny;
			};
			coreWebView.DownloadStarting += (object? _, CoreWebView2DownloadStartingEventArgs e) =>
			{
				e.Cancel = true;
			};
			await coreWebView.AddScriptToExecuteOnDocumentCreatedAsync("document.addEventListener('DOMContentLoaded',()=>{document.title=" + JsonSerializer.Serialize(RuntimeImageLauncher.WindowTitle) + ";},{once:true});");
		}
	}
}
