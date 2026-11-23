using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using HsAuto.Login;

namespace HsAuto.App;

internal sealed class EmailLoginImportForm : Form
{
	public IReadOnlyList<EmailLoginInput> Accounts { get; private set; } = Array.Empty<EmailLoginInput>();

	public EmailLoginImportForm()
	{
		EmailLoginImportForm emailLoginImportForm = this;
		Text = "邮箱密码批量登录";
		StartPosition = FormStartPosition.CenterParent;
		Font = new Font("Microsoft YaHei UI", 10f);
		AutoScaleMode = AutoScaleMode.Dpi;
		BackColor = Color.FromArgb(247, 245, 252);
		ClientSize = new Size(740, 540);
		MinimizeBox = false;
		MaximizeBox = false;
		TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			Padding = new Padding(24),
			ColumnCount = 1,
			RowCount = 5
		};
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel.Controls.Add(new Label
		{
			Text = "批量添加国际服账号",
			Font = new Font(Font.FontFamily, 17f, FontStyle.Bold),
			AutoSize = true,
			ForeColor = Color.FromArgb(66, 38, 98),
			Margin = new Padding(0, 0, 0, 12)
		});
		tableLayoutPanel.Controls.Add(new Label
		{
			Text = "每行一个国际服账号，支持空格或 ---- 分隔，省略区服默认 KR（亚服）。\n@163.com 默认国服，不启动邮箱自动登录，请使用国服 Token 添加；整行资料会保留。",
			AutoSize = true,
			Dock = DockStyle.Fill,
			Margin = new Padding(0, 0, 0, 16)
		});
		TextBox input = new TextBox
		{
			Name = "EmailLoginLines",
			Dock = DockStyle.Fill,
			Multiline = true,
			AcceptsReturn = true,
			AcceptsTab = false,
			ScrollBars = ScrollBars.Vertical,
			BorderStyle = BorderStyle.FixedSingle,
			MaxLength = 2000000,
			Font = new Font("Consolas", 11f),
			PlaceholderText = "邮箱 密码 kr\r\n邮箱----密码----kr\r\n邮箱----密码\r\n邮箱----密码----其他信息",
			Margin = new Padding(0, 0, 0, 12)
		};
		tableLayoutPanel.Controls.Add(input);
		Label error = new Label
		{
			Dock = DockStyle.Fill,
			AutoSize = true,
			ForeColor = Color.FromArgb(176, 39, 58),
			Margin = new Padding(0, 0, 0, 12)
		};
		tableLayoutPanel.Controls.Add(error);
		FlowLayoutPanel flowLayoutPanel = new FlowLayoutPanel
		{
			Dock = DockStyle.Fill,
			AutoSize = true,
			FlowDirection = FlowDirection.RightToLeft,
			WrapContents = true
		};
		Button button = new Button
		{
			Name = "ImportEmailLogin",
			Text = "导入并开始登录",
			Size = new Size(174, 44),
			BackColor = Color.FromArgb(117, 50, 211),
			ForeColor = Color.White,
			FlatStyle = FlatStyle.Flat
		};
		Button button2 = new Button
		{
			Text = "取消",
			Size = new Size(110, 44),
			BackColor = Color.FromArgb(224, 226, 232),
			ForeColor = Color.FromArgb(55, 62, 75),
			FlatStyle = FlatStyle.Flat,
			DialogResult = DialogResult.Cancel
		};
		button.FlatAppearance.BorderSize = (button2.FlatAppearance.BorderSize = 0);
		flowLayoutPanel.Controls.Add(button);
		flowLayoutPanel.Controls.Add(button2);
		tableLayoutPanel.Controls.Add(flowLayoutPanel);
		Controls.Add(tableLayoutPanel);
		CancelButton = button2;
		button.Click += (object? _, EventArgs _) =>
		{
			try
			{
				emailLoginImportForm.Accounts = (from x in input.Lines.Select((string line, int index) => (line: line, index: index))
					where !string.IsNullOrWhiteSpace(x.line)
					select EmailLoginInput.Parse(x.line, x.index + 1)).ToArray();
				int count = emailLoginImportForm.Accounts.Count;
				if ((count < 1 || count > 10000) ? true : false)
				{
					throw new ArgumentException("请输入 1–10000 个账号。");
				}
				emailLoginImportForm.DialogResult = DialogResult.OK;
				emailLoginImportForm.Close();
			}
			catch (ArgumentException ex)
			{
				error.Text = ex.Message;
			}
		};
		Shown += (object? _, EventArgs _) =>
		{
			Rectangle workingArea = Screen.FromControl(emailLoginImportForm).WorkingArea;
			emailLoginImportForm.Size = new Size(Math.Min(emailLoginImportForm.Width, workingArea.Width - 24), Math.Min(emailLoginImportForm.Height, workingArea.Height - 24));
			emailLoginImportForm.Location = new Point(workingArea.Left + (workingArea.Width - emailLoginImportForm.Width) / 2, workingArea.Top + (workingArea.Height - emailLoginImportForm.Height) / 2);
			input.Focus();
		};
	}
}
