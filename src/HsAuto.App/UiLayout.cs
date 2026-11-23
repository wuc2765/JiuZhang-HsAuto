using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace HsAuto.App;

internal static class UiLayout
{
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
