using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace HsAuto.App;

internal static class UiLayout
{
	public static FlowLayoutPanel WrappingInline(params Control[] controls)
	{
		FlowLayoutPanel row = new FlowLayoutPanel
		{
			Name = "WrappingInlineSetting",
			AutoSize = true,
			AutoSizeMode = AutoSizeMode.GrowAndShrink,
			WrapContents = true,
			Margin = new Padding(4, 2, 14, 8),
			Padding = new Padding(0, 2, 0, 2)
		};
		foreach (Control control in controls)
		{
			control.Dock = DockStyle.None;
			control.Anchor = AnchorStyles.Top | AnchorStyles.Left;
			control.Margin = new Padding(0, 4, 8, 4);
			if (control is CheckBox or Label)
			{
				control.AutoSize = true;
			}
			row.Controls.Add(control);
		}
		Control? subscribedParent = null;
		row.ParentChanged += (object? _, EventArgs _) =>
		{
			if (subscribedParent != null)
			{
				subscribedParent.ClientSizeChanged -= Resize;
			}
			subscribedParent = row.Parent;
			if (subscribedParent != null)
			{
				subscribedParent.ClientSizeChanged += Resize;
			}
			Resize(null, EventArgs.Empty);
		};
		row.Disposed += (object? _, EventArgs _) =>
		{
			if (subscribedParent != null)
			{
				subscribedParent.ClientSizeChanged -= Resize;
			}
		};
		return row;
		void Resize(object? sender, EventArgs args)
		{
			if (row.Parent != null)
			{
				int num = Math.Max(1, row.Parent.ClientSize.Width - row.Parent.Padding.Horizontal - row.Margin.Horizontal);
				row.MaximumSize = new Size(num, 0);
				foreach (Control control2 in controls)
				{
					control2.MaximumSize = new Size(Math.Max(1, num - control2.Margin.Horizontal), 0);
				}
			}
		}
	}

	public static TableLayoutPanel Inline(params Control[] controls)
	{
		TableLayoutPanel row = new TableLayoutPanel
		{
			Name = "InlineSetting",
			AutoSize = true,
			AutoSizeMode = AutoSizeMode.GrowAndShrink,
			ColumnCount = controls.Length,
			RowCount = 1,
			Margin = new Padding(4, 2, 14, 8),
			Padding = new Padding(0, 2, 0, 2)
		};
		row.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		for (int i = 0; i < controls.Length; i++)
		{
			Control control = controls[i];
			control.Dock = DockStyle.None;
			control.Anchor = AnchorStyles.Left;
			control.Margin = new Padding(0, 4, 6, 4);
			if ((control is Label || control is CheckBox) ? true : false)
			{
				control.AutoSize = true;
			}
			row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
			row.Controls.Add(control, i, 0);
		}
		row.Layout += (object? _, LayoutEventArgs _) =>
		{
			int num = controls.Max((Control c) => Math.Max(c.Height, c.PreferredSize.Height) + c.Margin.Vertical) + row.Padding.Vertical;
			if (row.MinimumSize.Height != num)
			{
				row.MinimumSize = new Size(0, num);
			}
		};
		return row;
	}

	public static Button ActionButton(string text, Color color)
	{
		Button button = new Button();
		button.Text = text;
		button.AutoSize = true;
		button.AutoSizeMode = AutoSizeMode.GrowAndShrink;
		button.FlatStyle = FlatStyle.Flat;
		button.BackColor = color;
		button.ForeColor = Color.White;
		button.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
		button.Padding = new Padding(14, 8, 14, 8);
		button.Margin = new Padding(0, 0, 8, 8);
		button.Cursor = Cursors.Hand;
		button.UseVisualStyleBackColor = false;
		button.FlatAppearance.BorderSize = 0;
		button.FlatAppearance.MouseOverBackColor = ControlPaint.Light(color, 0.12f);
		button.FlatAppearance.MouseDownBackColor = ControlPaint.Dark(color, 0.12f);
		return button;
	}
}
