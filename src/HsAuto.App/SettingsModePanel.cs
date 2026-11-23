using System;
using System.Drawing;
using System.Windows.Forms;

namespace HsAuto.App;

internal sealed class SettingsModePanel(Func<int> getDpi) : Panel
{
	private bool _arranging;

	protected override void OnControlAdded(ControlEventArgs e)
	{
		e.Control.Dock = DockStyle.None;
		e.Control.SizeChanged += ChildSizeChanged;
		base.OnControlAdded(e);
	}

	protected override void OnControlRemoved(ControlEventArgs e)
	{
		e.Control.SizeChanged -= ChildSizeChanged;
		base.OnControlRemoved(e);
	}

	private void ChildSizeChanged(object? sender, EventArgs e)
	{
		PerformLayout();
	}

	protected override void OnLayout(LayoutEventArgs e)
	{
		if (_arranging)
		{
			return;
		}
		_arranging = true;
		try
		{
			base.OnLayout(e);
			bool flag = (float)ClientSize.Width < (float)(1120 * getDpi()) / 96f;
			int num = 0;
			int num2 = 0;
			for (int i = 0; i < Controls.Count; i++)
			{
				Control control = Controls[i];
				int num3 = ((!flag) ? (ClientSize.Width * i / Controls.Count) : 0);
				int num4 = (flag ? ClientSize.Width : (ClientSize.Width * (i + 1) / Controls.Count));
				control.Width = Math.Max(1, num4 - num3 - control.Margin.Horizontal);
				control.PerformLayout();
				control.Location = new Point(num3 + control.Margin.Left, num + control.Margin.Top);
				int num5 = control.Height + control.Margin.Vertical;
				if (flag)
				{
					num += num5;
				}
				num2 = (flag ? num : Math.Max(num2, num5));
			}
			Height = num2;
		}
		finally
		{
			_arranging = false;
		}
	}
}
