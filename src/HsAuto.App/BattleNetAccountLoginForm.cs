using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using HsAuto.Login;
using HsAuto.Remote;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace HsAuto.App;

internal sealed class BattleNetAccountLoginForm : Form
{
	private sealed record LoginRegionOption(string Name, string Code, string LoginUrl)
	{
		public static readonly LoginRegionOption[] All = new LoginRegionOption[5]
		{
			new LoginRegionOption("中国", "CN", "https://account.battlenet.com.cn/login/zh/?app=wtcg&showCredentials=true"),
			new LoginRegionOption("亚服", "KR", "https://account.battle.net/login/zh/?app=wtcg&showCredentials=true"),
			new LoginRegionOption("美服", "US", "https://account.battle.net/login/en/?app=wtcg&showCredentials=true"),
			new LoginRegionOption("欧服", "EU", "https://account.battle.net/login/en/?app=wtcg&showCredentials=true"),
			new LoginRegionOption("台服", "TW", "https://account.battle.net/login/zh-tw/?app=wtcg&showCredentials=true")
		};

		public override string ToString()
		{
			return Name + " (" + Code + ")";
		}
	}

	private static readonly Color WindowColor = Color.FromArgb(245, 247, 250);

	private static readonly Color CardColor = Color.White;

	private static readonly Color InputColor = Color.White;

	private static readonly Color TextColor = Color.FromArgb(48, 49, 51);

	private static readonly Color AccentColor = AppVisuals.PrimaryButtonColor;

	private static readonly Color MutedTextColor = Color.FromArgb(80, 88, 100);

	private static readonly Color ErrorTextColor = Color.FromArgb(180, 50, 50);

	private static readonly Regex StsTokenRegex = new Regex("\\b[A-Z]{2,5}-[A-Za-z0-9]{20,}-\\d{4,}\\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);

	private readonly LoginCredential? _existingAccount;

	private readonly bool _newcomerTutorialDefault;

	private readonly TextBox _accountTextBox = new TextBox();

	private readonly ComboBox _regionComboBox = new ComboBox();

	private readonly Label _statusLabel = new Label();

	private readonly Label _detailLabel = new Label();

	private readonly Button _startButton = new Button();

	private readonly Button _neteaseButton = new Button();

	private bool _neteaseShortcutPending;

	private readonly WebView2 _webView = new WebView2();

	private readonly ToolStripButton _fitPageButton = new ToolStripButton("适应窗口")
	{
		CheckOnClick = true,
		Checked = true
	};

	private readonly ToolStripLabel _zoomLabel = new ToolStripLabel("100%");

	private readonly Timer _scanTimer = new Timer
	{
		Interval = 2500
	};

	private readonly string _webViewUserDataFolder = Path.Combine(Path.GetTempPath(), "HsAuto.WebLogin", Guid.NewGuid().ToString("N"));

	private LoginCredential? _activeAccount;

	private bool _running;

	private bool _completed;

	private bool _handlingToken;

	private readonly EmailLoginInput? _automation;

	private readonly bool _manualVerification;

	private bool _credentialRejectionConfirmed;

	private readonly LoginProxyConnection? _loginProxy;

	private EmailLoginProxyTunnel? _proxyTunnel;

	private readonly Timer _automationTimer = new Timer
	{
		Interval = 250
	};

	private DateTime _automationDeadline;

	private bool _automationStepBusy;

	private DateTime _emailSubmittedAtUtc;

	private bool _passwordVisible;

	private string? _previousNavigation;

	public string AutomationPhase { get; private set; } = "loading";

	public string CapturedToken { get; private set; } = "";

	public string FailureCode { get; private set; } = "cancelled";

	public string FailureDetail { get; private set; } = "";

	public int ProxyLoginConnections => _proxyTunnel?.LoginConnections ?? 0;

	public string? SavedAccountId { get; private set; }

	public BattleNetAccountLoginForm(LoginCredential? existingAccount = null, bool newcomerTutorialDefault = false, EmailLoginInput? automation = null, LoginProxyConnection? proxy = null, bool manualVerification = false)
	{
		BattleNetAccountLoginForm battleNetAccountLoginForm = this;
		if ((object)automation != null && !automation.CanAutomate)
		{
			throw new ArgumentException("国服及 @163.com 网易邮箱不启动邮箱自动登录，请使用国服 Token 添加账号。", "automation");
		}
		_existingAccount = existingAccount;
		_newcomerTutorialDefault = newcomerTutorialDefault;
		_automation = automation;
		_manualVerification = manualVerification;
		_loginProxy = (manualVerification ? null : proxy);
		InitializeUi();
		if (automation != null)
		{
			_accountTextBox.Text = automation.Email;
			_regionComboBox.SelectedItem = LoginRegionOption.All.First((LoginRegionOption r) => r.Code == automation.Region);
			_automationTimer.Tick += async (object? _, EventArgs _) =>
			{
				await battleNetAccountLoginForm.AutomateAsync();
			};
		}
	}

	protected override void OnShown(EventArgs e)
	{
		Rectangle workingArea = Screen.FromControl(Owner ?? this).WorkingArea;
		MinimumSize = new Size(Math.Min(640, workingArea.Width - 24), Math.Min(440, workingArea.Height - 24));
		Size = new Size(Math.Min(Width, workingArea.Width - 24), Math.Min(Height, workingArea.Height - 24));
		Location = new Point(Math.Clamp(Left, workingArea.Left, Math.Max(workingArea.Left, workingArea.Right - Width)), Math.Clamp(Top, workingArea.Top, Math.Max(workingArea.Top, workingArea.Bottom - Height)));
		base.OnShown(e);
		if (_automation != null)
		{
			_automationDeadline = DateTime.UtcNow.AddSeconds(_manualVerification ? 1500 : 120);
			_automationTimer.Start();
			BeginInvoke(async () =>
			{
				await StartCaptureAsync();
			});
		}
		else if (string.IsNullOrWhiteSpace(_accountTextBox.Text))
		{
			_accountTextBox.Focus();
		}
		else
		{
			_startButton.Focus();
		}
	}

	protected override void OnFormClosed(FormClosedEventArgs e)
	{
		_scanTimer.Stop();
		_automationTimer.Stop();
		_automationTimer.Dispose();
		_webView.Dispose();
		_proxyTunnel?.Dispose();
		TryDeleteWebViewFolder();
		base.OnFormClosed(e);
	}

	private void InitializeUi()
	{
		Text = (_manualVerification ? "手动验证登录 · 直连（不使用代理）" : "游戏账号登录");
		StartPosition = FormStartPosition.CenterParent;
		MinimumSize = new Size(820, 680);
		ClientSize = new Size(1120, 900);
		BackColor = WindowColor;
		ForeColor = TextColor;
		Icon = AppVisuals.CreateApplicationIcon();
		Font = new Font("Microsoft YaHei UI", 9f);
		AutoScaleDimensions = new SizeF(96f, 96f);
		AutoScaleMode = AutoScaleMode.Dpi;
		TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			ColumnCount = 1,
			RowCount = 5,
			Padding = new Padding(12)
		};
		tableLayoutPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		Controls.Add(tableLayoutPanel);
		TableLayoutPanel tableLayoutPanel2 = new TableLayoutPanel
		{
			Dock = DockStyle.Top,
			AutoSize = true,
			ColumnCount = 1,
			Margin = new Padding(0, 0, 0, 6)
		};
		tableLayoutPanel2.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		Label titleLabel = new Label
		{
			AutoSize = true,
			Dock = DockStyle.Top,
			Font = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold),
			ForeColor = TextColor,
			Text = "登录官方网页，自动保存账号"
		};
		tableLayoutPanel2.Controls.Add(titleLabel);
		tableLayoutPanel2.Controls.Add(new Label
		{
			AutoSize = true,
			Dock = DockStyle.Top,
			Margin = new Padding(2, 3, 0, 0),
			ForeColor = MutedTextColor,
			Text = ((_automation == null) ? "填写账号备注后选择登录方式；密码和验证码只在下方官方网页输入。" : "按步骤等待官方登录页就绪；导入原文保留在账号列，捕获成功后完成添加。")
		});
		tableLayoutPanel.Controls.Add(tableLayoutPanel2, 0, 0);
		TableLayoutPanel tableLayoutPanel3 = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			BackColor = CardColor,
			ColumnCount = 4,
			RowCount = 1,
			AutoSize = true,
			Padding = new Padding(10, 6, 10, 6),
			Margin = new Padding(0, 0, 0, 6)
		};
		tableLayoutPanel3.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 72f));
		tableLayoutPanel3.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 68f));
		tableLayoutPanel3.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 72f));
		tableLayoutPanel3.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 32f));
		tableLayoutPanel.Controls.Add(tableLayoutPanel3, 0, 1);
		tableLayoutPanel3.Controls.Add(CreateLabel("账号备注"), 0, 0);
		ConfigureInput(_accountTextBox);
		_accountTextBox.PlaceholderText = "随意填写即可，方便自己识别账号";
		_accountTextBox.Text = _existingAccount?.Account ?? "";
		tableLayoutPanel3.Controls.Add(_accountTextBox, 1, 0);
		tableLayoutPanel3.Controls.Add(CreateLabel("服务器"), 2, 0);
		_regionComboBox.Dock = DockStyle.Fill;
		_regionComboBox.DropDownStyle = ComboBoxStyle.DropDownList;
		_regionComboBox.BackColor = InputColor;
		_regionComboBox.ForeColor = TextColor;
		_regionComboBox.FlatStyle = FlatStyle.Flat;
		LoginRegionOption[] all = LoginRegionOption.All;
		foreach (LoginRegionOption item in all)
		{
			_regionComboBox.Items.Add(item);
		}
		string selectedRegion = _existingAccount?.Region ?? "CN";
		_regionComboBox.SelectedItem = LoginRegionOption.All.FirstOrDefault((LoginRegionOption loginRegionOption) => string.Equals(loginRegionOption.Code, selectedRegion, StringComparison.OrdinalIgnoreCase)) ?? LoginRegionOption.All[0];
		tableLayoutPanel3.Controls.Add(_regionComboBox, 3, 0);
		_regionComboBox.SelectedIndexChanged += (object? _, EventArgs _) =>
		{
			_neteaseButton.Enabled = !_running && GetSelectedRegion().Code == "CN";
		};
		TableLayoutPanel tableLayoutPanel4 = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			BackColor = CardColor,
			ColumnCount = 1,
			RowCount = 2,
			AutoSize = true,
			Padding = new Padding(10, 6, 10, 6),
			Margin = new Padding(0, 0, 0, 6)
		};
		tableLayoutPanel4.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		tableLayoutPanel4.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel4.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel.Controls.Add(tableLayoutPanel4, 0, 2);
		_statusLabel.Dock = DockStyle.Fill;
		_statusLabel.AutoSize = true;
		_statusLabel.Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold);
		_statusLabel.ForeColor = TextColor;
		_statusLabel.TextAlign = ContentAlignment.MiddleLeft;
		_statusLabel.Text = "准备开始";
		tableLayoutPanel4.Controls.Add(_statusLabel, 0, 0);
		_detailLabel.Dock = DockStyle.Fill;
		_detailLabel.AutoSize = true;
		_detailLabel.Margin = new Padding(3, 3, 3, 3);
		_detailLabel.ForeColor = MutedTextColor;
		_detailLabel.TextAlign = ContentAlignment.MiddleLeft;
		_detailLabel.Text = "完成登录后窗口会自动关闭；网页可缩放，也可滚动查看完整内容。";
		tableLayoutPanel4.Controls.Add(_detailLabel, 0, 1);
		_webView.Dock = DockStyle.Fill;
		_webView.DefaultBackgroundColor = Color.FromArgb(18, 22, 28);
		_webView.SizeChanged += (object? _, EventArgs _) =>
		{
			UpdateBrowserZoom();
		};
		Panel panel = new Panel
		{
			Dock = DockStyle.Fill,
			Margin = Padding.Empty
		};
		ToolStrip browserTools = new ToolStrip
		{
			Dock = DockStyle.Top,
			GripStyle = ToolStripGripStyle.Hidden,
			BackColor = CardColor,
			ForeColor = TextColor,
			Padding = new Padding(4, 0, 4, 0)
		};
		ToolStripButton toolStripButton = new ToolStripButton("−")
		{
			ToolTipText = "缩小网页"
		};
		ToolStripButton toolStripButton2 = new ToolStripButton("＋")
		{
			ToolTipText = "放大网页"
		};
		toolStripButton.Click += (object? _, EventArgs _) =>
		{
			ChangeBrowserZoom(-0.1);
		};
		toolStripButton2.Click += (object? _, EventArgs _) =>
		{
			ChangeBrowserZoom(0.1);
		};
		_fitPageButton.Click += (object? _, EventArgs _) =>
		{
			UpdateBrowserZoom();
		};
		browserTools.Items.AddRange(new ToolStripItem[6]
		{
			new ToolStripLabel("网页缩放"),
			toolStripButton,
			_zoomLabel,
			toolStripButton2,
			new ToolStripSeparator(),
			_fitPageButton
		});
		panel.Controls.Add(_webView);
		panel.Controls.Add(browserTools);
		tableLayoutPanel.Controls.Add(panel, 0, 3);
		FlowLayoutPanel flowLayoutPanel = new FlowLayoutPanel
		{
			Dock = DockStyle.Fill,
			AutoSize = true,
			FlowDirection = FlowDirection.RightToLeft,
			WrapContents = true,
			Padding = new Padding(0, 6, 0, 0)
		};
		tableLayoutPanel.Controls.Add(flowLayoutPanel, 0, 4);
		Button button = CreateButton("取消", Color.FromArgb(63, 71, 84));
		button.Name = "LoginCancelButton";
		button.DialogResult = DialogResult.Cancel;
		_startButton.Name = "BattleNetLoginButton";
		ConfigureButton(_startButton, "打开战网登录", AccentColor);
		_startButton.Size = new Size(150, 38);
		_startButton.Click += async (object? _, EventArgs _) =>
		{
			await StartCaptureAsync();
		};
		flowLayoutPanel.Controls.Add(_startButton);
		ConfigureButton(_neteaseButton, "打开网易账号登录（国服）", Color.FromArgb(190, 45, 55));
		_neteaseButton.Name = "NeteaseLoginButton";
		_neteaseButton.Size = new Size(230, 38);
		_neteaseButton.Enabled = GetSelectedRegion().Code == "CN";
		_neteaseButton.Click += async (object? _, EventArgs _) =>
		{
			await StartCaptureAsync(netease: true);
		};
		flowLayoutPanel.Controls.Add(_neteaseButton);
		button.Size = new Size(100, 38);
		flowLayoutPanel.Controls.Add(button);
		CancelButton = button;
		FontChanged += (object? _, EventArgs _) =>
		{
			Font font = titleLabel.Font;
			Font font2 = _statusLabel.Font;
			titleLabel.Font = new Font(Font.FontFamily, Font.Size * 12f / 9f, FontStyle.Bold);
			_statusLabel.Font = new Font(Font.FontFamily, Font.Size * 10f / 9f, FontStyle.Bold);
			browserTools.Font = Font;
			font.Dispose();
			font2.Dispose();
		};
		browserTools.Font = Font;
		_scanTimer.Tick += async (object? _, EventArgs _) =>
		{
			await ScanBrowserStateAsync();
		};
	}

	private async Task StartCaptureAsync(bool netease = false)
	{
		if (_running || (netease && GetSelectedRegion().Code != "CN"))
		{
			return;
		}
		string text = _accountTextBox.Text.Trim();
		if (string.IsNullOrWhiteSpace(text))
		{
			SetStatus("请先填写账号备注", "随意填写即可，方便自己识别账号。", isError: true);
			_accountTextBox.Focus();
			return;
		}
		LoginRegionOption region = GetSelectedRegion();
		_running = true;
		_completed = false;
		_handlingToken = false;
		_neteaseShortcutPending = netease;
		SetInputsEnabled(enabled: false);
		try
		{
			BattleNetAccountLoginForm battleNetAccountLoginForm = this;
			LoginCredential activeAccount;
			if (!(_automation != null))
			{
				string code = region.Code;
				string accountId = _existingAccount?.Id;
				bool? newcomerTutorialEnabled = ((_existingAccount == null) ? new bool?(_newcomerTutorialDefault) : ((bool?)null));
				activeAccount = LoginCredentialStore.SaveAccount(text, code, null, accountId, null, null, null, null, null, null, null, null, null, null, null, null, newcomerTutorialEnabled);
			}
			else
			{
				activeAccount = new LoginCredential
				{
					Account = _automation.OriginalLine,
					Region = _automation.Region
				};
			}
			battleNetAccountLoginForm._activeAccount = activeAccount;
			if (_automation == null)
			{
				LoginCredentialStore.SelectAccount(_activeAccount.Id);
				SavedAccountId = _activeAccount.Id;
			}
			SetStatus(_activeAccount.HasToken ? "正在验证网页登录" : "正在等待首次 STS Token", _activeAccount.HasToken ? "此账号已有 Token；捕获到同账号 Token 后只验证身份，不会覆盖保存。" : "请在下方官方网页完成登录，成功后将加密保存账号登录信息。");
			await InitializeWebViewAsync();
			_scanTimer.Start();
			_webView.CoreWebView2.Navigate(region.LoginUrl);
		}
		catch (Exception ex)
		{
			if (_automation != null)
			{
				FailAutomation("initialization-failed");
				return;
			}
			SetStatus("网页登录初始化失败", ex.Message, isError: true);
			AllowRetry();
		}
	}

	private async Task InitializeWebViewAsync()
	{
		if (_webView.CoreWebView2 != null)
		{
			return;
		}
		Directory.CreateDirectory(_webViewUserDataFolder);
		CoreWebView2EnvironmentOptions options = ((_automation == null) ? null : new CoreWebView2EnvironmentOptions("--no-proxy-server"));
		if (_loginProxy != null)
		{
			_proxyTunnel = new EmailLoginProxyTunnel(_loginProxy);
			options = new CoreWebView2EnvironmentOptions("--proxy-server=" + _proxyTunnel.Address + " --proxy-bypass-list=<-loopback>");
		}
		CoreWebView2Environment environment = await CoreWebView2Environment.CreateAsync(null, _webViewUserDataFolder, options);
		await _webView.EnsureCoreWebView2Async(environment);
		CoreWebView2 core = _webView.CoreWebView2 ?? throw new InvalidOperationException("WebView2 初始化后仍不可用。");
		core.Settings.AreDevToolsEnabled = false;
		core.Settings.AreDefaultContextMenusEnabled = false;
		_webView.ZoomFactorChanged += (object? _, EventArgs _) =>
		{
			_zoomLabel.Text = $"{_webView.ZoomFactor:P0}";
		};
		UpdateBrowserZoom();
		core.NewWindowRequested += (object? _, CoreWebView2NewWindowRequestedEventArgs args) =>
		{
			args.Handled = true;
			core.Navigate(args.Uri);
		};
		core.NavigationStarting += (object? _, CoreWebView2NavigationStartingEventArgs args) =>
		{
			if (TryCaptureLocalCallback(args.Uri))
			{
				args.Cancel = true;
			}
			else
			{
				_previousNavigation = (IsOfficialUri(args.Uri) ? args.Uri : null);
				if (_automation == null || IsOfficialUri(args.Uri))
				{
					TryCaptureToken(args.Uri, "navigation");
				}
			}
		};
		core.SourceChanged += async (object? _, CoreWebView2SourceChangedEventArgs _) =>
		{
			if (!TryCaptureLocalCallback(_webView.Source?.ToString()))
			{
				if (_automation == null || IsOfficialUri(_webView.Source?.ToString()))
				{
					TryCaptureToken(_webView.Source?.ToString(), "source");
				}
				await ScanBrowserStateAsync();
			}
		};
		core.NavigationCompleted += async (object? _, CoreWebView2NavigationCompletedEventArgs args) =>
		{
			if (args.IsSuccess)
			{
				UpdateBrowserZoom();
			}
			if (args.IsSuccess)
			{
				await OpenNeteaseProviderAsync();
			}
			if (!_completed && _automation != null && !args.IsSuccess)
			{
				FailureDetail = args.WebErrorStatus.ToString() + ":" + (_proxyTunnel?.LastFailureCode ?? "direct");
			}
			await ScanBrowserStateAsync();
		};
		core.WebResourceResponseReceived += WebResourceResponseReceived;
	}

	private async void WebResourceResponseReceived(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs args)
	{
		if (_completed || (_automation != null && !IsOfficialUri(args.Request.Uri)))
		{
			return;
		}
		if (_automation != null && !_manualVerification
			&& EmailLoginAutomation.IsCredentialRejectionResponse(args.Request.Uri, args.Request.Method, args.Response.StatusCode))
		{
			_credentialRejectionConfirmed = true;
			return;
		}
		TryCaptureToken(args.Request.Uri, "request");
		try
		{
			foreach (KeyValuePair<string, string> header in args.Response.Headers)
			{
				TryCaptureToken(header.Key + ": " + header.Value, "response-header");
			}
		}
		catch
		{
		}
		if (!ShouldInspectResponse(args.Request.Uri, args.Response.Headers))
		{
			return;
		}
		try
		{
			await using Stream stream = await args.Response.GetContentAsync();
			if (stream != null)
			{
				byte[] array = await ReadLimitedAsync(stream, 2097152);
				if (array.Length != 0)
				{
					TryCaptureToken(Encoding.UTF8.GetString(array), "response-body");
					TryCaptureToken(Encoding.Unicode.GetString(array), "response-body");
					return;
				}
				return;
			}
		}
		catch
		{
		}
	}

	private async Task ScanBrowserStateAsync()
	{
		if (_completed || _webView.CoreWebView2 == null || (_automation != null && !IsOfficialUri(_webView.Source?.ToString())))
		{
			return;
		}
		try
		{
			TryCaptureToken(_webView.Source?.ToString(), "source");
			string candidate = JsonSerializer.Deserialize<string>(await _webView.CoreWebView2.ExecuteScriptAsync("(() => {\r\n  const parts = [location.href];\r\n  if (document.body) parts.push(document.body.innerText || \"\");\r\n  for (const store of [localStorage, sessionStorage]) {\r\n    for (let index = 0; index < store.length; index++) {\r\n      const key = store.key(index);\r\n      parts.push(`${key}=${store.getItem(key)}`);\r\n    }\r\n  }\r\n  return parts.join(\"\\n\");\r\n})();"));
			TryCaptureToken(candidate, "page");
		}
		catch
		{
		}
		try
		{
			foreach (CoreWebView2Cookie item in await _webView.CoreWebView2.CookieManager.GetCookiesAsync(null))
			{
				string text = item.Domain.TrimStart('.');
				if (!(_automation != null) || !(text != "battle.net") || text.EndsWith(".battle.net", StringComparison.OrdinalIgnoreCase))
				{
					TryCaptureToken($"{item.Domain};{item.Name}={item.Value}", "cookie");
				}
			}
		}
		catch
		{
		}
	}

	private void TryCaptureToken(string? candidate, string source)
	{
		if (_completed || _handlingToken || string.IsNullOrWhiteSpace(candidate))
		{
			return;
		}
		Match match = StsTokenRegex.Match(candidate);
		if (match.Success)
		{
			string token = match.Value.Trim();
			BeginInvoke(async () =>
			{
				await HandleCapturedTokenAsync(token, source);
			});
		}
	}

	private bool TryCaptureLocalCallback(string? url)
	{
		if (!BattleNetLoginCallback.TryRead(url, _previousNavigation, out string token))
		{
			return false;
		}
		if (!_completed && !_handlingToken)
		{
			_automationTimer.Stop();
			_scanTimer.Stop();
			AutomationPhase = "token-captured";
			BeginInvoke(async () =>
			{
				await HandleCapturedTokenAsync(token, "official-callback");
			});
		}
		return true;
	}

	private async Task HandleCapturedTokenAsync(string token, string source)
	{
		if (_completed || _handlingToken)
		{
			return;
		}
		_handlingToken = true;
		try
		{
			LoginCredential activeAccount = _activeAccount;
			if (activeAccount == null)
			{
				return;
			}
			string tokenOwnerKey = LoginCredentialStore.GetTokenOwnerKey(token);
			if (string.IsNullOrWhiteSpace(tokenOwnerKey))
			{
				SetStatus("已拒绝无效 Token", "捕获内容不是可长期复用的 STS Token。", isError: true);
				AllowRetry();
				return;
			}
			if (_automation != null)
			{
				CapturedToken = token;
				FailureCode = "";
				FailureDetail = "";
				_completed = true;
				_automationTimer.Stop();
				_scanTimer.Stop();
				DialogResult = DialogResult.OK;
				Close();
				return;
			}
			LoginCredential loginCredential = LoginCredentialStore.LoadById(activeAccount.Id) ?? activeAccount;
			if (loginCredential.HasToken)
			{
				string tokenOwnerKey2 = LoginCredentialStore.GetTokenOwnerKey(loginCredential.Token);
				if (!string.IsNullOrWhiteSpace(tokenOwnerKey2) && string.Equals(tokenOwnerKey2, tokenOwnerKey, StringComparison.OrdinalIgnoreCase))
				{
					CompleteSuccessfully(loginCredential, "网页登录验证通过，原 Token 已保留。");
					return;
				}
				SetStatus("登录账号不一致", "网页中捕获到的 STS Token 与该账号原有 Token 身份不一致，已拒绝覆盖。", isError: true);
				AllowRetry();
				return;
			}
			TokenUpdateResult tokenUpdateResult = LoginCredentialStore.TryUpdateToken(activeAccount.Id, token);
			if (tokenUpdateResult != TokenUpdateResult.Updated)
			{
				SetStatus("Token 保存失败", BuildTokenError(tokenUpdateResult), isError: true);
				AllowRetry();
				return;
			}
			LoginCredential account = LoginCredentialStore.LoadById(activeAccount.Id) ?? activeAccount;
			CompleteSuccessfully(account, "已从网页登录捕获首次 STS Token 并加密保存。来源：" + source);
		}
		finally
		{
			_handlingToken = false;
		}
		await Task.CompletedTask;
	}

	private void CompleteSuccessfully(LoginCredential account, string message)
	{
		_completed = true;
		_scanTimer.Stop();
		SavedAccountId = account.Id;
		SetStatus("Token 处理完成", account.Account + "：" + message);
		DialogResult = DialogResult.OK;
		Close();
	}

	private void AllowRetry()
	{
		if (_automation != null)
		{
			FailAutomation("token-invalid");
			return;
		}
		_running = false;
		_handlingToken = false;
		SetInputsEnabled(enabled: true);
		_startButton.Text = "重新打开网页登录";
	}

	private static bool IsOfficialUri(string? url)
	{
		return BattleNetLoginCallback.IsOfficialUri(url);
	}

	private async Task AutomateAsync()
	{
		if (_automation == null || _completed || IsDisposed)
		{
			return;
		}
		if (_credentialRejectionConfirmed)
		{
			FailureDetail = "credentials-rejected:srp-password-proof";
			FailAutomation("credentials-rejected");
			return;
		}
		if (DateTime.UtcNow >= _automationDeadline)
		{
			BattleNetAccountLoginForm battleNetAccountLoginForm = this;
			string text = _proxyTunnel?.LastFailureCode;
			BattleNetAccountLoginForm battleNetAccountLoginForm2 = battleNetAccountLoginForm;
			string code;
			if (text != null && text.Length > 0)
			{
				code = text;
			}
			else
			{
				code = ((AutomationPhase == "waiting-verification-service") ? "verification-unavailable" : "timeout");
			}
			battleNetAccountLoginForm2.FailAutomation(code);
		}
		else
		{
			if (_automationStepBusy || _webView.CoreWebView2 == null || !IsOfficialUri(_webView.Source?.ToString()))
			{
				return;
			}
			_automationStepBusy = true;
			try
			{
				string json = await _webView.CoreWebView2.ExecuteScriptAsync(EmailLoginAutomation.Step(_automation, _manualVerification));
				if (_completed || IsDisposed)
				{
					return;
				}
				string text2 = JsonSerializer.Deserialize<string>(json);
				if (text2?.StartsWith("verification-required:", StringComparison.Ordinal) ?? false)
				{
					FailureDetail = text2;
					text2 = "verification-required";
				}
				if (_manualVerification)
				{
					AutomationPhase = text2 ?? "waiting";
					string detail;
					switch (text2)
					{
					case "verification-required":
						detail = "请手动完成页面验证；验证结束后会继续识别邮箱页和密码页。";
						break;
					case "email-filled":
					case "email-manual":
						detail = "邮箱已填写，请手动点击继续。";
						break;
					case "password-filled":
					case "password-manual":
						detail = "密码已填写，请手动点击登录；成功后自动保存 Token。";
						break;
					case "credentials-rejected":
						detail = "页面提示账号或密码错误，请检查填写内容。";
						break;
					case "login-rejected":
						detail = "页面提示登录未完成，请按官方页面提示处理。";
						break;
					default:
						detail = "正在识别页面并自动填写邮箱或密码，请手动点击继续、登录并完成验证。";
						break;
					}
					SetStatus("手动验证登录 · 直连（不使用代理）", detail);
					return;
				}
				if (text2 == "email-submitted")
				{
					_emailSubmittedAtUtc = DateTime.UtcNow;
					AutomationPhase = "waiting-password";
				}
				if (text2 != null && text2.StartsWith("password", StringComparison.Ordinal))
				{
					_passwordVisible = true;
					AutomationPhase = ((text2 == "password-submitted") ? "waiting-token" : "password");
				}
				if (text2 == "email-filled")
				{
					AutomationPhase = "email";
				}
				if (text2 == "waiting-verification-service")
				{
					AutomationPhase = text2;
				}
				bool flag;
				switch (text2)
				{
				case "verification-required":
					FailAutomation(text2);
					return;
				case "credentials-rejected":
				case "login-rejected":
					flag = true;
					break;
				default:
					flag = false;
					break;
				}
				if (flag && (_passwordVisible || _emailSubmittedAtUtc != default(DateTime)) && DateTime.UtcNow - _emailSubmittedAtUtc > TimeSpan.FromSeconds(8.0))
				{
					FailAutomation(text2);
					return;
				}
				SetStatus("邮箱密码自动登录", AutomationPhase switch
				{
					"waiting-password" => "邮箱已提交，正在等待密码页面加载；页面跳转期间请稍候。", 
					"waiting-verification-service" => "正在等待战网验证服务就绪，尚未显示人工验证码；请稍候。", 
					"password" => "正在逐字填写密码，并等待登录按钮稳定可用。", 
					"waiting-token" => "已提交登录，正在等待并捕获 Token。", 
					_ => "正在加载登录页、填写邮箱并等待继续按钮可用。", 
				});
			}
			catch
			{
			}
			finally
			{
				_automationStepBusy = false;
			}
		}
	}

	private void FailAutomation(string code)
	{
		if (!_completed && !IsDisposed)
		{
			FailureCode = code;
			_completed = true;
			_scanTimer.Stop();
			_automationTimer.Stop();
			DialogResult = DialogResult.Abort;
			Close();
		}
	}

	private LoginRegionOption GetSelectedRegion()
	{
		return (_regionComboBox.SelectedItem as LoginRegionOption) ?? LoginRegionOption.All[0];
	}

	private void SetInputsEnabled(bool enabled)
	{
		_accountTextBox.Enabled = enabled;
		_regionComboBox.Enabled = enabled;
		_startButton.Enabled = enabled;
		_neteaseButton.Enabled = enabled && GetSelectedRegion().Code == "CN";
	}

	private async Task OpenNeteaseProviderAsync()
	{
		if (!_neteaseShortcutPending || _completed || GetSelectedRegion().Code != "CN")
		{
			return;
		}
		CoreWebView2 coreWebView = _webView.CoreWebView2;
		if (coreWebView != null && Uri.TryCreate(coreWebView.Source, UriKind.Absolute, out Uri result) && !(result.Scheme != "https") && !(result.Host != "account.battlenet.com.cn"))
		{
			_neteaseShortcutPending = false;
			if (await coreWebView.ExecuteScriptAsync("(() => {\r\n    const button = document.getElementById('ntes');\r\n    const form = document.getElementById('ntesLogin');\r\n    if (!button || !form || button.form !== form || button.disabled) return false;\r\n    const action = new URL(form.action, location.href);\r\n    if (action.origin !== location.origin || action.pathname !== '/login/signin/ntes') return false;\r\n    button.click();\r\n    return true;\r\n})()") != "true")
			{
				SetStatus("网易登录入口暂不可用", "官方页面尚未提供网易登录入口，可在下方网页继续操作。");
			}
		}
	}

	private void ChangeBrowserZoom(double delta)
	{
		if (_webView.CoreWebView2 != null)
		{
			_fitPageButton.Checked = false;
			_webView.ZoomFactor = Math.Clamp(Math.Round(_webView.ZoomFactor + delta, 2), 0.5, 1.5);
		}
	}

	private void UpdateBrowserZoom()
	{
		if (!_webView.IsDisposed && _webView.CoreWebView2 != null && _fitPageButton.Checked)
		{
			double num = (double)DeviceDpi / 96.0;
			double value = Math.Min((double)_webView.ClientSize.Width / (780.0 * num), (double)_webView.ClientSize.Height / (720.0 * num));
			_webView.ZoomFactor = Math.Clamp(Math.Round(value, 2), 0.65, 1.0);
			_zoomLabel.Text = $"{_webView.ZoomFactor:P0}";
		}
	}

	private void SetStatus(string title, string detail, bool isError = false)
	{
		_statusLabel.Text = title;
		_statusLabel.ForeColor = (isError ? ErrorTextColor : TextColor);
		_detailLabel.Text = detail;
		_detailLabel.ForeColor = (isError ? ErrorTextColor : MutedTextColor);
	}

	private static bool ShouldInspectResponse(string? uri, CoreWebView2HttpResponseHeaders headers)
	{
		string text = uri?.ToLowerInvariant() ?? "";
		if (text.Contains("login", StringComparison.Ordinal) || text.Contains("oauth", StringComparison.Ordinal) || text.Contains("auth", StringComparison.Ordinal) || text.Contains("battlenet", StringComparison.Ordinal) || text.Contains("battle.net", StringComparison.Ordinal) || text.Contains("163.com", StringComparison.Ordinal) || text.Contains("mkey", StringComparison.Ordinal))
		{
			return true;
		}
		try
		{
			if (headers.Contains("Content-Type"))
			{
				string text2 = headers.GetHeader("Content-Type").ToLowerInvariant();
				return text2.Contains("json", StringComparison.Ordinal) || text2.Contains("text", StringComparison.Ordinal) || text2.Contains("javascript", StringComparison.Ordinal) || text2.Contains("html", StringComparison.Ordinal);
			}
		}
		catch
		{
			return false;
		}
		return false;
	}

	private static async Task<byte[]> ReadLimitedAsync(Stream stream, int limit)
	{
		using MemoryStream memory = new MemoryStream();
		byte[] buffer = new byte[8192];
		while (memory.Length < limit)
		{
			int length = Math.Min(buffer.Length, limit - (int)memory.Length);
			int num = await stream.ReadAsync(buffer.AsMemory(0, length));
			if (num <= 0)
			{
				break;
			}
			memory.Write(buffer, 0, num);
		}
		return memory.ToArray();
	}

	private static string BuildTokenError(TokenUpdateResult result)
	{
		return result switch
		{
			TokenUpdateResult.InvalidToken => "捕获到的内容不是可长期复用的 STS Token。", 
			TokenUpdateResult.AccountNotFound => "没有找到要保存的账号记录。", 
			TokenUpdateResult.TokenOwnerMismatch => "捕获到的 Token 与该账号原有身份不一致。", 
			TokenUpdateResult.TokenOwnerConflict => "捕获到的 Token 已属于另一个已保存账号。", 
			_ => "Token 保存失败。", 
		};
	}

	private void TryDeleteWebViewFolder()
	{
		try
		{
			if (Directory.Exists(_webViewUserDataFolder))
			{
				Directory.Delete(_webViewUserDataFolder, recursive: true);
			}
		}
		catch
		{
		}
	}

	private static Label CreateLabel(string text)
	{
		return new Label
		{
			Dock = DockStyle.Fill,
			ForeColor = TextColor,
			Text = text,
			TextAlign = ContentAlignment.MiddleLeft
		};
	}

	private static void ConfigureInput(TextBox textBox)
	{
		textBox.Dock = DockStyle.Fill;
		textBox.BorderStyle = BorderStyle.FixedSingle;
		textBox.BackColor = InputColor;
		textBox.ForeColor = TextColor;
		textBox.Margin = new Padding(0, 4, 10, 4);
	}

	private static Button CreateButton(string text, Color color)
	{
		Button button = new Button();
		ConfigureButton(button, text, color);
		return button;
	}

	private static void ConfigureButton(Button button, string text, Color color)
	{
		button.Dock = DockStyle.None;
		button.FlatStyle = FlatStyle.Flat;
		button.FlatAppearance.BorderSize = 0;
		button.BackColor = color;
		button.ForeColor = ((color.ToArgb() == AccentColor.ToArgb()) ? AppVisuals.PrimaryButtonTextColor : Color.White);
		button.Text = text;
		button.Cursor = Cursors.Hand;
	}
}
