using System;
using System.Collections;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace HsAuto.App;

internal sealed class BufferedDataGridView : DataGridView
{
	protected override void ScaleControl(SizeF factor, BoundsSpecified specified)
	{
		(DataGridViewColumn Column, int Width, int Minimum)[] array = (from DataGridViewColumn column in Columns
			select (Column: column, Width: column.Width, Minimum: column.MinimumWidth)).ToArray();
		int columnHeadersHeight = ColumnHeadersHeight;
		int height = RowTemplate.Height;
		base.ScaleControl(factor, specified);
		(DataGridViewColumn, int, int)[] array2 = array;
		for (int num = 0; num < array2.Length; num++)
		{
			(DataGridViewColumn, int, int) tuple = array2[num];
			tuple.Item1.MinimumWidth = Math.Max(2, (int)Math.Round((float)tuple.Item3 * factor.Width));
			tuple.Item1.Width = Math.Max(tuple.Item1.MinimumWidth, (int)Math.Round((float)tuple.Item2 * factor.Width));
		}
		ColumnHeadersHeight = Math.Max(4, (int)Math.Round((float)columnHeadersHeight * factor.Height));
		RowTemplate.Height = Math.Max(2, (int)Math.Round((float)height * factor.Height));
		foreach (DataGridViewRow item in (IEnumerable)Rows)
		{
			item.Height = RowTemplate.Height;
		}
	}

	public BufferedDataGridView()
	{
		DoubleBuffered = true;
		SetStyle(ControlStyles.ResizeRedraw | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, value: true);
		UpdateStyles();
	}
}
