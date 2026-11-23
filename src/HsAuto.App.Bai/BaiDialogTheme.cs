using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Microsoft.Web.WebView2.WinForms;

namespace HsAuto.App.Bai;

internal static class BaiDialogTheme
{
	public static void Apply(Form dialog, bool premium)
	{
		Color accent = (premium ? Color.FromArgb(230, 162, 60) : Color.FromArgb(15, 140, 121));
		Color text = Color.FromArgb(48, 49, 51);
		HashSet<Control> styled = new HashSet<Control>();
		Style(dialog);
		Icon? icon = dialog.Icon;
		dialog.Icon = AppVisuals.CreateApplicationIcon(premium);
		icon?.Dispose();
		dialog.Shown += (object? _, EventArgs _) =>
		{
			if (!(dialog is MultiScheduleForm))
			{
				Rectangle workingArea = Screen.FromControl(dialog.Owner ?? dialog).WorkingArea;
				if (dialog.Width > workingArea.Width || dialog.Height > workingArea.Height)
				{
					Size clientSize = dialog.ClientSize;
					Panel panel = new Panel
					{
						Size = clientSize,
						BackColor = Color.White
					};
					Control[] array = dialog.Controls.Cast<Control>().ToArray();
					foreach (Control value in array)
					{
						panel.Controls.Add(value);
					}
					Panel panel2 = new Panel
					{
						Dock = DockStyle.Fill,
						AutoScroll = true,
						BackColor = Color.White
					};
					panel2.Controls.Add(panel);
					dialog.Controls.Add(panel2);
					dialog.MinimumSize = Size.Empty;
					dialog.Size = new Size(Math.Min(dialog.Width, workingArea.Width), Math.Min(dialog.Height, workingArea.Height));
					dialog.Location = new Point(Math.Clamp(dialog.Left, workingArea.Left, Math.Max(workingArea.Left, workingArea.Right - dialog.Width)), Math.Clamp(dialog.Top, workingArea.Top, Math.Max(workingArea.Top, workingArea.Bottom - dialog.Height)));
				}
			}
		};
		void Style(Control control)
		{
			if (styled.Add(control) && !(control is WebView2))
			{
				Color backColor = control.BackColor;
				bool flag = ((control is TextBoxBase || control is ComboBox || control is NumericUpDown || control is ListBox) ? true : false);
				Control control2 = control;
				Color backColor2;
				if (flag)
				{
					backColor2 = Color.White;
				}
				else
				{
					backColor2 = ((control is Panel) ? Color.FromArgb(250, 251, 252) : Color.White);
				}
				control2.BackColor = backColor2;
				control.ForeColor = text;
				if (control is Button button)
				{
					bool flag2 = button.Text.Contains("删除") || button.Text.Contains("清空");
					bool flag3 = backColor.B > backColor.R + 50 || backColor == AppVisuals.PrimaryButtonColor;
					button.FlatStyle = FlatStyle.Flat;
					button.FlatAppearance.BorderColor = Color.FromArgb(220, 223, 230);
					Button button2 = button;
					Color backColor3;
					if (flag2)
					{
						backColor3 = Color.FromArgb(254, 240, 240);
					}
					else
					{
						backColor3 = (flag3 ? accent : Color.White);
					}
					button2.BackColor = backColor3;
					Button button3 = button;
					Color foreColor;
					if (flag2)
					{
						foreColor = Color.FromArgb(196, 65, 65);
					}
					else
					{
						foreColor = (flag3 ? Color.White : text);
					}
					button3.ForeColor = foreColor;
					flag = dialog is BattleNetAccountLoginForm;
					if (flag)
					{
						bool flag4;
						switch (button.Name)
						{
						case "NeteaseLoginButton":
						case "BattleNetLoginButton":
						case "LoginCancelButton":
							flag4 = true;
							break;
						default:
							flag4 = false;
							break;
						}
						flag = flag4;
					}
					if (flag)
					{
						string name = button.Name;
						Color color;
						if (name == "NeteaseLoginButton")
						{
							color = Color.FromArgb(190, 45, 55);
						}
						else
						{
							color = ((!(name == "BattleNetLoginButton")) ? Color.FromArgb(80, 91, 107) : Color.FromArgb(38, 87, 145));
						}
						Color color2 = color;
						button.UseVisualStyleBackColor = false;
						button.BackColor = color2;
						button.ForeColor = Color.White;
						button.FlatAppearance.BorderColor = color2;
						button.FlatAppearance.MouseOverBackColor = ControlPaint.Light(color2, 0.12f);
						button.FlatAppearance.MouseDownBackColor = ControlPaint.Dark(color2, 0.12f);
					}
				}
				if (control is DataGridView dataGridView)
				{
					dataGridView.BackgroundColor = Color.White;
					dataGridView.DefaultCellStyle.BackColor = Color.White;
					dataGridView.DefaultCellStyle.ForeColor = text;
					dataGridView.DefaultCellStyle.SelectionBackColor = Color.FromArgb(231, 244, 242);
					dataGridView.DefaultCellStyle.SelectionForeColor = text;
					dataGridView.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(245, 247, 250);
					dataGridView.ColumnHeadersDefaultCellStyle.ForeColor = text;
				}
				foreach (Control control3 in control.Controls)
				{
					Style(control3);
				}
				control.ControlAdded += (object? _, ControlEventArgs e) =>
				{
					if (e.Control != null)
					{
						Style(e.Control);
					}
				};
			}
		}
	}
}
