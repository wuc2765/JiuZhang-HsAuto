using System;
using System.ComponentModel;
using System.Windows.Forms;

namespace HsAuto.App;

internal sealed class ScheduleRangeCell : DataGridViewTextBoxCell
{
	public override Type EditType => typeof(ScheduleRangeEditingControl);

	public override Type ValueType => typeof(string);

	public override object DefaultNewRowValue => "00:00:00|00:00:00";

	public override void InitializeEditingControl(int rowIndex, object initialFormattedValue, DataGridViewCellStyle dataGridViewCellStyle)
	{
		base.InitializeEditingControl(rowIndex, initialFormattedValue, dataGridViewCellStyle);
		if (DataGridView?.EditingControl is ScheduleRangeEditingControl scheduleRangeEditingControl)
		{
			scheduleRangeEditingControl.RangeValue = Value?.ToString() ?? DefaultNewRowValue.ToString();
		}
	}

	protected override object GetFormattedValue(object value, int rowIndex, ref DataGridViewCellStyle cellStyle, TypeConverter valueTypeConverter, TypeConverter formattedValueTypeConverter, DataGridViewDataErrorContexts context)
	{
		if (!ScheduleRangeValue.TryParse(value?.ToString(), out string start, out string end))
		{
			return "00:00:00  —  00:00:00";
		}
		return start + "  —  " + end;
	}
}
