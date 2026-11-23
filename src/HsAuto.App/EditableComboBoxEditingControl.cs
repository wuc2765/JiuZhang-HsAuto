using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace HsAuto.App;

internal sealed class EditableComboBoxEditingControl : DataGridViewComboBoxEditingControl
{
	private struct NativeRect
	{
		public int Left;

		public int Top;

		public int Right;

		public int Bottom;
	}

	private struct ComboBoxInfo
	{
		public int Size;

		public NativeRect Item;

		public NativeRect Button;

		public int ButtonState;

		public nint Combo;

		public nint Edit;

		public nint List;
	}

	private bool _notifyTextChanges;

	private bool _preparingDropDown;

	private bool _openingPreparedDropDown;

	private int _dropDownRequest;

	private DataGridViewCell? _dropDownCell;

	internal Func<bool>? ShouldRefreshDropDown { get; set; }

	internal Func<Task>? RefreshDropDownAsync { get; set; }

	internal void BindDropDownCell(DataGridViewCell? cell)
	{
		if (_dropDownCell != cell)
		{
			CancelDropDownRefresh();
			_dropDownCell = cell;
			ShouldRefreshDropDown = null;
			RefreshDropDownAsync = null;
		}
	}

	private void CancelDropDownRefresh()
	{
		_dropDownRequest++;
		_preparingDropDown = false;
		UseWaitCursor = false;
	}

	protected override void OnLostFocus(EventArgs e)
	{
		int request = _dropDownRequest;
		if (IsHandleCreated && !IsDisposed && !Disposing)
		{
			BeginInvoke(() =>
			{
				if (request == _dropDownRequest && (!ContainsFocus || EditingControlDataGridView?.CurrentCell != _dropDownCell))
				{
					CancelDropDownRefresh();
				}
			});
		}
		base.OnLostFocus(e);
	}

	protected override void OnHandleDestroyed(EventArgs e)
	{
		if (!RecreatingHandle)
		{
			CancelDropDownRefresh();
		}
		base.OnHandleDestroyed(e);
	}

	protected override void WndProc(ref Message m)
	{
		Keys keys = (Keys)((IntPtr)m.WParam).ToInt64();
		if (m.Msg == 256 && keys == Keys.Escape)
		{
			CancelDropDownRefresh();
		}
		bool flag = (m.Msg == 335 && m.WParam != IntPtr.Zero) || (m.Msg == 256 && keys == Keys.F4);
		if (!flag)
		{
			bool flag2 = m.Msg == 260;
			if (flag2)
			{
				bool flag3 = ((keys == Keys.Up || keys == Keys.Down) ? true : false);
				flag2 = flag3;
			}
			flag = flag2;
		}
		bool flag4 = flag;
		if (!flag4)
		{
			int msg = m.Msg;
			bool flag2 = ((msg == 513 || msg == 515) ? true : false);
			flag4 = flag2 && IsDropDownButton(m.LParam);
		}
		if (flag4 && !DroppedDown && !_openingPreparedDropDown)
		{
			if (!_preparingDropDown)
			{
				Func<bool>? shouldRefreshDropDown = ShouldRefreshDropDown;
				if (shouldRefreshDropDown == null || !shouldRefreshDropDown())
				{
					goto IL_0193;
				}
			}
			Func<Task> refresh = RefreshDropDownAsync;
			if (refresh != null)
			{
				if (!_preparingDropDown)
				{
					Focus();
					_preparingDropDown = true;
					UseWaitCursor = true;
					int request = ++_dropDownRequest;
					DataGridViewCell cell = EditingControlDataGridView?.CurrentCell;
					BeginInvoke(async () =>
					{
						await RefreshAndOpenDropDownAsync(refresh, request, cell);
					});
				}
				m.Result = IntPtr.Zero;
				return;
			}
		}
		goto IL_0193;
		IL_0193:
		base.WndProc(ref m);
	}

	private async Task RefreshAndOpenDropDownAsync(Func<Task> refresh, int request, DataGridViewCell? cell)
	{
		try
		{
			if (request != _dropDownRequest || IsDisposed)
			{
				return;
			}
			await refresh();
			if (request != _dropDownRequest || IsDisposed || !IsHandleCreated || !ContainsFocus || EditingControlDataGridView?.CurrentCell != cell || EditingControlDataGridView?.EditingControl != this)
			{
				return;
			}
			_preparingDropDown = false;
			UseWaitCursor = false;
			_openingPreparedDropDown = true;
			try
			{
				DroppedDown = true;
			}
			finally
			{
				_openingPreparedDropDown = false;
			}
		}
		finally
		{
			if (request == _dropDownRequest)
			{
				CancelDropDownRefresh();
			}
		}
	}

	private bool IsDropDownButton(nint position)
	{
		ComboBoxInfo info = new ComboBoxInfo
		{
			Size = Marshal.SizeOf<ComboBoxInfo>()
		};
		if (!GetComboBoxInfo(Handle, ref info))
		{
			return false;
		}
		short num = (short)(((IntPtr)position).ToInt64() & 0xFFFF);
		short num2 = (short)((((IntPtr)position).ToInt64() >> 16) & 0xFFFF);
		if (num >= info.Button.Left && num < info.Button.Right && num2 >= info.Button.Top)
		{
			return num2 < info.Button.Bottom;
		}
		return false;
	}

	[DllImport("user32.dll")]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool GetComboBoxInfo(nint handle, ref ComboBoxInfo info);

	internal void SuspendTextChangeNotifications()
	{
		_notifyTextChanges = false;
	}

	internal void ResumeTextChangeNotifications()
	{
		_notifyTextChanges = true;
	}

	protected override void OnTextChanged(EventArgs e)
	{
		base.OnTextChanged(e);
		if (_notifyTextChanges && EditingControlDataGridView != null)
		{
			EditingControlValueChanged = true;
			EditingControlDataGridView.NotifyCurrentCellDirty(dirty: true);
		}
	}
}
