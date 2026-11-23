using System.Windows.Forms;

namespace HsAuto.App;

internal sealed class EditableComboBoxColumn : DataGridViewComboBoxColumn
{
	public EditableComboBoxColumn()
	{
		CellTemplate = new EditableComboBoxCell();
	}
}
