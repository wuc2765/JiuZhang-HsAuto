using System.Drawing;
using System.Windows.Forms;

namespace HsAuto.App;

internal sealed class StrategyTutorialForm : Form
{
	private const string TutorialText = "一、普通用户怎么选\r\n\r\n1. 酒馆战棋\r\n账号控制台里，把账号行的“脚本模式”选成“酒馆战棋”即可。\r\n购买、出售、法术、升本、发现、自动导航和 UnityBridge 已固定采用推荐配置，不需要手动设置。\r\n\r\n2. 传统对战\r\n账号控制台里，把账号行的“脚本模式”选成“标准模式”“狂野模式”或“休闲模式”，再选择套牌和“传统基础”。\r\n正式运行时不要勾选“传统演练（不操作）”，否则只会计算和写日志，不会真实出牌。\r\n\r\n二、运行设置里只建议改什么\r\n\r\n新手只按需修改三个运行限制：\r\n酒馆单局上限(分钟)\r\n传统单局上限(分钟)\r\n匹配超时重启(分钟)\r\n\r\n如果经常因为一局打太久被恢复，就把对应的分钟数调大一点。\r\n诊断日志平时保持关闭；其余策略项按实际需求调整后，统一点击“保存全部设置”。\r\n\r\n三、账号行优先\r\n\r\n账号控制台里每一行都是一个账号的独立配置。\r\n账号行里的脚本模式（已包含传统格式）、传统套牌和传统策略优先级更高；多账号混跑时，优先看账号控制台那一行。\r\n\r\n四、添加账号\r\n\r\n在账号控制台点击“添加游戏账号”，填写账号并确认服务器，然后点击“打开网页登录”。\r\n密码、验证码只在官方网页里输入。网页登录成功后，回到账号列表看到“已记住”，就说明 Token 保存成功。";

	public StrategyTutorialForm()
	{
		Text = "策略模式使用教程";
		StartPosition = FormStartPosition.CenterParent;
		MinimumSize = new Size(720, 560);
		ClientSize = new Size(820, 680);
		BackColor = Color.FromArgb(24, 29, 36);
		ForeColor = Color.Gainsboro;
		Icon = AppVisuals.CreateApplicationIcon();
		Font = new Font("Microsoft YaHei UI", 9f);
		AutoScaleMode = AutoScaleMode.Dpi;
		TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			ColumnCount = 1,
			RowCount = 2,
			Padding = new Padding(18)
		};
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 48f));
		Controls.Add(tableLayoutPanel);
		RichTextBox control = new RichTextBox
		{
			Dock = DockStyle.Fill,
			ReadOnly = true,
			BorderStyle = BorderStyle.None,
			BackColor = Color.FromArgb(19, 23, 29),
			ForeColor = Color.FromArgb(220, 226, 234),
			Font = new Font("Microsoft YaHei UI", 10f),
			DetectUrls = false,
			Text = "一、普通用户怎么选\r\n\r\n1. 酒馆战棋\r\n账号控制台里，把账号行的“脚本模式”选成“酒馆战棋”即可。\r\n购买、出售、法术、升本、发现、自动导航和 UnityBridge 已固定采用推荐配置，不需要手动设置。\r\n\r\n2. 传统对战\r\n账号控制台里，把账号行的“脚本模式”选成“标准模式”“狂野模式”或“休闲模式”，再选择套牌和“传统基础”。\r\n正式运行时不要勾选“传统演练（不操作）”，否则只会计算和写日志，不会真实出牌。\r\n\r\n二、运行设置里只建议改什么\r\n\r\n新手只按需修改三个运行限制：\r\n酒馆单局上限(分钟)\r\n传统单局上限(分钟)\r\n匹配超时重启(分钟)\r\n\r\n如果经常因为一局打太久被恢复，就把对应的分钟数调大一点。\r\n诊断日志平时保持关闭；其余策略项按实际需求调整后，统一点击“保存全部设置”。\r\n\r\n三、账号行优先\r\n\r\n账号控制台里每一行都是一个账号的独立配置。\r\n账号行里的脚本模式（已包含传统格式）、传统套牌和传统策略优先级更高；多账号混跑时，优先看账号控制台那一行。\r\n\r\n四、添加账号\r\n\r\n在账号控制台点击“添加游戏账号”，填写账号并确认服务器，然后点击“打开网页登录”。\r\n密码、验证码只在官方网页里输入。网页登录成功后，回到账号列表看到“已记住”，就说明 Token 保存成功。"
		};
		tableLayoutPanel.Controls.Add(control, 0, 0);
		Button button = new Button
		{
			Dock = DockStyle.Right,
			Width = 120,
			Text = "关闭",
			FlatStyle = FlatStyle.Flat,
			BackColor = AppVisuals.PrimaryButtonColor,
			ForeColor = AppVisuals.PrimaryButtonTextColor,
			Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold),
			DialogResult = DialogResult.OK
		};
		button.FlatAppearance.BorderSize = 0;
		tableLayoutPanel.Controls.Add(button, 0, 1);
		AcceptButton = button;
		CancelButton = button;
	}
}
