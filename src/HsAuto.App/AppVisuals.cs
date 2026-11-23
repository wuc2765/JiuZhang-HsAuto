using System;
using System.Drawing;
using System.IO;

namespace HsAuto.App;

internal static class AppVisuals
{
	public static readonly Color PrimaryButtonColor = Color.FromArgb(37, 99, 235);

	public static readonly Color PrimaryButtonTextColor = Color.White;

	public static Icon CreateApplicationIcon(bool premium = false)
	{
		using Stream stream = typeof(AppVisuals).Assembly.GetManifestResourceStream(premium ? "HsAuto.App.Assets.bai-premium.ico" : "HsAuto.App.Assets.hsauto.ico") ?? throw new InvalidOperationException("HsAuto application icon resource was not found.");
		using Icon icon = new Icon(stream);
		return (Icon)icon.Clone();
	}
}
