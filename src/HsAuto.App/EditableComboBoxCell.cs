using System;
using System.ComponentModel;
using System.Windows.Forms;

namespace HsAuto.App;

internal sealed class EditableComboBoxCell : DataGridViewComboBoxCell
{
	public override Type EditType => typeof(EditableComboBoxEditingControl);

	public override void InitializeEditingControl(int rowIndex, object initialFormattedValue, DataGridViewCellStyle dataGridViewCellStyle)
	{
		if (DataGridView?.EditingControl is EditableComboBoxEditingControl editableComboBoxEditingControl)
		{
			editableComboBoxEditingControl.BindDropDownCell(this);
			editableComboBoxEditingControl.SuspendTextChangeNotifications();
		}
		base.InitializeEditingControl(rowIndex, initialFormattedValue, dataGridViewCellStyle);
		if (DataGridView?.EditingControl is EditableComboBoxEditingControl editableComboBoxEditingControl2)
		{
			editableComboBoxEditingControl2.BindDropDownCell(this);
			editableComboBoxEditingControl2.SuspendTextChangeNotifications();
			editableComboBoxEditingControl2.DropDownStyle = ComboBoxStyle.DropDown;
			editableComboBoxEditingControl2.Text = initialFormattedValue?.ToString() ?? "";
			editableComboBoxEditingControl2.ResumeTextChangeNotifications();
		}
	}

	public override object ParseFormattedValue(object formattedValue, DataGridViewCellStyle cellStyle, TypeConverter formattedValueTypeConverter, TypeConverter valueTypeConverter)
	{
		string text = formattedValue?.ToString()?.Trim() ?? "";
		if (!Items.Contains(text))
		{
			Items.Add(text);
		}
		return base.ParseFormattedValue(text, cellStyle, formattedValueTypeConverter, valueTypeConverter);
	}
}
