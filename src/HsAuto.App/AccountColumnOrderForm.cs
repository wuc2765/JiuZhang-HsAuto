using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace HsAuto.App;

internal sealed class AccountColumnOrderForm : Form
{
	private static readonly Color PageBackColor = Color.FromArgb(247, 249, 252);

	private static readonly Color CardColor = Color.White;

	private static readonly Color PrimaryTextColor = Color.FromArgb(23, 32, 51);

	private static readonly Color MutedTextColor = Color.FromArgb(102, 112, 133);

	private static readonly Color AccentColor = Color.FromArgb(79, 70, 229);

	private static readonly Color AccentSoftColor = Color.FromArgb(238, 242, 255);

	private static readonly Color BorderColor = Color.FromArgb(221, 226, 234);

	private readonly List<AccountColumnOrderItem> _items;

	private readonly string[] _defaultOrder;

	private readonly ListBox _columnListBox;

	private Point _dragStartPoint;

	private readonly Button _moveTopButton;

	private readonly Button _moveUpButton;

	private readonly Button _moveDownButton;

	private readonly Button _moveBottomButton;

	internal IReadOnlyList<string> OrderedColumnNames => _items.Select((AccountColumnOrderItem item) => item.Name).ToArray();

	internal AccountColumnOrderForm(IReadOnlyList<AccountColumnOrderItem> currentItems, IReadOnlyList<string> defaultOrder)
	{
		_items = currentItems.ToList();
		_defaultOrder = defaultOrder.ToArray();
		Text = "切换列排序";
		Font = new Font("Microsoft YaHei UI", 9f);
		BackColor = PageBackColor;
		ForeColor = PrimaryTextColor;
		AutoScaleMode = AutoScaleMode.Dpi;
		ClientSize = new Size(620, 590);
		MinimumSize = new Size(560, 520);
		FormBorderStyle = FormBorderStyle.FixedDialog;
		MaximizeBox = false;
		MinimizeBox = false;
		ShowInTaskbar = false;
		StartPosition = FormStartPosition.CenterParent;
		TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			BackColor = PageBackColor,
			ColumnCount = 1,
			RowCount = 3,
			Padding = new Padding(18),
			Margin = new Padding(0)
		};
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 104f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 64f));
		Controls.Add(tableLayoutPanel);
		tableLayoutPanel.Controls.Add(BuildHeader(), 0, 0);
		Panel panel = new Panel
		{
			Dock = DockStyle.Fill,
			BackColor = CardColor,
			BorderStyle = BorderStyle.FixedSingle,
			Padding = new Padding(14),
			Margin = new Padding(0, 0, 0, 12)
		};
		TableLayoutPanel tableLayoutPanel2 = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			ColumnCount = 2,
			RowCount = 1,
			Margin = new Padding(0)
		};
		tableLayoutPanel2.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		tableLayoutPanel2.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 112f));
		panel.Controls.Add(tableLayoutPanel2);
		_columnListBox = new ListBox
		{
			Name = "AccountColumnOrderListBox",
			Dock = DockStyle.Fill,
			BorderStyle = BorderStyle.None,
			BackColor = Color.FromArgb(250, 251, 253),
			ForeColor = PrimaryTextColor,
			DrawMode = DrawMode.OwnerDrawFixed,
			ItemHeight = 42,
			IntegralHeight = false,
			AllowDrop = true,
			Margin = new Padding(0, 0, 12, 0)
		};
		_columnListBox.DrawItem += ColumnListBox_DrawItem;
		_columnListBox.SelectedIndexChanged += (object? _, EventArgs _) =>
		{
			UpdateMoveButtonState();
		};
		_columnListBox.MouseDown += ColumnListBox_MouseDown;
		_columnListBox.MouseMove += ColumnListBox_MouseMove;
		_columnListBox.DragOver += ColumnListBox_DragOver;
		_columnListBox.DragDrop += ColumnListBox_DragDrop;
		tableLayoutPanel2.Controls.Add(_columnListBox, 0, 0);
		FlowLayoutPanel flowLayoutPanel = new FlowLayoutPanel
		{
			Dock = DockStyle.Fill,
			FlowDirection = FlowDirection.TopDown,
			WrapContents = false,
			BackColor = CardColor,
			Padding = new Padding(8, 0, 0, 0),
			Margin = new Padding(0)
		};
		_moveTopButton = CreateMoveButton("置顶", (object? _, EventArgs _) =>
		{
			MoveSelectedTo(0);
		});
		_moveUpButton = CreateMoveButton("上移", (object? _, EventArgs _) =>
		{
			MoveSelectedBy(-1);
		});
		_moveDownButton = CreateMoveButton("下移", (object? _, EventArgs _) =>
		{
			MoveSelectedBy(1);
		});
		_moveBottomButton = CreateMoveButton("置底", (object? _, EventArgs _) =>
		{
			MoveSelectedTo(_items.Count - 1);
		});
		flowLayoutPanel.Controls.Add(_moveTopButton);
		flowLayoutPanel.Controls.Add(_moveUpButton);
		flowLayoutPanel.Controls.Add(_moveDownButton);
		flowLayoutPanel.Controls.Add(_moveBottomButton);
		tableLayoutPanel2.Controls.Add(flowLayoutPanel, 1, 0);
		tableLayoutPanel.Controls.Add(panel, 0, 1);
		TableLayoutPanel tableLayoutPanel3 = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			ColumnCount = 3,
			RowCount = 1,
			Margin = new Padding(0)
		};
		tableLayoutPanel3.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		tableLayoutPanel3.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 112f));
		tableLayoutPanel3.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 112f));
		Button button = CreateFooterButton("恢复默认", Color.FromArgb(71, 85, 105), Color.White);
		button.Name = "AccountColumnOrderResetButton";
		button.Dock = DockStyle.Left;
		button.Width = 126;
		button.Click += (object? _, EventArgs _) =>
		{
			RestoreDefaultOrder();
		};
		tableLayoutPanel3.Controls.Add(button, 0, 0);
		Button button2 = CreateFooterButton("取消", Color.FromArgb(241, 245, 249), PrimaryTextColor);
		button2.DialogResult = DialogResult.Cancel;
		tableLayoutPanel3.Controls.Add(button2, 1, 0);
		Button button3 = CreateFooterButton("保存并应用", AccentColor, Color.White);
		button3.Name = "AccountColumnOrderSaveButton";
		button3.DialogResult = DialogResult.OK;
		tableLayoutPanel3.Controls.Add(button3, 2, 0);
		tableLayoutPanel.Controls.Add(tableLayoutPanel3, 0, 2);
		AcceptButton = button3;
		CancelButton = button2;
		ReloadList();
	}

	private static Control BuildHeader()
	{
		Panel panel = new Panel
		{
			Dock = DockStyle.Fill,
			BackColor = AccentSoftColor,
			Padding = new Padding(18, 10, 18, 8),
			Margin = new Padding(0, 0, 0, 12)
		};
		TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			ColumnCount = 1,
			RowCount = 3,
			Margin = new Padding(0)
		};
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 34f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 26f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
		tableLayoutPanel.Controls.Add(new Label
		{
			Dock = DockStyle.Fill,
			ForeColor = Color.FromArgb(55, 48, 163),
			Font = new Font("Microsoft YaHei UI", 13f, FontStyle.Bold),
			TextAlign = ContentAlignment.MiddleLeft,
			Text = "调整账号列表列顺序"
		}, 0, 0);
		tableLayoutPanel.Controls.Add(new Label
		{
			Dock = DockStyle.Fill,
			ForeColor = MutedTextColor,
			TextAlign = ContentAlignment.MiddleLeft,
			Text = "选择一列后上移、下移，或直接拖动；“选”和“账号”始终固定在最前面。"
		}, 0, 1);
		tableLayoutPanel.Controls.Add(new Label
		{
			Dock = DockStyle.Fill,
			ForeColor = Color.FromArgb(67, 56, 202),
			Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold),
			TextAlign = ContentAlignment.MiddleLeft,
			Text = "点击“保存并应用”后立即生效，软件重启或更新后仍会保留。"
		}, 0, 2);
		panel.Controls.Add(tableLayoutPanel);
		return panel;
	}

	private static Button CreateMoveButton(string text, EventHandler click)
	{
		Button button = CreateFooterButton(text, AccentSoftColor, Color.FromArgb(67, 56, 202));
		button.Dock = DockStyle.None;
		button.Width = 94;
		button.Height = 40;
		button.Margin = new Padding(0, 0, 0, 10);
		button.Click += click;
		return button;
	}

	private static Button CreateFooterButton(string text, Color backColor, Color foreColor)
	{
		Button button = new Button();
		button.Dock = DockStyle.Fill;
		button.BackColor = backColor;
		button.ForeColor = foreColor;
		button.FlatStyle = FlatStyle.Flat;
		button.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
		button.Text = text;
		button.Cursor = Cursors.Hand;
		button.Margin = new Padding(6, 8, 0, 8);
		button.UseVisualStyleBackColor = false;
		button.FlatAppearance.BorderColor = ControlPaint.Dark(backColor, 0.05f);
		button.FlatAppearance.MouseOverBackColor = ControlPaint.Light(backColor, 0.08f);
		button.FlatAppearance.MouseDownBackColor = ControlPaint.Dark(backColor, 0.06f);
		return button;
	}

	private void ReloadList(int selectedIndex = 0)
	{
		_columnListBox.BeginUpdate();
		try
		{
			_columnListBox.Items.Clear();
			_columnListBox.Items.AddRange(_items.Cast<object>().ToArray());
			_columnListBox.SelectedIndex = ((_items.Count == 0) ? (-1) : Math.Clamp(selectedIndex, 0, _items.Count - 1));
		}
		finally
		{
			_columnListBox.EndUpdate();
		}
		UpdateMoveButtonState();
	}

	private void MoveSelectedBy(int offset)
	{
		int selectedIndex = _columnListBox.SelectedIndex;
		if (selectedIndex >= 0)
		{
			MoveItem(selectedIndex, Math.Clamp(selectedIndex + offset, 0, _items.Count - 1));
		}
	}

	private void MoveSelectedTo(int targetIndex)
	{
		int selectedIndex = _columnListBox.SelectedIndex;
		if (selectedIndex >= 0)
		{
			MoveItem(selectedIndex, targetIndex);
		}
	}

	private void MoveItem(int sourceIndex, int targetIndex)
	{
		if (sourceIndex >= 0 && targetIndex >= 0 && sourceIndex < _items.Count && targetIndex < _items.Count && sourceIndex != targetIndex)
		{
			AccountColumnOrderItem item = _items[sourceIndex];
			_items.RemoveAt(sourceIndex);
			_items.Insert(targetIndex, item);
			ReloadList(targetIndex);
		}
	}

	private void RestoreDefaultOrder()
	{
		Dictionary<string, int> orderLookup = _defaultOrder.Select((string name, int index) => new { name, index }).ToDictionary(candidate => candidate.name, candidate => candidate.index, StringComparer.Ordinal);
		AccountColumnOrderItem[] collection = (from candidate in _items.Select((AccountColumnOrderItem item, int index) => new { item, index })
			orderby orderLookup.GetValueOrDefault(candidate.item.Name, int.MaxValue), candidate.index
			select candidate.item).ToArray();
		_items.Clear();
		_items.AddRange(collection);
		ReloadList();
	}

	private void UpdateMoveButtonState()
	{
		int selectedIndex = _columnListBox.SelectedIndex;
		bool flag = selectedIndex >= 0 && selectedIndex < _items.Count;
		_moveTopButton.Enabled = flag && selectedIndex > 0;
		_moveUpButton.Enabled = flag && selectedIndex > 0;
		_moveDownButton.Enabled = flag && selectedIndex < _items.Count - 1;
		_moveBottomButton.Enabled = flag && selectedIndex < _items.Count - 1;
	}

	private void ColumnListBox_DrawItem(object? sender, DrawItemEventArgs e)
	{
		if (e.Index < 0 || e.Index >= _items.Count)
		{
			return;
		}
		bool flag = (e.State & DrawItemState.Selected) != 0;
		Color color = (flag ? AccentSoftColor : _columnListBox.BackColor);
		Color foreColor = (flag ? Color.FromArgb(55, 48, 163) : PrimaryTextColor);
		using SolidBrush brush = new SolidBrush(color);
		e.Graphics.FillRectangle(brush, e.Bounds);
		Rectangle bounds = new Rectangle(e.Bounds.Left + 12, e.Bounds.Top + 8, 26, 26);
		using SolidBrush brush2 = new SolidBrush(flag ? AccentColor : Color.FromArgb(226, 232, 240));
		using GraphicsPath path = CreateRoundedRectangle(bounds, 8);
		using Font font = new Font("Microsoft YaHei UI", 8f, FontStyle.Bold);
		using Font font2 = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
		e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
		e.Graphics.FillPath(brush2, path);
		TextRenderer.DrawText(e.Graphics, (e.Index + 1).ToString(), font, bounds, flag ? Color.White : MutedTextColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
		Rectangle bounds2 = new Rectangle(e.Bounds.Left + 50, e.Bounds.Top, e.Bounds.Width - 62, e.Bounds.Height);
		TextRenderer.DrawText(e.Graphics, _items[e.Index].DisplayName, font2, bounds2, foreColor, TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter);
		using Pen pen = new Pen(BorderColor);
		e.Graphics.DrawLine(pen, e.Bounds.Left + 10, e.Bounds.Bottom - 1, e.Bounds.Right - 10, e.Bounds.Bottom - 1);
		e.DrawFocusRectangle();
	}

	private void ColumnListBox_MouseDown(object? sender, MouseEventArgs e)
	{
		_dragStartPoint = e.Location;
	}

	private void ColumnListBox_MouseMove(object? sender, MouseEventArgs e)
	{
		if (e.Button == MouseButtons.Left && (Math.Abs(e.X - _dragStartPoint.X) >= SystemInformation.DragSize.Width / 2 || Math.Abs(e.Y - _dragStartPoint.Y) >= SystemInformation.DragSize.Height / 2) && _columnListBox.SelectedIndex >= 0)
		{
			_columnListBox.DoDragDrop(_columnListBox.SelectedIndex, DragDropEffects.Move);
		}
	}

	private void ColumnListBox_DragOver(object? sender, DragEventArgs e)
	{
		IDataObject? data = e.Data;
		e.Effect = ((data != null && data.GetDataPresent(typeof(int))) ? DragDropEffects.Move : DragDropEffects.None);
	}

	private void ColumnListBox_DragDrop(object? sender, DragEventArgs e)
	{
		if (e.Data?.GetData(typeof(int)) is int sourceIndex)
		{
			Point p = _columnListBox.PointToClient(new Point(e.X, e.Y));
			int num = _columnListBox.IndexFromPoint(p);
			if (num == -1)
			{
				num = _items.Count - 1;
			}
			MoveItem(sourceIndex, num);
		}
	}

	private static GraphicsPath CreateRoundedRectangle(Rectangle bounds, int radius)
	{
		GraphicsPath graphicsPath = new GraphicsPath();
		int num = radius * 2;
		Rectangle rect = new Rectangle(bounds.X, bounds.Y, num, num);
		graphicsPath.AddArc(rect, 180f, 90f);
		rect.X = bounds.Right - num;
		graphicsPath.AddArc(rect, 270f, 90f);
		rect.Y = bounds.Bottom - num;
		graphicsPath.AddArc(rect, 0f, 90f);
		rect.X = bounds.Left;
		graphicsPath.AddArc(rect, 90f, 90f);
		graphicsPath.CloseFigure();
		return graphicsPath;
	}
}
