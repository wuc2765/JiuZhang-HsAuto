using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using HsAuto.Core.Configuration;
using HsAuto.Core.Models;
using HsAuto.Core.Strategy;
using HsAuto.Login;

namespace HsAuto.App;

internal sealed class MultiScheduleForm : Form
{
	private sealed record AccountOption(LoginCredential Account)
	{
		public override string ToString()
		{
			return Account.Account + " (" + Account.Region + ")";
		}
	}

	private sealed class SchedulePeriodRow : UserControl
	{
		private const string BuiltInBattlegroundsName = "BuiltInHeuristic";

		private const string BuiltInConstructedName = "BuiltInConstructedBasic";

		private readonly LoginCredential _account;

		private readonly ConstructedDeckCacheStore _deckCache;

		private readonly bool _allowStrongAi20;

		private readonly bool _allowStrongAi30;

		private readonly Label _numberLabel = new Label();

		private readonly ComboBox _startComboBox;

		private readonly ComboBox _endComboBox;

		private readonly ComboBox _modeComboBox;

		private readonly ComboBox _strategyComboBox;

		private readonly ComboBox _deckComboBox;

		private bool _loading;

		public int Number
		{
			get
			{
				if (!int.TryParse(_numberLabel.Text, out var result))
				{
					return 0;
				}
				return result;
			}
			set
			{
				_numberLabel.Text = value.ToString(CultureInfo.InvariantCulture);
			}
		}

		public event Action? ValueChanged;

		public event Action? DeleteRequested;

		public void ApplyDpi(float scale)
		{
			Height = Math.Max((int)(48f * scale), Font.Height + (int)(20f * scale));
			TableLayoutPanel tableLayoutPanel = (TableLayoutPanel)Controls[0];
			int[] array = new int[7] { 52, 145, 145, 122, 190, 0, 80 };
			for (int i = 0; i < array.Length; i++)
			{
				if (array[i] > 0)
				{
					tableLayoutPanel.ColumnStyles[i].Width = (float)array[i] * scale;
				}
			}
			tableLayoutPanel.Padding = new Padding((int)(4f * scale));
			foreach (Control control in tableLayoutPanel.Controls)
			{
				control.Margin = new Padding((int)(3f * scale));
				if (control is Button button)
				{
					button.Width = (int)(68f * scale);
					button.Height = Math.Max((int)(32f * scale), Font.Height + (int)(10f * scale));
				}
				if (control is ComboBox comboBox)
				{
					comboBox.DropDownWidth = Math.Max(comboBox.Width, (int)(220f * scale));
				}
			}
		}

		public SchedulePeriodRow(int number, LoginCredential account, LoginSchedulePeriod period, ConstructedDeckCacheStore deckCache, bool allowUndergroundArena, bool allowStrongAi20, bool allowStrongAi30)
		{
			_account = account;
			_deckCache = deckCache;
			Height = 44;
			Margin = Padding.Empty;
			BackColor = CardColor;
			TableLayoutPanel tableLayoutPanel = CreatePeriodLayout();
			tableLayoutPanel.Padding = new Padding(4);
			Controls.Add(tableLayoutPanel);
			_numberLabel.Dock = DockStyle.Fill;
			_numberLabel.TextAlign = ContentAlignment.MiddleCenter;
			_numberLabel.ForeColor = Color.Gainsboro;
			tableLayoutPanel.Controls.Add(_numberLabel, 0, 0);
			_startComboBox = CreateTimeComboBox(period.StartTime);
			_endComboBox = CreateTimeComboBox(period.EndTime);
			_modeComboBox = CreateDropDownList();
			_modeComboBox.Items.AddRange((!allowUndergroundArena) ? new object[6] { "酒馆战棋", "酒馆双人", "标准模式", "狂野模式", "休闲模式", "地上竞技场" } : new object[7] { "酒馆战棋", "酒馆双人", "标准模式", "狂野模式", "休闲模式", "地上竞技场", "地下竞技场" });
			_strategyComboBox = CreateDropDownList();
			_deckComboBox = CreateEditableComboBox();
			tableLayoutPanel.Controls.Add(_startComboBox, 1, 0);
			tableLayoutPanel.Controls.Add(_endComboBox, 2, 0);
			tableLayoutPanel.Controls.Add(_modeComboBox, 3, 0);
			tableLayoutPanel.Controls.Add(_strategyComboBox, 4, 0);
			tableLayoutPanel.Controls.Add(_deckComboBox, 5, 0);
			Button button = CreateButton("删除", Color.FromArgb(130, 61, 67), 68);
			button.Height = 30;
			button.Click += (object? _, EventArgs _) =>
			{
				DeleteRequested?.Invoke();
			};
			tableLayoutPanel.Controls.Add(button, 6, 0);
			_loading = true;
			string value = FormatMode(period);
			SelectOrAdd(_modeComboBox, value);
			_allowStrongAi20 = allowStrongAi20;
			_allowStrongAi30 = allowStrongAi30;
			RefreshModeOptions(period);
			_loading = false;
			_startComboBox.TextChanged += (object? _, EventArgs _) =>
			{
				RaiseValueChanged();
			};
			_endComboBox.TextChanged += (object? _, EventArgs _) =>
			{
				RaiseValueChanged();
			};
			_modeComboBox.SelectedIndexChanged += (object? _, EventArgs _) =>
			{
				if (!_loading)
				{
					RefreshModeOptions(null);
					RaiseValueChanged();
				}
			};
			_strategyComboBox.SelectedIndexChanged += (object? _, EventArgs _) =>
			{
				RaiseValueChanged();
			};
			_deckComboBox.TextChanged += (object? _, EventArgs _) =>
			{
				RaiseValueChanged();
			};
			Number = number;
		}

		public bool TryGetPeriod(out LoginSchedulePeriod period)
		{
			bool flag = TryNormalizeTime(_startComboBox.Text, out string normalized);
			bool flag2 = TryNormalizeTime(_endComboBox.Text, out string normalized2);
			bool flag3 = IsConstructedLabel(_modeComboBox.Text);
			bool flag4 = IsArenaLabel(_modeComboBox.Text);
			string text = _deckComboBox.Text.Trim();
			int? num = TryParseDeckIndex(text);
			LoginSchedulePeriod loginSchedulePeriod = new LoginSchedulePeriod();
			loginSchedulePeriod.StartTime = normalized;
			loginSchedulePeriod.EndTime = normalized2;
			LoginSchedulePeriod loginSchedulePeriod2 = loginSchedulePeriod;
			string runMode;
			if (flag4)
			{
				runMode = ((_modeComboBox.Text == "地下竞技场") ? "ArenaUnderground" : "ArenaNormal");
			}
			else if (flag3)
			{
				runMode = "Constructed";
			}
			else
			{
				runMode = (ScriptRunMode.IsBattlegroundsDuos(_modeComboBox.Text) ? "BattlegroundsDuos" : "Battlegrounds");
			}
			loginSchedulePeriod2.RunMode = runMode;
			LoginSchedulePeriod loginSchedulePeriod3 = loginSchedulePeriod;
			string strategyName;
			if (flag3 | flag4)
			{
				strategyName = _account.StrategyName;
			}
			else
			{
				strategyName = (ScriptRunMode.IsBattlegroundsDuos(_modeComboBox.Text) ? BattlegroundsDuosStrategyCatalog.Normalize(_strategyComboBox.Text) : ParseBattlegroundsStrategy(_strategyComboBox.Text));
			}
			loginSchedulePeriod3.StrategyName = strategyName;
			LoginSchedulePeriod loginSchedulePeriod4 = loginSchedulePeriod;
			string text2 = _modeComboBox.Text;
			string constructedFormat;
			if (text2 == "狂野模式")
			{
				constructedFormat = "Wild";
			}
			else
			{
				constructedFormat = ((!(text2 == "休闲模式")) ? "Standard" : "Casual");
			}
			loginSchedulePeriod4.ConstructedFormat = constructedFormat;
			loginSchedulePeriod.ConstructedDeckName = (num.HasValue ? "" : text);
			loginSchedulePeriod.ConstructedDeckIndex = num ?? (-1);
			loginSchedulePeriod.ConstructedStrategyName = (flag3 ? ParseConstructedStrategy(_strategyComboBox.Text) : _account.ConstructedStrategyName);
			loginSchedulePeriod.ArenaStrategyName = (flag4 ? ArenaStrategyCatalog.Normalize(_strategyComboBox.Text) : _account.ArenaStrategyName);
			period = loginSchedulePeriod;
			return flag & flag2;
		}

		private void RefreshModeOptions(LoginSchedulePeriod? period)
		{
			bool flag = IsConstructedLabel(_modeComboBox.Text);
			bool flag2 = IsArenaLabel(_modeComboBox.Text);
			string text;
			if (period == null)
			{
				text = "";
			}
			else if (flag2)
			{
				text = ArenaStrategyCatalog.Display(period.ArenaStrategyName);
			}
			else
			{
				text = (flag ? FormatConstructedStrategy(period.ConstructedStrategyName) : FormatBattlegroundsStrategy(period.StrategyName));
			}
			string text2 = ((period == null) ? _deckComboBox.Text.Trim() : ConstructedDeckSelectionText.Format(period.ConstructedDeckName, period.ConstructedDeckIndex));
			_loading = true;
			try
			{
				_strategyComboBox.Items.Clear();
				if (flag2)
				{
					_strategyComboBox.Items.Add("更强AI");
					_strategyComboBox.Items.Add("更强AI2.0");
					_strategyComboBox.Items.Add("更强AI3.0");
					SelectOrAdd(_strategyComboBox, string.IsNullOrWhiteSpace(text) ? ArenaStrategyCatalog.Display(_account.ArenaStrategyName) : text);
				}
				else if (flag)
				{
					foreach (string constructedStrategyLabel in GetConstructedStrategyLabels(_allowStrongAi20, _allowStrongAi30))
					{
						_strategyComboBox.Items.Add(constructedStrategyLabel);
					}
					string text3 = (string.IsNullOrWhiteSpace(_account.ConstructedStrategyName) ? "传统基础" : FormatConstructedStrategy(_account.ConstructedStrategyName));
					SelectOrAdd(_strategyComboBox, string.IsNullOrWhiteSpace(text) ? text3 : text);
				}
				else if (ScriptRunMode.IsBattlegroundsDuos(_modeComboBox.Text))
				{
					_strategyComboBox.Items.AddRange(new object[2] { "内置双人", "AI3.0 双人" });
					_strategyComboBox.SelectedItem = BattlegroundsDuosStrategyCatalog.Display(period?.StrategyName ?? _account.StrategyName);
				}
				else
				{
					_strategyComboBox.Items.Add("内置酒馆");
					_strategyComboBox.Items.Add("超强AI2.0");
					_strategyComboBox.Items.Add("超强AI3.0");
					_strategyComboBox.Items.Add("超强AI");
					string text4 = FormatBattlegroundsStrategy(_account.StrategyName);
					string value = (string.IsNullOrWhiteSpace(text) ? text4 : text);
					if (BattlegroundsDuosStrategyCatalog.IsDuos(value))
					{
						value = ((BattlegroundsDuosStrategyCatalog.Normalize(value) == "NeteaseNativeBattlegroundsDuos") ? "超强AI3.0" : "内置酒馆");
					}
					SelectOrAdd(_strategyComboBox, value);
				}
				_strategyComboBox.Enabled = true;
				_deckComboBox.Enabled = flag;
				_deckComboBox.Items.Clear();
				_deckComboBox.Items.Add("");
				if (flag)
				{
					string text5 = _modeComboBox.Text;
					ConstructedFormat constructedFormat = ((text5 == "狂野模式") ? ConstructedFormat.Wild : ((text5 == "休闲模式") ? ConstructedFormat.Casual : ConstructedFormat.Standard));
					ConstructedFormat format = constructedFormat;
					foreach (string item in _deckCache.Load(_account.Id, format))
					{
						if (!_deckComboBox.Items.Contains(item))
						{
							_deckComboBox.Items.Add(item);
						}
					}
				}
				_deckComboBox.Text = (flag ? text2 : "");
			}
			finally
			{
				_loading = false;
			}
		}

		private void RaiseValueChanged()
		{
			if (!_loading)
			{
				ValueChanged?.Invoke();
			}
		}

		private static string FormatMode(LoginSchedulePeriod period)
		{
			if (ScriptRunMode.TryGetArenaVariant(period.RunMode, out var variant))
			{
				if (variant != ArenaVariant.Underground)
				{
					return "地上竞技场";
				}
				return "地下竞技场";
			}
			if (!string.Equals(period.RunMode, "Constructed", StringComparison.OrdinalIgnoreCase))
			{
				return ScriptRunMode.BattlegroundsLabel(period.RunMode);
			}
			return ConstructedSettings.ParseFormat(period.ConstructedFormat) switch
			{
				ConstructedFormat.Wild => "狂野模式", 
				ConstructedFormat.Casual => "休闲模式", 
				_ => "标准模式", 
			};
		}

		private static bool IsConstructedLabel(string? value)
		{
			switch (value)
			{
			case "标准模式":
			case "狂野模式":
			case "休闲模式":
				return true;
			default:
				return false;
			}
		}

		private static bool IsArenaLabel(string? value)
		{
			if (value == "地上竞技场" || value == "地下竞技场")
			{
				return true;
			}
			return false;
		}

		private static IEnumerable<string> GetConstructedStrategyLabels(bool allowStrongAi20, bool allowStrongAi30)
		{
			yield return "传统基础";
			yield return "最强AI";
			if (allowStrongAi20)
			{
				yield return "最强AI2.0";
			}
			if (allowStrongAi30)
			{
				yield return "最强AI2.1";
				yield return "最强AI3.0";
			}
		}

		private static string FormatBattlegroundsStrategy(string? value)
		{
			if (BattlegroundsDuosStrategyCatalog.IsDuos(value))
			{
				return BattlegroundsDuosStrategyCatalog.Display(value);
			}
			if (string.Equals(value, "NeteaseBoxBattlegroundsMax10", StringComparison.OrdinalIgnoreCase) || string.Equals(value, "NeteaseDirectBattlegrounds", StringComparison.OrdinalIgnoreCase) || string.Equals(value, "NeteaseNativeBattlegrounds", StringComparison.OrdinalIgnoreCase))
			{
				return "超强AI";
			}
			return "内置酒馆";
		}

		private static string ParseBattlegroundsStrategy(string? value)
		{
			if (string.Equals(value, "超强AI", StringComparison.OrdinalIgnoreCase) || string.Equals(value, "超强AI2.0", StringComparison.OrdinalIgnoreCase) || string.Equals(value, "超强AI3.0", StringComparison.OrdinalIgnoreCase))
			{
				return "NeteaseBoxBattlegroundsMax10";
			}
			return "BuiltInHeuristic";
		}

		private static string FormatConstructedStrategy(string? value)
		{
			switch (value?.Trim() ?? "")
			{
			case "NeteaseBoxConstructed":
			case "NeteaseDirectConstructed":
			case "NeteaseNativeConstructed":
			case "NeteaseFileConstructed":
			case "最强AI":
			case "网易盒子":
			case "最强AI2.0":
			case "最强AI2.1":
			case "最强AI 2.1":
			case "最强AI3.0":
				return "最强AI";
			default:
				return "传统基础";
			}
		}

		private static string ParseConstructedStrategy(string? value)
		{
			switch (value?.Trim() ?? "")
			{
			case "最强AI":
			case "网易盒子":
			case "最强AI2.0":
			case "最强AI2.1":
			case "最强AI 2.1":
			case "最强AI3.0":
			case "NeteaseBoxConstructed":
			case "NeteaseDirectConstructed":
			case "NeteaseNativeConstructed":
			case "NeteaseFileConstructed":
				return "NeteaseBoxConstructed";
			default:
				return "BuiltInConstructedBasic";
			}
		}

		private static void SelectOrAdd(ComboBox comboBox, string value)
		{
			if (!comboBox.Items.Contains(value))
			{
				comboBox.Items.Add(value);
			}
			comboBox.SelectedItem = value;
		}

		private static int? TryParseDeckIndex(string? value)
		{
			return ConstructedDeckSelectionText.ParseIndex(value);
		}

		private static ComboBox CreateDropDownList()
		{
			return new ComboBox
			{
				Dock = DockStyle.Fill,
				DropDownStyle = ComboBoxStyle.DropDownList,
				FlatStyle = FlatStyle.Flat,
				BackColor = InputColor,
				ForeColor = Color.White,
				Margin = new Padding(4, 0, 8, 0)
			};
		}

		private static ComboBox CreateEditableComboBox()
		{
			return new ComboBox
			{
				Dock = DockStyle.Fill,
				DropDownStyle = ComboBoxStyle.DropDown,
				FlatStyle = FlatStyle.Flat,
				BackColor = InputColor,
				ForeColor = Color.White,
				Margin = new Padding(4, 0, 8, 0),
				MaxLength = 120
			};
		}

		private static ComboBox CreateTimeComboBox(string value)
		{
			ComboBox comboBox = CreateEditableComboBox();
			comboBox.IntegralHeight = false;
			comboBox.DropDownHeight = 220;
			comboBox.MaxLength = 8;
			for (int i = 0; i < 1440; i += 30)
			{
				comboBox.Items.Add(TimeSpan.FromMinutes(i).ToString("hh\\:mm\\:ss", CultureInfo.InvariantCulture));
			}
			comboBox.Text = (TryNormalizeTime(value, out string normalized) ? normalized : "00:00:00");
			return comboBox;
		}

		private static bool TryNormalizeTime(string? value, out string normalized)
		{
			if (TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var result) && result >= TimeSpan.Zero && result < TimeSpan.FromDays(1.0))
			{
				normalized = result.ToString("hh\\:mm\\:ss", CultureInfo.InvariantCulture);
				return true;
			}
			normalized = "00:00:00";
			return false;
		}
	}

	private static readonly Color BackColorValue = Color.FromArgb(16, 21, 28);

	private static readonly Color CardColor = Color.FromArgb(25, 31, 40);

	private static readonly Color InputColor = Color.FromArgb(31, 38, 49);

	private static readonly Color AccentColor = AppVisuals.PrimaryButtonColor;

	private static readonly Color SecondaryColor = Color.FromArgb(58, 68, 82);

	private readonly ComboBox _accountComboBox = new ComboBox();

	private readonly FlowLayoutPanel _periodPanel = new FlowLayoutPanel();

	private readonly TableLayoutPanel _periodHeader;

	private readonly Label _statusLabel = new Label();

	private readonly List<SchedulePeriodRow> _periodRows = new List<SchedulePeriodRow>();

	private readonly ConstructedDeckCacheStore _deckCache = new ConstructedDeckCacheStore(ConstructedDeckCacheStore.DefaultPath);

	private readonly bool _allowUndergroundArena;

	private readonly bool _allowStrongAi20;

	private readonly bool _allowStrongAi30;

	private LoginCredential? _currentAccount;

	private bool _loading;

	private bool _dirty;

	private readonly float _baseFontSize;

	public event Action<LoginCredential>? AccountSaved;

	public MultiScheduleForm(IReadOnlyList<LoginCredential> accounts, Font font, bool allowUndergroundArena, bool allowStrongAi20, bool allowStrongAi30 = false)
		: this(accounts, font, allowUndergroundArena, allowStrongAi20, allowStrongAi30, null)
	{
	}

	public MultiScheduleForm(IReadOnlyList<LoginCredential> accounts, Font font, bool allowUndergroundArena, bool allowStrongAi20, bool allowStrongAi30, string? selectedAccountId)
	{
		MultiScheduleForm multiScheduleForm = this;
		_allowUndergroundArena = allowUndergroundArena;
		_allowStrongAi20 = allowStrongAi20;
		_allowStrongAi30 = allowStrongAi30;
		AutoScaleDimensions = new SizeF(96f, 96f);
		AutoScaleMode = AutoScaleMode.Dpi;
		Text = "账号多时段定时";
		StartPosition = FormStartPosition.CenterParent;
		FormBorderStyle = FormBorderStyle.Sizable;
		MinimizeBox = false;
		MaximizeBox = true;
		ShowInTaskbar = false;
		MinimumSize = new Size(640, 420);
		ClientSize = new Size(1180, 620);
		BackColor = BackColorValue;
		ForeColor = Color.Gainsboro;
		Icon = AppVisuals.CreateApplicationIcon();
		Font = font;
		_baseFontSize = font.SizeInPoints;
		TableLayoutPanel layout = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			Padding = new Padding(18),
			ColumnCount = 1,
			RowCount = 5
		};
		layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 0f));
		layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
		layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		Controls.Add(layout);
		TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			ColumnCount = 2,
			RowCount = 1,
			AutoSize = true,
			AutoSizeMode = AutoSizeMode.GrowAndShrink,
			Margin = Padding.Empty
		};
		tableLayoutPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 92f));
		tableLayoutPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		tableLayoutPanel.Controls.Add(CreateLabel("选择账号"), 0, 0);
		_accountComboBox.Dock = DockStyle.Fill;
		_accountComboBox.DropDownStyle = ComboBoxStyle.DropDownList;
		_accountComboBox.FlatStyle = FlatStyle.Flat;
		_accountComboBox.BackColor = InputColor;
		_accountComboBox.ForeColor = Color.White;
		foreach (LoginCredential account in accounts)
		{
			_accountComboBox.Items.Add(new AccountOption(account));
		}
		_accountComboBox.SelectedIndexChanged += AccountComboBox_SelectedIndexChanged;
		tableLayoutPanel.Controls.Add(_accountComboBox, 1, 0);
		layout.Controls.Add(tableLayoutPanel, 0, 0);
		TableLayoutPanel tableLayoutPanel2 = (_periodHeader = CreatePeriodLayout());
		tableLayoutPanel2.Dock = DockStyle.None;
		tableLayoutPanel2.Height = 38;
		tableLayoutPanel2.BackColor = CardColor;
		tableLayoutPanel2.Controls.Add(CreateHeaderLabel("序号"), 0, 0);
		tableLayoutPanel2.Controls.Add(CreateHeaderLabel("启动时间"), 1, 0);
		tableLayoutPanel2.Controls.Add(CreateHeaderLabel("停止时间"), 2, 0);
		tableLayoutPanel2.Controls.Add(CreateHeaderLabel("脚本模式"), 3, 0);
		tableLayoutPanel2.Controls.Add(CreateHeaderLabel("策略"), 4, 0);
		tableLayoutPanel2.Controls.Add(CreateHeaderLabel("卡组（战棋无需设置）"), 5, 0);
		tableLayoutPanel2.Controls.Add(CreateHeaderLabel("操作"), 6, 0);
		_periodPanel.Dock = DockStyle.Fill;
		_periodPanel.FlowDirection = FlowDirection.TopDown;
		_periodPanel.WrapContents = false;
		_periodPanel.AutoScroll = true;
		_periodPanel.BackColor = CardColor;
		_periodPanel.Padding = new Padding(0, 4, 0, 4);
		_periodPanel.SizeChanged += (object? _, EventArgs _) =>
		{
			multiScheduleForm.ResizePeriodRows();
		};
		_periodPanel.Controls.Add(tableLayoutPanel2);
		layout.Controls.Add(_periodPanel, 0, 2);
		_statusLabel.Dock = DockStyle.Fill;
		_statusLabel.AutoSize = true;
		_statusLabel.Padding = new Padding(0, 8, 0, 8);
		layout.SizeChanged += (object? _, EventArgs _) =>
		{
			multiScheduleForm._statusLabel.MaximumSize = new Size(Math.Max(100, layout.ClientSize.Width - layout.Padding.Horizontal - 8), 0);
		};
		_statusLabel.ForeColor = Color.FromArgb(151, 163, 178);
		_statusLabel.TextAlign = ContentAlignment.MiddleLeft;
		layout.Controls.Add(_statusLabel, 0, 3);
		FlowLayoutPanel flowLayoutPanel = new FlowLayoutPanel
		{
			Dock = DockStyle.Fill,
			FlowDirection = FlowDirection.RightToLeft,
			WrapContents = true,
			AutoSize = true,
			AutoSizeMode = AutoSizeMode.GrowAndShrink,
			Padding = new Padding(0, 8, 0, 0)
		};
		Button button = CreateButton("关闭", SecondaryColor);
		Button button2 = CreateButton("保存当前账号", AccentColor, 126);
		Button button3 = CreateButton("添加时段", SecondaryColor);
		button.Click += (object? _, EventArgs _) =>
		{
			multiScheduleForm.Close();
		};
		button2.Click += (object? _, EventArgs _) =>
		{
			multiScheduleForm.SaveCurrent(showSuccess: true);
		};
		button3.Click += (object? _, EventArgs _) =>
		{
			multiScheduleForm.AddPeriod(multiScheduleForm.CreateDefaultPeriod());
		};
		flowLayoutPanel.Controls.Add(button);
		flowLayoutPanel.Controls.Add(button2);
		flowLayoutPanel.Controls.Add(button3);
		layout.Controls.Add(flowLayoutPanel, 0, 4);
		FormClosing += MultiScheduleForm_FormClosing;
		Shown += (object? _, EventArgs _) =>
		{
			multiScheduleForm.FitScheduleToScreen();
			multiScheduleForm.ResizePeriodRows();
		};
		DpiChanged += (object? _, DpiChangedEventArgs _) =>
		{
			multiScheduleForm.BeginInvoke(() =>
			{
				multiScheduleForm.FitScheduleToScreen();
				multiScheduleForm.ResizePeriodRows();
			});
		};
		if (_accountComboBox.Items.Count > 0)
		{
			_accountComboBox.SelectedItem = _accountComboBox.Items.OfType<AccountOption>().FirstOrDefault((AccountOption item) => item.Account.Id == selectedAccountId) ?? _accountComboBox.Items[0];
		}
	}

	private void AccountComboBox_SelectedIndexChanged(object? sender, EventArgs e)
	{
		if (_loading || !(_accountComboBox.SelectedItem is AccountOption accountOption))
		{
			return;
		}
		if (_dirty && _currentAccount != null && !SaveCurrent(showSuccess: false))
		{
			_loading = true;
			_accountComboBox.SelectedItem = _accountComboBox.Items.OfType<AccountOption>().FirstOrDefault((AccountOption item) => item.Account.Id == _currentAccount.Id);
			_loading = false;
		}
		else
		{
			LoadAccount(accountOption.Account);
		}
	}

	private void LoadAccount(LoginCredential account)
	{
		_loading = true;
		try
		{
			_currentAccount = LoginCredentialStore.LoadById(account.Id) ?? account;
			_periodRows.Clear();
			_periodPanel.Controls.Clear();
			_periodPanel.Controls.Add(_periodHeader);
			foreach (LoginSchedulePeriod schedulePeriod in LoginCredentialStore.GetSchedulePeriods(_currentAccount))
			{
				AddPeriod(schedulePeriod, markDirty: false);
			}
			_dirty = false;
			_statusLabel.Text = $"{_currentAccount.Account} ({_currentAccount.Region}) · 已加载 {_periodRows.Count} 个时段；到点后按本行模式、策略和卡组启动";
		}
		finally
		{
			_loading = false;
		}
	}

	private LoginSchedulePeriod CreateDefaultPeriod()
	{
		LoginCredential loginCredential = _currentAccount ?? new LoginCredential();
		return new LoginSchedulePeriod
		{
			StartTime = "08:00:00",
			EndTime = "12:00:00",
			RunMode = loginCredential.RunMode,
			StrategyName = loginCredential.StrategyName,
			ConstructedFormat = loginCredential.ConstructedFormat,
			ConstructedDeckName = loginCredential.ConstructedDeckName,
			ConstructedDeckIndex = loginCredential.ConstructedDeckIndex,
			ConstructedStrategyName = loginCredential.ConstructedStrategyName,
			ArenaStrategyName = loginCredential.ArenaStrategyName
		};
	}

	private void AddPeriod(LoginSchedulePeriod period, bool markDirty = true)
	{
		LoginCredential account = _currentAccount ?? new LoginCredential();
		SchedulePeriodRow row = new SchedulePeriodRow(_periodRows.Count + 1, account, period, _deckCache, _allowUndergroundArena, _allowStrongAi20, _allowStrongAi30);
		row.ValueChanged += MarkDirty;
		row.DeleteRequested += () =>
		{
			RemovePeriod(row);
		};
		_periodRows.Add(row);
		_periodPanel.Controls.Add(row);
		ResizePeriodRows();
		UpdateRowNumbers();
		if (markDirty)
		{
			MarkDirty();
		}
	}

	private void RemovePeriod(SchedulePeriodRow row)
	{
		if (_periodRows.Count <= 1)
		{
			_statusLabel.Text = "每个账号至少保留一个运行时段。";
			return;
		}
		_periodRows.Remove(row);
		_periodPanel.Controls.Remove(row);
		row.Dispose();
		UpdateRowNumbers();
		MarkDirty();
	}

	private bool SaveCurrent(bool showSuccess)
	{
		if (_currentAccount == null)
		{
			return true;
		}
		List<LoginSchedulePeriod> list = new List<LoginSchedulePeriod>();
		HashSet<string> hashSet = new HashSet<string>(StringComparer.Ordinal);
		foreach (SchedulePeriodRow periodRow in _periodRows)
		{
			if (!periodRow.TryGetPeriod(out LoginSchedulePeriod period))
			{
				_statusLabel.Text = $"第 {periodRow.Number} 个时段格式不正确，请使用 00:00:00 到 23:59:59。";
				return false;
			}
			if (!_allowUndergroundArena && ScriptRunMode.TryGetArenaVariant(period.RunMode, out var variant) && variant == ArenaVariant.Underground)
			{
				_statusLabel.Text = $"第 {periodRow.Number} 个时段使用了未授权的地下竞技场全自动化模式。";
				return false;
			}
			if (ScriptRunMode.IsConstructed(period.RunMode) && ((!_allowStrongAi30 && (string.Equals(period.ConstructedStrategyName, "NeteaseNativeConstructed", StringComparison.OrdinalIgnoreCase) || period.ConstructedStrategyName == "NeteaseFileConstructed")) || (!_allowStrongAi20 && string.Equals(period.ConstructedStrategyName, "NeteaseDirectConstructed", StringComparison.OrdinalIgnoreCase))))
			{
				_statusLabel.Text = $"第 {periodRow.Number} 个时段使用了未授权的最强AI直连策略。";
				return false;
			}
			string item = period.StartTime + "|" + period.EndTime;
			if (!hashSet.Add(item))
			{
				_statusLabel.Text = $"第 {periodRow.Number} 个时段与已有时段重复。";
				return false;
			}
			list.Add(period);
		}
		try
		{
			LoginCredentialStore.ValidateSchedulePeriods(list);
		}
		catch (ArgumentException ex)
		{
			_statusLabel.Text = ex.Message;
			return false;
		}
		_currentAccount.SchedulePeriods = list;
		_currentAccount.RunStartTime = list[0].StartTime;
		_currentAccount.RunEndTime = list[0].EndTime;
		LoginCredentialStore.SynchronizeSingleScheduleDefaults(_currentAccount);
		try
		{
			LoginCredentialStore.Save(_currentAccount, _currentAccount.UpdatedAtUtcTicks);
		}
		catch (InvalidOperationException ex2)
		{
			_statusLabel.Text = ex2.Message;
			return false;
		}
		_currentAccount = LoginCredentialStore.LoadById(_currentAccount.Id) ?? _currentAccount;
		_dirty = false;
		_statusLabel.Text = (showSuccess ? $"已保存 {_periodRows.Count} 个时段及对应运行方案。" : $"已自动保存 {_periodRows.Count} 个时段及对应运行方案。");
		AccountSaved?.Invoke(_currentAccount);
		return true;
	}

	private void MultiScheduleForm_FormClosing(object? sender, FormClosingEventArgs e)
	{
		if (!_dirty)
		{
			return;
		}
		switch (MessageBox.Show(this, "当前账号的多时段设置尚未保存，是否保存后关闭？", "设置多时段", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question))
		{
		case DialogResult.Cancel:
			e.Cancel = true;
			break;
		case DialogResult.Yes:
			if (!SaveCurrent(showSuccess: false))
			{
				e.Cancel = true;
			}
			break;
		}
	}

	private void MarkDirty()
	{
		if (!_loading)
		{
			_dirty = true;
			_statusLabel.Text = "设置已修改，请保存当前账号。";
		}
	}

	private void UpdateRowNumbers()
	{
		for (int i = 0; i < _periodRows.Count; i++)
		{
			_periodRows[i].Number = i + 1;
		}
	}

	private void ResizePeriodRows()
	{
		float num = Math.Max((float)DeviceDpi / 96f, Font.SizeInPoints / _baseFontSize);
		int width = Math.Max((int)(1120f * num), _periodPanel.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 8);
		_periodHeader.Width = width;
		_periodHeader.Height = Math.Max((int)(38f * num), Font.Height + (int)(16f * num));
		int[] array = new int[7] { 52, 145, 145, 122, 190, 0, 80 };
		for (int i = 0; i < array.Length; i++)
		{
			if (array[i] > 0)
			{
				_periodHeader.ColumnStyles[i].Width = (float)array[i] * num;
			}
		}
		foreach (SchedulePeriodRow periodRow in _periodRows)
		{
			periodRow.Font = Font;
			periodRow.ApplyDpi(num);
			periodRow.Width = width;
		}
	}

	private void FitScheduleToScreen()
	{
		Rectangle workingArea = Screen.FromControl(Owner ?? this).WorkingArea;
		MinimumSize = new Size(Math.Min((int)((float)(640 * DeviceDpi) / 96f), workingArea.Width), Math.Min((int)((float)(420 * DeviceDpi) / 96f), workingArea.Height));
		Size = new Size(Math.Min(Width, workingArea.Width), Math.Min(Height, workingArea.Height));
		Location = new Point(Math.Clamp(Left, workingArea.Left, Math.Max(workingArea.Left, workingArea.Right - Width)), Math.Clamp(Top, workingArea.Top, Math.Max(workingArea.Top, workingArea.Bottom - Height)));
	}

	private static TableLayoutPanel CreatePeriodLayout()
	{
		return new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			ColumnCount = 7,
			RowCount = 1,
			Margin = Padding.Empty,
			ColumnStyles = 
			{
				new ColumnStyle(SizeType.Absolute, 52f),
				new ColumnStyle(SizeType.Absolute, 145f),
				new ColumnStyle(SizeType.Absolute, 145f),
				new ColumnStyle(SizeType.Absolute, 122f),
				new ColumnStyle(SizeType.Absolute, 190f),
				new ColumnStyle(SizeType.Percent, 100f),
				new ColumnStyle(SizeType.Absolute, 80f)
			}
		};
	}

	private static Label CreateLabel(string text)
	{
		return new Label
		{
			Text = text,
			Dock = DockStyle.Fill,
			TextAlign = ContentAlignment.MiddleLeft,
			ForeColor = Color.Gainsboro
		};
	}

	private static Label CreateHeaderLabel(string text)
	{
		return new Label
		{
			Text = text,
			Dock = DockStyle.Fill,
			TextAlign = ContentAlignment.MiddleCenter,
			ForeColor = Color.FromArgb(151, 163, 178)
		};
	}

	private static Button CreateButton(string text, Color color, int width = 104)
	{
		return new Button
		{
			Text = text,
			AutoSize = true,
			AutoSizeMode = AutoSizeMode.GrowAndShrink,
			Padding = new Padding(10, 5, 10, 5),
			Width = width,
			Height = 34,
			Dock = DockStyle.None,
			FlatStyle = FlatStyle.Flat,
			BackColor = color,
			ForeColor = ((color.ToArgb() == AccentColor.ToArgb()) ? AppVisuals.PrimaryButtonTextColor : Color.White),
			Cursor = Cursors.Hand
		};
	}
}
