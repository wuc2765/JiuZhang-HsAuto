using System.Windows.Forms;

namespace HsAuto.App;

internal sealed class BufferedTabControl : TabControl
{
	public BufferedTabControl()
	{
		SetStyle(ControlStyles.ResizeRedraw | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, value: true);
		UpdateStyles();
	}
}
