using System;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace HsAuto.App;

internal sealed class ScheduleRangeEditingControl : UserControl, IDataGridViewEditingControl
{
	private readonly ComboBox _startComboBox;

	private readonly ComboBox _endComboBox;

	private bool _settingValue;

	public string RangeValue
	{
		get
		{
			return ScheduleRangeValue.Normalize(_startComboBox.Text) + "|" + ScheduleRangeValue.Normalize(_endComboBox.Text);
		}
		set
		{
			_settingValue = true;
			try
			{
				ScheduleRangeValue.TryParse(value, out string start, out string end);
				SetComboBoxValue(_startComboBox, start);
				SetComboBoxValue(_endComboBox, end);
			}
			finally
			{
				_settingValue = false;
			}
		}
	}

	public DataGridView? EditingControlDataGridView { get; set; }

	public object EditingControlFormattedValue
	{
		get
		{
			return RangeValue;
		}
		set
		{
			RangeValue = value?.ToString() ?? "00:00:00|00:00:00";
		}
	}

	public int EditingControlRowIndex { get; set; }

	public bool EditingControlValueChanged { get; set; }

	public Cursor EditingPanelCursor => Cursors.IBeam;

	public bool RepositionEditingControlOnValueChange => false;

	public ScheduleRangeEditingControl()
	{
		Margin = Padding.Empty;
		Padding = new Padding(3, 2, 3, 2);
		BackColor = Color.FromArgb(27, 33, 41);
		TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			Margin = Padding.Empty,
			Padding = Padding.Empty,
			ColumnCount = 3,
			RowCount = 1,
			BackColor = BackColor
		};
		tableLayoutPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
		tableLayoutPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 20f));
		tableLayoutPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
		_startComboBox = CreateTimeComboBox();
		_endComboBox = CreateTimeComboBox();
		Label control = new Label
		{
			Dock = DockStyle.Fill,
			ForeColor = Color.FromArgb(151, 163, 178),
			Text = "—",
			TextAlign = ContentAlignment.MiddleCenter,
			Margin = Padding.Empty
		};
		tableLayoutPanel.Controls.Add(_startComboBox, 0, 0);
		tableLayoutPanel.Controls.Add(control, 1, 0);
		tableLayoutPanel.Controls.Add(_endComboBox, 2, 0);
		Controls.Add(tableLayoutPanel);
		_startComboBox.TextChanged += TimeComboBox_TextChanged;
		_endComboBox.TextChanged += TimeComboBox_TextChanged;
	}

	public void ApplyCellStyleToEditingControl(DataGridViewCellStyle dataGridViewCellStyle)
	{
		Font = dataGridViewCellStyle.Font;
		ForeColor = dataGridViewCellStyle.ForeColor;
		BackColor = dataGridViewCellStyle.BackColor;
	}

	public bool EditingControlWantsInputKey(Keys keyData, bool dataGridViewWantsInputKey)
	{
		Keys keys = keyData & Keys.KeyCode;
		if ((uint)(keys - 33) > 7u)
		{
			return !dataGridViewWantsInputKey;
		}
		return true;
	}

	public object GetEditingControlFormattedValue(DataGridViewDataErrorContexts context)
	{
		return RangeValue;
	}

	public void PrepareEditingControlForEdit(bool selectAll)
	{
		if (selectAll)
		{
			_startComboBox.SelectAll();
		}
	}

	private static ComboBox CreateTimeComboBox()
	{
		ComboBox comboBox = new ComboBox
		{
			Dock = DockStyle.Fill,
			DropDownStyle = ComboBoxStyle.DropDown,
			FlatStyle = FlatStyle.Flat,
			BackColor = Color.FromArgb(27, 33, 41),
			ForeColor = Color.White,
			IntegralHeight = false,
			DropDownHeight = 220,
			Margin = Padding.Empty,
			MaxLength = 8
		};
		for (int i = 0; i < 1440; i += 30)
		{
			comboBox.Items.Add(TimeSpan.FromMinutes(i).ToString("hh\\:mm\\:ss", CultureInfo.InvariantCulture));
		}
		return comboBox;
	}

	private static void SetComboBoxValue(ComboBox comboBox, string value)
	{
		if (!comboBox.Items.Contains(value))
		{
			comboBox.Items.Add(value);
		}
		comboBox.Text = value;
	}

	private void TimeComboBox_TextChanged(object? sender, EventArgs e)
	{
		if (!_settingValue)
		{
			EditingControlValueChanged = true;
			EditingControlDataGridView?.NotifyCurrentCellDirty(dirty: true);
		}
	}
}
