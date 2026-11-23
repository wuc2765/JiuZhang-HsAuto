using System.Windows.Forms;

namespace HsAuto.App;

internal sealed class ScheduleRangeColumn : DataGridViewColumn
{
	public ScheduleRangeColumn()
		: base(new ScheduleRangeCell())
	{
	}
}
