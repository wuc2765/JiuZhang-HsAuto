using System;
using System.Drawing;
using System.Windows.Forms;

namespace HsAuto.App;

internal sealed class SettingsGroupPanel : Panel
{
	private readonly Label _title;

	private readonly FlowLayoutPanel _options;

	private bool _arranging;

	public SettingsGroupPanel(Label title, FlowLayoutPanel options)
	{
		_title = title;
		_options = options;
		title.Dock = DockStyle.None;
		options.Dock = DockStyle.None;
		options.AutoSize = false;
		Controls.Add(title);
		Controls.Add(options);
		title.SizeChanged += (object? _, EventArgs _) =>
		{
			PerformLayout();
		};
		options.Layout += (object? _, LayoutEventArgs _) =>
		{
			PerformLayout();
		};
	}

	protected override void OnLayout(LayoutEventArgs e)
	{
		if (_arranging || _title == null || _options == null)
		{
			return;
		}
		_arranging = true;
		try
		{
			base.OnLayout(e);
			int width = Math.Max(1, ClientSize.Width - Padding.Horizontal);
			_title.Location = new Point(Padding.Left, Padding.Top + _title.Margin.Top);
			int num = _title.Bottom + _title.Margin.Bottom;
			int height = _options.GetPreferredSize(new Size(width, 0)).Height;
			_options.Bounds = new Rectangle(Padding.Left, num, width, height);
			Height = num + height + Padding.Bottom + Height - ClientSize.Height;
		}
		finally
		{
			_arranging = false;
		}
	}
}
