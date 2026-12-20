using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows.Forms;
using HsAuto.App.Bai;
using HsAuto.App.Local;
using HsAuto.App.Remote;
using HsAuto.Core.Automation;
using HsAuto.Core.Bot;
using HsAuto.Core.Configuration;
using HsAuto.Core.Exporting;
using HsAuto.Core.Hearthstone;
using HsAuto.Core.Maintenance;
using HsAuto.Core.Models;
using HsAuto.Core.Monitoring;
using HsAuto.Core.Statistics;
using HsAuto.Core.Strategy;
using HsAuto.Core.Updating;
using HsAuto.Decks;
using HsAuto.Login;
using HsAuto.Remote;
using HsAuto.Runtime;
using HsAuto.Updating;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace HsAuto.App;

public class Form1 : Form
{
	private sealed class AccountDetailRefreshState
	{
		public int ProcessId { get; set; }

		public DateTimeOffset LastSuccessAt { get; set; } = DateTimeOffset.MinValue;

		public DateTimeOffset NextAttemptAt { get; set; } = DateTimeOffset.MinValue;

		public int ConsecutiveFailures { get; set; }
	}

	private sealed record AccountDetailsAccountItem(string AccountId, string DisplayName)
	{
		public override string ToString()
		{
			return DisplayName;
		}
	}

	private sealed record BaiSetting(string Key, string Group, string Label, Control Control);

	private sealed record BaiAccountChoice(string id, string name, string nickname, string region, string status, string note, bool restricted, bool connected);

	private sealed record BaiWindowPlacement(int Width96, int Height96, bool Maximized);

	private sealed record CollectionView(bool enabled, bool refreshing, bool opening, bool cancelling, string title, string[] labels, string hint, string packs);

	private sealed record QueuedClientStart(long Order, bool StartBot, string Source, bool IgnoreSchedule, bool RequiresAutoRun, long Revision);

	private enum AccountRowMove
	{
		Top,
		Up,
		Down
	}

	private sealed record RuntimeSettingsAccountChoice(string? AccountId, string DisplayName)
	{
		public override string ToString()
		{
			return DisplayName;
		}
	}

	private sealed record LoggingModeRestartTarget(string AccountId, bool RestartBot);

	private sealed class ConstructedRankControlRuntimeState
	{
		private int _shouldConcedeNextMatch;

		private int _drainingToZero;

		public bool ShouldConcedeNextMatch => Volatile.Read(in _shouldConcedeNextMatch) != 0;

		public bool DrainingToZero => Volatile.Read(in _drainingToZero) != 0;

		public void SetShouldConcedeNextMatch(bool value)
		{
			Volatile.Write(ref _shouldConcedeNextMatch, value ? 1 : 0);
		}

		public void SetDrainingToZero(bool value)
		{
			Volatile.Write(ref _drainingToZero, value ? 1 : 0);
		}
	}

	private sealed record NewcomerEligibilityProbeResult(LoginCredential Account, bool Ready);

	private enum ScheduledMatchmakingCancellationState
	{
		NotMatching,
		Cancelled,
		TransitioningToGame,
		Unknown
	}

	private sealed class BotAccountSession
	{
		public volatile bool DuplicateLoginDetected;

		public int HeartbeatWriteGeneration;

		private int _scheduleStopRequested;

		private int _scheduleStopCompletionStarted;

		private int _clientDisconnectAutoRecoveryEnabled;

		private int _clientDisconnectRecoveryDelaySeconds;

		public string AccountId { get; }

		public string AccountName { get; }

		public string SessionId { get; }

		public ManagedClientIdentity Client { get; init; } = new ManagedClientIdentity(0, 0L);

		public bool ClientExited { get; set; }

		public object Runner { get; }

		public INeteaseSharedAuthenticationPreparation? SharedAuthentication { get; init; }

		public NeteaseBoxConstructedStrategy? BoxConstructedStrategy { get; init; }

		public NeteaseBoxLegendPatchPreparation LegendPatchPreparation { get; } = new NeteaseBoxLegendPatchPreparation();

		public QuestAutomationCoordinator QuestCoordinator { get; }

		public string ScheduleProfileKey { get; set; }

		public string RuntimeProfileKey { get; set; } = "";

		public bool ConfigurationChangePending { get; set; }

		public bool AwaitingSettlement { get; set; }

		public ConstructedSettings? RunningConstructedProfile { get; set; }

		public bool UsesNeteaseBoxStrategy { get; }

		public CancellationTokenSource Cancellation { get; } = new CancellationTokenSource();

		public DateTimeOffset StartedAt { get; } = DateTimeOffset.Now;

		public Task? Task { get; set; }

		public BotRunSnapshot Snapshot { get; set; } = BotRunSnapshot.Empty;

		public Process? WatchdogProcess { get; set; }

		public bool WatchdogRestartPending { get; set; }

		public object HeartbeatLock { get; } = new object();

		public object HeartbeatWriteLock { get; } = new object();

		public string LastProgressKey { get; set; } = "";

		public int RepeatedProgressCount { get; set; }

		public bool IsScheduleStopRequested => Volatile.Read(in _scheduleStopRequested) != 0;

		public bool IsScheduleStopCompletionStarted => Volatile.Read(in _scheduleStopCompletionStarted) != 0;

		public string LastHeartbeatProgressKey { get; set; } = "";

		public bool LastHeartbeatMonitorRepeatedProgress { get; set; }

		public int LastHeartbeatRepeatedProgressCount { get; set; }

		public DateTime LastHeartbeatWriteUtc { get; set; } = DateTime.MinValue;

		public ImmediateRecoveryRequestGate ImmediateRecovery { get; } = new ImmediateRecoveryRequestGate();

		public MatchStartPreflightWaitTracker MatchStartWait { get; } = new MatchStartPreflightWaitTracker();

		public DelayedRecoveryRequestGate DelayedRecovery { get; } = new DelayedRecoveryRequestGate();

		public bool ClientDisconnectAutoRecoveryEnabled => Volatile.Read(in _clientDisconnectAutoRecoveryEnabled) != 0;

		public int ClientDisconnectRecoveryDelaySeconds => Volatile.Read(in _clientDisconnectRecoveryDelaySeconds);

		public BotAccountSession(string accountId, string accountName, object runner, QuestAutomationCoordinator questCoordinator, string scheduleProfileKey, bool usesNeteaseBoxStrategy, bool enableClientDisconnectAutoRecovery, int clientDisconnectRecoveryDelaySeconds, string sessionId)
		{
			AccountId = accountId;
			AccountName = accountName;
			Runner = runner;
			QuestCoordinator = questCoordinator;
			ScheduleProfileKey = scheduleProfileKey;
			UsesNeteaseBoxStrategy = usesNeteaseBoxStrategy;
			SessionId = (string.IsNullOrWhiteSpace(sessionId) ? Guid.NewGuid().ToString("N") : sessionId.Trim());
			ConfigureClientDisconnectRecovery(enableClientDisconnectAutoRecovery, clientDisconnectRecoveryDelaySeconds);
		}

		public void ResetScheduleStopCompletion()
		{
			Interlocked.Exchange(ref _scheduleStopCompletionStarted, 0);
		}

		public bool RequestScheduleStop()
		{
			return Interlocked.CompareExchange(ref _scheduleStopRequested, 1, 0) == 0;
		}

		public bool ClearScheduleStopRequest()
		{
			return Interlocked.Exchange(ref _scheduleStopRequested, 0) != 0;
		}

		public bool TryBeginScheduleStopCompletion()
		{
			if (IsScheduleStopRequested)
			{
				return Interlocked.CompareExchange(ref _scheduleStopCompletionStarted, 1, 0) == 0;
			}
			return false;
		}

		public void ConfigureClientDisconnectRecovery(bool enabled, int delaySeconds)
		{
			Interlocked.Exchange(ref _clientDisconnectRecoveryDelaySeconds, BotSettingsPolicy.NormalizeClientDisconnectRecoveryDelaySeconds(delaySeconds));
			Interlocked.Exchange(ref _clientDisconnectAutoRecoveryEnabled, enabled ? 1 : 0);
			DelayedRecovery.Cancel();
		}
	}

	private sealed record ConcurrencyEstimate(int Recommended, int TryLimit, int RunningClientCount);

	private struct MemoryStatusEx
	{
		public uint Length;

		public uint MemoryLoad;

		public ulong TotalPhysical;

		public ulong AvailablePhysical;

		public ulong TotalPageFile;

		public ulong AvailablePageFile;

		public ulong TotalVirtual;

		public ulong AvailableVirtual;

		public ulong AvailableExtendedVirtual;
	}

	private struct WindowRect
	{
		public int Left;

		public int Top;

		public int Right;

		public int Bottom;
	}

	private sealed record BridgeInstanceInfo(int ProcessId, string AccountId, string TokenCaptureState, int GameAccountRestrictionErrorCode, string GameAccountRestrictionErrorName, int GameAccountRestrictionContext, bool MinimumWindowEnabled, bool MinimumWindowPatched, string MinimumWindowError, bool GameUpdateRequired, int LoginLegalPopupId, bool DuplicateLoginDetected = false, string NativeLoginState = "");

	private sealed record DeckImportStatus(string RequestId, string State, string Message, string? DeckName = null, long? DeckId = null);

	private sealed class DeckImportJob(string id, DeckImportInput input, bool wasRunning, CancellationToken token)
	{
		public int Executing;

		public string Id { get; } = id;

		public DeckImportInput Input { get; } = input;

		public bool WasRunning { get; } = wasRunning;

		public CancellationTokenSource Cancellation { get; } = CancellationTokenSource.CreateLinkedTokenSource(token);
	}

	private sealed class GoldStudioPreparationPausedException(GoldStudioRunState state) : InvalidOperationException(GoldStudioRunPolicy.Describe(state))
	{
		public GoldStudioRunState State { get; } = state;
	}

	private sealed record GameUpdateTarget(string AccountId, bool StartBot);

	private sealed record GameUpdateJournal(string Root, string Region, List<GameUpdateTarget> Targets)
	{
		public bool PatchVerified { get; set; }
	}

	private sealed record LogAccountChoice(string Id, string Label)
	{
		public override string ToString()
		{
			return Label;
		}
	}

	private sealed record MatchHistoryAccountItem(string AccountId, string DisplayName)
	{
		public override string ToString()
		{
			return DisplayName;
		}
	}

	private enum MatchHistorySection
	{
		Constructed,
		Battlegrounds,
		Arena
	}

	private readonly record struct MatchHistoryModePalette(Color Background, Color Foreground, Color Border, Color SelectedBackground, Color FooterBackground, Color SummaryBackground);

	private sealed class StartupClientRecoveryException(ManagedClientIdentity client, string reason = "启动检查确认客户端离线") : InvalidOperationException(reason)
	{
		public ManagedClientIdentity Client { get; } = client;
	}

	private sealed record UpdateState
	{
		public string IgnoredVersion { get; init; } = "";

		public DateTimeOffset IgnoredAtUtc { get; init; }
	}

	private sealed class AccountRecoveryJob(AccountRecoveryRequest request, CancellationToken shutdown)
	{
		public AccountRecoveryRequest Request { get; } = request;

		public CancellationTokenSource Cancellation { get; } = CancellationTokenSource.CreateLinkedTokenSource(shutdown);

		public TaskCompletionSource<bool> Completion { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

		public bool RetiredOriginalSession { get; set; }

		public bool WaitingForStudioSync { get; set; }

		public ManagedClientIdentity Client { get; set; } = new ManagedClientIdentity(request.Target.HearthstoneProcessId, request.Target.ProcessStartedAtUtcTicks);

		public string Status { get; set; } = "等待自动恢复";

		public string AccountName { get; set; } = request.Target.AccountId;
	}

	private readonly record struct LayoutWindow(int ProcessId, long StartedAt, nint Handle);

	private System.Windows.Forms.Timer? _accountBackupTimer;

	private DateOnly _nextAccountBackupDate = DateOnly.FromDateTime(DateTime.Now).AddDays(1);

	private DateTime _accountBackupRetryAfter;

	private bool _accountBackupRunning;

	private static readonly TimeSpan AccountDetailsAutomaticRefreshInterval = TimeSpan.FromHours(1.0);

	private static readonly TimeSpan AccountDetailsNotReadyRetryInterval = TimeSpan.FromSeconds(5.0);

	private static readonly TimeSpan AccountDetailsInGameRetryInterval = TimeSpan.FromSeconds(30.0);

	private static readonly TimeSpan AccountDetailsMaximumFailureRetryInterval = TimeSpan.FromSeconds(30.0);

	private readonly AccountProgressCacheStore _accountProgressCacheStore = new AccountProgressCacheStore();

	private readonly ConcurrentDictionary<string, byte> _accountDetailRefreshesInFlight = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

	private readonly ConcurrentDictionary<string, SemaphoreSlim> _accountDetailReadGates = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.Ordinal);

	private readonly ConcurrentDictionary<string, AccountDetailRefreshState> _accountDetailRefreshStates = new ConcurrentDictionary<string, AccountDetailRefreshState>(StringComparer.Ordinal);

	private readonly CancellationTokenSource _accountDetailsCancellation = new CancellationTokenSource();

	private readonly System.Windows.Forms.Timer _accountDetailsTimer = new System.Windows.Forms.Timer
	{
		Interval = 5000
	};

	private TabPage accountDetailsTab;

	private ComboBox accountDetailsAccountComboBox;

	private Label accountDetailsStatusLabel;

	private Label accountDetailsUpdatedAtLabel;

	private Button accountDetailsRefreshButton;

	private Label accountDetailsLevelValueLabel;

	private Label _trackEndLabel;

	private Label accountDetailsLevelHintLabel;

	private Label accountDetailsBattleTagLabel;

	private readonly System.Windows.Forms.Timer _battleTagPulseTimer = new System.Windows.Forms.Timer
	{
		Interval = 900
	};

	private bool _battleTagPulse;

	private Label accountDetailsEarnedExperienceValueLabel;

	private Label accountDetailsMaximumExperienceValueLabel;

	private Label accountDetailsRemainingExperienceLabel;

	private Label accountDetailsProgressTextLabel;

	private Panel accountDetailsProgressTrackPanel;

	private Panel accountDetailsProgressFillPanel;

	private Label accountDetailsTodayExperienceValueLabel;

	private Label accountDetailsTodayGoldValueLabel;

	private Label accountDetailsTodayHintLabel;

	private Label accountDetailsGoldValueLabel;

	private Label accountDetailsGoldHintLabel;

	private Label accountDetailsCurrentRuntimeValueLabel;

	private Label accountDetailsCurrentRuntimeHintLabel;

	private Label accountDetailsAverageRuntimeValueLabel;

	private Label accountDetailsAverageRuntimeHintLabel;

	private Label accountDetailsAverageExperienceValueLabel;

	private Label accountDetailsAverageExperienceHintLabel;

	private Label accountDetailsEstimateValueLabel;

	private Label accountDetailsEstimateHintLabel;

	private Label accountDetailsStandardRankValueLabel;

	private Label accountDetailsStandardRankHintLabel;

	private Label accountDetailsWildRankValueLabel;

	private Label accountDetailsWildRankHintLabel;

	private Label accountDetailsBattlegroundsRatingValueLabel;

	private Label accountDetailsBattlegroundsRatingHintLabel;

	private Label accountDetailsQuestTitleLabel;

	private Label accountDetailsQuestUpdatedAtLabel;

	private FlowLayoutPanel accountDetailsQuestListPanel;

	private bool _accountDetailsRuntimeEnabled;

	private bool _accountDetailsTimerBusy;

	private bool _suppressAccountDetailsSelection;

	private double _accountDetailsProgressRatio;

	private string _accountDetailsQuestSignature = "";

	private Label? _accountCountLabel;

	private bool _updatingAccountSequence;

	private WebView2? _baiView;

	private TaskCompletionSource? _baiStartupReady;

	private bool _useBaiUi = !ClientUiPreference.UseLegacyUi;

	private readonly System.Windows.Forms.Timer _baiUiTimer = new System.Windows.Forms.Timer
	{
		Interval = 1000
	};

	private bool _baiReady;

	private bool? _baiPremiumIcon;

	private string _baiPage = "console";

	private string? _baiDetailAccountId;

	private string _baiLastState = "";

	private readonly Queue<string> _baiLogBuffer = new Queue<string>(500);

	private string[] _baiLogLines = Array.Empty<string>();

	private bool _baiLogDirty = true;

	private bool _baiLogOpen;

	private bool _baiInteractiveMove;

	private bool _baiCustomColumns;

	private Rectangle? _baiBoundsBeforeLog;

	private readonly Dictionary<string, BaiSetting> _baiSettings = new Dictionary<string, BaiSetting>(StringComparer.Ordinal);

	private readonly Dictionary<string, Control> _baiActions = new Dictionary<string, Control>(StringComparer.Ordinal);

	private readonly Dictionary<(string Account, string Column), string> _baiAccountButtonText = new Dictionary<(string, string), string>();

	private static readonly MethodInfo BaiClickMethod = typeof(Control).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic);

	private readonly string _baiWindowPlacementPath = ApplicationStoragePaths.GetPackageDataPath("hskeeper-window.json");

	private readonly object _baiWindowPlacementGate = new object();

	private long _baiWindowPlacementVersion;

	private bool _baiWindowPlacementReady;

	private bool _baiRestoringWindowPlacement;

	private FormWindowState _baiLastWindowState;

	private int _baiLogExpansionHeight;

	private const string PackSource = "一键开启所有卡包";

	private readonly Dictionary<string, CancellationTokenSource> _packJobs = new Dictionary<string, CancellationTokenSource>(StringComparer.Ordinal);

	private readonly Dictionary<string, string> _packMessages = new Dictionary<string, string>(StringComparer.Ordinal);

	private readonly Dictionary<string, ManagedClientIdentity> _collectionAttempts = new Dictionary<string, ManagedClientIdentity>(StringComparer.Ordinal);

	private readonly Dictionary<string, ManagedClientIdentity> _collectionSuccess = new Dictionary<string, ManagedClientIdentity>(StringComparer.Ordinal);

	private readonly Dictionary<string, ManagedClientIdentity> _collectionObservers = new Dictionary<string, ManagedClientIdentity>(StringComparer.Ordinal);

	private readonly HashSet<string> _collectionReads = new HashSet<string>(StringComparer.Ordinal);

	private readonly Dictionary<string, string> _collectionMessages = new Dictionary<string, string>(StringComparer.Ordinal);

	private BotSettings _collectionSettings = new BotSettings();

	private Button? _openPacksButton;

	private Button? _refreshCollectionButton;

	private Label? _collectionTitle;

	private Label? _packStatusLabel;

	private Label? _collectionHint;

	private readonly List<Label> _rarityLabels = new List<Label>();

	private CheckBox maxConcurrentClientsCheckBox;

	private NumericUpDown maxConcurrentClientsNumeric;

	private Label concurrencyStatusLabel;

	private bool _loadingConcurrency;

	private bool _concurrencyQueueBusy;

	private long _concurrencySequence;

	private string? _concurrencyDequeuingAccount;

	private long _concurrencyDequeuingRevision;

	private DateTime _nextConcurrencyPolicyAttemptUtc;

	private readonly string _concurrencyOwner = Guid.NewGuid().ToString("N");

	private readonly long _controllerStarted = GetControllerStartTime();

	private readonly Dictionary<string, QueuedClientStart> _concurrencyQueue = new Dictionary<string, QueuedClientStart>(StringComparer.Ordinal);

	private readonly Dictionary<string, string> _clientAdmissionWaitReasons = new Dictionary<string, string>(StringComparer.Ordinal);

	private readonly Dictionary<string, DeviceClientConcurrency> _concurrencyStores = new Dictionary<string, DeviceClientConcurrency>(StringComparer.Ordinal);

	private readonly Dictionary<string, long> _concurrencyCancellationRevisions = new Dictionary<string, long>(StringComparer.Ordinal);

	private const string UnityBridgePluginFileName = "overlay_bridge.dll";

	private const string LegacyUnityBridgePluginFileStem = "HsAuto.UnityBridge";

	private const int ClientBridgeWaitSeconds = 150;

	private static readonly TimeSpan RuntimePolicyRefreshInterval = TimeSpan.FromMinutes(2.0);

	private const string BuiltInBattlegroundsStrategyName = "BuiltInHeuristic";

	private const string NeteaseBoxBattlegroundsStrategyName = "NeteaseBoxBattlegroundsMax10";

	private const string NeteaseDirectBattlegroundsStrategyName = "NeteaseDirectBattlegrounds";

	private const string NeteaseNativeBattlegroundsStrategyName = "NeteaseNativeBattlegrounds";

	private const string BuiltInConstructedStrategyName = "BuiltInConstructedBasic";

	private const string NeteaseBoxConstructedStrategyName = "NeteaseBoxConstructed";

	private const string NeteaseDirectConstructedStrategyName = "NeteaseDirectConstructed";

	private const string FileConstructedStrategyName = "NeteaseFileConstructed";

	private const string FileConstructedStrategyLabel = "最强AI2.1";

	private const string NeteaseNativeConstructedStrategyName = "NeteaseNativeConstructed";

	private const string NeteaseBoxArenaStrategyName = "NeteaseBoxArena";

	private const string BuiltInBattlegroundsStrategyLabel = "内置酒馆";

	private const string NeteaseBoxBattlegroundsStrategyLabel = "超强AI";

	private const string NeteaseDirectBattlegroundsStrategyLabel = "超强AI2.0";

	private const string NeteaseNativeBattlegroundsStrategyLabel = "超强AI3.0";

	private const string BuiltInConstructedStrategyLabel = "传统基础";

	private const string NeteaseBoxConstructedStrategyLabel = "最强AI";

	private const string NeteaseDirectConstructedStrategyLabel = "最强AI2.0";

	private const string NeteaseNativeConstructedStrategyLabel = "最强AI3.0";

	private const string LegacyNeteaseBoxConstructedStrategyLabel = "网易盒子";

	private const string NeteaseBoxArenaStrategyLabel = "更强AI";

	private const string LegacyBuiltInConstructedStrategyLabel = "内置传统基础策略";

	private const string MinimumHearthstoneWindowEnvironmentVariable = "HSAUTO_MINIMUM_HEARTHSTONE_WINDOW";

	private const string TrafficCaptureEnabledEnvironmentVariable = "HSAUTO_TRAFFIC_CAPTURE_ENABLED";

	private const string TrafficCapturePipeEnvironmentVariable = "HSAUTO_TRAFFIC_CAPTURE_PIPE";

	private const string TrafficCaptureAutomationActiveEnvironmentVariable = "HSAUTO_TRAFFIC_CAPTURE_AUTOMATION_ACTIVE";

	private const string TrafficCaptureAutomationSessionEnvironmentVariable = "HSAUTO_TRAFFIC_CAPTURE_AUTOMATION_SESSION";

	private const string ProcessUserUiExecutionEnvironmentVariable = "HSAUTO_PROCESS_USER_UI_EXECUTION_ENABLED";

	private const string AttackInputCorrectionAutomationEnvironmentVariable = "HSAUTO_ATTACK_INPUT_CORRECTION_AUTOMATION_ACTIVE";

	private const int MinimumHearthstoneClientWidth = 144;

	private const int MinimumHearthstoneClientHeight = 108;

	private const int LegacySmallHearthstoneWindowWidth = 400;

	private const int LegacySmallHearthstoneWindowHeight = 300;

	private const int SwRestore = 9;

	private const uint SwpNoMove = 2u;

	private const uint SwpNoZOrder = 4u;

	private const uint SwpNoActivate = 16u;

	private static readonly Font AccountStrategyAiFont = new Font("Microsoft YaHei UI", 8.75f, FontStyle.Bold);

	private static readonly JsonSerializerOptions SettingsJsonOptions = new JsonSerializerOptions
	{
		WriteIndented = true,
		PropertyNameCaseInsensitive = true
	};

	private readonly string _settingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HsAuto", "botsettings.json");

	private readonly string _appLogPath = ApplicationStoragePaths.GetPackageDataPath("logs", "controller.log");

	private const long AppLogMaxBytes = 10485760L;

	private const int AppLogArchiveCount = 4;

	private const int AutoStartRetryDelaySeconds = 30;

	private readonly Channel<string> _appLogChannel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
	{
		SingleReader = true,
		SingleWriter = false
	});

	private readonly ConcurrentQueue<string> _uiLogQueue = new ConcurrentQueue<string>();

	private readonly HttpClient _httpClient = new HttpClient();

	private readonly System.Windows.Forms.Timer _schedulerTimer = new System.Windows.Forms.Timer
	{
		Interval = 5000
	};

	private readonly System.Windows.Forms.Timer _runtimeSnapshotTimer = new System.Windows.Forms.Timer
	{
		Interval = 500
	};

	private readonly ConcurrentDictionary<string, int> _managedProcessIds = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);

	private readonly HashSet<string> _connectedClientAccountIds = new HashSet<string>(StringComparer.Ordinal);

	private readonly Dictionary<string, LoginCredential> _accountCache = new Dictionary<string, LoginCredential>(StringComparer.Ordinal);

	private readonly ConstructedDeckCacheStore _constructedDeckCacheStore = new ConstructedDeckCacheStore(ConstructedDeckCacheStore.DefaultPath);

	private readonly Dictionary<string, string[]> _constructedDeckOptionsByAccountId = new Dictionary<string, string[]>(StringComparer.Ordinal);

	private readonly Dictionary<string, ConstructedFormat> _constructedDeckOptionFormatsByAccountId = new Dictionary<string, ConstructedFormat>(StringComparer.Ordinal);

	private readonly ConcurrentDictionary<string, TaskCompletionSource> _constructedDeckRefreshesInFlight = new ConcurrentDictionary<string, TaskCompletionSource>(StringComparer.Ordinal);

	private readonly ConcurrentDictionary<string, int> _constructedRotationCompletedGames = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);

	private readonly HashSet<string> _constructedLobbyVisibleAccountIds = new HashSet<string>(StringComparer.Ordinal);

	private readonly Dictionary<string, string> _pendingConstructedDeckTextsByAccountId = new Dictionary<string, string>(StringComparer.Ordinal);

	private readonly Dictionary<string, BotAccountSession> _botSessions = new Dictionary<string, BotAccountSession>(StringComparer.Ordinal);

	private readonly ConcurrentDictionary<string, byte> _preMatchStopOperations = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

	private readonly ConcurrentDictionary<string, bool> _legendStateBeforeMatch = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);

	private readonly Dictionary<string, DateTime> _lastAutoStartAttempts = new Dictionary<string, DateTime>(StringComparer.Ordinal);

	private readonly HashSet<string> _scheduleArmedAccountIds = new HashSet<string>(StringComparer.Ordinal);

	private readonly Dictionary<string, DateTime> _manualScheduleResumeNotBeforeUtc = new Dictionary<string, DateTime>(StringComparer.Ordinal);

	private readonly SemaphoreSlim _clientLaunchGate = new SemaphoreSlim(1, 1);

	private readonly ConcurrentDictionary<string, byte> _tokenReloginWarnings = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

	private readonly ConcurrentDictionary<string, NeteaseBoxConstructedRecoveryState> _neteaseBoxConstructedRecoveryStates = new ConcurrentDictionary<string, NeteaseBoxConstructedRecoveryState>(StringComparer.Ordinal);

	private readonly ConcurrentDictionary<string, DateTimeOffset> _boxBindingRecoveryAttempts = new ConcurrentDictionary<string, DateTimeOffset>(StringComparer.Ordinal);

	private readonly ConcurrentDictionary<string, byte> _boxBindingRecoveriesInFlight = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

	private readonly AccountOperationCoordinator _accountOperations = new AccountOperationCoordinator();

	private readonly AccountRecoveryWorkflow _accountRecoveryWorkflow;

	private readonly object _botSessionsLock = new object();

	private readonly string? _startupAccountId;

	private readonly bool _updatePluginOnStartup;

	private readonly bool _startRuntimeServices;

	private readonly MatchHistoryStore _matchHistoryStore;

	private readonly Func<string, string>? _bridgePipeNameResolver;

	private readonly string _bridgePipeSessionId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

	private readonly HearthstoneTrafficCaptureStore? _trafficCaptureStore;

	private readonly StudioSyncClient _studioSyncClient;

	private LocalRuntimeSession? _localSession;

	private DateTime _nextRuntimePolicyRefreshUtc = DateTime.MinValue;

	private bool _suppressAccountGridSave;

	private string[] _accountGridColumnOrder = Array.Empty<string>();

	private bool _loadingSettingsIntoUi;

	private string? _runtimeSettingsEditingAccountId;

	private bool _neteaseBoxLegendRankPatchOperationRunning;

	private readonly SemaphoreSlim _neteaseBoxLegendRankPatchGate = new SemaphoreSlim(1, 1);

	private bool _shutdownCloseInProgress;

	private int _accelerationSettingsApplyVersion;

	private int _scoreControlSettingsApplyVersion;

	private SortOrder _scheduleSortOrder;

	private bool _schedulerBusy;

	private int _loggingModeSwitchInProgress;

	private string _hearthstoneRoot = "";

	private Task _appLogWriterTask = Task.CompletedTask;

	private int _runtimeDisplayDirty;

	private int _uiLogFlushScheduled;

	private int _applicationDataMaintenanceRunning;

	private int _strategyFailureDialogVisible;

	private DateTime _nextApplicationDataMaintenanceUtc = GetNextApplicationDataMaintenanceUtc(DateTime.Now);

	private readonly object _settingsWriteGate = new object();

	private long _settingsWriteVersion;

	private string? _pendingSettingsJson;

	private string? _lastSettingsJson;

	private static readonly string[] DefaultAccountGridColumnOrder = new string[23]
	{
		"Id", "Selected", "Sequence", "Account", "AutoRun", "ScheduleRange", "ScriptToggle", "ClientToggle", "RunMode", "AccountStrategy",
		"ConstructedDeck", "AccountResources", "AccountRanks", "RuntimeStatus", "Note", "AccountExpiry", "Token", "Region", "NewcomerTutorial", "RefreshToken",
		"HearthstonePath", "StartTime", "EndTime"
	};

	private static readonly string[] FixedAccountGridColumnOrder = new string[4] { "Id", "Selected", "Sequence", "Account" };

	private const string DeckImportSource = "静默导入卡组";

	private ToolStripMenuItem _importDeckMenuItem;

	private readonly ConcurrentDictionary<string, DeckImportJob> _deckImports = new ConcurrentDictionary<string, DeckImportJob>(StringComparer.Ordinal);

	private readonly ConcurrentDictionary<string, DeckImportStatus> _deckImportStatuses = new ConcurrentDictionary<string, DeckImportStatus>(StringComparer.Ordinal);

	private IContainer? components;

	private static readonly Color AppBackColor = Color.FromArgb(244, 246, 248);

	private static readonly Color PageBackColor = Color.FromArgb(247, 249, 252);

	private static readonly Color HeaderColor = Color.White;

	private static readonly Color CardColor = Color.White;

	private static readonly Color InputColor = Color.FromArgb(249, 250, 251);

	private static readonly Color BorderColor = Color.FromArgb(228, 231, 236);

	private static readonly Color RunModeSelectorBackColor = Color.FromArgb(234, 242, 255);

	private static readonly Color RunModeSelectorTextColor = Color.FromArgb(29, 78, 216);

	private static readonly Color RunModeSelectorSelectionColor = Color.FromArgb(210, 226, 255);

	private static readonly Color DeckSelectorBackColor = Color.FromArgb(255, 247, 224);

	private static readonly Color DeckSelectorTextColor = Color.FromArgb(146, 64, 14);

	private static readonly Color DeckSelectorSelectionColor = Color.FromArgb(255, 232, 178);

	private static readonly Color StrategySelectorBackColor = Color.FromArgb(247, 239, 255);

	private static readonly Color StrategySelectorTextColor = Color.FromArgb(107, 33, 168);

	private static readonly Color StrategySelectorSelectionColor = Color.FromArgb(233, 213, 255);

	private static readonly Color PrimaryTextColor = Color.FromArgb(23, 32, 51);

	private static readonly Color AccentColor = Color.FromArgb(37, 99, 235);

	private static readonly Color PrimaryButtonColor = AppVisuals.PrimaryButtonColor;

	private static readonly Color PrimaryButtonTextColor = AppVisuals.PrimaryButtonTextColor;

	private static readonly Color SecondaryButtonColor = Color.FromArgb(71, 85, 105);

	private static readonly Color SuccessButtonColor = Color.FromArgb(21, 128, 61);

	private static readonly Color TealButtonColor = Color.FromArgb(15, 118, 110);

	private static readonly Color DangerButtonColor = Color.FromArgb(220, 38, 38);

	private static readonly Color MutedTextColor = Color.FromArgb(102, 112, 133);

	private static readonly Color StatusReadyBackColor = Color.FromArgb(236, 253, 243);

	private static readonly Color StatusReadyTextColor = Color.FromArgb(2, 122, 72);

	private static readonly Color StatusWarningBackColor = Color.FromArgb(254, 243, 242);

	private static readonly Color StatusWarningTextColor = Color.FromArgb(180, 35, 24);

	private static readonly Color StatusClientTextColor = Color.FromArgb(29, 78, 216);

	private static readonly Color StatusBridgeTextColor = Color.FromArgb(13, 116, 144);

	private static readonly Color StatusPluginTextColor = Color.FromArgb(109, 40, 217);

	private Label titleLabel;

	private Label versionLabel;

	private Label clientStatusLabel;

	private Label bridgeStatusHeaderLabel;

	private Panel headerPanel;

	private TableLayoutPanel mainRootLayout;

	private TabControl tabControl;

	private TabPage homeTab;

	private TabPage accountsTab;

	private TabPage settingsTab;

	private TabPage versionTab;

	private Label clientHomeStatusLabel;

	private Label bridgeStatusLabel;

	private Label pluginStatusLabel;

	private Label scheduleHomeStatusLabel;

	private Label scheduleHomeDetailLabel;

	private Button installPluginButton;

	private Button refreshStatusButton;

	private DataGridView accountGridView;

	private ContextMenuStrip accountRowContextMenu;

	private ToolStripMenuItem accountFocusMenuItem;

	private ToolStripMenuItem accountStopAfterOneGameMenuItem;

	private ToolStripMenuItem accountMoveTopMenuItem;

	private ToolStripMenuItem accountRestrictedTopMenuItem;

	private ToolStripMenuItem accountRestrictedBottomMenuItem;

	private ToolStripMenuItem accountMoveUpMenuItem;

	private ToolStripMenuItem accountMoveDownMenuItem;

	private ToolStripMenuItem accountDeleteMenuItem;

	private Label accountConcurrencyTipLabel;

	private Button battleNetAddAccountButton;

	private Button deleteAccountButton;

	private Button refreshAccountsButton;

	private Button startAllAccountsButton;

	private Button importTokensButton;

	private Button viewTokensButton;

	private Button exportAccountsButton;

	private Button multiScheduleButton;

	private Button accountColumnOrderButton;

	private Button repairScriptButton;

	private CheckBox shrinkHearthstoneWindowCheckBox;

	private CheckBox autoClaimRewardTrackCheckBox;

	private CheckBox autoManageQuestsCheckBox;

	private CheckBox autoClaimAchievementsCheckBox;

	private CheckBox processUserUiExecutionCheckBox;

	private CheckBox humanizedVisualsCheckBox;

	private CheckBox startWithWindowsCheckBox;

	private CheckBox multiClientProcessLimitCheckBox;

	private CheckBox trafficCaptureCheckBox;

	private TextBox trafficCaptureDatabasePathTextBox;

	private Button trafficCaptureBrowseButton;

	private CheckBox constructedAutoConcedeCheckBox;

	private CheckBox constructedWinThenConcedeCheckBox;

	private NumericUpDown constructedWinsBeforeConcedeNumeric;

	private NumericUpDown constructedConcedesAfterWinsNumeric;

	private CheckBox enableConstructedRankControlCheckBox;

	private ComboBox constructedRankControlTargetComboBox;

	private CheckBox neteaseBoxLowWinRateAutoConcedeCheckBox;

	private CheckBox neteaseConstructedStallConcedeProtectionCheckBox;

	private NumericUpDown neteaseBoxLowWinRateThresholdNumeric;

	private CheckBox newcomerTutorialCheckBox;

	private Label versionCurrentLabel;

	private Label versionStatusLabel;

	private Button checkForUpdatesButton;

	private DateTimePicker startTimePicker;

	private DateTimePicker endTimePicker;

	private Label scheduleStatusLabel;

	private TextBox channelTextBox;

	private CheckBox writeActionsCheckBox;

	private CheckBox dryRunCheckBox;

	private CheckBox allowBuyCheckBox;

	private CheckBox allowSellCheckBox;

	private CheckBox allowSpellsCheckBox;

	private CheckBox allowUpgradeCheckBox;

	private CheckBox prioritizeUpgradeCheckBox;

	private CheckBox allowDiscoverCheckBox;

	private CheckBox autoEndTurnCheckBox;

	private CheckBox executeBridgeCheckBox;

	private CheckBox reconnectDiagnosticsCheckBox;

	private CheckBox strongAiDiagnosticsCheckBox;

	private CheckBox neteaseBoxLegendRankPatchCheckBox;

	private CheckBox battlegroundsQuickCombatCheckBox;

	private CheckBox battlegroundsTimeGearCheckBox;

	private CheckBox battlegroundsScoreControlCheckBox;

	private CheckBox battlegroundsTopFourConcedeCheckBox;

	private CheckBox includeStandardDecksInWildCheckBox;

	private bool _includeStandardDecksInWildDropdown;

	private CheckBox automaticUpdateInstallCheckBox;

	private CheckBox spendAllGoldCheckBox;

	private CheckBox autoNavigateCheckBox;

	private NumericUpDown battlegroundsMaxMatchMinutesNumeric;

	private NumericUpDown constructedMaxMatchMinutesNumeric;

	private CheckBox battlegroundsMatchTimeoutCheckBox;

	private CheckBox constructedMatchTimeoutCheckBox;

	private NumericUpDown matchmakingTimeoutMinutesNumeric;

	private CheckBox clientDisconnectAutoRecoveryCheckBox;

	private NumericUpDown clientDisconnectRecoveryDelaySecondsNumeric;

	private CheckBox stopAtConstructedRankCheckBox;

	private ComboBox stopAtConstructedRankComboBox;

	private CheckBox stopAtLegendRankCheckBox;

	private NumericUpDown stopAtLegendRankNumeric;

	private CheckBox stopAtGoldCheckBox;

	private NumericUpDown stopAtGoldNumeric;

	private CheckBox doNotPurchaseArenaTicketsWithGoldCheckBox;

	private CheckBox stopAfterUndergroundArenaUnlockedCheckBox;

	private CheckBox spendAllGoldOnArenaTicketsCheckBox;

	private TextBox _arenaTicketGoldBudget;

	private Button _resetArenaTicketBudget;

	private CheckBox arenaAi2LowWinRateCheckBox;

	private NumericUpDown arenaAi2LowWinRateThresholdNumeric;

	private CheckBox stopAfterArenaRoundsCheckBox;

	private NumericUpDown stopAfterArenaRoundsNumeric;

	private NumericUpDown neteaseBoxBattlegroundsRecoveryCooldownSecondsNumeric;

	private NumericUpDown neteaseBoxConstructedRecoveryCooldownSecondsNumeric;

	private NumericUpDown neteaseBoxBattlegroundsStallTimeoutSecondsNumeric;

	private NumericUpDown neteaseBoxConstructedStallTimeoutSecondsNumeric;

	private NumericUpDown neteaseBoxConstructedMaxRecoveryAttemptsNumeric;

	private CheckBox neteaseBoxBattlegroundsAutoRecoveryCheckBox;

	private CheckBox neteaseBoxConstructedAutoRecoveryCheckBox;

	private CheckBox strongAiHumanizedPacingCheckBox;

	private CheckBox ai3BoxSamplingWaitCheckBox;

	private NumericUpDown ai3BoxSamplingWaitSecondsNumeric;

	private NumericUpDown battlegroundsTimeGearNumeric;

	private NumericUpDown battlegroundsScoreTargetNumeric;

	private NumericUpDown minGoldUpgradeNumeric;

	private NumericUpDown minGoldBuyNumeric;

	private ComboBox runModeComboBox;

	private ComboBox strategyComboBox;

	private ComboBox constructedFormatComboBox;

	private ComboBox constructedStrategyComboBox;

	private CheckBox constructedDryRunCheckBox;

	private CheckBox constructedAutoQueueCheckBox;

	private Button saveButton;

	private CheckBox constructedDeckRotationCheckBox;

	private NumericUpDown constructedDeckRotationNumeric;

	private TextBox constructedDeckRotationNamesTextBox;

	private ComboBox runtimeSettingsAccountComboBox;

	private ToolTip uiToolTip;

	private TextBox logTextBox;

	private StatusStrip statusStrip;

	private ToolStripStatusLabel runtimeStatusLabel;

	private ToolStripStatusLabel sequenceStatusLabel;

	private ToolStripStatusLabel decisionStatusLabel;

	private readonly SemaphoreSlim _emailLoginGate = new SemaphoreSlim(1, 1);

	private BattleNetAccountLoginForm? _cloudEmailLoginDialog;

	private Button? _emailLoginButton;

	private CheckBox _opponentEmoteReplyCheckBox;

	private ComboBox _opponentEmoteReplyComboBox;

	private NumericUpDown _opponentEmoteMinimum;

	private NumericUpDown _opponentEmoteMaximum;

	private readonly SemaphoreSlim _emoteConfigurationGate = new SemaphoreSlim(1, 1);

	private static readonly (string Id, string Label)[] ReplyEmotes = new (string, string)[6]
	{
		("THANKS", "谢谢"),
		("GREETINGS", "你好"),
		("WELL_PLAYED", "打得不错"),
		("WOW", "哇哦"),
		("OOPS", "失误"),
		("THREATEN", "威胁")
	};

	private readonly ConcurrentDictionary<string, GoldStudioLocalItem> _goldStudioItems = new ConcurrentDictionary<string, GoldStudioLocalItem>(StringComparer.OrdinalIgnoreCase);

	private readonly ConcurrentDictionary<string, byte> _goldStudioDeckCompatibilityBlocks = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

	private volatile bool _goldStudioEnabled;

	private volatile bool _goldStudioRunningEnabled = true;

	private int _goldStudioCapacity;

	private readonly HashSet<string> _goldStudioStarting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

	private readonly HashSet<string> _goldStudioFinalizing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

	private DateTime _goldStudioLastSyncUtc = DateTime.MinValue;

	private volatile HashSet<string> _goldStudioConfirmedClaims = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

	private TimeSpan _goldStudioClockOffset;

	private bool _goldStudioJournalReady = true;

	private readonly SemaphoreSlim _hearthstoneUpdateGate = new SemaphoreSlim(1, 1);

	private readonly Dictionary<string, CancellationTokenSource> _accountStarts = new Dictionary<string, CancellationTokenSource>(StringComparer.Ordinal);

	private bool _hearthstoneUpdatePaused;

	private bool _hearthstoneUpdateJournalLoaded;

	private string? _hearthstoneRestoringAccountId;

	private string? _hearthstoneUpdateDetectedAccountId;

	private DateTime _nextHearthstoneUpdateCheckUtc;

	private GameUpdateJournal? _gameUpdateJournal;

	private readonly Dictionary<string, DateTime> _gameVersionCheckedAt = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

	private CheckBox preferredLoanerDeckCheckBox;

	private ComboBox preferredLoanerDeckComboBox;

	private ComboBox _logAccountFilter;

	private Button _exportLogButton;

	private string _logAccountId = "";

	private bool _refreshingLogAccounts;

	private int _battleNetLaunchRunning;

	private static readonly (string Key, string Label, string Glyph)[] HearthstoneClasses = new (string, string, string)[11]
	{
		("DEATHKNIGHT", "死亡骑士", "死"),
		("DEMONHUNTER", "恶魔猎手", "魔"),
		("DRUID", "德鲁伊", "德"),
		("HUNTER", "猎人", "猎"),
		("MAGE", "法师", "法"),
		("PALADIN", "圣骑士", "圣"),
		("PRIEST", "牧师", "牧"),
		("ROGUE", "潜行者", "潜"),
		("SHAMAN", "萨满祭司", "萨"),
		("WARLOCK", "术士", "术"),
		("WARRIOR", "战士", "战")
	};

	private static readonly IReadOnlyDictionary<string, string> HearthstoneClassHeroCardIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
	{
		["WARRIOR"] = "HERO_01",
		["SHAMAN"] = "HERO_02",
		["ROGUE"] = "HERO_03",
		["PALADIN"] = "HERO_04",
		["HUNTER"] = "HERO_05",
		["DRUID"] = "HERO_06",
		["WARLOCK"] = "HERO_07",
		["MAGE"] = "HERO_08",
		["PRIEST"] = "HERO_09",
		["DEMONHUNTER"] = "HERO_10",
		["DEATHKNIGHT"] = "HERO_11"
	};

	private static readonly IReadOnlyDictionary<string, string> HearthstoneClassHeroPortraitUrls = LoadHearthstoneClassHeroPortraitUrls();

	private readonly Dictionary<string, Image> _matchHistoryIconCache = new Dictionary<string, Image>(StringComparer.OrdinalIgnoreCase);

	private readonly HashSet<string> _matchHistoryIconLoadsInFlight = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

	private readonly object _matchHistoryIconLock = new object();

	private static readonly MatchHistoryMode[] ConstructedHistoryModes = new MatchHistoryMode[2]
	{
		MatchHistoryMode.Standard,
		MatchHistoryMode.Wild
	};

	private readonly Dictionary<MatchHistorySection, Button> _matchHistoryModeButtons = new Dictionary<MatchHistorySection, Button>();

	private readonly Dictionary<MatchHistorySection, Control> _matchHistoryModeFooters = new Dictionary<MatchHistorySection, Control>();

	private TabPage matchHistoryTab;

	private ComboBox matchHistoryAccountComboBox;

	private DateTimePicker matchHistoryFromPicker;

	private DateTimePicker matchHistoryToPicker;

	private Button matchHistoryClearButton;

	private Button matchHistoryClearAllButton;

	private Label matchHistoryRangeHintLabel;

	private ComboBox matchHistoryArenaVariantComboBox;

	private ComboBox matchHistoryBattlegroundsVariantComboBox;

	private TableLayoutPanel matchHistoryPageLayout;

	private TableLayoutPanel matchHistorySummaryLayout;

	private Control matchHistoryBreakdownCard;

	private DataGridView matchHistoryBreakdownGrid;

	private TabPage matchHistoryBreakdownTab;

	private TabControl matchHistoryBreakdownTabs;

	private DataGridView matchHistoryRecentGrid;

	private Label matchHistoryBreakdownTitle;

	private Label matchHistoryEmptyLabel;

	private MatchHistorySection _selectedMatchHistorySection;

	private int _matchHistorySummaryColumnCount = 4;

	private int _matchHistoryResponsiveBucket = -1;

	private bool _suppressMatchHistoryRefresh;

	private IReadOnlyList<MatchHistoryEntry>? _baiHistoryCache;

	private bool _baiHistoryLoadRunning;

	private int _baiHistoryRevision;

	private IReadOnlyDictionary<string, RemoteMatchStatistics.Snapshot>? _remoteMatchStatistics;

	private Font? _matchHistoryEmphasisFont;

	private Form? _neteaseAuthenticationNotice;

	private readonly SemaphoreSlim _neteasePreflightGate = new SemaphoreSlim(1, 1);

	private DateTimeOffset _neteaseCaptureProbeAfter;

	private bool _neteaseBoxRunning;

	private bool _neteaseProfileAvailable;

	private readonly ConcurrentDictionary<string, OneGameStopRequest> _oneGameStops = new ConcurrentDictionary<string, OneGameStopRequest>(StringComparer.Ordinal);

	private readonly HashSet<string> _oneGameStopStarting = new HashSet<string>(StringComparer.Ordinal);

	private System.Windows.Forms.Timer? _oneGameStopPulseTimer;

	private bool _oneGameStopPulse;

	private CheckBox _closeToTrayCheckBox;

	private CheckBox _dailyRestartCheckBox;

	private CheckBox _dailyShutdownCheckBox;

	private TextBox _dailyRestartTime;

	private TextBox _dailyShutdownTime;

	private CheckBox _weeklyRestartCheckBox;

	private ComboBox _weeklyRestartDay;

	private readonly DailyPowerSchedule _dailyPowerSchedule = new DailyPowerSchedule();

	private readonly ConcurrentDictionary<string, byte> _stopAfterCurrentGames = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

	private readonly ConcurrentDictionary<string, byte> _deferredStopsCompleting = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

	private volatile string? _pendingPowerAction;

	private bool _powerTickBusy;

	private bool _closeToTray;

	private NotifyIcon? _trayIcon;

	private FormWindowState _trayRestoreState;

	private long _remoteStateSequence;

	private readonly Dictionary<string, AccountProgressSummary?> _remoteProgressByAccountId = new Dictionary<string, AccountProgressSummary>(StringComparer.Ordinal);

	private CheckBox runtimeRewardTrackCheckBox;

	private CheckBox runtimeAchievementsCheckBox;
	private CheckBox runtimeJourneyCheckBox;
	private CheckBox runtimeKeepFriendlyCheckBox;
	private CheckBox runtimeCollectionCheckBox;
	private CheckBox _globalHearthstonePathEnabled;
	private TextBox _globalHearthstonePath;
	private Button _browseGlobalHearthstonePath;

	private CheckBox studioWindowLayoutCheckBox;

	private CheckBox autoRunOnManualScriptStartCheckBox;

	private bool _loadingStudioSettings;

	private bool _manualUpdateCheckInProgress;

	private bool _updateRestartRequested;

	private int _remoteUpdateScheduled;

	private int _runtimePolicyRefreshRunning;

	private string? _requiredUpdateVersion;

	private bool _startupUpdateCheckComplete;

	private System.Windows.Forms.Timer? _requiredUpdateRetryTimer;

	private int _requiredUpdateCheckFailures;

	private bool _requiredUpdatePrepared;

	private bool _forceAllUpdate;

	private int _automaticUpdateCheckRunning;

	private int _automaticUpdateFailures;

	private DateTime _nextAutomaticUpdateCheckUtc;

	private readonly CancellationTokenSource _recoveryCancellation = new CancellationTokenSource();

	private readonly AccountRecoveryRequestCoordinator _recoveryRequests = new AccountRecoveryRequestCoordinator();

	private readonly Dictionary<string, AccountRecoveryJob> _recoveryJobs = new Dictionary<string, AccountRecoveryJob>(StringComparer.Ordinal);

	private DateTime _nextClientHealthCheckUtc;

	private Task? _recoveryServerTask;

	private int _studioLayoutRevision;

	private string _studioWindowMembership = "";

	private bool _studioManualLayoutPending;

	protected override CreateParams CreateParams
	{
		get
		{
			CreateParams createParams = base.CreateParams;
			if (_useBaiUi)
			{
				createParams.Style &= -12582913;
				createParams.Style |= 262144;
			}
			return createParams;
		}
	}

	private int EffectiveLocalConcurrency
	{
		get
		{
			if (!maxConcurrentClientsCheckBox.Checked)
			{
				return Math.Max(1, _localSession?.MaxConcurrentClients ?? 1);
			}
			return (int)maxConcurrentClientsNumeric.Value;
		}
	}

	private string HearthstoneExePath => Path.Combine(_hearthstoneRoot, "Hearthstone.exe");

	private string PluginDirectory => Path.Combine(GetHearthstonePathOverride() ?? _hearthstoneRoot, "BepInEx", "plugins");

	private string PluginTargetPath => Path.Combine(PluginDirectory, UnityBridgePluginFileName);

	private bool CanUseStandardLadderRankPatch => true;

	private bool CanUseStrongAi20 => true;

	private bool CanUseStrongAi30 => true;

	private bool CanUseUndergroundArena => true;

	private bool CanUseMultiClientProcessLimit => true;

	private string GoldStudioLicenseHash
	{
		get
		{
			if (!(_localSession == null))
			{
				return StudioSyncSettingsStore.HashLicenseKey(_localSession.SyncKey);
			}
			return "";
		}
	}

	private static string GameUpdateJournalPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HsAuto", "hearthstone-update.json");

	private string LegacyBattleNetMaintenanceStatePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HsAuto", "battlenet-maintenance-state.json");

	private static string CurrentApplicationVersion => HsAutoUpdateChecker.ReadPackageInfo(AppContext.BaseDirectory).Version;

	private string UpdateStatePath => Path.Combine(HsAutoUpdateChecker.GetLocalDataDirectory(), "update-state.json");

	private string RecoveryPipeName => $"HsAuto.Recovery.{Environment.ProcessId}";

	private void InitializeAccountBackups()
	{
		if (_startRuntimeServices)
		{
			_accountBackupTimer = new System.Windows.Forms.Timer
			{
				Interval = 1000
			};
			_accountBackupTimer.Tick += async (object? _, EventArgs _) =>
			{
				await BackupAccountsIfDueAsync(DateTime.Now);
			};
			_accountBackupTimer.Start();
		}
	}

	private AccountConsoleBackup CaptureAccountConsoleBackup()
	{
		AccountConsoleBackup accountConsoleBackup = new AccountConsoleBackup();
		DataGridViewColumn[] array = accountGridView.Columns.Cast<DataGridViewColumn>().ToArray();
		DataGridViewColumn[] array2 = array;
		foreach (DataGridViewColumn dataGridViewColumn in array2)
		{
			accountConsoleBackup.ColumnHeaders[dataGridViewColumn.Name] = dataGridViewColumn.HeaderText;
		}
		foreach (DataGridViewRow item in (IEnumerable)accountGridView.Rows)
		{
			string text = item.Cells["Id"].Value?.ToString() ?? "";
			if (!_accountCache.TryGetValue(text, out LoginCredential value))
			{
				continue;
			}
			AccountProgressSummary remoteProgressFromGrid = GetRemoteProgressFromGrid(text);
			AccountConsoleBackupEntry accountConsoleBackupEntry = new AccountConsoleBackupEntry
			{
				Configuration = value,
				Progress = remoteProgressFromGrid
			};
			array2 = array;
			foreach (DataGridViewColumn dataGridViewColumn2 in array2)
			{
				object value2 = item.Cells[dataGridViewColumn2.Name].Value;
				if (dataGridViewColumn2.Name == "AccountResources")
				{
					value2 = ((remoteProgressFromGrid == null) ? "未读取" : ($"等级 {remoteProgressFromGrid.CurrentLevel} / 金币 {remoteProgressFromGrid.Gold} / 粉尘 " + (remoteProgressFromGrid.DustAvailable ? remoteProgressFromGrid.TotalDust.ToString() : "未读取") + " / 门票 " + (remoteProgressFromGrid.ArenaTicketsAvailable ? remoteProgressFromGrid.ArenaTickets.ToString() : "未读取")));
				}
				else if (dataGridViewColumn2.Name == "AccountRanks")
				{
					value2 = ((remoteProgressFromGrid == null) ? "未读取" : ("标准 " + FormatCompactRank(remoteProgressFromGrid.StandardRank) + " / 狂野 " + FormatCompactRank(remoteProgressFromGrid.WildRank)));
				}
				else if (dataGridViewColumn2.Name == "ScheduleRange")
				{
					value2 = FormatAccountSchedule(value);
				}
				accountConsoleBackupEntry.Columns[dataGridViewColumn2.Name] = JsonSerializer.SerializeToElement(value2);
			}
			accountConsoleBackup.Accounts.Add(accountConsoleBackupEntry);
		}
		return accountConsoleBackup;
	}

	private async Task BackupAccountsIfDueAsync(DateTime now, string? backupDirectory = null)
	{
		DateOnly today = DateOnly.FromDateTime(now);
		if (_shutdownCloseInProgress || _accountBackupRunning || today < _nextAccountBackupDate || now < _accountBackupRetryAfter || _accountCache.Count == 0)
		{
			return;
		}
		if (today > _nextAccountBackupDate || (_accountBackupRetryAfter == default(DateTime) && now.TimeOfDay >= TimeSpan.FromMinutes(1.0)))
		{
			_nextAccountBackupDate = today.AddDays(1);
			_accountBackupRetryAfter = default;
			return;
		}
		_accountBackupRunning = true;
		try
		{
			AccountConsoleBackup backup = CaptureAccountConsoleBackup();
			if (backup.Accounts.Count != 0)
			{
				string directory = backupDirectory ?? ApplicationStoragePaths.GetPackageDataPath("账号备份目录");
				await Task.Run(() => ScheduledAccountBackupWriter.Write(AccountConsoleBackupCodec.Serialize(backup), directory, now));
				_nextAccountBackupDate = today.AddDays(1);
				_accountBackupRetryAfter = default;
				AppendLog($"[{DateTime.Now:HH:mm:ss}] 账号备份已保存至 Data\\账号备份目录\\HsAuto-账号备份-{now:yyyy-MM-dd}.json，已清理超过7天的备份。");
			}
		}
		catch (Exception)
		{
			_accountBackupRetryAfter = now.AddMinutes(1.0);
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 账号备份未完成，一分钟后重试，请检查账号备份目录和磁盘空间。");
		}
		finally
		{
			_accountBackupRunning = false;
		}
	}

	private void ImportAccountConsoleJson(string input)
	{
		try
		{
			AccountConsoleBackup accountConsoleBackup = AccountConsoleBackupCodec.Parse(input);
			CommitAccountGridEdits();
			List<LoginCredential> list = LoginCredentialStore.LoadAll().ToList();
			int num = 0;
			List<string> list2 = new List<string>();
			List<string> list3 = new List<string>();
			Dictionary<string, bool> dictionary = new Dictionary<string, bool>(StringComparer.Ordinal);
			JsonElement value = default;
			foreach (var (accountConsoleBackupEntry, num2) in accountConsoleBackup.Accounts.Select((AccountConsoleBackupEntry entry, int index) => (entry: entry, index: index)))
			{
				try
				{
					LoginCredential prepared = AccountConsoleBackupCodec.PrepareImport(accountConsoleBackupEntry, list);
					if (IsBotRunning(prepared.Id) || IsClientRunning(prepared.Id))
					{
						throw new InvalidDataException("账号正在运行，请停止该账号后再导入。");
					}
					LoginCredentialStore.Save(prepared);
					list.RemoveAll((LoginCredential a) => a.Id == prepared.Id);
					list.Add(prepared);
					num++;
					if (accountConsoleBackupEntry.Progress != null)
					{
						try
						{
							_accountProgressCacheStore.RestoreBackup(prepared.Id, accountConsoleBackupEntry.Progress, DateTimeOffset.Now);
						}
						catch (Exception)
						{
							list3.Add($"第 {num2 + 1} 个账号配置已导入，资源段位缓存未能保存，下次上线会重新读取。");
						}
					}
					if (!prepared.AutoRunEnabled)
					{
						DisarmScheduleForAccount(prepared.Id);
					}
					bool flag = accountConsoleBackupEntry.Columns != null && accountConsoleBackupEntry.Columns.TryGetValue("Selected", out value);
					if (flag)
					{
						JsonValueKind valueKind = value.ValueKind;
						bool flag2 = valueKind - 5 <= JsonValueKind.Object;
						flag = flag2;
					}
					if (flag)
					{
						dictionary[prepared.Id] = value.GetBoolean();
					}
				}
				catch (Exception ex2)
				{
					list2.Add($"第 {num2 + 1} 个账号：" + ((ex2 is InvalidDataException) ? ex2.Message : "保存失败，请检查本地文件权限后重试。"));
				}
			}
			PersistScheduleArmedAccountIds();
			RefreshAccountUi();
			foreach (DataGridViewRow item in (IEnumerable)accountGridView.Rows)
			{
				if (dictionary.TryGetValue(item.Cells["Id"].Value?.ToString() ?? "", out var value2))
				{
					item.Cells["Selected"].Value = value2;
				}
			}
			AppendLog($"[{DateTime.Now:HH:mm:ss}] JSON 账号导入完成：成功 {num} 个，跳过 {list2.Count} 个。");
			MessageBox.Show(this, $"成功导入：{num} 个\n跳过：{list2.Count} 个\n\n" + ((list2.Count == 0 && list3.Count == 0) ? "账号配置、Token 及资源段位缓存已恢复；运行、硬件和代理状态按当前环境显示。" : string.Join(Environment.NewLine, list2.Concat(list3).Take(8))), "JSON 导入结果", MessageBoxButtons.OK, (list2.Count == 0 && list3.Count == 0) ? MessageBoxIcon.Asterisk : MessageBoxIcon.Exclamation);
		}
		catch (Exception ex3)
		{
			MessageBox.Show(this, (ex3 is InvalidDataException) ? ex3.Message : "账号 JSON 导入失败，请检查备份内容与本地文件权限。", "JSON 导入失败", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
		}
	}

	private LoginCredential PrepareManualScriptStart(LoginCredential account)
	{
		_stopAfterCurrentGames.TryRemove(account.Id, out var _);
		account = LoginCredentialStore.LoadById(account.Id) ?? account;
		if (LoadSettings().EnableAutoRunOnManualScriptStart && !account.AutoRunEnabled && !IsExpiredAccount(account) && string.IsNullOrEmpty(account.GoldStudioMetadata) && (account.SchedulePeriods.Count > 0 || account.RunStartTime != "00:00:00" || account.RunEndTime != "00:00:00"))
		{
			account = SetRemoteAutoRun(account, enabled: true);
		}
		return account;
	}

	private static string RuntimeProfileKey(BotSettings settings)
	{
		return string.Join("|", settings.RunMode, settings.NewcomerTutorialEnabled, ScriptRunMode.IsConstructed(settings.RunMode) ? string.Join("|", settings.ConstructedFormat, settings.ConstructedDeckName, settings.ConstructedDeckIndex, settings.ConstructedStrategyName) : (ScriptRunMode.IsArena(settings.RunMode) ? settings.ArenaStrategyName : settings.StrategyName));
	}

	private string AccountRuntimeProfileKey(LoginCredential account)
	{
		return RuntimeProfileKey(ApplyAccountOverrides(LoadSettings(), account, LoginCredentialStore.GetActiveSchedulePeriod(account, DateTime.Now.TimeOfDay)));
	}

	private Task ApplyRunningAccountConfigurationAsync(LoginCredential account)
	{
		if (!TryGetBotSession(account.Id, out BotAccountSession session) || !IsBotRunning(account.Id))
		{
			return Task.CompletedTask;
		}
		session.ConfigurationChangePending = session.RuntimeProfileKey != AccountRuntimeProfileKey(account);
		if (session.ConfigurationChangePending)
		{
			session.RequestScheduleStop();
			AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 配置已保存，本局及结算完成后应用最新方案。");
		}
		else if (!RequiresScheduleBoundary(account, session))
		{
			session.ClearScheduleStopRequest();
		}
		return Task.CompletedTask;
	}

	private Task ObserveAccountConfigurationChangeAsync(LoginCredential account)
	{
		return ApplyRunningAccountConfigurationAsync(account);
	}

	private Task StopAccountManuallyAsync(LoginCredential account, bool closeClient)
	{
		return StopAccountManuallyCoreAsync(account, closeClient, null);
	}

	private async Task StopAccountManuallyCoreAsync(LoginCredential account, bool closeClient, BotAccountSession? expectedSession)
	{
		if (expectedSession != null && (!TryGetBotSession(account.Id, out BotAccountSession session) || session != expectedSession))
		{
			return;
		}
		_stopAfterCurrentGames.TryRemove(account.Id, out var _);
		if (expectedSession == null)
		{
			CancelOneGameStopRequest(account.Id);
		}
		CancelDeckImport(account.Id);
		if (_packJobs.TryGetValue(account.Id, out CancellationTokenSource packJob))
		{
			packJob.Cancel();
		}
		if (TryGetBotSession(account.Id, out BotAccountSession session2))
		{
			session2.ConfigurationChangePending = false;
		}
		account = SetRemoteAutoRun(LoginCredentialStore.LoadById(account.Id) ?? account, enabled: false);
		CancelAccountStart(account.Id);
		CancelAccountRecovery(account.Id);
		DisarmScheduleForAccount(account.Id);
		PersistScheduleArmedAccountIds();
		await _accountOperations.RunAsync(account.Id, async (CancellationToken _) =>
		{
			if (expectedSession == null || (TryGetBotSession(account.Id, out BotAccountSession session3) && session3 == expectedSession))
			{
				ManagedClientIdentity currentManagedClientIdentity = GetCurrentManagedClientIdentity(account.Id);
				TryGetBotSession(account.Id, out BotAccountSession session4);
				if (closeClient)
				{
					session4?.Cancellation.Cancel();
					StopWatchdog(account.Id);
					if ((object)currentManagedClientIdentity == null || currentManagedClientIdentity.StartedAtUtcTicks <= 0)
					{
						await StopClientForAccountAsync(account);
					}
					else
					{
						await StopClientForRecoveryIdentityAsync(account, currentManagedClientIdentity);
					}
				}
				await StopBotForAccountAsync(account.Id);
			}
		});
		RefreshAccountUi(account.Id);
	}

	private Control BuildAccountDetailsPage()
	{
		TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
		{
			Dock = DockStyle.Top,
			AutoSize = true,
			AutoSizeMode = AutoSizeMode.GrowAndShrink,
			BackColor = PageBackColor,
			Padding = new Padding(14, 10, 14, 10),
			ColumnCount = 1,
			RowCount = 5,
			ColumnStyles =
			{
				new ColumnStyle(SizeType.Percent, 100f)
			},
			RowStyles =
			{
				new RowStyle(SizeType.AutoSize),
				new RowStyle(SizeType.AutoSize),
				new RowStyle(SizeType.AutoSize),
				new RowStyle(SizeType.Absolute, 168f),
				new RowStyle(SizeType.Absolute, 52f)
			},
			Controls =
			{
				{
					BuildAccountDetailsSelector(),
					0,
					0
				},
				{
					BuildAccountDetailsMetrics(),
					0,
					1
				},
				{
					BuildAccountCollectionCard(),
					0,
					2
				},
				{
					BuildAccountDetailsQuestCard(),
					0,
					3
				}
			}
		};
		Label control = new Label
		{
			Dock = DockStyle.Fill,
			ForeColor = MutedTextColor,
			Font = new Font("Microsoft YaHei UI", 8.25f),
			Padding = new Padding(4, 10, 4, 0),
			Text = "数据说明：等级、资源、标准/狂野段位、战棋分数和任务来自炉石客户端；今日增量、挂机时长与日均值按账号保存在本机，程序升级不会清除。",
			TextAlign = ContentAlignment.TopLeft
		};
		tableLayoutPanel.Controls.Add(control, 0, 4);
		return tableLayoutPanel;
	}

	private Control BuildAccountDetailsSelector()
	{
		Panel panel = CreateCard();
		panel.AutoSize = true;
		panel.AutoSizeMode = AutoSizeMode.GrowAndShrink;
		panel.Margin = new Padding(0, 0, 0, 10);
		panel.Padding = new Padding(14, 9, 14, 9);
		panel.BorderStyle = BorderStyle.FixedSingle;
		FlowLayoutPanel flowLayoutPanel = new FlowLayoutPanel
		{
			Dock = DockStyle.Top,
			AutoSize = true,
			WrapContents = true
		};
		panel.Controls.Add(flowLayoutPanel);
		Label label = CreateFieldLabel("查看账号");
		label.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
		accountDetailsAccountComboBox = CreateComboBox();
		accountDetailsAccountComboBox.Width = 260;
		accountDetailsAccountComboBox.Margin = new Padding(0, 5, 12, 5);
		accountDetailsAccountComboBox.SelectedIndexChanged += AccountDetailsAccountComboBox_SelectedIndexChanged;
		accountDetailsStatusLabel = new Label
		{
			AutoSize = true,
			Padding = new Padding(12, 9, 12, 9),
			Margin = new Padding(0, 5, 10, 5),
			BackColor = Color.FromArgb(82, 88, 98),
			ForeColor = Color.White,
			Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold),
			Text = "暂无缓存",
			TextAlign = ContentAlignment.MiddleCenter
		};
		accountDetailsUpdatedAtLabel = new Label
		{
			AutoSize = true,
			Margin = new Padding(8, 14, 14, 5),
			ForeColor = MutedTextColor,
			Text = "最后更新 · -",
			TextAlign = ContentAlignment.MiddleRight,
			Padding = new Padding(8, 0, 14, 0)
		};
		accountDetailsRefreshButton = CreateButton("刷新数据", PrimaryButtonColor, 8.5f);
		accountDetailsRefreshButton.Dock = DockStyle.None;
		accountDetailsRefreshButton.AutoSize = true;
		accountDetailsRefreshButton.Margin = new Padding(4, 3, 0, 3);
		accountDetailsRefreshButton.Click += AccountDetailsRefreshButton_Click;
		flowLayoutPanel.Controls.Add(UiLayout.Inline(label, accountDetailsAccountComboBox));
		flowLayoutPanel.Controls.Add(accountDetailsStatusLabel);
		flowLayoutPanel.Controls.Add(accountDetailsUpdatedAtLabel);
		flowLayoutPanel.Controls.Add(accountDetailsRefreshButton);
		return panel;
	}

	private Control BuildAccountDetailsMetrics()
	{
		TableLayoutPanel metricGrid = new TableLayoutPanel
		{
			Name = "AccountMetricGrid",
			Dock = DockStyle.Top,
			AutoSize = true,
			AutoSizeMode = AutoSizeMode.GrowAndShrink,
			ColumnCount = 3,
			RowCount = 4,
			BackColor = PageBackColor,
			Margin = new Padding(0)
		};
		for (int i = 0; i < 3; i++)
		{
			metricGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.3333f));
		}
		for (int j = 0; j < 4; j++)
		{
			metricGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 25f));
		}
		Panel levelCard = CreateAccountMetricCard("LV", "当前等级", Color.FromArgb(37, 99, 235), out accountDetailsLevelValueLabel, out accountDetailsLevelHintLabel);
		accountDetailsBattleTagLabel = new Label
		{
			Name = "AccountBattleTag",
			Dock = DockStyle.Fill,
			AutoSize = true,
			Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold),
			ForeColor = Color.FromArgb(37, 99, 235),
			Margin = new Padding(3, 8, 3, 6),
			Text = "战网昵称 · 尚未读取",
			AccessibleName = "战网昵称"
		};
		TableLayoutPanel identityLayout = (TableLayoutPanel)levelCard.Controls[0];
		identityLayout.RowCount = 4;
		identityLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		identityLayout.Controls.Add(accountDetailsBattleTagLabel, 1, 3);
		identityLayout.SizeChanged += (object? _, EventArgs _) =>
		{
			accountDetailsBattleTagLabel.MaximumSize = new Size(Math.Max(80, identityLayout.ClientSize.Width - (int)((float)(58 * DeviceDpi) / 96f)), 0);
		};
		_trackEndLabel = new Label
		{
			AutoSize = true,
			Dock = DockStyle.Fill,
			ForeColor = AccentColor,
			Margin = new Padding(3, 2, 3, 5)
		};
		identityLayout.RowCount = 5;
		identityLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		identityLayout.Controls.Add(_trackEndLabel, 0, 4);
		identityLayout.SetColumnSpan(_trackEndLabel, 2);
		identityLayout.SizeChanged += (object? _, EventArgs _) =>
		{
			_trackEndLabel.MaximumSize = new Size(Math.Max(60, identityLayout.ClientSize.Width - _trackEndLabel.Margin.Horizontal), 0);
		};
		Panel experienceCard = CreateExperienceComparisonCard();
		Panel todayCard = CreateTodayGainsCard();
		Panel goldCard = CreateAccountMetricCard("金", "当前金币", Color.FromArgb(217, 119, 6), out accountDetailsGoldValueLabel, out accountDetailsGoldHintLabel);
		Panel estimateCard = CreateAccountMetricCard("期", "预计满级时间", Color.FromArgb(8, 145, 178), out accountDetailsEstimateValueLabel, out accountDetailsEstimateHintLabel);
		Panel currentRuntimeCard = CreateAccountMetricCard("今", "今日脚本运行时长", Color.FromArgb(37, 99, 235), out accountDetailsCurrentRuntimeValueLabel, out accountDetailsCurrentRuntimeHintLabel);
		Panel averageRuntimeCard = CreateAccountMetricCard("均", "平均每日脚本运行时长", Color.FromArgb(124, 58, 237), out accountDetailsAverageRuntimeValueLabel, out accountDetailsAverageRuntimeHintLabel);
		Panel averageExperienceCard = CreateAccountMetricCard("验", "平均每日获取经验", Color.FromArgb(22, 163, 74), out accountDetailsAverageExperienceValueLabel, out accountDetailsAverageExperienceHintLabel);
		Button resetExperienceButton = new Button
		{
			Text = "清空累计",
			AutoSize = true,
			FlatStyle = FlatStyle.Flat,
			Font = new Font("Microsoft YaHei UI", 8f),
			Margin = new Padding(3, 4, 3, 0),
			Anchor = AnchorStyles.Left
		};
		TableLayoutPanel tableLayoutPanel = (TableLayoutPanel)accountDetailsAverageExperienceHintLabel.Parent;
		tableLayoutPanel.RowCount++;
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel.Controls.Add(resetExperienceButton, 1, 3);
		resetExperienceButton.Click += async (object? _, EventArgs _) =>
		{
			resetExperienceButton.Enabled = false;
			try
			{
				await ResetAccountExperienceAverageAsync(GetSelectedAccountDetailsId());
			}
			finally
			{
				if (!resetExperienceButton.IsDisposed)
				{
					resetExperienceButton.Enabled = true;
				}
			}
		};
		Panel standardRankCard = CreateAccountMetricCard("标", "标准实时段位", Color.FromArgb(37, 99, 235), out accountDetailsStandardRankValueLabel, out accountDetailsStandardRankHintLabel);
		Panel wildRankCard = CreateAccountMetricCard("狂", "狂野实时段位", Color.FromArgb(124, 58, 237), out accountDetailsWildRankValueLabel, out accountDetailsWildRankHintLabel);
		Panel battlegroundsRatingCard = CreateAccountMetricCard("棋", "酒馆战棋实时分数", Color.FromArgb(180, 83, 9), out accountDetailsBattlegroundsRatingValueLabel, out accountDetailsBattlegroundsRatingHintLabel);
		metricGrid.Controls.Add(levelCard, 0, 0);
		metricGrid.Controls.Add(experienceCard, 1, 0);
		metricGrid.SetColumnSpan(experienceCard, 2);
		metricGrid.Controls.Add(todayCard, 0, 1);
		metricGrid.Controls.Add(goldCard, 1, 1);
		metricGrid.Controls.Add(estimateCard, 2, 1);
		metricGrid.Controls.Add(currentRuntimeCard, 0, 2);
		metricGrid.Controls.Add(averageRuntimeCard, 1, 2);
		metricGrid.Controls.Add(averageExperienceCard, 2, 2);
		metricGrid.Controls.Add(standardRankCard, 0, 3);
		metricGrid.Controls.Add(wildRankCard, 1, 3);
		metricGrid.Controls.Add(battlegroundsRatingCard, 2, 3);
		int configuredColumns = 3;
		int configuredDpi = 0;
		metricGrid.SizeChanged += (object? _, EventArgs _) =>
		{
			UpdateMetricLayout();
		};
		metricGrid.DpiChangedAfterParent += (object? _, EventArgs _) =>
		{
			UpdateMetricLayout();
		};
		DpiChanged += (object? _, DpiChangedEventArgs _) =>
		{
			BeginInvoke(() =>
			{
				configuredDpi = 0;
				UpdateMetricLayout();
			});
		};
		return metricGrid;
		void UpdateMetricLayout()
		{
			float num = (float)metricGrid.ClientSize.Width * 96f / (float)DeviceDpi;
			int num2 = ((num >= 1040f) ? 3 : ((!(num >= 620f)) ? 1 : 2));
			if (num2 != configuredColumns || DeviceDpi != configuredDpi)
			{
				configuredColumns = num2;
				configuredDpi = DeviceDpi;
				metricGrid.SuspendLayout();
				metricGrid.ColumnStyles.Clear();
				metricGrid.RowStyles.Clear();
				metricGrid.ColumnCount = num2;
				metricGrid.SetColumnSpan(experienceCard, 1);
				switch (num2)
				{
				case 3:
				{
					metricGrid.RowCount = 4;
					for (int m = 0; m < 3; m++)
					{
						metricGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.3333f));
					}
					for (int n = 0; n < 4; n++)
					{
						metricGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 25f));
					}
					metricGrid.SetCellPosition(levelCard, new TableLayoutPanelCellPosition(0, 0));
					metricGrid.SetCellPosition(experienceCard, new TableLayoutPanelCellPosition(1, 0));
					metricGrid.SetColumnSpan(experienceCard, 2);
					metricGrid.SetCellPosition(todayCard, new TableLayoutPanelCellPosition(0, 1));
					metricGrid.SetCellPosition(goldCard, new TableLayoutPanelCellPosition(1, 1));
					metricGrid.SetCellPosition(estimateCard, new TableLayoutPanelCellPosition(2, 1));
					metricGrid.SetCellPosition(currentRuntimeCard, new TableLayoutPanelCellPosition(0, 2));
					metricGrid.SetCellPosition(averageRuntimeCard, new TableLayoutPanelCellPosition(1, 2));
					metricGrid.SetCellPosition(averageExperienceCard, new TableLayoutPanelCellPosition(2, 2));
					metricGrid.SetCellPosition(standardRankCard, new TableLayoutPanelCellPosition(0, 3));
					metricGrid.SetCellPosition(wildRankCard, new TableLayoutPanelCellPosition(1, 3));
					metricGrid.SetCellPosition(battlegroundsRatingCard, new TableLayoutPanelCellPosition(2, 3));
					break;
				}
				case 2:
				{
					metricGrid.RowCount = 6;
					metricGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
					metricGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
					for (int l = 0; l < 6; l++)
					{
						metricGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 16.6667f));
					}
					metricGrid.SetCellPosition(levelCard, new TableLayoutPanelCellPosition(0, 0));
					metricGrid.SetCellPosition(experienceCard, new TableLayoutPanelCellPosition(1, 0));
					metricGrid.SetCellPosition(todayCard, new TableLayoutPanelCellPosition(0, 1));
					metricGrid.SetCellPosition(goldCard, new TableLayoutPanelCellPosition(1, 1));
					metricGrid.SetCellPosition(estimateCard, new TableLayoutPanelCellPosition(0, 2));
					metricGrid.SetCellPosition(currentRuntimeCard, new TableLayoutPanelCellPosition(1, 2));
					metricGrid.SetCellPosition(averageRuntimeCard, new TableLayoutPanelCellPosition(0, 3));
					metricGrid.SetCellPosition(averageExperienceCard, new TableLayoutPanelCellPosition(1, 3));
					metricGrid.SetCellPosition(standardRankCard, new TableLayoutPanelCellPosition(0, 4));
					metricGrid.SetCellPosition(wildRankCard, new TableLayoutPanelCellPosition(1, 4));
					metricGrid.SetCellPosition(battlegroundsRatingCard, new TableLayoutPanelCellPosition(0, 5));
					break;
				}
				default:
				{
					metricGrid.RowCount = 11;
					metricGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
					for (int k = 0; k < 11; k++)
					{
						metricGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 9.0909f));
					}
					metricGrid.SetCellPosition(levelCard, new TableLayoutPanelCellPosition(0, 0));
					metricGrid.SetCellPosition(experienceCard, new TableLayoutPanelCellPosition(0, 1));
					metricGrid.SetCellPosition(todayCard, new TableLayoutPanelCellPosition(0, 2));
					metricGrid.SetCellPosition(goldCard, new TableLayoutPanelCellPosition(0, 3));
					metricGrid.SetCellPosition(estimateCard, new TableLayoutPanelCellPosition(0, 4));
					metricGrid.SetCellPosition(currentRuntimeCard, new TableLayoutPanelCellPosition(0, 5));
					metricGrid.SetCellPosition(averageRuntimeCard, new TableLayoutPanelCellPosition(0, 6));
					metricGrid.SetCellPosition(averageExperienceCard, new TableLayoutPanelCellPosition(0, 7));
					metricGrid.SetCellPosition(standardRankCard, new TableLayoutPanelCellPosition(0, 8));
					metricGrid.SetCellPosition(wildRankCard, new TableLayoutPanelCellPosition(0, 9));
					metricGrid.SetCellPosition(battlegroundsRatingCard, new TableLayoutPanelCellPosition(0, 10));
					break;
				}
				}
				foreach (RowStyle item in (IEnumerable)metricGrid.RowStyles)
				{
					item.SizeType = SizeType.AutoSize;
				}
				accountDetailsTab.AutoScrollMinSize = Size.Empty;
				metricGrid.ResumeLayout(performLayout: true);
			}
		}
	}

	private Panel CreateExperienceComparisonCard()
	{
		Panel panel = CreateCard();
		panel.AutoSize = true;
		panel.AutoSizeMode = AutoSizeMode.GrowAndShrink;
		panel.Margin = new Padding(5);
		panel.Padding = new Padding(14, 7, 14, 7);
		panel.BorderStyle = BorderStyle.FixedSingle;
		TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
		{
			Dock = DockStyle.Top,
			AutoSize = true,
			ColumnCount = 1,
			RowCount = 3
		};
		tableLayoutPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		panel.Controls.Add(tableLayoutPanel);
		FlowLayoutPanel flowLayoutPanel = new FlowLayoutPanel
		{
			Dock = DockStyle.Fill,
			AutoSize = true,
			WrapContents = true,
			Margin = Padding.Empty
		};
		Label label = CreateSmallTitle("累计经验 / 满级所需");
		label.Dock = DockStyle.None;
		flowLayoutPanel.Controls.Add(label);
		accountDetailsRemainingExperienceLabel = new Label
		{
			Margin = new Padding(10, 4, 3, 6),
			ForeColor = DangerButtonColor,
			Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold),
			Text = "还差 --",
			AutoSize = true,
			TextAlign = ContentAlignment.MiddleRight
		};
		flowLayoutPanel.Controls.Add(accountDetailsRemainingExperienceLabel);
		FlowLayoutPanel flowLayoutPanel2 = new FlowLayoutPanel
		{
			Dock = DockStyle.Fill,
			AutoSize = true,
			FlowDirection = FlowDirection.LeftToRight,
			WrapContents = true,
			Padding = new Padding(0),
			Margin = new Padding(0)
		};
		accountDetailsEarnedExperienceValueLabel = CreateComparisonValueLabel(AccentColor);
		accountDetailsMaximumExperienceValueLabel = CreateComparisonValueLabel(Color.FromArgb(124, 58, 237));
		flowLayoutPanel2.Controls.Add(accountDetailsEarnedExperienceValueLabel);
		flowLayoutPanel2.Controls.Add(new Label
		{
			AutoSize = true,
			ForeColor = MutedTextColor,
			Font = new Font("Microsoft YaHei UI", 15f, FontStyle.Bold),
			Margin = new Padding(7, 4, 7, 0),
			Text = "/"
		});
		flowLayoutPanel2.Controls.Add(accountDetailsMaximumExperienceValueLabel);
		TableLayoutPanel tableLayoutPanel2 = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			AutoSize = true,
			ColumnCount = 2,
			RowCount = 1
		};
		tableLayoutPanel2.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
		tableLayoutPanel2.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		accountDetailsProgressTextLabel = new Label
		{
			Dock = DockStyle.Fill,
			ForeColor = MutedTextColor,
			Font = new Font("Microsoft YaHei UI", 8f),
			Text = "满级进度 · -",
			AutoSize = true,
			TextAlign = ContentAlignment.MiddleLeft
		};
		accountDetailsProgressTrackPanel = new Panel
		{
			Anchor = (AnchorStyles.Left | AnchorStyles.Right),
			Size = new Size(120, 6),
			Margin = new Padding(0, 6, 0, 5),
			BackColor = BorderColor
		};
		accountDetailsProgressFillPanel = new Panel
		{
			Dock = DockStyle.Left,
			BackColor = AccentColor,
			Width = 0
		};
		accountDetailsProgressTrackPanel.Controls.Add(accountDetailsProgressFillPanel);
		accountDetailsProgressTrackPanel.SizeChanged += (object? _, EventArgs _) =>
		{
			UpdateAccountDetailsProgressFill();
		};
		tableLayoutPanel2.Controls.Add(accountDetailsProgressTextLabel, 0, 0);
		tableLayoutPanel2.Controls.Add(accountDetailsProgressTrackPanel, 1, 0);
		tableLayoutPanel.Controls.Add(flowLayoutPanel, 0, 0);
		tableLayoutPanel.Controls.Add(flowLayoutPanel2, 0, 1);
		tableLayoutPanel.Controls.Add(tableLayoutPanel2, 0, 2);
		return panel;
	}

	private Panel CreateTodayGainsCard()
	{
		Panel panel = CreateCard();
		panel.AutoSize = true;
		panel.AutoSizeMode = AutoSizeMode.GrowAndShrink;
		panel.Margin = new Padding(5);
		panel.Padding = new Padding(14, 7, 14, 6);
		panel.BorderStyle = BorderStyle.FixedSingle;
		TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
		{
			Dock = DockStyle.Top,
			AutoSize = true,
			ColumnCount = 1,
			RowCount = 3
		};
		tableLayoutPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel.Controls.Add(CreateSmallTitle("今日获取"), 0, 0);
		FlowLayoutPanel flowLayoutPanel = new FlowLayoutPanel
		{
			Name = "TodayGainValues",
			Dock = DockStyle.Fill,
			AutoSize = true,
			WrapContents = true,
			Margin = Padding.Empty
		};
		accountDetailsTodayExperienceValueLabel = CreateDualValueLabel("经验 --", Color.FromArgb(22, 163, 74));
		accountDetailsTodayGoldValueLabel = CreateDualValueLabel("金币 --", Color.FromArgb(217, 119, 6));
		flowLayoutPanel.Controls.Add(accountDetailsTodayExperienceValueLabel);
		flowLayoutPanel.Controls.Add(accountDetailsTodayGoldValueLabel);
		tableLayoutPanel.Controls.Add(flowLayoutPanel, 0, 1);
		accountDetailsTodayHintLabel = new Label
		{
			Dock = DockStyle.Fill,
			ForeColor = MutedTextColor,
			Font = new Font("Microsoft YaHei UI", 7.75f),
			Text = "本机按账号累计",
			AutoSize = true,
			TextAlign = ContentAlignment.MiddleLeft
		};
		tableLayoutPanel.Controls.Add(accountDetailsTodayHintLabel, 0, 2);
		panel.Controls.Add(tableLayoutPanel);
		return panel;
	}

	private Control BuildAccountDetailsQuestCard()
	{
		Panel panel = CreateCard();
		panel.Margin = new Padding(5, 8, 5, 0);
		panel.Padding = new Padding(14, 8, 14, 8);
		panel.BorderStyle = BorderStyle.FixedSingle;
		TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			ColumnCount = 1,
			RowCount = 2
		};
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 30f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
		TableLayoutPanel tableLayoutPanel2 = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			ColumnCount = 2,
			RowCount = 1
		};
		tableLayoutPanel2.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 60f));
		tableLayoutPanel2.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40f));
		accountDetailsQuestTitleLabel = new Label
		{
			Dock = DockStyle.Fill,
			ForeColor = PrimaryTextColor,
			Font = new Font("Microsoft YaHei UI", 9.25f, FontStyle.Bold),
			Text = "未完成任务 · --",
			TextAlign = ContentAlignment.MiddleLeft
		};
		accountDetailsQuestUpdatedAtLabel = new Label
		{
			Dock = DockStyle.Fill,
			ForeColor = MutedTextColor,
			Font = new Font("Microsoft YaHei UI", 8f),
			Text = "任务更新 · -",
			TextAlign = ContentAlignment.MiddleRight
		};
		tableLayoutPanel2.Controls.Add(accountDetailsQuestTitleLabel, 0, 0);
		tableLayoutPanel2.Controls.Add(accountDetailsQuestUpdatedAtLabel, 1, 0);
		tableLayoutPanel.Controls.Add(tableLayoutPanel2, 0, 0);
		accountDetailsQuestListPanel = new FlowLayoutPanel
		{
			Dock = DockStyle.Fill,
			AutoScroll = true,
			FlowDirection = FlowDirection.LeftToRight,
			WrapContents = true,
			BackColor = PageBackColor,
			Padding = new Padding(0, 2, 0, 0),
			Margin = new Padding(0)
		};
		accountDetailsQuestListPanel.SizeChanged += (object? _, EventArgs _) =>
		{
			ResizeAccountDetailsQuestRows();
		};
		tableLayoutPanel.Controls.Add(accountDetailsQuestListPanel, 0, 1);
		panel.Controls.Add(tableLayoutPanel);
		return panel;
	}

	private static Label CreateSmallTitle(string text)
	{
		return new Label
		{
			Dock = DockStyle.Fill,
			AutoSize = true,
			Margin = new Padding(3, 4, 3, 6),
			ForeColor = MutedTextColor,
			Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold),
			Text = text,
			TextAlign = ContentAlignment.MiddleLeft
		};
	}

	private static Label CreateComparisonValueLabel(Color color)
	{
		return new Label
		{
			AutoSize = true,
			ForeColor = color,
			Font = new Font("Microsoft YaHei UI", 16f, FontStyle.Bold),
			Margin = new Padding(0, 2, 0, 0),
			Text = "--"
		};
	}

	private static Label CreateDualValueLabel(string text, Color color)
	{
		return new Label
		{
			AutoSize = true,
			Margin = new Padding(3, 6, 18, 10),
			ForeColor = color,
			Font = new Font("Microsoft YaHei UI", 12.5f, FontStyle.Bold),
			Text = text,
			TextAlign = ContentAlignment.MiddleLeft
		};
	}

	private static Panel CreateAccountMetricCard(string icon, string title, Color accent, out Label valueLabel, out Label hintLabel)
	{
		Panel card = CreateCard();
		card.AutoSize = true;
		card.AutoSizeMode = AutoSizeMode.GrowAndShrink;
		card.Margin = new Padding(5);
		card.Padding = new Padding(5, 0, 10, 0);
		card.BorderStyle = BorderStyle.FixedSingle;
		card.Paint += (object? _, PaintEventArgs e) =>
		{
			using SolidBrush brush = new SolidBrush(accent);
			e.Graphics.FillRectangle(brush, 0, 0, Math.Max(3, card.DeviceDpi / 24), card.Height);
		};
		TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
		{
			Dock = DockStyle.Top,
			AutoSize = true,
			ColumnCount = 2,
			RowCount = 3,
			Padding = new Padding(8, 7, 2, 5)
		};
		tableLayoutPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 42f));
		tableLayoutPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		card.Controls.Add(tableLayoutPanel);
		Label control = new Label
		{
			Dock = DockStyle.Fill,
			ForeColor = accent,
			Font = new Font("Microsoft YaHei UI", (icon == "LV") ? 10f : 13f, FontStyle.Bold),
			Text = icon,
			TextAlign = ContentAlignment.MiddleCenter
		};
		tableLayoutPanel.SetRowSpan(control, 3);
		valueLabel = new Label
		{
			Dock = DockStyle.Fill,
			AutoSize = true,
			Margin = new Padding(3, 5, 3, 8),
			ForeColor = PrimaryTextColor,
			Font = new Font("Microsoft YaHei UI", 15f, FontStyle.Bold),
			Text = "--",
			TextAlign = ContentAlignment.MiddleLeft
		};
		hintLabel = new Label
		{
			Dock = DockStyle.Fill,
			AutoSize = true,
			ForeColor = MutedTextColor,
			Font = new Font("Microsoft YaHei UI", 7.75f),
			Text = "等待读取",
			AutoEllipsis = true,
			TextAlign = ContentAlignment.MiddleLeft
		};
		tableLayoutPanel.Controls.Add(control, 0, 0);
		tableLayoutPanel.Controls.Add(CreateSmallTitle(title), 1, 0);
		tableLayoutPanel.Controls.Add(valueLabel, 1, 1);
		tableLayoutPanel.Controls.Add(hintLabel, 1, 2);
		return card;
	}

	private void InitializeAccountDetails()
	{
		_accountDetailsRuntimeEnabled = _startRuntimeServices;
		tabControl.SelectedIndexChanged += (object? _, EventArgs _) =>
		{
			UpdateBattleTagPulse();
			if (tabControl.SelectedTab == accountDetailsTab)
			{
				DisplaySelectedAccountDetailsCache();
				QueueSelectedAccountDetailsRefresh(force: true);
			}
		};
		Activated += (object? _, EventArgs _) =>
		{
			if (tabControl.SelectedTab == accountDetailsTab)
			{
				DisplaySelectedAccountDetailsCache();
				QueueSelectedAccountDetailsRefresh(force: true);
			}
		};
		_accountDetailsTimer.Tick += AccountDetailsTimer_Tick;
		_battleTagPulseTimer.Tick += (object? _, EventArgs _) =>
		{
			_battleTagPulse = !_battleTagPulse;
			accountDetailsBattleTagLabel.ForeColor = (_battleTagPulse ? Color.FromArgb(124, 58, 237) : Color.FromArgb(37, 99, 235));
		};
		VisibleChanged += (object? _, EventArgs _) =>
		{
			UpdateBattleTagPulse();
		};
		Disposed += (object? _, EventArgs _) =>
		{
			_battleTagPulseTimer.Dispose();
		};
		if (_accountDetailsRuntimeEnabled)
		{
			_accountDetailsTimer.Start();
		}
		FormClosing += (object? _, FormClosingEventArgs _) =>
		{
			_accountDetailsTimer.Stop();
			_battleTagPulseTimer.Stop();
			_accountDetailsCancellation.Cancel();
		};
	}

	private void RefreshAccountDetailsAccountList(string? preferredAccountId = null)
	{
		if (accountDetailsAccountComboBox == null || accountDetailsAccountComboBox.IsDisposed)
		{
			return;
		}
		string selectedId = (accountDetailsAccountComboBox.SelectedItem as AccountDetailsAccountItem)?.AccountId ?? _accountProgressCacheStore.LoadLastSelectedAccountId() ?? preferredAccountId;
		_suppressAccountDetailsSelection = true;
		try
		{
			accountDetailsAccountComboBox.Items.Clear();
			foreach (LoginCredential value in _accountCache.Values)
			{
				accountDetailsAccountComboBox.Items.Add(new AccountDetailsAccountItem(value.Id, value.Account + "  ·  " + value.Region));
			}
			int num = accountDetailsAccountComboBox.Items.Cast<AccountDetailsAccountItem>().Select((AccountDetailsAccountItem item, int index) => new { item, index }).FirstOrDefault(candidate => string.Equals(candidate.item.AccountId, selectedId, StringComparison.Ordinal))?.index ?? (-1);
			accountDetailsAccountComboBox.SelectedIndex = ((num >= 0) ? num : ((accountDetailsAccountComboBox.Items.Count <= 0) ? (-1) : 0));
			accountDetailsAccountComboBox.Enabled = accountDetailsAccountComboBox.Items.Count > 0;
			accountDetailsRefreshButton.Enabled = accountDetailsAccountComboBox.Items.Count > 0;
			if (accountDetailsAccountComboBox.SelectedItem is AccountDetailsAccountItem accountDetailsAccountItem)
			{
				_accountProgressCacheStore.SaveLastSelectedAccountId(accountDetailsAccountItem.AccountId);
			}
		}
		finally
		{
			_suppressAccountDetailsSelection = false;
		}
		DisplaySelectedAccountDetailsCache();
	}

	private bool NotifyAccountDetailsClientConnected(string accountId, int processId)
	{
		if (!_accountDetailsRuntimeEnabled || string.IsNullOrWhiteSpace(accountId) || processId <= 0)
		{
			return false;
		}
		AccountDetailRefreshState orAdd = _accountDetailRefreshStates.GetOrAdd(accountId, (string _) => new AccountDetailRefreshState());
		if (orAdd.ProcessId == processId)
		{
			return false;
		}
		orAdd.ProcessId = processId;
		orAdd.LastSuccessAt = DateTimeOffset.MinValue;
		orAdd.NextAttemptAt = DateTimeOffset.MinValue;
		orAdd.ConsecutiveFailures = 0;
		return true;
	}

	private async void AccountDetailsTimer_Tick(object? sender, EventArgs e)
	{
		if (_accountDetailsTimerBusy || !_accountDetailsRuntimeEnabled || IsDisposed)
		{
			return;
		}
		_accountDetailsTimerBusy = true;
		try
		{
			DateTimeOffset now = DateTimeOffset.Now;
			BotAccountSession[] array;
			lock (_botSessionsLock)
			{
				array = _botSessions.Values.Where((BotAccountSession botAccountSession) =>
				{
					Task task = botAccountSession.Task;
					return task != null && !task.IsCompleted;
				}).ToArray();
			}
			BotAccountSession[] array2 = array;
			foreach (BotAccountSession session in array2)
			{
				ObserveAccountDetailsRuntime(session, now);
			}
			string selectedAccountId = GetSelectedAccountDetailsId();
			LoginCredential[] array3 = _accountCache.Values.ToArray();
			foreach (LoginCredential loginCredential in array3)
			{
				if (_connectedClientAccountIds.Contains(loginCredential.Id))
				{
					AccountDetailRefreshState orAdd = _accountDetailRefreshStates.GetOrAdd(loginCredential.Id, (string _) => new AccountDetailRefreshState());
					if (!(orAdd.NextAttemptAt > now) && (!(orAdd.LastSuccessAt != DateTimeOffset.MinValue) || !(now - orAdd.LastSuccessAt < AccountDetailsAutomaticRefreshInterval)))
					{
						await RefreshAccountDetailsAsync(loginCredential, force: false);
					}
				}
			}
			if (tabControl.SelectedTab == accountDetailsTab && selectedAccountId != null)
			{
				UpdateAccountDetailsValues(_accountProgressCacheStore.Load(selectedAccountId, now));
			}
		}
		finally
		{
			_accountDetailsTimerBusy = false;
		}
	}

	private void ObserveAccountDetailsRuntime(BotAccountSession session, DateTimeOffset now)
	{
		try
		{
			_accountProgressCacheStore.ObserveRuntime(session.AccountId, session.SessionId, session.StartedAt, now);
		}
		catch (Exception ex)
		{
			AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [{EmailLoginInput.GetLogAccountLabel(session.AccountName)}] 运行时长保存失败: {ex.Message}");
		}
	}

	private void CompleteAccountDetailsRuntime(BotAccountSession session)
	{
		try
		{
			_accountProgressCacheStore.CompleteRuntime(session.AccountId, session.SessionId, session.StartedAt, DateTimeOffset.Now);
		}
		catch (Exception ex)
		{
			AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [{EmailLoginInput.GetLogAccountLabel(session.AccountName)}] 运行时长保存失败: {ex.Message}");
		}
	}

	private async Task RefreshAccountDetailsAsync(LoginCredential account, bool force)
	{
		if (!_accountDetailsRuntimeEnabled || (!force && !_connectedClientAccountIds.Contains(account.Id)) || _packJobs.ContainsKey(account.Id) || (!force && IsAccountDetailsAutomaticRefreshBlocked(account.Id)) || !_accountDetailRefreshesInFlight.TryAdd(account.Id, 0))
		{
			return;
		}
		if (IsSelectedAccountDetails(account.Id))
		{
			SetAccountDetailsStatus("正在读取", Color.FromArgb(58, 107, 148));
			accountDetailsRefreshButton.Enabled = false;
		}
		try
		{
			HearthstoneAccountDetailsSnapshot hearthstoneAccountDetailsSnapshot = await ReadAccountDetailsSnapshotAsync(account.Id, force, _accountDetailsCancellation.Token, force ? "手动刷新" : "自动刷新");
			AccountDetailRefreshState orAdd = _accountDetailRefreshStates.GetOrAdd(account.Id, (string _) => new AccountDetailRefreshState());
			if (!hearthstoneAccountDetailsSnapshot.Ready)
			{
				orAdd.ConsecutiveFailures = ((!hearthstoneAccountDetailsSnapshot.InGame) ? (orAdd.ConsecutiveFailures + 1) : 0);
				orAdd.NextAttemptAt = DateTimeOffset.Now + (hearthstoneAccountDetailsSnapshot.InGame ? AccountDetailsInGameRetryInterval : AccountDetailsNotReadyRetryInterval);
				if (IsSelectedAccountDetails(account.Id))
				{
					DisplaySelectedAccountDetailsCache();
					Form1 form = this;
					string text;
					if (hearthstoneAccountDetailsSnapshot.InGame)
					{
						text = "对局中 · 显示缓存";
					}
					else
					{
						text = (hearthstoneAccountDetailsSnapshot.LoggedIn ? "等待进入主界面" : "客户端未就绪");
					}
					form.SetAccountDetailsStatus(text, Color.FromArgb(128, 91, 48));
				}
				return;
			}
			AccountProgressSummary summary = _accountProgressCacheStore.Merge(account.Id, hearthstoneAccountDetailsSnapshot, DateTimeOffset.Now);
			UpdateAccountResourcesCell(account.Id, summary);
			orAdd.ConsecutiveFailures = 0;
			orAdd.LastSuccessAt = DateTimeOffset.Now;
			orAdd.NextAttemptAt = orAdd.LastSuccessAt + AccountDetailsAutomaticRefreshInterval;
			if (IsSelectedAccountDetails(account.Id))
			{
				UpdateAccountDetailsValues(summary);
				SetAccountDetailsStatus($"在线实时 · {hearthstoneAccountDetailsSnapshot.ElapsedMilliseconds} ms", Color.FromArgb(43, 126, 92));
			}
		}
		catch (OperationCanceledException) when (_accountDetailsCancellation.IsCancellationRequested)
		{
		}
		catch
		{
			AccountDetailRefreshState orAdd2 = _accountDetailRefreshStates.GetOrAdd(account.Id, (string _) => new AccountDetailRefreshState());
			orAdd2.ConsecutiveFailures++;
			orAdd2.NextAttemptAt = DateTimeOffset.Now + GetAccountDetailsFailureRetryInterval(orAdd2.ConsecutiveFailures);
			if (IsSelectedAccountDetails(account.Id))
			{
				DisplaySelectedAccountDetailsCache();
				SetAccountDetailsStatus("离线缓存", Color.FromArgb(82, 88, 98));
			}
		}
		finally
		{
			_accountDetailRefreshesInFlight.TryRemove(account.Id, out var _);
			if (IsSelectedAccountDetails(account.Id) && !accountDetailsRefreshButton.IsDisposed)
			{
				accountDetailsRefreshButton.Enabled = true;
			}
		}
	}

	private static TimeSpan GetAccountDetailsFailureRetryInterval(int consecutiveFailures)
	{
		return TimeSpan.FromSeconds(Math.Min(AccountDetailsMaximumFailureRetryInterval.TotalSeconds, AccountDetailsNotReadyRetryInterval.TotalSeconds * Math.Pow(2.0, Math.Clamp(consecutiveFailures - 1, 0, 3))));
	}

	private async Task<HearthstoneAccountDetailsSnapshot> ReadAccountDetailsSnapshotAsync(string accountId, bool allowInGame, CancellationToken cancellationToken, string timeoutDescription, bool preferVisibleConstructedRank = false)
	{
		SemaphoreSlim gate = _accountDetailReadGates.GetOrAdd(accountId, (string _) => new SemaphoreSlim(1, 1));
		using CancellationTokenSource readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		readTimeout.CancelAfter(TimeSpan.FromSeconds(10.0));
		bool entered = false;
		try
		{
			await gate.WaitAsync(readTimeout.Token);
			entered = true;
			return await new HearthstoneAccountDetailsClient(new UnityBridgeClient(GetPipeName(accountId))).ReadAsync(readTimeout.Token, allowInGame, preferVisibleConstructedRank);
		}
		catch (TimeoutException innerException)
		{
			throw new TimeoutException("账号数据" + timeoutDescription + "超时。", innerException);
		}
		catch (OperationCanceledException innerException2) when (!cancellationToken.IsCancellationRequested)
		{
			throw new TimeoutException("账号数据" + timeoutDescription + "等待或读取超时。", innerException2);
		}
		finally
		{
			if (entered)
			{
				gate.Release();
			}
		}
	}

	private async Task<string?> RefreshAccountDetailsAndEvaluateRunLimitsAsync(LoginCredential account, BotSettings runtimeSettings, string trigger, CancellationToken cancellationToken, Func<HearthstoneAccountDetailsSnapshot, CancellationToken, Task>? snapshotObserver = null)
	{
		HearthstoneAccountDetailsSnapshot snapshot = await ReadAccountDetailsSnapshotAsync(account.Id, allowInGame: false, cancellationToken, trigger);
		if (snapshot.Ready)
		{
			AccountProgressSummary summary = _accountProgressCacheStore.Merge(account.Id, snapshot, DateTimeOffset.Now);
			UpdateAccountResourcesCell(account.Id, summary);
		}
		if (snapshotObserver != null)
		{
			await snapshotObserver(snapshot, cancellationToken);
		}
		if (snapshot.InGame)
		{
			AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [{GetLogAccount(account)}] 运行限制检查（{trigger}）延后：" + "当前仍在对局中，将在本局结束后读取账号数据。");
			return null;
		}
		string text = await EvaluateGoldStudioSnapshotAsync(account, snapshot);
		if (text != null || GoldStudioItem(account) != null)
		{
			return text;
		}
		ConstructedFormat? constructedFormat = ((!IsConstructedMode(runtimeSettings)) ? ((ConstructedFormat?)null) : (ConstructedSettings.ParseFormat(runtimeSettings.ConstructedFormat) switch
		{
			ConstructedFormat.Standard => (ConstructedFormat?)ConstructedFormat.Standard, 
			ConstructedFormat.Wild => ConstructedFormat.Wild, 
			_ => null, 
		}));
		ConstructedFormat? constructedFormat2 = constructedFormat;
		AccountRunStopDecision accountRunStopDecision = AccountRunStopPolicy.Evaluate(runtimeSettings, snapshot, constructedFormat2);
		HearthstoneConstructedRankSnapshot hearthstoneConstructedRankSnapshot = constructedFormat2 switch
		{
			ConstructedFormat.Standard => snapshot.StandardRank, 
			ConstructedFormat.Wild => snapshot.WildRank, 
			_ => HearthstoneConstructedRankSnapshot.Unavailable(""), 
		};
		string value = (snapshot.RewardTracksReady ? $"{snapshot.CurrentLevel}级" : "等级未就绪");
		string value2 = (snapshot.GoldAvailable ? $"{snapshot.Gold}金" : "金币未就绪");
		string value3 = (snapshot.DustAvailable ? $"{snapshot.TotalDust}粉（可用{snapshot.SpendableDust}+多余{snapshot.MassDisenchantDust}）" : "粉尘未就绪");
		string value4;
		if (constructedFormat2.HasValue)
		{
			value4 = (hearthstoneConstructedRankSnapshot.Available ? hearthstoneConstructedRankSnapshot.DisplayName : "段位未就绪");
		}
		else
		{
			value4 = "非排名模式";
		}
		AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [{GetLogAccount(account)}] 运行限制检查（{trigger}）：{value} / {value2} / {value3} / {value4}；" + (accountRunStopDecision.ShouldStop ? ("命中停机条件：" + accountRunStopDecision.Reason) : "未达到停机条件。"));
		return accountRunStopDecision.ShouldStop ? accountRunStopDecision.Reason : null;
	}

	private bool IsAccountDetailsAutomaticRefreshBlocked(string accountId)
	{
		if (TryGetBotSession(accountId, out BotAccountSession session))
		{
			Task task = session.Task;
			if (task != null && !task.IsCompleted)
			{
				return session.Snapshot.IsActiveGameplay;
			}
		}
		return false;
	}

	private void AccountDetailsAccountComboBox_SelectedIndexChanged(object? sender, EventArgs e)
	{
		if (!_suppressAccountDetailsSelection)
		{
			_accountDetailsQuestSignature = "";
			if (accountDetailsAccountComboBox.SelectedItem is AccountDetailsAccountItem accountDetailsAccountItem)
			{
				_accountProgressCacheStore.SaveLastSelectedAccountId(accountDetailsAccountItem.AccountId);
			}
			DisplaySelectedAccountDetailsCache();
			QueueSelectedAccountDetailsRefresh(force: true);
		}
	}

	private async void AccountDetailsRefreshButton_Click(object? sender, EventArgs e)
	{
		LoginCredential selectedAccountDetails = GetSelectedAccountDetails();
		if (selectedAccountDetails != null)
		{
			await RefreshAccountDetailsAsync(selectedAccountDetails, force: true);
		}
	}

	private void QueueSelectedAccountDetailsRefresh(bool force)
	{
		LoginCredential selectedAccountDetails = GetSelectedAccountDetails();
		if (selectedAccountDetails != null && _accountDetailsRuntimeEnabled)
		{
			RefreshAccountDetailsAsync(selectedAccountDetails, force);
		}
	}

	private LoginCredential? GetSelectedAccountDetails()
	{
		string selectedAccountDetailsId = GetSelectedAccountDetailsId();
		if (selectedAccountDetailsId == null || !_accountCache.TryGetValue(selectedAccountDetailsId, out LoginCredential value))
		{
			return null;
		}
		return value;
	}

	private async Task ResetAccountExperienceAverageAsync(string? accountId)
	{
		if (string.IsNullOrWhiteSpace(accountId) || !_accountCache.ContainsKey(accountId))
		{
			return;
		}
		AccountProgressSummary accountProgressSummary = await Task.Run(() => _accountProgressCacheStore.ResetExperienceAverage(accountId, DateTimeOffset.Now));
		if (!(accountProgressSummary == null) && !IsDisposed && !Disposing)
		{
			UpdateAccountResourcesCell(accountId, accountProgressSummary);
			if (IsSelectedAccountDetails(accountId))
			{
				UpdateAccountDetailsValues(accountProgressSummary);
			}
			SendBaiState(force: true);
		}
	}

	private string? GetSelectedAccountDetailsId()
	{
		return (accountDetailsAccountComboBox.SelectedItem as AccountDetailsAccountItem)?.AccountId;
	}

	private bool IsSelectedAccountDetails(string accountId)
	{
		return string.Equals(GetSelectedAccountDetailsId(), accountId, StringComparison.Ordinal);
	}

	private void DisplaySelectedAccountDetailsCache()
	{
		string selectedAccountDetailsId = GetSelectedAccountDetailsId();
		AccountProgressSummary accountProgressSummary = ((selectedAccountDetailsId == null) ? null : _accountProgressCacheStore.Load(selectedAccountDetailsId, DateTimeOffset.Now));
		UpdateAccountDetailsValues(accountProgressSummary);
		if (selectedAccountDetailsId == null)
		{
			SetAccountDetailsStatus("未选择账号", Color.FromArgb(82, 88, 98));
		}
		else if (_connectedClientAccountIds.Contains(selectedAccountDetailsId))
		{
			SetAccountDetailsStatus("在线 · 等待刷新", Color.FromArgb(58, 107, 148));
		}
		else
		{
			SetAccountDetailsStatus((accountProgressSummary == null) ? "暂无缓存" : "离线缓存", Color.FromArgb(82, 88, 98));
		}
	}

	private void UpdateBattleTagPulse()
	{
		if (accountDetailsBattleTagLabel != null && !IsDisposed && !Disposing)
		{
			System.Windows.Forms.Timer battleTagPulseTimer = _battleTagPulseTimer;
			int enabled;
			if (Visible && tabControl.SelectedTab == accountDetailsTab)
			{
				object tag = accountDetailsBattleTagLabel.Tag;
				enabled = ((tag is bool && (bool)tag) ? 1 : 0);
			}
			else
			{
				enabled = 0;
			}
			battleTagPulseTimer.Enabled = (byte)enabled != 0;
			if (!_battleTagPulseTimer.Enabled)
			{
				accountDetailsBattleTagLabel.ForeColor = Color.FromArgb(37, 99, 235);
			}
		}
	}

	private string TrackExpiryText(AccountProgressSummary? summary)
	{
		DateOnly value = DateOnly.FromDateTime(DateTime.Today);
		DateOnly? dateOnly = summary?.TrackEndDate;
		if (!dateOnly.HasValue)
		{
			goto IL_007f;
		}
		if (dateOnly < value)
		{
			LocalRuntimeSession? localSession = _localSession;
			if ((object)localSession != null && localSession.RewardTrackEndDate >= value)
			{
				goto IL_007f;
			}
		}
		goto IL_00ab;
		IL_007f:
		dateOnly = _localSession?.RewardTrackEndDate ?? dateOnly;
		goto IL_00ab;
		IL_00ab:
		if (dateOnly.HasValue)
		{
			DateOnly valueOrDefault = dateOnly.GetValueOrDefault();
			int value2 = Math.Max(0, valueOrDefault.DayNumber - value.DayNumber);
			return $"通行证到期 · {valueOrDefault:yyyy-MM-dd}（{value2}天）";
		}
		return "通行证到期 · 待更新";
	}

	private void UpdateAccountDetailsValues(AccountProgressSummary? summary)
	{
		ShowCollection(GetSelectedAccountDetailsId());
		_trackEndLabel.Text = TrackExpiryText(summary);
		accountDetailsBattleTagLabel.Text = (string.IsNullOrWhiteSpace(summary?.BattleTag) ? "战网昵称 · 尚未读取" : summary.BattleTag);
		accountDetailsBattleTagLabel.Tag = !string.IsNullOrWhiteSpace(summary?.BattleTag);
		UpdateBattleTagPulse();
		if (summary == null)
		{
			Label[] array = new Label[11]
			{
				accountDetailsLevelValueLabel, accountDetailsEarnedExperienceValueLabel, accountDetailsMaximumExperienceValueLabel, accountDetailsGoldValueLabel, accountDetailsCurrentRuntimeValueLabel, accountDetailsAverageRuntimeValueLabel, accountDetailsAverageExperienceValueLabel, accountDetailsEstimateValueLabel, accountDetailsStandardRankValueLabel, accountDetailsWildRankValueLabel,
				accountDetailsBattlegroundsRatingValueLabel
			};
			for (int i = 0; i < array.Length; i++)
			{
				array[i].Text = "--";
			}
			accountDetailsLevelHintLabel.Text = "等待通行证数据";
			accountDetailsRemainingExperienceLabel.Text = "还差 --";
			accountDetailsProgressTextLabel.Text = "满级进度 · -";
			accountDetailsTodayExperienceValueLabel.Text = "经验 --";
			accountDetailsTodayGoldValueLabel.Text = "金币 --";
			accountDetailsTodayHintLabel.Text = "本机按账号累计";
			accountDetailsGoldHintLabel.Text = "等待金币数据";
			accountDetailsCurrentRuntimeHintLabel.Text = "每天 0 点重新累计";
			accountDetailsAverageRuntimeHintLabel.Text = "只统计截至昨天的完整自然日";
			accountDetailsAverageExperienceHintLabel.Text = "只统计截至昨天的完整自然日";
			accountDetailsEstimateHintLabel.Text = "需要截至昨天的日均经验";
			ResetAccountRankPresentation(accountDetailsStandardRankValueLabel, accountDetailsStandardRankHintLabel);
			ResetAccountRankPresentation(accountDetailsWildRankValueLabel, accountDetailsWildRankHintLabel);
			ResetAccountRankPresentation(accountDetailsBattlegroundsRatingValueLabel, accountDetailsBattlegroundsRatingHintLabel);
			accountDetailsUpdatedAtLabel.Text = "最后更新 · -";
			_accountDetailsProgressRatio = 0.0;
			UpdateAccountDetailsProgressFill();
			UpdateAccountDetailsQuestRows(null);
			return;
		}
		accountDetailsLevelValueLabel.Text = $"{summary.CurrentLevel} 级";
		accountDetailsLevelHintLabel.Text = ((summary.NextLevelExperience > 0) ? ("本级 " + FormatAccountDetailNumber(summary.CurrentLevelExperience) + " / " + FormatAccountDetailNumber(summary.NextLevelExperience)) : $"等级上限 {summary.LevelHardCap} 级");
		accountDetailsEarnedExperienceValueLabel.Text = FormatAccountDetailNumber(summary.TotalExperience);
		accountDetailsMaximumExperienceValueLabel.Text = FormatAccountDetailNumber(summary.MaximumExperience);
		long value = Math.Max(0L, summary.MaximumExperience - summary.TotalExperience);
		accountDetailsRemainingExperienceLabel.Text = "还差 " + FormatAccountDetailNumber(value);
		accountDetailsTodayExperienceValueLabel.Text = "经验 +" + FormatAccountDetailNumber(summary.TodayExperienceGained);
		accountDetailsTodayGoldValueLabel.Text = "金币 +" + FormatAccountDetailNumber(summary.TodayGoldGained);
		accountDetailsTodayHintLabel.Text = $"本地登记 · {summary.ActiveDate:yyyy-MM-dd} · 只累计正向增量";
		accountDetailsGoldValueLabel.Text = FormatAccountDetailNumber(summary.Gold);
		accountDetailsGoldHintLabel.Text = "炉石账户金币余额";
		UpdateConstructedRankPresentation(accountDetailsStandardRankValueLabel, accountDetailsStandardRankHintLabel, summary.StandardRank);
		UpdateConstructedRankPresentation(accountDetailsWildRankValueLabel, accountDetailsWildRankHintLabel, summary.WildRank);
		UpdateBattlegroundsRatingPresentation(summary);
		string selectedAccountDetailsId = GetSelectedAccountDetailsId();
		accountDetailsCurrentRuntimeValueLabel.Text = FormatAccountDetailDuration(TimeSpan.FromSeconds(summary.TodayRuntimeSeconds));
		if (selectedAccountDetailsId != null && TryGetBotSession(selectedAccountDetailsId, out BotAccountSession session))
		{
			Task task = session.Task;
			if (task != null && !task.IsCompleted)
			{
				accountDetailsCurrentRuntimeHintLabel.Text = "今日累计 · 本次已运行 " + FormatAccountDetailDuration(DateTimeOffset.Now - session.StartedAt);
				goto IL_0477;
			}
		}
		accountDetailsCurrentRuntimeHintLabel.Text = "今日累计 · 每天 0 点重新开始";
		goto IL_0477;
		IL_0477:
		accountDetailsAverageRuntimeValueLabel.Text = ((summary.AverageDailyRuntimeSeconds > 0.0) ? FormatAccountDetailDuration(TimeSpan.FromSeconds(summary.AverageDailyRuntimeSeconds)) : "暂无数据");
		accountDetailsAverageRuntimeHintLabel.Text = $"截至昨日 · 按 {summary.TrackedDayCount} 个完整登记日计算";
		accountDetailsAverageExperienceValueLabel.Text = ((summary.AverageDailyExperience > 0.0) ? FormatAccountDetailNumber((long)Math.Round(summary.AverageDailyExperience)) : "暂无数据");
		accountDetailsAverageExperienceHintLabel.Text = $"截至昨日 · 按 {summary.ExperienceTrackedDayCount} 个登记日计算";
		long? num = AccountProgressCacheStore.EstimateDaysToMaximum(summary);
		if (num == 0)
		{
			accountDetailsEstimateValueLabel.Text = "已达满级";
			accountDetailsEstimateHintLabel.Text = "当前经验已达到等级上限";
		}
		else if (num.HasValue)
		{
			accountDetailsEstimateValueLabel.Text = "约 " + FormatAccountDetailNumber(num.Value) + " 天";
			accountDetailsEstimateHintLabel.Text = "按截至昨日的日均 " + FormatAccountDetailNumber((long)Math.Round(summary.AverageDailyExperience)) + " 经验计算";
		}
		else
		{
			accountDetailsEstimateValueLabel.Text = "暂无法预计";
			accountDetailsEstimateHintLabel.Text = "完成一个有经验记录的自然日后计算";
		}
		_accountDetailsProgressRatio = ((summary.MaximumExperience > 0) ? Math.Clamp((double)summary.TotalExperience / (double)summary.MaximumExperience, 0.0, 1.0) : 0.0);
		accountDetailsProgressTextLabel.Text = $"满级进度 · {_accountDetailsProgressRatio:P1}";
		accountDetailsUpdatedAtLabel.Text = ((summary.LastOnlineAt == default(DateTimeOffset)) ? "最后更新 · -" : $"最后更新 · {summary.LastOnlineAt.ToLocalTime():MM-dd HH:mm:ss}");
		UpdateAccountDetailsProgressFill();
		UpdateAccountDetailsQuestRows(summary);
	}

	private static void ResetAccountRankPresentation(Label valueLabel, Label hintLabel)
	{
		valueLabel.Text = "--";
		valueLabel.ForeColor = PrimaryTextColor;
		valueLabel.Font = new Font("Microsoft YaHei UI", 15f, FontStyle.Bold);
		hintLabel.Text = "等待读取";
	}

	private static void UpdateConstructedRankPresentation(Label valueLabel, Label hintLabel, HearthstoneConstructedRankSnapshot rank)
	{
		if (!rank.Available)
		{
			ResetAccountRankPresentation(valueLabel, hintLabel);
			hintLabel.Text = (string.IsNullOrWhiteSpace(rank.Error) ? "暂无天梯数据" : rank.Error);
			return;
		}
		Label label = valueLabel;
		string text;
		if (rank.IsLegend)
		{
			text = ((rank.LegendRank > 0) ? $"传说 {rank.LegendRank:N0} 名" : "传说");
		}
		else if (string.IsNullOrWhiteSpace(rank.DisplayName))
		{
			text = (string.IsNullOrWhiteSpace(rank.RankName) ? "未定级" : rank.RankName);
		}
		else
		{
			text = rank.DisplayName;
		}
		label.Text = text;
		(Color Color, FontStyle Style) constructedRankStyle = GetConstructedRankStyle(rank);
		Color item = constructedRankStyle.Color;
		FontStyle item2 = constructedRankStyle.Style;
		valueLabel.ForeColor = item;
		valueLabel.Font = new Font("Microsoft YaHei UI", 15f, item2);
		hintLabel.Text = (rank.IsLegend ? "实时传说排名" : "实时天梯段位");
	}

	private static (Color Color, FontStyle Style) GetConstructedRankStyle(HearthstoneConstructedRankSnapshot rank)
	{
		if (rank.IsLegend)
		{
			return (Color: Color.FromArgb(180, 118, 8), Style: FontStyle.Bold);
		}
		string text = rank.RankName + " " + rank.DisplayName;
		if (text.Contains("钻石", StringComparison.OrdinalIgnoreCase) || text.Contains("Diamond", StringComparison.OrdinalIgnoreCase))
		{
			return (Color: Color.FromArgb(30, 64, 175), Style: FontStyle.Bold);
		}
		if (text.Contains("白金", StringComparison.OrdinalIgnoreCase) || text.Contains("Platinum", StringComparison.OrdinalIgnoreCase))
		{
			return (Color: Color.FromArgb(14, 116, 144), Style: FontStyle.Bold);
		}
		if (text.Contains("黄金", StringComparison.OrdinalIgnoreCase) || text.Contains("Gold", StringComparison.OrdinalIgnoreCase))
		{
			return (Color: Color.FromArgb(180, 118, 8), Style: FontStyle.Bold);
		}
		if (text.Contains("白银", StringComparison.OrdinalIgnoreCase) || text.Contains("Silver", StringComparison.OrdinalIgnoreCase))
		{
			return (Color: Color.FromArgb(71, 85, 105), Style: FontStyle.Bold);
		}
		return (Color: Color.FromArgb(146, 64, 14), Style: FontStyle.Regular);
	}

	private void UpdateBattlegroundsRatingPresentation(AccountProgressSummary summary)
	{
		if (!summary.BattlegroundsRatingAvailable)
		{
			ResetAccountRankPresentation(accountDetailsBattlegroundsRatingValueLabel, accountDetailsBattlegroundsRatingHintLabel);
			accountDetailsBattlegroundsRatingHintLabel.Text = "暂无战棋分数";
			return;
		}
		int num = Math.Max(0, summary.BattlegroundsRating);
		accountDetailsBattlegroundsRatingValueLabel.Text = num.ToString("N0", CultureInfo.InvariantCulture);
		int num2 = Math.Clamp((num - 5000) / 1000, 0, 6);
		Color[] array = new Color[7]
		{
			Color.FromArgb(180, 83, 9),
			Color.FromArgb(161, 74, 8),
			Color.FromArgb(146, 64, 14),
			Color.FromArgb(133, 56, 13),
			Color.FromArgb(120, 53, 15),
			Color.FromArgb(101, 45, 13),
			Color.FromArgb(69, 26, 3)
		};
		accountDetailsBattlegroundsRatingValueLabel.ForeColor = ((num < 5000) ? Color.FromArgb(107, 114, 128) : array[num2]);
		accountDetailsBattlegroundsRatingValueLabel.Font = new Font("Microsoft YaHei UI", 15f, (num >= 5000) ? FontStyle.Bold : FontStyle.Regular);
		accountDetailsBattlegroundsRatingHintLabel.Text = ((num < 5000) ? "5000 分起进入高分段配色" : $"{5000 + num2 * 1000:N0} 分档 · 每 1000 分加深");
	}

	private void UpdateAccountDetailsQuestRows(AccountProgressSummary? summary)
	{
		string text = ((summary == null) ? "none" : (string.Join('|', summary.Quests.Select((AccountQuestProgress quest) => $"{quest.QuestId}:{quest.Progress}:{quest.Quota}:{quest.RewardTrackExperience}")) + $"@{summary.QuestsLastUpdatedAt:O}"));
		if (string.Equals(_accountDetailsQuestSignature, text, StringComparison.Ordinal))
		{
			return;
		}
		_accountDetailsQuestSignature = text;
		accountDetailsQuestListPanel.SuspendLayout();
		try
		{
			accountDetailsQuestListPanel.Controls.Clear();
			if (summary == null || summary.QuestsLastUpdatedAt == default(DateTimeOffset))
			{
				accountDetailsQuestTitleLabel.Text = "未完成任务 · --";
				accountDetailsQuestUpdatedAtLabel.Text = "任务更新 · -";
				accountDetailsQuestListPanel.Controls.Add(CreateAccountQuestPlaceholder("等待进入炉石主界面读取任务"));
				return;
			}
			accountDetailsQuestTitleLabel.Text = $"未完成任务 · {summary.Quests.Count}";
			accountDetailsQuestUpdatedAtLabel.Text = $"任务更新 · {summary.QuestsLastUpdatedAt.ToLocalTime():MM-dd HH:mm:ss}";
			if (summary.Quests.Count == 0)
			{
				accountDetailsQuestListPanel.Controls.Add(CreateAccountQuestPlaceholder("当前任务已全部完成"));
				return;
			}
			foreach (AccountQuestProgress quest in summary.Quests)
			{
				accountDetailsQuestListPanel.Controls.Add(CreateAccountQuestRow(quest));
			}
		}
		finally
		{
			accountDetailsQuestListPanel.ResumeLayout();
			ResizeAccountDetailsQuestRows();
		}
	}

	private Control CreateAccountQuestRow(AccountQuestProgress quest)
	{
		Panel panel = new Panel
		{
			Name = "AccountQuestRow",
			Height = 44,
			BackColor = Color.White,
			BorderStyle = BorderStyle.FixedSingle,
			Margin = new Padding(0, 0, 5, 4),
			Padding = new Padding(7, 4, 7, 4)
		};
		TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			ColumnCount = 3,
			RowCount = 2
		};
		tableLayoutPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 52f));
		tableLayoutPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		tableLayoutPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 102f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 20f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 16f));
		string text;
		if (quest.IsChainQuest)
		{
			text = "任务链";
		}
		else if (string.Equals(quest.PoolType, "WEEKLY", StringComparison.OrdinalIgnoreCase))
		{
			text = "每周";
		}
		else
		{
			text = (string.Equals(quest.PoolType, "DAILY", StringComparison.OrdinalIgnoreCase) ? "每日" : "任务");
		}
		Label control = new Label
		{
			Dock = DockStyle.Fill,
			BackColor = (quest.IsChainQuest ? Color.FromArgb(92, 70, 155) : Color.FromArgb(46, 99, 139)),
			ForeColor = Color.White,
			Font = new Font("Microsoft YaHei UI", 7.5f, FontStyle.Bold),
			Margin = new Padding(0, 1, 7, 1),
			Text = text,
			TextAlign = ContentAlignment.MiddleCenter
		};
		tableLayoutPanel.SetRowSpan(control, 2);
		tableLayoutPanel.Controls.Add(control, 0, 0);
		string text2 = (string.IsNullOrWhiteSpace(quest.Name) ? quest.Description : quest.Name);
		string text3 = ((string.IsNullOrWhiteSpace(quest.Name) || string.IsNullOrWhiteSpace(quest.Description)) ? $"任务 ID {quest.QuestId}" : quest.Description);
		tableLayoutPanel.Controls.Add(new Label
		{
			Dock = DockStyle.Fill,
			ForeColor = PrimaryTextColor,
			Font = new Font("Microsoft YaHei UI", 8f, FontStyle.Bold),
			Text = text2,
			AutoEllipsis = true,
			TextAlign = ContentAlignment.MiddleLeft,
			Margin = new Padding(0)
		}, 1, 0);
		tableLayoutPanel.Controls.Add(new Label
		{
			Dock = DockStyle.Fill,
			ForeColor = MutedTextColor,
			Font = new Font("Microsoft YaHei UI", 7f),
			Text = text3,
			AutoEllipsis = true,
			TextAlign = ContentAlignment.MiddleLeft,
			Margin = new Padding(0)
		}, 1, 1);
		string text4 = ((quest.Quota > 0) ? (FormatAccountDetailNumber(quest.Progress) + "/" + FormatAccountDetailNumber(quest.Quota)) : FormatAccountDetailNumber(quest.Progress));
		if (quest.RewardTrackExperience > 0)
		{
			text4 += $" · {quest.RewardTrackExperience:N0} XP";
		}
		tableLayoutPanel.Controls.Add(new Label
		{
			Dock = DockStyle.Fill,
			ForeColor = PrimaryTextColor,
			Font = new Font("Microsoft YaHei UI", 7.25f, FontStyle.Bold),
			Text = text4,
			TextAlign = ContentAlignment.MiddleRight,
			Margin = new Padding(0)
		}, 2, 0);
		Panel panel2 = new Panel
		{
			Dock = DockStyle.Fill,
			Margin = new Padding(4, 4, 0, 4),
			BackColor = BorderColor
		};
		Panel value = new Panel
		{
			Dock = DockStyle.Left,
			BackColor = Color.FromArgb(60, 181, 139),
			Width = ((quest.Quota > 0) ? ((int)Math.Round(98.0 * Math.Clamp((double)quest.Progress / (double)quest.Quota, 0.0, 1.0))) : 0)
		};
		panel2.Controls.Add(value);
		tableLayoutPanel.Controls.Add(panel2, 2, 1);
		panel.Controls.Add(tableLayoutPanel);
		return panel;
	}

	private Control CreateAccountQuestPlaceholder(string text)
	{
		return new Label
		{
			Name = "AccountQuestPlaceholder",
			Height = 54,
			ForeColor = MutedTextColor,
			Font = new Font("Microsoft YaHei UI", 9f),
			Text = text,
			TextAlign = ContentAlignment.MiddleCenter,
			Margin = new Padding(0)
		};
	}

	private void ResizeAccountDetailsQuestRows()
	{
		if (accountDetailsQuestListPanel == null || accountDetailsQuestListPanel.IsDisposed)
		{
			return;
		}
		int num = Math.Max(100, accountDetailsQuestListPanel.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 2);
		int num2 = ((num >= 620) ? Math.Max(280, (num - 12) / 2) : num);
		foreach (Control control in accountDetailsQuestListPanel.Controls)
		{
			control.Width = (string.Equals(control.Name, "AccountQuestRow", StringComparison.Ordinal) ? num2 : num);
		}
	}

	private void SetAccountDetailsStatus(string text, Color backColor)
	{
		if (!accountDetailsStatusLabel.IsDisposed)
		{
			accountDetailsStatusLabel.Text = text;
			accountDetailsStatusLabel.BackColor = backColor;
		}
	}

	private void UpdateAccountDetailsProgressFill()
	{
		if (accountDetailsProgressTrackPanel != null && !accountDetailsProgressTrackPanel.IsDisposed && accountDetailsProgressFillPanel != null && !accountDetailsProgressFillPanel.IsDisposed)
		{
			accountDetailsProgressFillPanel.Width = (int)Math.Round((double)accountDetailsProgressTrackPanel.ClientSize.Width * _accountDetailsProgressRatio);
		}
	}

	private static string FormatAccountDetailNumber(long value)
	{
		return value.ToString("N0", CultureInfo.CurrentCulture);
	}

	private static string FormatAccountDetailDuration(TimeSpan duration)
	{
		if (duration < TimeSpan.Zero)
		{
			duration = TimeSpan.Zero;
		}
		if (!(duration.TotalDays >= 1.0))
		{
			return duration.ToString("hh\\:mm\\:ss", CultureInfo.InvariantCulture);
		}
		return $"{(int)duration.TotalDays}天 {duration:hh\\:mm}";
	}

	private static bool IsExpiredAccount(LoginCredential account)
	{
		if (account.AccountExpiresAtUtcTicks > 0)
		{
			return account.AccountExpiresAtUtcTicks <= DateTime.UtcNow.Ticks;
		}
		return false;
	}

	private void UpdateAccountCountAndSequence()
	{
		if (accountGridView == null || _updatingAccountSequence)
		{
			return;
		}
		_updatingAccountSequence = true;
		try
		{
			DataGridViewRow[] array = (from DataGridViewRow r in accountGridView.Rows
				where !r.IsNewRow
				select r).ToArray();
			if (_accountCountLabel != null)
			{
				_accountCountLabel.Text = $"当前设备共添加 {array.Length} 个账号";
			}
			for (int num = 0; num < array.Length; num++)
			{
				array[num].Cells["Sequence"].Value = num + 1;
			}
		}
		finally
		{
			_updatingAccountSequence = false;
		}
	}

	private void BeginAccountNameEdit(object? sender, DataGridViewCellCancelEventArgs e)
	{
		if (e.RowIndex >= 0 && !(accountGridView.Columns[e.ColumnIndex].Name != "Account"))
		{
			DataGridViewRow dataGridViewRow = accountGridView.Rows[e.RowIndex];
			if (dataGridViewRow.Cells["Id"].Value is string key && _accountCache.TryGetValue(key, out LoginCredential value))
			{
				dataGridViewRow.Cells["Account"].Value = value.Account;
			}
		}
	}

	private async void EndAccountNameEdit(object? sender, DataGridViewCellEventArgs e)
	{
		if (_suppressAccountGridSave || e.RowIndex < 0 || accountGridView.Columns[e.ColumnIndex].Name != "Account")
		{
			return;
		}
		DataGridViewRow row = accountGridView.Rows[e.RowIndex];
		object value = row.Cells["Id"].Value;
		if (!(value is string id) || !_accountCache.TryGetValue(id, out LoginCredential original))
		{
			return;
		}
		try
		{
			string text = row.Cells["Account"].Value?.ToString()?.Trim() ?? "";
			if (text == original.Account)
			{
				row.Cells["Account"].Value = GetAccountDisplayName(original);
				return;
			}
			LoginCredential loginCredential = LoginCredentialStore.RenameAccount(id, text);
			_accountCache[id] = loginCredential;
			row.Cells["Account"].Value = GetAccountDisplayName(loginCredential);
			RefreshRuntimeSettingsAccountOptions(_accountCache.Values.ToArray());
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 账号名称已保存为 {GetLogAccount(loginCredential)}。");
			if (_studioSyncClient.Enabled)
			{
				await _studioSyncClient.ForceSyncAsync();
				AppendLog($"[{DateTime.Now:HH:mm:ss}] 账号名称已请求同步；断线时会在重新连接后自动同步。");
			}
		}
		catch (Exception ex)
		{
			LoginCredential account = LoginCredentialStore.LoadById(id) ?? original;
			row.Cells["Account"].Value = GetAccountDisplayName(account);
			MessageBox.Show(this, ex.Message, "修改账号名称", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
		}
	}

	private Task SaveAutomaticConstructedDeckAsync(string accountId, ConstructedFormat format, string deck, CancellationToken token)
	{
		TaskCompletionSource done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		RunOnUi(() =>
		{
			try
			{
				token.ThrowIfCancellationRequested();
				LoginCredential loginCredential = LoginCredentialStore.LoadById(accountId) ?? throw new InvalidOperationException("账号已移除。");
				if (loginCredential.NewcomerTutorialEnabled || !string.IsNullOrWhiteSpace(loginCredential.GoldStudioMetadata))
				{
					throw new InvalidOperationException("该账号由新手教程或金币号工作室准备卡组，已取消普通账号自动选卡组。");
				}
				TimeSpan timeOfDay = DateTime.Now.TimeOfDay;
				LoginCredential effectiveProfile = LoginCredentialStore.GetEffectiveProfile(loginCredential, timeOfDay);
				if (!string.IsNullOrWhiteSpace(effectiveProfile.ConstructedDeckName) || effectiveProfile.ConstructedDeckIndex >= 0)
				{
					throw new InvalidOperationException("卡组已由用户修改，请按最新配置重新开始。");
				}
				if (ConstructedSettings.ParseFormat(effectiveProfile.ConstructedFormat) != format)
				{
					throw new InvalidOperationException("传统模式已修改，请按最新配置重新开始。");
				}
				loginCredential.ConstructedDeckName = deck;
				loginCredential.ConstructedDeckIndex = -1;
				LoginCredentialStore.SynchronizeEditedProfile(effectiveProfile, loginCredential, timeOfDay);
				LoginCredentialStore.Save(loginCredential);
				_accountCache[accountId] = loginCredential;
				if (TryGetBotSession(accountId, out BotAccountSession session))
				{
					session.RuntimeProfileKey = AccountRuntimeProfileKey(loginCredential);
					session.ScheduleProfileKey = BuildAccountScheduleProfileKey(loginCredential, LoginCredentialStore.GetActiveSchedulePeriod(loginCredential, timeOfDay), LoadSettings());
					ConstructedSettings runningConstructedProfile = session.RunningConstructedProfile;
					if ((object)runningConstructedProfile != null)
					{
						session.RunningConstructedProfile = runningConstructedProfile with
						{
							Format = format,
							DeckName = deck,
							DeckIndex = null
						};
					}
				}
				RefreshAccountUi(accountId);
				AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(loginCredential)} 自动选中 {FormatConstructedLabel(format)} 套牌：{deck}。");
				done.TrySetResult();
			}
			catch (Exception exception)
			{
				done.TrySetException(exception);
			}
		});
		return done.Task.WaitAsync(token);
	}

	private async Task<ApprenticeGraduationResult> CheckApprenticeGraduationAsync(LoginCredential account, ApprenticeGraduationCoordinator coordinator, CancellationToken ct)
	{
		if (!string.IsNullOrWhiteSpace(account.GoldStudioMetadata) && !GoldStudioDecksAuthorized(account))
		{
			return ApprenticeGraduationResult.Pending("等待金币号工作室在线授权和账号分配恢复");
		}
		ApprenticeGraduationResult result = await coordinator.CheckAsync((string message) =>
		{
			AppendLogThreadSafe("[" + GetLogAccount(account) + "] " + message);
		}, ct);
		if (result.RestartRequired && TryGetBotSession(account.Id, out BotAccountSession session))
		{
			Task task = session.Task;
			if (task != null && !task.IsCompleted)
			{
				RunOnUi(() =>
				{
					TryRequestImmediateClientRecovery(account.Id, session, result.Reason);
				});
			}
		}
		return result;
	}

	private async Task<NewcomerEligibilityProbeResult> EnsureApprenticeEligibilityAsync(LoginCredential account, UnityBridgeClient client, CancellationToken ct)
	{
		ApprenticeGraduationCoordinator coordinator = new ApprenticeGraduationCoordinator(client);
		MainMenuStartupCoordinator startup = new MainMenuStartupCoordinator(client);
		StartupConnectionGuard connection = new StartupConnectionGuard(client);
		HearthstoneConstructedNavigator settlement = null;
		ManagedClientIdentity startupClient = ManagedClientIdentity.Capture(_managedProcessIds.GetValueOrDefault(account.Id));
		DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(90.0);
		string reason = "等待学徒状态加载";
		bool restartedAfterSkip = false;
		bool waitingForGameExit = false;
		while (DateTimeOffset.UtcNow < deadline)
		{
			ct.ThrowIfCancellationRequested();
			EnsureGoldStudioRecoveryReady(account);
			switch (await connection.CheckAsync(ct))
			{
			case StartupConnectionStatus.RestartRequired:
				throw new StartupClientRecoveryException(startupClient);
			case StartupConnectionStatus.Reconnecting:
				SetAccountRowStatus(account.Id, "启动检查：等待客户端原生重连");
				await Task.Delay(TimeSpan.FromSeconds(2.0), ct);
				continue;
			}
			ApprenticeGraduationResult apprenticeGraduationResult = await CheckApprenticeGraduationAsync(account, coordinator, ct);
			reason = apprenticeGraduationResult.Reason;
			waitingForGameExit = apprenticeGraduationResult.WaitingForGameExit;
			if (apprenticeGraduationResult.RestartRequired)
			{
				if (restartedAfterSkip)
				{
					return new NewcomerEligibilityProbeResult(account, Ready: false);
				}
				restartedAfterSkip = true;
				ManagedClientIdentity identity = ManagedClientIdentity.Capture(_managedProcessIds.GetValueOrDefault(account.Id));
				StopWatchdog(account.Id);
				await StopClientForRecoveryIdentityAsync(account, identity);
				if (!(await EnsureClientForAccountAsync(account, ct, stopUnauthenticatedClientOnFailure: true)))
				{
					return new NewcomerEligibilityProbeResult(account, Ready: false);
				}
				client = new UnityBridgeClient(GetPipeName(account.Id))
				{
					FailOnDuplicateLogin = true
				};
				coordinator = new ApprenticeGraduationCoordinator(client);
				startup = new MainMenuStartupCoordinator(client);
				connection = new StartupConnectionGuard(client);
				settlement = null;
				startupClient = ManagedClientIdentity.Capture(_managedProcessIds.GetValueOrDefault(account.Id));
				deadline = DateTimeOffset.UtcNow.AddSeconds(90.0);
				continue;
			}
			if (apprenticeGraduationResult.ActiveGameplay && !apprenticeGraduationResult.ContinueTutorial)
			{
				return new NewcomerEligibilityProbeResult(account, Ready: true);
			}
			if (waitingForGameExit)
			{
				if (settlement == null)
				{
					settlement = new HearthstoneConstructedNavigator(client);
					settlement.Log += (string message) =>
					{
						AppendLogThreadSafe("[" + GetLogAccount(account) + "] " + message);
					};
					AppendLogThreadSafe("[" + GetLogAccount(account) + "] 启动检查发现旧对局尚未退出，正在处理结算页。");
					deadline = DateTimeOffset.UtcNow.AddSeconds(90.0);
				}
				using (CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
				{
					TimeSpan timeSpan = deadline - DateTimeOffset.UtcNow;
					if (timeSpan <= TimeSpan.Zero)
					{
						break;
					}
					timeout.CancelAfter(timeSpan);
					SetAccountRowStatus(account.Id, "等待旧对局结算关闭");
					try
					{
						await settlement.TryAdvanceTerminalSettlementAsync(new ConstructedSettings
						{
							AutoQueue = false
						}, timeout.Token);
						await Task.Delay(TimeSpan.FromSeconds(2.0), timeout.Token);
					}
					catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
					{
						goto end_IL_05c9;
					}
					continue;
					end_IL_05c9:;
				}
				break;
			}
			if (apprenticeGraduationResult.Completed || apprenticeGraduationResult.ContinueTutorial)
			{
				LoginCredential latest = LoginCredentialStore.LoadById(account.Id) ?? account;
				bool flag = !apprenticeGraduationResult.Completed;
				if (latest.NewcomerTutorialEnabled != flag)
				{
					latest.NewcomerTutorialEnabled = flag;
					LoginCredentialStore.Save(latest);
					RunOnUi(() =>
					{
						RefreshAccountUi(latest.Id);
					});
				}
				Form1 form = this;
				string logAccount = GetLogAccount(latest);
				string? text;
				if (apprenticeGraduationResult.ActiveGameplay)
				{
					text = apprenticeGraduationResult.Reason;
				}
				else
				{
					text = (apprenticeGraduationResult.Completed ? "服务器已确认学徒毕业、前置奖励和普通通行证交接完成，继续账号原脚本。" : "学徒或前置任务奖励尚未完成，继续新手流程，确认普通通行证和正常任务后恢复原脚本。");
				}
				form.AppendLogThreadSafe("[" + logAccount + "] " + text);
				return new NewcomerEligibilityProbeResult(latest, Ready: true);
			}
			if (IsMainlandHearthstoneRegion(account.Region))
			{
				await TryDismissStartScreenForNewcomerProbeAsync(client, account, ct);
			}
			await startup.TryHandleAsync(claimRewards: false, (string message) =>
			{
				AppendLogThreadSafe("[" + GetLogAccount(account) + "] " + message);
			}, ct);
			SetAccountRowStatus(account.Id, reason);
			await Task.Delay(TimeSpan.FromSeconds(2.0), ct);
		}
		ct.ThrowIfCancellationRequested();
		if (waitingForGameExit)
		{
			throw new StartupClientRecoveryException(startupClient, "启动检查等待旧对局结算退出超时");
		}
		AppendLogThreadSafe($"[{GetLogAccount(account)}] {reason}；本次等待学徒状态确认，不执行新手前置任务。");
		return new NewcomerEligibilityProbeResult(account, Ready: false);
	}

	private Control BuildArenaTicketBudgetSettings()
	{
		_arenaTicketGoldBudget = new TextBox
		{
			Name = "ArenaTicketGoldBudget",
			Width = 130,
			MaxLength = 19,
			PlaceholderText = "金额，留空全部"
		};
		_resetArenaTicketBudget = CreateButton("重设本账号额度", SecondaryButtonColor);
		_resetArenaTicketBudget.AutoSize = true;
		_resetArenaTicketBudget.Click += (object? _, EventArgs _) =>
		{
			ResetArenaTicketBudget();
		};
		_arenaTicketGoldBudget.Leave += (object? _, EventArgs _) =>
		{
			if (!_loadingSettingsIntoUi && TryReadArenaTicketGoldBudget(out var _))
			{
				SaveSettings(ReadSettingsFromUi());
			}
		};
		uiToolTip.SetToolTip(_arenaTicketGoldBudget, "留空购买全部；填写非负整数后，按本账号跨脚本和电脑重启累计限额购买（0表示不买）。修改金额只调整总上限，不清空累计。重新给额度时，选择单个账号、停止脚本，再点击“重设本账号额度”。保存后下次启动生效。");
		uiToolTip.SetToolTip(_resetArenaTicketBudget, "留空购买全部；填写非负整数后，按本账号跨脚本和电脑重启累计限额购买（0表示不买）。修改金额只调整总上限，不清空累计。重新给额度时，选择单个账号、停止脚本，再点击“重设本账号额度”。保存后下次启动生效。");
		return UiLayout.WrappingInline(spendAllGoldOnArenaTicketsCheckBox, _arenaTicketGoldBudget, _resetArenaTicketBudget);
	}

	private void LoadArenaTicketBudgetSettings(BotSettings settings)
	{
		_arenaTicketGoldBudget.Text = settings.ArenaTicketGoldBudget?.ToString(CultureInfo.InvariantCulture) ?? "";
		_resetArenaTicketBudget.Enabled = !string.IsNullOrWhiteSpace(_runtimeSettingsEditingAccountId);
	}

	private bool TryReadArenaTicketGoldBudget(out long? budget)
	{
		string text = _arenaTicketGoldBudget.Text.Trim();
		budget = null;
		if (text.Length == 0)
		{
			return true;
		}
		if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var result))
		{
			return false;
		}
		budget = result;
		return true;
	}

	private void ValidateArenaTicketGoldBudget()
	{
		if (!TryReadArenaTicketGoldBudget(out var _))
		{
			throw new ArgumentException("购票金额请填写非负整数，或留空购买全部。");
		}
	}

	private static string ArenaTicketBudgetOwner(LoginCredential account)
	{
		string tokenOwnerKey = LoginCredentialStore.GetTokenOwnerKey(account.Token);
		if (string.IsNullOrWhiteSpace(tokenOwnerKey))
		{
			throw new InvalidOperationException("无法确认购票额度的账号归属，请先绑定有效Token。");
		}
		return account.Region + ":" + tokenOwnerKey;
	}

	private static ArenaTicketBudget? CreateArenaTicketBudget(LoginCredential account, BotSettings settings)
	{
		if (settings.SpendAllGoldOnArenaTickets)
		{
			long? arenaTicketGoldBudget = settings.ArenaTicketGoldBudget;
			if (arenaTicketGoldBudget.HasValue)
			{
				return new ArenaTicketBudget(ArenaTicketBudgetOwner(account), arenaTicketGoldBudget.GetValueOrDefault());
			}
		}
		return null;
	}

	private void ResetArenaTicketBudget()
	{
		try
		{
			string text = _runtimeSettingsEditingAccountId ?? throw new InvalidOperationException("请先选择单个账号。");
			if (IsBotRunning(text) || _accountStarts.ContainsKey(text) || HasPendingAccountRecovery(text) || _concurrencyQueue.ContainsKey(text))
			{
				throw new InvalidOperationException("请先停止本账号脚本，再重设购票额度。");
			}
			ValidateArenaTicketGoldBudget();
			LoginCredential account = LoginCredentialStore.LoadById(text) ?? throw new InvalidOperationException("账号已移除。");
			SaveSettings(ReadSettingsFromUi());
			ArenaTicketBudget.ResetForAccount(ArenaTicketBudgetOwner(account));
			AppendLog("[" + GetLogAccount(account) + "] 购票累计已清零，下次启动按当前金额重新计算额度。");
		}
		catch (Exception ex)
		{
			MessageBox.Show(this, ex.Message, "重设购票额度", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
		}
	}

	private DialogResult ShowBaiDialog(Form dialog)
	{
		if (_useBaiUi)
		{
			BaiDialogTheme.Apply(dialog, false);
		}
		return dialog.ShowDialog(this);
	}

	private DialogResult ShowBaiDialog(CommonDialog dialog)
	{
		return dialog.ShowDialog(this);
	}

	private void InitializeBaiUi()
	{
		RegisterBaiControls();
		_baiCustomColumns = _accountGridColumnOrder.Length != 0;
		Text = RuntimeImageLauncher.WindowTitle;
		mainRootLayout.Visible = !_useBaiUi;
		if (_useBaiUi)
		{
			BackColor = Color.White;
		}
		_baiUiTimer.Tick += (object? _, EventArgs _) =>
		{
			if (!_baiInteractiveMove)
			{
				FlushUiLogQueue();
				SendBaiState();
			}
		};
		ResizeBegin += (object? _, EventArgs _) =>
		{
			_baiInteractiveMove = true;
		};
		ResizeEnd += (object? _, EventArgs _) =>
		{
			_baiInteractiveMove = false;
			FlushUiLogQueue();
			SendBaiState(force: true);
			RememberBaiWindowResize();
		};
		Resize += (object? _, EventArgs _) =>
		{
			if (_useBaiUi && WindowState != FormWindowState.Minimized && WindowState != _baiLastWindowState)
			{
				_baiLastWindowState = WindowState;
				SaveBaiWindowPlacementAsync();
			}
		};
		components.Add(_baiUiTimer);
		Shown += async (object? _, EventArgs _) =>
		{
			if (_useBaiUi)
			{
				await ShowNewUiAsync();
			}
			else
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] 旧版 UI 已就绪 · {BaiChannel.DisplayVersion}");
			}
		};
	}

	private async Task ShowNewUiAsync()
	{
		if (_baiView != null || IsDisposed || _shutdownCloseInProgress)
		{
			return;
		}
		CommitAndReleaseAccountGridEdit();
		_useBaiUi = true;
		_baiPage = "console";
		_baiLastState = "";
		_baiLogOpen = false;
		TaskCompletionSource ready = (_baiStartupReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
		try
		{
			WebView2 view = new WebView2
			{
				Dock = DockStyle.Fill,
				DefaultBackgroundColor = Color.White
			};
			_baiView = view;
			mainRootLayout.Visible = false;
			BackColor = Color.White;
			UpdateStyles();
			MinimumSize = new Size(560, 360);
			Rectangle workingArea = Screen.FromControl(this).WorkingArea;
			ClientSize = new Size(Math.Min(1320 * DeviceDpi / 96, Math.Max(560, workingArea.Width - 32)), Math.Min(760 * DeviceDpi / 96, Math.Max(360, workingArea.Height - 48)));
			RestoreBaiWindowPlacement();
			Controls.Add(view);
			view.BringToFront();
			_baiWindowPlacementReady = true;
			await BaiChannel.InitializeAsync(view, "index.html").WaitAsync(TimeSpan.FromSeconds(25.0));
			if (IsDisposed || Disposing || _shutdownCloseInProgress || _baiView != view)
			{
				return;
			}
			view.CoreWebView2.WebMessageReceived += (object? _, CoreWebView2WebMessageReceivedEventArgs e) =>
			{
				if (!IsDisposed && !Disposing && !_shutdownCloseInProgress && _baiView == view && BaiChannel.IsTrustedDocument(e.Source) && e.WebMessageAsJson.Length <= 32768)
				{
					string message = e.WebMessageAsJson;
					BeginInvoke(async () =>
					{
						if (_baiView == view)
						{
							await HandleBaiWebMessageAsync(message);
						}
					});
				}
			};
			view.CoreWebView2.NavigationCompleted += (object? _, CoreWebView2NavigationCompletedEventArgs e) =>
			{
				if (!e.IsSuccess)
				{
					ready.TrySetException(new InvalidOperationException($"新界面加载失败（{e.WebErrorStatus}）。"));
				}
			};
			view.CoreWebView2.ProcessFailed += (object? _, CoreWebView2ProcessFailedEventArgs e) =>
			{
				if (!IsDisposed && !Disposing && !_shutdownCloseInProgress && _baiView == view)
				{
					CoreWebView2ProcessFailedKind processFailedKind = e.ProcessFailedKind;
					if ((uint)processFailedKind <= 2u)
					{
						BeginInvoke(async () =>
						{
							if (_baiView == view && !_shutdownCloseInProgress)
							{
								await ShowLegacyUiAsync($"WebView2 {e.ProcessFailedKind}");
							}
						});
					}
				}
			};
			view.CoreWebView2.Navigate("https://hskeeper.local/index.html");
			await ready.Task.WaitAsync(TimeSpan.FromSeconds(25.0));
			if (_baiView != view || IsDisposed || _shutdownCloseInProgress)
			{
				return;
			}
			SaveClientUiPreference(useLegacyUi: false);
			_baiUiTimer.Start();
		}
		catch (Exception ex)
		{
			if (IsDisposed || Disposing || _shutdownCloseInProgress || _baiStartupReady != ready)
			{
				return;
			}
			await ShowLegacyUiAsync(ex.Message);
		}
	}

	private async Task ShowLegacyUiAsync(string? failure = null)
	{
		WebView2 view = _baiView;
		_baiUiTimer.Stop();
		_baiReady = false;
		await SaveBaiWindowPlacementAsync();
		if (!IsDisposed && !Disposing && !_shutdownCloseInProgress && _baiView == view)
		{
			_baiWindowPlacementReady = false;
			FlushUiLogQueue();
			TaskCompletionSource? baiStartupReady = _baiStartupReady;
			_baiStartupReady = null;
			baiStartupReady?.TrySetCanceled();
			_baiView = null;
			_useBaiUi = false;
			view?.Dispose();
			Rectangle? baiBoundsBeforeLog = _baiBoundsBeforeLog;
			if (baiBoundsBeforeLog.HasValue)
			{
				Rectangle valueOrDefault = baiBoundsBeforeLog.GetValueOrDefault();
				Bounds = valueOrDefault;
			}
			_baiBoundsBeforeLog = null;
			_baiLogOpen = false;
			BackColor = AppBackColor;
			UpdateStyles();
			mainRootLayout.Visible = true;
			mainRootLayout.BringToFront();
			tabControl.SelectedTab = homeTab;
			logTextBox.Lines = SelectedLogLines();
			FitWindowToWorkArea();
			UpdateResponsiveLayout();
			SaveClientUiPreference(useLegacyUi: true);
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 旧版 UI 已就绪 · {BaiChannel.DisplayVersion}" + ((failure == null) ? "" : ("。新 UI 启动或运行失败，已自动切换并记住旧版：" + failure)));
		}
	}

	private void SaveClientUiPreference(bool useLegacyUi)
	{
		try
		{
			ClientUiPreference.Save(useLegacyUi);
		}
		catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) ? true : false)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] UI 已切换，但未能保存下次启动偏好：{ex.Message}");
		}
	}

	private async Task HandleBaiWebMessageAsync(string message)
	{
		if (IsDisposed || Disposing || _shutdownCloseInProgress || _baiView?.CoreWebView2 == null)
		{
			return;
		}
		WebView2 view = _baiView;
		int id = 0;
		try
		{
			using JsonDocument document = JsonDocument.Parse(message);
			JsonElement rootElement = document.RootElement;
			id = rootElement.GetProperty("id").GetInt32();
			PostBaiMessage(view, JsonSerializer.Serialize(new
			{
				id = id,
				result = await ExecuteBaiCommandAsync(rootElement.GetProperty("command").GetString() ?? "", rootElement.GetProperty("args"))
			}));
		}
		catch (Exception ex) when (!MemoryFailure.Is(ex))
		{
			PostBaiMessage(view, JsonSerializer.Serialize(new
			{
				id = id,
				error = ex.GetBaseException().Message
			}));
		}
		SendBaiState(force: true);
	}

	private void PostBaiMessage(WebView2 view, string json)
	{
		if (IsDisposed || Disposing || _shutdownCloseInProgress || _baiView != view || view.CoreWebView2 == null)
		{
			return;
		}
		Exception ex2 = default;
		try
		{
			view.CoreWebView2.PostWebMessageAsJson(json);
		}
		catch (Exception ex) when (((Func<bool>)delegate
		{
			// Could not convert BlockContainer to single expression
			ex2 = ex;
			return (ex2 is InvalidOperationException || ex2 is COMException) ? true : false;
		}).Invoke())
		{
			_baiReady = false;
			_baiUiTimer.Stop();
			BeginInvoke(async () =>
			{
				if (_baiView == view)
				{
					await ShowLegacyUiAsync(ex2.Message);
				}
			});
		}
	}

	private void RegisterBaiControls()
	{
		Add("policy", "userUi", "进程内 UserUI 模拟上报", processUserUiExecutionCheckBox);
		Add("policy", "visuals", "进程内拖牌与悬浮", humanizedVisualsCheckBox);
		Add("policy", "humanized", "最强AI拟人", strongAiHumanizedPacingCheckBox);
		Add("policy", "ai3SamplingWait", "最强AI3.0操作速度间隔", ai3BoxSamplingWaitCheckBox);
		Add("policy", "ai3SamplingWaitSeconds", "最强AI3.0操作速度间隔（秒）", ai3BoxSamplingWaitSecondsNumeric);
		Add("policy", "disconnect", "被顶下线自动重启", clientDisconnectAutoRecoveryCheckBox);
		Add("policy", "disconnectDelay", "被顶下线重启等待（秒）", clientDisconnectRecoveryDelaySecondsNumeric);
		Add("policy", "tutorial", "启用新手教程（全局）", newcomerTutorialCheckBox);
		Add("policy", "globalHearthstonePathEnabled", "全局炉石安装目录（默认关闭）", _globalHearthstonePathEnabled);
		Add("policy", "globalHearthstonePath", "炉石安装目录", _globalHearthstonePath);
		Add("policy", "arrange", "自动排列窗口", studioWindowLayoutCheckBox);
		Add("policy", "manualManaged", "手动启动脚本后自动托管", autoRunOnManualScriptStartCheckBox);
		Add("policy", "automaticUpdateInstall", "自动安装脚本更新（全局）", automaticUpdateInstallCheckBox);
		Add("policy", "closeToTray", "关闭窗口进入托盘（全局）", _closeToTrayCheckBox);
		Add("policy", "dailyRestart", "每日重启电脑（全局）", _dailyRestartCheckBox);
		Add("policy", "dailyRestartTime", "重启时间", _dailyRestartTime);
		Add("policy", "weeklyRestart", "每周重启电脑（全局，零点）", _weeklyRestartCheckBox);
		Add("policy", "weeklyRestartDay", "重启日期", _weeklyRestartDay);
		Add("policy", "dailyShutdown", "每日关机（全局）", _dailyShutdownCheckBox);
		Add("policy", "dailyShutdownTime", "关机时间", _dailyShutdownTime);
		Add("policy", "rewardTrack", "自动领取通行证", runtimeRewardTrackCheckBox);
		Add("policy", "achievements", "自动领取成就与活动奖励", runtimeAchievementsCheckBox);
		Add("policy", "keepFriendly", "不换友谊赛", runtimeKeepFriendlyCheckBox);
		Add("policy", "collection", "统计当前版本卡牌收藏进度", runtimeCollectionCheckBox);
		Add("policy", "journey", "旅途任务完成后自动继续（全局，默认关闭）", runtimeJourneyCheckBox);
		Add("policy", "loanerEnabled", "指定备阵套牌（全局）", preferredLoanerDeckCheckBox);
		Add("policy", "loaner", "备阵套牌", preferredLoanerDeckComboBox);
		Add("policy", "emoteEnabled", "自动回复对手表情", _opponentEmoteReplyCheckBox);
		Add("policy", "emote", "回复表情", _opponentEmoteReplyComboBox);
		Add("policy", "emoteMin", "回复最短延迟（秒）", _opponentEmoteMinimum);
		Add("policy", "emoteMax", "回复最长延迟（秒）", _opponentEmoteMaximum);
		Add("limit", "timeout", "匹配超时重启（分钟）", matchmakingTimeoutMinutesNumeric);
		Add("limit", "goldStop", "金币达到后停止", stopAtGoldCheckBox);
		Add("limit", "gold", "目标金币", stopAtGoldNumeric);
		Add("trad", "autoConcede", "自动投降", constructedAutoConcedeCheckBox);
		Add("trad", "winConcede", "赢后投降", constructedWinThenConcedeCheckBox);
		Add("trad", "wins", "连续赢场数", constructedWinsBeforeConcedeNumeric);
		Add("trad", "concedes", "随后投降场数", constructedConcedesAfterWinsNumeric);
		Add("trad", "lowWinEnabled", "最强AI低胜率投降", neteaseBoxLowWinRateAutoConcedeCheckBox);
		Add("trad", "lowWin", "低胜率投降阈值（%）", neteaseBoxLowWinRateThresholdNumeric);
		Add("trad", "rope", "卡住烧绳投降保护", neteaseConstructedStallConcedeProtectionCheckBox);
		Add("trad", "rotate", "轮换卡组", constructedDeckRotationCheckBox);
		Add("trad", "wildIncludesStandard", "狂野卡组下拉包含标准卡组（全局，默认关闭）", includeStandardDecksInWildCheckBox);
		Add("trad", "rotateEvery", "每几局轮换", constructedDeckRotationNumeric);
		Add("trad", "rotateNames", "轮换卡组名称", constructedDeckRotationNamesTextBox);
		Add("trad", "rankStop", "达到段位停止", stopAtConstructedRankCheckBox);
		Add("trad", "rankTarget", "停止段位", stopAtConstructedRankComboBox);
		Add("trad", "rankControl", "控制分段", enableConstructedRankControlCheckBox);
		Add("trad", "rankControlTarget", "控制分段目标", constructedRankControlTargetComboBox);
		Add("trad", "legendStop", "传说排名达到后停止", stopAtLegendRankCheckBox);
		Add("trad", "legendTarget", "传说排名 ≤", stopAtLegendRankNumeric);
		Add("trad", "tradTimeoutEnabled", "对局超时重启（默认关闭）", constructedMatchTimeoutCheckBox);
		Add("trad", "tradMinutes", "超时分钟数（起手换牌起）", constructedMaxMatchMinutesNumeric);
		Add("trad", "tradRecovery", "最强AI自动卡死重启", neteaseBoxConstructedAutoRecoveryCheckBox);
		Add("trad", "tradWait", "无推荐等待（秒）", neteaseBoxConstructedStallTimeoutSecondsNumeric);
		Add("trad", "tradCooldown", "重启间隔（秒）", neteaseBoxConstructedRecoveryCooldownSecondsNumeric);
		Add("bg", "quick", "战棋快速战斗", battlegroundsQuickCombatCheckBox);
		Add("bg", "gear", "战棋齿轮加速", battlegroundsTimeGearCheckBox);
		Add("bg", "gearRate", "齿轮加速倍率", battlegroundsTimeGearNumeric);
		Add("bg", "scoreControl", "酒馆战棋控分", battlegroundsScoreControlCheckBox);
		Add("bg", "topFourConcede", "超过30分钟且已保前四时投降", battlegroundsTopFourConcedeCheckBox);
		Add("bg", "score", "目标分", battlegroundsScoreTargetNumeric);
		Add("bg", "bgTimeoutEnabled", "对局超时重启（默认关闭）", battlegroundsMatchTimeoutCheckBox);
		Add("bg", "bgMinutes", "超时分钟数（选择英雄起）", battlegroundsMaxMatchMinutesNumeric);
		Add("bg", "bgRecovery", "超强AI自动卡死重启", neteaseBoxBattlegroundsAutoRecoveryCheckBox);
		Add("bg", "bgWait", "无动作等待（秒）", neteaseBoxBattlegroundsStallTimeoutSecondsNumeric);
		Add("bg", "bgCooldown", "重启间隔（秒）", neteaseBoxBattlegroundsRecoveryCooldownSecondsNumeric);
		Add("arena", "noGoldTickets", "不用金币主动购买通票", doNotPurchaseArenaTicketsWithGoldCheckBox);
		Add("arena", "undergroundStop", "解锁地下城以后停止", stopAfterUndergroundArenaUnlockedCheckBox);
		Add("arena", "allGoldTickets", "将金币全部购买门票", spendAllGoldOnArenaTicketsCheckBox);
		Add("arena", "arenaGoldBudget", "累计金额上限（金币）", _arenaTicketGoldBudget);
		Add("arena", "arenaLowWinEnabled", "更强AI2.0/3.0低胜率投降", arenaAi2LowWinRateCheckBox);
		Add("arena", "arenaLowWin", "投降胜率阈值（%）", arenaAi2LowWinRateThresholdNumeric);
		Add("arena", "arenaStop", "运行指定轮数后停止", stopAfterArenaRoundsCheckBox);
		Add("arena", "arenaRounds", "停止轮数", stopAfterArenaRoundsNumeric);
		Add("options", "concurrencyEnabled", "限制最大并发", maxConcurrentClientsCheckBox);
		Add("options", "concurrency", "最大并发", maxConcurrentClientsNumeric);
		Add("options", "shrink", "启动后缩小炉石窗口", shrinkHearthstoneWindowCheckBox);
		Add("options", "globalRewards", "自动领取通行证", autoClaimRewardTrackCheckBox);
		Add("options", "quests", "自动做任务", autoManageQuestsCheckBox);
		Add("options", "globalAchievements", "自动领取成就与活动奖励", autoClaimAchievementsCheckBox);
		Add("options", "startup", "开机自动启动", startWithWindowsCheckBox);
		Add("options", "legendPatch", "传说补丁", neteaseBoxLegendRankPatchCheckBox);
		Add("options", "processLimit", "破限5个进程", multiClientProcessLimitCheckBox);
		(string, Control)[] array = new (string, Control)[17]
		{
			("startSelected", startAllAccountsButton),
			("add", battleNetAddAccountButton),
			("delete", deleteAccountButton),
			("refresh", refreshAccountsButton),
			("email", _emailLoginButton),
			("repair", repairScriptButton),
			("import", importTokensButton),
			("tokens", viewTokensButton),
			("export", exportAccountsButton),
			("schedule", multiScheduleButton),
			("columns", accountColumnOrderButton),
			("save", saveButton),
			("checkUpdates", checkForUpdatesButton),
			("clearHistory", matchHistoryClearButton),
			("clearAllHistory", matchHistoryClearAllButton),
			("installPlugin", installPluginButton),
			("refreshStatus", refreshStatusButton)
		};
		for (int i = 0; i < array.Length; i++)
		{
			var (key, value) = array[i];
			_baiActions.Add(key, value);
		}
		_baiActions.Add("resetArenaBudget", _resetArenaTicketBudget);
		_baiActions.Add("browseGlobalHearthstonePath", _browseGlobalHearthstonePath);
		void Add(string group, string key2, string label, Control control)
		{
			_baiSettings.Add(key2, new BaiSetting(key2, group, label, control));
		}
	}

	private static IEnumerable<Control> BaiDescendants(Control parent)
	{
		foreach (Control child in parent.Controls)
		{
			yield return child;
			foreach (Control item in BaiDescendants(child))
			{
				yield return item;
			}
		}
	}

	private bool BaiSettingEnabled(BaiSetting setting)
	{
		bool flag = setting.Control.Enabled;
		if (flag)
		{
			string key = setting.Key;
			bool flag2 = ((key == "legendPatch") ? CanUseStandardLadderRankPatch : (!(key == "processLimit") || CanUseMultiClientProcessLimit));
			flag = flag2;
		}
		return flag;
	}

	private object BaiSettingState(BaiSetting setting)
	{
		Control control = setting.Control;
		object obj;
		if (control is CheckBox checkBox)
		{
			obj = checkBox.Checked;
		}
		else if (control is NumericUpDown numericUpDown)
		{
			obj = numericUpDown.Value;
		}
		else
		{
			obj = ((!(control is ComboBox comboBox)) ? control.Text : ((object)comboBox.SelectedIndex));
		}
		object obj2 = obj;
		string key = setting.Key;
		string text = setting.Group;
		string label = setting.Label;
		object value = obj2;
		bool enabled = BaiSettingEnabled(setting);
		string? toolTip = uiToolTip.GetToolTip(control);
		string type;
		if (control is CheckBox)
		{
			type = "switch";
		}
		else if (control is NumericUpDown)
		{
			type = "number";
		}
		else
		{
			type = ((control is ComboBox) ? "select" : "text");
		}
		return new
		{
			key = key,
			group = text,
			label = label,
			value = value,
			enabled = enabled,
			tip = toolTip,
			type = type,
			options = ((control is ComboBox comboBox2) ? comboBox2.Items.Cast<object>().Select(comboBox2.GetItemText).ToArray() : Array.Empty<string>()),
			min = ((control is NumericUpDown numericUpDown2) ? numericUpDown2.Minimum : 0m),
			max = ((control is NumericUpDown numericUpDown3) ? numericUpDown3.Maximum : 0m),
			step = ((control is NumericUpDown numericUpDown4) ? numericUpDown4.Increment : 1m),
			readOnly = (control is TextBox textBox && textBox.ReadOnly)
		};
	}

	private void AppendBaiDisplayLog(string message)
	{
		string[] array = message.Split('\n', StringSplitOptions.RemoveEmptyEntries);
		foreach (string text in array)
		{
			if (_baiLogBuffer.Count == 500)
			{
				_baiLogBuffer.Dequeue();
			}
			_baiLogBuffer.Enqueue(text.TrimEnd('\r'));
		}
		_baiLogDirty = true;
	}

	private string[] BaiLogSnapshot()
	{
		if (!_baiLogOpen || _baiPage != "console")
		{
			return Array.Empty<string>();
		}
		if (_baiLogDirty)
		{
			_baiLogDirty = false;
			_baiLogLines = SelectedLogLines();
		}
		return _baiLogLines;
	}

	private object BuildBaiState()
	{
		string displayVersion = BaiChannel.DisplayVersion;
		string text = versionStatusLabel.Text;
		string tier = "standard";
		return new
		{
			version = displayVersion,
			updateStatus = text,
			tier = tier,
			settings = _baiSettings.Values.Select(BaiSettingState).ToArray(),
			actions = _baiActions.ToDictionary((KeyValuePair<string, Control> x) => x.Key, (KeyValuePair<string, Control> x) => x.Value.Enabled),
			accountChoices = ((_baiPage == "settings") ? BaiAccountChoices() : null),
			accountChoice = (_runtimeSettingsEditingAccountId ?? ""),
			grid = ((_baiPage == "console") ? BaiAccountGridState() : null),
			accountDetails = ((_baiPage == "details") ? BaiDetailsPageState() : null),
			stats = ((_baiPage == "stats") ? BaiStatsState() : null),
			log = BaiLogSnapshot(),
			logAccountId = _logAccountId,
			logAccounts = ((_baiPage == "console") ? (from LogAccountChoice c in _logAccountFilter.Items
				select new
				{
					id = c.Id,
					label = c.Label
				}).ToArray() : null),
			logExportEnabled = _exportLogButton.Enabled,
			status = new string[3] { runtimeStatusLabel.Text, sequenceStatusLabel.Text, decisionStatusLabel.Text },
			concurrency = concurrencyStatusLabel.Text,
			concurrencyTip = accountConcurrencyTipLabel.Text,
			notes = ((!(_baiPage == "version")) ? null : BaiDescendants(versionTab).FirstOrDefault((Control c) => c.Name == "RecentVersionNotes")?.Text)
		};
	}

	private object BaiAccountGridState()
	{
		string[] order = new string[15]
		{
			"Selected", "Sequence", "Account", "AutoRun", "ScheduleRange", "ScriptToggle", "ClientToggle", "RunMode", "AccountStrategy", "ConstructedDeck",
			"RuntimeStatus", "Note", "Token", "Region", "RefreshToken"
		};
		DataGridViewColumn[] columns = (from DataGridViewColumn c in accountGridView.Columns
			where c.Visible
			select c).OrderBy((DataGridViewColumn c) =>
		{
			if (_baiCustomColumns)
			{
				return c.DisplayIndex;
			}
			int num = Array.IndexOf(order, c.Name);
			return (num >= 0) ? num : (100 + c.DisplayIndex);
		}).ToArray();
		return new
		{
			enabled = accountGridView.Enabled,
			scheduleSort = _scheduleSortOrder.ToString(),
			columns = columns.Select((DataGridViewColumn c) => new
			{
				key = c.Name,
				label = c.HeaderText
			}).ToArray(),
			rows = (from DataGridViewRow r in accountGridView.Rows
				where !r.IsNewRow
				select new
				{
					id = r.Cells["Id"].Value?.ToString(),
					restricted = BaiAccountRestricted(r.Cells["Id"].Value?.ToString() ?? ""),
					oneGameStop = HasOneGameStopRequest(r.Cells["Id"].Value?.ToString() ?? ""),
					values = ((IEnumerable<DataGridViewColumn>)columns).ToDictionary((Func<DataGridViewColumn, string>)((DataGridViewColumn c) => c.Name), (Func<DataGridViewColumn, object>)((DataGridViewColumn c) =>
					{
						DataGridViewCell dataGridViewCell = r.Cells[c.Index];
						object value = ((dataGridViewCell.Value is bool flag) ? ((object)flag) : ((dataGridViewCell is DataGridViewButtonCell) ? _baiAccountButtonText.GetValueOrDefault((r.Cells["Id"].Value?.ToString() ?? "", c.Name), dataGridViewCell.Value?.ToString() ?? "") : (dataGridViewCell.FormattedValue?.ToString() ?? "")));
						LoginCredential value2;
						return new
						{
							value = value,
							editValue = ((c.Name == "Account" && _accountCache.TryGetValue(r.Cells["Id"].Value?.ToString() ?? "", out value2)) ? value2.Account : null),
							readOnly = dataGridViewCell.ReadOnly,
							tip = dataGridViewCell.ToolTipText,
							type = ((dataGridViewCell is DataGridViewCheckBoxCell) ? "check" : ((dataGridViewCell is DataGridViewButtonCell) ? "button" : ((dataGridViewCell is DataGridViewComboBoxCell) ? "select" : "text"))),
							choices = ((dataGridViewCell is DataGridViewComboBoxCell dataGridViewComboBoxCell) ? (from object x in dataGridViewComboBoxCell.Items
								select x.ToString()).ToArray() : Array.Empty<string>())
						};
					}))
				}).ToArray()
		};
	}

	private bool BaiAccountRestricted(string id)
	{
		if (_accountCache.TryGetValue(id, out LoginCredential value))
		{
			return GameAccountRestrictionClassifier.IsRestrictedState(value.GameAccountRestrictionState);
		}
		return false;
	}

	private BaiAccountChoice[] BaiAccountChoices()
	{
		return (from DataGridViewRow r in accountGridView.Rows
			where !r.IsNewRow
			select r).Select((DataGridViewRow r) =>
		{
			string text = r.Cells["Id"].Value?.ToString() ?? "";
			_accountCache.TryGetValue(text, out LoginCredential value);
			_remoteProgressByAccountId.TryGetValue(text, out AccountProgressSummary value2);
			return new BaiAccountChoice(text, value?.Account ?? r.Cells["Account"].Value?.ToString() ?? "", value2?.BattleTag ?? "", r.Cells["Region"].FormattedValue?.ToString() ?? "", r.Cells["RuntimeStatus"].Value?.ToString() ?? "", r.Cells["Note"].Value?.ToString() ?? "", BaiAccountRestricted(text), _connectedClientAccountIds.Contains(text));
		}).ToArray();
	}

	private object BaiDetailsPageState()
	{
		BaiAccountChoice[] array = BaiAccountChoices();
		if (!array.Any((BaiAccountChoice a) => a.id == _baiDetailAccountId))
		{
			_baiDetailAccountId = array.FirstOrDefault()?.id;
		}
		return new
		{
			accounts = array,
			selectedId = _baiDetailAccountId,
			collection = ((_baiDetailAccountId == null) ? null : CollectionDetail(_baiDetailAccountId)),
			expiry = TrackExpiryText(_remoteProgressByAccountId.GetValueOrDefault(_baiDetailAccountId ?? "")),
			refreshing = (_baiDetailAccountId != null && _accountDetailRefreshesInFlight.ContainsKey(_baiDetailAccountId)),
			detail = ((_baiDetailAccountId == null) ? null : BaiAccountDetail(_baiDetailAccountId))
		};
	}

	private object? BaiAccountDetail(string id)
	{
		if (!_remoteProgressByAccountId.TryGetValue(id, out AccountProgressSummary value) || value == null)
		{
			return null;
		}
		long? num = AccountProgressCacheStore.EstimateDaysToMaximum(value);
		string battleTag = value.BattleTag;
		string updated = ((value.LastOnlineAt == default(DateTimeOffset)) ? "尚未读取" : value.LastOnlineAt.ToLocalTime().ToString("MM-dd HH:mm:ss"));
		string trackName = value.TrackName;
		int currentLevel = value.CurrentLevel;
		int levelHardCap = value.LevelHardCap;
		long currentLevelExperience = value.CurrentLevelExperience;
		long nextLevelExperience = value.NextLevelExperience;
		long totalExperience = value.TotalExperience;
		long maximumExperience = value.MaximumExperience;
		int trackedDayCount = value.TrackedDayCount;
		int experienceTrackedDayCount = value.ExperienceTrackedDayCount;
		string activeDate = value.ActiveDate.ToString("yyyy-MM-dd");
		string currentRuntime;
		if (TryGetBotSession(id, out BotAccountSession session))
		{
			Task task = session.Task;
			if (task != null && !task.IsCompleted)
			{
				currentRuntime = "本次已运行 " + FormatAccountDetailDuration(DateTimeOffset.Now - session.StartedAt);
				goto IL_00f3;
			}
		}
		currentRuntime = "每天 0 点重新累计";
		goto IL_00f3;
		IL_00f3:
		string[][] array = new string[19][]
		{
			new string[2]
			{
				"等级",
				$"{value.CurrentLevel} 级"
			},
			new string[2]
			{
				"金币",
				$"{value.Gold:N0}"
			},
			new string[2]
			{
				"粉尘",
				value.DustAvailable ? $"{value.TotalDust:N0}" : "—"
			},
			new string[2]
			{
				"门票",
				value.ArenaTicketsAvailable ? $"{value.ArenaTickets:N0}" : "—"
			},
			new string[2]
			{
				"标准段位",
				Rank(value.StandardRank)
			},
			new string[2]
			{
				"狂野段位",
				Rank(value.WildRank)
			},
			new string[2]
			{
				"今日获取经验",
				$"+{value.TodayExperienceGained:N0}"
			},
			new string[2]
			{
				"今日获取金币",
				$"+{value.TodayGoldGained:N0}"
			},
			new string[2]
			{
				"预计满级",
				(num == 0) ? "已达满级" : (num.HasValue ? $"约 {num} 天" : "暂无法预计")
			},
			new string[2]
			{
				"今日脚本时长",
				FormatAccountDetailDuration(TimeSpan.FromSeconds(value.TodayRuntimeSeconds))
			},
			new string[2]
			{
				"日均经验",
				$"{value.AverageDailyExperience:N0}"
			},
			new string[2]
			{
				"战棋分数",
				value.BattlegroundsRatingAvailable ? value.BattlegroundsRating.ToString() : "—"
			},
			new string[2]
			{
				"累积经验",
				$"{value.TotalExperience:N0} / {value.MaximumExperience:N0}"
			},
			new string[2]
			{
				"本级经验",
				$"{value.CurrentLevelExperience:N0} / {value.NextLevelExperience:N0}"
			},
			new string[2]
			{
				"昨日经验",
				value.YesterdayExperienceGained.HasValue ? $"+{value.YesterdayExperienceGained:N0}" : "—"
			},
			new string[2]
			{
				"日均脚本时长",
				FormatAccountDetailDuration(TimeSpan.FromSeconds(value.AverageDailyRuntimeSeconds))
			},
			new string[2]
			{
				"累计脚本时长",
				FormatAccountDetailDuration(TimeSpan.FromSeconds(value.TotalRuntimeSeconds))
			},
			new string[2]
			{
				"卡包",
				value.CardPackCount?.ToString("N0") ?? "—"
			},
			null
		};
		string[] array2 = new string[2] { "地下竞技场", null };
		bool? undergroundArenaUnlocked = value.UndergroundArenaUnlocked;
		ref string reference = ref array2[1];
		string text;
		if (undergroundArenaUnlocked.HasValue)
		{
			text = ((undergroundArenaUnlocked == true) ? "已解锁" : "未解锁");
		}
		else
		{
			text = "—";
		}
		reference = text;
		array[18] = array2;
		return new
		{
			nickname = battleTag,
			updated = updated,
			track = trackName,
			level = currentLevel,
			levelCap = levelHardCap,
			currentExperience = currentLevelExperience,
			nextExperience = nextLevelExperience,
			totalExperience = totalExperience,
			maximumExperience = maximumExperience,
			trackedDays = trackedDayCount,
			experienceTrackedDays = experienceTrackedDayCount,
			activeDate = activeDate,
			currentRuntime = currentRuntime,
			items = array,
			questsKnown = (value.QuestsLastUpdatedAt != default(DateTimeOffset)),
			questsUpdated = ((value.QuestsLastUpdatedAt == default(DateTimeOffset)) ? "尚未读取" : value.QuestsLastUpdatedAt.ToLocalTime().ToString("MM-dd HH:mm:ss")),
			tasks = value.Quests.Select((AccountQuestProgress q) => new
			{
				name = q.Name,
				description = q.Description,
				pool = q.PoolType,
				progress = q.Progress,
				quota = q.Quota,
				experience = q.RewardTrackExperience
			}).ToArray()
		};
		static string Rank(HearthstoneConstructedRankSnapshot r)
		{
			if (r.Available)
			{
				if (!r.IsLegend)
				{
					if (string.IsNullOrWhiteSpace(r.DisplayName))
					{
						if (string.IsNullOrWhiteSpace(r.RankName))
						{
							return "未定级";
						}
						return r.RankName;
					}
					return r.DisplayName;
				}
				if (r.LegendRank > 0)
				{
					return $"传说 {r.LegendRank:N0} 名";
				}
				return "传说";
			}
			return "尚未读取";
		}
	}

	private static object BaiReadGrid(DataGridView grid)
	{
		DataGridViewColumn[] columns = (from DataGridViewColumn c in grid.Columns
			where c.Visible && !(c is DataGridViewImageColumn)
			select c).ToArray();
		return new
		{
			columns = columns.Select((DataGridViewColumn c) => c.HeaderText).ToArray(),
			styles = (from DataGridViewRow r in grid.Rows
				where !r.IsNewRow
				select columns.Select((DataGridViewColumn c) =>
				{
					DataGridViewCell dataGridViewCell = r.Cells[c.Index];
					return (!(dataGridViewCell.Tag is string tone)) ? null : new
					{
						tone = tone,
						color = ColorTranslator.ToHtml(dataGridViewCell.Style.ForeColor),
						bold = (dataGridViewCell.Style.Font?.Bold ?? false)
					};
				}).ToArray()).ToArray(),
			rows = (from DataGridViewRow r in grid.Rows
				where !r.IsNewRow
				select columns.Select((DataGridViewColumn c) => r.Cells[c.Index].FormattedValue?.ToString() ?? "").ToArray()).ToArray()
		};
	}

	private object BaiStatsState()
	{
		return new
		{
			accounts = BaiAccountChoices(),
			account = matchHistoryAccountComboBox.SelectedIndex,
			selectedId = ((matchHistoryAccountComboBox.SelectedItem as MatchHistoryAccountItem)?.AccountId ?? ""),
			from = matchHistoryFromPicker.Value.ToString("yyyy-MM-dd"),
			to = matchHistoryToPicker.Value.ToString("yyyy-MM-dd"),
			mode = _selectedMatchHistorySection.ToString(),
			arena = matchHistoryArenaVariantComboBox.SelectedIndex,
			battlegrounds = matchHistoryBattlegroundsVariantComboBox.SelectedIndex,
			variants = matchHistoryArenaVariantComboBox.Items.Cast<object>().Select(matchHistoryArenaVariantComboBox.GetItemText).ToArray(),
			summary = (from Control c in matchHistorySummaryLayout.Controls
				select (from l in BaiDescendants(c).OfType<Label>()
					select l.Text).ToArray()).ToArray(),
			breakdownTitle = matchHistoryBreakdownTitle.Text,
			breakdown = BaiReadGrid(matchHistoryBreakdownGrid),
			recent = BaiReadGrid(matchHistoryRecentGrid),
			hint = matchHistoryRangeHintLabel.Text,
			empty = matchHistoryEmptyLabel.Text
		};
	}

	private void SendBaiState(bool force = false)
	{
		if (_baiReady && !_baiInteractiveMove && !IsDisposed && !_shutdownCloseInProgress && _baiView?.CoreWebView2 != null && (force || WindowState != FormWindowState.Minimized))
		{
			string text = JsonSerializer.Serialize(BuildBaiState());
			bool flag = false;
			if (_baiPremiumIcon != flag)
			{
				Icon? icon = Icon;
				Icon = AppVisuals.CreateApplicationIcon(flag);
				icon?.Dispose();
				_baiPremiumIcon = flag;
			}
			if (force || !(text == _baiLastState))
			{
				_baiLastState = text;
				PostBaiMessage(_baiView, "{\"event\":\"state\",\"state\":" + text + "}");
			}
		}
	}

	private DataGridViewRow BaiFindRow(string id)
	{
		return accountGridView.Rows.Cast<DataGridViewRow>().FirstOrDefault((DataGridViewRow r) => r.Cells["Id"].Value?.ToString() == id) ?? throw new InvalidOperationException("账号已移除，请刷新列表。");
	}

	private async Task<object?> ExecuteBaiCommandAsync(string command, JsonElement args)
	{
		switch (command)
		{
		case "logAccount":
			SelectLogAccount(Text("id"));
			return true;
		case "exportLog":
			return await ExportRuntimeLogAsync();
		case "ready":
			if (!_baiReady)
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] 酒章 界面已就绪 · {BaiChannel.DisplayVersion}");
			}
			_baiReady = true;
			SendBaiState(force: true);
			_baiStartupReady?.TrySetResult();
			return true;
		case "legacyUi":
			BeginInvoke(async () =>
			{
				await ShowLegacyUiAsync();
			});
			return true;
		case "refreshDecks":
		{
			DataGridViewRow dataGridViewRow3 = BaiFindRow(Text("id"));
			if (!accountGridView.Enabled || dataGridViewRow3.Cells["ConstructedDeck"].ReadOnly)
			{
				throw new InvalidOperationException("此账号的卡组当前不可编辑。");
			}
			if (IsClientRunning(Text("id")))
			{
				await RefreshConstructedDecksForRowAsync(dataGridViewRow3, showPrompt: false);
			}
			SendBaiState(force: true);
			return true;
		}
		case "window":
			switch (Text("action"))
			{
			case "minimize":
				WindowState = FormWindowState.Minimized;
				break;
			case "maximize":
				WindowState = ((WindowState != FormWindowState.Maximized) ? FormWindowState.Maximized : FormWindowState.Normal);
				break;
			case "close":
				HandleWindowCloseRequest();
				break;
			case "log":
			{
				_baiLogOpen = args.GetProperty("open").GetBoolean();
				if (WindowState != FormWindowState.Normal)
				{
					break;
				}
				Rectangle workingArea = Screen.FromControl(this).WorkingArea;
				if (args.GetProperty("open").GetBoolean())
				{
					if (!_baiBoundsBeforeLog.HasValue)
					{
						_baiBoundsBeforeLog = Bounds;
					}
					Height = Math.Min(_baiBoundsBeforeLog.Value.Height + 227 * DeviceDpi / 96, workingArea.Height);
					_baiLogExpansionHeight = Height - _baiBoundsBeforeLog.Value.Height;
					Top = Math.Clamp(Top, workingArea.Top, Math.Max(workingArea.Top, workingArea.Bottom - Height));
					break;
				}
				Rectangle? baiBoundsBeforeLog = _baiBoundsBeforeLog;
				if (baiBoundsBeforeLog.HasValue)
				{
					Rectangle valueOrDefault = baiBoundsBeforeLog.GetValueOrDefault();
					Height = Math.Min(valueOrDefault.Height, workingArea.Height);
					Top = Math.Clamp(valueOrDefault.Top, workingArea.Top, Math.Max(workingArea.Top, workingArea.Bottom - Height));
					_baiBoundsBeforeLog = null;
					_baiLogExpansionHeight = 0;
				}
				break;
			}
			}
			return true;
		case "page":
		{
			_baiPage = Text("page") switch
			{
				"details" => "details",
				"stats" => "stats",
				"settings" => "settings",
				"version" => "version",
				_ => "console",
			};
			TabControl tabControl = this.tabControl;
			tabControl.SelectedTab = _baiPage switch
			{
				"stats" => matchHistoryTab,
				"settings" => settingsTab,
				"version" => versionTab,
				_ => homeTab,
			};
			if (_baiPage == "stats")
			{
				RefreshMatchHistoryView();
			}
			return true;
		}
		case "selectDetails":
		{
			string text6 = Text("id");
			BaiFindRow(text6);
			_baiDetailAccountId = text6;
			return true;
		}
		case "setting":
		{
			if (!_baiSettings.TryGetValue(Text("key"), out BaiSetting value10) || !BaiSettingEnabled(value10))
			{
				throw new InvalidOperationException("此选项当前不可用，请检查账号设置和功能权限。");
			}
			JsonElement property2 = args.GetProperty("value");
			Control control = value10.Control;
			if (!(control is CheckBox checkBox))
			{
				if (!(control is NumericUpDown numericUpDown))
				{
					if (!(control is ComboBox comboBox))
					{
						if (!(control is TextBox { ReadOnly: false } textBox))
						{
							throw new InvalidOperationException("此选项只读。");
						}
						string text5 = property2.GetString() ?? "";
						if (text5.Length > 4096)
						{
							throw new ArgumentException("内容过长。");
						}
						if (value10.Key == "arenaGoldBudget" && !string.IsNullOrWhiteSpace(text5)
							&& !long.TryParse(text5.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out _))
						{
							throw new ArgumentException("购票金额请填写非负整数，或留空购买全部。");
						}
						textBox.Text = text5;
					}
					else
					{
						int int2 = property2.GetInt32();
						if (int2 < 0 || int2 >= comboBox.Items.Count)
						{
							throw new ArgumentException("无效选项。");
						}
						comboBox.SelectedIndex = int2;
					}
				}
				else
				{
					decimal num = property2.GetDecimal();
					if (num < numericUpDown.Minimum || num > numericUpDown.Maximum)
					{
						throw new ArgumentOutOfRangeException("value", "数值超出允许范围。");
					}
					numericUpDown.Value = num;
				}
			}
			else if (checkBox.Checked != property2.GetBoolean())
			{
				BaiClickMethod.Invoke(checkBox, new object[1] { EventArgs.Empty });
			}
			return true;
		}
		case "canFocusAccount":
		{
			nint handle;
			return TryGetManagedGameWindow(Text("id"), out handle);
		}
		case "settingsAccount":
		{
			string selectedScope = Text("id");
			RuntimeSettingsAccountChoice selectedItem = runtimeSettingsAccountComboBox.Items.Cast<RuntimeSettingsAccountChoice>().FirstOrDefault((RuntimeSettingsAccountChoice c) => (c.AccountId ?? "") == selectedScope) ?? throw new ArgumentException("账号不存在。");
			runtimeSettingsAccountComboBox.SelectedItem = selectedItem;
			return true;
		}
		case "selection":
		{
			bool boolean = args.GetProperty("selected").GetBoolean();
			foreach (DataGridViewRow item in (IEnumerable)accountGridView.Rows)
			{
				if (!item.IsNewRow)
				{
					item.Cells["Selected"].Value = boolean;
				}
			}
			return true;
		}
		case "sortSchedule":
			AccountGridView_ColumnHeaderMouseClick(accountGridView, new DataGridViewCellMouseEventArgs(accountGridView.Columns["ScheduleRange"].Index, -1, 0, 0, new MouseEventArgs(MouseButtons.Left, 1, 0, 0, 0)));
			return true;
		case "action":
		{
			string text3 = Text("action");
			if (args.TryGetProperty("accountId", out var value8))
			{
				string text4 = value8.GetString();
				if (text4 != null && text4.Length > 0)
				{
					DataGridViewRow dataGridViewRow4 = BaiFindRow(text4);
					accountGridView.ClearSelection();
					dataGridViewRow4.Selected = true;
					accountGridView.CurrentCell = dataGridViewRow4.Cells["Account"];
					ConfigureAccountRowContextMenu(dataGridViewRow4.Index);
				}
			}
			if (_baiActions.TryGetValue(text3, out Control value9))
			{
				if (!value9.Enabled)
				{
					throw new InvalidOperationException("此操作当前不可用。");
				}
				if (text3 == "columns")
				{
					_baiCustomColumns = true;
				}
				BaiClickMethod.Invoke(value9, new object[1] { EventArgs.Empty });
				return true;
			}
			switch (text3)
			{
			case "arrange":
				QueueStudioWindowLayout(forceMinimum: true);
				return true;
			case "stopSelected":
				foreach (LoginCredential checkedAccount in GetCheckedAccounts())
				{
					await StopAccountManuallyAsync(checkedAccount, closeClient: false);
				}
				RefreshAccountUi();
				return true;
			case "top":
				accountMoveTopMenuItem.PerformClick();
				return true;
			case "up":
				accountMoveUpMenuItem.PerformClick();
				return true;
			case "down":
				accountMoveDownMenuItem.PerformClick();
				return true;
			case "rowDelete":
				accountDeleteMenuItem.PerformClick();
				return true;
			case "focus":
				accountFocusMenuItem.PerformClick();
				return true;
			case "oneGame":
				accountStopAfterOneGameMenuItem.PerformClick();
				return true;
			case "importDeck":
				_importDeckMenuItem.PerformClick();
				return true;
			case "restrictedTop":
				accountRestrictedTopMenuItem.PerformClick();
				return true;
			case "restrictedBottom":
				accountRestrictedBottomMenuItem.PerformClick();
				return true;
			default:
				throw new ArgumentException("未知操作。");
			}
		}
		case "account":
		{
			if (!accountGridView.Enabled)
			{
				throw new InvalidOperationException("账号操作正在进行，请稍候。");
			}
			DataGridViewRow dataGridViewRow2 = BaiFindRow(Text("id"));
			string text = Text("column");
			if (!accountGridView.Columns.Contains(text) || !accountGridView.Columns[text].Visible)
			{
				throw new ArgumentException("无效字段。");
			}
			DataGridViewCell dataGridViewCell = dataGridViewRow2.Cells[text];
			accountGridView.CurrentCell = dataGridViewRow2.Cells["Account"];
			bool flag;
			switch (text)
			{
			case "ScriptToggle":
			case "ClientToggle":
			case "RefreshToken":
				flag = true;
				break;
			default:
				flag = false;
				break;
			}
			if (flag)
			{
				AccountGridView_CellContentClick(accountGridView, new DataGridViewCellEventArgs(dataGridViewCell.ColumnIndex, dataGridViewRow2.Index));
				return true;
			}
			flag = dataGridViewCell.ReadOnly;
			if (!flag)
			{
				bool flag2;
				switch (text)
				{
				case "Id":
				case "Token":
				case "RuntimeStatus":
					flag2 = true;
					break;
				default:
					flag2 = false;
					break;
				}
				flag = flag2;
			}
			if (flag)
			{
				throw new InvalidOperationException("此字段只读。");
			}
			JsonElement property = args.GetProperty("value");
			if (dataGridViewCell is DataGridViewCheckBoxCell)
			{
				dataGridViewCell.Value = property.GetBoolean();
			}
			else
			{
				string text2 = property.GetString() ?? "";
				if (text2.Length > 4096)
				{
					throw new ArgumentException("内容过长。");
				}
				if (text == "ScheduleRange")
				{
					if (!ScheduleRangeValue.TryParse(text2, out string start, out string end))
					{
						throw new ArgumentException("时间格式为 HH:mm:ss — HH:mm:ss，开始等于结束表示全天。");
					}
					text2 = BuildScheduleRangeValue(start, end);
				}
				if (dataGridViewCell is DataGridViewComboBoxCell dataGridViewComboBoxCell && !dataGridViewComboBoxCell.Items.Contains(text2))
				{
					if (text != "ConstructedDeck")
					{
						throw new ArgumentException("无效选项。");
					}
					dataGridViewComboBoxCell.Items.Add(text2);
				}
				dataGridViewCell.Value = text2;
				if (text == "Account")
				{
					EndAccountNameEdit(accountGridView, new DataGridViewCellEventArgs(dataGridViewCell.ColumnIndex, dataGridViewRow2.Index));
				}
			}
			return true;
		}
		case "openPacks":
		case "refreshCollection":
		{
			string text7 = Text("id");
			if (_baiPage != "details" || _baiDetailAccountId != text7 || !_accountCache.ContainsKey(text7))
			{
				throw new InvalidOperationException("当前账号已变化，请重新选择。");
			}
			if (!_startRuntimeServices)
			{
				return false;
			}
			if (!(command == "openPacks"))
			{
				await RefreshExpansionAsync(text7, manual: true, _accountDetailsCancellation.Token);
			}
			else
			{
				TogglePackOpening(text7);
			}
			return true;
		}
		case "details":
		{
			if (_accountCache.TryGetValue(Text("id"), out LoginCredential value7) && _startRuntimeServices)
			{
				await RefreshAccountDetailsAsync(value7, force: true);
			}
			return true;
		}
		case "resetExperienceAverage":
			await ResetAccountExperienceAverageAsync(Text("id"));
			return true;
		case "stats":
		{
			_suppressMatchHistoryRefresh = true;
			try
			{
				if (args.TryGetProperty("accountId", out var historyAccountId))
				{
					MatchHistoryAccountItem matchHistoryAccountItem = matchHistoryAccountComboBox.Items.Cast<MatchHistoryAccountItem>().FirstOrDefault((MatchHistoryAccountItem item) => item.AccountId == historyAccountId.GetString());
					if (matchHistoryAccountItem == null)
					{
						throw new ArgumentException("账号已移除，请重新选择。");
					}
					matchHistoryAccountComboBox.SelectedItem = matchHistoryAccountItem;
				}
				if (args.TryGetProperty("account", out var value) && value.GetInt32() >= 0 && value.GetInt32() < matchHistoryAccountComboBox.Items.Count)
				{
					matchHistoryAccountComboBox.SelectedIndex = value.GetInt32();
				}
				if (args.TryGetProperty("from", out var value2))
				{
					matchHistoryFromPicker.Value = DateTime.ParseExact(value2.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture);
				}
				if (args.TryGetProperty("to", out var value3))
				{
					matchHistoryToPicker.Value = DateTime.ParseExact(value3.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture);
				}
				if (args.TryGetProperty("arena", out var value4) && value4.GetInt32() >= 0 && value4.GetInt32() < matchHistoryArenaVariantComboBox.Items.Count)
				{
					matchHistoryArenaVariantComboBox.SelectedIndex = value4.GetInt32();
				}
				if (args.TryGetProperty("battlegrounds", out var value5))
				{
					int @int = value5.GetInt32();
					if (@int >= 0 && @int <= 1)
					{
						matchHistoryBattlegroundsVariantComboBox.SelectedIndex = value5.GetInt32();
					}
				}
			}
			finally
			{
				_suppressMatchHistoryRefresh = false;
			}
			if (args.TryGetProperty("mode", out var value6) && Enum.TryParse<MatchHistorySection>(value6.GetString(), out var result) && Enum.IsDefined(result))
			{
				SelectMatchHistoryMode(result);
			}
			else
			{
				RefreshMatchHistoryView();
			}
			return true;
		}
		default:
			throw new ArgumentException("未知操作。");
		}
		string Text(string key)
		{
			if (!args.TryGetProperty(key, out var value11))
			{
				return "";
			}
			return value11.GetString() ?? "";
		}
	}

	private void RestoreBaiWindowPlacement()
	{
		_baiRestoringWindowPlacement = true;
		try
		{
			if (!File.Exists(_baiWindowPlacementPath))
			{
				return;
			}
			BaiWindowPlacement baiWindowPlacement = JsonSerializer.Deserialize<BaiWindowPlacement>(File.ReadAllText(_baiWindowPlacementPath));
			if ((object)baiWindowPlacement == null)
			{
				return;
			}
			int width = baiWindowPlacement.Width96;
			if (width < 200 || width > 10000)
			{
				return;
			}
			int height = baiWindowPlacement.Height96;
			if (height >= 200 && height <= 10000)
			{
				Rectangle workingArea = Screen.FromControl(this).WorkingArea;
				WindowState = FormWindowState.Normal;
				Size = new Size(Math.Clamp(baiWindowPlacement.Width96 * DeviceDpi / 96, MinimumSize.Width, Math.Max(MinimumSize.Width, workingArea.Width)), Math.Clamp(baiWindowPlacement.Height96 * DeviceDpi / 96, MinimumSize.Height, Math.Max(MinimumSize.Height, workingArea.Height)));
				if (baiWindowPlacement.Maximized)
				{
					WindowState = FormWindowState.Maximized;
				}
				_baiLastWindowState = WindowState;
			}
		}
		catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException || ex is JsonException) ? true : false)
		{
		}
		finally
		{
			_baiRestoringWindowPlacement = false;
		}
	}

	private Task SaveBaiWindowPlacementAsync()
	{
		if (!_baiWindowPlacementReady || _baiRestoringWindowPlacement)
		{
			return Task.CompletedTask;
		}
		Rectangle rectangle = ((WindowState == FormWindowState.Normal) ? Bounds : RestoreBounds);
		Rectangle? baiBoundsBeforeLog = _baiBoundsBeforeLog;
		if (baiBoundsBeforeLog.HasValue)
		{
			rectangle.Height = baiBoundsBeforeLog.GetValueOrDefault().Height;
		}
		if (rectangle.Width <= 0 || rectangle.Height <= 0)
		{
			return Task.CompletedTask;
		}
		BaiWindowPlacement value = new BaiWindowPlacement((int)Math.Round((double)rectangle.Width * 96.0 / (double)DeviceDpi), (int)Math.Round((double)rectangle.Height * 96.0 / (double)DeviceDpi), _baiLastWindowState == FormWindowState.Maximized);
		string json = JsonSerializer.Serialize(value);
		long version = Interlocked.Increment(ref _baiWindowPlacementVersion);
		return Task.Run(() =>
		{
			lock (_baiWindowPlacementGate)
			{
				if (version != Volatile.Read(in _baiWindowPlacementVersion))
				{
					return;
				}
				try
				{
					AtomicSettingsFile.Write(_baiWindowPlacementPath, json);
				}
				catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) ? true : false)
				{
				}
			}
		});
	}

	private void RememberBaiWindowResize()
	{
		if (WindowState == FormWindowState.Normal && _baiBoundsBeforeLog.HasValue)
		{
			_baiBoundsBeforeLog = new Rectangle(Location, new Size(Width, Math.Max(MinimumSize.Height, Height - _baiLogExpansionHeight)));
		}
		SaveBaiWindowPlacementAsync();
	}

	private bool TracksCollection(string id)
	{
		return _collectionSettings.AccountModeSettings.GetValueOrDefault(id)?.TrackExpansionCollection ?? _collectionSettings.TrackExpansionCollection;
	}

	private void CollectionChanged(string id)
	{
		if (!IsDisposed && !Disposing)
		{
			if (IsSelectedAccountDetails(id))
			{
				ShowCollection(id);
			}
			if (_baiPage == "details" && _baiDetailAccountId == id)
			{
				SendBaiState();
			}
		}
	}

	private async Task ObserveClientCollectionAsync(string id)
	{
		if (!TracksCollection(id) || IsBotRunning(id) || _packJobs.ContainsKey(id))
		{
			return;
		}
		ManagedClientIdentity owner = GetCurrentManagedClientIdentity(id);
		if ((object)owner == null || owner.StartedAtUtcTicks <= 0 || _collectionObservers.GetValueOrDefault(id) == owner || _collectionAttempts.GetValueOrDefault(id) == owner)
		{
			return;
		}
		_collectionObservers[id] = owner;
		using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(_accountDetailsCancellation.Token);
		deadline.CancelAfter(TimeSpan.FromMinutes(2.0));
		try
		{
			UnityBridgeClient client = new UnityBridgeClient(GetPipeName(id));
			DateTime? readySince = null;
			while (!deadline.IsCancellationRequested)
			{
				await Task.Delay(2500, deadline.Token);
				if (!TracksCollection(id) || IsBotRunning(id) || _packJobs.ContainsKey(id) || _collectionAttempts.GetValueOrDefault(id) == owner || GetCurrentManagedClientIdentity(id) != owner || !owner.IsRunning())
				{
					break;
				}
				BridgeResponse bridgeResponse = await client.SendAsync("mainMenuState", null, 5000, deadline.Token);
				if (bridgeResponse.Ok && ReadBridgeBoolean(bridgeResponse.Data, "activeGameplay"))
				{
					break;
				}
				if (!bridgeResponse.Ok || !ReadBridgeBoolean(bridgeResponse.Data, "ready"))
				{
					readySince = null;
					continue;
				}
				readySince.GetValueOrDefault();
				DateTime utcNow;
				if (!readySince.HasValue)
				{
					utcNow = DateTime.UtcNow;
					readySince = utcNow;
				}
				utcNow = DateTime.UtcNow;
				DateTime? dateTime = readySince;
				if (utcNow - dateTime < TimeSpan.FromSeconds(3.0))
				{
					continue;
				}
				if (!IsBotRunning(id) && !_packJobs.ContainsKey(id) && GetCurrentManagedClientIdentity(id) == owner)
				{
					await RefreshExpansionAsync(id, manual: false, deadline.Token);
				}
				break;
			}
		}
		catch (OperationCanceledException)
		{
		}
		catch (Exception ex2) when (!MemoryFailure.Is(ex2))
		{
			AppendLogThreadSafe(RuntimeLogFilter.AccountMarker(id) + " 等待收藏数据时已跳过本次统计，" + ex2.Message);
		}
		finally
		{
			if (_collectionObservers.GetValueOrDefault(id) == owner)
			{
				_collectionObservers.Remove(id);
			}
		}
	}

	private async Task RefreshExpansionAsync(string id, bool manual, CancellationToken token, bool afterOpening = false)
	{
		if (!TracksCollection(id) || _collectionReads.Contains(id) || (_packJobs.ContainsKey(id) && !afterOpening))
		{
			return;
		}
		ManagedClientIdentity owner = GetCurrentManagedClientIdentity(id);
		if (!manual && !afterOpening && _collectionAttempts.GetValueOrDefault(id) == owner)
		{
			return;
		}
		if (owner == null || !owner.IsRunning() || IsAccountDetailsAutomaticRefreshBlocked(id))
		{
			if (manual)
			{
				_collectionMessages[id] = ((owner == null || !owner.IsRunning()) ? "请先打开炉石并进入主界面" : "请在对局结束后刷新");
				CollectionChanged(id);
			}
			return;
		}
		_collectionAttempts[id] = owner;
		_collectionReads.Add(id);
		_collectionMessages[id] = "正在读取收藏…";
		CollectionChanged(id);
		using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
		deadline.CancelAfter(TimeSpan.FromSeconds(5.0));
		try
		{
			BridgeResponse bridgeResponse = await new UnityBridgeClient(GetPipeName(id)).SendAsync("expansionCollection", new
			{
				accountId = id,
				processId = owner.ProcessId,
				requireHub = !manual
			}, 4500, deadline.Token);
			if (!bridgeResponse.Ok)
			{
				throw new InvalidOperationException(bridgeResponse.Error);
			}
			ExpansionCollectionProgress progress = ExpansionCollectionProgress.FromBridge(bridgeResponse.Data);
			deadline.Token.ThrowIfCancellationRequested();
			if (TracksCollection(id) && !(GetCurrentManagedClientIdentity(id) != owner) && owner.IsRunning())
			{
				AccountProgressSummary summary = await Task.Run(() => _accountProgressCacheStore.SaveExpansionCollection(id, progress));
				if (!(GetCurrentManagedClientIdentity(id) != owner) && TracksCollection(id))
				{
					_collectionSuccess[id] = owner;
					UpdateAccountResourcesCell(id, summary);
					_collectionMessages.Remove(id);
					AppendLogThreadSafe($"{RuntimeLogFilter.AccountMarker(id)} {progress.Name} · {string.Join("，", progress.Labels())}");
				}
			}
		}
		catch (Exception ex) when (!MemoryFailure.Is(ex))
		{
			bool flag = ((ex is TimeoutException || ex is OperationCanceledException) ? true : false);
			string text = (flag ? "读取超时" : ex.Message);
			_collectionMessages[id] = "本次统计已跳过，" + text;
			AppendLogThreadSafe(RuntimeLogFilter.AccountMarker(id) + " 收藏进度 · " + _collectionMessages[id]);
		}
		finally
		{
			_collectionReads.Remove(id);
			if (_collectionMessages.GetValueOrDefault(id) == "正在读取收藏…")
			{
				_collectionMessages.Remove(id);
			}
			CollectionChanged(id);
		}
	}

	private void TogglePackOpening(string id)
	{
		if (_packJobs.TryGetValue(id, out CancellationTokenSource value))
		{
			value.Cancel();
			CancelAccountStart(id);
			_packMessages[id] = "正在取消，等待已提交的批次结算";
			CollectionChanged(id);
		}
		else
		{
			if (!_accountCache.TryGetValue(id, out LoginCredential account))
			{
				return;
			}
			if (IsBotRunning(id) || HasPendingAccountRecovery(id) || _accountStarts.ContainsKey(id) || _concurrencyQueue.ContainsKey(id))
			{
				MessageBox.Show(this, "请先停止当前账号的脚本或取消启动，再开启卡包。", "一键开启所有卡包", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
				return;
			}
			OpenAccountPacksAsync(account, (int count) => MessageBox.Show(this, $"账号 {GetAccountDisplayName(account)}（{account.Region}）\n\n本操作会开启当前账号{count}个卡包。\n优先开启追赶包，再开启其他传统卡包（含金色包）。同种每批最多 40 包。\n取消后不再提交下一批，已提交的整批无法撤回。", "一键开启所有卡包", MessageBoxButtons.OKCancel, MessageBoxIcon.Exclamation, MessageBoxDefaultButton.Button2) == DialogResult.OK);
		}
	}

	private async Task OpenAccountPacksAsync(LoginCredential account, Func<int, bool> confirm)
	{
		string id = account.Id;
		using (CancellationTokenSource job = CancellationTokenSource.CreateLinkedTokenSource(_recoveryCancellation.Token))
		{
			if (!_packJobs.TryAdd(id, job))
			{
				return;
			}
			CancellationToken ct = job.Token;
			try
			{
				Report("正在准备炉石主界面…");
				if (IsBotRunning(id) || _accountStarts.ContainsKey(id) || HasPendingAccountRecovery(id) || _concurrencyQueue.ContainsKey(id))
				{
					throw new InvalidOperationException("请先停止当前账号的脚本或取消启动。");
				}
				if (HasPendingDeckImport(id) || _pendingPowerAction != null || _collectionReads.Contains(id))
				{
					throw new InvalidOperationException("当前账号有其他操作正在进行，请稍后重试。");
				}
				bool flag = IsExpiredAccount(account);
				if (!flag)
				{
					flag = !(await EnsureLicenseValidForActionAsync("一键开启所有卡包"));
				}
				if (flag)
				{
					throw new InvalidOperationException("请检查账号与授权状态。");
				}
				ct.ThrowIfCancellationRequested();
				if (!IsClientRunning(id))
				{
					Report("正在启动当前账号的炉石，不启动脚本。");
					await StartAccountAsync(account, startBot: false, "一键开启所有卡包", ignoreScheduleWindow: true);
					if (!IsClientRunning(id))
					{
						CancelConcurrencyStart(id);
						throw new InvalidOperationException("炉石未能启动，请检查登录状态和并发名额。");
					}
				}
				ct.ThrowIfCancellationRequested();
				await _accountOperations.RunAsync(id, async (CancellationToken token) =>
				{
					ManagedClientIdentity owner = GetCurrentManagedClientIdentity(id);
					if (IsBotRunning(id) || owner == null || !owner.IsRunning())
					{
						throw new InvalidOperationException("客户端已变化或脚本正在运行，请停止脚本后重试。");
					}
					UnityBridgeClient client = new UnityBridgeClient(GetPipeName(id));
					BridgeResponse bridgeResponse = await client.SendAsync("matchmakingState", null, 5000, token);
					if (!bridgeResponse.Ok || ReadBridgeBoolean(bridgeResponse.Data, "isMatching"))
					{
						throw new InvalidOperationException("尚未退出匹配或客户端未就绪，请稍后重试。");
					}
					await WaitForAccountMainMenuAsync(account, client, "开包", token);
					if (_collectionAttempts.GetValueOrDefault(id) != owner)
					{
						await RefreshExpansionAsync(id, manual: false, token, afterOpening: true);
					}
					ManualPackOpening opener = new ManualPackOpening(client, id, owner.ProcessId);
					try
					{
						await opener.RunAsync((int count) =>
						{
							if (IsBotRunning(id) || GetCurrentManagedClientIdentity(id) != owner || !owner.IsRunning() || !_accountCache.ContainsKey(id))
							{
								throw new InvalidOperationException("账号状态已变化。");
							}
							return confirm(count);
						}, Report, token);
					}
					finally
					{
						if (opener.ConfirmedCount > 0 && !IsDisposed && !Disposing && !_recoveryCancellation.IsCancellationRequested && GetCurrentManagedClientIdentity(id) == owner)
						{
							await RefreshExpansionAsync(id, manual: false, _recoveryCancellation.Token, afterOpening: true);
						}
					}
				}, null, ct);
			}
			catch (OperationCanceledException) when (ct.IsCancellationRequested)
			{
				Report("开包已取消，未再提交新卡包。");
			}
			catch (Exception ex2) when (!MemoryFailure.Is(ex2))
			{
				Report("开包已停止，" + ex2.GetBaseException().Message);
			}
			finally
			{
				_packJobs.Remove(id);
				CollectionChanged(id);
				if (!IsDisposed && !Disposing && IsClientRunning(id) && !IsBotRunning(id))
				{
					RefreshAccountDetailsAsync(account, force: true);
				}
			}
		}
		void Report(string message)
		{
			_packMessages[id] = message;
			AppendLogThreadSafe(RuntimeLogFilter.AccountMarker(id) + " [开包] " + message);
			CollectionChanged(id);
		}
	}

	private CollectionView CollectionDetail(string id)
	{
		bool flag = TracksCollection(id);
		ExpansionCollectionProgress expansionCollectionProgress = ((!flag) ? null : _remoteProgressByAccountId.GetValueOrDefault(id)?.ExpansionCollection);
		CancellationTokenSource value;
		return new CollectionView(opening: _packJobs.TryGetValue(id, out value), hint: (!flag) ? "可在运行设置中开启收藏统计" : (_collectionMessages.GetValueOrDefault(id) ?? ((expansionCollectionProgress == null) ? "登录后自动统计，也可手动刷新" : $"更新于 {expansionCollectionProgress.UpdatedAtUtc.ToLocalTime():MM-dd HH:mm} · 同名卡只计一次")), enabled: flag, refreshing: _collectionReads.Contains(id), cancelling: value?.IsCancellationRequested ?? false, title: expansionCollectionProgress?.Name ?? "当前版本收藏", labels: expansionCollectionProgress?.Labels() ?? Array.Empty<string>(), packs: _packMessages.GetValueOrDefault(id) ?? "");
	}

	private Control BuildAccountCollectionCard()
	{
		TableLayoutPanel card = new TableLayoutPanel
		{
			Name = "AccountCollectionCard",
			ColumnCount = 1,
			RowCount = 2,
			Dock = DockStyle.Top,
			AutoSize = true,
			AutoSizeMode = AutoSizeMode.GrowAndShrink,
			Padding = new Padding(10, 6, 10, 6),
			Margin = new Padding(0, 8, 0, 10),
			BackColor = CardColor,
			BorderStyle = BorderStyle.FixedSingle
		};
		card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		FlowLayoutPanel header = Row(0);
		_collectionTitle = TextLabel(PrimaryTextColor, bold: true);
		_collectionHint = TextLabel(MutedTextColor, bold: false);
		_packStatusLabel = TextLabel(MutedTextColor, bold: false);
		_openPacksButton = CreateButton("一键开启所有卡包", PrimaryButtonColor);
		_openPacksButton.Name = "OpenAccountPacks";
		_openPacksButton.Click += (object? _, EventArgs _) =>
		{
			string selectedAccountDetailsId = GetSelectedAccountDetailsId();
			if (selectedAccountDetailsId != null)
			{
				TogglePackOpening(selectedAccountDetailsId);
			}
		};
		_refreshCollectionButton = CreateButton("刷新收藏", TealButtonColor);
		_refreshCollectionButton.Name = "RefreshExpansionCollection";
		_refreshCollectionButton.Click += async (object? _, EventArgs _) =>
		{
			string selectedAccountDetailsId = GetSelectedAccountDetailsId();
			if (selectedAccountDetailsId != null)
			{
				await RefreshExpansionAsync(selectedAccountDetailsId, manual: true, _accountDetailsCancellation.Token);
			}
		};
		Button[] array = new Button[2] { _openPacksButton, _refreshCollectionButton };
		foreach (Button obj in array)
		{
			obj.AutoSize = true;
			obj.Dock = DockStyle.None;
		}
		header.Controls.AddRange(new Control[5] { _collectionTitle, _openPacksButton, _refreshCollectionButton, _collectionHint, _packStatusLabel });
		FlowLayoutPanel flowLayoutPanel = Row(1);
		string[] array2 = new string[4] { "#475569", "#175BBB", "#8139B6", "#A65309" };
		for (int num = 0; num < array2.Length; num++)
		{
			Label label = TextLabel(ColorTranslator.FromHtml(array2[num]), bold: true);
			_rarityLabels.Add(label);
			flowLayoutPanel.Controls.Add(label);
		}
		header.SizeChanged += (object? _, EventArgs _) =>
		{
			Size size = new Size(Math.Max(100, header.ClientSize.Width - 24), 0);
			Label packStatusLabel = _packStatusLabel;
			Size maximumSize = (_collectionHint.MaximumSize = size);
			packStatusLabel.MaximumSize = maximumSize;
		};
		return card;
		FlowLayoutPanel Row(int row)
		{
			FlowLayoutPanel flowLayoutPanel2 = new FlowLayoutPanel
			{
				AutoSize = true,
				WrapContents = true,
				Dock = DockStyle.Top,
				Margin = Padding.Empty
			};
			card.RowStyles.Add(new RowStyle(SizeType.AutoSize));
			card.Controls.Add(flowLayoutPanel2, 0, row);
			return flowLayoutPanel2;
		}
		static Label TextLabel(Color color, bool bold)
		{
			return new Label
			{
				ForeColor = color,
				AutoSize = true,
				Margin = new Padding(6, 9, 10, 5),
				Font = new Font("Microsoft YaHei UI", bold ? 9.5f : 8.5f, bold ? FontStyle.Bold : FontStyle.Regular)
			};
		}
	}

	private void ShowCollection(string? id)
	{
		if (_openPacksButton != null && !_openPacksButton.IsDisposed)
		{
			CollectionView collectionView = ((id == null) ? null : CollectionDetail(id));
			_openPacksButton.Enabled = (object)collectionView != null && !collectionView.cancelling && !collectionView.refreshing;
			_openPacksButton.Text = (((object)collectionView != null && collectionView.opening) ? "取消开包" : "一键开启所有卡包");
			_openPacksButton.BackColor = (((object)collectionView != null && collectionView.opening) ? DangerButtonColor : PrimaryButtonColor);
			_refreshCollectionButton.Visible = collectionView?.enabled ?? false;
			_refreshCollectionButton.Enabled = (object)collectionView != null && !collectionView.refreshing && !collectionView.opening;
			_refreshCollectionButton.Text = (((object)collectionView != null && collectionView.refreshing) ? "正在刷新…" : "刷新收藏");
			_collectionTitle.Text = collectionView?.title ?? "卡包与收藏";
			_collectionHint.Text = collectionView?.hint ?? "请先选择账号";
			_packStatusLabel.Text = collectionView?.packs ?? "";
			for (int i = 0; i < _rarityLabels.Count; i++)
			{
				string text = collectionView?.labels.ElementAtOrDefault(i);
				_rarityLabels[i].Text = text ?? "";
				_rarityLabels[i].Visible = text != null;
			}
		}
	}

	private bool IsConcurrencyStartCurrent(string accountId)
	{
		if (!_shutdownCloseInProgress && _pendingPowerAction == null)
		{
			if (!(_concurrencyDequeuingAccount != accountId))
			{
				return _concurrencyDequeuingRevision == _concurrencyCancellationRevisions.GetValueOrDefault(accountId);
			}
			return true;
		}
		return false;
	}

	private static long GetControllerStartTime()
	{
		using Process process = Process.GetCurrentProcess();
		return process.StartTime.ToUniversalTime().Ticks;
	}

	private Control BuildConcurrencyControl()
	{
		FlowLayoutPanel flowLayoutPanel = new FlowLayoutPanel
		{
			Name = "ConcurrencyControl",
			AutoSize = true,
			AutoSizeMode = AutoSizeMode.GrowAndShrink,
			WrapContents = false,
			Margin = new Padding(6, 4, 6, 4),
			Padding = new Padding(8, 3, 8, 3),
			BackColor = StatusReadyBackColor
		};
		maxConcurrentClientsCheckBox = CreateCheckBox("最大并发");
		maxConcurrentClientsCheckBox.Name = "MaxConcurrentClientsCheckBox";
		maxConcurrentClientsCheckBox.Dock = DockStyle.None;
		maxConcurrentClientsCheckBox.AutoSize = true;
		maxConcurrentClientsCheckBox.Checked = true;
		maxConcurrentClientsCheckBox.Margin = new Padding(0, 3, 4, 0);
		maxConcurrentClientsNumeric = new NumericUpDown
		{
			Name = "MaxConcurrentClientsNumeric",
			Minimum = 1m,
			Maximum = 500m,
			Value = 1m,
			Width = 62,
			Margin = new Padding(0, 0, 3, 0),
			TextAlign = HorizontalAlignment.Center
		};
		flowLayoutPanel.Controls.Add(maxConcurrentClientsCheckBox);
		flowLayoutPanel.Controls.Add(maxConcurrentClientsNumeric);
		flowLayoutPanel.Controls.Add(new Label
		{
			AutoSize = true,
			Text = "个",
			Margin = new Padding(0, 4, 0, 0)
		});
		uiToolTip.SetToolTip(flowLayoutPanel, "包含启动中及仅开炉石的账号。满额自动排队；取消勾选后仍受每台设备的并发上限限制。");
		maxConcurrentClientsCheckBox.CheckedChanged += ConcurrencySettingsChanged;
		maxConcurrentClientsNumeric.ValueChanged += ConcurrencySettingsChanged;
		return flowLayoutPanel;
	}

	private void LoadConcurrencySettings(BotSettings settings)
	{
		_loadingConcurrency = true;
		try
		{
			int num = Math.Max(1, _localSession?.MaxConcurrentClients ?? 1);
			maxConcurrentClientsCheckBox.Checked = settings.EnableMaxConcurrentClients;
			maxConcurrentClientsNumeric.Maximum = num;
			maxConcurrentClientsNumeric.Value = Math.Clamp(settings.MaxConcurrentClients ?? num, 1, num);
			maxConcurrentClientsNumeric.Enabled = maxConcurrentClientsCheckBox.Checked;
			UpdateConcurrencyStatus();
		}
		finally
		{
			_loadingConcurrency = false;
		}
	}

	private void ConcurrencySettingsChanged(object? sender, EventArgs e)
	{
		if (!_loadingConcurrency)
		{
			maxConcurrentClientsNumeric.Enabled = maxConcurrentClientsCheckBox.Checked;
			SaveSettings(LoadSettings() with
			{
				EnableMaxConcurrentClients = maxConcurrentClientsCheckBox.Checked,
				MaxConcurrentClients = (int)maxConcurrentClientsNumeric.Value
			});
			UpdateConcurrencyStatus();
		}
	}

	private void RefreshConcurrencyLicense()
	{
		if (maxConcurrentClientsNumeric != null)
		{
			BotSettings botSettings = LoadSettings();
			LoadConcurrencySettings(botSettings);
			LocalRuntimeSession localSession = _localSession;
			if ((object)localSession != null && localSession.Valid && localSession.MaxConcurrentClients > 0 && botSettings.MaxConcurrentClients != (int)maxConcurrentClientsNumeric.Value)
			{
				SaveSettings(botSettings with
				{
					MaxConcurrentClients = (int)maxConcurrentClientsNumeric.Value
				});
			}
		}
	}

	private void UpdateConcurrencyStatus()
	{
		if (concurrencyStatusLabel != null)
		{
			concurrencyStatusLabel.Text = $"并发上限 {_localSession?.MaxConcurrentClients ?? 0} 个 / 设备 · 等待 {_concurrencyQueue.Count} 个";
		}
	}

	private async Task<bool> TryAcquireClientCapacityAsync(LoginCredential account)
	{
		_clientAdmissionWaitReasons.Remove(account.Id);
		LocalRuntimeSession session = _localSession;
		// [解锁版] 本地会话不会刷新 CheckedAtUtc，跳过“等待会话恢复”整段
		if (session == null || session.MaxConcurrentClients < 1 || session.ConcurrencyLicenseId <= 0)
		{
			return WaitFor("等待本地会话");
		}
		DeviceClientConcurrency store = new DeviceClientConcurrency(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HsAuto", "Concurrency"), session.ConcurrencyLicenseId);
		int localLimit = EffectiveLocalConcurrency;
		int pid = _managedProcessIds.GetValueOrDefault(account.Id);
		long started = 0L;
		if (pid > 0)
		{
			try
			{
				using Process process = Process.GetProcessById(pid);
				started = process.StartTime.ToUniversalTime().Ticks;
			}
			catch (ArgumentException)
			{
				pid = 0;
			}
			catch (InvalidOperationException)
			{
				pid = 0;
			}
		}
		try
		{
			if (!(await Task.Run(() => store.TryAcquire(_concurrencyOwner, account.Id, Environment.ProcessId, _controllerStarted, session.MaxConcurrentClients, session.ConcurrencyPolicyIssuedAt, localLimit, pid, started))).Allowed)
			{
				return WaitFor("等待并发名额");
			}
			_concurrencyStores[account.Id] = store;
			return true;
		}
		catch (Exception ex3) when ((ex3 is IOException || ex3 is UnauthorizedAccessException || ex3 is JsonException) ? true : false)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 并发名额暂不可用：{ex3.Message}");
			return WaitFor("等待本机并发记录恢复");
		}
		bool WaitFor(string reason)
		{
			_clientAdmissionWaitReasons[account.Id] = reason;
			return false;
		}
	}

	private async Task BindClientCapacityAsync(string accountId, Process process)
	{
		if (!_concurrencyStores.TryGetValue(accountId, out DeviceClientConcurrency store))
		{
			throw new InvalidOperationException("启动客户端前必须取得并发名额。");
		}
		int pid = process.Id;
		long started = process.StartTime.ToUniversalTime().Ticks;
		await Task.Run(() =>
		{
			store.BindProcess(_concurrencyOwner, accountId, pid, started);
		});
	}

	private async Task ReleaseIdleClientCapacityAsync(string accountId)
	{
		if (!_concurrencyStores.TryGetValue(accountId, out DeviceClientConcurrency store) || IsClientRunning(accountId))
		{
			return;
		}
		try
		{
			await Task.Run(() =>
			{
				store.ReleaseIfIdle(_concurrencyOwner, accountId);
			});
		}
		catch (Exception ex)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 并发记录将在下次启动时复核：{ex.Message}");
		}
	}

	private void QueueConcurrencyStart(LoginCredential account, bool startBot, string source, bool ignoreSchedule)
	{
		if (!_shutdownCloseInProgress)
		{
			if (!_concurrencyQueue.TryGetValue(account.Id, out QueuedClientStart value))
			{
				value = new QueuedClientStart(++_concurrencySequence, startBot, source, ignoreSchedule, startBot && account.AutoRunEnabled, _concurrencyCancellationRevisions.GetValueOrDefault(account.Id));
				_concurrencyQueue.Add(account.Id, value);
				AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 已进入启动等待队列：{ClientAdmissionWaitReason(account.Id)}，条件恢复后自动启动。");
			}
			else if (startBot && !value.StartBot)
			{
				_concurrencyQueue[account.Id] = value with
				{
					StartBot = true,
					Source = source,
					IgnoreSchedule = ignoreSchedule,
					RequiresAutoRun = account.AutoRunEnabled
				};
			}
			SetAccountRowStatus(account.Id, ConcurrencyWaitText(account.Id));
			UpdateConcurrencyStatus();
		}
	}

	private string ConcurrencyWaitText(string accountId)
	{
		if (!_concurrencyQueue.TryGetValue(accountId, out QueuedClientStart item))
		{
			return ClientAdmissionWaitReason(accountId);
		}
		return $"{ClientAdmissionWaitReason(accountId)} · 第 {Enumerable.Count(_concurrencyQueue.Values, (QueuedClientStart q) => q.Order <= item.Order)} 位";
	}

	private string ClientAdmissionWaitReason(string accountId)
	{
		return _clientAdmissionWaitReasons.GetValueOrDefault(accountId, "等待并发名额");
	}

	private void CancelConcurrencyStart(string accountId)
	{
		_concurrencyCancellationRevisions[accountId] = _concurrencyCancellationRevisions.GetValueOrDefault(accountId) + 1;
		_concurrencyQueue.Remove(accountId);
		_clientAdmissionWaitReasons.Remove(accountId);
		UpdateConcurrencyStatus();
	}

	private async Task ProcessConcurrencyQueueAsync()
	{
		if (_concurrencyQueueBusy || _concurrencyQueue.Count == 0 || _shutdownCloseInProgress || _hearthstoneUpdatePaused || _requiredUpdateVersion != null || _updateRestartRequested)
		{
			return;
		}
		_concurrencyQueueBusy = true;
		try
		{
			KeyValuePair<string, QueuedClientStart>[] array = _concurrencyQueue.OrderBy((KeyValuePair<string, QueuedClientStart> p) => p.Value.Order).ToArray();
			for (int num = 0; num < array.Length; num++)
			{
				KeyValuePair<string, QueuedClientStart> keyValuePair = array[num];
				if (!_concurrencyQueue.TryGetValue(keyValuePair.Key, out QueuedClientStart queued) || queued != keyValuePair.Value)
				{
					continue;
				}
				LoginCredential account = LoginCredentialStore.LoadById(keyValuePair.Key);
				if (account == null || !account.HasToken || GameAccountRestrictionClassifier.IsRestrictedState(account.GameAccountRestrictionState) || (queued.RequiresAutoRun && (!account.AutoRunEnabled || !_scheduleArmedAccountIds.Contains(account.Id))) || (queued.StartBot && account.AutoRunEnabled && !queued.IgnoreSchedule && !HasOneGameStopRequest(account.Id) && !IsAccountWithinSchedule(account, DateTime.Now.TimeOfDay)))
				{
					CancelConcurrencyStart(keyValuePair.Key);
					CancelOneGameStopRequest(keyValuePair.Key);
				}
				else
				{
					if (HasPendingAccountRecovery(account.Id) || (!string.IsNullOrEmpty(account.GoldStudioMetadata) && (!GoldStudioWithinSlot(account) || !GoldStudioHasStartCapacity(account))))
					{
						continue;
					}
					if (!(await TryAcquireClientCapacityAsync(account)))
					{
						break;
					}
					if (!_concurrencyQueue.TryGetValue(account.Id, out QueuedClientStart value) || value.Revision != queued.Revision)
					{
						await ReleaseIdleClientCapacityAsync(account.Id);
						continue;
					}
					queued = value;
					_concurrencyQueue.Remove(account.Id);
					_clientAdmissionWaitReasons.Remove(account.Id);
					UpdateConcurrencyStatus();
					_concurrencyDequeuingAccount = account.Id;
					_concurrencyDequeuingRevision = queued.Revision;
					try
					{
						await StartAccountAsync(account, queued.StartBot, queued.Source + "（并发排队完成）", queued.IgnoreSchedule);
					}
					finally
					{
						_concurrencyDequeuingAccount = null;
						ClearUnstartedOneGameStop(account.Id);
						await ReleaseIdleClientCapacityAsync(account.Id);
					}
					queued = null;
				}
			}
		}
		finally
		{
			_concurrencyQueueBusy = false;
		}
	}

	private bool CanUseConstructedStrategy(string? strategyName)
	{
		if (!string.Equals(strategyName, "NeteaseFileConstructed", StringComparison.OrdinalIgnoreCase) && !string.Equals(strategyName, "NeteaseNativeConstructed", StringComparison.OrdinalIgnoreCase))
		{
			if (string.Equals(strategyName, "NeteaseDirectConstructed", StringComparison.OrdinalIgnoreCase))
			{
				return CanUseStrongAi20;
			}
			return true;
		}
		return CanUseStrongAi30;
	}

	public Form1(string? startupAccountId = null, bool updatePluginOnStartup = true, bool startRuntimeServices = true, LocalRuntimeSession? localSession = null, LogCleanupResult startupLogCleanup = default(LogCleanupResult), MatchHistoryStore? matchHistoryStore = null, Func<string, string>? bridgePipeNameResolver = null, HearthstoneTrafficCaptureStore? trafficCaptureStore = null)
	{
		_accountRecoveryWorkflow = new AccountRecoveryWorkflow(_accountOperations);
		_startupAccountId = startupAccountId;
		_updatePluginOnStartup = updatePluginOnStartup;
		_startRuntimeServices = startRuntimeServices;
		_trafficCaptureStore = null;
		_matchHistoryStore = matchHistoryStore ?? new MatchHistoryStore(MatchHistoryStore.DefaultPath);
		_bridgePipeNameResolver = bridgePipeNameResolver;
		_localSession = localSession;
		_studioSyncClient = new StudioSyncClient(_httpClient, BuildRemoteSyncRequest, ApplyRemoteAccountMappings, message => { });
		InitializeGoldStudio();
		InitializeComponent();
		WireRuntimeModeSettingsAutoSave();
		InitializeAccountDetails();
		InitializeMatchHistory();
		InitializeTabRepaintProtection();
		MouseDown += (object? _, MouseEventArgs _) =>
		{
			CommitAndReleaseAccountGridEdit();
		};
		AttachAccountGridCommitHandlers(this);
		_schedulerTimer.Tick += SchedulerTimer_Tick;
		_runtimeSnapshotTimer.Tick += (object? _, EventArgs _) =>
		{
			RefreshRuntimeSnapshotUi();
		};
		_runtimeSnapshotTimer.Start();
		if (_startRuntimeServices)
		{
			StartRecoveryServer();
		}
		Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath));
		_appLogWriterTask = Task.Run((Func<Task?>)ProcessAppLogQueueAsync);
		LoadSettingsIntoUi();
		startupLogCleanup += StartupLogMaintenance.CleanupHearthstoneLogs(_hearthstoneRoot, DateTime.UtcNow);
		AppendLog($"[{DateTime.Now:HH:mm:ss}] 启动缓存/日志清理完成：处理文件 {startupLogCleanup.DeletedFileCount} 个，释放 {FormatByteSize(startupLogCleanup.FreedBytes)}" + ((startupLogCleanup.FailureCount > 0) ? $"，{startupLogCleanup.FailureCount} 个文件暂时无法处理。" : "。"));
		UpdateRuntimeUi();
		RefreshAccountUi();
		InitializeAccountBackups();
		InitializeStudioSyncAsync();
		if (_startRuntimeServices)
		{
			RefreshStatusAsync();
		}
		InitializeBaiUi();
	}

	protected override async void OnShown(EventArgs e)
	{
		base.OnShown(e);
		AppendLog($"[{DateTime.Now:HH:mm:ss}] 控制台已启动。恢复模式: {!string.IsNullOrWhiteSpace(_startupAccountId)}");
		if (!_startRuntimeServices)
		{
			return;
		}
		if (IsDisposed || Disposing || _shutdownCloseInProgress)
		{
			return;
		}
		try
		{
			WindowsStartupRegistration.SetEnabled(LoadSettings().StartWithWindows, RuntimeImageLauncher.CanonicalExecutablePath, preserveOtherInstallation: true);
		}
		catch (Exception ex)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 同步开机自动启动失败：{ex.Message}");
		}
		bool flag = await EnforceRuntimePolicyIfDueAsync();
		_startupUpdateCheckComplete = true;
		if (!flag)
		{
			return;
		}
		string error = null;
		if (AppUpdateLauncher.TryContinuePendingUpdate(Environment.ProcessId, out error))
		{
			_updateRestartRequested = true;
			BeginInvoke(Application.Exit);
			return;
		}
		if (!string.IsNullOrWhiteSpace(error))
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 自动更新重试启动失败：{error}");
			AutomaticUpdateRetryState automaticUpdateRetryState = AutomaticUpdateRetryStateStore.TryRead();
			if ((object)automaticUpdateRetryState != null && automaticUpdateRetryState.Required)
			{
				_requiredUpdateVersion = CurrentApplicationVersion;
				try
				{
					_requiredUpdateVersion = JsonSerializer.Deserialize<UpdateManifest>(automaticUpdateRetryState.ManifestJson, HsAutoUpdateChecker.CreateJsonOptions())?.Version ?? CurrentApplicationVersion;
				}
				catch (JsonException)
				{
				}
				ScheduleRequiredUpdateRetry("更新器启动失败");
				return;
			}
		}
		await CheckForAppUpdateOnStartupAsync();
		if (_updateRestartRequested || _requiredUpdateVersion != null)
		{
			return;
		}
		if (await HandleGameUpdateTimerAsync())
		{
			_schedulerTimer.Start();
			return;
		}
		if (_updatePluginOnStartup)
		{
			try
			{
				await UpdatePluginOnAppStartupAsync();
			}
			catch (Exception ex3)
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] 启动时自动更新插件失败: {ex3.Message}");
				MessageBox.Show(this, "启动时自动更新炉石插件失败：" + ex3.Message + "\n\n启动账号时程序会再次尝试更新。", "插件自动更新失败", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
			}
		}
		DeleteLegacyBattleNetMaintenanceState();
		_schedulerTimer.Start();
		if (!string.IsNullOrWhiteSpace(_startupAccountId))
		{
			try
			{
				foreach (string id in _startupAccountId.Split(','))
					await RecoverAfterControllerRestartAsync(id);
				return;
			}
			catch (Exception ex4)
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] [Watchdog] 启动恢复失败: {ex4.Message}");
				return;
			}
		}
		await EvaluateScheduleAsync();
	}

	protected override async void OnFormClosing(FormClosingEventArgs e)
	{
		if (_shutdownCloseInProgress)
		{
			base.OnFormClosing(e);
			return;
		}
		e.Cancel = true;
		_shutdownCloseInProgress = true;
		_baiStartupReady?.TrySetCanceled();
		_baiUiTimer.Stop();
		Enabled = false;
		_schedulerTimer.Stop();
		_requiredUpdateRetryTimer?.Stop();
		_requiredUpdateRetryTimer?.Dispose();
		_runtimeSnapshotTimer.Stop();
		_accountBackupTimer?.Stop();
		_accountBackupTimer?.Dispose();
		CancelAllBotSessions();
		StopAllWatchdogs();
		_recoveryCancellation.Cancel();
		_appLogChannel.Writer.TryComplete();
		try
		{
			await SaveBaiWindowPlacementAsync();
			await RestoreManualTrafficCaptureContextsForRunningClientsAsync();
			await _studioSyncClient.DisposeAsync();
		}
		finally
		{
			if (_trafficCaptureStore != null)
			{
				await _trafficCaptureStore.DisposeAsync();
			}
			_httpClient.Dispose();
			if (!IsDisposed && IsHandleCreated)
			{
				BeginInvoke(Close);
			}
		}
	}

	private async void StartAllAccountsButton_Click(object? sender, EventArgs e)
	{
		IReadOnlyList<LoginCredential> accounts = GetCheckedAccounts();
		if (accounts.Count == 0)
		{
			MessageBox.Show(this, "请先在账号列表左侧勾选要启动的账号。", "启动勾选账号", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
			tabControl.SelectedTab = accountsTab;
		}
		else
		{
			if (!(await EnsureLicenseValidForActionAsync("启动勾选账号")))
			{
				return;
			}
			BotSettings settings = ReadSettingsFromUi() with
			{
				EnableRunSchedule = true,
				AutoStartWithinSchedule = false
			};
			SaveSettings(settings);
			string[] array = (from account in accounts
				where !account.HasToken
				select account.Account).ToArray();
			if (array.Length != 0)
			{
				MessageBox.Show(this, "以下账号尚未绑定 Token，已跳过：\n\n" + string.Join("\n", array) + "\n\n请使用“内嵌网页登录”完成绑定后再启动。", "账号未绑定 Token", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
			}
			string originalButtonText = startAllAccountsButton.Text;
			startAllAccountsButton.Enabled = false;
			startAllAccountsButton.Text = "启动中...";
			try
			{
				foreach (LoginCredential item in accounts.Where((LoginCredential item) => item.HasToken))
				{
					LoginCredential loginCredential = PrepareManualScriptStart(item);
					if (loginCredential.AutoRunEnabled)
					{
						ArmScheduleForAccount(loginCredential);
						if (!IsAccountWithinSchedule(loginCredential, DateTime.Now.TimeOfDay))
						{
							AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(loginCredential)} 当前不在运行时段 {FormatAccountSchedule(loginCredential)}，已等待到点自动启动。");
							SetAccountRowStatus(loginCredential.Id, BuildScheduleWaitText(loginCredential));
							continue;
						}
					}
					SetAccountRowStatus(loginCredential.Id, "排队启动中...");
					await StartAccountAsync(loginCredential, startBot: true, "启动勾选账号");
				}
			}
			finally
			{
				startAllAccountsButton.Enabled = true;
				startAllAccountsButton.Text = originalButtonText;
			}
			settings = WithScheduleArmedAccountIds(settings);
			SaveSettings(settings);
			UpdateScheduleLabels(settings);
			RefreshAccountUi(GetSelectedAccount()?.Id);
			await RefreshStatusAsync();
		}
	}

	private async Task StartSelectedAccountAsync(bool startBot, string source)
	{
		LoginCredential selectedAccount = GetSelectedAccount();
		if (selectedAccount == null)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 请先在“账号控制台”中通过“内嵌网页登录”添加账号。");
			tabControl.SelectedTab = accountsTab;
		}
		else
		{
			LoginCredentialStore.SelectAccount(selectedAccount.Id);
			await StartAccountAsync(selectedAccount, startBot, source);
		}
	}

	private async Task StartAccountAsync(LoginCredential account, bool startBot, string source, bool ignoreScheduleWindow = false)
	{
		if (_packJobs.ContainsKey(account.Id) && source != "一键开启所有卡包")
		{
			AppendLog("[" + GetLogAccount(account) + "] 正在开包，请先取消开包再启动。");
		}
		else
		{
			if (HasPendingDeckImport(account.Id) && source != "静默导入卡组")
			{
				return;
			}
			_manualScheduleResumeNotBeforeUtc.Remove(account.Id);
			CancelAccountStart(account.Id);
			CancelAccountRecovery(account.Id);
			using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(_recoveryCancellation.Token);
			_accountStarts[account.Id] = cancellation;
			try
			{
				await StartAccountWithGameUpdateAsync(account, startBot, source, ignoreScheduleWindow, cancellation.Token);
			}
			finally
			{
				if (_accountStarts.TryGetValue(account.Id, out CancellationTokenSource value) && value == cancellation)
				{
					_accountStarts.Remove(account.Id);
				}
			}
		}
	}

	private async Task StartAccountCoreAsync(LoginCredential account, bool startBot, string source, bool ignoreScheduleWindow = false, CancellationToken cancellationToken = default(CancellationToken))
	{
		cancellationToken.ThrowIfCancellationRequested();
		if (IsExpiredAccount(account))
		{
			SetAccountRowStatus(account.Id, "账号已到期，等待云端归档后移除");
			return;
		}
		if (string.IsNullOrEmpty(account.GoldStudioMetadata))
		{
			try
			{
				await StartAccountCoreImplementationAsync(account, startBot, source, ignoreScheduleWindow, cancellationToken);
			}
			finally
			{
				await ReleaseIdleClientCapacityAsync(account.Id);
			}
			return;
		}
		if (!GoldStudioWithinSlot(account) || !GoldStudioHasStartCapacity(account))
		{
			SetAccountRowStatus(account.Id, "金币工作室等待运行时段、云端连接或并发名额");
			return;
		}
		_goldStudioStarting.Add(account.Id);
		try
		{
			await StartAccountCoreImplementationAsync(account, startBot, source, ignoreScheduleWindow, cancellationToken);
		}
		finally
		{
			_goldStudioStarting.Remove(account.Id);
			await ReleaseIdleClientCapacityAsync(account.Id);
		}
	}

	private async Task StartAccountCoreImplementationAsync(LoginCredential account, bool startBot, string source, bool ignoreScheduleWindow, CancellationToken cancellationToken)
	{
		if (!string.IsNullOrEmpty(account.GoldStudioMetadata) && !GoldStudioWithinSlot(account))
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] [{GetLogAccount(account)}] 金币工作室未授权运行、当前时段未开始或正在等待完成回执。");
		}
		else
		{
			if (!(await EnsureLicenseValidForActionAsync(source)))
			{
				return;
			}
			cancellationToken.ThrowIfCancellationRequested();
			BotSettings settings = ReadSettingsFromUi();
			if (startBot && account.AutoRunEnabled)
			{
				settings = settings with
				{
					EnableRunSchedule = true,
					AutoStartWithinSchedule = false
				};
			}
			if (startBot && account.AutoRunEnabled)
			{
				ArmScheduleForAccount(account);
				settings = WithScheduleArmedAccountIds(settings);
			}
			SaveSettings(settings);
			UpdateScheduleLabels(settings);
			AppendLog($"[{DateTime.Now:HH:mm:ss}] {source}: {GetLogAccount(account)} ({account.Region})");
			if (startBot && account.AutoRunEnabled && !ignoreScheduleWindow && !HasOneGameStopRequest(account.Id) && !IsAccountWithinSchedule(account, DateTime.Now.TimeOfDay))
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 当前不在运行时段 {FormatAccountSchedule(account)}，已加入定时接管并等待到点启动。");
				SetAccountRowStatus(account.Id, BuildScheduleWaitText(account));
				return;
			}
			if (startBot && IsBotRunning(account.Id))
			{
				await TryGetBridgeInfoAsync(account);
				cancellationToken.ThrowIfCancellationRequested();
				if (!TryGetBotSession(account.Id, out BotAccountSession session) || (session.Snapshot.ConnectionState != ClientConnectionState.Disconnected && !ClientRecoveryPolicy.IsDelayedClientDisconnectStatus(session.Snapshot.Status) && session.Client.IsRunning()))
				{
					AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 的脚本已在运行，已忽略重复启动。");
					return;
				}
				AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 的客户端已离线，按启动请求立即重建客户端并接管脚本。");
				ManagedClientIdentity client = session.Client;
				session.Cancellation.Cancel();
				StopWatchdog(account.Id);
				await StopClientForRecoveryIdentityAsync(account, client);
				await StopBotForAccountAsync(account.Id);
			}
			bool flag = !IsClientRunning(account.Id) && _concurrencyQueue.Count > 0 && _concurrencyDequeuingAccount != account.Id;
			if (!flag)
			{
				flag = !(await TryAcquireClientCapacityAsync(account));
			}
			if (flag)
			{
				QueueConcurrencyStart(account, startBot, source, ignoreScheduleWindow);
				return;
			}
			string trafficCaptureAutomationSessionId = (startBot ? Guid.NewGuid().ToString("N") : "");
			if (!IsConcurrencyStartCurrent(account.Id))
			{
				return;
			}
			cancellationToken.ThrowIfCancellationRequested();
			if (!(await EnsureClientForAccountAsync(account, cancellationToken, startBot, startBot, trafficCaptureAutomationSessionId)))
			{
				return;
			}
			if (!(await EnsureTrafficCaptureReadyForAccountAsync(account, settings, startBot, trafficCaptureAutomationSessionId, startBot ? "脚本启动" : "仅启动炉石", logSuccess: true, cancellationToken)))
			{
				if (startBot)
				{
					await TryRestoreManualTrafficCaptureContextAsync(account.Id);
				}
				return;
			}
			if (startBot)
			{
				bool botStarted = false;
				try
				{
					LoginCredential refreshedAccount = LoginCredentialStore.LoadById(account.Id) ?? account;
					if (refreshedAccount.HasToken)
					{
						NewcomerEligibilityProbeResult newcomerEligibilityProbeResult = await EnsureNewcomerTutorialEligibilityAsync(refreshedAccount, cancellationToken);
						if (!newcomerEligibilityProbeResult.Ready)
						{
							await RefreshStatusAsync();
							return;
						}
						refreshedAccount = newcomerEligibilityProbeResult.Account;
						if (!refreshedAccount.NewcomerTutorialEnabled && UsesNeteaseBoxInOriginalAccountMode(refreshedAccount, LoginCredentialStore.GetActiveSchedulePeriod(refreshedAccount, DateTime.Now.TimeOfDay)) && !IsNeteaseBoxChannelOwnedByAnotherAccount(refreshedAccount.Id) && _managedProcessIds.TryGetValue(refreshedAccount.Id, out var value) && NeteaseBoxTargetBinding.Inspect(value) == NeteaseBoxTargetBindingState.TargetIsNotNewestClient)
						{
							AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(refreshedAccount)} 的盒子覆盖层未绑定本账号，且目标炉石 PID={value} 不是最新客户端；正在完全关闭盒子并只重启本账号炉石，" + "随后由脚本启动盒子并验收账号绑定，其他账号保持运行。");
							await NeteaseBoxRecommendationSource.StopAllBoxProcessesAsync(cancellationToken);
							await StopClientForAccountAsync(refreshedAccount);
							await Task.Delay(1200, cancellationToken);
							if (!(await EnsureClientForAccountAsync(refreshedAccount, cancellationToken, stopUnauthenticatedClientOnFailure: true, trafficCaptureAutomationActive: true, trafficCaptureAutomationSessionId)))
							{
								return;
							}
						}
						botStarted = await StartBotForAccountWithTrafficCaptureContextAsync(refreshedAccount, preserveConstructedBoxRecoveryState: false, newcomerEligibilityChecked: true, trafficCaptureAutomationSessionId, trafficCaptureContextAlreadyActive: true, cancellationToken);
					}
				}
				finally
				{
					if (!botStarted)
					{
						await TryRestoreManualTrafficCaptureContextAsync(account.Id);
					}
				}
			}
			if (!startBot && source != "一键开启所有卡包")
			{
				ObserveClientCollectionAsync(account.Id);
			}
			await RefreshStatusAsync();
		}
	}

	private Task<bool> EnsureClientForAccountAsync(LoginCredential account)
	{
		return EnsureClientForAccountAsync(account, CancellationToken.None);
	}

	private async Task<bool> EnsureClientForAccountAsync(LoginCredential account, CancellationToken cancellationToken, bool stopUnauthenticatedClientOnFailure = false, bool trafficCaptureAutomationActive = false, string? trafficCaptureAutomationSessionId = null)
	{
		if (!IsConcurrencyStartCurrent(account.Id))
		{
			return false;
		}
		if (!(await TryAcquireClientCapacityAsync(account)))
		{
			if (GoldStudioItem(account)?.State != "finalizing")
			{
				QueueConcurrencyStart(account, trafficCaptureAutomationActive | stopUnauthenticatedClientOnFailure, "等待并发后启动", ignoreSchedule: false);
			}
			return false;
		}
		bool result;
		try
		{
			bool ready = await EnsureClientForAccountCoreAsync(account, cancellationToken, stopUnauthenticatedClientOnFailure, trafficCaptureAutomationActive, trafficCaptureAutomationSessionId);
			if (ready)
			{
				await ApplyClientBattlegroundsAccelerationAsync(account.Id, LoadSettings(), cancellationToken);
			}
			result = ready;
		}
		finally
		{
			if (_managedProcessIds.TryGetValue(account.Id, out var value))
			{
				try
				{
					using Process process = Process.GetProcessById(value);
					if (!process.HasExited)
					{
						await BindClientCapacityAsync(account.Id, process);
					}
				}
				catch (ArgumentException)
				{
				}
				catch (InvalidOperationException)
				{
				}
				catch (Exception ex3) when ((ex3 is IOException || ex3 is UnauthorizedAccessException) ? true : false)
				{
					AppendLog($"[{DateTime.Now:HH:mm:ss}] 已保留客户端并发名额，将在下次接管时复核：{ex3.Message}");
				}
			}
			await ReleaseIdleClientCapacityAsync(account.Id);
		}
		return result;
	}

	private async Task<bool> EnsureClientForAccountCoreAsync(LoginCredential account, CancellationToken cancellationToken, bool stopUnauthenticatedClientOnFailure, bool trafficCaptureAutomationActive, string? trafficCaptureAutomationSessionId)
	{
		if (_hearthstoneUpdatePaused && _hearthstoneRestoringAccountId != account.Id)
		{
			return false;
		}
		BridgeInstanceInfo existing = await TryGetBridgeInfoAsync(account);
		if (existing?.DuplicateLoginDetected ?? false)
		{
			ManagedClientIdentity identity = ManagedClientIdentity.Capture(existing.ProcessId);
			await StopClientForRecoveryIdentityAsync(account, identity);
			existing = null;
		}
		if (existing != null)
		{
			if (existing.GameUpdateRequired)
			{
				return false;
			}
			if (IsBridgeAuthenticated(existing))
			{
				_managedProcessIds[account.Id] = existing.ProcessId;
				_connectedClientAccountIds.Add(account.Id);
				ClearStoredGameAccountRestrictionAfterAuthentication(account);
				return true;
			}
			if (!IsBridgeCredentialFailure(existing))
			{
				_managedProcessIds[account.Id] = existing.ProcessId;
				_connectedClientAccountIds.Add(account.Id);
				Stopwatch authenticationWait = Stopwatch.StartNew();
				while (authenticationWait.Elapsed < TimeSpan.FromSeconds(150.0))
				{
					await Task.Delay(1000, cancellationToken);
					existing = await TryGetBridgeInfoAsync(account);
					if (existing == null)
					{
						break;
					}
					if (existing.GameUpdateRequired)
					{
						return false;
					}
					if (await RejectDuplicateLoginDuringStartupAsync(account, existing, stopUnauthenticatedClientOnFailure))
					{
						return false;
					}
					if (IsBridgeAuthenticated(existing))
					{
						ClearStoredGameAccountRestrictionAfterAuthentication(account);
						return true;
					}
					if (IsBridgeCredentialFailure(existing))
					{
						await HandleBridgeCredentialFailureAsync(account, existing);
						return false;
					}
					await TryContinueLoginLegalChallengeAsync(account, existing, cancellationToken);
				}
				if (stopUnauthenticatedClientOnFailure)
				{
					await StopUnauthenticatedClientForRetryAsync(account, "的客户端桥接尚未认证");
				}
				else
				{
					AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 的客户端桥接尚未认证，客户端保持运行并继续等待，避免重复打开。");
				}
				return false;
			}
			string failureState = existing.TokenCaptureState;
			await HandleBridgeCredentialFailureAsync(account, existing);
			if (failureState != "account-not-found")
			{
				return false;
			}
		}
		if (IsManagedProcessRunning(account.Id))
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 已有客户端进程正在启动或运行，正在等待桥接就绪，避免重复打开。");
			Stopwatch authenticationWait = Stopwatch.StartNew();
			while (authenticationWait.Elapsed < TimeSpan.FromSeconds(150.0))
			{
				await Task.Delay(1000, cancellationToken);
				if (!IsManagedProcessRunning(account.Id))
				{
					break;
				}
				existing = await TryGetBridgeInfoAsync(account);
				if (!(existing == null))
				{
					_managedProcessIds[account.Id] = existing.ProcessId;
					_connectedClientAccountIds.Add(account.Id);
					if (await RejectDuplicateLoginDuringStartupAsync(account, existing, stopUnauthenticatedClientOnFailure))
					{
						return false;
					}
					if (IsBridgeAuthenticated(existing))
					{
						ClearStoredGameAccountRestrictionAfterAuthentication(account);
						return true;
					}
					if (IsBridgeCredentialFailure(existing))
					{
						await HandleBridgeCredentialFailureAsync(account, existing);
						return false;
					}
					await TryContinueLoginLegalChallengeAsync(account, existing, cancellationToken);
				}
			}
			if (IsManagedProcessRunning(account.Id))
			{
				if (stopUnauthenticatedClientOnFailure)
				{
					await StopUnauthenticatedClientForRetryAsync(account, "的客户端仍在运行但 UnityBridge 尚未连接");
				}
				else
				{
					AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 已有客户端仍在运行但 UnityBridge 尚未连接，暂不重复打开。请确认游戏已点过“点击开始”，或收集{GetUnityBridgeDiagnosticLogHint()}排查插件加载。");
				}
				return false;
			}
		}
		LoginCredential loginCredential = LoginCredentialStore.LoadById(account.Id);
		if (loginCredential == null)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 的账号记录已不存在，请重新添加账号。");
			return false;
		}
		account = loginCredential;
		string launchRoot;
		if (GetHearthstonePathOverride() is string globalRoot)
		{
			launchRoot = globalRoot;
		}
		else if (string.IsNullOrWhiteSpace(account.HearthstonePath))
		{
			if (!EnsureHearthstoneInstallationConfigured())
			{
				return false;
			}
			launchRoot = _hearthstoneRoot;
		}
		else
		{
			launchRoot = NormalizeHearthstoneRoot(account.HearthstonePath);
		}
		string launchExePath = Path.Combine(launchRoot, "Hearthstone.exe");
		if (!File.Exists(launchExePath))
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 未找到客户端: {launchExePath}");
			return false;
		}
		try
		{
			if (!account.HasToken)
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 还没有 Token，请先使用“内嵌网页登录”捕获首次 Token。");
				return false;
			}
			await EnsureLatestPluginBeforeClientLaunchAsync(launchRoot, cancellationToken);
			return await StartClientWithSavedTokenAsync(account, launchRoot, launchExePath, cancellationToken, stopUnauthenticatedClientOnFailure, trafficCaptureAutomationActive, trafficCaptureAutomationSessionId);
		}
		catch (OperationCanceledException)
		{
			return false;
		}
		catch (Exception ex2)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 启动客户端失败: {ex2.Message}");
			return false;
		}
	}

	private async Task StopUnauthenticatedClientForRetryAsync(LoginCredential account, string reason)
	{
		AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} {reason}，正在关闭本账号客户端，避免未认证客户端长期占用进程。");
		await StopClientForAccountAsync(account);
	}

	private async Task<bool> RejectDuplicateLoginDuringStartupAsync(LoginCredential account, BridgeInstanceInfo bridge, bool closeClient)
	{
		if (!bridge.DuplicateLoginDetected)
		{
			return false;
		}
		AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 登录恢复途中再次被顶下线，结束本次启动并等待重试。");
		if (closeClient)
		{
			await StopClientForRecoveryIdentityAsync(account, ManagedClientIdentity.Capture(bridge.ProcessId));
		}
		return true;
	}

	private static bool IsBridgeAuthenticated(BridgeInstanceInfo bridge)
	{
		bool flag = !bridge.GameUpdateRequired && !bridge.DuplicateLoginDetected;
		if (flag)
		{
			string tokenCaptureState = bridge.TokenCaptureState;
			flag = tokenCaptureState == "authenticated" || tokenCaptureState == "saved" || string.Equals(bridge.NativeLoginState, "authenticated", StringComparison.Ordinal);
		}
		return flag;
	}

	private static bool IsBridgeCredentialFailure(BridgeInstanceInfo bridge)
	{
		bool flag;
		switch (bridge.TokenCaptureState)
		{
		case "account-not-found":
		case "token-unavailable":
		case "token-owner-conflict":
		case "token-owner-mismatch":
		case "token-rejected":
		case "launch-token-failed":
		case "save-failed":
		case "invalid-token":
			flag = true;
			break;
		default:
			flag = false;
			break;
		}
		if (!flag)
		{
			return IsBridgeGameAccountRestricted(bridge);
		}
		return true;
	}

	private static bool IsBridgeGameAccountRestricted(BridgeInstanceInfo bridge)
	{
		if (GameAccountRestrictionClassifier.TryClassify(bridge.GameAccountRestrictionErrorCode, bridge.GameAccountRestrictionErrorName, out string restrictionState))
		{
			return string.Equals(bridge.NativeLoginState, restrictionState, StringComparison.Ordinal) || string.Equals(bridge.TokenCaptureState, restrictionState, StringComparison.Ordinal);
		}
		return false;
	}

	private async Task HandleBridgeCredentialFailureAsync(LoginCredential account, BridgeInstanceInfo bridge)
	{
		if (IsBridgeGameAccountRestricted(bridge))
		{
			LoginCredential restrictedAccount = LoginCredentialStore.MarkGameAccountRestricted(account.Id, bridge.GameAccountRestrictionErrorCode, bridge.GameAccountRestrictionErrorName);
			if (restrictedAccount != null)
			{
				DisarmScheduleForAccount(account.Id);
				PersistScheduleArmedAccountIds();
				_scheduleSortOrder = SortOrder.None;
				AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 的战网认证明确返回账号封禁：{bridge.GameAccountRestrictionErrorName} ({bridge.GameAccountRestrictionErrorCode})。" + "已退出自动启动队列并标记为（禁），按所选封禁排序显示，正在关闭本账号炉石客户端。");
				await StopClientForAccountAsync(restrictedAccount);
				RunOnUi(() =>
				{
					RefreshAccountUi(restrictedAccount.Id);
				});
				return;
			}
		}
		string value = GetBridgeCredentialError(account, bridge) ?? ("登录插件状态异常: " + bridge.TokenCaptureState);
		AppendLog($"[{DateTime.Now:HH:mm:ss}] {value}");
		await StopClientForAccountAsync(account);
		if (bridge.TokenCaptureState == "token-rejected")
		{
			NotifyTokenReloginRequired(account);
		}
	}

	private void ClearStoredGameAccountRestrictionAfterAuthentication(LoginCredential account)
	{
		if (LoginCredentialStore.ClearGameAccountRestriction(account.Id))
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 已重新通过战网认证，封禁标记已清除；" + "自动启动仍保持关闭，需要时请手动重新勾选。");
			RunOnUi(() =>
			{
				RefreshAccountUi(account.Id);
			});
		}
	}

	private static string? GetBridgeCredentialError(LoginCredential account, BridgeInstanceInfo bridge)
	{
		return bridge.TokenCaptureState switch
		{
			"token-rejected" => GetLogAccount(account) + " 保存的登录 Token 本次未通过游戏登录校验，已保留 Token 以便检查区服/网络后重试。", 
			"token-unavailable" => "游戏暂时未取得登录 Token，尚未确认 Token 失效；保留账号和 Token 等待重试。", 
			"launch-token-failed" => "游戏未读取到可用的登录 Token，请检查启动区服和 Token 写入状态后重试。", 
			"token-owner-conflict" => "当前登录的不是 " + GetLogAccount(account) + "，已拒绝保存错误 Token。", 
			"token-owner-mismatch" => "检测到刷新 Token 与该账号原有身份不一致，已拒绝覆盖。请确认客户端登录账号。", 
			"account-not-found" => "登录插件无法读取当前账号记录，可能是插件版本过旧。程序将关闭客户端并自动更新插件。", 
			"save-failed" => "Token 已生成，但加密保存失败。请关闭其他 HsAuto 实例后重试。", 
			"invalid-token" => "捕获到的不是可长期复用的 STS Token，已拒绝保存。", 
			_ => null, 
		};
	}

	private string GetUnityBridgeDiagnosticLogHint()
	{
		if (!LoadSettings().DisableBepInExSharedDiskLogging)
		{
			return " BepInEx\\LogOutput.log 共享日志";
		}
		return " BepInEx\\HsAutoLogs 下对应 PID 的进程独立日志";
	}

	private async Task<bool> StartClientWithSavedTokenAsync(LoginCredential account, string launchRoot, string launchExePath, CancellationToken cancellationToken, bool stopUnauthenticatedClientOnFailure, bool trafficCaptureAutomationActive, string? trafficCaptureAutomationSessionId)
	{
		try
		{
			return await StartClientAttemptWithSavedTokenAsync(account, launchRoot, launchExePath, cancellationToken, stopUnauthenticatedClientOnFailure, trafficCaptureAutomationActive, trafficCaptureAutomationSessionId);
		}
		catch
		{
			if (stopUnauthenticatedClientOnFailure && _managedProcessIds.TryGetValue(account.Id, out var value))
			{
				await StopClientForRecoveryAsync(account, value);
			}
			throw;
		}
	}

	private async Task<bool> StartClientAttemptWithSavedTokenAsync(LoginCredential account, string launchRoot, string launchExePath, CancellationToken cancellationToken, bool stopUnauthenticatedClientOnFailure, bool trafficCaptureAutomationActive, string? trafficCaptureAutomationSessionId)
	{
		await _clientLaunchGate.WaitAsync(cancellationToken);
		try
		{
			if (!(await TryAcquireClientCapacityAsync(account)))
			{
				QueueConcurrencyStart(account, trafficCaptureAutomationActive | stopUnauthenticatedClientOnFailure, "客户端重试等待并发", ignoreSchedule: false);
				return false;
			}
			VerifyBridgeFile(Path.Combine(launchRoot, "BepInEx", "plugins", UnityBridgePluginFileName));
			_tokenReloginWarnings.TryRemove(account.Id, out var _);
			string pipeName = GetPipeName(account.Id);
			ProcessStartInfo startInfo = new ProcessStartInfo
			{
				FileName = launchExePath,
				Arguments = "-launch",
				WorkingDirectory = launchRoot,
				UseShellExecute = false
			};
			startInfo.Environment["HSAUTO_ACCOUNT_ID"] = account.Id;
			startInfo.Environment["HSAUTO_PIPE_NAME"] = pipeName;
			startInfo.Environment["REGION"] = account.Region ?? "CN";
			if (!TryConfigureBridgeSecurity(pipeName))
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] 启动客户端失败：当前会话没有有效的桥接凭证。");
				return false;
			}
			BotSettings botSettings = LoadSettings();
			startInfo.Environment["HSAUTO_PROCESS_DIAGNOSTIC_LOGGING_ENABLED"] = ProcessDiagnosticLoggingPolicy.ToEnvironmentValue(botSettings.DisableBepInExSharedDiskLogging);
			startInfo.Environment["HSAUTO_PROCESS_USER_UI_EXECUTION_ENABLED"] = (botSettings.EnableProcessUserUiExecution ? "1" : "0");
			startInfo.Environment["HSAUTO_ATTACK_INPUT_CORRECTION_AUTOMATION_ACTIVE"] = (trafficCaptureAutomationActive ? "1" : "0");
			if (botSettings.CaptureHearthstoneTraffic)
			{
				if (!TryConfigureTrafficCaptureStore(botSettings, out string error))
				{
					AppendLog($"[{DateTime.Now:HH:mm:ss}] 启动客户端失败：请求包数据库无法初始化：{error}");
					return false;
				}
				startInfo.Environment["HSAUTO_TRAFFIC_CAPTURE_ENABLED"] = "1";
				startInfo.Environment["HSAUTO_TRAFFIC_CAPTURE_PIPE"] = _trafficCaptureStore.PipeName;
				startInfo.Environment["HSAUTO_TRAFFIC_CAPTURE_AUTOMATION_ACTIVE"] = (trafficCaptureAutomationActive ? "1" : "0");
				startInfo.Environment["HSAUTO_TRAFFIC_CAPTURE_AUTOMATION_SESSION"] = (trafficCaptureAutomationActive ? (trafficCaptureAutomationSessionId ?? "") : "");
			}
			else
			{
				startInfo.Environment["HSAUTO_TRAFFIC_CAPTURE_ENABLED"] = "0";
				startInfo.Environment["HSAUTO_TRAFFIC_CAPTURE_AUTOMATION_ACTIVE"] = "0";
				startInfo.Environment["HSAUTO_TRAFFIC_CAPTURE_AUTOMATION_SESSION"] = "";
			}
			BattleNetLaunchOptionStore.WriteWebToken(account.Token, account.Region);
			bool shrinkWindowAfterLaunch = shrinkHearthstoneWindowCheckBox.Checked;
			startInfo.Environment["HSAUTO_MINIMUM_HEARTHSTONE_WINDOW"] = (shrinkWindowAfterLaunch ? "1" : "0");
			startInfo.Environment["HSAUTO_ARRANGE_HEARTHSTONE_WINDOWS"] = "1";
			if (!IsConcurrencyStartCurrent(account.Id))
			{
				return false;
			}
			LoginSchedulePeriod activeSchedulePeriod = LoginCredentialStore.GetActiveSchedulePeriod(account, DateTime.Now.TimeOfDay);
			if (HearthstonePowerLogConfiguration.RequiredFor(ApplyAccountOverrides(botSettings, account, activeSchedulePeriod)))
			{
				try
				{
					await Task.Run((Action)HearthstonePowerLogConfiguration.EnsureEnabled, cancellationToken);
				}
				catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) ? true : false)
				{
					AppendLog($"[{DateTime.Now:HH:mm:ss}] 炉石原生对局日志未能启用：{ex.Message}");
				}
			}
			cancellationToken.ThrowIfCancellationRequested();
			Process process = Process.Start(startInfo);
			if (process == null)
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] 启动客户端失败。");
				return false;
			}
			_managedProcessIds[account.Id] = process.Id;
			try
			{
				await BindClientCapacityAsync(account.Id, process);
			}
			catch
			{
				if (!process.HasExited)
				{
					process.Kill();
				}
				throw;
			}
			QueueStudioWindowLayout();
			_connectedClientAccountIds.Add(account.Id);
			RunOnUi(() =>
			{
				SetRunningUi();
				RefreshAccountRuntimeDisplay();
			});
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 已为 {GetLogAccount(account)} 新开客户端 PID={process.Id}，正在使用该账号的加密 Token 登录。");
			bool shrinkWindowMonitorStarted = false;
			Stopwatch authenticationWait = Stopwatch.StartNew();
			int attempt = 0;
			while (authenticationWait.Elapsed < TimeSpan.FromSeconds(150.0))
			{
				await Task.Delay(1000, cancellationToken);
				int value2;
				if (process.HasExited)
				{
					_managedProcessIds.TryRemove(account.Id, out value2);
					_connectedClientAccountIds.Remove(account.Id);
					AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 的客户端在桥接就绪前退出。");
					HearthstoneForegroundGuard.CancelUserFocus(process.Id);
					return false;
				}
				BridgeInstanceInfo bridge = await TryGetBridgeInfoAsync(account);
				if (bridge != null)
				{
					if (bridge.GameUpdateRequired)
					{
						return false;
					}
					if (await RejectDuplicateLoginDuringStartupAsync(account, bridge, stopUnauthenticatedClientOnFailure))
					{
						return false;
					}
					_managedProcessIds[account.Id] = bridge.ProcessId;
					_connectedClientAccountIds.Add(account.Id);
					if (shrinkWindowAfterLaunch && !shrinkWindowMonitorStarted)
					{
						shrinkWindowMonitorStarted = true;
						bool flag = bridge.MinimumWindowEnabled && bridge.MinimumWindowPatched;
						string minimumResizeError;
						if (flag)
						{
							minimumResizeError = "";
						}
						else
						{
							minimumResizeError = (string.IsNullOrWhiteSpace(bridge.MinimumWindowError) ? "UnityBridge 未启用真正最小窗口补丁" : bridge.MinimumWindowError);
						}
						ShrinkHearthstoneWindowWhenReadyAsync(process, account.Account, flag, minimumResizeError);
					}
					if (IsBridgeAuthenticated(bridge))
					{
						QueueStudioWindowLayout();
						AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 已登录成功。");
						ClearStoredGameAccountRestrictionAfterAuthentication(account);
						return true;
					}
					if (IsBridgeCredentialFailure(bridge))
					{
						await HandleBridgeCredentialFailureAsync(account, bridge);
						return false;
					}
					await TryContinueLoginLegalChallengeAsync(account, bridge, cancellationToken);
				}
				value2 = attempt++;
			}
			if (stopUnauthenticatedClientOnFailure)
			{
				await StopUnauthenticatedClientForRetryAsync(account, "的 UnityBridge 桥接等待超时");
			}
			else
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 的 UnityBridge 桥接等待超时，但不再认领其他账号客户端或重复启动。若游戏已登录成功，请先在游戏内点过“点击开始”，然后刷新状态；仍未连接时请收集{GetUnityBridgeDiagnosticLogHint()}。");
			}
			return false;
		}
		finally
		{
			BattleNetLaunchOptionStore.ClearWebToken();
			_clientLaunchGate.Release();
		}
	}

	private async Task ShrinkHearthstoneWindowWhenReadyAsync(Process process, string accountName, bool minimumResizeAvailable, string minimumResizeError)
	{
		_ = 4;
		try
		{
			for (int attempt = 0; attempt < 90; attempt++)
			{
				if (process.HasExited)
				{
					return;
				}
				process.Refresh();
				nint handle = process.MainWindowHandle;
				if (handle != IntPtr.Zero)
				{
					ShowWindow(handle, 9);
					await Task.Delay(250);
					if (!minimumResizeAvailable)
					{
						if (!SetWindowPos(handle, IntPtr.Zero, 0, 0, 400, 300, 22u))
						{
							int lastWin32Error = Marshal.GetLastWin32Error();
							AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] {EmailLoginInput.GetLogAccountLabel(accountName)} 的炉石窗口缩小失败，Win32={lastWin32Error}。真正最小窗口补丁错误：{minimumResizeError}");
						}
						else
						{
							await Task.Delay(800);
							AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] {EmailLoginInput.GetLogAccountLabel(accountName)} 的真正最小窗口补丁不可用，已回退到旧版窗口尺寸。原因：{minimumResizeError}；{DescribeWindowSize(handle)}");
						}
						return;
					}
					int lastWin32Error2 = 0;
					for (int resizeAttempt = 0; resizeAttempt < 12; resizeAttempt++)
					{
						if (process.HasExited)
						{
							return;
						}
						if (TryGetWindowSizes(handle, out var clientWidth, out var clientHeight, out var outerWidth, out var outerHeight))
						{
							if (clientWidth <= 144 && clientHeight <= 108)
							{
								AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] 已把 {EmailLoginInput.GetLogAccountLabel(accountName)} 的炉石客户区缩到 {clientWidth}x{clientHeight}，窗口外框 {outerWidth}x{outerHeight}（真正最小窗口已生效）。");
								return;
							}
							int num = Math.Max(0, outerWidth - clientWidth);
							int num2 = Math.Max(0, outerHeight - clientHeight);
							if (!SetWindowPos(handle, IntPtr.Zero, 0, 0, 144 + num, 108 + num2, 22u))
							{
								lastWin32Error2 = Marshal.GetLastWin32Error();
							}
						}
						await Task.Delay(500);
					}
					SetWindowPos(handle, IntPtr.Zero, 0, 0, 400, 300, 22u);
					await Task.Delay(800);
					AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] {EmailLoginInput.GetLogAccountLabel(accountName)} 的真正最小窗口在 6 秒内未确认，已回退到旧版窗口尺寸。Win32={lastWin32Error2}；{DescribeWindowSize(handle)}");
					return;
				}
				await Task.Delay(500);
			}
			AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] {EmailLoginInput.GetLogAccountLabel(accountName)} 的炉石主窗口在 45 秒内未创建，未执行窗口缩小。");
		}
		catch (Exception ex)
		{
			AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] {EmailLoginInput.GetLogAccountLabel(accountName)} 的炉石窗口缩小失败: {ex.Message}");
		}
		finally
		{
			QueueStudioWindowLayout();
		}
	}

	private void NotifyTokenReloginRequired(LoginCredential account)
	{
		if (MarkGoldStudioTokenFailure(account))
		{
			return;
		}
		if (account.AutoRunEnabled && _scheduleArmedAccountIds.Contains(account.Id))
		{
			_lastAutoStartAttempts[account.Id] = DateTime.Now;
			_tokenReloginWarnings.TryAdd(account.Id, 0);
			RefreshAccountRuntimeDisplay();
		}
		else
		{
			if (!_tokenReloginWarnings.TryAdd(account.Id, 0))
			{
				return;
			}
			if (_accountStarts.ContainsKey(account.Id) || HasPendingAccountRecovery(account.Id))
			{
				RunOnUi(() =>
				{
					RefreshAccountUi(account.Id);
					SetAccountRowStatus(account.Id, "本次登录未通过，Token 已保留，可重试");
				});
			}
			else
			{
				RunOnUi(() =>
				{
					RefreshAccountUi(account.Id);
					MessageBox.Show(this, account.Account + " 保存的登录 Token 本次未通过游戏登录校验，客户端已停止。\n\nToken 已保留，可检查区服/网络后重试；如果连续失败，再到“账号控制台”重新网页登录或导入 Token。", "Token 登录失败", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
				});
			}
		}
	}

	private Task<bool> StartBotForAccountAsync(LoginCredential account, bool preserveConstructedBoxRecoveryState = false, bool newcomerEligibilityChecked = false)
	{
		return StartBotForAccountWithTrafficCaptureContextAsync(account, preserveConstructedBoxRecoveryState, newcomerEligibilityChecked);
	}

	private async Task<bool> StartBotForAccountWithTrafficCaptureContextAsync(LoginCredential account, bool preserveConstructedBoxRecoveryState, bool newcomerEligibilityChecked, string? trafficCaptureAutomationSessionId = null, bool trafficCaptureContextAlreadyActive = false, CancellationToken cancellationToken = default(CancellationToken))
	{
		cancellationToken.ThrowIfCancellationRequested();
		if (IsBotRunning(account.Id))
		{
			return true;
		}
		trafficCaptureAutomationSessionId = (string.IsNullOrWhiteSpace(trafficCaptureAutomationSessionId) ? Guid.NewGuid().ToString("N") : trafficCaptureAutomationSessionId.Trim());
		bool flag = !trafficCaptureContextAlreadyActive;
		if (flag)
		{
			flag = !(await EnsureTrafficCaptureReadyForAccountAsync(account, LoadSettings(), automationActive: true, trafficCaptureAutomationSessionId, "脚本启动", logSuccess: true, cancellationToken));
		}
		if (flag)
		{
			return false;
		}
		bool botStarted = false;
		bool result;
		try
		{
			botStarted = await StartBotForAccountCoreAsync(account, preserveConstructedBoxRecoveryState, newcomerEligibilityChecked, trafficCaptureAutomationSessionId, cancellationToken);
			result = botStarted;
		}
		finally
		{
			if (!botStarted)
			{
				await TryRestoreManualTrafficCaptureContextAsync(account.Id);
			}
		}
		return result;
	}

	private async Task<bool> StartBotForAccountCoreAsync(LoginCredential account, bool preserveConstructedBoxRecoveryState, bool newcomerEligibilityChecked, string trafficCaptureAutomationSessionId, CancellationToken cancellationToken)
	{
		if (_pendingPowerAction != null)
		{
			return false;
		}
		if (_hearthstoneUpdatePaused && _hearthstoneRestoringAccountId != account.Id)
		{
			return false;
		}
		if (!(await EnsureLicenseValidForActionAsync("启动脚本 " + GetLogAccount(account))))
		{
			return false;
		}
		if (!string.IsNullOrEmpty(account.GoldStudioMetadata) && !GoldStudioCanRun(account))
		{
			GoldStudioRunState goldStudioRunState = GetGoldStudioRunState(account);
			LogGoldStudioRunState(account, goldStudioRunState);
			SetAccountRowStatus(account.Id, GoldStudioRunPolicy.Describe(goldStudioRunState));
			return false;
		}
		if (!newcomerEligibilityChecked)
		{
			NewcomerEligibilityProbeResult newcomerEligibilityProbeResult = await EnsureNewcomerTutorialEligibilityAsync(account, cancellationToken);
			if (!newcomerEligibilityProbeResult.Ready)
			{
				return false;
			}
			account = newcomerEligibilityProbeResult.Account;
		}
		cancellationToken.ThrowIfCancellationRequested();
		LoginSchedulePeriod activeSchedulePeriod = LoginCredentialStore.GetActiveSchedulePeriod(account, DateTime.Now.TimeOfDay);
		if (!EnsureAccountFeaturePermissions(account, activeSchedulePeriod, showMessage: true))
		{
			return false;
		}
		if (TryGetBotSession(account.Id, out BotAccountSession session))
		{
			CompleteAccountDetailsRuntime(session);
			StopWatchdog(account.Id);
			lock (_botSessionsLock)
			{
				_botSessions.Remove(account.Id);
			}
			session.Cancellation.Dispose();
		}
		BotSettings settings = ReadSettingsFromUi();
		BotSettings botSettings = ApplyGoldStudioRuntimeSettings(account, AccountModeRuntimeSettingsResolver.Resolve(settings, account.Id));
		BotSettings accountSettings = ApplyAccountOverrides(botSettings, account, activeSchedulePeriod);
		BotSettings settings2 = AccountRuntimeSettings.Build(botSettings, accountSettings, botSettings.ChannelPrefix + "." + account.Id, GetPipeName(account.Id), _managedProcessIds.GetValueOrDefault(account.Id));
		SaveSettings(settings);
		try
		{
			string text = await EvaluateAccountRunLimitsAsync(account, settings2, "脚本启动", cancellationToken);
			if (!string.IsNullOrWhiteSpace(text))
			{
				ApplyAccountRunLimitStop(account, text);
				return false;
			}
		}
		catch (Exception ex) when (!(ex is OperationCanceledException))
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] [{GetLogAccount(account)}] 脚本启动运行限制检查失败，本次继续启动：{ex.Message}");
		}
		bool constructedMode = IsConstructedMode(settings2);
		bool arenaMode = IsArenaMode(settings2);
		bool competitiveMode = constructedMode | arenaMode;
		ConstructedRankControlRuntimeState constructedRankControlState = (constructedMode ? new ConstructedRankControlRuntimeState() : null);
		NeteaseBoxConstructedRecoveryState neteaseBoxConstructedRecoveryState = (((constructedMode && string.Equals(settings2.ConstructedStrategyName, "NeteaseBoxConstructed", StringComparison.OrdinalIgnoreCase)) || (arenaMode && string.Equals(settings2.ArenaStrategyName, "NeteaseBoxArena", StringComparison.OrdinalIgnoreCase))) ? _neteaseBoxConstructedRecoveryStates.GetOrAdd(account.Id, (string _) => new NeteaseBoxConstructedRecoveryState()) : null);
		if (neteaseBoxConstructedRecoveryState != null && !preserveConstructedBoxRecoveryState)
		{
			neteaseBoxConstructedRecoveryState.MarkHealthy();
		}
		IConstructedStrategy constructedStrategy;
		if (competitiveMode)
		{
			constructedStrategy = (arenaMode ? CreateArenaStrategy(settings2, neteaseBoxConstructedRecoveryState) : CreateConstructedStrategy(settings2, neteaseBoxConstructedRecoveryState));
		}
		else
		{
			constructedStrategy = null;
		}
		IBattlegroundsStrategy battlegroundsStrategy = (competitiveMode ? null : CreateStrategy(settings2));
		if (!competitiveMode && string.Equals(settings2.StrategyName, "NeteaseBoxBattlegroundsMax10", StringComparison.OrdinalIgnoreCase) && !(battlegroundsStrategy is NeteaseBoxBattlegroundsStrategy))
		{
			throw new InvalidOperationException("账号已选择 超强AI，但实际酒馆策略没有创建为网易盒子策略，已阻止回退到内置策略。");
		}
		bool flag;
		if (arenaMode)
		{
			flag = string.Equals(settings2.ArenaStrategyName, "NeteaseBoxArena", StringComparison.OrdinalIgnoreCase);
		}
		else
		{
			flag = (constructedMode ? string.Equals(settings2.ConstructedStrategyName, "NeteaseBoxConstructed", StringComparison.OrdinalIgnoreCase) : string.Equals(settings2.StrategyName, "NeteaseBoxBattlegroundsMax10", StringComparison.OrdinalIgnoreCase));
		}
		if (account.NewcomerTutorialEnabled)
		{
			flag |= UsesNeteaseBoxInOriginalAccountMode(account, activeSchedulePeriod);
		}
		ConstructedRunner runner = (competitiveMode ? new ConstructedRunner() : null);
		if (runner != null && (account.NewcomerTutorialEnabled || !string.IsNullOrWhiteSpace(account.GoldStudioMetadata)))
		{
			ApprenticeGraduationCoordinator graduation = new ApprenticeGraduationCoordinator(new UnityBridgeClient(settings2.UnityBridgePipeName));
			runner.ApprenticeGraduationCheck = (CancellationToken ct) => CheckApprenticeGraduationAsync(account, graduation, ct);
		}
		BotRunner battlegroundsRunner = (competitiveMode ? null : new BotRunner());
		QuestAutomationCoordinator questCoordinator = new QuestAutomationCoordinator(account.Id, settings2.UnityBridgePipeName, settings2.AutoManageQuests, settings2.KeepFriendlyChallengeQuest);
		BotAccountSession session2 = new BotAccountSession(account.Id, account.Account, competitiveMode ? ((object)runner) : ((object)battlegroundsRunner), questCoordinator, BuildAccountScheduleProfileKey(account, activeSchedulePeriod, settings2), flag, settings2.EnableClientDisconnectAutoRecovery, settings2.ClientDisconnectRecoveryDelaySeconds, trafficCaptureAutomationSessionId)
		{
			Client = ManagedClientIdentity.Capture(settings2.UnityBridgeProcessId),
			RuntimeProfileKey = RuntimeProfileKey(settings2),
			RunningConstructedProfile = ConstructedSettings.FromBotSettings(settings2),
			SharedAuthentication = ((constructedStrategy as INeteaseSharedAuthenticationPreparation) ?? (battlegroundsStrategy as INeteaseSharedAuthenticationPreparation)),
			BoxConstructedStrategy = (constructedStrategy as NeteaseBoxConstructedStrategy)
		};
		questCoordinator.Log += (string message) =>
		{
			AppendLogThreadSafe("[" + GetLogAccount(account) + "] " + message);
		};
		if (competitiveMode)
		{
			runner.Log += (string message) =>
			{
				LogNeteaseRunnerMessage(account, message);
			};
			runner.SnapshotChanged += (BotRunSnapshot snapshot) =>
			{
				AccountSnapshotChanged(account.Id, snapshot, session2);
			};
			runner.ConstructedLobbyEntered += () =>
			{
				RunOnUi(() =>
				{
					HandleConstructedLobbyEntered(account.Id);
				});
			};
			runner.GameCompleted += (ConstructedGameResult _result) =>
			{
				questCoordinator.NotifyGameCompletedAsync(session2.Cancellation.Token);
				if (!TryCompleteOneGameStop(account, session2))
				{
					TryCompleteScheduledStopAfterGame(account, session2);
				}
			};
			runner.MatchCompleted += (CompletedGameSummary summary) =>
			{
				PersistMatchHistory(account, summary);
			};
			runner.MatchExperienceUpdated += (CompletedGameSummary summary) =>
			{
				PersistMatchHistory(account, summary);
			};
			runner.NewcomerTutorialCompleted += () =>
			{
				ContinueOriginalAccountModeAfterNewcomerTutorial(account.Id, session2);
			};
			runner.TerminalRecoveryCompleted += (string status) =>
			{
				StopWatchdog(account.Id);
				AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [{GetLogAccount(account)}] {status}；已解除本账号自动调度，等待人工重新启动。");
				RunOnUi(() =>
				{
					if (DisarmScheduleForAccount(account.Id))
					{
						PersistScheduleArmedAccountIds();
					}
					RefreshAccountRuntimeDisplay();
				});
			};
			runner.AccountAutoRunDisableRequested += (string status) =>
			{
				StopWatchdog(account.Id);
				LoginCredential loginCredential = LoginCredentialStore.LoadById(account.Id) ?? account;
				if (loginCredential.AutoRunEnabled)
				{
					loginCredential.AutoRunEnabled = false;
					LoginCredentialStore.Save(loginCredential);
				}
				AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [{GetLogAccount(account)}] {status}；已关闭本账号自动运行并解除自动调度，等待人工重新启用。");
				RunOnUi(() =>
				{
					if (DisarmScheduleForAccount(account.Id))
					{
						PersistScheduleArmedAccountIds();
					}
					RefreshAccountRuntimeDisplay();
				});
			};
			runner.FatalError += (string message) =>
			{
				StopWatchdog(account.Id);
				if (!TryRecoverMemoryFailure(account, session2, message) && !TryRecoverNeteaseBoxBindingFailure(account, session2, message, arenaMode ? "竞技场策略无法启动" : "传统策略无法启动"))
				{
					ShowStrategyFailureOnce(message, arenaMode ? "竞技场策略无法启动" : "传统策略无法启动");
				}
			};
		}
		else
		{
			battlegroundsRunner.Log += (string message) =>
			{
				LogNeteaseRunnerMessage(account, message);
			};
			battlegroundsRunner.SnapshotChanged += (BotRunSnapshot snapshot) =>
			{
				AccountSnapshotChanged(account.Id, snapshot, session2);
			};
			battlegroundsRunner.ScoreControlTargetAdjusted += (int currentRating, int adjustedTarget) =>
			{
				RunOnUi(() =>
				{
					ApplyAdjustedBattlegroundsScoreTarget(account.Id, currentRating, adjustedTarget);
				});
			};
			battlegroundsRunner.GameCompleted += () =>
			{
				questCoordinator.NotifyGameCompletedAsync(session2.Cancellation.Token);
				if (!TryCompleteOneGameStop(account, session2))
				{
					TryCompleteScheduledStopAfterGame(account, session2);
				}
			};
			battlegroundsRunner.MatchCompleted += (CompletedGameSummary summary) =>
			{
				PersistMatchHistory(account, summary);
			};
			battlegroundsRunner.MatchExperienceUpdated += (CompletedGameSummary summary) =>
			{
				PersistMatchHistory(account, summary);
			};
			battlegroundsRunner.FatalError += (string message) =>
			{
				StopWatchdog(account.Id);
				if (!TryRecoverMemoryFailure(account, session2, message) && !TryRecoverNeteaseBoxBindingFailure(account, session2, message, "战棋策略无法启动"))
				{
					ShowStrategyFailureOnce(message, "战棋策略无法启动");
				}
			};
		}
		lock (_botSessionsLock)
		{
			if (_botSessions.TryGetValue(account.Id, out BotAccountSession value))
			{
				Task task = value.Task;
				if (task != null && !task.IsCompleted)
				{
					session2.Cancellation.Dispose();
					return true;
				}
			}
			if (flag && _botSessions.Values.Any((BotAccountSession other) => other.AccountId != account.Id && other.UsesNeteaseBoxStrategy && (other.Task == null || !other.Task.IsCompleted)))
			{
				BotAccountSession botAccountSession = _botSessions.Values.First((BotAccountSession other) => other.AccountId != account.Id && other.UsesNeteaseBoxStrategy && (other.Task == null || !other.Task.IsCompleted));
				AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 未启动盒子策略：已有账号 {EmailLoginInput.GetLogAccountLabel(botAccountSession.AccountName)} 占用唯一盒子通道；本账号可继续使用内置策略。");
				session2.Cancellation.Dispose();
				return false;
			}
			_botSessions[account.Id] = session2;
		}
		ObserveAccountDetailsRuntime(session2, DateTimeOffset.Now);
		SetRunningUi();
		string text2 = (competitiveMode ? constructedStrategy.Name : battlegroundsStrategy.Name);
		string value2;
		if (arenaMode)
		{
			value2 = ArenaStrategyCatalog.Display(text2);
		}
		else
		{
			value2 = (constructedMode ? FormatConstructedStrategyLabel(text2) : FormatBattlegroundsStrategyLabel(text2));
		}
		AppendLog($"[{DateTime.Now:HH:mm:ss}] 启动脚本，账号 {GetLogAccount(account)}，模式 {(arenaMode ? GetArenaModeLabel(settings2.RunMode) : (constructedMode ? "传统对战" : "酒馆战棋"))}，策略 {value2}");
		if (activeSchedulePeriod != null)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 已应用当前时段方案 {activeSchedulePeriod.StartTime}-{activeSchedulePeriod.EndTime}：{GetSchedulePeriodModeLabel(activeSchedulePeriod)} / {value2}" + ((constructedMode && !string.IsNullOrWhiteSpace(settings2.ConstructedDeckName)) ? (" / " + settings2.ConstructedDeckName) : "") + "。");
		}
		int arenaRoundsCompleted = 0;
		if (runner != null)
		{
			runner.MainMenuStable = (CancellationToken token) => RefreshStartupDeckCatalogAsync(account.Id, token);
		}
		if (runner != null && !settings2.NewcomerTutorialEnabled && string.IsNullOrWhiteSpace(account.GoldStudioMetadata))
		{
			runner.AutomaticDeckSelectionEnabled = true;
			runner.DefaultDeckSelected = (ConstructedFormat format, string deck, CancellationToken token) => SaveAutomaticConstructedDeckAsync(account.Id, format, deck, token);
		}
		if (battlegroundsRunner != null)
		{
			battlegroundsRunner.MainMenuStable = (CancellationToken token) => RefreshStartupDeckCatalogAsync(account.Id, token);
		}
		IReadOnlyList<ConstructedRotationDeck> constructedRotationDecks = Array.Empty<ConstructedRotationDeck>();
		session2.Task = Task.Run(async () =>
		{
			try
			{
				await questCoordinator.StartAsync(session2.Cancellation.Token);
				if (!competitiveMode)
				{
					await battlegroundsRunner.RunAsync(settings2, battlegroundsStrategy, CreateActionExecutor(settings2, account), session2.Cancellation.Token, (CancellationToken cancellationToken2) => EvaluateAccountRunLimitsAfterGameAsync(account, settings2, "酒馆对局结束", cancellationToken2), (CancellationToken cancellationToken2) => EvaluateBeforeMatchStartAsync(account, settings2, null, session2, null, cancellationToken2), () => CheckLatestScheduleBeforeMatch(account, session2));
				}
				else
				{
					if (constructedMode && !settings2.NewcomerTutorialEnabled && settings2.EnableConstructedDeckRotation && settings2.ConstructedDeckRotationInterval > 0)
					{
						_constructedRotationCompletedGames[account.Id] = 0;
						constructedRotationDecks = await LoadConstructedRotationDecksAsync(account, settings2, session2.Cancellation.Token);
						if (runner != null && !string.IsNullOrWhiteSpace(GoldStudioItem(account)?.DeckPreset))
						{
							runner.PresetDecks = constructedRotationDecks;
							runner.PresetDeckSelected = (ConstructedFormat format, string deck, CancellationToken token) => SaveGoldStudioSelectedDeckAsync(account.Id, format, deck, token);
						}
						if (constructedRotationDecks.Count < 2)
						{
							AppendLogThreadSafe("[" + GetLogAccount(account) + "] 当前仅有一副可用卡组，将持续使用该卡组。");
						}
					}
					Func<UnityBridgeClient, IConstructedNavigator> navigatorFactory = null;
					if (arenaMode)
					{
						navigatorFactory = (UnityBridgeClient unityClient) =>
						{
							ArenaVariant arenaVariant = account.ArenaUndergroundPending && (activeSchedulePeriod == null || activeSchedulePeriod.RunMode == "ArenaUnderground")
								? ArenaVariant.Underground
								: ScriptRunMode.TryGetArenaVariant(settings2.RunMode, out var variant) ? variant : ArenaVariant.Normal;
							NeteaseDirectArenaDraftSource? draftSource = null;
							if (constructedStrategy is NeteaseDirectArenaStrategy direct)
							{
								draftSource = new NeteaseDirectArenaDraftSource();
								direct.AttachDraftSource(draftSource);
								direct.SetArenaVariant(arenaVariant);
							}
							else if (constructedStrategy is NeteaseNativeArenaStrategy native)
							{
								draftSource = new NeteaseDirectArenaDraftSource(boxNativeOrder: true);
								native.AttachDraftSource(draftSource);
								native.SetArenaVariant(arenaVariant);
							}
							HearthstoneArenaNavigator hearthstoneArenaNavigator = new HearthstoneArenaNavigator(
								unityClient, arenaVariant, settings2.UnityBridgeProcessId > 0 ? settings2.UnityBridgeProcessId : null,
								TimeSpan.FromMinutes(Math.Clamp(settings2.MatchmakingTimeoutMinutes, 1, 60)),
								IsMainlandHearthstoneRegion(settings2.HearthstoneRegion), draftSource, draftSource,
								!settings2.DoNotPurchaseArenaTicketsWithGold, null, account.ArenaUndergroundPending,
								settings2.StopAfterUndergroundArenaUnlocked, settings2.SpendAllGoldOnArenaTickets,
								ticketBudget: CreateArenaTicketBudget(account, settings2));
							hearthstoneArenaNavigator.BeforeMatchStartCheck = (CancellationToken token) => EvaluateBeforeMatchStartAsync(account, settings2, null, session2, null, token);
							hearthstoneArenaNavigator.RunLimitReached += (string reason) =>
							{
								DisableAccountAutoRun(account, reason);
								StopWatchdog(account.Id);
								ApplyAccountRunLimitStop(account, reason);
								session2.Cancellation.Cancel();
							};
							hearthstoneArenaNavigator.BeforeQueuePreparationCheck = () => CheckLatestScheduleBeforeMatch(account, session2);
							hearthstoneArenaNavigator.AutomaticModeChanged += (ArenaVariant mode, bool pending) =>
							{
								if (constructedStrategy is NeteaseDirectArenaStrategy directStrategy)
								{
									directStrategy.SetArenaVariant(mode);
								}
								else if (constructedStrategy is NeteaseNativeArenaStrategy nativeStrategy)
								{
									nativeStrategy.SetArenaVariant(mode);
								}
								LoginCredentialStore.SetAutomaticArenaMode(account.Id, ScriptRunMode.FromArenaVariant(mode), pending);
								account.RunMode = ScriptRunMode.FromArenaVariant(mode);
								account.ArenaUndergroundPending = pending;
								RunOnUi(() =>
								{
									RefreshAccountUi(account.Id);
								});
							};
							hearthstoneArenaNavigator.ArenaRoundSettled += (CompletedGameSummary summary) =>
							{
								PersistMatchHistory(account, summary);
							};
							hearthstoneArenaNavigator.ArenaRoundCompleted += (CompletedGameSummary summary) =>
							{
								PersistMatchHistory(account, summary);
								int num = Interlocked.Increment(ref arenaRoundsCompleted);
								AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [{GetLogAccount(account)}] 竞技场终极奖励已领取，本次脚本累计完成 {num} 轮。");
								if (settings2.EnableStopAfterArenaRounds && num >= Math.Max(1, settings2.StopAfterArenaRounds))
								{
									string reason = $"竞技场已完成 {num} 轮，达到设置的 {Math.Max(1, settings2.StopAfterArenaRounds)} 轮停止条件。";
									ApplyAccountRunLimitStop(account, reason);
									session2.Cancellation.Cancel();
								}
							};
							return hearthstoneArenaNavigator;
						};
					}
					await runner.RunAsync(settings2, constructedStrategy, session2.Cancellation.Token, () => ReadLiveConstructedSettingsForRunningPeriod(account.Id, activeSchedulePeriod) with
					{
						RankControlConcedeNextMatch = (constructedRankControlState?.ShouldConcedeNextMatch ?? false)
					}, async (CancellationToken cancellationToken2) =>
					{
						if (!arenaMode && constructedRotationDecks.Count >= 2)
						{
							await RotateConstructedDeckAfterGameAsync(account, activeSchedulePeriod, constructedRotationDecks, cancellationToken2);
						}
						return await EvaluateAccountRunLimitsAfterGameAsync(account, settings2, arenaMode ? "竞技场对局结束" : "传统对局结束", cancellationToken2, (!arenaMode && IsLegendQuotaStrategy(settings2.ConstructedStrategyName)) ? ((Func<HearthstoneAccountDetailsSnapshot, CancellationToken, Task>)((HearthstoneAccountDetailsSnapshot snapshot, CancellationToken token) => SynchronizeLegendQuotaAfterGameAsync(account, settings2, snapshot, token))) : null);
					}, navigatorFactory, (!arenaMode) ? ((Func<ConstructedSettings, CancellationToken, Task<MatchStartPreflightResult>>)((ConstructedSettings constructedSettings, CancellationToken cancellationToken2) => EvaluateBeforeMatchStartAsync(account, settings2, constructedSettings.Format, session2, constructedRankControlState, cancellationToken2))) : null, () => CheckLatestScheduleBeforeMatch(account, session2));
				}
			}
			catch (OperationCanceledException)
			{
				AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [{GetLogAccount(account)}] 脚本已停止");
			}
			catch (GoldStudioDeckCompatibilityException ex3)
			{
				AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [{GetLogAccount(account)}] {ex3.Message}");
				await GoldUiAsync(() =>
				{
					if ((TryGetBotSession(account.Id, out BotAccountSession session3) ? session3 : null) == session2)
					{
						_goldStudioDeckCompatibilityBlocks[account.Id] = 0;
						StopWatchdog(account.Id);
						SetAccountRowStatus(account.Id, GoldStudioRunPolicy.Describe(GoldStudioRunState.DeckCompatibilityUnavailable));
					}
					return Task.FromResult(result: true);
				});
			}
			catch (GoldStudioPreparationPausedException ex4)
			{
				GoldStudioPreparationPausedException ex5 = ex4;
				LogGoldStudioRunState(account, ex5.State);
				await GoldUiAsync(() =>
				{
					if ((TryGetBotSession(account.Id, out BotAccountSession session3) ? session3 : null) == session2)
					{
						StopWatchdog(account.Id);
						SetAccountRowStatus(account.Id, GoldStudioRunPolicy.Describe(ex5.State));
					}
					return Task.FromResult(result: true);
				});
			}
			catch (Exception ex6)
			{
				if (MemoryFailure.Is(ex6))
				{
					TryRecoverMemoryFailure(account, session2, nameof(OutOfMemoryException));
				}
				AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [{GetLogAccount(account)}] 脚本异常: {ex6.Message}");
			}
			finally
			{
				if (arenaMode && constructedStrategy is IAsyncDisposable arenaStrategy)
				{
					try
					{
						await arenaStrategy.DisposeAsync();
					}
					catch (Exception ex)
					{
						AppendLogThreadSafe($"[{GetLogAccount(account)}] 竞技场策略退出清理失败：{ex.Message}");
					}
				}
				await TryRestoreManualTrafficCaptureContextAsync(account.Id, session2.SessionId);
				CompleteAccountDetailsRuntime(session2);
				RunOnUi(() =>
				{
					SetRunningUi();
					RefreshAccountRuntimeDisplay();
				});
			}
		});
		StartWatchdog(account, settings2, session2);
		RefreshAccountRuntimeDisplay();
		return IsBotRunning(account.Id);
	}

	private async Task<NewcomerEligibilityProbeResult> EnsureNewcomerTutorialEligibilityAsync(LoginCredential account, CancellationToken cancellationToken)
	{
		UnityBridgeClient client = new UnityBridgeClient(GetPipeName(account.Id))
		{
			FailOnDuplicateLogin = true
		};
		return await EnsureApprenticeEligibilityAsync(account, client, cancellationToken);
	}

	private async Task<bool> TryDismissStartScreenForNewcomerProbeAsync(UnityBridgeClient client, LoginCredential account, CancellationToken cancellationToken)
	{
		BridgeResponse bridgeResponse = await client.SendAsync("dismissStartScreen", new
		{
			dryRun = true
		}, 5000, cancellationToken);
		if (!bridgeResponse.Ok || bridgeResponse.Data.ValueKind != JsonValueKind.Object || !bridgeResponse.Data.TryGetProperty("visible", out var value) || value.ValueKind != JsonValueKind.True)
		{
			return false;
		}
		BridgeResponse bridgeResponse2 = await client.SendAsync("dismissStartScreen", new
		{
			force = false
		}, 8000, cancellationToken);
		bool dismissed = bridgeResponse2.Ok && bridgeResponse2.Data.ValueKind == JsonValueKind.Object && bridgeResponse2.Data.TryGetProperty("dismissed", out var dismissedValue) && dismissedValue.ValueKind == JsonValueKind.True;
		if (dismissed)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] [{GetLogAccount(account)}] 已先关闭国服启动页，" + "继续读取学徒通行证和新手前置任务状态。");
		}
		return dismissed;
	}

	private async Task<string?> EvaluateAccountRunLimitsAsync(LoginCredential account, BotSettings runtimeSettings, string trigger, CancellationToken cancellationToken, Func<HearthstoneAccountDetailsSnapshot, CancellationToken, Task>? snapshotObserver = null)
	{
		BotSettings botSettings = AccountModeRuntimeSettingsResolver.Resolve(LoadSettings(), account.Id);
		GoldStudioLocalItem goldStudioLocalItem = GoldStudioItem(account);
		BotSettings botSettings2 = runtimeSettings with
		{
			EnableStopAtConstructedRank = false,
			StopAtConstructedRank = botSettings.StopAtConstructedRank,
			EnableStopAtLegendRank = false,
			StopAtLegendRank = botSettings.StopAtLegendRank,
			EnableStopAtGold = ((goldStudioLocalItem != null) ? (goldStudioLocalItem.StopCondition == "Gold") : botSettings.EnableStopAtGold),
			StopAtGold = GoldStudioItem(account)?.TargetGold ?? botSettings.StopAtGold
		};
		BotSettings runtimeSettings2 = botSettings2;
		return await RefreshAccountDetailsAndEvaluateRunLimitsAsync(account, runtimeSettings2, trigger, cancellationToken, snapshotObserver);
	}

	private async Task<MatchStartPreflightResult> EvaluateBeforeMatchStartAsync(LoginCredential account, BotSettings runtimeSettings, ConstructedFormat? constructedFormat, BotAccountSession session, ConstructedRankControlRuntimeState? rankControlState, CancellationToken cancellationToken)
	{
		MatchStartPreflightResult matchStartPreflightResult = CheckDeferredStopBeforeMatch(account, session);
		if ((object)matchStartPreflightResult != null)
		{
			return matchStartPreflightResult;
		}
		INeteaseSharedAuthenticationPreparation sharedAuthentication = session.SharedAuthentication;
		if (sharedAuthentication != null)
		{
			await sharedAuthentication.RefreshSharedAuthenticationBeforeMatchAsync(cancellationToken);
		}
		MatchStartPreflightResult matchStartPreflightResult2 = await CheckNeteaseCaptureBeforeMatchAsync(runtimeSettings, cancellationToken);
		if (matchStartPreflightResult2.Decision != MatchStartPreflightDecision.Allow)
		{
			return matchStartPreflightResult2;
		}
		if (!string.IsNullOrEmpty(account.GoldStudioMetadata))
		{
			MatchStartPreflightResult matchStartPreflightResult3 = CheckGoldStudioBeforeMatch(account, session);
			if ((object)matchStartPreflightResult3 != null)
			{
				return matchStartPreflightResult3;
			}
			ApprenticeGraduationResult apprenticeGraduationResult = await CheckApprenticeGraduationAsync(account, new ApprenticeGraduationCoordinator(new UnityBridgeClient(GetPipeName(account.Id))), cancellationToken);
			if (!apprenticeGraduationResult.Completed)
			{
				return session.MatchStartWait.Wait("studio-apprentice", apprenticeGraduationResult.Reason, "", DateTimeOffset.UtcNow);
			}
			HearthstoneAccountDetailsSnapshot goldSnapshot = null;
			string text;
			try
			{
				text = await EvaluateAccountRunLimitsAsync(account, runtimeSettings, "匹配前工作室目标复核", cancellationToken, (HearthstoneAccountDetailsSnapshot hearthstoneAccountDetailsSnapshot, CancellationToken _) =>
				{
					goldSnapshot = hearthstoneAccountDetailsSnapshot;
					return Task.CompletedTask;
				});
			}
			catch (Exception ex) when (!(ex is OperationCanceledException))
			{
				return session.MatchStartWait.Wait("studio-target", "等待工作室目标数据读取恢复", MatchStartDataReadiness.Compact(ex.Message), DateTimeOffset.UtcNow);
			}
			if (!string.IsNullOrEmpty(text))
			{
				session.MatchStartWait.Reset();
				ApplyAccountRunLimitStop(account, text);
				return MatchStartPreflightResult.StopFor(text);
			}
			if (goldSnapshot?.InGame ?? false)
			{
				session.MatchStartWait.Reset();
				return MatchStartPreflightResult.WaitFor("等待当前对局结束后读取工作室目标数据");
			}
			GoldStudioLocalItem goldStudioLocalItem = GoldStudioItem(account);
			bool flag = goldStudioLocalItem?.StopCondition == "Rank";
			ConstructedFormat? constructedFormat2 = (flag ? new ConstructedFormat?((goldStudioLocalItem.Mode == "Constructed:Wild") ? ConstructedFormat.Wild : ConstructedFormat.Standard) : ((ConstructedFormat?)null));
			bool checkBoxLegend = NeteaseBoxLegendPatchPreparation.AppliesTo(runtimeSettings.ConstructedStrategyName, constructedFormat);
			string text2 = ((goldSnapshot == null) ? "等待工作室目标数据读取恢复" : MatchStartDataReadiness.GetBlockingReason(goldSnapshot, flag ? constructedFormat2 : constructedFormat, flag | checkBoxLegend, !flag));
			if (flag && constructedFormat != constructedFormat2)
			{
				text2 = "当前模式与云端目标段位模式不一致，请同步工作室设置后重试。";
			}
			if (text2 != null)
			{
				return session.MatchStartWait.Wait("studio-target", text2, (goldSnapshot == null) ? "未取得账号快照" : MatchStartDataReadiness.Describe(goldSnapshot, null), DateTimeOffset.UtcNow);
			}
			rankControlState?.SetShouldConcedeNextMatch(value: false);
			rankControlState?.SetDrainingToZero(value: false);
			session.MatchStartWait.Reset();
			if (checkBoxLegend)
			{
				MatchStartPreflightResult patchStop = await PrepareLegendPatchBeforeMatchAsync(account, runtimeSettings, constructedFormat, session, MatchStartDataReadiness.GetRank(goldSnapshot, constructedFormat), cancellationToken);
				if (patchStop != null)
				{
					return patchStop;
				}
			}
			return CheckDeferredStopBeforeMatch(account, session) ?? CheckGoldStudioBeforeMatch(account, session) ?? MatchStartPreflightResult.AllowStart;
		}
		MatchStartPreflightResult matchStartPreflightResult4 = CheckLatestScheduleBeforeMatch(account, session);
		if ((object)matchStartPreflightResult4 != null)
		{
			return matchStartPreflightResult4;
		}
		rankControlState?.SetShouldConcedeNextMatch(value: false);
		BotSettings botSettings = AccountModeRuntimeSettingsResolver.Resolve(LoadSettings(), account.Id);
		bool flag2;
		if (constructedFormat.HasValue)
		{
			ConstructedFormat valueOrDefault = constructedFormat.GetValueOrDefault();
			if ((uint)valueOrDefault <= 1u)
			{
				flag2 = true;
				goto IL_05f6;
			}
		}
		flag2 = false;
		goto IL_05f6;
		IL_05f6:
		bool flag3 = flag2;
		bool legendQuotaStrategy = flag3 && IsLegendQuotaStrategy(runtimeSettings.ConstructedStrategyName);
		BotSettings limitSettings = runtimeSettings with
		{
			EnableStopAtConstructedRank = (flag3 && botSettings.EnableStopAtConstructedRank),
			StopAtConstructedRank = botSettings.StopAtConstructedRank,
			EnableStopAtLegendRank = (flag3 && botSettings.EnableStopAtLegendRank),
			StopAtLegendRank = botSettings.StopAtLegendRank,
			EnableConstructedRankControl = (flag3 && botSettings.EnableConstructedRankControl),
			ConstructedRankControlTarget = botSettings.ConstructedRankControlTarget,
			EnableStopAtGold = botSettings.EnableStopAtGold,
			StopAtGold = botSettings.StopAtGold
		};
		bool requireRank = (limitSettings.EnableStopAtConstructedRank || limitSettings.EnableStopAtLegendRank || limitSettings.EnableConstructedRankControl) | legendQuotaStrategy;
		if (!requireRank && !limitSettings.EnableStopAtGold)
		{
			rankControlState?.SetDrainingToZero(value: false);
			session.MatchStartWait.Reset();
			return CheckDeferredStopBeforeMatch(account, session) ?? MatchStartPreflightResult.AllowStart;
		}
		string waitScope = $"{constructedFormat}:{requireRank}:{limitSettings.EnableStopAtGold}:{legendQuotaStrategy}:{limitSettings.StopAtConstructedRank}:{limitSettings.StopAtLegendRank}:{limitSettings.ConstructedRankControlTarget}:{limitSettings.StopAtGold}";
		HearthstoneAccountDetailsSnapshot snapshot;
		try
		{
			snapshot = await ReadAccountDetailsSnapshotAsync(account.Id, allowInGame: false, cancellationToken, "匹配前必要数据检查", limitSettings.EnableConstructedRankControl);
		}
		catch (Exception ex2) when (!(ex2 is OperationCanceledException))
		{
			return session.MatchStartWait.Wait(waitScope, "等待匹配前账号数据读取恢复", MatchStartDataReadiness.Compact(ex2.Message), DateTimeOffset.UtcNow);
		}
		if (snapshot.InGame)
		{
			session.MatchStartWait.Reset();
			return MatchStartPreflightResult.WaitFor("等待当前对局结束后读取匹配前数据");
		}
		HearthstoneConstructedRankSnapshot rank = MatchStartDataReadiness.GetRank(snapshot, constructedFormat);
		string blockingReason = MatchStartDataReadiness.GetBlockingReason(snapshot, constructedFormat, requireRank, limitSettings.EnableStopAtGold);
		if (blockingReason != null)
		{
			return session.MatchStartWait.Wait(waitScope, blockingReason, MatchStartDataReadiness.Describe(snapshot, constructedFormat), DateTimeOffset.UtcNow);
		}
		if (snapshot.Ready)
		{
			AccountProgressSummary summary = _accountProgressCacheStore.Merge(account.Id, snapshot, DateTimeOffset.Now);
			UpdateAccountResourcesCell(account.Id, summary);
		}
		if (legendQuotaStrategy)
		{
			LegendQuotaResult legendQuotaResult = await EvaluateLegendQuotaBeforeMatchAsync(account, constructedFormat.Value, rank, cancellationToken);
			if (!legendQuotaResult.Success)
			{
				return session.MatchStartWait.Wait(waitScope, "等待服务器传说额度同步", MatchStartDataReadiness.Compact(legendQuotaResult.Message), DateTimeOffset.UtcNow);
			}
			_legendStateBeforeMatch[account.Id] = rank.IsLegend;
			if (!legendQuotaResult.Allowed)
			{
				string message = legendQuotaResult.Message;
				session.MatchStartWait.Reset();
				DisableAccountAutoRun(account, message);
				QueueAccountStopAfterPreflight(account, session, message, disarmSchedule: true, stopClient: false);
				return MatchStartPreflightResult.StopFor(message);
			}
		}
		AccountRunStopDecision accountRunStopDecision = AccountRunStopPolicy.Evaluate(limitSettings, snapshot, constructedFormat);
		ConstructedRankControlDecision rankControlDecision = ConstructedRankControlPolicy.Evaluate(limitSettings.EnableConstructedRankControl, limitSettings.ConstructedRankControlTarget, rank, rankControlState?.DrainingToZero ?? false);
		if (limitSettings.EnableConstructedRankControl)
		{
			rankControlState?.SetDrainingToZero(rankControlDecision.ShouldConcede);
		}
		else
		{
			rankControlState?.SetDrainingToZero(value: false);
		}
		rankControlState?.SetShouldConcedeNextMatch(rankControlDecision.ShouldConcede);
		if (rankControlDecision.TargetAdjusted)
		{
			RunOnUi(() =>
			{
				ApplyAdjustedConstructedRankControlTarget(account.Id, rank, rankControlDecision.EffectiveTarget);
			});
		}
		string value;
		if (rank.IsLegend)
		{
			value = ((rank.LegendRank > 0) ? $"传说 {rank.LegendRank:N0} 名" : "传说");
		}
		else
		{
			value = (string.IsNullOrWhiteSpace(rank.DisplayName) ? rank.RankName : rank.DisplayName);
		}
		AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [{GetLogAccount(account)}] " + (requireRank ? $"点击开始前{((constructedFormat == ConstructedFormat.Standard) ? "标准" : "狂野")}段位检查：{value}，{rank.Stars} 星；" : "点击开始前金币目标检查：") + (limitSettings.EnableStopAtGold ? $"金币 {snapshot.Gold}；" : "") + (limitSettings.EnableConstructedRankControl ? ("控分目标 " + rankControlDecision.EffectiveTarget.DisplayName + "，" + (rankControlDecision.ShouldConcede ? "下一局投降；" : "下一局正常对战；")) : "") + (accountRunStopDecision.ShouldStop ? ("命中停机条件：" + accountRunStopDecision.Reason) : "未达到停机条件。"));
		session.MatchStartWait.Reset();
		if (!accountRunStopDecision.ShouldStop)
		{
			MatchStartPreflightResult legendPatchResult = await PrepareLegendPatchBeforeMatchAsync(account, runtimeSettings, constructedFormat, session, rank, cancellationToken);
			if (legendPatchResult != null)
			{
				return legendPatchResult;
			}
			return CheckDeferredStopBeforeMatch(account, session) ?? CheckLatestScheduleBeforeMatch(account, session) ?? MatchStartPreflightResult.AllowStart;
		}
		QueueAccountStopAfterPreflight(account, session, accountRunStopDecision.Reason, disarmSchedule: true);
		return MatchStartPreflightResult.StopFor("已按运行限制停止：" + accountRunStopDecision.Reason);
	}

	private async Task<MatchStartPreflightResult?> PrepareLegendPatchBeforeMatchAsync(LoginCredential account, BotSettings settings, ConstructedFormat? format, BotAccountSession session, HearthstoneConstructedRankSnapshot rank, CancellationToken cancellationToken)
	{
		if (!NeteaseBoxLegendPatchPreparation.RequiresInspection(settings.ConstructedStrategyName, format, rank))
		{
			return null;
		}
		await _neteaseBoxLegendRankPatchGate.WaitAsync(cancellationToken);
		try
		{
			ValidateSession();
			string directory = await Task.Run(() => NeteaseBoxLegendRankPatch.FindInstallationDirectory(), cancellationToken);
			NeteaseBoxLegendRankPatchState state = await Task.Run(() => NeteaseBoxLegendRankPatch.InspectInstallation(directory), cancellationToken);
			await session.LegendPatchPreparation.PrepareAsync(state, async (CancellationToken token) =>
			{
				ValidateSession();
				_neteaseBoxLegendRankPatchOperationRunning = true;
				RunOnUi(() =>
				{
					neteaseBoxLegendRankPatchCheckBox.Enabled = false;
					saveButton.Enabled = false;
				});
				Log("当前模式已达传说，确认盒子为支持的原版，正在自动安装传说补丁并重启盒子。");
				token.ThrowIfCancellationRequested();
				NeteaseBoxLegendRankPatchResult neteaseBoxLegendRankPatchResult = await NeteaseBoxLegendRankPatchCommand.RunElevatedAsync(enabled: true, directory, requireOriginal: true);
				if (neteaseBoxLegendRankPatchResult.State != NeteaseBoxLegendRankPatchState.CompatiblePatched || (neteaseBoxLegendRankPatchResult.Changed && !neteaseBoxLegendRankPatchResult.BoxRestarted))
				{
					throw new InvalidOperationException(neteaseBoxLegendRankPatchResult.Message);
				}
				Log(neteaseBoxLegendRankPatchResult.Message);
				RunOnUi(() =>
				{
					try
					{
						SaveSettings(LoadSettings() with
						{
							EnableNeteaseBoxLegendRankPatch = true
						});
						neteaseBoxLegendRankPatchCheckBox.Checked = true;
					}
					catch (Exception ex2)
					{
						Log("传说补丁已安装，但勾选状态保存失败：" + ex2.Message);
					}
				});
			}, async (CancellationToken token) =>
			{
				ValidateSession();
				Log("传说补丁已就绪，等待盒子重新绑定本账号后再开始匹配。");
				NeteaseBoxConstructedStrategy neteaseBoxConstructedStrategy = session.BoxConstructedStrategy ?? throw new InvalidOperationException("最强AI会话已变化，已取消匹配。");
				neteaseBoxConstructedStrategy.ResetWinRate();
				await neteaseBoxConstructedStrategy.InitializeAsync(new ConstructedStrategyRuntimeContext(session.Client.ProcessId, settings.UnityBridgePipeName), token);
				await NeteaseBoxTargetBinding.WaitForConfirmedHelperTargetAsync(directory, session.Client.ProcessId, token);
				ValidateSession();
				Log($"传说补丁已验证，盒子已重新绑定本账号 PID={session.Client.ProcessId}，继续匹配前检查。");
			}, cancellationToken);
			return null;
		}
		catch (Exception ex) when (!(ex is OperationCanceledException))
		{
			string text = "最强AI传说补丁准备失败：" + ex.Message;
			Log(text);
			QueueAccountStopAfterPreflight(account, session, text, disarmSchedule: true, stopClient: false);
			return MatchStartPreflightResult.StopFor(text);
		}
		finally
		{
			if (_neteaseBoxLegendRankPatchOperationRunning)
			{
				_neteaseBoxLegendRankPatchOperationRunning = false;
				RunOnUi(() =>
				{
					neteaseBoxLegendRankPatchCheckBox.Enabled = CanUseStandardLadderRankPatch;
					saveButton.Enabled = true;
				});
			}
			_neteaseBoxLegendRankPatchGate.Release();
		}
		void Log(string message)
		{
			AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [{GetLogAccount(account)}] {message}");
		}
		void ValidateSession()
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (!session.Client.IsRunning() || !TryGetBotSession(account.Id, out BotAccountSession session2) || session2 != session)
			{
				throw new OperationCanceledException("账号会话已变化，已取消传说补丁准备。", cancellationToken);
			}
		}
	}

	private static bool IsLegendQuotaStrategy(string? strategyName)
	{
		if (!string.Equals(strategyName, "NeteaseBoxConstructed", StringComparison.OrdinalIgnoreCase))
		{
			return IsDirectConstructedStrategy(strategyName);
		}
		return true;
	}

	private static bool IsDirectConstructedStrategy(string? strategyName)
	{
		if (!string.Equals(strategyName, "NeteaseDirectConstructed", StringComparison.OrdinalIgnoreCase) && !string.Equals(strategyName, "NeteaseNativeConstructed", StringComparison.OrdinalIgnoreCase))
		{
			return string.Equals(strategyName, "NeteaseFileConstructed", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private Task<LegendQuotaResult> EvaluateLegendQuotaBeforeMatchAsync(LoginCredential account, ConstructedFormat format, HearthstoneConstructedRankSnapshot rank, CancellationToken cancellationToken)
	{
		return Task.FromResult(new LegendQuotaResult(Success: true, Allowed: true, "local_runtime", "本地运行：已跳过传说额度校验，允许直接匹配。", "", 0, 0, 9999, 0, AccountAuthorized: true, ReservationActive: false, QuotaConsumed: false, DateTime.UtcNow));
	}

	private Task SynchronizeLegendQuotaAfterGameAsync(LoginCredential account, BotSettings runtimeSettings, HearthstoneAccountDetailsSnapshot snapshot, CancellationToken cancellationToken)
	{
		return Task.CompletedTask;
	}

	private void DisableAccountAutoRun(LoginCredential account, string reason)
	{
		LoginCredential loginCredential = LoginCredentialStore.LoadById(account.Id) ?? account;
		if (loginCredential.AutoRunEnabled)
		{
			loginCredential.AutoRunEnabled = false;
			LoginCredentialStore.Save(loginCredential);
			AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [{GetLogAccount(account)}] 已取消“自动”勾选：{reason}");
			RunOnUi(() =>
			{
				RefreshAccountUi(account.Id);
			});
		}
	}

	private void QueueAccountStopAfterPreflight(LoginCredential account, BotAccountSession session, string reason, bool disarmSchedule, bool stopClient = true)
	{
		if (disarmSchedule)
		{
			RunOnUi(() =>
			{
				if (DisarmScheduleForAccount(account.Id))
				{
					PersistScheduleArmedAccountIds();
				}
				SetAccountRowStatus(account.Id, "已达运行限制");
				AppendLog($"[{DateTime.Now:HH:mm:ss}] [{GetLogAccount(account)}] 已停止本账号脚本并解除自动调度：{reason}");
			});
		}
		else
		{
			AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [{GetLogAccount(account)}] {reason}");
		}
		session.Cancellation.Cancel();
		if (_preMatchStopOperations.TryAdd(account.Id, 0))
		{
			CompletePreMatchStopAsync();
		}
		async Task CompletePreMatchStopAsync()
		{
			try
			{
				await _accountOperations.RunAsync(account.Id, async (CancellationToken _) =>
				{
					if ((TryGetBotSession(account.Id, out BotAccountSession session2) ? session2 : null) == session)
					{
						await StopBotForAccountAsync(account.Id);
						if (stopClient && GoldStudioMayCloseClient(account))
						{
							await StopClientForAccountAsync(account);
						}
					}
				}, () =>
				{
					AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [{GetLogAccount(account)}] 正在执行其他账号操作，" + "本次停止操作将在当前操作完成后继续。");
				});
			}
			finally
			{
				_preMatchStopOperations.TryRemove(account.Id, out var _);
			}
		}
	}

	private async Task<string?> EvaluateAccountRunLimitsAfterGameAsync(LoginCredential account, BotSettings runtimeSettings, string trigger, CancellationToken cancellationToken, Func<HearthstoneAccountDetailsSnapshot, CancellationToken, Task>? snapshotObserver = null)
	{
		string text = await EvaluateAccountRunLimitsAsync(account, runtimeSettings, trigger, cancellationToken, snapshotObserver);
		if (!string.IsNullOrWhiteSpace(text))
		{
			ApplyAccountRunLimitStop(account, text);
		}
		return text;
	}

	private void ApplyAccountRunLimitStop(LoginCredential account, string reason)
	{
		GoldStudioLocalItem goldStudioLocalItem = GoldStudioItem(account);
		if (goldStudioLocalItem != null && goldStudioLocalItem.State == "finalizing")
		{
			AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [{GetLogAccount(account)}] {reason}");
			RunOnUi(() =>
			{
				SetAccountRowStatus(account.Id, "等待最终数据同步");
			});
			return;
		}
		if (TryGetBotSession(account.Id, out BotAccountSession session2))
		{
			QueueAccountStopAfterPreflight(account, session2, reason, disarmSchedule: true);
			return;
		}
		RunOnUi(() =>
		{
			if (DisarmScheduleForAccount(account.Id))
			{
				PersistScheduleArmedAccountIds();
			}
			foreach (DataGridViewRow item in (IEnumerable)accountGridView.Rows)
			{
				if (string.Equals(item.Cells["Id"].Value?.ToString(), account.Id, StringComparison.Ordinal))
				{
					item.Cells["RuntimeStatus"].Value = "已达运行限制";
					break;
				}
			}
			AppendLog($"[{DateTime.Now:HH:mm:ss}] [{GetLogAccount(account)}] 已停止本账号脚本并解除自动调度：{reason}");
		});
		StopClientForAccountAsync(account);
	}

	private void ContinueOriginalAccountModeAfterNewcomerTutorial(string accountId, BotAccountSession completedSession)
	{
		LoginCredential account = LoginCredentialStore.LoadById(accountId);
		if (account == null)
		{
			return;
		}
		if (account.NewcomerTutorialEnabled)
		{
			account.NewcomerTutorialEnabled = false;
			LoginCredentialStore.Save(account);
		}
		AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [{GetLogAccount(account)}] 学徒路线和奖励已全部完成，" + "已自动关闭新手教程；正在继续账号原脚本模式。");
		RunOnUi(() =>
		{
			RefreshAccountUi(accountId);
		});
		Task.Run(async () =>
		{
			_ = 1;
			try
			{
				if (completedSession.Task != null)
				{
					await completedSession.Task;
				}
				TaskCompletionSource<bool> completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
				RunOnUi(async () =>
				{
					try
					{
						LoginCredential loginCredential = LoginCredentialStore.LoadById(accountId);
						TaskCompletionSource<bool> taskCompletionSource = completion;
						bool flag = loginCredential != null;
						if (flag)
						{
							flag = await StartBotForAccountAsync(loginCredential);
						}
						taskCompletionSource.TrySetResult(flag);
					}
					catch (Exception ex2)
					{
						AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [{GetLogAccount(account)}] 恢复原脚本模式失败：{ex2.Message}");
						completion.TrySetResult(result: false);
					}
				});
				await completion.Task;
			}
			catch (Exception ex)
			{
				AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [{GetLogAccount(account)}] 新手教程完成后的脚本交接失败：{ex.Message}");
			}
		});
	}

	private static bool UsesNeteaseBoxInOriginalAccountMode(LoginCredential account, LoginSchedulePeriod? schedulePeriod)
	{
		string value = ((!string.IsNullOrWhiteSpace(schedulePeriod?.RunMode)) ? schedulePeriod.RunMode : account.RunMode);
		bool flag = ScriptRunMode.IsConstructed(value);
		bool flag2 = ScriptRunMode.IsArena(value);
		string text;
		if (flag2)
		{
			text = ((!string.IsNullOrWhiteSpace(schedulePeriod?.ArenaStrategyName)) ? schedulePeriod.ArenaStrategyName : account.ArenaStrategyName);
		}
		else if (flag)
		{
			text = ((!string.IsNullOrWhiteSpace(schedulePeriod?.ConstructedStrategyName)) ? schedulePeriod.ConstructedStrategyName : account.ConstructedStrategyName);
		}
		else
		{
			text = ((!string.IsNullOrWhiteSpace(schedulePeriod?.StrategyName)) ? schedulePeriod.StrategyName : account.StrategyName);
		}
		string a = text;
		string b;
		if (flag2)
		{
			b = "NeteaseBoxArena";
		}
		else
		{
			b = (flag ? "NeteaseBoxConstructed" : "NeteaseBoxBattlegroundsMax10");
		}
		return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
	}

	private ConstructedSettings ReadLiveConstructedSettingsForAccount(string accountId)
	{
		LoginCredential loginCredential = LoginCredentialStore.LoadById(accountId);
		return ReadLiveConstructedSettingsForRunningPeriod(accountId, (loginCredential == null) ? null : LoginCredentialStore.GetActiveSchedulePeriod(loginCredential, DateTime.Now.TimeOfDay));
	}

	private ConstructedSettings ReadLiveConstructedSettingsForRunningPeriod(string accountId, LoginSchedulePeriod? runningPeriod)
	{
		BotSettings botSettings = LoadSettings();
		LoginCredential loginCredential = LoginCredentialStore.LoadById(accountId);
		ConstructedSettings constructedSettings = ConstructedSettings.FromBotSettings((loginCredential == null) ? botSettings : ApplyAccountOverrides(botSettings, loginCredential, (runningPeriod == null) ? null : (LoginCredentialStore.GetSchedulePeriods(loginCredential).FirstOrDefault((LoginSchedulePeriod period) => period.StartTime == runningPeriod.StartTime && period.EndTime == runningPeriod.EndTime) ?? runningPeriod)));
		if (TryGetBotSession(accountId, out BotAccountSession session))
		{
			ConstructedSettings runningConstructedProfile = session.RunningConstructedProfile;
			if ((object)runningConstructedProfile != null)
			{
				return constructedSettings with
				{
					Format = runningConstructedProfile.Format,
					DeckName = runningConstructedProfile.DeckName,
					DeckIndex = runningConstructedProfile.DeckIndex,
					StrategyName = runningConstructedProfile.StrategyName
				};
			}
		}
		return constructedSettings;
	}

	private BotSettings ApplyAccountOverrides(BotSettings baseSettings, LoginCredential account, LoginSchedulePeriod? schedulePeriod = null)
	{
		baseSettings = ApplyGoldStudioRuntimeSettings(account, AccountModeRuntimeSettingsResolver.Resolve(baseSettings, account.Id));
		string text = schedulePeriod?.RunMode;
		string requestedMode;
		if (string.IsNullOrWhiteSpace(text))
		{
			requestedMode = (string.IsNullOrWhiteSpace(account.RunMode) ? baseSettings.RunMode : account.RunMode);
		}
		else
		{
			requestedMode = text;
		}
		requestedMode = LoginCredentialStore.ResolvePendingArenaMode(account, requestedMode);
		bool flag = ScriptRunMode.IsConstructed(requestedMode);
		bool flag2 = ScriptRunMode.IsArena(requestedMode);
		string text2 = (schedulePeriod?.ConstructedDeckName ?? account.ConstructedDeckName)?.Trim() ?? "";
		int num = schedulePeriod?.ConstructedDeckIndex ?? account.ConstructedDeckIndex;
		int? constructedDeckIndex;
		if (string.IsNullOrWhiteSpace(text2))
		{
			constructedDeckIndex = ((num >= 0) ? new int?(num) : ((int?)null));
		}
		else
		{
			constructedDeckIndex = null;
		}
		if (account.NewcomerTutorialEnabled || !string.IsNullOrWhiteSpace(account.GoldStudioMetadata))
		{
			if (schedulePeriod != null && schedulePeriod.ConstructedDeckIndex >= 0)
			{
				text2 = "";
			}
			else if (string.IsNullOrWhiteSpace(schedulePeriod?.ConstructedDeckName))
			{
				text2 = (string.IsNullOrWhiteSpace(account.ConstructedDeckName) ? baseSettings.ConstructedDeckName : account.ConstructedDeckName.Trim());
			}
			else
			{
				text2 = schedulePeriod.ConstructedDeckName.Trim();
			}
			if (string.IsNullOrWhiteSpace(text2))
			{
				if (schedulePeriod != null && schedulePeriod.ConstructedDeckIndex >= 0)
				{
					constructedDeckIndex = schedulePeriod.ConstructedDeckIndex;
				}
				else
				{
					constructedDeckIndex = ((account.ConstructedDeckIndex >= 0) ? new int?(account.ConstructedDeckIndex) : baseSettings.ConstructedDeckIndex);
				}
			}
			else
			{
				constructedDeckIndex = null;
			}
		}
		string value = ((!string.IsNullOrWhiteSpace(schedulePeriod?.StrategyName)) ? schedulePeriod.StrategyName : account.StrategyName);
		string text3 = ((!string.IsNullOrWhiteSpace(schedulePeriod?.ConstructedFormat)) ? schedulePeriod.ConstructedFormat : account.ConstructedFormat);
		if (GoldStudioItem(account) != null)
		{
			text2 = account.ConstructedDeckName;
			constructedDeckIndex = (string.IsNullOrWhiteSpace(text2) ? new int?(Math.Max(0, account.ConstructedDeckIndex)) : ((int?)null));
			text3 = account.ConstructedFormat;
		}
		string value2 = ((!string.IsNullOrWhiteSpace(schedulePeriod?.ConstructedStrategyName)) ? schedulePeriod.ConstructedStrategyName : account.ConstructedStrategyName);
		string name = ((!string.IsNullOrWhiteSpace(schedulePeriod?.ArenaStrategyName)) ? schedulePeriod.ArenaStrategyName : account.ArenaStrategyName);
		bool newcomerTutorialEnabled = account.NewcomerTutorialEnabled;
		ArenaVariant variant;
		return NewcomerTutorialRuntimePolicy.Apply(baseSettings with
		{
			HearthstoneRegion = (string.IsNullOrWhiteSpace(account.Region) ? "CN" : account.Region.Trim().ToUpperInvariant()),
			RunMode = ((!flag2) ? (flag ? "Constructed" : (ScriptRunMode.IsBattlegroundsDuos(requestedMode) ? "BattlegroundsDuos" : "Battlegrounds")) : (ScriptRunMode.TryGetArenaVariant(requestedMode, out variant) ? ScriptRunMode.FromArenaVariant(variant) : "ArenaNormal")),
			ConstructedEnabled = flag,
			StrategyName = (ScriptRunMode.IsBattlegroundsDuos(requestedMode) ? BattlegroundsDuosStrategyCatalog.Normalize(value) : (string.IsNullOrWhiteSpace(value) ? ParseBattlegroundsStrategyName(baseSettings.StrategyName) : ParseBattlegroundsStrategyName(value))),
			ConstructedFormat = (string.IsNullOrWhiteSpace(text3) ? baseSettings.ConstructedFormat : text3),
			ConstructedDeckName = text2,
			ConstructedDeckIndex = constructedDeckIndex,
			ConstructedStrategyName = (string.IsNullOrWhiteSpace(value2) ? ParseConstructedStrategyName(baseSettings.ConstructedStrategyName) : ParseConstructedStrategyName(value2)),
			ArenaStrategyName = ArenaStrategyCatalog.Normalize(name),
			ConstructedAutoQueue = (HasOneGameStopRequest(account.Id) || (account.ConstructedAutoQueue ?? baseSettings.ConstructedAutoQueue)),
			ConstructedDryRun = (account.ConstructedDryRun ?? baseSettings.ConstructedDryRun),
			NewcomerTutorialEnabled = newcomerTutorialEnabled,
			AutoNavigateToConstructed = (flag | flag2),
			AutoNavigateToArena = flag2
		}, newcomerTutorialEnabled);
	}

	private string BuildAccountScheduleProfileKey(LoginCredential account, LoginSchedulePeriod? period, BotSettings settings)
	{
		BotSettings botSettings = ApplyGoldStudioRuntimeSettings(account, AccountModeRuntimeSettingsResolver.Resolve(settings, account.Id));
		return BuildScheduleProfileKey(period, botSettings.EnableConstructedDeckRotation && botSettings.ConstructedDeckRotationInterval > 0 && ScriptRunMode.IsConstructed(period?.RunMode ?? account.RunMode));
	}

	private static string BuildScheduleProfileKey(LoginSchedulePeriod? period, bool automaticDeckRotation = false)
	{
		if (period != null)
		{
			return string.Join("|", period.RunMode, period.StrategyName, automaticDeckRotation ? ("auto-rotation:" + period.StartTime + ":" + period.EndTime) : period.ConstructedFormat, automaticDeckRotation ? "" : period.ConstructedDeckName, automaticDeckRotation ? "" : period.ConstructedDeckIndex.ToString(CultureInfo.InvariantCulture), period.ConstructedStrategyName, period.ArenaStrategyName);
		}
		return "account-default";
	}

	private static bool IsMainlandHearthstoneRegion(string? region)
	{
		if (!string.Equals(region, "CN", StringComparison.OrdinalIgnoreCase))
		{
			return string.Equals(region, "中国", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private static string GetSchedulePeriodModeLabel(LoginSchedulePeriod period)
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

	private async Task StopBotAsync(bool stopWatchdog = true)
	{
		string text = GetSelectedAccount()?.Id;
		if (!string.IsNullOrWhiteSpace(text))
		{
			await StopBotForAccountAsync(text, stopWatchdog);
		}
	}

	private async Task StopBotForAccountAsync(string accountId, bool stopWatchdog = true)
	{
		CancelAccountRecovery(accountId);
		await StopBotForAccountCoreAsync(accountId, stopWatchdog);
	}

	private async Task StopBotForAccountCoreAsync(string accountId, bool stopWatchdog)
	{
		BotAccountSession session;
		lock (_botSessionsLock)
		{
			_botSessions.TryGetValue(accountId, out session);
		}
		if (session == null)
		{
			if (stopWatchdog)
			{
				StopWatchdog(accountId);
			}
			SetRunningUi();
			await TryRestoreManualTrafficCaptureContextAsync(accountId);
			return;
		}
		Task task = session.Task;
		session.Cancellation.Cancel();
		if (task != null)
		{
			try
			{
				await task.WaitAsync(TimeSpan.FromSeconds(5.0));
			}
			catch
			{
			}
		}
		if (stopWatchdog)
		{
			StopWatchdog(accountId);
		}
		CompleteAccountDetailsRuntime(session);
		lock (_botSessionsLock)
		{
			if (_botSessions.TryGetValue(accountId, out BotAccountSession value) && value == session)
			{
				_botSessions.Remove(accountId);
			}
		}
		session.Cancellation.Dispose();
		SetRunningUi();
		RefreshAccountRuntimeDisplay();
		await TryRestoreManualTrafficCaptureContextAsync(accountId, session.SessionId);
	}

	private Task StopClientForAccountAsync(LoginCredential account)
	{
		return StopClientForAccountCoreAsync(account, null);
	}

	private Task StopClientForRecoveryAsync(LoginCredential account, int expectedProcessId)
	{
		return StopClientForAccountCoreAsync(account, expectedProcessId);
	}

	private ManagedClientIdentity? GetCurrentManagedClientIdentity(string accountId)
	{
		int valueOrDefault = _managedProcessIds.GetValueOrDefault(accountId);
		if (TryGetBotSession(accountId, out BotAccountSession session) && (valueOrDefault == 0 || session.Client.ProcessId == valueOrDefault))
		{
			return session.Client;
		}
		if (valueOrDefault <= 0)
		{
			return null;
		}
		return ManagedClientIdentity.Capture(valueOrDefault);
	}

	private async Task StopClientForRecoveryIdentityAsync(LoginCredential account, ManagedClientIdentity identity)
	{
		int valueOrDefault = _managedProcessIds.GetValueOrDefault(account.Id);
		if (valueOrDefault != 0 && valueOrDefault != identity.ProcessId)
		{
			throw new InvalidOperationException("账号已换用其他客户端，禁止旧恢复任务关闭新进程。");
		}
		try
		{
			using Process process = Process.GetProcessById(identity.ProcessId);
			if (!process.HasExited)
			{
				if (identity.Matches(process))
				{
					process.Kill(entireProcessTree: true);
					await process.WaitForExitAsync();
				}
				else
				{
					if (identity.StartedAtUtcTicks == 0L)
					{
						throw new InvalidOperationException("无法确认旧客户端的进程身份，已拒绝关闭无关进程。");
					}
					AppendLog($"[{DateTime.Now:HH:mm:ss}] 旧客户端 PID={identity.ProcessId} 已被复用，保留无关进程并继续恢复原账号。");
				}
			}
		}
		catch (ArgumentException)
		{
		}
		HearthstoneForegroundGuard.CancelUserFocus(identity.ProcessId);
		((ICollection<KeyValuePair<string, int>>)_managedProcessIds).Remove(new KeyValuePair<string, int>(account.Id, identity.ProcessId));
		_connectedClientAccountIds.Remove(account.Id);
	}

	private async Task StopClientForAccountCoreAsync(LoginCredential account, int? expectedProcessId)
	{
		if (expectedProcessId.HasValue && _managedProcessIds.GetValueOrDefault(account.Id) != expectedProcessId.Value)
		{
			throw new InvalidOperationException("账号客户端已变化，已取消旧进程恢复，禁止启动重复客户端。");
		}
		ManagedClientIdentity knownClient = GetCurrentManagedClientIdentity(account.Id);
		if (!expectedProcessId.HasValue && (object)knownClient != null && knownClient.StartedAtUtcTicks > 0)
		{
			await StopClientForRecoveryIdentityAsync(account, knownClient);
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 已关闭 {GetLogAccount(account)} 的客户端 PID={knownClient.ProcessId}，其他账号不受影响。");
			return;
		}
		BridgeInstanceInfo bridgeInstanceInfo = ((!expectedProcessId.HasValue) ? (await TryGetBridgeInfoAsync(account)) : null);
		BridgeInstanceInfo bridgeInstanceInfo2 = bridgeInstanceInfo;
		int? processId = expectedProcessId ?? bridgeInstanceInfo2?.ProcessId;
		if (!processId.HasValue && _managedProcessIds.TryGetValue(account.Id, out var value))
		{
			processId = value;
		}
		if (!processId.HasValue)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 未发现 {GetLogAccount(account)} 对应的客户端。");
			return;
		}
		int value2;
		try
		{
			using Process process = Process.GetProcessById(processId.Value);
			if (expectedProcessId.HasValue && !process.ProcessName.Equals("Hearthstone", StringComparison.OrdinalIgnoreCase))
			{
				throw new InvalidOperationException("旧客户端PID已被其他程序占用，已停止恢复。");
			}
			process.Kill(entireProcessTree: true);
			await process.WaitForExitAsync();
			HearthstoneForegroundGuard.CancelUserFocus(processId.Value);
			_managedProcessIds.TryRemove(account.Id, out value2);
			_connectedClientAccountIds.Remove(account.Id);
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 已关闭 {GetLogAccount(account)} 的客户端 PID={processId.Value}，其他账号不受影响。");
		}
		catch (ArgumentException)
		{
			HearthstoneForegroundGuard.CancelUserFocus(processId.Value);
			_managedProcessIds.TryRemove(account.Id, out value2);
			_connectedClientAccountIds.Remove(account.Id);
		}
		catch (Exception ex2)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 关闭账号客户端失败: {ex2.Message}");
			throw new IOException("旧炉石客户端未确认退出，已停止后续重启，防止同账号重复登录。", ex2);
		}
		SetRunningUi();
		RefreshAccountRuntimeDisplay();
	}

	private async Task<BridgeInstanceInfo?> TryGetBridgeInfoAsync(LoginCredential account)
	{
		try
		{
			string pipeName = GetPipeName(account.Id);
			BridgeResponse bridgeResponse = await new UnityBridgeClient(pipeName).SendAsync("ping", null, 2000);
			if (!bridgeResponse.Ok)
			{
				return null;
			}
			JsonElement data = bridgeResponse.Data;
			string text = (data.TryGetProperty("tokenLoginAccountId", out var value) ? value.GetString() : null);
			int num = (data.TryGetProperty("processId", out var value2) ? value2.GetInt32() : 0);
			string tokenCaptureState = (data.TryGetProperty("tokenCaptureState", out var value3) ? (value3.GetString() ?? "") : "");
			string nativeLoginState = (data.TryGetProperty("nativeLoginState", out var valueNative) ? (valueNative.GetString() ?? "") : "");
			bool tokenLoginPatch = data.TryGetProperty("tokenLoginPatch", out var valuePatch) && valuePatch.ValueKind == JsonValueKind.True;
			string reportedPipeName = (data.TryGetProperty("pipeName", out var valuePipe) ? (valuePipe.GetString() ?? "") : "");
			bool flag = data.TryGetProperty("gameUpdateRequired", out var value4) && value4.ValueKind == JsonValueKind.True;
			int gameAccountRestrictionErrorCode = ReadBridgeInt32(data, "gameAccountRestrictionErrorCode");
			string gameAccountRestrictionErrorName = (data.TryGetProperty("gameAccountRestrictionErrorName", out var value5) ? (value5.GetString() ?? "") : "");
			int gameAccountRestrictionContext = ReadBridgeInt32(data, "gameAccountRestrictionContext");
			bool minimumWindowEnabled = data.TryGetProperty("minimumWindowEnabled", out var value6) && value6.ValueKind == JsonValueKind.True;
			bool minimumWindowPatched = data.TryGetProperty("minimumWindowPatched", out var value7) && value7.ValueKind == JsonValueKind.True;
			string minimumWindowError = (data.TryGetProperty("minimumWindowError", out var value8) ? (value8.GetString() ?? "") : "");
			if (!string.IsNullOrEmpty(reportedPipeName) && !string.Equals(reportedPipeName, pipeName, StringComparison.Ordinal))
			{
				return null;
			}
			if (num <= 0 || (tokenLoginPatch && !string.Equals(text, account.Id, StringComparison.Ordinal)))
			{
				return null;
			}
			if (flag)
			{
				_hearthstoneUpdateDetectedAccountId = account.Id;
			}
			bool flag2 = data.TryGetProperty("duplicateLoginDetected", out var value9) && value9.ValueKind == JsonValueKind.True;
			if (flag2 && TryGetBotSession(account.Id, out BotAccountSession session) && session.Client.ProcessId == num && session.Client.IsRunning())
			{
				session.DuplicateLoginDetected = true;
				AccountSnapshotChanged(account.Id, session.Snapshot, session);
			}
			return new BridgeInstanceInfo(num, text, tokenCaptureState, gameAccountRestrictionErrorCode, gameAccountRestrictionErrorName, gameAccountRestrictionContext, minimumWindowEnabled, minimumWindowPatched, minimumWindowError, flag, ReadBridgeInt32(data, "loginLegalPopupId"), flag2, nativeLoginState);
		}
		catch
		{
			return null;
		}
	}

	private void LoadSettingsIntoUi(BotSettings? settingsOverride = null, bool persistRestoredAutomaticTakeover = true)
	{
		_loadingSettingsIntoUi = true;
		try
		{
			BotSettings botSettings = (_collectionSettings = settingsOverride ?? LoadSettings());
			LoadConcurrencySettings(botSettings);
			IReadOnlyList<LoginCredential> readOnlyList = LoginCredentialStore.LoadAll();
			RefreshRuntimeSettingsAccountOptions(readOnlyList);
			_scheduleArmedAccountIds.Clear();
			foreach (string item in (botSettings.ScheduleArmedAccountIds ?? Array.Empty<string>()).Where((string id) => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal))
			{
				_scheduleArmedAccountIds.Add(item);
			}
			LoginCredential[] array = readOnlyList.Where((LoginCredential item) => item.AutoRunEnabled && !GameAccountRestrictionClassifier.IsRestrictedState(item.GameAccountRestrictionState)).ToArray();
			bool flag = false;
			LoginCredential[] array2 = array;
			foreach (LoginCredential loginCredential in array2)
			{
				flag |= _scheduleArmedAccountIds.Add(loginCredential.Id);
			}
			if (array.Length != 0 && (flag || !botSettings.EnableRunSchedule))
			{
				botSettings = botSettings with
				{
					EnableRunSchedule = true,
					AutoStartWithinSchedule = false
				};
				if (persistRestoredAutomaticTakeover)
				{
					SaveSettings(botSettings);
				}
			}
			_hearthstoneRoot = ResolveHearthstoneRoot(botSettings.HearthstoneRoot);
			_globalHearthstonePath.Text = botSettings.GlobalHearthstonePath;
			_globalHearthstonePathEnabled.Checked = botSettings.UseGlobalHearthstonePath;
			runtimeJourneyCheckBox.Checked = botSettings.AutoContinueJourney;
			runModeComboBox.SelectedItem = (IsConstructedMode(botSettings) ? "传统对战" : "酒馆战棋");
			channelTextBox.Text = botSettings.ChannelPrefix;
			writeActionsCheckBox.Checked = botSettings.WriteActions;
			dryRunCheckBox.Checked = botSettings.DryRun;
			allowBuyCheckBox.Checked = botSettings.AllowBuy;
			allowSellCheckBox.Checked = botSettings.AllowSell;
			allowSpellsCheckBox.Checked = botSettings.AllowSpells;
			allowUpgradeCheckBox.Checked = botSettings.AllowUpgrade;
			prioritizeUpgradeCheckBox.Checked = botSettings.PrioritizeTavernUpgrade;
			allowDiscoverCheckBox.Checked = botSettings.AllowDiscover;
			autoEndTurnCheckBox.Checked = true;
			spendAllGoldCheckBox.Checked = botSettings.SpendAllGold;
			autoNavigateCheckBox.Checked = botSettings.AutoNavigateToBattlegrounds;
			shrinkHearthstoneWindowCheckBox.Checked = botSettings.ShrinkHearthstoneWindowOnLaunch;
			autoRunOnManualScriptStartCheckBox.Checked = botSettings.EnableAutoRunOnManualScriptStart;
			LoadPowerSettings(botSettings);
			LoadLoanerDeckSettings(botSettings);
			LoadStudioSettings(botSettings);
			autoClaimRewardTrackCheckBox.Checked = botSettings.AutoClaimRewardTrack;
			autoManageQuestsCheckBox.Checked = botSettings.AutoManageQuests;
			autoClaimAchievementsCheckBox.Checked = botSettings.AutoClaimAchievements;
			processUserUiExecutionCheckBox.Checked = botSettings.EnableProcessUserUiExecution;
			humanizedVisualsCheckBox.Checked = botSettings.EnableHumanizedVisuals;
			startWithWindowsCheckBox.Checked = botSettings.StartWithWindows;
			multiClientProcessLimitCheckBox.Checked = botSettings.DisableBepInExSharedDiskLogging;
			trafficCaptureCheckBox.Checked = botSettings.CaptureHearthstoneTraffic;
			trafficCaptureDatabasePathTextBox.Text = NormalizeTrafficCapturePathForDisplay(botSettings.HearthstoneTrafficDatabasePath);
			UpdateTrafficCaptureUiState();
			constructedAutoConcedeCheckBox.Checked = botSettings.ConstructedAutoConcede;
			constructedWinThenConcedeCheckBox.Checked = botSettings.ConstructedWinThenConcede;
			constructedWinsBeforeConcedeNumeric.Value = Math.Clamp(botSettings.ConstructedWinsBeforeConcede, (int)constructedWinsBeforeConcedeNumeric.Minimum, (int)constructedWinsBeforeConcedeNumeric.Maximum);
			constructedConcedesAfterWinsNumeric.Value = Math.Clamp(botSettings.ConstructedConcedesAfterWins, (int)constructedConcedesAfterWinsNumeric.Minimum, (int)constructedConcedesAfterWinsNumeric.Maximum);
			constructedWinsBeforeConcedeNumeric.Enabled = constructedWinThenConcedeCheckBox.Checked;
			constructedConcedesAfterWinsNumeric.Enabled = constructedWinThenConcedeCheckBox.Checked;
			enableConstructedRankControlCheckBox.Checked = botSettings.EnableConstructedRankControl;
			constructedRankControlTargetComboBox.SelectedItem = ConstructedRankControlPolicy.GetTarget(botSettings.ConstructedRankControlTarget).DisplayName;
			constructedRankControlTargetComboBox.Enabled = enableConstructedRankControlCheckBox.Checked;
			neteaseBoxLowWinRateAutoConcedeCheckBox.Checked = botSettings.EnableNeteaseBoxLowWinRateAutoConcede;
			neteaseConstructedStallConcedeProtectionCheckBox.Checked = botSettings.EnableNeteaseConstructedStallConcedeProtection;
			neteaseBoxLowWinRateThresholdNumeric.Value = Math.Clamp(botSettings.NeteaseBoxLowWinRateConcedeThresholdPercent, (int)neteaseBoxLowWinRateThresholdNumeric.Minimum, (int)neteaseBoxLowWinRateThresholdNumeric.Maximum);
			neteaseBoxLowWinRateThresholdNumeric.Enabled = neteaseBoxLowWinRateAutoConcedeCheckBox.Checked;
			constructedDeckRotationCheckBox.Checked = botSettings.EnableConstructedDeckRotation;
			constructedDeckRotationNumeric.Value = Math.Clamp(botSettings.ConstructedDeckRotationInterval, (int)constructedDeckRotationNumeric.Minimum, (int)constructedDeckRotationNumeric.Maximum);
			constructedDeckRotationNumeric.Enabled = constructedDeckRotationCheckBox.Checked;
			reconnectDiagnosticsCheckBox.Checked = botSettings.EnableReconnectDiagnostics;
			strongAiDiagnosticsCheckBox.Checked = botSettings.EnableStrongAiDiagnostics;
			neteaseBoxLegendRankPatchCheckBox.Checked = botSettings.EnableNeteaseBoxLegendRankPatch;
			battlegroundsQuickCombatCheckBox.Checked = botSettings.EnableBattlegroundsQuickCombat;
			battlegroundsTimeGearCheckBox.Checked = botSettings.EnableBattlegroundsTimeGear;
			battlegroundsTimeGearNumeric.Value = Math.Clamp(botSettings.BattlegroundsTimeGearMultiplier, battlegroundsTimeGearNumeric.Minimum, battlegroundsTimeGearNumeric.Maximum);
			battlegroundsTimeGearNumeric.Enabled = battlegroundsTimeGearCheckBox.Checked;
			battlegroundsScoreControlCheckBox.Checked = botSettings.EnableBattlegroundsScoreControl;
			battlegroundsTopFourConcedeCheckBox.Checked = botSettings.EnableBattlegroundsTopFourConcede;
			automaticUpdateInstallCheckBox.Checked = botSettings.InstallSoftwareUpdatesAutomatically;
			includeStandardDecksInWildCheckBox.Checked = botSettings.IncludeStandardDecksInWildDropdown;
			battlegroundsScoreTargetNumeric.Value = Math.Clamp(botSettings.BattlegroundsScoreTarget, (int)battlegroundsScoreTargetNumeric.Minimum, (int)battlegroundsScoreTargetNumeric.Maximum);
			battlegroundsScoreTargetNumeric.Enabled = battlegroundsScoreControlCheckBox.Checked;
			executeBridgeCheckBox.Checked = botSettings.ExecuteExternalAutomation || botSettings.UseUnityBridgeState;
			battlegroundsMaxMatchMinutesNumeric.Value = Math.Clamp(botSettings.BattlegroundsMaxMatchMinutes, 1, 240);
			constructedMaxMatchMinutesNumeric.Value = Math.Clamp(botSettings.ConstructedMaxMatchMinutes, 1, 240);
			battlegroundsMatchTimeoutCheckBox.Checked = botSettings.EnableBattlegroundsMatchTimeoutRestart;
			constructedMatchTimeoutCheckBox.Checked = botSettings.EnableConstructedMatchTimeoutRestart;
			battlegroundsMaxMatchMinutesNumeric.Enabled = battlegroundsMatchTimeoutCheckBox.Checked;
			constructedMaxMatchMinutesNumeric.Enabled = constructedMatchTimeoutCheckBox.Checked;
			matchmakingTimeoutMinutesNumeric.Value = Math.Clamp(botSettings.MatchmakingTimeoutMinutes, 1, 60);
			clientDisconnectAutoRecoveryCheckBox.Checked = botSettings.EnableClientDisconnectAutoRecovery;
			clientDisconnectRecoveryDelaySecondsNumeric.Value = Math.Clamp(botSettings.ClientDisconnectRecoveryDelaySeconds, (int)clientDisconnectRecoveryDelaySecondsNumeric.Minimum, (int)clientDisconnectRecoveryDelaySecondsNumeric.Maximum);
			clientDisconnectRecoveryDelaySecondsNumeric.Enabled = clientDisconnectAutoRecoveryCheckBox.Checked;
			stopAtConstructedRankCheckBox.Checked = botSettings.EnableStopAtConstructedRank;
			stopAtConstructedRankComboBox.SelectedItem = AccountRunStopPolicy.GetConstructedRankTarget(botSettings.StopAtConstructedRank).DisplayName;
			stopAtConstructedRankComboBox.Enabled = stopAtConstructedRankCheckBox.Checked;
			stopAtLegendRankCheckBox.Checked = botSettings.EnableStopAtLegendRank;
			stopAtLegendRankNumeric.Value = Math.Clamp(botSettings.StopAtLegendRank, (int)stopAtLegendRankNumeric.Minimum, (int)stopAtLegendRankNumeric.Maximum);
			stopAtLegendRankNumeric.Enabled = stopAtLegendRankCheckBox.Checked;
			stopAtGoldCheckBox.Checked = botSettings.EnableStopAtGold;
			stopAtGoldNumeric.Value = Math.Clamp(botSettings.StopAtGold, (int)stopAtGoldNumeric.Minimum, (int)stopAtGoldNumeric.Maximum);
			stopAtGoldNumeric.Enabled = stopAtGoldCheckBox.Checked;
			stopAfterArenaRoundsCheckBox.Checked = botSettings.EnableStopAfterArenaRounds;
			stopAfterArenaRoundsNumeric.Value = Math.Clamp(botSettings.StopAfterArenaRounds, (int)stopAfterArenaRoundsNumeric.Minimum, (int)stopAfterArenaRoundsNumeric.Maximum);
			stopAfterArenaRoundsNumeric.Enabled = stopAfterArenaRoundsCheckBox.Checked;
			doNotPurchaseArenaTicketsWithGoldCheckBox.Checked = botSettings.DoNotPurchaseArenaTicketsWithGold;
			stopAfterUndergroundArenaUnlockedCheckBox.Checked = botSettings.StopAfterUndergroundArenaUnlocked;
			spendAllGoldOnArenaTicketsCheckBox.Checked = botSettings.SpendAllGoldOnArenaTickets;
			LoadArenaTicketBudgetSettings(botSettings);
			ApplyArenaAi2WinRateSettings(botSettings);
			neteaseBoxBattlegroundsAutoRecoveryCheckBox.Checked = botSettings.EnableNeteaseBoxBattlegroundsAutoRecovery;
			neteaseBoxConstructedAutoRecoveryCheckBox.Checked = botSettings.EnableNeteaseBoxConstructedAutoRecovery;
			strongAiHumanizedPacingCheckBox.Checked = botSettings.HumanizedAutomationEnabled;
			ai3BoxSamplingWaitCheckBox.Checked = botSettings.EnableAi3BoxSamplingWait;
			ai3BoxSamplingWaitSecondsNumeric.Value = (decimal)BotSettingsPolicy.NormalizeAi3BoxSamplingWaitMs(botSettings.Ai3BoxSamplingWaitMs) / 1000m;
			ai3BoxSamplingWaitSecondsNumeric.Enabled = botSettings.EnableAi3BoxSamplingWait;
			neteaseBoxBattlegroundsRecoveryCooldownSecondsNumeric.Value = Math.Clamp(botSettings.NeteaseBoxBattlegroundsRecoveryCooldownSeconds, (int)neteaseBoxBattlegroundsRecoveryCooldownSecondsNumeric.Minimum, (int)neteaseBoxBattlegroundsRecoveryCooldownSecondsNumeric.Maximum);
			neteaseBoxConstructedRecoveryCooldownSecondsNumeric.Value = Math.Clamp(botSettings.NeteaseBoxConstructedRecoveryCooldownSeconds, (int)neteaseBoxConstructedRecoveryCooldownSecondsNumeric.Minimum, (int)neteaseBoxConstructedRecoveryCooldownSecondsNumeric.Maximum);
			neteaseBoxBattlegroundsStallTimeoutSecondsNumeric.Value = Math.Clamp(botSettings.NeteaseBoxBattlegroundsStallTimeoutSeconds, (int)neteaseBoxBattlegroundsStallTimeoutSecondsNumeric.Minimum, (int)neteaseBoxBattlegroundsStallTimeoutSecondsNumeric.Maximum);
			neteaseBoxConstructedStallTimeoutSecondsNumeric.Value = Math.Clamp(botSettings.NeteaseBoxConstructedStallTimeoutSeconds, (int)neteaseBoxConstructedStallTimeoutSecondsNumeric.Minimum, (int)neteaseBoxConstructedStallTimeoutSecondsNumeric.Maximum);
			neteaseBoxConstructedMaxRecoveryAttemptsNumeric.Value = Math.Clamp(botSettings.NeteaseBoxConstructedMaxRecoveryAttempts, (int)neteaseBoxConstructedMaxRecoveryAttemptsNumeric.Minimum, (int)neteaseBoxConstructedMaxRecoveryAttemptsNumeric.Maximum);
			minGoldUpgradeNumeric.Value = Math.Clamp(botSettings.MinimumGoldAfterUpgrade, 0, 10);
			minGoldBuyNumeric.Value = Math.Clamp(botSettings.MinimumGoldAfterBuy, 0, 10);
			strategyComboBox.SelectedItem = FormatBattlegroundsStrategyLabel(botSettings.StrategyName);
			ComboBox comboBox = constructedFormatComboBox;
			string error = (string)(comboBox.SelectedItem = ConstructedSettings.ParseFormat(botSettings.ConstructedFormat) switch
			{
				ConstructedFormat.Wild => (object?)"狂野模式", 
				ConstructedFormat.Casual => "休闲模式", 
				_ => "标准模式", 
			});
			RefreshConstructedStrategyOptions(botSettings.ConstructedStrategyName);
			constructedDryRunCheckBox.Checked = botSettings.ConstructedDryRun;
			constructedAutoQueueCheckBox.Checked = botSettings.ConstructedAutoQueue;
			startTimePicker.Value = DateTime.Today.Add(ParseTime(botSettings.RunStartTime, new TimeSpan(8, 0, 0)));
			endTimePicker.Value = DateTime.Today.Add(ParseTime(botSettings.RunEndTime, new TimeSpan(23, 0, 0)));
			LoadRuntimeModeSettingsIntoUi(AccountModeRuntimeSettingsResolver.Resolve(botSettings, _runtimeSettingsEditingAccountId));
			UpdateRunModeUiState();
			UpdateScheduleLabels(botSettings);
			_accountGridColumnOrder = botSettings.AccountGridColumnOrder ?? Array.Empty<string>();
			ApplyAccountGridColumnOrder(_accountGridColumnOrder);
			TryConfigureTrafficCaptureStore(botSettings, out error);
		}
		finally
		{
			_loadingSettingsIntoUi = false;
		}
	}

	private async void BattlegroundsAccelerationSettingChanged(object? sender, EventArgs e)
	{
		battlegroundsTimeGearNumeric.Enabled = battlegroundsTimeGearCheckBox.Checked;
		if (!_loadingSettingsIntoUi && IsHandleCreated && !IsDisposed)
		{
			int applyVersion = Interlocked.Increment(ref _accelerationSettingsApplyVersion);
			await Task.Delay(120);
			if (applyVersion == Volatile.Read(in _accelerationSettingsApplyVersion) && !IsDisposed)
			{
				BotSettings settings = ReadSettingsFromUi();
				SaveSettings(settings);
				await ApplyBattlegroundsAccelerationToRunningAccountsAsync(settings);
			}
		}
	}

	private async Task ApplyClientBattlegroundsAccelerationAsync(string accountId, BotSettings settings, CancellationToken cancellationToken)
	{
		BotSettings botSettings = AccountModeRuntimeSettingsResolver.Resolve(settings, accountId);
		try
		{
			BridgeResponse bridgeResponse = await new UnityBridgeClient(GetPipeName(accountId)).SendAsync("configureBattlegroundsAcceleration", new
			{
				quickCombatEnabled = botSettings.EnableBattlegroundsQuickCombat,
				timeGearEnabled = botSettings.EnableBattlegroundsTimeGear,
				multiplier = botSettings.BattlegroundsTimeGearMultiplier
			}, 5000, cancellationToken);
			if (!bridgeResponse.Ok)
			{
				AppendLog("战棋加速设置未生效：" + bridgeResponse.Error);
			}
		}
		catch (Exception ex) when (!(ex is OperationCanceledException))
		{
			AppendLog("战棋加速设置应用失败：" + ex.GetType().Name);
		}
	}

	private async Task ApplyBattlegroundsAccelerationToRunningAccountsAsync(BotSettings settings)
	{
		BotAccountSession[] sessions;
		lock (_botSessionsLock)
		{
			sessions = _botSessions.Values.Where((BotAccountSession botAccountSession) =>
			{
				Task task = botAccountSession.Task;
				return task != null && !task.IsCompleted;
			}).ToArray();
		}
		int appliedCount = 0;
		BotAccountSession[] array = sessions;
		foreach (BotAccountSession session in array)
		{
			BotSettings botSettings = AccountModeRuntimeSettingsResolver.Resolve(settings, session.AccountId);
			if (session.Runner is BotRunner botRunner)
			{
				botRunner.QueueBattlegroundsAcceleration(botSettings);
				appliedCount++;
				continue;
			}
			try
			{
				BridgeResponse bridgeResponse = await new UnityBridgeClient(GetPipeName(session.AccountId)).SendAsync("configureBattlegroundsAcceleration", new
				{
					quickCombatEnabled = botSettings.EnableBattlegroundsQuickCombat,
					timeGearEnabled = botSettings.EnableBattlegroundsTimeGear,
					multiplier = botSettings.BattlegroundsTimeGearMultiplier
				}, 5000, CancellationToken.None);
				if (bridgeResponse.Ok)
				{
					appliedCount++;
					continue;
				}
				AppendLog($"[{DateTime.Now:HH:mm:ss}] {EmailLoginInput.GetLogAccountLabel(session.AccountName)} 实时应用战棋加速失败：{bridgeResponse.Error}");
			}
			catch (Exception ex)
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] {EmailLoginInput.GetLogAccountLabel(session.AccountName)} 实时应用战棋加速失败：{ex.Message}");
			}
		}
		KeyValuePair<string, int>[] idleClients = (from pair in _managedProcessIds.ToArray()
			where sessions.All((BotAccountSession botAccountSession) => botAccountSession.AccountId != pair.Key)
			select pair).ToArray();
		KeyValuePair<string, int>[] array2 = idleClients;
		for (int num = 0; num < array2.Length; num++)
		{
			KeyValuePair<string, int> keyValuePair = array2[num];
			BotSettings botSettings2 = AccountModeRuntimeSettingsResolver.Resolve(settings, keyValuePair.Key);
			try
			{
				BridgeResponse bridgeResponse2 = await new UnityBridgeClient(GetPipeName(keyValuePair.Key)).SendAsync("configureBattlegroundsAcceleration", new
				{
					quickCombatEnabled = botSettings2.EnableBattlegroundsQuickCombat,
					timeGearEnabled = botSettings2.EnableBattlegroundsTimeGear,
					multiplier = botSettings2.BattlegroundsTimeGearMultiplier
				}, 5000, CancellationToken.None);
				if (bridgeResponse2.Ok)
				{
					appliedCount++;
				}
				else
				{
					AppendLog("战棋加速应用失败：" + bridgeResponse2.Error);
				}
			}
			catch (Exception ex2)
			{
				AppendLog("战棋加速应用失败：" + ex2.Message);
			}
		}
		BotSettings botSettings3 = AccountModeRuntimeSettingsResolver.Resolve(settings, _runtimeSettingsEditingAccountId);
		AppendLog($"[{DateTime.Now:HH:mm:ss}] 战棋加速设置已保存：快速战斗={(botSettings3.EnableBattlegroundsQuickCombat ? "开" : "关")}，齿轮={(botSettings3.EnableBattlegroundsTimeGear ? $"{botSettings3.BattlegroundsTimeGearMultiplier:0.0}x" : "关")}" + ((sessions.Length + idleClients.Length > 0) ? $"；已实时应用 {appliedCount}/{sessions.Length + idleClients.Length} 个已打开的账号。" : "；打开炉石后自动生效。"));
	}

	private async void BattlegroundsScoreControlSettingChanged(object? sender, EventArgs e)
	{
		battlegroundsScoreTargetNumeric.Enabled = battlegroundsScoreControlCheckBox.Checked;
		if (!_loadingSettingsIntoUi && IsHandleCreated && !IsDisposed)
		{
			int applyVersion = Interlocked.Increment(ref _scoreControlSettingsApplyVersion);
			await Task.Delay(120);
			if (applyVersion == Volatile.Read(in _scoreControlSettingsApplyVersion) && !IsDisposed)
			{
				BotSettings settings = ReadSettingsFromUi();
				SaveSettings(settings);
				ApplyBattlegroundsScoreControlToRunningAccounts(settings);
				BotSettings botSettings = AccountModeRuntimeSettingsResolver.Resolve(settings, _runtimeSettingsEditingAccountId);
				AppendLog($"[{DateTime.Now:HH:mm:ss}] 战棋控分已{(botSettings.EnableBattlegroundsScoreControl ? $"启用，目标 {botSettings.BattlegroundsScoreTarget} 分" : "关闭")}；设置已实时生效。");
			}
		}
	}

	private void ApplyBattlegroundsScoreControlToRunningAccounts(BotSettings settings)
	{
		BotAccountSession[] array;
		lock (_botSessionsLock)
		{
			array = (from session in _botSessions.Values.Where((BotAccountSession session) =>
				{
					Task task = session.Task;
					return task != null && !task.IsCompleted;
				})
				where session.Runner is BotRunner
				select session).ToArray();
		}
		BotAccountSession[] array2 = array;
		foreach (BotAccountSession botAccountSession in array2)
		{
			((BotRunner)botAccountSession.Runner).QueueBattlegroundsScoreControl(AccountModeRuntimeSettingsResolver.Resolve(settings, botAccountSession.AccountId));
		}
	}

	private static bool TryGetWindowSizes(nint handle, out int clientWidth, out int clientHeight, out int outerWidth, out int outerHeight)
	{
		clientWidth = 0;
		clientHeight = 0;
		outerWidth = 0;
		outerHeight = 0;
		if (!GetClientRect(handle, out var rect) || !GetWindowRect(handle, out var rect2))
		{
			return false;
		}
		clientWidth = Math.Max(0, rect.Right - rect.Left);
		clientHeight = Math.Max(0, rect.Bottom - rect.Top);
		outerWidth = Math.Max(0, rect2.Right - rect2.Left);
		outerHeight = Math.Max(0, rect2.Bottom - rect2.Top);
		if (clientWidth > 0 && clientHeight > 0 && outerWidth > 0)
		{
			return outerHeight > 0;
		}
		return false;
	}

	private static string DescribeWindowSize(nint handle)
	{
		if (!TryGetWindowSizes(handle, out var clientWidth, out var clientHeight, out var outerWidth, out var outerHeight))
		{
			return "未能读取最终窗口尺寸";
		}
		return $"客户区 {clientWidth}x{clientHeight}，窗口外框 {outerWidth}x{outerHeight}";
	}

	private void ApplyHumanizedAutomationToRunningAccounts(BotSettings settings)
	{
		BotSettings botSettings = AccountModeRuntimeSettingsResolver.Resolve(settings, _runtimeSettingsEditingAccountId);
		AppendLog($"[{DateTime.Now:HH:mm:ss}] 最强AI拟人已{(botSettings.HumanizedAutomationEnabled ? "开启" : "关闭")}；" + "设置已保存，适用于传统最强AI、最强AI2.0、最强AI3.0及竞技场更强AI、更强AI2.0、更强AI3.0，运行账号会在下一次局面轮询时读取。");
	}

	private void ApplyNeteaseBoxRecoverySettingsToRunningAccounts(BotSettings settings)
	{
		BotAccountSession[] array;
		lock (_botSessionsLock)
		{
			array = (from session in _botSessions.Values.Where((BotAccountSession session) =>
				{
					Task task = session.Task;
					return task != null && !task.IsCompleted;
				})
				where session.Runner is BotRunner
				select session).ToArray();
		}
		BotAccountSession[] array2 = array;
		foreach (BotAccountSession botAccountSession in array2)
		{
			((BotRunner)botAccountSession.Runner).QueueNeteaseBoxRecoverySettings(AccountModeRuntimeSettingsResolver.Resolve(settings, botAccountSession.AccountId));
		}
	}

	private async Task<bool> TryIsConstructedLobbyVisibleAsync(LoginCredential account)
	{
		try
		{
			BridgeResponse bridgeResponse = await new UnityBridgeClient(GetPipeName(account.Id)).SendAsync("constructedLobbyState", new { }, 2000);
			JsonElement value;
			return bridgeResponse.Ok && bridgeResponse.Data.TryGetProperty("visible", out value) && value.ValueKind == JsonValueKind.True;
		}
		catch
		{
			return false;
		}
	}

	private void ApplyAdjustedBattlegroundsScoreTarget(string accountId, int currentRating, int adjustedTarget)
	{
		adjustedTarget = Math.Clamp(adjustedTarget, (int)battlegroundsScoreTargetNumeric.Minimum, (int)battlegroundsScoreTargetNumeric.Maximum);
		BotSettings botSettings = LoadSettings();
		BotSettings botSettings2 = AccountModeRuntimeSettingsResolver.Resolve(botSettings, accountId);
		if (botSettings2.BattlegroundsScoreTarget != adjustedTarget)
		{
			AccountModeRuntimeSettings accountSettings = AccountModeRuntimeSettings.FromBotSettings(botSettings2 with
			{
				BattlegroundsScoreTarget = adjustedTarget
			}, botSettings.AccountModeSettings.GetValueOrDefault(accountId));
			botSettings = botSettings with
			{
				AccountModeSettings = AccountModeRuntimeSettingsResolver.SetAccount(botSettings.AccountModeSettings, accountId, accountSettings)
			};
			SaveSettings(botSettings);
			if (string.Equals(_runtimeSettingsEditingAccountId, accountId, StringComparison.Ordinal))
			{
				LoadRuntimeModeSettingsIntoUi(AccountModeRuntimeSettingsResolver.Resolve(botSettings, accountId));
			}
			ApplyBattlegroundsScoreControlToRunningAccounts(botSettings);
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 当前战棋分数 {currentRating} 受 500 分保护，控分目标已自动调整并保存为 {adjustedTarget} 分。");
		}
	}

	private void ApplyAdjustedConstructedRankControlTarget(string accountId, HearthstoneConstructedRankSnapshot currentRank, ConstructedRankControlTarget adjustedTarget)
	{
		BotSettings botSettings = LoadSettings();
		BotSettings botSettings2 = AccountModeRuntimeSettingsResolver.Resolve(botSettings, accountId);
		if (!string.Equals(ConstructedRankControlPolicy.NormalizeTarget(botSettings2.ConstructedRankControlTarget), adjustedTarget.Key, StringComparison.Ordinal))
		{
			AccountModeRuntimeSettings accountSettings = AccountModeRuntimeSettings.FromBotSettings(botSettings2 with
			{
				ConstructedRankControlTarget = adjustedTarget.Key
			}, botSettings.AccountModeSettings.GetValueOrDefault(accountId));
			botSettings = botSettings with
			{
				AccountModeSettings = AccountModeRuntimeSettingsResolver.SetAccount(botSettings.AccountModeSettings, accountId, accountSettings)
			};
			SaveSettings(botSettings);
			if (string.Equals(_runtimeSettingsEditingAccountId, accountId, StringComparison.Ordinal))
			{
				LoadRuntimeModeSettingsIntoUi(AccountModeRuntimeSettingsResolver.Resolve(botSettings, accountId));
			}
			string value;
			if (currentRank.IsLegend)
			{
				value = "传说";
			}
			else
			{
				value = (string.IsNullOrWhiteSpace(currentRank.DisplayName) ? currentRank.RankName : currentRank.DisplayName);
			}
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 当前传统段位 {value} 已受保护，该账号控分目标已自动上调并保存为 {adjustedTarget.DisplayName}。");
		}
	}

	private void ShowStrategyFailureOnce(string message, string title)
	{
		if (Interlocked.CompareExchange(ref _strategyFailureDialogVisible, 1, 0) != 0)
		{
			AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] 已有策略错误提示正在显示，本次重复弹框已合并：{message}");
			return;
		}
		RunOnUi(() =>
		{
			try
			{
				RefreshAccountRuntimeDisplay();
				MessageBox.Show(this, message, title, MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
			}
			finally
			{
				Interlocked.Exchange(ref _strategyFailureDialogVisible, 0);
			}
		});
	}

	private bool TryRecoverMemoryFailure(LoginCredential account, BotAccountSession session, string message)
	{
		if (!MemoryFailure.Is(message))
		{
			return false;
		}
		if (!session.Cancellation.IsCancellationRequested && !_shutdownCloseInProgress && !IsDisposed && !Disposing)
		{
			AppendLogThreadSafe("[" + GetLogAccount(account) + "] 检测到内存不足，正在重启本账号客户端并恢复脚本。");
			_ = CompleteImmediateClientRecoveryAsync(account.Id, session, "System.OutOfMemoryException：内存不足");
		}
		return true;
	}

	private bool TryRecoverNeteaseBoxBindingFailure(LoginCredential account, BotAccountSession session, string message, string failureTitle)
	{
		if (!message.Contains("未绑定当前账号炉石", StringComparison.Ordinal) && !message.Contains("不是最近启动的炉石", StringComparison.Ordinal))
		{
			return false;
		}
		if (!_boxBindingRecoveriesInFlight.TryAdd(account.Id, 0))
		{
			AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 的盒子完整重绑已经在执行，" + "本次重复错误已合并，不弹窗也不重复重启。");
			return true;
		}
		DateTimeOffset utcNow = DateTimeOffset.UtcNow;
		if (_boxBindingRecoveryAttempts.TryGetValue(account.Id, out var value) && utcNow - value < TimeSpan.FromMinutes(5.0))
		{
			_boxBindingRecoveriesInFlight.TryRemove(account.Id, out var _);
			ShowStrategyFailureOnce(message + "\n\n自动完整重绑已尝试过一次，本次不再循环重启。", failureTitle);
			return true;
		}
		_boxBindingRecoveryAttempts[account.Id] = utcNow;
		AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 的盒子绑定验收失败；" + "正在完全关闭盒子，只重启本账号炉石，再自动重启本账号脚本。控制器保持运行。");
		CompleteNeteaseBoxBindingRecoveryAsync(account.Id, session, message, failureTitle);
		return true;
	}

	private async Task CompleteNeteaseBoxBindingRecoveryAsync(string accountId, BotAccountSession requestingSession, string message, string failureTitle)
	{
		try
		{
			if (await RequestRecoveryOnUiAsync(CreateAccountRecoveryRequest(requestingSession, "盒子未绑定当前账号，执行完整重绑: " + message)))
			{
				return;
			}
			if (TryGetBotSession(accountId, out BotAccountSession session) && session != requestingSession)
			{
				Task task = session.Task;
				if (task != null && !task.IsCompleted)
				{
					return;
				}
			}
			ShowStrategyFailureOnce(message + "\n\n自动完整重绑未成功，请查看运行日志。", failureTitle);
		}
		finally
		{
			_boxBindingRecoveriesInFlight.TryRemove(accountId, out var _);
		}
	}

	private BotSettings LoadSettings()
	{
		string text = Volatile.Read(in _pendingSettingsJson);
		if (text != null)
		{
			return BotSettingsPolicy.ApplyRequiredDefaults(JsonSerializer.Deserialize<BotSettings>(text, SettingsJsonOptions));
		}
		string text2 = Path.Combine(AppContext.BaseDirectory, "botsettings.json");
		if (!File.Exists(_settingsPath) && File.Exists(text2))
		{
			try
			{
				Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath));
				File.Copy(text2, _settingsPath);
			}
			catch
			{
			}
		}
		string path = (File.Exists(_settingsPath) ? _settingsPath : text2);
		if (!File.Exists(path))
		{
			return BotSettingsPolicy.ApplyRequiredDefaults(new BotSettings
			{
				StartWithWindows = WindowsStartupRegistration.DefaultEnabled
			});
		}
		try
		{
			string text3 = AtomicSettingsFile.Read(path);
			BotSettings? settings = JsonSerializer.Deserialize<BotSettings>(text3, SettingsJsonOptions) ?? new BotSettings();
			Volatile.Write(ref _lastSettingsJson, text3);
			return BotSettingsPolicy.ApplyRequiredDefaults(settings);
		}
		catch (Exception ex)
		{
			string text4 = Volatile.Read(in _lastSettingsJson);
			if (text4 != null)
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] 设置读取暂时失败，沿用上次设置: {ex.Message}");
				return BotSettingsPolicy.ApplyRequiredDefaults(JsonSerializer.Deserialize<BotSettings>(text4, SettingsJsonOptions));
			}
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 设置读取失败，使用默认值: {ex.Message}");
			return BotSettingsPolicy.ApplyRequiredDefaults(new BotSettings
			{
				StartWithWindows = WindowsStartupRegistration.DefaultEnabled
			});
		}
	}

	private void SaveSettings(BotSettings settings)
	{
		BotSettings settings2 = BotSettingsPolicy.ApplyRequiredDefaults(WithScheduleArmedAccountIds(settings));
		settings2 = PreserveSavedPowerSettingsIfIncomplete(settings2);
		settings2 = (_collectionSettings = PreserveSavedLaunchPathIfIncomplete(settings2));
		ConfigurePowerSettings(settings2);
		string text = JsonSerializer.Serialize(settings2, SettingsJsonOptions);
		long version;
		lock (_settingsWriteGate)
		{
			version = ++_settingsWriteVersion;
			Volatile.Write(ref _pendingSettingsJson, text);
			Volatile.Write(ref _lastSettingsJson, text);
			try
			{
				AtomicSettingsFile.Write(_settingsPath, text);
				Volatile.Write(ref _pendingSettingsJson, null);
				return;
			}
			catch (IOException)
			{
			}
			catch (UnauthorizedAccessException)
			{
			}
		}
		RetrySettingsSaveAsync(version, text);
	}

	private async Task RetrySettingsSaveAsync(long version, string json)
	{
		for (int attempt = 0; attempt < 12; attempt++)
		{
			await Task.Delay(250).ConfigureAwait(continueOnCapturedContext: false);
			lock (_settingsWriteGate)
			{
				if (version != _settingsWriteVersion)
				{
					return;
				}
				try
				{
					AtomicSettingsFile.Write(_settingsPath, json);
					Volatile.Write(ref _pendingSettingsJson, null);
					return;
				}
				catch (IOException)
				{
				}
				catch (UnauthorizedAccessException)
				{
				}
			}
		}
		AppendLogThreadSafe("运行设置文件持续被占用，最新设置暂保留在内存；请关闭其他脚本实例后重新保存。");
	}

	private void RepairScriptButton_Click(object? sender, EventArgs e)
	{
		if (MessageBox.Show(this, "修复将退出脚本客户端并关闭全部炉石，清理插件、并发记录和本地缓存，再重新启动。\n\n账号、登录凭据及远程绑定会保留。确定继续修复吗？", "确认一键修复", MessageBoxButtons.YesNo, MessageBoxIcon.Exclamation, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
		{
			return;
		}
		repairScriptButton.Enabled = false;
		string text = repairScriptButton.Text;
		repairScriptButton.Text = "正在修复...";
		try
		{
			CommitAccountGridEdits();
			ScriptRepairCommand.Start((from path in (from path in (from account in LoginCredentialStore.LoadAll()
						select account.HearthstonePath).Append(_hearthstoneRoot)
					where !string.IsNullOrWhiteSpace(path)
					select path).Select(NormalizeHearthstoneRoot)
				where File.Exists(Path.Combine(path, "Hearthstone.exe"))
				select path).ToArray());
			_hearthstoneUpdatePaused = true;
			_schedulerTimer.Stop();
			StopAllWatchdogs();
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 正在退出客户端；随后关闭全部炉石、清理并发记录、插件与本地缓存并重新启动。");
			ExitController();
		}
		catch (Exception ex)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 一键修复脚本失败：{ex.Message}");
			MessageBox.Show(this, "一键修复脚本失败：\n\n" + ex.Message, "修复失败", MessageBoxButtons.OK, MessageBoxIcon.Hand);
		}
		finally
		{
			repairScriptButton.Text = text;
			repairScriptButton.Enabled = true;
		}
	}

	private BotSettings WithScheduleArmedAccountIds(BotSettings settings)
	{
		return settings with
		{
			ScheduleArmedAccountIds = GetScheduleArmedAccountIdsSnapshot()
		};
	}

	private string[] GetScheduleArmedAccountIdsSnapshot()
	{
		return _scheduleArmedAccountIds.Where((string id) => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).OrderBy((string id) => id, StringComparer.Ordinal)
			.ToArray();
	}

	private bool ArmScheduleForAccount(LoginCredential account)
	{
		if (GameAccountRestrictionClassifier.IsRestrictedState(account.GameAccountRestrictionState))
		{
			return false;
		}
		bool flag = _scheduleArmedAccountIds.Add(account.Id);
		if (flag)
		{
			_lastAutoStartAttempts.Remove(account.Id);
			AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 已接管定时；运行时段：{FormatAccountSchedule(account)}。");
		}
		return flag;
	}

	private bool DisarmScheduleForAccount(string accountId)
	{
		CancelConcurrencyStart(accountId);
		_lastAutoStartAttempts.Remove(accountId);
		_manualScheduleResumeNotBeforeUtc.Remove(accountId);
		return _scheduleArmedAccountIds.Remove(accountId);
	}

	private void PersistScheduleArmedAccountIds()
	{
		BotSettings settings = LoadSettings();
		SaveSettings(settings);
		UpdateScheduleLabels(WithScheduleArmedAccountIds(settings));
	}

	private BotSettings ReadSettingsFromUi(bool overwriteAllAccountSettings = false)
	{
		BotSettings botSettings = LoadSettings() with
		{
			HearthstoneRoot = _hearthstoneRoot,
			UseGlobalHearthstonePath = _globalHearthstonePathEnabled.Checked,
			GlobalHearthstonePath = _globalHearthstonePath.Text.Trim(),
			ArrangeConcurrentHearthstoneWindows = studioWindowLayoutCheckBox.Checked,
			EnableAutoRunOnManualScriptStart = autoRunOnManualScriptStartCheckBox.Checked,
			CloseToTray = _closeToTrayCheckBox.Checked,
			EnableDailyRestart = _dailyRestartCheckBox.Checked,
			DailyRestartTime = _dailyRestartTime.Text.Trim(),
			EnableWeeklyRestart = _weeklyRestartCheckBox.Checked,
			WeeklyRestartDay = (DayOfWeek)((_weeklyRestartDay.SelectedIndex + 1) % 7),
			EnableDailyShutdown = _dailyShutdownCheckBox.Checked,
			DailyShutdownTime = _dailyShutdownTime.Text.Trim(),
			UsePreferredLoanerDeck = preferredLoanerDeckCheckBox.Checked,
			PreferredLoanerDeckName = (preferredLoanerDeckComboBox.SelectedItem?.ToString() ?? "备阵萨满祭司"),
			EnableMaxConcurrentClients = maxConcurrentClientsCheckBox.Checked,
			MaxConcurrentClients = (int)maxConcurrentClientsNumeric.Value,
			ChannelPrefix = (string.IsNullOrWhiteSpace(channelTextBox.Text) ? "HsAutoBattlegrounds" : channelTextBox.Text.Trim()),
			WriteActions = writeActionsCheckBox.Checked,
			DryRun = dryRunCheckBox.Checked,
			AllowBuy = allowBuyCheckBox.Checked,
			AllowSell = allowSellCheckBox.Checked,
			AllowSpells = allowSpellsCheckBox.Checked,
			AllowUpgrade = allowUpgradeCheckBox.Checked,
			PrioritizeTavernUpgrade = prioritizeUpgradeCheckBox.Checked,
			AllowDiscover = allowDiscoverCheckBox.Checked,
			AutoEndTurn = false,
			SpendAllGold = spendAllGoldCheckBox.Checked,
			AutoNavigateToBattlegrounds = autoNavigateCheckBox.Checked,
			ShrinkHearthstoneWindowOnLaunch = shrinkHearthstoneWindowCheckBox.Checked,
			EnableSoftwareAutoUpdate = false,
			InstallSoftwareUpdatesAutomatically = automaticUpdateInstallCheckBox.Checked,
			IncludeStandardDecksInWildDropdown = includeStandardDecksInWildCheckBox.Checked,
			EnableBattleNetMaintenance = true,
			AutoClaimRewardTrack = autoClaimRewardTrackCheckBox.Checked,
			NewcomerTutorialEnabled = newcomerTutorialCheckBox.Checked,
			AutoManageQuests = autoManageQuestsCheckBox.Checked,
			AutoClaimAchievements = autoClaimAchievementsCheckBox.Checked,
			AutoContinueJourney = runtimeJourneyCheckBox.Checked,
			EnableProcessUserUiExecution = processUserUiExecutionCheckBox.Checked,
			EnableHumanizedVisuals = humanizedVisualsCheckBox.Checked,
			StartWithWindows = startWithWindowsCheckBox.Checked,
			DisableBepInExSharedDiskLogging = multiClientProcessLimitCheckBox.Checked,
			CaptureHearthstoneTraffic = false,
			HearthstoneTrafficDatabasePath = (string.IsNullOrWhiteSpace(trafficCaptureDatabasePathTextBox.Text) ? HearthstoneTrafficCaptureStore.DefaultDatabasePath : trafficCaptureDatabasePathTextBox.Text.Trim()),
			EnableReconnectDiagnostics = false,
			EnableStrongAiDiagnostics = false,
			EnableNeteaseBoxLegendRankPatch = neteaseBoxLegendRankPatchCheckBox.Checked,
			ExecuteExternalAutomation = executeBridgeCheckBox.Checked,
			UseUnityBridgeState = executeBridgeCheckBox.Checked,
			TargetTavernTier = new BotSettings().TargetTavernTier,
			PollIntervalMs = new BotSettings().PollIntervalMs,
			BattlegroundsMaxMatchMinutes = (int)battlegroundsMaxMatchMinutesNumeric.Value,
			ConstructedMaxMatchMinutes = (int)constructedMaxMatchMinutesNumeric.Value,
			EnableBattlegroundsMatchTimeoutRestart = battlegroundsMatchTimeoutCheckBox.Checked,
			EnableConstructedMatchTimeoutRestart = constructedMatchTimeoutCheckBox.Checked,
			MatchmakingTimeoutMinutes = (int)matchmakingTimeoutMinutesNumeric.Value,
			EnableClientDisconnectAutoRecovery = clientDisconnectAutoRecoveryCheckBox.Checked,
			ClientDisconnectRecoveryDelaySeconds = (int)clientDisconnectRecoveryDelaySecondsNumeric.Value,
			EnableStopAtGold = stopAtGoldCheckBox.Checked,
			StopAtGold = (int)stopAtGoldNumeric.Value,
			NeteaseBoxConstructedMaxRecoveryAttempts = (int)neteaseBoxConstructedMaxRecoveryAttemptsNumeric.Value,
			MinimumGoldAfterUpgrade = (int)minGoldUpgradeNumeric.Value,
			MinimumGoldAfterBuy = (int)minGoldBuyNumeric.Value,
			StrategyName = ParseBattlegroundsStrategyName(strategyComboBox.Text),
			HttpStrategyEndpoint = null,
			ConstructedEnabled = IsConstructedModeSelected(),
			ConstructedFormat = ConstructedSettings.FormatToSettingValue(GetSelectedConstructedFormat()),
			ConstructedDeckName = "",
			ConstructedDeckIndex = null,
			ConstructedStrategyName = ParseConstructedStrategyName(constructedStrategyComboBox.Text),
			ConstructedDryRun = constructedDryRunCheckBox.Checked,
			ConstructedAutoQueue = constructedAutoQueueCheckBox.Checked,
			AutoNavigateToConstructed = true,
			EnableRunSchedule = true,
			AutoStartWithinSchedule = false,
			ScheduleArmedAccountIds = GetScheduleArmedAccountIdsSnapshot(),
			AccountGridColumnOrder = _accountGridColumnOrder,
			RunStartTime = startTimePicker.Value.ToString("HH:mm:ss"),
			RunEndTime = endTimePicker.Value.ToString("HH:mm:ss"),
			EnableWatchdog = true,
			WatchdogHeartbeatTimeoutSeconds = new BotSettings().WatchdogHeartbeatTimeoutSeconds,
			WatchdogRepeatedLoopLimit = new BotSettings().WatchdogRepeatedLoopLimit
		};
		BotSettings visibleModeSettings = botSettings with
		{
			EnableOpponentEmoteReply = _opponentEmoteReplyCheckBox.Checked,
			OpponentEmoteReplyType = ReplyEmotes[Math.Max(0, _opponentEmoteReplyComboBox.SelectedIndex)].Id,
			OpponentEmoteReplyMinSeconds = (double)_opponentEmoteMinimum.Value,
			OpponentEmoteReplyMaxSeconds = (double)_opponentEmoteMaximum.Value,
			ConstructedAutoConcede = constructedAutoConcedeCheckBox.Checked,
			ConstructedWinThenConcede = constructedWinThenConcedeCheckBox.Checked,
			ConstructedWinsBeforeConcede = (int)constructedWinsBeforeConcedeNumeric.Value,
			ConstructedConcedesAfterWins = (int)constructedConcedesAfterWinsNumeric.Value,
			EnableConstructedRankControl = enableConstructedRankControlCheckBox.Checked,
			ConstructedRankControlTarget = ConstructedRankControlPolicy.NormalizeTarget(constructedRankControlTargetComboBox.Text),
			EnableNeteaseBoxLowWinRateAutoConcede = neteaseBoxLowWinRateAutoConcedeCheckBox.Checked,
			EnableNeteaseConstructedStallConcedeProtection = neteaseConstructedStallConcedeProtectionCheckBox.Checked,
			NeteaseBoxLowWinRateConcedeThresholdPercent = (int)neteaseBoxLowWinRateThresholdNumeric.Value,
			EnableConstructedDeckRotation = constructedDeckRotationCheckBox.Checked,
			ConstructedDeckRotationInterval = (int)constructedDeckRotationNumeric.Value,
			ConstructedDeckRotationDeckNames = (string.IsNullOrWhiteSpace(_runtimeSettingsEditingAccountId) ? "" : constructedDeckRotationNamesTextBox.Text),
			EnableStopAtConstructedRank = stopAtConstructedRankCheckBox.Checked,
			StopAtConstructedRank = AccountRunStopPolicy.NormalizeConstructedRankTarget(stopAtConstructedRankComboBox.Text),
			EnableStopAtLegendRank = stopAtLegendRankCheckBox.Checked,
			StopAtLegendRank = (int)stopAtLegendRankNumeric.Value,
			EnableNeteaseBoxConstructedAutoRecovery = neteaseBoxConstructedAutoRecoveryCheckBox.Checked,
			EnableHumanizedAutomation = strongAiHumanizedPacingCheckBox.Checked,
			EnableStrongAiHumanizedPacing = strongAiHumanizedPacingCheckBox.Checked,
			EnableAi3BoxSamplingWait = ai3BoxSamplingWaitCheckBox.Checked,
			Ai3BoxSamplingWaitMs = (int)(ai3BoxSamplingWaitSecondsNumeric.Value * 1000m),
			NeteaseBoxConstructedRecoveryCooldownSeconds = (int)neteaseBoxConstructedRecoveryCooldownSecondsNumeric.Value,
			NeteaseBoxConstructedStallTimeoutSeconds = (int)neteaseBoxConstructedStallTimeoutSecondsNumeric.Value,
			EnableBattlegroundsQuickCombat = battlegroundsQuickCombatCheckBox.Checked,
			EnableBattlegroundsTimeGear = battlegroundsTimeGearCheckBox.Checked,
			BattlegroundsTimeGearMultiplier = battlegroundsTimeGearNumeric.Value,
			EnableBattlegroundsScoreControl = battlegroundsScoreControlCheckBox.Checked,
			EnableBattlegroundsTopFourConcede = battlegroundsTopFourConcedeCheckBox.Checked,
			BattlegroundsScoreTarget = (int)battlegroundsScoreTargetNumeric.Value,
			EnableNeteaseBoxBattlegroundsAutoRecovery = neteaseBoxBattlegroundsAutoRecoveryCheckBox.Checked,
			NeteaseBoxBattlegroundsRecoveryCooldownSeconds = (int)neteaseBoxBattlegroundsRecoveryCooldownSecondsNumeric.Value,
			NeteaseBoxBattlegroundsStallTimeoutSeconds = (int)neteaseBoxBattlegroundsStallTimeoutSecondsNumeric.Value,
			EnableStopAfterArenaRounds = stopAfterArenaRoundsCheckBox.Checked,
			StopAfterArenaRounds = (int)stopAfterArenaRoundsNumeric.Value,
			DoNotPurchaseArenaTicketsWithGold = doNotPurchaseArenaTicketsWithGoldCheckBox.Checked,
			StopAfterUndergroundArenaUnlocked = stopAfterUndergroundArenaUnlockedCheckBox.Checked,
			SpendAllGoldOnArenaTickets = spendAllGoldOnArenaTicketsCheckBox.Checked,
			ArenaTicketGoldBudget = (TryReadArenaTicketGoldBudget(out var arenaTicketGoldBudget) ? arenaTicketGoldBudget : AccountModeRuntimeSettingsResolver.Resolve(botSettings, _runtimeSettingsEditingAccountId).ArenaTicketGoldBudget),
			EnableArenaAi2LowWinRateAutoConcede = arenaAi2LowWinRateCheckBox.Checked,
			ArenaAi2LowWinRateConcedeThresholdPercent = (int)arenaAi2LowWinRateThresholdNumeric.Value
		};
		botSettings = ((!string.IsNullOrWhiteSpace(_runtimeSettingsEditingAccountId)) ? botSettings with
		{
			AccountModeSettings = AccountModeRuntimeSettingsResolver.SetAccount(botSettings.AccountModeSettings, _runtimeSettingsEditingAccountId, AccountModeRuntimeSettings.FromBotSettings(visibleModeSettings, botSettings.AccountModeSettings.GetValueOrDefault(_runtimeSettingsEditingAccountId)))
		} : visibleModeSettings with
		{
			AccountModeSettings = (overwriteAllAccountSettings ? botSettings.AccountModeSettings.Where((KeyValuePair<string, AccountModeRuntimeSettings> pair) => pair.Value.AutoClaimRewardTrack.HasValue || pair.Value.AutoClaimAchievements.HasValue || pair.Value.KeepFriendlyChallengeQuest.HasValue || pair.Value.TrackExpansionCollection.HasValue).ToDictionary((KeyValuePair<string, AccountModeRuntimeSettings> pair) => pair.Key, (KeyValuePair<string, AccountModeRuntimeSettings> pair) => AccountModeRuntimeSettings.FromBotSettings(visibleModeSettings, pair.Value), StringComparer.Ordinal) : AccountModeRuntimeSettingsResolver.Normalize(botSettings.AccountModeSettings))
		});
		return BotSettingsPolicy.ApplyRequiredDefaults(botSettings);
	}

	private IBattlegroundsStrategy CreateStrategy(BotSettings settings)
	{
		if (ScriptRunMode.IsBattlegroundsDuos(settings.RunMode))
		{
			if (BattlegroundsDuosStrategyCatalog.Normalize(settings.StrategyName) == BattlegroundsDuosStrategyCatalog.Native)
			{
				return new NeteaseNativeBattlegroundsDuosStrategy();
			}
			return new HeuristicBattlegroundsDuosStrategy();
		}
		string strategyName = settings.StrategyName;
		return strategyName switch
		{
			"NeteaseBoxBattlegroundsMax10" => new NeteaseBoxBattlegroundsStrategy(settings.EnableStrongAiDiagnostics),
			"NeteaseDirectBattlegrounds" => new NeteaseDirectBattlegroundsStrategy(),
			"NeteaseNativeBattlegrounds" => new NeteaseNativeBattlegroundsStrategy(),
			_ => new HeuristicBattlegroundsStrategy(),
		};
	}

	private IConstructedStrategy CreateConstructedStrategy(BotSettings settings, NeteaseBoxConstructedRecoveryState? recoveryState = null)
	{
		string a = settings.ConstructedStrategyName?.Trim();
		if (string.Equals(a, "NeteaseDirectConstructed", StringComparison.OrdinalIgnoreCase))
		{
			return new NeteaseDirectConstructedStrategy();
		}
		if (string.Equals(a, "NeteaseFileConstructed", StringComparison.OrdinalIgnoreCase))
		{
			return NeteaseDirectConstructedStrategy.ForMatchFiles();
		}
		if (string.Equals(a, "NeteaseNativeConstructed", StringComparison.OrdinalIgnoreCase))
		{
			return new NeteaseNativeConstructedStrategy();
		}
		if (string.Equals(a, "NeteaseBoxConstructed", StringComparison.OrdinalIgnoreCase))
		{
			return new NeteaseBoxConstructedStrategy(null, settings.EnableStrongAiDiagnostics, recoveryState);
		}
		return new BasicConstructedStrategy();
	}

	private IConstructedStrategy CreateArenaStrategy(BotSettings settings, NeteaseBoxConstructedRecoveryState? recoveryState = null)
	{
		string a = settings.ArenaStrategyName?.Trim();
		ArenaVariant variant = (ScriptRunMode.TryGetArenaVariant(settings.RunMode, out var parsedVariant) ? parsedVariant : ArenaVariant.Normal);
		if (string.Equals(a, "NeteaseDirectArena", StringComparison.OrdinalIgnoreCase))
		{
			return new NeteaseDirectArenaStrategy(variant);
		}
		if (string.Equals(a, "NeteaseNativeArena", StringComparison.OrdinalIgnoreCase))
		{
			return new NeteaseNativeArenaStrategy(variant);
		}
		if (!string.Equals(a, "NeteaseBoxArena", StringComparison.OrdinalIgnoreCase))
		{
			throw new InvalidOperationException("竞技场策略无效。");
		}
		return new NeteaseBoxArenaStrategy(null, settings.EnableStrongAiDiagnostics, recoveryState);
	}

	private static bool IsConstructedMode(BotSettings settings)
	{
		if (!settings.ConstructedEnabled && !string.Equals(settings.RunMode, "Constructed", StringComparison.OrdinalIgnoreCase))
		{
			return string.Equals(settings.RunMode, "传统对战", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private static bool IsArenaMode(BotSettings settings)
	{
		return ScriptRunMode.IsArena(settings.RunMode);
	}

	private static string GetArenaModeLabel(string? runMode)
	{
		if (!ScriptRunMode.TryGetArenaVariant(runMode, out var variant) || variant != ArenaVariant.Underground)
		{
			return "地上竞技场";
		}
		return "地下竞技场";
	}

	private bool IsConstructedModeSelected()
	{
		return string.Equals(runModeComboBox.SelectedItem?.ToString(), "传统对战", StringComparison.Ordinal);
	}

	private ConstructedFormat GetSelectedConstructedFormat()
	{
		string text = constructedFormatComboBox.SelectedItem?.ToString();
		if (!(text == "狂野模式"))
		{
			if (text == "休闲模式")
			{
				return ConstructedFormat.Casual;
			}
			return ConstructedFormat.Standard;
		}
		return ConstructedFormat.Wild;
	}

	private static int? TryParseDeckIndex(string? value)
	{
		return ConstructedDeckSelectionText.ParseIndex(value);
	}

	internal static string FormatBattlegroundsStrategyLabel(string? strategyName)
	{
		if (BattlegroundsDuosStrategyCatalog.IsDuos(strategyName))
		{
			return BattlegroundsDuosStrategyCatalog.Display(strategyName);
		}
		if (string.Equals(strategyName, "NeteaseBoxBattlegroundsMax10", StringComparison.OrdinalIgnoreCase))
		{
			return "超强AI";
		}
		if (string.Equals(strategyName, "NeteaseDirectBattlegrounds", StringComparison.OrdinalIgnoreCase))
		{
			return "超强AI2.0";
		}
		if (string.Equals(strategyName, "NeteaseNativeBattlegrounds", StringComparison.OrdinalIgnoreCase))
		{
			return "超强AI3.0";
		}
		return "内置酒馆";
	}

	internal static string ParseBattlegroundsStrategyName(string? value)
	{
		if (BattlegroundsDuosStrategyCatalog.IsDuos(value))
		{
			return BattlegroundsDuosStrategyCatalog.Normalize(value);
		}
		string a = value?.Trim();
		if (string.Equals(a, "NeteaseNativeBattlegrounds", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "超强AI3.0", StringComparison.OrdinalIgnoreCase))
		{
			return "NeteaseNativeBattlegrounds";
		}
		if (string.Equals(a, "NeteaseDirectBattlegrounds", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "超强AI2.0", StringComparison.OrdinalIgnoreCase))
		{
			return "NeteaseDirectBattlegrounds";
		}
		if (string.Equals(a, "NeteaseBoxBattlegroundsMax10", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "超强AI", StringComparison.OrdinalIgnoreCase))
		{
			return "NeteaseBoxBattlegroundsMax10";
		}
		return "BuiltInHeuristic";
	}

	internal static string FormatConstructedStrategyLabel(string? strategyName)
	{
		string text = strategyName?.Trim();
		if (string.Equals(text, "NeteaseNativeConstructed", StringComparison.OrdinalIgnoreCase) || string.Equals(text, "最强AI3.0", StringComparison.OrdinalIgnoreCase))
		{
			return "最强AI3.0";
		}
		if (string.Equals(text, "NeteaseDirectConstructed", StringComparison.OrdinalIgnoreCase) || string.Equals(text, "最强AI2.0", StringComparison.OrdinalIgnoreCase))
		{
			return "最强AI2.0";
		}
		if (string.Equals(text, "NeteaseFileConstructed", StringComparison.OrdinalIgnoreCase) || string.Equals(text, "最强AI2.1", StringComparison.OrdinalIgnoreCase) || string.Equals(text, "最强AI 2.1", StringComparison.OrdinalIgnoreCase))
		{
			return "最强AI2.1";
		}
		if (string.Equals(text, "NeteaseBoxConstructed", StringComparison.OrdinalIgnoreCase) || string.Equals(text, "最强AI", StringComparison.OrdinalIgnoreCase) || string.Equals(text, "网易盒子", StringComparison.OrdinalIgnoreCase))
		{
			return "最强AI";
		}
		return "传统基础";
	}

	internal static string ParseConstructedStrategyName(string? value)
	{
		string text = value?.Trim();
		if (string.Equals(text, "NeteaseNativeConstructed", StringComparison.OrdinalIgnoreCase) || string.Equals(text, "最强AI3.0", StringComparison.OrdinalIgnoreCase))
		{
			return "NeteaseNativeConstructed";
		}
		if (string.Equals(text, "NeteaseDirectConstructed", StringComparison.OrdinalIgnoreCase) || string.Equals(text, "最强AI2.0", StringComparison.OrdinalIgnoreCase))
		{
			return "NeteaseDirectConstructed";
		}
		if (string.Equals(text, "NeteaseFileConstructed", StringComparison.OrdinalIgnoreCase) || string.Equals(text, "最强AI2.1", StringComparison.OrdinalIgnoreCase) || string.Equals(text, "最强AI 2.1", StringComparison.OrdinalIgnoreCase))
		{
			return "NeteaseFileConstructed";
		}
		if (string.Equals(text, "NeteaseBoxConstructed", StringComparison.OrdinalIgnoreCase) || string.Equals(text, "最强AI", StringComparison.OrdinalIgnoreCase) || string.Equals(text, "网易盒子", StringComparison.OrdinalIgnoreCase))
		{
			return "NeteaseBoxConstructed";
		}
		return "BuiltInConstructedBasic";
	}

	private void RefreshConstructedStrategyOptions(string? selectedStrategy)
	{
		string text = ParseConstructedStrategyName(selectedStrategy);
		string text2 = FormatConstructedStrategyLabel(text);
		constructedStrategyComboBox.Items.Clear();
		constructedStrategyComboBox.Items.Add("传统基础");
		constructedStrategyComboBox.Items.Add("最强AI");
		constructedStrategyComboBox.Items.Add("最强AI2.0");
		constructedStrategyComboBox.Items.Add("最强AI2.1");
		constructedStrategyComboBox.Items.Add("最强AI3.0");
		constructedStrategyComboBox.SelectedItem = (constructedStrategyComboBox.Items.Contains(text2) ? text2 : "传统基础");
	}

	private void UpdateRunModeUiState()
	{
		dryRunCheckBox.Enabled = true;
		autoNavigateCheckBox.Enabled = true;
		spendAllGoldCheckBox.Enabled = true;
		allowBuyCheckBox.Enabled = true;
		allowSellCheckBox.Enabled = true;
		allowSpellsCheckBox.Enabled = true;
		allowUpgradeCheckBox.Enabled = true;
		prioritizeUpgradeCheckBox.Enabled = true;
		allowDiscoverCheckBox.Enabled = true;
	}

	private void RefreshConstructedDecksForAccount(string accountId)
	{
		if (!string.IsNullOrWhiteSpace(accountId) && !IsDisposed)
		{
			DataGridViewRow dataGridViewRow = accountGridView.Rows.Cast<DataGridViewRow>().FirstOrDefault((DataGridViewRow candidate) => string.Equals(candidate.Cells["Id"].Value?.ToString(), accountId, StringComparison.Ordinal));
			if (dataGridViewRow != null)
			{
				RefreshConstructedDecksForRowAsync(dataGridViewRow, showPrompt: false);
			}
		}
	}

	private void HandleConstructedLobbyEntered(string accountId)
	{
		_constructedLobbyVisibleAccountIds.Add(accountId);
	}

	private Task RefreshStartupDeckCatalogAsync(string accountId, CancellationToken token)
	{
		TaskCompletionSource completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		RunOnUi(async () =>
		{
			_ = 1;
			try
			{
				token.ThrowIfCancellationRequested();
				await PrepareLoanerDeckAtStableMainMenuAsync(accountId, token);
				await RefreshExpansionAsync(accountId, manual: false, token);
				DataGridViewRow dataGridViewRow = accountGridView.Rows.Cast<DataGridViewRow>().FirstOrDefault((DataGridViewRow r) => r.Cells["Id"].Value?.ToString() == accountId);
				if (dataGridViewRow != null)
				{
					await RefreshConstructedDecksForRowAsync(dataGridViewRow, showPrompt: false, token);
				}
				completion.TrySetResult();
			}
			catch (Exception exception)
			{
				completion.TrySetException(exception);
			}
		});
		return completion.Task;
	}

	private async Task RefreshConstructedDecksForRowAsync(DataGridViewRow row, bool showPrompt, CancellationToken cancellationToken = default(CancellationToken))
	{
		string text = row.Cells["Id"].Value?.ToString();
		LoginCredential account = (string.IsNullOrWhiteSpace(text) ? null : LoginCredentialStore.LoadById(text));
		if (account == null)
		{
			return;
		}
		TaskCompletionSource completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		if (!_constructedDeckRefreshesInFlight.TryAdd(account.Id, completion))
		{
			if (_constructedDeckRefreshesInFlight.TryGetValue(account.Id, out TaskCompletionSource value))
			{
				await value.Task.WaitAsync(cancellationToken);
			}
			return;
		}
		try
		{
			SetAccountRowStatus(account.Id, "正在读取传统套牌...");
			UnityBridgeClient client = new UnityBridgeClient(GetPipeName(account.Id));
			if (!(await client.PingAsync(cancellationToken)))
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 的 UnityBridge 未连接，暂不能读取传统卡组列表。");
				if (showPrompt)
				{
					MessageBox.Show(this, account.Account + " 的 UnityBridge 未连接，请先启动该账号客户端并等待主界面加载稳定。", "传统对战卡组", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
				}
				RefreshAccountRuntimeDisplay();
				return;
			}
			ConstructedFormat format = ParseAccountConstructedFormatLabel(row.Cells["RunMode"].Value?.ToString(), account.ConstructedFormat);
			int? processId = _managedProcessIds.GetValueOrDefault(account.Id);
			bool enableStartScreenDismissal = IsMainlandHearthstoneRegion(account.Region);
			IReadOnlyList<ConstructedRotationDeck> readOnlyList = await new HearthstoneConstructedNavigator(client, processId, null, enableStartScreenDismissal).ReadDeckCatalogAsync(cancellationToken);
			if (readOnlyList.Count == 0)
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 当前未返回完整传统卡组列表；" + "已保留本地卡组列表，不执行清空。");
				return;
			}
			IReadOnlyList<string> readOnlyList2 = _constructedDeckCacheStore.ReplaceAndSave(account.Id, ConstructedFormat.Standard, from deck in readOnlyList
				where deck.Format == ConstructedFormat.Standard
				select deck.Name);
			IReadOnlyList<string> readOnlyList3 = _constructedDeckCacheStore.ReplaceAndSave(account.Id, ConstructedFormat.Wild, from deck in readOnlyList
				where deck.Format == ConstructedFormat.Wild
				select deck.Name);
			IReadOnlyList<string> readOnlyList4 = _constructedDeckCacheStore.ReplaceAndSave(account.Id, ConstructedFormat.Casual, readOnlyList.Select((ConstructedRotationDeck deck) => deck.Name));
			SetConstructedDeckOptions(account.Id, format, format switch
			{
				ConstructedFormat.Wild => (IEnumerable<string>)readOnlyList3, 
				ConstructedFormat.Casual => readOnlyList4, 
				_ => readOnlyList2, 
			});
			RunOnUi(() =>
			{
				DataGridViewRow dataGridViewRow = accountGridView.Rows.Cast<DataGridViewRow>().FirstOrDefault((DataGridViewRow candidate) => string.Equals(candidate.Cells["Id"].Value?.ToString(), account.Id, StringComparison.Ordinal));
				if (dataGridViewRow == null || (accountGridView.CurrentCell?.RowIndex == dataGridViewRow.Index && string.Equals(accountGridView.CurrentCell.OwningColumn?.Name, "ConstructedDeck", StringComparison.Ordinal) && accountGridView.EditingControl is ComboBox { DroppedDown: not false }))
				{
					return;
				}
				bool suppressAccountGridSave = _suppressAccountGridSave;
				_suppressAccountGridSave = true;
				try
				{
					string currentConstructedDeckCellText = GetCurrentConstructedDeckCellText(dataGridViewRow);
					ConfigureAccountModeCells(dataGridViewRow, account, currentConstructedDeckCellText);
					UpdateActiveConstructedDeckEditingComboBox(dataGridViewRow, currentConstructedDeckCellText);
				}
				finally
				{
					_suppressAccountGridSave = suppressAccountGridSave;
				}
			});
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 已为 {GetLogAccount(account)} 读取并更新本地列表：标准 {readOnlyList2.Count} 个、狂野 {readOnlyList3.Count} 个。" + "炉石中已删除的卡组已从本地列表移除。");
		}
		catch (Exception ex)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 读取 {GetLogAccount(account)} 传统卡组失败：{ex.Message}");
		}
		finally
		{
			_constructedDeckRefreshesInFlight.TryRemove(account.Id, out TaskCompletionSource _);
			completion.TrySetResult();
			RefreshAccountRuntimeDisplay();
		}
	}

	private static string FormatConstructedLabel(ConstructedFormat format)
	{
		return format switch
		{
			ConstructedFormat.Wild => "狂野模式", 
			ConstructedFormat.Casual => "休闲模式", 
			_ => "标准模式", 
		};
	}

	private async Task<IReadOnlyList<ConstructedRotationDeck>> LoadConstructedRotationDecksAsync(LoginCredential account, BotSettings settings, CancellationToken cancellationToken)
	{
		UnityBridgeClient client = new UnityBridgeClient(GetPipeName(account.Id));
		if (!(await client.PingAsync()))
		{
			AppendLogThreadSafe("[" + GetLogAccount(account) + "] 卡组轮换初始化失败：UnityBridge 未连接。");
			return Array.Empty<ConstructedRotationDeck>();
		}
		IReadOnlyList<string> studioDecks = await PrepareGoldStudioDecksAsync(account, client, cancellationToken);
		bool studioPreset = !string.IsNullOrWhiteSpace(GoldStudioItem(account)?.DeckPreset);
		int? processId = ((settings.UnityBridgeProcessId > 0) ? new int?(settings.UnityBridgeProcessId) : ((int?)null));
		bool enableStartScreenDismissal = IsMainlandHearthstoneRegion(account.Region);
		HearthstoneConstructedNavigator navigator = new HearthstoneConstructedNavigator(client, processId, null, enableStartScreenDismissal);
		navigator.Log += (string message) =>
		{
			AppendLogThreadSafe("[" + GetLogAccount(account) + "] " + message);
		};
		List<ConstructedRotationDeck> result = new List<ConstructedRotationDeck>();
		ConstructedSettings deckOnlySettings = ConstructedSettings.FromBotSettings(settings) with
		{
			DeckName = "",
			DeckIndex = null,
			AutoQueue = false,
			AutoClaimRewardTrack = false
		};
		int consecutiveEmptyCatalogReads = 0;
		DateTimeOffset deckPreparationDeadline = DateTimeOffset.UtcNow.AddMinutes(3.0);
		while (DateTimeOffset.UtcNow < deckPreparationDeadline)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (!(await navigator.TryPrepareDeckOnlyAsync(deckOnlySettings, cancellationToken)) && navigator.HasObservedDeckPicker)
			{
				IReadOnlyList<ConstructedRotationDeck> readOnlyList = await navigator.ReadDeckCatalogAsync(cancellationToken, studioPreset);
				if (readOnlyList.Count > 0)
				{
					result.AddRange(readOnlyList);
					ConstructedFormat[] array = new ConstructedFormat[2]
					{
						ConstructedFormat.Standard,
						ConstructedFormat.Wild
					};
					foreach (ConstructedFormat format in array)
					{
						_constructedDeckCacheStore.ReplaceAndSave(account.Id, format, from deck in readOnlyList
							where deck.Format == format
							select deck.Name);
					}
					break;
				}
				consecutiveEmptyCatalogReads++;
				if (consecutiveEmptyCatalogReads >= 3)
				{
					break;
				}
			}
			else
			{
				consecutiveEmptyCatalogReads = 0;
			}
			await Task.Delay(500, cancellationToken);
		}
		if (result.Count == 0)
		{
			if (GoldStudioItem(account) != null)
			{
				throw new InvalidOperationException("未读取到可匹配的完整卡组；请检查卡组张数、缺失卡牌及卡组格式。");
			}
			AppendLogThreadSafe("[" + GetLogAccount(account) + "] 未能读取卡组自身的标准/狂野格式，本次不执行卡组轮换，避免切错模式。");
			return Array.Empty<ConstructedRotationDeck>();
		}
		if (studioPreset)
		{
			ConstructedFormat mode = ConstructedSettings.ParseFormat(GoldStudioItem(account).Mode.Split(':').Last());
			IReadOnlyList<ConstructedRotationDeck> selected = GoldStudioPresetDeckPolicy.Select(result, studioDecks ?? Array.Empty<string>(), mode);
			foreach (string item in (studioDecks ?? Array.Empty<string>()).Where((string n) => !selected.Any((ConstructedRotationDeck d) => d.Name.Equals(n, StringComparison.OrdinalIgnoreCase))))
			{
				AppendLogThreadSafe("[" + GetLogAccount(account) + "] 跳过未找到、不完整或当前模式不可用的预设卡组：" + item);
			}
			if (selected.Count == 0)
			{
				throw new InvalidOperationException("当前模式没有完整可用的预设卡组，请检查名称、卡牌和格式后重试。");
			}
			await InitializeGoldStudioFirstDeckAsync(account, selected, client, cancellationToken);
			AppendLogThreadSafe($"[{GetLogAccount(account)}] 预设卡组：{string.Join("、", selected.Select((ConstructedRotationDeck d) => d.Name))}；只在此列表内按顺序使用。");
			return selected;
		}
		string[] array2 = ((studioDecks == null) ? AccountModeRuntimeSettings.ParseRotationDeckNames(settings.ConstructedDeckRotationDeckNames) : studioDecks.ToArray());
		if (array2.Length != 0)
		{
			HashSet<string> requestedSet = array2.ToHashSet(StringComparer.OrdinalIgnoreCase);
			HashSet<string> availableNames = result.Select((ConstructedRotationDeck deck) => deck.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
			string[] array3 = array2.Where((string name) => !availableNames.Contains(name)).ToArray();
			result = result.Where((ConstructedRotationDeck deck) => requestedSet.Contains(deck.Name)).ToList();
			if (studioDecks != null && array3.Length != 0)
			{
				throw new InvalidOperationException("工作室指定卡组暂时不可匹配：" + string.Join("、", array3) + "；卡组已保留，请检查缺失卡牌或职业解锁状态。");
			}
			AppendLogThreadSafe("[" + GetLogAccount(account) + "] 卡组轮换仅使用指定列表：" + ((result.Count > 0) ? string.Join("、", result.Select((ConstructedRotationDeck deck) => deck.Name).Distinct(StringComparer.OrdinalIgnoreCase)) : "没有匹配卡组") + ((array3.Length != 0) ? ("；炉石中未找到：" + string.Join("、", array3)) : "。"));
		}
		GoldStudioLocalItem goldStudioLocalItem = GoldStudioItem(account);
		if (goldStudioLocalItem != null && goldStudioLocalItem.StopCondition == "Rank")
		{
			ConstructedFormat targetFormat = ((goldStudioLocalItem.Mode == "Constructed:Wild") ? ConstructedFormat.Wild : ConstructedFormat.Standard);
			result = result.Where((ConstructedRotationDeck deck) => deck.Format == targetFormat).ToList();
			if (result.Count == 0)
			{
				throw new InvalidOperationException("没有符合云端目标段位模式的可用卡组，请补充对应模式的卡组后重试。");
			}
		}
		IReadOnlyList<ConstructedRotationDeck> ordered = ConstructedDeckRotationPolicy.InterleaveFormats(result);
		await InitializeGoldStudioFirstDeckAsync(account, ordered, client, cancellationToken);
		AppendLogThreadSafe($"[{GetLogAccount(account)}] 卡组轮换已读取 {ordered.Count} 副可用卡组（标准 {Enumerable.Count(ordered, (ConstructedRotationDeck deck) => deck.Format == ConstructedFormat.Standard)}，狂野 {Enumerable.Count(ordered, (ConstructedRotationDeck deck) => deck.Format == ConstructedFormat.Wild)}）。");
		AppendLogThreadSafe("[" + GetLogAccount(account) + "] 卡组格式：" + string.Join("；", ordered.Select((ConstructedRotationDeck deck) => deck.Name + "（" + FormatConstructedLabel(deck.Format) + "）")));
		return ordered;
	}

	private async Task RotateConstructedDeckAfterGameAsync(LoginCredential originalAccount, LoginSchedulePeriod? activeSchedulePeriod, IReadOnlyList<ConstructedRotationDeck> rotationDecks, CancellationToken cancellationToken)
	{
		BotSettings botSettings = ApplyGoldStudioRuntimeSettings(originalAccount, AccountModeRuntimeSettingsResolver.Resolve(LoadSettings(), originalAccount.Id));
		int num = (botSettings.EnableConstructedDeckRotation ? Math.Max(1, botSettings.ConstructedDeckRotationInterval) : 0);
		if (num <= 0 || rotationDecks.Count < 2)
		{
			return;
		}
		int num2 = _constructedRotationCompletedGames.AddOrUpdate(originalAccount.Id, 1, (string _, int count) => count + 1);
		if (num2 % num != 0)
		{
			return;
		}
		LoginCredential loginCredential = LoginCredentialStore.LoadById(originalAccount.Id) ?? originalAccount;
		if (TryGetBotSession(loginCredential.Id, out BotAccountSession session) && RequiresScheduleBoundary(loginCredential, session))
		{
			return;
		}
		ConstructedFormat currentFormat = ConstructedSettings.ParseFormat(loginCredential.ConstructedFormat);
		ConstructedRotationDeck constructedRotationDeck = ConstructedDeckRotationPolicy.SelectNext(rotationDecks, currentFormat, loginCredential.ConstructedDeckName);
		if ((object)constructedRotationDeck == null)
		{
			return;
		}
		List<LoginSchedulePeriod> list = (from period in LoginCredentialStore.GetSchedulePeriods(loginCredential)
			select new LoginSchedulePeriod
			{
				StartTime = period.StartTime,
				EndTime = period.EndTime,
				RunMode = period.RunMode,
				StrategyName = period.StrategyName,
				ConstructedFormat = period.ConstructedFormat,
				ConstructedDeckName = period.ConstructedDeckName,
				ConstructedDeckIndex = period.ConstructedDeckIndex,
				ConstructedStrategyName = period.ConstructedStrategyName,
				ArenaStrategyName = period.ArenaStrategyName
			}).ToList();
		if (activeSchedulePeriod != null)
		{
			int num3 = list.FindIndex((LoginSchedulePeriod period) => string.Equals(period.StartTime, activeSchedulePeriod.StartTime, StringComparison.Ordinal) && string.Equals(period.EndTime, activeSchedulePeriod.EndTime, StringComparison.Ordinal));
			if (num3 >= 0)
			{
				list[num3].RunMode = "Constructed";
				list[num3].ConstructedFormat = ConstructedSettings.FormatToSettingValue(constructedRotationDeck.Format);
				list[num3].ConstructedDeckName = constructedRotationDeck.Name;
				list[num3].ConstructedDeckIndex = -1;
			}
		}
		LoginCredential saved = LoginCredentialStore.SaveAccount(loginCredential.Account, loginCredential.Region, loginCredential.Token, loginCredential.Id, loginCredential.AutoRunEnabled, loginCredential.RunStartTime, loginCredential.RunEndTime, "Constructed", loginCredential.StrategyName, ConstructedSettings.FormatToSettingValue(constructedRotationDeck.Format), constructedRotationDeck.Name, -1, loginCredential.ConstructedStrategyName, loginCredential.ArenaStrategyName, loginCredential.ConstructedAutoQueue, loginCredential.ConstructedDryRun, loginCredential.NewcomerTutorialEnabled, loginCredential.Note, loginCredential.HearthstonePath, list);
		_accountCache[saved.Id] = saved;
		ConstructedSettings constructedSettings = session?.RunningConstructedProfile;
		if ((object)constructedSettings != null)
		{
			session.RunningConstructedProfile = constructedSettings with
			{
				Format = constructedRotationDeck.Format,
				DeckName = constructedRotationDeck.Name,
				DeckIndex = null
			};
			session.RuntimeProfileKey = AccountRuntimeProfileKey(saved);
		}
		AppendLogThreadSafe($"[{GetLogAccount(loginCredential)}] 已完成 {num2} 局，自动轮换为{FormatConstructedLabel(constructedRotationDeck.Format)}卡组“{constructedRotationDeck.Name}”；下一局将自动切换对应模式。");
		await Task.Yield();
		cancellationToken.ThrowIfCancellationRequested();
		RunOnUi(() =>
		{
			RefreshAccountUi(saved.Id);
		});
	}

	private IActionExecutor? CreateActionExecutor(BotSettings settings, LoginCredential account)
	{
		if (!settings.ExecuteExternalAutomation)
		{
			return null;
		}
		UnityBridgeActionExecutor unityBridgeActionExecutor = new UnityBridgeActionExecutor(new UnityBridgeClient(GetPipeName(account.Id)));
		unityBridgeActionExecutor.Log += AppendLogThreadSafe;
		return unityBridgeActionExecutor;
	}

	private void UpdateRuntimeUi()
	{
		RefreshConcurrencyLicense();
		neteaseBoxLegendRankPatchCheckBox.Enabled = !_neteaseBoxLegendRankPatchOperationRunning;
		multiClientProcessLimitCheckBox.Enabled = Volatile.Read(in _loggingModeSwitchInProgress) == 0;
		RefreshAccountRunModeOptionsForLicense();
		RefreshConstructedStrategyOptions(constructedStrategyComboBox.Text);
	}

	private object[] GetAvailableAccountRunModeLabels()
	{
		List<object> list = new List<object> { "酒馆战棋", "酒馆双人", "标准模式", "狂野模式", "休闲模式", "地上竞技场" };
		if (CanUseUndergroundArena || LoginCredentialStore.LoadAll().Any((LoginCredential account) => ScriptRunMode.TryGetArenaVariant(account.RunMode, out var variant) && variant == ArenaVariant.Underground))
		{
			list.Add("地下竞技场");
		}
		return list.ToArray();
	}

	private void RefreshAccountRunModeOptionsForLicense()
	{
		if (!(accountGridView?.Columns["RunMode"] is DataGridViewComboBoxColumn dataGridViewComboBoxColumn))
		{
			return;
		}
		_suppressAccountGridSave = true;
		try
		{
			dataGridViewComboBoxColumn.Items.Clear();
			dataGridViewComboBoxColumn.Items.AddRange(GetAvailableAccountRunModeLabels());
			foreach (DataGridViewRow item in (IEnumerable)accountGridView.Rows)
			{
				string text = item.Cells["Id"].Value?.ToString();
				if (!string.IsNullOrWhiteSpace(text) && _accountCache.TryGetValue(text, out LoginCredential value))
				{
					item.Cells["RunMode"].Value = GetAccountRunModeLabel(value);
				}
			}
		}
		finally
		{
			_suppressAccountGridSave = false;
		}
	}

	private Task<bool> EnsureLicenseValidForActionAsync(string source)
	{
		return Task.FromResult(true);
	}

	private bool EnsureAccountFeaturePermissions(LoginCredential account, LoginSchedulePeriod? schedulePeriod, bool showMessage)
	{
		return true;
	}

	private static string FormatLocalTime(DateTime utcTime)
	{
		if (utcTime == DateTime.MinValue)
		{
			return "-";
		}
		return utcTime.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
	}

	private static string FormatByteSize(long bytes)
	{
		if (bytes >= 1024)
		{
			if (bytes >= 1048576)
			{
				return $"{(double)bytes / 1048576.0:0.0} MB";
			}
			return $"{(double)bytes / 1024.0:0.0} KB";
		}
		return $"{bytes} B";
	}

	private static string NormalizeTrafficCapturePathForDisplay(string? databasePath)
	{
		try
		{
			return HearthstoneTrafficCaptureStore.NormalizeDatabasePath(databasePath);
		}
		catch
		{
			return HearthstoneTrafficCaptureStore.DefaultDatabasePath;
		}
	}

	private void UpdateTrafficCaptureUiState()
	{
		if (trafficCaptureDatabasePathTextBox != null && trafficCaptureBrowseButton != null)
		{
			trafficCaptureDatabasePathTextBox.Enabled = trafficCaptureCheckBox.Checked;
			trafficCaptureBrowseButton.Enabled = trafficCaptureCheckBox.Checked;
		}
	}

	private void TrafficCaptureBrowseButton_Click(object? sender, EventArgs e)
	{
		string path = NormalizeTrafficCapturePathForDisplay(trafficCaptureDatabasePathTextBox.Text);
		using SaveFileDialog saveFileDialog = new SaveFileDialog
		{
			Title = "选择请求包 SQLite 数据库",
			Filter = "SQLite 数据库 (*.sqlite;*.db)|*.sqlite;*.db|所有文件 (*.*)|*.*",
			AddExtension = true,
			DefaultExt = "sqlite",
			FileName = Path.GetFileName(path),
			InitialDirectory = Path.GetDirectoryName(path),
			OverwritePrompt = false,
			CheckPathExists = true
		};
		if (ShowBaiDialog(saveFileDialog) == DialogResult.OK)
		{
			trafficCaptureDatabasePathTextBox.Text = Path.GetFullPath(saveFileDialog.FileName);
		}
	}

	private bool TryConfigureTrafficCaptureStore(BotSettings settings, out string error)
	{
		error = "";
		if (_trafficCaptureStore == null)
		{
			if (settings.CaptureHearthstoneTraffic)
			{
				error = "请求包接收器未启动";
				return false;
			}
			return true;
		}
		try
		{
			_trafficCaptureStore.Configure(settings.CaptureHearthstoneTraffic, settings.HearthstoneTrafficDatabasePath);
			return true;
		}
		catch (Exception ex)
		{
			error = ex.Message;
			return false;
		}
	}

	private async Task<bool> EnsureTrafficCaptureReadyForAccountAsync(LoginCredential account, BotSettings settings, bool automationActive, string? automationSessionId, string contextLabel, bool logSuccess = true, CancellationToken cancellationToken = default(CancellationToken))
	{
		settings = AccountModeRuntimeSettingsResolver.Resolve(settings, account.Id);
		if (!TryConfigureTrafficCaptureStore(settings, out string error))
		{
			AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 的{contextLabel}未继续：" + "请求包数据库初始化失败：" + error);
			return false;
		}
		bool effectiveAutomationActive = settings.CaptureHearthstoneTraffic & automationActive;
		string automationSessionId2 = ((!effectiveAutomationActive) ? "" : (automationSessionId?.Trim() ?? ""));
		try
		{
			BridgeResponse bridgeResponse = await new UnityBridgeClient(GetPipeName(account.Id)).SendAsync("trafficCaptureConfigure", new
			{
				enabled = settings.CaptureHearthstoneTraffic,
				pipeName = (settings.CaptureHearthstoneTraffic ? _trafficCaptureStore.PipeName : ""),
				automationActive = effectiveAutomationActive,
				automationSessionId = automationSessionId2,
				userUiExecutionEnabled = settings.EnableProcessUserUiExecution,
				humanizedVisualsEnabled = settings.EnableHumanizedVisuals,
				attackInputCorrectionAutomationActive = automationActive,
				opponentEmoteReplyEnabled = settings.EnableOpponentEmoteReply,
				opponentEmoteReplyType = settings.OpponentEmoteReplyType,
				opponentEmoteReplyMinSeconds = settings.OpponentEmoteReplyMinSeconds,
				opponentEmoteReplyMaxSeconds = settings.OpponentEmoteReplyMaxSeconds
			}, 5000, cancellationToken);
			if (!bridgeResponse.Ok)
			{
				if (!settings.CaptureHearthstoneTraffic)
				{
					AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 的请求包监听关闭通知未确认，数据库接收器已关闭，{contextLabel}继续。");
					return true;
				}
				AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 的{contextLabel}未继续：UnityBridge 请求包监听未就绪：{bridgeResponse.Error}");
				return false;
			}
			if (settings.CaptureHearthstoneTraffic & logSuccess)
			{
				string value = (effectiveAutomationActive ? "automation（自动化运行中）" : "manual（未运行自动化）");
				AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 请求包监听已就绪；记录标记={value}；SQLite：{_trafficCaptureStore.DatabasePath}");
			}
			return true;
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception ex2)
		{
			if (!settings.CaptureHearthstoneTraffic)
			{
				return true;
			}
			AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 的{contextLabel}未继续：请求包监听配置失败：{ex2.Message}");
			return false;
		}
	}

	private async Task TryRestoreManualTrafficCaptureContextAsync(string accountId, string? completedAutomationSessionId = null)
	{
		try
		{
			if (!string.IsNullOrWhiteSpace(completedAutomationSessionId))
			{
				lock (_botSessionsLock)
				{
					if (_botSessions.TryGetValue(accountId, out BotAccountSession value) && !string.Equals(value.SessionId, completedAutomationSessionId, StringComparison.Ordinal))
					{
						return;
					}
				}
			}
			if (_managedProcessIds.TryGetValue(accountId, out var value2) && ManagedClientIdentity.Capture(value2).IsRunning())
			{
				LoginCredential loginCredential = LoginCredentialStore.LoadById(accountId);
				if (loginCredential != null)
				{
					await EnsureTrafficCaptureReadyForAccountAsync(loginCredential, LoadSettings(), automationActive: false, "", "切回手动记录", logSuccess: false);
				}
			}
		}
		catch (Exception ex)
		{
			AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [{accountId}] 请求包记录切回手动标记失败：{ex.Message}");
		}
	}

	private async Task RestoreManualTrafficCaptureContextsForRunningClientsAsync()
	{
		string[] array = _connectedClientAccountIds.ToArray();
		foreach (string accountId in array)
		{
			await TryRestoreManualTrafficCaptureContextAsync(accountId);
		}
	}

	private async Task ApplyTrafficCaptureConfigurationToRunningClientsAsync(BotSettings settings, string? onlyAccountId = null)
	{
		string[] array = _connectedClientAccountIds.ToArray();
		foreach (string text in array)
		{
			if (!string.IsNullOrWhiteSpace(onlyAccountId) && text != onlyAccountId)
			{
				continue;
			}
			LoginCredential account = LoginCredentialStore.LoadById(text);
			if (account == null)
			{
				continue;
			}
			try
			{
				BotAccountSession value;
				lock (_botSessionsLock)
				{
					_botSessions.TryGetValue(text, out value);
				}
				Task task = value?.Task;
				bool flag = task != null && !task.IsCompleted;
				BotSettings botSettings = AccountModeRuntimeSettingsResolver.Resolve(settings, text);
				BridgeResponse bridgeResponse = await new UnityBridgeClient(GetPipeName(text)).SendAsync("trafficCaptureConfigure", new
				{
					enabled = settings.CaptureHearthstoneTraffic,
					pipeName = (settings.CaptureHearthstoneTraffic ? _trafficCaptureStore.PipeName : ""),
					automationActive = flag,
					automationSessionId = (flag ? value.SessionId : ""),
					userUiExecutionEnabled = settings.EnableProcessUserUiExecution,
					humanizedVisualsEnabled = settings.EnableHumanizedVisuals,
					attackInputCorrectionAutomationActive = flag,
					opponentEmoteReplyEnabled = botSettings.EnableOpponentEmoteReply,
					opponentEmoteReplyType = botSettings.OpponentEmoteReplyType,
					opponentEmoteReplyMinSeconds = botSettings.OpponentEmoteReplyMinSeconds,
					opponentEmoteReplyMaxSeconds = botSettings.OpponentEmoteReplyMaxSeconds
				}, 5000);
				if (!bridgeResponse.Ok)
				{
					AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 请求包监听配置未生效：" + bridgeResponse.Error);
				}
			}
			catch (Exception ex)
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 请求包监听配置失败：{ex.Message}");
			}
		}
	}

	private async void SaveButton_Click(object? sender, EventArgs e)
	{
		await RunWithButtonFeedbackAsync(saveButton, "保存中...", async () =>
		{
			BotSettings settings = ReadSettingsFromUi(string.IsNullOrWhiteSpace(_runtimeSettingsEditingAccountId));
			DailyPowerSchedule.Validate(settings);
			ValidateGlobalHearthstonePath(settings);
			ValidateArenaTicketGoldBudget();
			if (!TryConfigureTrafficCaptureStore(settings, out string error))
			{
				throw new InvalidOperationException("请求包 SQLite 数据库无法初始化：" + error);
			}
			SaveSettings(settings);
			await ApplyTrafficCaptureConfigurationToRunningClientsAsync(settings);
			ApplyNeteaseBoxRecoverySettingsToRunningAccounts(settings);
			UpdateScheduleLabels(settings);
			BotSettings botSettings = AccountModeRuntimeSettingsResolver.Resolve(settings, _runtimeSettingsEditingAccountId);
			string value = (string.IsNullOrWhiteSpace(_runtimeSettingsEditingAccountId) ? "全部账号默认" : ((runtimeSettingsAccountComboBox.SelectedItem as RuntimeSettingsAccountChoice)?.DisplayName ?? "当前账号"));
			AppendLog($"[{DateTime.Now:HH:mm:ss}] {value}运行设置已保存；超强AI自动卡死重启{(botSettings.EnableNeteaseBoxBattlegroundsAutoRecovery ? "已开启" : "已关闭")}" + (botSettings.EnableNeteaseBoxBattlegroundsAutoRecovery ? $"（无动作等待/重启间隔 {botSettings.NeteaseBoxBattlegroundsStallTimeoutSeconds}/{botSettings.NeteaseBoxBattlegroundsRecoveryCooldownSeconds} 秒，只重启盒子）" : "（不启动30秒检测）") + "，最强AI拟人" + (botSettings.HumanizedAutomationEnabled ? "已开启" : "已关闭") + "，最强AI自动卡死重启" + (botSettings.EnableNeteaseBoxConstructedAutoRecovery ? "已开启" : "已关闭") + (botSettings.EnableNeteaseBoxConstructedAutoRecovery ? $"（无推荐等待/恢复间隔 {botSettings.NeteaseBoxConstructedStallTimeoutSeconds}/{botSettings.NeteaseBoxConstructedRecoveryCooldownSeconds} 秒，只重启盒子且无次数上限）" : "（不启动15秒检测）") + "，最强AI卡住烧绳投降保护" + (botSettings.EnableNeteaseConstructedStallConcedeProtection ? "已开启" : "已关闭") + (botSettings.EnableNeteaseConstructedStallConcedeProtection ? "（整回合无动作或执行失败未恢复且烧绳时投降；连续3局后停止脚本并关闭账号自动）" : "") + "，请求包监听" + (settings.CaptureHearthstoneTraffic ? "已开启" : "已关闭") + (settings.CaptureHearthstoneTraffic ? ("（SQLite：" + _trafficCaptureStore.DatabasePath + "）") : "") + "。");
			await EvaluateScheduleAsync();
		});
	}

	private async void InstallPluginButton_Click(object? sender, EventArgs e)
	{
		await RunWithButtonFeedbackAsync(installPluginButton, "安装中...", async () =>
		{
			try
			{
				if (GetHearthstonePathOverride() == null && !EnsureHearthstoneInstallationConfigured())
				{
					return;
				}
				AppendLog((await InstallPluginAsync(CancellationToken.None)) ? $"[{DateTime.Now:HH:mm:ss}] 插件已自动更新，后续客户端将使用多账号管道。" : $"[{DateTime.Now:HH:mm:ss}] 插件版本已是最新，无需更新。");
			}
			catch (Exception ex)
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] 安装插件失败: {ex.Message}");
			}
			await RefreshStatusAsync();
		});
	}

	private Task<bool> InstallPluginAsync(CancellationToken cancellationToken)
	{
		return InstallPluginAsync(GetHearthstonePathOverride() ?? _hearthstoneRoot, cancellationToken);
	}

	private void ShrinkHearthstoneWindowCheckBox_Click(object? sender, EventArgs e)
	{
		BotSettings botSettings = ReadSettingsFromUi();
		SaveSettings(botSettings);
		AppendLog($"[{DateTime.Now:HH:mm:ss}] 启动后缩小炉石窗口已{(botSettings.ShrinkHearthstoneWindowOnLaunch ? "启用" : "关闭")}。");
	}

	private void AutoClaimRewardTrackCheckBox_Click(object? sender, EventArgs e)
	{
		BotSettings botSettings = ReadSettingsFromUi();
		SaveSettings(botSettings);
		ApplyRewardSettingsToRunningAccounts(botSettings);
		AppendLog($"[{DateTime.Now:HH:mm:ss}] 自动领取通行证已{(botSettings.AutoClaimRewardTrack ? "启用" : "关闭")}。");
	}

	private void NewcomerTutorialCheckBox_Click(object? sender, EventArgs e)
	{
		bool flag = newcomerTutorialCheckBox.Checked;
		BotSettings settings = ReadSettingsFromUi() with
		{
			NewcomerTutorialEnabled = flag
		};
		SaveSettings(settings);
		IReadOnlyList<LoginCredential> readOnlyList = LoginCredentialStore.LoadAll();
		foreach (LoginCredential item in readOnlyList)
		{
			if (item.NewcomerTutorialEnabled != flag)
			{
				item.NewcomerTutorialEnabled = flag;
				LoginCredentialStore.Save(item);
				_accountCache[item.Id] = item;
			}
		}
		RefreshAccountUi(GetSelectedAccount()?.Id);
		AppendLog($"[{DateTime.Now:HH:mm:ss}] 新手教程全局默认已{(flag ? "启用" : "关闭")}，已同步 {readOnlyList.Count} 个现有账号；以后新增账号也默认{(flag ? "启用" : "关闭")}。");
	}

	private void AutoClaimAchievementsCheckBox_Click(object? sender, EventArgs e)
	{
		BotSettings botSettings = ReadSettingsFromUi();
		SaveSettings(botSettings);
		ApplyRewardSettingsToRunningAccounts(botSettings);
		AppendLog($"[{DateTime.Now:HH:mm:ss}] 自动领取成就点、暗月宝藏免费抽奖、活动奖励和周年庆奖励已{(botSettings.AutoClaimAchievements ? "启用" : "关闭")}，下次开始匹配前生效。");
	}

	private void AutoManageQuestsCheckBox_Click(object? sender, EventArgs e)
	{
		BotSettings botSettings = ReadSettingsFromUi();
		SaveSettings(botSettings);
		BotAccountSession[] array;
		lock (_botSessionsLock)
		{
			array = _botSessions.Values.ToArray();
		}
		BotAccountSession[] array2 = array;
		foreach (BotAccountSession botAccountSession in array2)
		{
			botAccountSession.QuestCoordinator.SetEnabled(botSettings.AutoManageQuests);
			if (botSettings.AutoManageQuests && !botAccountSession.Cancellation.IsCancellationRequested)
			{
				botAccountSession.QuestCoordinator.StartAsync(botAccountSession.Cancellation.Token);
			}
		}
		AppendLog($"[{DateTime.Now:HH:mm:ss}] 自动做任务已{(botSettings.AutoManageQuests ? "启用" : "关闭")}。" + (botSettings.AutoManageQuests ? " 将在局外读取任务并按规则自动切换。" : " 已停止任务读取、局数统计和切换。"));
	}

	private async void NeteaseBoxLegendRankPatchCheckBox_Click(object? sender, EventArgs e)
	{
		if (_loadingSettingsIntoUi || _neteaseBoxLegendRankPatchOperationRunning)
		{
			return;
		}
		if (neteaseBoxLegendRankPatchCheckBox.Checked && !CanUseStandardLadderRankPatch)
		{
			_loadingSettingsIntoUi = true;
			try
			{
				neteaseBoxLegendRankPatchCheckBox.Checked = false;
			}
			finally
			{
				_loadingSettingsIntoUi = false;
			}
			MessageBox.Show(this, "当前会话未启用“标准天梯3万名盒子补丁”功能。", "功能未启用", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
			return;
		}
		bool enabled = neteaseBoxLegendRankPatchCheckBox.Checked;
		_neteaseBoxLegendRankPatchOperationRunning = true;
		await _neteaseBoxLegendRankPatchGate.WaitAsync();
		neteaseBoxLegendRankPatchCheckBox.Enabled = false;
		saveButton.Enabled = false;
		AppendLog($"[{DateTime.Now:HH:mm:ss}] 正在{(enabled ? "安装" : "还原")}最强AI传说排名补丁；" + "将关闭并重新启动炉石传说盒子。");
		NeteaseBoxLegendRankPatchResult neteaseBoxLegendRankPatchResult;
		try
		{
			neteaseBoxLegendRankPatchResult = await NeteaseBoxLegendRankPatchCommand.RunElevatedAsync(enabled);
		}
		catch (Exception ex)
		{
			_loadingSettingsIntoUi = true;
			try
			{
				neteaseBoxLegendRankPatchCheckBox.Checked = !enabled;
			}
			finally
			{
				_loadingSettingsIntoUi = false;
			}
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 最强AI传说排名补丁{(enabled ? "安装" : "还原")}失败：{ex.Message}");
			MessageBox.Show(this, "最强AI传说排名补丁" + (enabled ? "安装" : "还原") + "失败：\n\n" + ex.Message, "盒子补丁失败", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
			neteaseBoxLegendRankPatchCheckBox.Enabled = true;
			saveButton.Enabled = true;
			_neteaseBoxLegendRankPatchOperationRunning = false;
			_neteaseBoxLegendRankPatchGate.Release();
			return;
		}
		try
		{
			SaveSettings(ReadSettingsFromUi() with
			{
				EnableNeteaseBoxLegendRankPatch = enabled
			});
			AppendLog($"[{DateTime.Now:HH:mm:ss}] {neteaseBoxLegendRankPatchResult.Message} 目录={neteaseBoxLegendRankPatchResult.InstallationDirectory}，MD5={neteaseBoxLegendRankPatchResult.FileMd5}。");
			if (!neteaseBoxLegendRankPatchResult.BoxRestarted)
			{
				MessageBox.Show(this, neteaseBoxLegendRankPatchResult.Message + "\n\n补丁文件状态已经保存，请手动启动炉石传说盒子。", "盒子需要手动启动", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
			}
		}
		catch (Exception ex2)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 补丁文件已{(enabled ? "安装" : "还原")}，但运行设置保存失败：{ex2.Message}");
			MessageBox.Show(this, "补丁文件已" + (enabled ? "安装" : "还原") + "，但勾选状态保存失败：\n\n" + ex2.Message, "设置保存失败", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
		}
		finally
		{
			neteaseBoxLegendRankPatchCheckBox.Enabled = true;
			saveButton.Enabled = true;
			_neteaseBoxLegendRankPatchOperationRunning = false;
			_neteaseBoxLegendRankPatchGate.Release();
		}
	}

	private void ConstructedAutoConcedeCheckBox_Click(object? sender, EventArgs e)
	{
		if (constructedAutoConcedeCheckBox.Checked)
		{
			constructedWinThenConcedeCheckBox.Checked = false;
		}
		BotSettings settings = ReadSettingsFromUi();
		SaveSettings(settings);
		BotSettings botSettings = AccountModeRuntimeSettingsResolver.Resolve(settings, _runtimeSettingsEditingAccountId);
		AppendLog($"[{DateTime.Now:HH:mm:ss}] 传统自动投降已{(botSettings.ConstructedAutoConcede ? "启用" : "关闭")}。" + (botSettings.ConstructedAutoConcede ? " 双方英雄出现后将随机等待 1~3 秒投降。" : ""));
	}

	private void RunLimitSettingsControlChanged(object? sender, EventArgs e)
	{
		stopAtConstructedRankComboBox.Enabled = stopAtConstructedRankCheckBox.Checked;
		constructedRankControlTargetComboBox.Enabled = enableConstructedRankControlCheckBox.Checked;
		stopAtLegendRankNumeric.Enabled = stopAtLegendRankCheckBox.Checked;
		stopAtGoldNumeric.Enabled = stopAtGoldCheckBox.Checked;
		stopAfterArenaRoundsNumeric.Enabled = stopAfterArenaRoundsCheckBox.Checked;
		if (!_loadingSettingsIntoUi)
		{
			SaveSettings(ReadSettingsFromUi());
		}
	}

	private void ApplyArenaAi2WinRateSettings(BotSettings settings)
	{
		arenaAi2LowWinRateCheckBox.Checked = settings.EnableArenaAi2LowWinRateAutoConcede;
		arenaAi2LowWinRateThresholdNumeric.Value = Math.Clamp(settings.ArenaAi2LowWinRateConcedeThresholdPercent, 1, 100);
		arenaAi2LowWinRateThresholdNumeric.Enabled = arenaAi2LowWinRateCheckBox.Checked;
	}

	private void ArenaAi2LowWinRateSettingsChanged(object? sender, EventArgs e)
	{
		arenaAi2LowWinRateThresholdNumeric.Enabled = arenaAi2LowWinRateCheckBox.Checked;
		if (!_loadingSettingsIntoUi && IsHandleCreated && !IsDisposed)
		{
			SaveSettings(ReadSettingsFromUi());
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 竞技场AI2.0/3.0低胜率投降已{(arenaAi2LowWinRateCheckBox.Checked ? "开启" : "关闭")}，阈值 {arenaAi2LowWinRateThresholdNumeric.Value}%；仅竞技场更强AI2.0、更强AI3.0生效。");
		}
	}

	private void ConstructedWinThenConcedeCheckBox_Click(object? sender, EventArgs e)
	{
		if (constructedWinThenConcedeCheckBox.Checked)
		{
			constructedAutoConcedeCheckBox.Checked = false;
		}
		BotSettings settings = ReadSettingsFromUi();
		SaveSettings(settings);
		BotSettings botSettings = AccountModeRuntimeSettingsResolver.Resolve(settings, _runtimeSettingsEditingAccountId);
		AppendLog($"[{DateTime.Now:HH:mm:ss}] 传统赢 {botSettings.ConstructedWinsBeforeConcede} 投 {botSettings.ConstructedConcedesAfterWins} 已{(botSettings.ConstructedWinThenConcede ? "启用" : "关闭")}。" + (botSettings.ConstructedWinThenConcede ? $" 累计获胜 {botSettings.ConstructedWinsBeforeConcede} 场后，后续 {botSettings.ConstructedConcedesAfterWins} 局将在双方英雄出现后随机等待 1~3 秒投降。" : ""));
	}

	private void ConstructedWinConcedeCountChanged(object? sender, EventArgs e)
	{
		if (!_loadingSettingsIntoUi && IsHandleCreated && !IsDisposed)
		{
			SaveSettings(ReadSettingsFromUi());
		}
	}

	private void NeteaseBoxLowWinRateAutoConcedeCheckBox_Click(object? sender, EventArgs e)
	{
		BotSettings settings = ReadSettingsFromUi();
		SaveSettings(settings);
		BotSettings botSettings = AccountModeRuntimeSettingsResolver.Resolve(settings, _runtimeSettingsEditingAccountId);
		AppendLog($"[{DateTime.Now:HH:mm:ss}] 最强AI胜率低于 {botSettings.NeteaseBoxLowWinRateConcedeThresholdPercent}% 自动投降已{(botSettings.EnableNeteaseBoxLowWinRateAutoConcede ? "启用" : "关闭")}。" + (botSettings.EnableNeteaseBoxLowWinRateAutoConcede ? " 最强AI、最强AI2.0、最强AI3.0共用此开关和阈值；最强AI达到4费后检查盒子最新胜率，低于阈值立即投降，过期结果不触发；AI2.0、AI3.0从第4个我方回合抽牌完成起检查推荐附带胜率。" : ""));
	}

	private void NeteaseBoxLowWinRateThresholdNumeric_ValueChanged(object? sender, EventArgs e)
	{
		if (!_loadingSettingsIntoUi && IsHandleCreated && !IsDisposed)
		{
			BotSettings settings = ReadSettingsFromUi();
			SaveSettings(settings);
			BotSettings botSettings = AccountModeRuntimeSettingsResolver.Resolve(settings, _runtimeSettingsEditingAccountId);
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 最强AI低胜率投降阈值已设为 {botSettings.NeteaseBoxLowWinRateConcedeThresholdPercent}%，设置已实时生效。");
		}
	}

	private async void MultiClientProcessLimitCheckBox_Click(object? sender, EventArgs e)
	{
		if (_hearthstoneUpdatePaused || _hearthstoneUpdateGate.CurrentCount == 0)
		{
			SetMultiClientProcessLimitCheckBox(LoadSettings().DisableBepInExSharedDiskLogging);
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 炉石正在启动或更新，请等待完成后再切换多开日志模式。");
		}
		else
		{
			if (_loadingSettingsIntoUi || !IsHandleCreated || IsDisposed)
			{
				return;
			}
			if (multiClientProcessLimitCheckBox.Checked && !CanUseMultiClientProcessLimit)
			{
				SetMultiClientProcessLimitCheckBox(isChecked: false);
				MessageBox.Show(this, "当前会话未启用“破限5个炉石进程”功能。", "功能未启用", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
			}
			else
			{
				if (Interlocked.CompareExchange(ref _loggingModeSwitchInProgress, 1, 0) != 0)
				{
					return;
				}
				BotSettings previousSettings = LoadSettings();
				bool requestedEnabled = multiClientProcessLimitCheckBox.Checked;
				IReadOnlyList<LoggingModeRestartTarget> restartTargets = Array.Empty<LoggingModeRestartTarget>();
				bool modeApplied = false;
				multiClientProcessLimitCheckBox.Enabled = false;
				accountGridView.Enabled = false;
				try
				{
					restartTargets = await CaptureLoggingModeRestartTargetsAsync();
					if (restartTargets.Count > 0)
					{
						AppendLog($"[{DateTime.Now:HH:mm:ss}] 正在切换日志模式：已记录 {restartTargets.Count} 个运行中的账号，" + "先停止对应脚本和客户端，配置完成后按原状态恢复。");
						await StopLoggingModeRestartTargetsAsync(restartTargets);
					}
					if (!string.IsNullOrWhiteSpace(_hearthstoneRoot) && Directory.Exists(_hearthstoneRoot))
					{
						await BepInExMultiClientLoggingPolicy.ApplyAsync(BepInExMultiClientLoggingPolicy.CreatePlan(_hearthstoneRoot, requestedEnabled), CancellationToken.None);
					}
					SaveSettings(ReadSettingsFromUi());
					modeApplied = true;
					IReadOnlyList<string> readOnlyList = await RestoreLoggingModeRestartTargetsAsync(restartTargets, requestedEnabled);
					AppendLog($"[{DateTime.Now:HH:mm:ss}] 破限5个炉石进程已" + (requestedEnabled ? "启用；共享 LogOutput.log 已关闭，客户端改用各进程独立的低优先级异步诊断日志，可超过 5 个并发运行。" : "关闭；已恢复 v0.7.15 日志模式：只使用 BepInEx 共享 LogOutput.log，不再创建进程独立诊断日志，并重新受五个日志槽限制。") + ((restartTargets.Count == 0) ? " 当前没有需要重启的托管客户端。" : $" 已按切换前状态恢复 {restartTargets.Count - readOnlyList.Count}/{restartTargets.Count} 个账号。") + " AI策略和自动化数据链路不受影响。");
					if (readOnlyList.Count > 0)
					{
						string text = string.Join("\n", readOnlyList);
						AppendLog($"[{DateTime.Now:HH:mm:ss}] 日志模式已经切换，但以下账号未能恢复：{string.Join("；", readOnlyList)}");
						MessageBox.Show(this, "日志模式已经切换，但以下账号未能自动恢复：\n\n" + text, "部分账号未恢复", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
					}
				}
				catch (Exception ex)
				{
					if (!modeApplied)
					{
						await TryRestorePreviousLoggingModeAsync(previousSettings);
						SetMultiClientProcessLimitCheckBox(previousSettings.DisableBepInExSharedDiskLogging);
						IReadOnlyList<string> readOnlyList2 = await RestoreLoggingModeRestartTargetsAsync(restartTargets, previousSettings.DisableBepInExSharedDiskLogging);
						if (readOnlyList2.Count > 0)
						{
							AppendLog($"[{DateTime.Now:HH:mm:ss}] 回退原日志模式后，以下账号仍未恢复：" + string.Join("；", readOnlyList2));
						}
					}
					AppendLog($"[{DateTime.Now:HH:mm:ss}] 切换多开共享日志设置失败：{ex.Message}");
					MessageBox.Show(this, "切换多开共享日志设置失败：\n\n" + ex.Message, "设置失败", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
				}
				finally
				{
					try
					{
						if (!IsDisposed)
						{
							RefreshAccountUi(GetSelectedAccount()?.Id);
							if (_startRuntimeServices)
							{
								await RefreshStatusAsync();
							}
						}
					}
					finally
					{
						Interlocked.Exchange(ref _loggingModeSwitchInProgress, 0);
						if (!IsDisposed)
						{
							accountGridView.Enabled = true;
							multiClientProcessLimitCheckBox.Enabled = _localSession?.Valid ?? false;
						}
					}
				}
			}
		}
	}

	private async Task<IReadOnlyList<LoggingModeRestartTarget>> CaptureLoggingModeRestartTargetsAsync()
	{
		if (!_startRuntimeServices)
		{
			return Array.Empty<LoggingModeRestartTarget>();
		}
		await RefreshAccountClientConnectionsAsync();
		HashSet<string> runningBotAccountIds = GetRunningBotAccountIds().ToHashSet(StringComparer.Ordinal);
		return (from account in LoginCredentialStore.LoadAll()
			where runningBotAccountIds.Contains(account.Id) || IsClientRunning(account.Id)
			select new LoggingModeRestartTarget(account.Id, runningBotAccountIds.Contains(account.Id))).ToArray();
	}

	private async Task StopLoggingModeRestartTargetsAsync(IReadOnlyList<LoggingModeRestartTarget> restartTargets)
	{
		foreach (LoggingModeRestartTarget restartTarget in restartTargets)
		{
			LoginCredential account = LoginCredentialStore.LoadById(restartTarget.AccountId) ?? throw new InvalidOperationException("账号 " + restartTarget.AccountId + " 在日志模式切换期间已被删除。");
			SetAccountRowStatus(account.Id, "正在切换日志模式...");
			await _accountOperations.RunAsync(account.Id, async (CancellationToken _) =>
			{
				await StopBotForAccountAsync(account.Id);
				await StopClientForAccountAsync(account);
				bool flag = IsManagedProcessRunning(account.Id);
				if (!flag)
				{
					flag = await TryGetBridgeInfoAsync(account) != null;
				}
				if (flag)
				{
					throw new InvalidOperationException(GetLogAccount(account) + " 的客户端未能完全关闭，已取消日志模式切换。");
				}
				_connectedClientAccountIds.Remove(account.Id);
			}, () =>
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 正在执行其他账号操作，日志模式切换等待其完成。");
			});
		}
	}

	private async Task<IReadOnlyList<string>> RestoreLoggingModeRestartTargetsAsync(IReadOnlyList<LoggingModeRestartTarget> restartTargets, bool multiClientModeEnabled)
	{
		List<string> failures = new List<string>();
		for (int index = 0; index < restartTargets.Count; index++)
		{
			LoggingModeRestartTarget target = restartTargets[index];
			LoginCredential account = LoginCredentialStore.LoadById(target.AccountId);
			if (account == null)
			{
				failures.Add(target.AccountId + "：账号记录不存在");
				continue;
			}
			if (!multiClientModeEnabled && index >= 5)
			{
				failures.Add(GetLogAccount(account) + "：v0.7.15 共享日志模式最多恢复 5 个客户端");
				continue;
			}
			try
			{
				SetAccountRowStatus(account.Id, "正在恢复切换前状态...");
				await StartAccountAsync(account, target.RestartBot, "日志模式切换后恢复", ignoreScheduleWindow: true);
				if (!(target.RestartBot ? IsBotRunning(account.Id) : IsClientRunning(account.Id)))
				{
					failures.Add(GetLogAccount(account) + "：启动未成功");
					if (IsClientRunning(account.Id))
					{
						await StopClientForAccountAsync(account);
					}
				}
			}
			catch (Exception ex)
			{
				failures.Add(GetLogAccount(account) + "：" + ex.Message);
				if (IsClientRunning(account.Id))
				{
					await StopClientForAccountAsync(account);
				}
			}
		}
		return failures;
	}

	private async Task TryRestorePreviousLoggingModeAsync(BotSettings previousSettings)
	{
		try
		{
			if (!string.IsNullOrWhiteSpace(_hearthstoneRoot) && Directory.Exists(_hearthstoneRoot))
			{
				await BepInExMultiClientLoggingPolicy.ApplyAsync(BepInExMultiClientLoggingPolicy.CreatePlan(_hearthstoneRoot, previousSettings.DisableBepInExSharedDiskLogging), CancellationToken.None);
			}
			SaveSettings(previousSettings);
		}
		catch (Exception ex)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 恢复原日志模式失败：{ex.Message}");
		}
	}

	private void SetMultiClientProcessLimitCheckBox(bool isChecked)
	{
		_loadingSettingsIntoUi = true;
		try
		{
			multiClientProcessLimitCheckBox.Checked = isChecked;
		}
		finally
		{
			_loadingSettingsIntoUi = false;
		}
	}

	private async Task<bool> InstallPluginAsync(string hearthstoneRoot, CancellationToken cancellationToken)
	{
		if (string.IsNullOrWhiteSpace(hearthstoneRoot))
		{
			throw new InvalidOperationException("尚未配置炉石客户端目录。");
		}
		hearthstoneRoot = NormalizeHearthstoneRoot(hearthstoneRoot);
		string pluginDirectory = Path.Combine(hearthstoneRoot, "BepInEx", "plugins");
		string pluginTargetPath = Path.Combine(pluginDirectory, UnityBridgePluginFileName);
		EnsureBridgeTargetAvailable(pluginTargetPath);
		string[] legacyPluginPaths = FindLegacyUnityBridgePluginPaths(pluginDirectory);
		string source = ResolveBridgeSourcePath();
		BepInExInstallPlan runtimePlan = BepInExRuntimeInstaller.CreateInstallPlan(hearthstoneRoot);
		BotSettings botSettings = LoadSettings();
		BepInExMultiClientLoggingPlan multiClientLoggingPlan = BepInExMultiClientLoggingPolicy.CreatePlan(hearthstoneRoot, botSettings.DisableBepInExSharedDiskLogging);
		bool pluginExists = File.Exists(pluginTargetPath);
		bool pluginContentDiffers = pluginExists && !FilesHaveSameContent(source, pluginTargetPath);
		bool pluginNeedsUpdate = !pluginExists || pluginContentDiffers || legacyPluginPaths.Length != 0;
		bool flag = runtimePlan.RequiresInstall | pluginNeedsUpdate;
		if (!runtimePlan.RequiresInstall && !multiClientLoggingPlan.RequiresUpdate && !pluginNeedsUpdate)
		{
			LogRetiredNativeCleanup(hearthstoneRoot);
			return false;
		}
		HearthstoneProcessInfo[] array = (from hearthstoneProcessInfo2 in HearthstoneProcessProbe.FindRunningClients()
			where string.Equals(Path.GetDirectoryName(hearthstoneProcessInfo2.ExecutablePath), hearthstoneRoot, StringComparison.OrdinalIgnoreCase)
			select hearthstoneProcessInfo2).ToArray();
		if (flag && array.Length != 0)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 检测到自动化运行组件需要安装或更新，正在自动关闭 {array.Length} 个炉石客户端并继续。");
			HearthstoneProcessInfo[] array2 = array;
			foreach (HearthstoneProcessInfo hearthstoneProcessInfo in array2)
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					using Process process = Process.GetProcessById(hearthstoneProcessInfo.ProcessId);
					process.Kill(entireProcessTree: true);
				}
				catch (ArgumentException)
				{
				}
			}
			HearthstoneProcessInfo[] array3 = array;
			foreach (HearthstoneProcessInfo client in array3)
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					using Process process2 = Process.GetProcessById(client.ProcessId);
					Task waitTask = process2.WaitForExitAsync(cancellationToken);
					if (await Task.WhenAny(waitTask, Task.Delay(TimeSpan.FromSeconds(20.0), cancellationToken)) == waitTask)
					{
						await waitTask;
						continue;
					}
					AppendLog($"[{DateTime.Now:HH:mm:ss}] 炉石进程 PID={client.ProcessId} " + "在关闭后 20 秒仍未回收进程句柄，继续执行插件更新。");
				}
				catch (ArgumentException)
				{
				}
			}
			_managedProcessIds.Clear();
			await Task.Delay(500, cancellationToken);
		}
		if (runtimePlan.RequiresInstall)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 正在自动安装 BepInEx：{runtimePlan.PreviousStatus}");
			int value = await BepInExRuntimeInstaller.ApplyInstallPlanAsync(runtimePlan, hearthstoneRoot, cancellationToken);
			AppendLog($"[{DateTime.Now:HH:mm:ss}] BepInEx 自动安装完成，共写入 {value} 个运行文件。");
		}
		if (multiClientLoggingPlan.RequiresUpdate)
		{
			await BepInExMultiClientLoggingPolicy.ApplyAsync(multiClientLoggingPlan, cancellationToken);
			AppendLog(multiClientLoggingPlan.SharedDiskLoggingEnabled ? ($"[{DateTime.Now:HH:mm:ss}] 已恢复 BepInEx 共享磁盘日志；" + "未启用破限功能，新启动客户端只使用 LogOutput.log，不再创建 UnityBridge 进程独立日志，并重新使用最多五个共享日志槽。") : ($"[{DateTime.Now:HH:mm:ss}] 已关闭 BepInEx 共享磁盘日志；" + "破限功能已启用，新启动客户端将使用各自独立的异步 UnityBridge 日志。"));
		}
		if (pluginNeedsUpdate)
		{
			Directory.CreateDirectory(pluginDirectory);
			IOException lastException = null;
			for (int num2 = 0; num2 < 10; num2++)
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					EnsureBridgeTargetAvailable(pluginTargetPath);
					File.Copy(source, pluginTargetPath, overwrite: true);
					VerifyBridgeFile(pluginTargetPath);
					lastException = null;
				}
				catch (IOException ex4)
				{
					lastException = ex4;
					await Task.Delay(300, cancellationToken);
					continue;
				}
				break;
			}
			if (lastException != null)
			{
				throw new IOException("UnityBridge 插件自动更新失败，请检查炉石客户端目录权限后重试。", lastException);
			}
		}
		foreach (string legacyPluginPath in FindLegacyUnityBridgePluginPaths(pluginDirectory))
		{
			Exception lastLegacyDeleteException = null;
			for (int attempt = 0; attempt < 10; attempt++)
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					File.Delete(legacyPluginPath);
					lastLegacyDeleteException = null;
				}
				catch (Exception ex3) when ((ex3 is IOException || ex3 is UnauthorizedAccessException) ? true : false)
				{
					lastLegacyDeleteException = ex3;
					await Task.Delay(300, cancellationToken);
					continue;
				}
				break;
			}
			if (lastLegacyDeleteException != null || File.Exists(legacyPluginPath))
			{
				throw new IOException("旧 UnityBridge 插件文件清理失败，请检查炉石客户端目录权限后重试。", lastLegacyDeleteException);
			}
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 已删除旧插件 {Path.GetFileName(legacyPluginPath)}，迁移到 {UnityBridgePluginFileName}。");
		}
		LogRetiredNativeCleanup(hearthstoneRoot);
		return true;
	}

	private static void EnsureBridgeTargetAvailable(string path)
	{
		ScriptRepairFiles.EnsureNoRedirectedAncestors(path);
		if (new FileInfo(path).LinkTarget != null || (File.Exists(path) && FileVersionInfo.GetVersionInfo(path).ProductName != "overlay_bridge"))
		{
			throw new InvalidOperationException("插件目录已有其他来源的 overlay_bridge.dll，已保留原文件并停止安装。请确认文件来源，或使用“一键修复脚本”恢复后再启动。");
		}
	}

	private static void VerifyBridgeFile(string path)
	{
		string source = ResolveBridgeSourcePath();
		ScriptRepairFiles.EnsureNoRedirectedAncestors(path);
		if (!File.Exists(path) || !FilesHaveSameContent(source, path))
		{
			throw new InvalidDataException("插件文件与当前安装包不符，请关闭客户端后使用“一键修复脚本”或重新解压安装包恢复。");
		}
	}

	private static string[] FindLegacyUnityBridgePluginPaths(string pluginDirectory)
	{
		ScriptRepairFiles.EnsureNoRedirectedAncestors(pluginDirectory);
		if (!Directory.Exists(pluginDirectory))
		{
			return Array.Empty<string>();
		}
		return Directory.EnumerateFiles(pluginDirectory, "*.dll").Where(IsKnownLegacyUnityBridgeDll)
			.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
	}

	internal static bool IsKnownLegacyUnityBridgeDll(string path)
	{
		const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
		string fileName = Path.GetFileName(path);
		if (!File.Exists(path) || fileName.Equals(UnityBridgePluginFileName, comparison) || !fileName.EndsWith(".dll", comparison))
		{
			return false;
		}
		string stem = Path.GetFileNameWithoutExtension(path);
		bool historic = stem.Equals("hsd", comparison) || stem.Equals("hsdk", comparison) || stem.Equals("hsmm", comparison);
		bool namedBridge = fileName.StartsWith("HsAuto.UnityBridge.", comparison);
		bool legacyProduct = stem.Equals("hdt", comparison) || stem.Equals("HSA", comparison);
		if (!historic && !namedBridge && !legacyProduct && !stem.Equals("heart_overlay1", comparison) && !stem.Equals("firestone", comparison))
		{
			return false;
		}
		try
		{
			FileInfo file = new FileInfo(path);
			if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.LinkTarget != null)
			{
				return false;
			}
			string assembly = AssemblyName.GetAssemblyName(path).Name;
			bool assemblyMatches = stem.Equals(assembly, comparison)
				|| (namedBridge && "HsAuto.UnityBridge".Equals(assembly, comparison))
				|| (historic && ("hdt".Equals(assembly, comparison) || "HSA".Equals(assembly, comparison)));
			if (!assemblyMatches)
			{
				return false;
			}
			if (historic || namedBridge)
			{
				return true;
			}
			FileVersionInfo version = FileVersionInfo.GetVersionInfo(path);
			return "HsAuto Unity Bridge".Equals(version.ProductName, comparison)
				|| "overlay_bridge".Equals(version.ProductName, comparison)
				|| "HsAuto".Equals(version.CompanyName, comparison)
				|| (legacyProduct && stem.Equals(version.ProductName, comparison));
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
		{
			return false;
		}
	}

	private void LogRetiredNativeCleanup(string hearthstoneRoot)
	{
		try
		{
			foreach (string warning in BepInExRuntimeInstaller.CleanupRetiredNativeComponents(hearthstoneRoot))
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] {warning}");
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 旧运行组件暂未清理，继续启动：{ex.Message}");
		}
		try
		{
			LegacyRuntimeCleanupResult legacyRuntimeCleanupResult = LegacyRuntimeDirectoryCleanup.Cleanup(hearthstoneRoot);
			if (legacyRuntimeCleanupResult.DeletedDirectories > 0 || legacyRuntimeCleanupResult.FailedDirectories > 0)
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] 旧运行残留目录：已清理 {legacyRuntimeCleanupResult.DeletedDirectories}，保留待确认 {legacyRuntimeCleanupResult.SkippedDirectories}，暂未完成 {legacyRuntimeCleanupResult.FailedDirectories}。失败项下次启动重试。");
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 旧运行残留目录暂未清理，继续启动：{ex.Message}");
		}
	}

	private async Task EnsureLatestPluginBeforeClientLaunchAsync(string hearthstoneRoot, CancellationToken cancellationToken)
	{
		AppendLog($"[{DateTime.Now:HH:mm:ss}] 启动客户端前正在检查 BepInEx 与 UnityBridge。");
		AppendLog((await InstallPluginAsync(hearthstoneRoot, cancellationToken)) ? $"[{DateTime.Now:HH:mm:ss}] 自动化运行组件已安装完成，继续启动客户端。" : $"[{DateTime.Now:HH:mm:ss}] BepInEx 与 UnityBridge 已就绪，继续启动客户端。");
	}

	private async Task UpdatePluginOnAppStartupAsync()
	{
		if (!EnsureHearthstoneInstallationConfigured())
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 启动时未找到炉石客户端目录，无法自动安装 BepInEx 与 UnityBridge。");
			return;
		}
		AppendLog($"[{DateTime.Now:HH:mm:ss}] 正在启动时自动检查并安装 BepInEx 与 UnityBridge。");
		AppendLog((await InstallPluginAsync(CancellationToken.None)) ? $"[{DateTime.Now:HH:mm:ss}] 自动化运行组件已安装完成。" : $"[{DateTime.Now:HH:mm:ss}] BepInEx 与 UnityBridge 均已就绪。");
		await RefreshStatusAsync();
	}

	private static bool FilesHaveSameContent(string firstPath, string secondPath)
	{
		FileInfo fileInfo = new FileInfo(firstPath);
		FileInfo fileInfo2 = new FileInfo(secondPath);
		if (fileInfo.Length != fileInfo2.Length)
		{
			return false;
		}
		using FileStream source = File.OpenRead(firstPath);
		using FileStream source2 = File.OpenRead(secondPath);
		byte[] array = SHA256.HashData(source);
		return MemoryExtensions.SequenceEqual(other: SHA256.HashData(source2), span: array.AsSpan());
	}

	private static bool FilesHaveSameVersion(string firstPath, string secondPath)
	{
		FileVersionInfo versionInfo = FileVersionInfo.GetVersionInfo(firstPath);
		FileVersionInfo versionInfo2 = FileVersionInfo.GetVersionInfo(secondPath);
		string fileVersion = versionInfo.FileVersion;
		string fileVersion2 = versionInfo2.FileVersion;
		if (!string.IsNullOrWhiteSpace(fileVersion) && !string.IsNullOrWhiteSpace(fileVersion2) && !string.Equals(fileVersion, "1.0.0.0", StringComparison.Ordinal) && string.Equals(fileVersion, fileVersion2, StringComparison.Ordinal))
		{
			return string.Equals(versionInfo.ProductVersion, versionInfo2.ProductVersion, StringComparison.Ordinal);
		}
		return false;
	}

	private async void RefreshStatusButton_Click(object? sender, EventArgs e)
	{
		await RunWithButtonFeedbackAsync(refreshStatusButton, "刷新中...", async () =>
		{
			RefreshAccountUi(GetSelectedAccount()?.Id);
			await RefreshStatusAsync();
		});
	}

	private async Task RefreshStatusAsync()
	{
		IReadOnlyList<HearthstoneProcessInfo> processes = HearthstoneProcessProbe.FindRunningClients();
		LoginCredential account = GetSelectedAccount();
		BridgeInstanceInfo bridgeInstanceInfo = ((account != null) ? (await TryGetBridgeInfoAsync(account)) : null);
		BridgeInstanceInfo bridge = bridgeInstanceInfo;
		if (account != null)
		{
			if (bridge != null)
			{
				_connectedClientAccountIds.Add(account.Id);
				_managedProcessIds[account.Id] = bridge.ProcessId;
			}
			else if (!IsManagedProcessRunning(account.Id) && !IsBotRunning(account.Id))
			{
				_connectedClientAccountIds.Remove(account.Id);
			}
		}
		string pluginRoot = GetHearthstonePathOverride() ?? _hearthstoneRoot;
		bool pluginExists = !string.IsNullOrWhiteSpace(pluginRoot) && File.Exists(PluginTargetPath);
		string installedPluginVersion = (pluginExists ? GetInstalledPluginVersion(PluginTargetPath) : "");
		string concurrencyTip = BuildConcurrencyTip(processes.Count);
		RunOnUi(() =>
		{
			clientStatusLabel.Text = ((processes.Count == 0) ? "客户端状态：未运行" : $"客户端状态：{processes.Count} 个");
			SetHeaderStatusStyle(clientStatusLabel, processes.Count > 0);
			bridgeStatusHeaderLabel.Text = ((bridge == null) ? "桥接状态：未连接" : $"桥接状态：PID {bridge.ProcessId}");
			SetHeaderStatusStyle(bridgeStatusHeaderLabel, bridge != null);
			clientHomeStatusLabel.Text = "客户端  ·  " + ((processes.Count == 0) ? "未运行" : $"共 {processes.Count} 个实例");
			bridgeStatusLabel.Text = "UnityBridge  ·  " + ((bridge == null) ? "当前账号未连接" : $"已连接 PID {bridge.ProcessId}");
			pluginStatusLabel.Text = (pluginExists ? ("客户端插件  ·  v" + installedPluginVersion) : "客户端插件  ·  未安装");
			accountConcurrencyTipLabel.Text = concurrencyTip;
			SetRunningUi();
			RefreshAccountRuntimeDisplay();
		});
	}

	private static string BuildConcurrencyTip(int runningClientCount)
	{
		ConcurrencyEstimate concurrencyEstimate = EstimateConcurrency(runningClientCount);
		string value;
		if (runningClientCount > concurrencyEstimate.TryLimit)
		{
			value = "偏高";
		}
		else
		{
			value = ((runningClientCount >= concurrencyEstimate.Recommended) ? "接近上限" : $"当前 {runningClientCount} 个");
		}
		return $"并发建议：稳定 {concurrencyEstimate.Recommended} 个，可试 {concurrencyEstimate.TryLimit} 个 · {value}";
	}

	private static void SetHeaderStatusStyle(Label label, bool isReady)
	{
		label.BackColor = (isReady ? StatusReadyBackColor : StatusWarningBackColor);
		label.ForeColor = (isReady ? StatusReadyTextColor : StatusWarningTextColor);
	}

	private static ConcurrencyEstimate EstimateConcurrency(int runningClientCount)
	{
		var (num, num2) = EstimateCpuConcurrency(Math.Max(1, Environment.ProcessorCount));
		if (!TryGetPhysicalMemory(out var totalMemoryBytes, out var availableMemoryBytes))
		{
			return new ConcurrencyEstimate(Math.Max(1, num), Math.Max(1, num2), runningClientCount);
		}
		long num3 = (long)Math.Min(totalMemoryBytes, 9223372036854775807uL);
		long num4 = (long)Math.Min(availableMemoryBytes, 9223372036854775807uL);
		List<long> hearthstonePrivateMemoryBytes = GetHearthstonePrivateMemoryBytes();
		int count = hearthstonePrivateMemoryBytes.Count;
		long num5 = hearthstonePrivateMemoryBytes.Sum();
		long averageClientBytes = ((count > 0) ? Math.Max(BytesFromGiB(2.2), num5 / count) : BytesFromGiB(2.6));
		long nonHearthstoneUsedBytes = Math.Max(0L, num3 - num4 - Math.Max(0L, num5));
		long reserveBytes = Math.Max(BytesFromGiB(4.0), (long)((double)num3 * 0.15));
		long reserveBytes2 = Math.Max(BytesFromGiB(2.5), (long)((double)num3 * 0.08));
		int val = EstimateMemoryConcurrency(num3, nonHearthstoneUsedBytes, reserveBytes, averageClientBytes);
		int val2 = EstimateMemoryConcurrency(num3, nonHearthstoneUsedBytes, reserveBytes2, averageClientBytes);
		int num6 = Math.Max(1, Math.Min(num, val));
		int tryLimit = Math.Max(num6, Math.Min(num2, val2));
		return new ConcurrencyEstimate(num6, tryLimit, runningClientCount);
	}

	private static int EstimateMemoryConcurrency(long totalMemoryBytes, long nonHearthstoneUsedBytes, long reserveBytes, long averageClientBytes)
	{
		long num = Math.Max(0L, totalMemoryBytes - nonHearthstoneUsedBytes - reserveBytes);
		return Math.Max(1, (int)(num / Math.Max(BytesFromGiB(1.8), averageClientBytes)));
	}

	private static (int Stable, int TryLimit) EstimateCpuConcurrency(int logicalProcessors)
	{
		int num;
		if (logicalProcessors <= 12)
		{
			if (logicalProcessors <= 4)
			{
				num = 2;
			}
			else
			{
				num = ((logicalProcessors > 8) ? 4 : 3);
			}
		}
		else if (logicalProcessors <= 20)
		{
			num = ((logicalProcessors > 16) ? 6 : 5);
		}
		else
		{
			num = ((logicalProcessors > 32) ? 10 : 8);
		}
		int item = num + ((logicalProcessors <= 8) ? 1 : 2);
		return (Stable: num, TryLimit: item);
	}

	private static List<long> GetHearthstonePrivateMemoryBytes()
	{
		List<long> list = new List<long>();
		Process[] processesByName = Process.GetProcessesByName("Hearthstone");
		foreach (Process process in processesByName)
		{
			using (process)
			{
				try
				{
					if (!process.HasExited && process.PrivateMemorySize64 > 0)
					{
						list.Add(process.PrivateMemorySize64);
					}
				}
				catch
				{
				}
			}
		}
		return list;
	}

	private static bool TryGetPhysicalMemory(out ulong totalMemoryBytes, out ulong availableMemoryBytes)
	{
		MemoryStatusEx buffer = new MemoryStatusEx
		{
			Length = (uint)Marshal.SizeOf<MemoryStatusEx>()
		};
		if (GlobalMemoryStatusEx(ref buffer))
		{
			totalMemoryBytes = buffer.TotalPhysical;
			availableMemoryBytes = buffer.AvailablePhysical;
			return totalMemoryBytes != 0;
		}
		totalMemoryBytes = 0uL;
		availableMemoryBytes = 0uL;
		return false;
	}

	private static long BytesFromGiB(double value)
	{
		return (long)(value * 1024.0 * 1024.0 * 1024.0);
	}

	private static string GetInstalledPluginVersion(string pluginPath)
	{
		try
		{
			string fileVersion = FileVersionInfo.GetVersionInfo(pluginPath).FileVersion;
			string result;
			if (!string.IsNullOrWhiteSpace(fileVersion))
			{
				if (!fileVersion.EndsWith(".0", StringComparison.Ordinal))
				{
					result = fileVersion;
				}
				else
				{
					string text = fileVersion;
					result = text.Substring(0, text.Length - 2);
				}
			}
			else
			{
				result = "未知版本";
			}
			return result;
		}
		catch
		{
			return "未知版本";
		}
	}

	private void RefreshAccountUi(string? preferredAccountId = null)
	{
		if (!_suppressAccountGridSave && !accountGridView.IsDisposed && accountGridView.IsCurrentCellInEditMode)
		{
			CommitAccountGridEdits();
		}
		if (preferredAccountId == null)
		{
			preferredAccountId = GetSelectedAccount()?.Id;
		}
		HashSet<string> hashSet = (from row in accountGridView.Rows.Cast<DataGridViewRow>().Where((DataGridViewRow row) =>
			{
				if (!row.IsNewRow)
				{
					object value = row.Cells["Selected"].Value;
					if (value is bool)
					{
						return (bool)value;
					}
					return false;
				}
				return false;
			})
			select row.Cells["Id"].Value?.ToString() into id
			where !string.IsNullOrWhiteSpace(id)
			select id).ToHashSet(StringComparer.Ordinal);
		IEnumerable<LoginCredential> enumerable = LoginCredentialStore.LoadAll();
		enumerable = _scheduleSortOrder switch
		{
			SortOrder.Ascending => enumerable.OrderBy(GetAccountStartTimeForSorting).ThenBy((LoginCredential account) => account.Account, StringComparer.OrdinalIgnoreCase), 
			SortOrder.Descending => enumerable.OrderByDescending(GetAccountStartTimeForSorting).ThenBy((LoginCredential account) => account.Account, StringComparer.OrdinalIgnoreCase), 
			_ => enumerable, 
		};
		bool restrictedAtBottom = LoadSettings().PlaceRestrictedAccountsAtBottom;
		enumerable = enumerable.OrderBy((LoginCredential account) => (GameAccountRestrictionClassifier.IsRestrictedState(account.GameAccountRestrictionState) == restrictedAtBottom) ? 1 : 0);
		LoginCredential[] array = enumerable.ToArray();
		HashSet<string> validAccountIds = array.Select((LoginCredential account) => account.Id).ToHashSet(StringComparer.Ordinal);
		(string, string)[] array2 = _baiAccountButtonText.Keys.Where(((string Account, string Column) k) => !validAccountIds.Contains(k.Account)).ToArray();
		foreach ((string, string) key in array2)
		{
			_baiAccountButtonText.Remove(key);
		}
		foreach (string item in _oneGameStops.Keys.Where((string id) => !validAccountIds.Contains(id)))
		{
			CancelOneGameStopRequest(item);
		}
		if (_scheduleArmedAccountIds.RemoveWhere((string id) => !validAccountIds.Contains(id)) > 0)
		{
			PersistScheduleArmedAccountIds();
		}
		_accountCache.Clear();
		_remoteProgressByAccountId.Clear();
		_constructedDeckOptionsByAccountId.Clear();
		_constructedDeckOptionFormatsByAccountId.Clear();
		LoginCredential[] array3 = array;
		foreach (LoginCredential loginCredential in array3)
		{
			_accountCache[loginCredential.Id] = loginCredential;
		}
		RefreshRuntimeSettingsAccountOptions(array);
		RefreshLogAccounts();
		RefreshAccountDetailsAccountList(preferredAccountId);
		RefreshMatchHistoryAccountList(preferredAccountId);
		_suppressAccountGridSave = true;
		try
		{
			accountGridView.Rows.Clear();
			array3 = array;
			foreach (LoginCredential loginCredential2 in array3)
			{
				AccountProgressSummary accountProgressSummary = _accountProgressCacheStore.Load(loginCredential2.Id, DateTimeOffset.Now);
				_remoteProgressByAccountId[loginCredential2.Id] = accountProgressSummary;
				int index = accountGridView.Rows.Add(loginCredential2.Id, hashSet.Contains(loginCredential2.Id), accountGridView.Rows.Count + 1, GetAccountDisplayName(loginCredential2), loginCredential2.Region, loginCredential2.HasToken ? "已记住" : "未绑定", loginCredential2.Note, FormatAccountExpiry(loginCredential2.AccountExpiresAtUtcTicks), loginCredential2.AutoRunEnabled, NormalizeScheduleTime(loginCredential2.RunStartTime), NormalizeScheduleTime(loginCredential2.RunEndTime), BuildScheduleRangeValue(loginCredential2.RunStartTime, loginCredential2.RunEndTime), null, null, null, null, GetAccountRuntimeStatusText(loginCredential2), GetAccountRunModeLabel(loginCredential2), GetAccountConstructedDeckText(loginCredential2), GetAccountStrategyLabel(loginCredential2), loginCredential2.NewcomerTutorialEnabled, null, loginCredential2.HearthstonePath);
				SetAccountScheduleCells(accountGridView.Rows[index], loginCredential2);
				ConfigureAccountModeCells(accountGridView.Rows[index], loginCredential2);
				ApplyAccountRestrictionRowPresentation(accountGridView.Rows[index], loginCredential2);
				SetAccountActionCellValues(accountGridView.Rows[index], loginCredential2);
				SetAccountResourcesCell(accountGridView.Rows[index], accountProgressSummary);
				SetAccountRanksCell(accountGridView.Rows[index], accountProgressSummary);
			}
			if (!string.IsNullOrWhiteSpace(preferredAccountId))
			{
				DataGridViewRow dataGridViewRow = accountGridView.Rows.Cast<DataGridViewRow>().FirstOrDefault((DataGridViewRow row) => string.Equals(row.Cells["Id"].Value?.ToString(), preferredAccountId, StringComparison.Ordinal));
				if (dataGridViewRow != null)
				{
					dataGridViewRow.Selected = true;
					accountGridView.CurrentCell = dataGridViewRow.Cells["Account"];
				}
			}
		}
		finally
		{
			_suppressAccountGridSave = false;
		}
		newcomerTutorialCheckBox.Checked = LoadSettings().NewcomerTutorialEnabled;
		newcomerTutorialCheckBox.Enabled = true;
		SetRunningUi();
		UpdateAccountSelectionHeader();
		if (_startRuntimeServices)
		{
			RefreshAccountClientConnectionsAsync();
		}
	}

	private static TimeSpan GetAccountStartTimeForSorting(LoginCredential account)
	{
		if (!TimeSpan.TryParse(LoginCredentialStore.GetCurrentOrNextSchedulePeriod(account, DateTime.Now.TimeOfDay).StartTime, CultureInfo.InvariantCulture, out var result))
		{
			return TimeSpan.MaxValue;
		}
		return result;
	}

	internal static string GetAccountDisplayName(LoginCredential account)
	{
		if (!GameAccountRestrictionClassifier.IsRestrictedState(account.GameAccountRestrictionState))
		{
			return account.Account;
		}
		return account.Account + "（禁）";
	}

	private static void ApplyAccountRestrictionRowPresentation(DataGridViewRow row, LoginCredential account)
	{
		bool flag = GameAccountRestrictionClassifier.IsRestrictedState(account.GameAccountRestrictionState);
		row.Cells["Account"].Value = GetAccountDisplayName(account);
		row.Cells["AutoRun"].ReadOnly = flag;
		if (flag)
		{
			row.Cells["AutoRun"].Value = false;
		}
	}

	private async Task RefreshAccountClientConnectionsAsync()
	{
		IReadOnlyList<LoginCredential> readOnlyList = LoginCredentialStore.LoadAll();
		HashSet<string> validIds = readOnlyList.Select((LoginCredential item) => item.Id).ToHashSet(StringComparer.Ordinal);
		_connectedClientAccountIds.RemoveWhere((string id) => !validIds.Contains(id));
		foreach (string staleId in _packMessages.Keys.Concat(_collectionMessages.Keys).Concat(_collectionAttempts.Keys).Concat(_collectionSuccess.Keys)
			.Distinct(StringComparer.Ordinal).Where(id => !validIds.Contains(id) && !_packJobs.ContainsKey(id) && !_collectionReads.Contains(id)).ToArray())
		{
			_packMessages.Remove(staleId);
			_collectionMessages.Remove(staleId);
			_collectionAttempts.Remove(staleId);
			_collectionSuccess.Remove(staleId);
		}
		foreach (LoginCredential account in readOnlyList)
		{
			bool knownRunning = IsManagedProcessRunning(account.Id);
			if (knownRunning)
			{
				_connectedClientAccountIds.Add(account.Id);
			}
			BridgeInstanceInfo bridge = await TryGetBridgeInfoAsync(account);
			if (bridge == null)
			{
				_constructedLobbyVisibleAccountIds.Remove(account.Id);
				if (!knownRunning)
				{
					_connectedClientAccountIds.Remove(account.Id);
				}
				continue;
			}
			_connectedClientAccountIds.Add(account.Id);
			_managedProcessIds[account.Id] = bridge.ProcessId;
			if (await TryIsConstructedLobbyVisibleAsync(account))
			{
				_constructedLobbyVisibleAccountIds.Add(account.Id);
			}
			else
			{
				_constructedLobbyVisibleAccountIds.Remove(account.Id);
			}
			if (NotifyAccountDetailsClientConnected(account.Id, bridge.ProcessId))
			{
				if (!_accountStarts.ContainsKey(account.Id))
				{
					ObserveClientCollectionAsync(account.Id);
				}
				await RefreshAccountDetailsAsync(account, force: false);
			}
		}
		RunOnUi(() =>
		{
			SetRunningUi();
			RefreshAccountRuntimeDisplay();
		});
	}

	private void RefreshAccountRuntimeDisplay()
	{
		if (accountGridView.IsDisposed)
		{
			return;
		}
		CheckStudioWindowMembership();
		foreach (DataGridViewRow item in (IEnumerable)accountGridView.Rows)
		{
			string text = item.Cells["Id"].Value?.ToString();
			LoginCredential loginCredential = ((!string.IsNullOrWhiteSpace(text) && _accountCache.TryGetValue(text, out LoginCredential value)) ? value : null);
			if (loginCredential != null)
			{
				item.Cells["RuntimeStatus"].Value = GetAccountRuntimeStatusText(loginCredential);
				RefreshAccountScheduleProfileCells(item, loginCredential);
				SetAccountActionCellValues(item, loginCredential);
				SetAccountResourcesCell(item, _accountProgressCacheStore.Load(loginCredential.Id, DateTimeOffset.Now));
				SetAccountRanksCell(item, _accountProgressCacheStore.Load(loginCredential.Id, DateTimeOffset.Now));
			}
		}
		UpdateAccountSelectionHeader();
	}

	private void SetAccountRowStatus(string accountId, string status)
	{
		RunOnUi(() =>
		{
			foreach (DataGridViewRow item in (IEnumerable)accountGridView.Rows)
			{
				if (string.Equals(item.Cells["Id"].Value?.ToString(), accountId, StringComparison.Ordinal))
				{
					item.Cells["RuntimeStatus"].Value = status;
					break;
				}
			}
		});
	}

	private string GetCurrentConstructedDeckCellText(DataGridViewRow row)
	{
		if (accountGridView.CurrentCell?.RowIndex != row.Index || !string.Equals(accountGridView.CurrentCell.OwningColumn?.Name, "ConstructedDeck", StringComparison.Ordinal) || !(accountGridView.EditingControl is ComboBox comboBox))
		{
			return row.Cells["ConstructedDeck"].Value?.ToString()?.Trim() ?? "";
		}
		return comboBox.Text.Trim();
	}

	private string[] GetConstructedDeckOptions(string accountId, ConstructedFormat format)
	{
		if (_constructedDeckOptionsByAccountId.TryGetValue(accountId, out string[] value) && _constructedDeckOptionFormatsByAccountId.TryGetValue(accountId, out var value2) && value2 == format)
		{
			return value;
		}
		string[] deckNames = _constructedDeckCacheStore.Load(accountId, format).ToArray();
		SetConstructedDeckOptions(accountId, format, deckNames);
		return _constructedDeckOptionsByAccountId[accountId];
	}

	private void SetConstructedDeckOptions(string accountId, ConstructedFormat format, IEnumerable<string> deckNames)
	{
		if (format == ConstructedFormat.Wild && _includeStandardDecksInWildDropdown)
		{
			deckNames = deckNames.Concat(_constructedDeckCacheStore.Load(accountId, ConstructedFormat.Standard));
		}
		_constructedDeckOptionsByAccountId[accountId] = (from deckName in deckNames
			select deckName?.Trim() ?? "" into deckName
			where deckName.Length > 0
			select deckName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
		_constructedDeckOptionFormatsByAccountId[accountId] = format;
	}

	private void UpdateActiveConstructedDeckEditingComboBox(DataGridViewRow row, string currentText)
	{
		if (accountGridView.CurrentCell?.RowIndex != row.Index || !string.Equals(accountGridView.CurrentCell.OwningColumn?.Name, "ConstructedDeck", StringComparison.Ordinal) || !(accountGridView.EditingControl is ComboBox comboBox))
		{
			return;
		}
		comboBox.Items.Clear();
		comboBox.Items.Add("");
		if (!string.IsNullOrWhiteSpace(currentText))
		{
			comboBox.Items.Add(currentText);
		}
		string text = row.Cells["Id"].Value?.ToString();
		LoginCredential loginCredential = ((!string.IsNullOrWhiteSpace(text) && _accountCache.TryGetValue(text, out LoginCredential value)) ? value : null);
		if (loginCredential != null)
		{
			ConstructedFormat format = ParseAccountConstructedFormatLabel(row.Cells["RunMode"].Value?.ToString(), loginCredential.ConstructedFormat);
			string[] constructedDeckOptions = GetConstructedDeckOptions(loginCredential.Id, format);
			foreach (string text2 in constructedDeckOptions)
			{
				if (!comboBox.Items.Contains(text2))
				{
					comboBox.Items.Add(text2);
				}
			}
		}
		comboBox.Text = currentText;
		comboBox.SelectionStart = comboBox.Text.Length;
		comboBox.SelectionLength = 0;
	}

	private void ConfigureAccountModeCells(DataGridViewRow row, LoginCredential account, string? preferredDeckText = null)
	{
		bool flag = LoginCredentialStore.GetSchedulePeriods(account).Count > 1;
		account = LoginCredentialStore.GetEffectiveProfile(account, DateTime.Now.TimeOfDay);
		row.Tag = account;
		string value = ParseAccountRunModeLabel(row.Cells["RunMode"].Value?.ToString());
		bool flag2 = ScriptRunMode.IsConstructed(value);
		bool flag3 = ScriptRunMode.IsArena(value);
		row.Cells["RunMode"].ReadOnly = flag;
		row.Cells["ScheduleRange"].ReadOnly = flag;
		row.Cells["ConstructedDeck"].ReadOnly = flag || !flag2;
		row.Cells["ScheduleRange"].ToolTipText = (flag ? "展示当前或下一时段；请在多时段设置中修改。" : "");
		if (row.Cells["ConstructedDeck"] is DataGridViewComboBoxCell dataGridViewComboBoxCell)
		{
			string text = ((!string.IsNullOrWhiteSpace(preferredDeckText)) ? preferredDeckText.Trim() : GetAccountConstructedDeckText(account));
			dataGridViewComboBoxCell.Items.Clear();
			dataGridViewComboBoxCell.Items.Add("");
			if (!string.IsNullOrWhiteSpace(text))
			{
				dataGridViewComboBoxCell.Items.Add(text);
			}
			ConstructedFormat format = ParseAccountConstructedFormatLabel(row.Cells["RunMode"].Value?.ToString(), account.ConstructedFormat);
			string[] constructedDeckOptions = GetConstructedDeckOptions(account.Id, format);
			foreach (string text2 in constructedDeckOptions)
			{
				if (!dataGridViewComboBoxCell.Items.Contains(text2))
				{
					dataGridViewComboBoxCell.Items.Add(text2);
				}
			}
			dataGridViewComboBoxCell.Value = ((!string.IsNullOrWhiteSpace(text)) ? text : "");
		}
		if (!(row.Cells["AccountStrategy"] is DataGridViewComboBoxCell dataGridViewComboBoxCell2))
		{
			return;
		}
		dataGridViewComboBoxCell2.Items.Clear();
		dataGridViewComboBoxCell2.ReadOnly = flag;
		if (flag3)
		{
			dataGridViewComboBoxCell2.Items.Add("更强AI");
			dataGridViewComboBoxCell2.Items.Add("更强AI2.0");
			dataGridViewComboBoxCell2.Items.Add("更强AI3.0");
			dataGridViewComboBoxCell2.Value = ArenaStrategyCatalog.Display(account.ArenaStrategyName);
			return;
		}
		if (!flag2)
		{
			if (ScriptRunMode.IsBattlegroundsDuos(value))
			{
				dataGridViewComboBoxCell2.Items.Add("内置双人");
				dataGridViewComboBoxCell2.Items.Add("AI3.0 双人");
				dataGridViewComboBoxCell2.Value = BattlegroundsDuosStrategyCatalog.Display(account.StrategyName);
			}
			else
			{
				dataGridViewComboBoxCell2.Items.Add("内置酒馆");
				dataGridViewComboBoxCell2.Items.Add("超强AI");
				dataGridViewComboBoxCell2.Items.Add("超强AI2.0");
				dataGridViewComboBoxCell2.Items.Add("超强AI3.0");
				DataGridViewComboBoxCell dataGridViewComboBoxCell3 = dataGridViewComboBoxCell2;
				object value2;
				if (BattlegroundsDuosStrategyCatalog.IsDuos(account.StrategyName))
				{
					value2 = BattlegroundsDuosStrategyCatalog.Normalize(account.StrategyName) == BattlegroundsDuosStrategyCatalog.Native ? "超强AI3.0" : "内置酒馆";
				}
				else
				{
					value2 = GetAccountBattlegroundsStrategyLabel(account);
				}
				dataGridViewComboBoxCell3.Value = value2;
			}
			return;
		}
		string accountConstructedStrategyLabel = GetAccountConstructedStrategyLabel(account);
		dataGridViewComboBoxCell2.Items.Add("传统基础");
		dataGridViewComboBoxCell2.Items.Add("最强AI");
		dataGridViewComboBoxCell2.Items.Add("最强AI2.0");
		dataGridViewComboBoxCell2.Items.Add("最强AI2.1");
		dataGridViewComboBoxCell2.Items.Add("最强AI3.0");
		if (!dataGridViewComboBoxCell2.Items.Contains(accountConstructedStrategyLabel))
		{
			dataGridViewComboBoxCell2.Items.Add(accountConstructedStrategyLabel);
		}
		dataGridViewComboBoxCell2.Value = accountConstructedStrategyLabel;
	}

	private string GetAccountRunModeLabel(LoginCredential account)
	{
		account = LoginCredentialStore.GetEffectiveProfile(account, DateTime.Now.TimeOfDay);
		if (ScriptRunMode.TryGetArenaVariant(account.RunMode, out var variant))
		{
			if (variant != ArenaVariant.Underground)
			{
				return "地上竞技场";
			}
			return "地下竞技场";
		}
		if (!IsConstructedAccount(account))
		{
			return ScriptRunMode.BattlegroundsLabel(account.RunMode);
		}
		return FormatConstructedLabel(ConstructedSettings.ParseFormat(string.IsNullOrWhiteSpace(account.ConstructedFormat) ? ConstructedSettings.FormatToSettingValue(GetSelectedConstructedFormat()) : account.ConstructedFormat));
	}

	private bool IsConstructedAccount(LoginCredential account)
	{
		if (string.IsNullOrWhiteSpace(account.RunMode))
		{
			return IsConstructedModeSelected();
		}
		return string.Equals(ParseAccountRunModeLabel(account.RunMode), "Constructed", StringComparison.OrdinalIgnoreCase);
	}

	private static bool IsArenaAccount(LoginCredential account)
	{
		return ScriptRunMode.IsArena(account.RunMode);
	}

	private string GetAccountConstructedDeckText(LoginCredential account)
	{
		account = LoginCredentialStore.GetEffectiveProfile(account, DateTime.Now.TimeOfDay);
		return ConstructedDeckSelectionText.Format(account.ConstructedDeckName, account.ConstructedDeckIndex);
	}

	private string GetAccountConstructedStrategyName(LoginCredential account)
	{
		account = LoginCredentialStore.GetEffectiveProfile(account, DateTime.Now.TimeOfDay);
		if (!string.IsNullOrWhiteSpace(account.ConstructedStrategyName))
		{
			return ParseConstructedStrategyName(account.ConstructedStrategyName);
		}
		return ParseConstructedStrategyName(constructedStrategyComboBox.Text);
	}

	private string GetAccountConstructedStrategyLabel(LoginCredential account)
	{
		return FormatConstructedStrategyLabel(GetAccountConstructedStrategyName(account));
	}

	private string GetAccountBattlegroundsStrategyLabel(LoginCredential account)
	{
		account = LoginCredentialStore.GetEffectiveProfile(account, DateTime.Now.TimeOfDay);
		if (ScriptRunMode.IsBattlegroundsDuos(account.RunMode))
		{
			return BattlegroundsDuosStrategyCatalog.Display(account.StrategyName);
		}
		return FormatBattlegroundsStrategyLabel(string.IsNullOrWhiteSpace(account.StrategyName) ? ParseBattlegroundsStrategyName(strategyComboBox.Text) : ParseBattlegroundsStrategyName(account.StrategyName));
	}

	private string GetAccountStrategyLabel(LoginCredential account)
	{
		account = LoginCredentialStore.GetEffectiveProfile(account, DateTime.Now.TimeOfDay);
		if (!IsArenaAccount(account))
		{
			if (!IsConstructedAccount(account))
			{
				return GetAccountBattlegroundsStrategyLabel(account);
			}
			return GetAccountConstructedStrategyLabel(account);
		}
		return ArenaStrategyCatalog.Display(account.ArenaStrategyName);
	}

	private bool GetAccountConstructedAutoQueue(LoginCredential account)
	{
		return account.ConstructedAutoQueue ?? constructedAutoQueueCheckBox.Checked;
	}

	private bool GetAccountConstructedDryRun(LoginCredential account)
	{
		return account.ConstructedDryRun ?? constructedDryRunCheckBox.Checked;
	}

	private string GetAccountRuntimeStatusText(LoginCredential account)
	{
		if (_deckImportStatuses.TryGetValue(account.Id, out DeckImportStatus value) && (HasPendingDeckImport(account.Id) || value.State == "failed" || (value.State == "succeeded" && !IsBotRunning(account.Id))))
		{
			return value.Message;
		}
		if (_stopAfterCurrentGames.ContainsKey(account.Id))
		{
			return "打完这局停止，等待结算";
		}
		if (_pendingPowerAction != null)
		{
			return "等待本局及结算后电脑" + _pendingPowerAction;
		}
		if (_concurrencyQueue.ContainsKey(account.Id))
		{
			return ConcurrencyWaitText(account.Id);
		}
		if (_recoveryJobs.TryGetValue(account.Id, out AccountRecoveryJob value2))
		{
			return value2.Status;
		}
		if (_hearthstoneUpdatePaused)
		{
			GameUpdateJournal? gameUpdateJournal = _gameUpdateJournal;
			if ((object)gameUpdateJournal != null && gameUpdateJournal.Targets.Any((GameUpdateTarget t) => t.AccountId == account.Id))
			{
				if (!_gameUpdateJournal.PatchVerified)
				{
					return "炉石更新中，账号已暂停";
				}
				return "更新完成，正在恢复账号";
			}
		}
		if (GameAccountRestrictionClassifier.IsRestrictedState(account.GameAccountRestrictionState))
		{
			return "账号已封禁，已停用";
		}
		if (!account.HasToken)
		{
			return "未绑定 Token";
		}
		if (TryGetBotSession(account.Id, out BotAccountSession session))
		{
			Task task = session.Task;
			if (task != null && !task.IsCompleted)
			{
				if (session.ClientExited)
				{
					return "客户端已退出，等待自动恢复";
				}
				if (HasOneGameStopRequest(account.Id))
				{
					return "本局结束后停止脚本";
				}
				if (session.IsScheduleStopRequested)
				{
					return "本局及结算完成后切换最新时段方案";
				}
				if (session.Snapshot.ConnectionState == ClientConnectionState.Disconnected)
				{
					if (!session.ClientDisconnectAutoRecoveryEnabled)
					{
						return "客户端离线，自动重启未启用";
					}
					return "客户端离线，等待自动恢复";
				}
				TimeSpan value3 = DateTimeOffset.Now - session.StartedAt;
				return $"脚本运行 {value3:hh\\:mm\\:ss}";
			}
		}
		if (IsClientRunning(account.Id))
		{
			return "客户端运行，脚本已停";
		}
		if (account.AutoRunEnabled && _scheduleArmedAccountIds.Contains(account.Id))
		{
			if (!IsAccountWithinSchedule(account, DateTime.Now.TimeOfDay))
			{
				return BuildScheduleWaitText(account);
			}
			if (_tokenReloginWarnings.ContainsKey(account.Id))
			{
				return "游戏登录未通过，等待定时重试";
			}
		}
		return "未运行";
	}

	private void SetAccountActionCellValues(DataGridViewRow row, LoginCredential account)
	{
		if (accountGridView.Columns.Contains("ScriptToggle"))
		{
			string roundedButtonText = GetRoundedButtonText(row, "ScriptToggle", account.Id);
			row.Cells["ScriptToggle"].Value = roundedButtonText;
			_baiAccountButtonText[(account.Id, "ScriptToggle")] = roundedButtonText;
		}
		if (accountGridView.Columns.Contains("ClientToggle"))
		{
			string roundedButtonText2 = GetRoundedButtonText(row, "ClientToggle", account.Id);
			row.Cells["ClientToggle"].Value = roundedButtonText2;
			_baiAccountButtonText[(account.Id, "ClientToggle")] = roundedButtonText2;
		}
	}

	private bool IsClientRunning(string accountId)
	{
		if (TryGetBotSession(accountId, out BotAccountSession session))
		{
			Task task = session.Task;
			if (task != null && !task.IsCompleted)
			{
				if (!session.ClientExited)
				{
					return _managedProcessIds.ContainsKey(accountId);
				}
				return false;
			}
		}
		return IsManagedProcessRunning(accountId);
	}

	private IReadOnlyList<LoginCredential> GetCheckedAccounts()
	{
		CommitAccountGridEdits();
		string[] array = (from row in accountGridView.Rows.Cast<DataGridViewRow>().Where((DataGridViewRow row) =>
			{
				object value = row.Cells["Selected"].Value;
				return value is bool && (bool)value;
			})
			select row.Cells["Id"].Value?.ToString() into id
			where !string.IsNullOrWhiteSpace(id)
			select id).Distinct(StringComparer.Ordinal).ToArray();
		if (array.Length == 0)
		{
			return Array.Empty<LoginCredential>();
		}
		HashSet<string> checkedIdSet = array.ToHashSet(StringComparer.Ordinal);
		return (from account in LoginCredentialStore.LoadAll()
			where checkedIdSet.Contains(account.Id)
			select account).ToArray();
	}

	private void UpdateAccountSelectionHeader()
	{
		if (!accountGridView.IsDisposed && accountGridView.Columns.Contains("Selected"))
		{
			DataGridViewRow[] array = (from DataGridViewRow row in accountGridView.Rows
				where !row.IsNewRow
				select row).ToArray();
			bool flag = array.Length != 0 && array.All((DataGridViewRow row) =>
			{
				object value = row.Cells["Selected"].Value;
				return value is bool && (bool)value;
			});
			accountGridView.Columns["Selected"].HeaderText = (flag ? "☑" : "☐");
		}
	}

	private LoginCredential? GetSelectedAccount()
	{
		return LoginCredentialStore.Load();
	}

	private string? GetSelectedGridAccountId()
	{
		if (accountGridView.SelectedRows.Count != 0)
		{
			return accountGridView.SelectedRows[0].Cells["Id"].Value?.ToString();
		}
		return null;
	}

	private void CommitAccountGridEdits()
	{
		if (accountGridView.IsDisposed)
		{
			return;
		}
		DataGridViewCell currentCell = accountGridView.CurrentCell;
		if (currentCell != null && string.Equals(currentCell.OwningColumn?.Name, "ConstructedDeck", StringComparison.Ordinal))
		{
			DataGridViewRow owningRow = currentCell.OwningRow;
			if (owningRow != null && currentCell is DataGridViewComboBoxCell dataGridViewComboBoxCell && accountGridView.EditingControl is DataGridViewComboBoxEditingControl dataGridViewComboBoxEditingControl)
			{
				string text = dataGridViewComboBoxEditingControl.Text.Trim();
				bool suppressAccountGridSave = _suppressAccountGridSave;
				_suppressAccountGridSave = true;
				try
				{
					if (!dataGridViewComboBoxCell.Items.Contains(text))
					{
						dataGridViewComboBoxCell.Items.Add(text);
					}
					if (!dataGridViewComboBoxEditingControl.Items.Contains(text))
					{
						dataGridViewComboBoxEditingControl.Items.Add(text);
					}
					dataGridViewComboBoxEditingControl.EditingControlValueChanged = true;
					accountGridView.NotifyCurrentCellDirty(dirty: true);
					accountGridView.CommitEdit(DataGridViewDataErrorContexts.Commit);
					accountGridView.EndEdit(DataGridViewDataErrorContexts.Commit);
					dataGridViewComboBoxCell.Value = text;
				}
				finally
				{
					_suppressAccountGridSave = suppressAccountGridSave;
				}
				if (!suppressAccountGridSave)
				{
					SaveAccountSettingsFromRow(owningRow);
				}
				RemovePendingConstructedDeckText(owningRow);
				return;
			}
		}
		if (accountGridView.IsCurrentCellDirty)
		{
			accountGridView.CommitEdit(DataGridViewDataErrorContexts.Commit);
		}
		accountGridView.EndEdit(DataGridViewDataErrorContexts.Commit);
	}

	private void AccountGridView_EditingControlShowing(object? sender, DataGridViewEditingControlShowingEventArgs e)
	{
		if (!(e.Control is ComboBox comboBox))
		{
			return;
		}
		DataGridViewCell currentCell = accountGridView.CurrentCell;
		string text = currentCell?.OwningColumn?.Name ?? "";
		(Color, Color, Color) accountSelectorPalette = GetAccountSelectorPalette(text);
		comboBox.Tag = text;
		comboBox.BackColor = accountSelectorPalette.Item1;
		comboBox.ForeColor = accountSelectorPalette.Item2;
		comboBox.FlatStyle = FlatStyle.Flat;
		comboBox.DrawItem -= AccountSelectorComboBox_DrawItem;
		comboBox.DrawMode = DrawMode.OwnerDrawFixed;
		comboBox.ItemHeight = 26;
		comboBox.DrawItem += AccountSelectorComboBox_DrawItem;
		comboBox.DropDownClosed -= AccountConstructedDeckComboBox_DropDownClosed;
		comboBox.TextUpdate -= AccountConstructedDeckComboBox_UserValueChanged;
		comboBox.SelectionChangeCommitted -= AccountConstructedDeckComboBox_SelectionChangeCommitted;
		if (comboBox is EditableComboBoxEditingControl editableComboBoxEditingControl)
		{
			editableComboBoxEditingControl.BindDropDownCell(currentCell);
		}
		if (string.Equals(currentCell?.OwningColumn.Name, "ConstructedDeck", StringComparison.Ordinal))
		{
			comboBox.DropDownStyle = ComboBoxStyle.DropDown;
			comboBox.DropDownClosed += AccountConstructedDeckComboBox_DropDownClosed;
			comboBox.TextUpdate += AccountConstructedDeckComboBox_UserValueChanged;
			comboBox.SelectionChangeCommitted += AccountConstructedDeckComboBox_SelectionChangeCommitted;
			if (currentCell == null || currentCell.RowIndex < 0)
			{
				return;
			}
			int rowIndex = currentCell.RowIndex;
			if (rowIndex >= accountGridView.Rows.Count)
			{
				return;
			}
			DataGridViewRow row = accountGridView.Rows[rowIndex];
			if (comboBox is EditableComboBoxEditingControl editableComboBoxEditingControl2)
			{
				string accountId = row.Cells["Id"].Value?.ToString();
				if (accountId != null && accountId.Length > 0)
				{
					editableComboBoxEditingControl2.ShouldRefreshDropDown = () => accountGridView.CurrentCell == currentCell && !currentCell.ReadOnly && IsClientRunning(accountId);
					editableComboBoxEditingControl2.RefreshDropDownAsync = () => RefreshConstructedDecksForRowAsync(row, showPrompt: false);
				}
			}
			UpdateActiveConstructedDeckEditingComboBox(row, string.IsNullOrWhiteSpace(comboBox.Text) ? GetCurrentConstructedDeckCellText(row) : comboBox.Text.Trim());
		}
		else
		{
			comboBox.DropDownStyle = ComboBoxStyle.DropDownList;
		}
	}

	private void AccountConstructedDeckComboBox_UserValueChanged(object? sender, EventArgs e)
	{
		if (!(sender is ComboBox comboBox))
		{
			return;
		}
		DataGridViewCell currentCell = accountGridView.CurrentCell;
		if (currentCell == null || !string.Equals(currentCell.OwningColumn?.Name, "ConstructedDeck", StringComparison.Ordinal))
		{
			return;
		}
		DataGridViewRow owningRow = currentCell.OwningRow;
		if (owningRow != null)
		{
			string text = owningRow.Cells["Id"].Value?.ToString();
			if (text != null && text.Length > 0)
			{
				_pendingConstructedDeckTextsByAccountId[text] = comboBox.Text.Trim();
			}
		}
	}

	private void AccountConstructedDeckComboBox_SelectionChangeCommitted(object? sender, EventArgs e)
	{
		if (!(sender is ComboBox comboBox))
		{
			return;
		}
		DataGridViewCell currentCell = accountGridView.CurrentCell;
		if (currentCell == null || !string.Equals(currentCell.OwningColumn?.Name, "ConstructedDeck", StringComparison.Ordinal))
		{
			return;
		}
		DataGridViewRow owningRow = currentCell.OwningRow;
		if (owningRow != null)
		{
			string text = owningRow.Cells["Id"].Value?.ToString();
			if (text != null && text.Length > 0)
			{
				string value = comboBox.SelectedItem?.ToString()?.Trim() ?? comboBox.Text.Trim();
				_pendingConstructedDeckTextsByAccountId[text] = value;
				QueuePendingConstructedDeckSelectionCommit(text);
			}
		}
	}

	private void RemovePendingConstructedDeckText(DataGridViewRow row)
	{
		string text = row.Cells["Id"].Value?.ToString();
		if (text != null && text.Length > 0)
		{
			_pendingConstructedDeckTextsByAccountId.Remove(text);
		}
	}

	private bool ApplyPendingConstructedDeckText(DataGridViewRow row)
	{
		string text = row.Cells["Id"].Value?.ToString();
		if (text == null || text.Length <= 0 || !_pendingConstructedDeckTextsByAccountId.Remove(text, out string value) || !(row.Cells["ConstructedDeck"] is DataGridViewComboBoxCell dataGridViewComboBoxCell))
		{
			return false;
		}
		if (!dataGridViewComboBoxCell.Items.Contains(value))
		{
			dataGridViewComboBoxCell.Items.Add(value);
		}
		bool suppressAccountGridSave = _suppressAccountGridSave;
		_suppressAccountGridSave = true;
		try
		{
			dataGridViewComboBoxCell.Value = value;
		}
		finally
		{
			_suppressAccountGridSave = suppressAccountGridSave;
		}
		return true;
	}

	private void AccountGridView_CellValidating(object? sender, DataGridViewCellValidatingEventArgs e)
	{
		if (e.RowIndex >= 0 && e.ColumnIndex >= 0 && string.Equals(accountGridView.Columns[e.ColumnIndex].Name, "ConstructedDeck", StringComparison.Ordinal) && accountGridView.Rows[e.RowIndex].Cells[e.ColumnIndex] is DataGridViewComboBoxCell dataGridViewComboBoxCell)
		{
			string text = e.FormattedValue?.ToString()?.Trim() ?? "";
			if (!dataGridViewComboBoxCell.Items.Contains(text))
			{
				dataGridViewComboBoxCell.Items.Add(text);
			}
		}
	}

	private void AccountGridView_MouseDown(object? sender, MouseEventArgs e)
	{
		DataGridView.HitTestInfo hitTestInfo = accountGridView.HitTest(e.X, e.Y);
		if (e.Button == MouseButtons.Right)
		{
			if (hitTestInfo.RowIndex >= 0 && hitTestInfo.RowIndex < accountGridView.Rows.Count)
			{
				CommitAccountGridEdits();
				DataGridViewRow dataGridViewRow = accountGridView.Rows[hitTestInfo.RowIndex];
				accountGridView.ClearSelection();
				dataGridViewRow.Selected = true;
				accountGridView.CurrentCell = dataGridViewRow.Cells["Account"];
				ConfigureAccountRowContextMenu(hitTestInfo.RowIndex);
				accountRowContextMenu.Show(accountGridView, e.Location);
			}
		}
		else if (hitTestInfo.Type == DataGridViewHitTestType.None)
		{
			CommitAndReleaseAccountGridEdit();
		}
	}

	private void ConfigureAccountRowContextMenu(int rowIndex)
	{
		bool placeRestrictedAccountsAtBottom = LoadSettings().PlaceRestrictedAccountsAtBottom;
		accountRestrictedTopMenuItem.Checked = !placeRestrictedAccountsAtBottom;
		accountRestrictedBottomMenuItem.Checked = placeRestrictedAccountsAtBottom;
		int num = accountGridView.Rows.Count - 1;
		accountFocusMenuItem.Tag = ((rowIndex < 0 || rowIndex > num) ? null : accountGridView.Rows[rowIndex].Cells["Id"].Value?.ToString());
		accountFocusMenuItem.Enabled = accountFocusMenuItem.Tag is string accountId && TryGetManagedGameWindow(accountId, out var _);
		accountFocusMenuItem.ToolTipText = (accountFocusMenuItem.Enabled ? "将此账号的炉石窗口切换到前台" : "此账号尚未打开炉石窗口");
		accountStopAfterOneGameMenuItem.Tag = accountFocusMenuItem.Tag;
		_importDeckMenuItem.Tag = accountFocusMenuItem.Tag;
		_importDeckMenuItem.Enabled = _importDeckMenuItem.Tag is string id && !HasPendingDeckImport(id);
		accountStopAfterOneGameMenuItem.Checked = accountStopAfterOneGameMenuItem.Tag is string accountId2 && HasOneGameStopRequest(accountId2);
		accountStopAfterOneGameMenuItem.Enabled = accountStopAfterOneGameMenuItem.Tag is string;
		accountStopAfterOneGameMenuItem.ToolTipText = (accountStopAfterOneGameMenuItem.Checked ? "已设置；再次点击取消。完成本局后停止脚本并关闭自动，保留炉石窗口。" : "当前局或下一局结束后停止脚本并关闭自动；尚未运行时立即启动。");
		accountMoveTopMenuItem.Enabled = rowIndex > 0;
		accountMoveUpMenuItem.Enabled = rowIndex > 0;
		accountMoveDownMenuItem.Enabled = rowIndex >= 0 && rowIndex < num;
		accountDeleteMenuItem.Enabled = rowIndex >= 0 && rowIndex <= num;
	}

	private void SetRestrictedAccountPlacement(bool atBottom)
	{
		CommitAccountGridEdits();
		SaveSettings(LoadSettings() with
		{
			PlaceRestrictedAccountsAtBottom = atBottom
		});
		RefreshAccountUi();
		AppendLog(atBottom ? "封禁账号已设为置底，设置已保存。" : "封禁账号已设为置顶，设置已保存。");
	}

	private void AccountMoveTopMenuItem_Click(object? sender, EventArgs e)
	{
		MoveSelectedAccountRow(AccountRowMove.Top);
	}

	private void AccountMoveUpMenuItem_Click(object? sender, EventArgs e)
	{
		MoveSelectedAccountRow(AccountRowMove.Up);
	}

	private void AccountMoveDownMenuItem_Click(object? sender, EventArgs e)
	{
		MoveSelectedAccountRow(AccountRowMove.Down);
	}

	private void MoveSelectedAccountRow(AccountRowMove move)
	{
		CommitAccountGridEdits();
		string accountId = GetSelectedGridAccountId();
		if (string.IsNullOrWhiteSpace(accountId))
		{
			return;
		}
		List<string> list = (from DataGridViewRow row in accountGridView.Rows
			where !row.IsNewRow
			select row.Cells["Id"].Value?.ToString() into id
			where !string.IsNullOrWhiteSpace(id)
			select (id)).ToList();
		int num = list.FindIndex((string id) => string.Equals(id, accountId, StringComparison.Ordinal));
		if (num < 0)
		{
			return;
		}
		int num2 = move switch
		{
			AccountRowMove.Top => 0, 
			AccountRowMove.Up => Math.Max(0, num - 1), 
			AccountRowMove.Down => Math.Min(list.Count - 1, num + 1), 
			_ => num, 
		};
		if (num2 != num)
		{
			list.RemoveAt(num);
			list.Insert(num2, accountId);
			if (LoginCredentialStore.ReorderAccounts(list))
			{
				_scheduleSortOrder = SortOrder.None;
				RefreshAccountUi(accountId);
				QueueStudioWindowLayout();
				string value = move switch
				{
					AccountRowMove.Top => "置顶", 
					AccountRowMove.Up => "上移", 
					AccountRowMove.Down => "下移", 
					_ => "调整", 
				};
				string account = LoginCredentialStore.LoadById(accountId)?.Account ?? accountId;
				AppendLog($"[{DateTime.Now:HH:mm:ss}] 已将账号 {EmailLoginInput.GetLogAccountLabel(account)} {value}，账号顺序已保存。");
			}
		}
	}

	private void AttachAccountGridCommitHandlers(Control parent)
	{
		foreach (Control control in parent.Controls)
		{
			if ((control is Panel || control is Label) ? true : false)
			{
				control.MouseDown += (object? _, MouseEventArgs _) =>
				{
					CommitAndReleaseAccountGridEdit();
				};
			}
			AttachAccountGridCommitHandlers(control);
		}
	}

	private void CommitAndReleaseAccountGridEdit()
	{
		DataGridViewCell currentCell = default;
		int num;
		if (!accountGridView.IsDisposed)
		{
			currentCell = accountGridView.CurrentCell;
			num = ((currentCell == null) ? 1 : 0);
		}
		else
		{
			num = 1;
		}
		bool flag = (byte)num != 0;
		if (!flag)
		{
			bool flag2;
			switch (currentCell.OwningColumn?.Name)
			{
			case "Note":
			case "ScheduleRange":
			case "ConstructedDeck":
				flag2 = true;
				break;
			default:
				flag2 = false;
				break;
			}
			flag = !flag2;
		}
		if (!flag)
		{
			CommitAccountGridEdits();
			accountGridView.CurrentCell = null;
			accountGridView.ClearSelection();
		}
	}

	private void AccountSelectorComboBox_DrawItem(object? sender, DrawItemEventArgs e)
	{
		if (!(sender is ComboBox { Tag: var tag } comboBox))
		{
			return;
		}
		string text = tag?.ToString() ?? "";
		(Color, Color, Color) accountSelectorPalette = GetAccountSelectorPalette(text);
		Color color;
		if ((e.State & DrawItemState.Selected) == 0)
		{
			(color, _, _) = accountSelectorPalette;
		}
		else
		{
			color = accountSelectorPalette.Item3;
		}
		using SolidBrush brush = new SolidBrush(color);
		e.Graphics.FillRectangle(brush, e.Bounds);
		string text2 = ((e.Index >= 0 && e.Index < comboBox.Items.Count) ? comboBox.GetItemText(comboBox.Items[e.Index]) : comboBox.Text) ?? "";
		using Font font = ((string.Equals(text, "AccountStrategy", StringComparison.Ordinal) && text2.Contains("AI", StringComparison.OrdinalIgnoreCase)) ? new Font(comboBox.Font, FontStyle.Bold) : null);
		Rectangle bounds = new Rectangle(e.Bounds.Left + 8, e.Bounds.Top, Math.Max(1, e.Bounds.Width - 12), e.Bounds.Height);
		TextRenderer.DrawText(e.Graphics, text2, font ?? comboBox.Font, bounds, accountSelectorPalette.Item2, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter);
		e.DrawFocusRectangle();
	}

	private static (Color BackColor, Color ForeColor, Color SelectionBackColor) GetAccountSelectorPalette(string columnName)
	{
		return columnName switch
		{
			"RunMode" => (BackColor: RunModeSelectorBackColor, ForeColor: RunModeSelectorTextColor, SelectionBackColor: RunModeSelectorSelectionColor), 
			"ConstructedDeck" => (BackColor: DeckSelectorBackColor, ForeColor: DeckSelectorTextColor, SelectionBackColor: DeckSelectorSelectionColor), 
			"AccountStrategy" => (BackColor: StrategySelectorBackColor, ForeColor: StrategySelectorTextColor, SelectionBackColor: StrategySelectorSelectionColor), 
			_ => (BackColor: InputColor, ForeColor: PrimaryTextColor, SelectionBackColor: Color.FromArgb(232, 241, 255)), 
		};
	}

	private void AccountGridView_CellFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
	{
		if (e.RowIndex < 0 || e.ColumnIndex < 0)
		{
			return;
		}
		string name = accountGridView.Columns[e.ColumnIndex].Name;
		DataGridViewCellStyle cellStyle = e.CellStyle;
		if (cellStyle == null)
		{
			return;
		}
		if (string.Equals(name, "Account", StringComparison.Ordinal))
		{
			string text = accountGridView.Rows[e.RowIndex].Cells["Id"].Value?.ToString();
			if (!string.IsNullOrWhiteSpace(text) && _accountCache.TryGetValue(text, out LoginCredential value) && GameAccountRestrictionClassifier.IsRestrictedState(value.GameAccountRestrictionState))
			{
				Color selectionForeColor = (cellStyle.ForeColor = Color.FromArgb(190, 18, 60));
				cellStyle.SelectionForeColor = selectionForeColor;
			}
		}
		else if (string.Equals(name, "AccountStrategy", StringComparison.Ordinal))
		{
			object? value2 = e.Value;
			cellStyle.Font = ((value2 != null && value2.ToString()?.Contains("AI", StringComparison.OrdinalIgnoreCase) == true) ? AccountStrategyAiFont : accountGridView.Columns[e.ColumnIndex].DefaultCellStyle.Font);
		}
	}

	private void AccountConstructedDeckComboBox_DropDownClosed(object? sender, EventArgs e)
	{
		if (!(sender is ComboBox))
		{
			return;
		}
		int? num = accountGridView.CurrentCell?.RowIndex;
		if (!num.HasValue)
		{
			return;
		}
		int valueOrDefault = num.GetValueOrDefault();
		if (valueOrDefault >= 0 && valueOrDefault < accountGridView.Rows.Count && string.Equals(accountGridView.CurrentCell.OwningColumn?.Name, "ConstructedDeck", StringComparison.Ordinal))
		{
			string text = accountGridView.Rows[valueOrDefault].Cells["Id"].Value?.ToString();
			if (text != null && text.Length > 0 && _pendingConstructedDeckTextsByAccountId.ContainsKey(text))
			{
				QueuePendingConstructedDeckSelectionCommit(text);
			}
		}
	}

	private void QueuePendingConstructedDeckSelectionCommit(string accountId)
	{
		if (IsDisposed || !IsHandleCreated)
		{
			return;
		}
		BeginInvoke(() =>
		{
			if (!(accountGridView.EditingControl is ComboBox { DroppedDown: not false }))
			{
				CommitPendingConstructedDeckSelection(accountId);
			}
		});
	}

	private void CommitPendingConstructedDeckSelection(string accountId)
	{
		if (IsDisposed || !_pendingConstructedDeckTextsByAccountId.TryGetValue(accountId, out string value))
		{
			return;
		}
		DataGridViewRow dataGridViewRow = accountGridView.Rows.Cast<DataGridViewRow>().FirstOrDefault((DataGridViewRow candidate) => string.Equals(candidate.Cells["Id"].Value?.ToString(), accountId, StringComparison.Ordinal));
		if (dataGridViewRow == null)
		{
			_pendingConstructedDeckTextsByAccountId.Remove(accountId);
		}
		else if (accountGridView.CurrentCell?.RowIndex == dataGridViewRow.Index && string.Equals(accountGridView.CurrentCell.OwningColumn?.Name, "ConstructedDeck", StringComparison.Ordinal) && accountGridView.EditingControl is DataGridViewComboBoxEditingControl dataGridViewComboBoxEditingControl)
		{
			if (!dataGridViewComboBoxEditingControl.Items.Contains(value))
			{
				dataGridViewComboBoxEditingControl.Items.Add(value);
			}
			dataGridViewComboBoxEditingControl.Text = value;
			CommitAccountGridEdits();
		}
		else if (ApplyPendingConstructedDeckText(dataGridViewRow))
		{
			SaveAccountSettingsFromRow(dataGridViewRow);
		}
	}

	private void AccountGridView_CurrentCellDirtyStateChanged(object? sender, EventArgs e)
	{
		if (accountGridView.IsCurrentCellDirty && (IsImmediateAccountSettingsColumn(accountGridView.CurrentCell?.OwningColumn.Name) || string.Equals(accountGridView.CurrentCell?.OwningColumn.Name, "Selected", StringComparison.Ordinal)))
		{
			accountGridView.CommitEdit(DataGridViewDataErrorContexts.Commit);
		}
	}

	private void AccountGridView_CellValueChanged(object? sender, DataGridViewCellEventArgs e)
	{
		string text = ((e.ColumnIndex >= 0) ? accountGridView.Columns[e.ColumnIndex].Name : "");
		if (_suppressAccountGridSave || e.RowIndex < 0 || (text != "Selected" && !IsAccountSettingsColumn(text)))
		{
			return;
		}
		if (text == "Selected")
		{
			UpdateAccountSelectionHeader();
			return;
		}
		if (text == "ConstructedDeck")
		{
			string text2 = accountGridView.Rows[e.RowIndex].Cells["Id"].Value?.ToString();
			if (text2 != null && text2.Length > 0 && _pendingConstructedDeckTextsByAccountId.ContainsKey(text2) && accountGridView.CurrentCell?.RowIndex == e.RowIndex)
			{
				return;
			}
		}
		if (!AcceptAccountFeatureSelection(accountGridView.Rows[e.RowIndex], text))
		{
			return;
		}
		if (text == "ScheduleRange")
		{
			SyncScheduleCellsFromRange(accountGridView.Rows[e.RowIndex]);
		}
		SaveAccountSettingsFromRow(accountGridView.Rows[e.RowIndex]);
		if (!(text == "RunMode"))
		{
			return;
		}
		string text3 = accountGridView.Rows[e.RowIndex].Cells["Id"].Value?.ToString();
		LoginCredential loginCredential = (string.IsNullOrWhiteSpace(text3) ? null : LoginCredentialStore.LoadById(text3));
		if (loginCredential == null)
		{
			return;
		}
		_suppressAccountGridSave = true;
		try
		{
			ConfigureAccountModeCells(accountGridView.Rows[e.RowIndex], loginCredential);
		}
		finally
		{
			_suppressAccountGridSave = false;
		}
	}

	private bool AcceptAccountFeatureSelection(DataGridViewRow row, string columnName)
	{
		string text = null;
		if (columnName == "RunMode" && string.Equals(row.Cells["RunMode"].Value?.ToString(), "地下竞技场", StringComparison.Ordinal) && !CanUseUndergroundArena)
		{
			text = "地下竞技场全自动化模式";
		}
		else if (columnName == "AccountStrategy" && !CanUseConstructedStrategy(ParseConstructedStrategyName(row.Cells["AccountStrategy"].Value?.ToString())))
		{
			text = FormatConstructedStrategyLabel(ParseConstructedStrategyName(row.Cells["AccountStrategy"].Value?.ToString())) + " 策略";
		}
		if (text == null)
		{
			return true;
		}
		string text2 = row.Cells["Id"].Value?.ToString();
		LoginCredential loginCredential = (string.IsNullOrWhiteSpace(text2) ? null : LoginCredentialStore.LoadById(text2));
		_suppressAccountGridSave = true;
		try
		{
			if (columnName == "RunMode")
			{
				row.Cells["RunMode"].Value = ((loginCredential == null) ? "酒馆战棋" : GetAccountRunModeLabel(loginCredential));
			}
			else
			{
				row.Cells["AccountStrategy"].Value = ((loginCredential == null) ? "传统基础" : GetAccountStrategyLabel(loginCredential));
			}
		}
		finally
		{
			_suppressAccountGridSave = false;
		}
		MessageBox.Show(this, "当前会话未启用“" + text + "”功能。", "功能未启用", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
		return false;
	}

	private void AccountGridView_CellEnter(object? sender, DataGridViewCellEventArgs e)
	{
		if (!_suppressAccountGridSave && e.RowIndex >= 0)
		{
			string text = accountGridView.Rows[e.RowIndex].Cells["Id"].Value?.ToString();
			if (!string.IsNullOrWhiteSpace(text) && LoginCredentialStore.SelectAccount(text))
			{
				newcomerTutorialCheckBox.Checked = LoadSettings().NewcomerTutorialEnabled;
				newcomerTutorialCheckBox.Enabled = true;
			}
		}
	}

	private void AccountGridView_CellEndEdit(object? sender, DataGridViewCellEventArgs e)
	{
		if (_suppressAccountGridSave || e.RowIndex < 0)
		{
			return;
		}
		string name = accountGridView.Columns[e.ColumnIndex].Name;
		if (IsAccountSettingsColumn(name))
		{
			DataGridViewRow row = accountGridView.Rows[e.RowIndex];
			if (name == "ConstructedDeck")
			{
				ApplyPendingConstructedDeckText(row);
			}
			SaveAccountSettingsFromRow(row);
		}
	}

	private static bool IsAccountSettingsColumn(string? columnName)
	{
		switch (columnName)
		{
		case "AutoRun":
		case "EndTime":
		case "RunMode":
		case "AccountExpiry":
		case "ScheduleRange":
		case "AccountStrategy":
		case "ConstructedDeck":
		case "HearthstonePath":
		case "StartTime":
		case "Note":
		case "NewcomerTutorial":
			return true;
		default:
			return false;
		}
	}

	private static bool IsImmediateAccountSettingsColumn(string? columnName)
	{
		switch (columnName)
		{
		case "AutoRun":
		case "RunMode":
		case "AccountStrategy":
		case "NewcomerTutorial":
			return true;
		default:
			return false;
		}
	}

	private void AccountGridView_ColumnHeaderMouseClick(object? sender, DataGridViewCellMouseEventArgs e)
	{
		if (e.ColumnIndex < 0)
		{
			return;
		}
		string name = accountGridView.Columns[e.ColumnIndex].Name;
		if (name == "ScheduleRange")
		{
			CommitAccountGridEdits();
			_scheduleSortOrder = ((_scheduleSortOrder != SortOrder.Ascending) ? SortOrder.Ascending : SortOrder.Descending);
			RefreshAccountUi(GetSelectedAccount()?.Id);
			accountGridView.InvalidateColumn(e.ColumnIndex);
		}
		else if (!(name != "Selected"))
		{
			CommitAccountGridEdits();
			DataGridViewRow[] array = (from DataGridViewRow row in accountGridView.Rows
				where !row.IsNewRow
				select row).ToArray();
			bool flag = array.Any((DataGridViewRow row) =>
			{
				object value = row.Cells["Selected"].Value;
				return !(value is bool) || !(bool)value;
			});
			DataGridViewRow[] array2 = array;
			for (int num = 0; num < array2.Length; num++)
			{
				array2[num].Cells["Selected"].Value = flag;
			}
			UpdateAccountSelectionHeader();
			accountGridView.Invalidate();
		}
	}

	private void AccountGridView_CellPainting(object? sender, DataGridViewCellPaintingEventArgs e)
	{
		if (e.RowIndex == -1 && e.ColumnIndex >= 0 && accountGridView.Columns[e.ColumnIndex].Name == "ScheduleRange" && _scheduleSortOrder != SortOrder.None)
		{
			e.Paint(e.ClipBounds, DataGridViewPaintParts.All);
			if (e.Graphics != null)
			{
				int num = e.CellBounds.Right - 15;
				int num2 = e.CellBounds.Top + e.CellBounds.Height / 2;
				using Pen pen = new Pen(AccentColor, 2f)
				{
					StartCap = LineCap.Round,
					EndCap = LineCap.Round
				};
				e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
				if (_scheduleSortOrder == SortOrder.Ascending)
				{
					e.Graphics.DrawLines(pen, new Point[3]
					{
						new Point(num - 4, num2 + 2),
						new Point(num, num2 - 2),
						new Point(num + 4, num2 + 2)
					});
				}
				else
				{
					e.Graphics.DrawLines(pen, new Point[3]
					{
						new Point(num - 4, num2 - 2),
						new Point(num, num2 + 2),
						new Point(num + 4, num2 - 2)
					});
				}
			}
			e.Handled = true;
		}
		else
		{
			if (e.RowIndex < 0 || e.ColumnIndex < 0)
			{
				return;
			}
			string name = accountGridView.Columns[e.ColumnIndex].Name;
			if (name == "AccountResources")
			{
				PaintAccountResourcesCell(e);
			}
			else if (name == "AccountRanks")
			{
				PaintAccountRanksCell(e);
			}
			else
			{
				if (!IsRoundedButtonColumn(name))
				{
					return;
				}
				e.Handled = true;
				e.PaintBackground(e.ClipBounds, cellsPaintSelectionBackground: false);
				DataGridViewRow dataGridViewRow = accountGridView.Rows[e.RowIndex];
				string accountId = dataGridViewRow.Cells["Id"].Value?.ToString() ?? "";
				Rectangle bounds = Rectangle.Inflate(e.CellBounds, -6, -5);
				if (bounds.Width <= 4 || bounds.Height <= 4)
				{
					return;
				}
				Graphics graphics = e.Graphics;
				if (graphics == null)
				{
					return;
				}
				string roundedButtonText = GetRoundedButtonText(dataGridViewRow, name, accountId);
				Color roundedButtonBackColor = GetRoundedButtonBackColor(name, accountId);
				using SolidBrush brush = new SolidBrush(roundedButtonBackColor);
				using Pen pen2 = new Pen(ControlPaint.Dark(roundedButtonBackColor, 0.08f));
				using GraphicsPath path = CreateRoundedRectanglePath(bounds, 6);
				using Font font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold);
				graphics.SmoothingMode = SmoothingMode.AntiAlias;
				graphics.FillPath(brush, path);
				graphics.DrawPath(pen2, path);
				TextRenderer.DrawText(graphics, roundedButtonText, font, bounds, (roundedButtonBackColor.ToArgb() == PrimaryButtonColor.ToArgb()) ? PrimaryButtonTextColor : Color.White, TextFormatFlags.EndEllipsis | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
			}
		}
	}

	private void PaintAccountResourcesCell(DataGridViewCellPaintingEventArgs e)
	{
		e.Handled = true;
		e.Paint(e.ClipBounds, DataGridViewPaintParts.Background | DataGridViewPaintParts.Border);
		if (e.Graphics == null)
		{
			return;
		}
		AccountProgressSummary accountProgressSummary = accountGridView.Rows[e.RowIndex].Cells[e.ColumnIndex].Tag as AccountProgressSummary;
		(string, Color)[] source = new (string, Color)[4]
		{
			(((object)accountProgressSummary == null) ? "--级" : $"{Math.Max(0, accountProgressSummary.CurrentLevel)}级", Color.FromArgb(132, 78, 188)),
			(((object)accountProgressSummary == null) ? "/--金" : $"/{Math.Max(0L, accountProgressSummary.Gold)}金", Color.FromArgb(190, 137, 15)),
			(((object)accountProgressSummary != null && accountProgressSummary.DustAvailable) ? $"/{Math.Max(0L, accountProgressSummary.TotalDust)}粉" : "/--粉", Color.FromArgb(218, 83, 151)),
			(((object)accountProgressSummary != null && accountProgressSummary.ArenaTicketsAvailable) ? $"/{Math.Max(0L, accountProgressSummary.ArenaTickets)}票" : "/--票", Color.FromArgb(8, 145, 178))
		};
		Font font = new Font("Microsoft YaHei UI", 8.75f, FontStyle.Bold);
		try
		{
			TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;
			int[] array = source.Select(((string Text, Color Color) part) => TextRenderer.MeasureText(e.Graphics, part.Text, font, Size.Empty, flags).Width).ToArray();
			int num = array.Sum();
			int num2 = e.CellBounds.Left + Math.Max(4, (e.CellBounds.Width - num) / 2);
			foreach (var item3 in source.Select(((string Text, Color Color) part, int index) => (part: part, index: index)))
			{
				(string, Color) item = item3.part;
				int item2 = item3.index;
				Rectangle bounds = new Rectangle(num2, e.CellBounds.Top, Math.Max(1, array[item2]), e.CellBounds.Height);
				TextRenderer.DrawText(e.Graphics, item.Item1, font, bounds, item.Item2, flags);
				num2 += array[item2];
			}
		}
		finally
		{
			if (font != null)
			{
				((IDisposable)font).Dispose();
			}
		}
	}

	private static bool IsRoundedButtonColumn(string columnName)
	{
		switch (columnName)
		{
		case "ScriptToggle":
		case "ClientToggle":
		case "RefreshToken":
			return true;
		default:
			return false;
		}
	}

	private string GetRoundedButtonText(DataGridViewRow row, string columnName, string accountId)
	{
		if (!(columnName == "ScriptToggle"))
		{
			if (columnName == "ClientToggle")
			{
				string result;
				if (_concurrencyQueue.ContainsKey(accountId))
				{
					result = "取消等待";
				}
				else if (HasPendingAccountRecovery(accountId))
				{
					result = "取消恢复";
				}
				else
				{
					result = (IsClientRunning(accountId) ? "关炉石" : "开炉石");
				}
				return result;
			}
			return row.Cells[columnName].Value?.ToString() ?? accountGridView.Columns[columnName].HeaderText;
		}
		string result2;
		if (_concurrencyQueue.ContainsKey(accountId))
		{
			result2 = "取消等待";
		}
		else if (HasPendingAccountRecovery(accountId))
		{
			result2 = "取消恢复";
		}
		else
		{
			result2 = (IsBotRunning(accountId) ? "关脚本" : "开脚本");
		}
		return result2;
	}

	private Color GetRoundedButtonBackColor(string columnName, string accountId)
	{
		return columnName switch
		{
			"ScriptToggle" => (HasPendingAccountRecovery(accountId) || IsBotRunning(accountId)) ? DangerButtonColor : SuccessButtonColor, 
			"ClientToggle" => (HasPendingAccountRecovery(accountId) || IsClientRunning(accountId)) ? DangerButtonColor : PrimaryButtonColor, 
			"RefreshToken" => TealButtonColor, 
			_ => SecondaryButtonColor, 
		};
	}

	private static GraphicsPath CreateRoundedRectanglePath(Rectangle bounds, int radius)
	{
		GraphicsPath graphicsPath = new GraphicsPath();
		int num = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
		if (num <= 0)
		{
			graphicsPath.AddRectangle(bounds);
			return graphicsPath;
		}
		Rectangle rect = new Rectangle(bounds.Location, new Size(num, num));
		graphicsPath.AddArc(rect, 180f, 90f);
		rect.X = bounds.Right - num;
		graphicsPath.AddArc(rect, 270f, 90f);
		rect.Y = bounds.Bottom - num;
		graphicsPath.AddArc(rect, 0f, 90f);
		rect.X = bounds.Left;
		graphicsPath.AddArc(rect, 90f, 90f);
		graphicsPath.CloseFigure();
		return graphicsPath;
	}

	private void AccountGridView_DataError(object? sender, DataGridViewDataErrorEventArgs e)
	{
		e.Cancel = true;
	}

	private async void AccountGridView_CellContentClick(object? sender, DataGridViewCellEventArgs e)
	{
		if (e.RowIndex < 0 || e.ColumnIndex < 0)
		{
			return;
		}
		CommitAccountGridEdits();
		string name = accountGridView.Columns[e.ColumnIndex].Name;
		bool flag;
		switch (name)
		{
		case "ScriptToggle":
		case "ClientToggle":
		case "RefreshToken":
			flag = true;
			break;
		default:
			flag = false;
			break;
		}
		if (!flag)
		{
			return;
		}
		SaveAccountSettingsFromRow(accountGridView.Rows[e.RowIndex]);
		string text = accountGridView.Rows[e.RowIndex].Cells["Id"].Value?.ToString();
		LoginCredential account = (string.IsNullOrWhiteSpace(text) ? null : LoginCredentialStore.LoadById(text));
		if (account == null)
		{
			return;
		}
		if (name == "ScriptToggle")
		{
			accountGridView.Enabled = false;
			try
			{
				LoginCredentialStore.SelectAccount(account.Id);
				if (_concurrencyQueue.ContainsKey(account.Id) || IsBotRunning(account.Id) || HasPendingAccountRecovery(account.Id))
				{
					SetAccountRowStatus(account.Id, "正在停止脚本...");
					await StopAccountManuallyAsync(account, closeClient: false);
					AppendLog($"[{DateTime.Now:HH:mm:ss}] 已停止 {GetLogAccount(account)} 的自动化脚本并取消“自动”，客户端保持运行。");
				}
				else
				{
					account = PrepareManualScriptStart(account);
					RefreshAccountUi(account.Id);
					SetAccountRowStatus(account.Id, "正在启动脚本...");
					await StartAccountAsync(account, startBot: true, "账号列表启动");
				}
			}
			finally
			{
				accountGridView.Enabled = true;
				RefreshAccountUi(account.Id);
				await RefreshStatusAsync();
			}
		}
		else if (name == "ClientToggle")
		{
			accountGridView.Enabled = false;
			try
			{
				LoginCredentialStore.SelectAccount(account.Id);
				if (_concurrencyQueue.ContainsKey(account.Id) || IsClientRunning(account.Id) || HasPendingAccountRecovery(account.Id))
				{
					SetAccountRowStatus(account.Id, "正在关闭炉石...");
					await StopAccountManuallyAsync(account, closeClient: true);
				}
				else
				{
					RefreshAccountUi(account.Id);
					SetAccountRowStatus(account.Id, "正在启动客户端...");
					await StartAccountAsync(account, startBot: false, "账号列表只启动客户端");
				}
			}
			finally
			{
				accountGridView.Enabled = true;
				RefreshAccountUi(account.Id);
				await RefreshStatusAsync();
			}
		}
		else
		{
			SetAccountRowStatus(account.Id, "正在网页登录...");
			await OpenWebLoginForAccountAsync(account);
		}
	}

	private void ImportTokensButton_Click(object? sender, EventArgs e)
	{
		string text = ShowTokenBatchImportDialog();
		if (text == null)
		{
			return;
		}
		if (AccountConsoleBackupCodec.IsJson(text))
		{
			ImportAccountConsoleJson(text);
			return;
		}
		int num = 0;
		List<string> list = new List<string>();
		Dictionary<string, LoginCredential> dictionary = LoginCredentialStore.LoadAll().ToDictionary((LoginCredential loginCredential) => BuildAccountRegionKey(loginCredential.Account, loginCredential.Region), (LoginCredential result) => result, StringComparer.OrdinalIgnoreCase);
		string[] array = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
		for (int num2 = 0; num2 < array.Length; num2++)
		{
			string text2 = array[num2].Trim();
			if (string.IsNullOrWhiteSpace(text2))
			{
				continue;
			}
			if (!TokenAccountConfigLineCodec.TryParse(text2, out TokenAccountConfigLine configuration, out string error))
			{
				list.Add($"第 {num2 + 1} 行：{error}");
				continue;
			}
			string account = configuration.Account;
			string token = configuration.Token;
			string tokenOwnerKey = LoginCredentialStore.GetTokenOwnerKey(token);
			if (string.IsNullOrWhiteSpace(account) || string.IsNullOrWhiteSpace(tokenOwnerKey))
			{
				list.Add($"第 {num2 + 1} 行格式无效");
				continue;
			}
			string region = (configuration.HasRegion ? LoginCredentialStore.ResolveRegion(configuration.Region, token) : LoginCredentialStore.InferRegion(token));
			string key = BuildAccountRegionKey(account, region);
			try
			{
				if (dictionary.TryGetValue(key, out var value))
				{
					TokenUpdateResult tokenUpdateResult = LoginCredentialStore.TryUpdateToken(value.Id, token);
					if (tokenUpdateResult != TokenUpdateResult.Updated)
					{
						list.Add($"第 {num2 + 1} 行：{BuildTokenImportError(tokenUpdateResult)}");
						continue;
					}
					dictionary[key] = SaveImportedAccountConfiguration(value, configuration, tokenAlreadySaved: true);
					goto IL_022c;
				}
				LoginCredential value2 = SaveImportedAccountConfiguration(null, configuration, tokenAlreadySaved: false);
				dictionary[key] = value2;
				goto IL_022c;
				IL_022c:
				num++;
			}
			catch (Exception ex)
			{
				list.Add($"第 {num2 + 1} 行导入失败：{ex.Message}");
			}
		}
		RefreshAccountUi();
		AppendLog($"[{DateTime.Now:HH:mm:ss}] 批量 Token 导入完成：成功 {num} 行，跳过 {list.Count} 行。Token 内容未写入日志。");
		string value3 = ((list.Count == 0) ? "所有有效账号均已导入并使用 Windows DPAPI 加密保存。" : (string.Join(Environment.NewLine, list.Take(8)) + ((list.Count > 8) ? $"{Environment.NewLine}另有 {list.Count - 8} 行未显示。" : "")));
		MessageBox.Show(this, $"成功导入：{num} 行\n跳过：{list.Count} 行\n\n{value3}", "Token 批量导入结果", MessageBoxButtons.OK, (list.Count == 0) ? MessageBoxIcon.Asterisk : MessageBoxIcon.Exclamation);
	}

	private void ViewTokensButton_Click(object? sender, EventArgs e)
	{
		TokenAccountConfigLine[] accounts = (from account in LoginCredentialStore.LoadAll()
			where account.HasToken
			select new TokenAccountConfigLine
			{
				Account = account.Account,
				Token = account.Token,
				HasRegion = true,
				Region = account.Region,
				AutoRunEnabled = account.AutoRunEnabled,
				RunStartTime = account.RunStartTime,
				RunEndTime = account.RunEndTime,
				RunMode = account.RunMode,
				ConstructedFormat = account.ConstructedFormat,
				HasConstructedDeck = true,
				ConstructedDeckName = account.ConstructedDeckName,
				ConstructedDeckIndex = ((account.ConstructedDeckIndex >= 0) ? new int?(account.ConstructedDeckIndex) : ((int?)null)),
				NewcomerTutorialEnabled = account.NewcomerTutorialEnabled,
				HasHearthstonePath = true,
				HearthstonePath = account.HearthstonePath,
				Note = account.Note,
				AccountExpiresAtUtc = ((account.AccountExpiresAtUtcTicks > 0) ? new DateTime?(new DateTime(account.AccountExpiresAtUtcTicks, DateTimeKind.Utc)) : ((DateTime?)null)),
				StrategyName = account.StrategyName,
				ConstructedStrategyName = account.ConstructedStrategyName,
				ArenaStrategyName = account.ArenaStrategyName,
				ConstructedAutoQueue = account.ConstructedAutoQueue,
				ConstructedDryRun = account.ConstructedDryRun,
				SchedulePeriods = account.SchedulePeriods
			}).ToArray();
		using Form dialog = CreateAccountExportDialog(accounts);
		ShowBaiDialog(dialog);
	}

	private void PaintAccountRanksCell(DataGridViewCellPaintingEventArgs e)
	{
		e.Handled = true;
		e.Paint(e.ClipBounds, DataGridViewPaintParts.Background | DataGridViewPaintParts.Border);
		if (e.Graphics == null)
		{
			return;
		}
		AccountProgressSummary accountProgressSummary = accountGridView.Rows[e.RowIndex].Cells[e.ColumnIndex].Tag as AccountProgressSummary;
		(string, HearthstoneConstructedRankSnapshot)[] array = new (string, HearthstoneConstructedRankSnapshot)[2]
		{
			("标 " + FormatCompactRank(accountProgressSummary?.StandardRank), accountProgressSummary?.StandardRank),
			(" / 狂 " + FormatCompactRank(accountProgressSummary?.WildRank), accountProgressSummary?.WildRank)
		};
		List<int> list = new List<int>(array.Length);
		(string, HearthstoneConstructedRankSnapshot)[] array2 = array;
		for (int i = 0; i < array2.Length; i++)
		{
			(string, HearthstoneConstructedRankSnapshot) tuple = array2[i];
			FontStyle style = (((object)tuple.Item2 != null) ? GetConstructedRankStyle(tuple.Item2).Style : FontStyle.Regular);
			using Font font = new Font("Microsoft YaHei UI", 8.5f, style);
			list.Add(TextRenderer.MeasureText(tuple.Item1, font).Width);
		}
		int num = e.CellBounds.Left + Math.Max(4, (e.CellBounds.Width - list.Sum()) / 2);
		for (int j = 0; j < array.Length; j++)
		{
			(string, HearthstoneConstructedRankSnapshot) tuple2 = array[j];
			FontStyle style2 = (((object)tuple2.Item2 != null) ? GetConstructedRankStyle(tuple2.Item2).Style : FontStyle.Regular);
			Color foreColor = (((object)tuple2.Item2 == null) ? MutedTextColor : GetConstructedRankStyle(tuple2.Item2).Color);
			using Font font2 = new Font("Microsoft YaHei UI", 8.5f, style2);
			TextRenderer.DrawText(e.Graphics, tuple2.Item1, font2, new Rectangle(num, e.CellBounds.Top, list[j], e.CellBounds.Height), foreColor, TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
			num += list[j];
		}
	}

	private void RefreshRuntimeSettingsAccountOptions(IReadOnlyList<LoginCredential> accounts)
	{
		if (runtimeSettingsAccountComboBox == null || runtimeSettingsAccountComboBox.IsDisposed)
		{
			return;
		}
		LoginCredential[] array = accounts.OrderBy((LoginCredential item) => item.Account, StringComparer.OrdinalIgnoreCase).ToArray();
		RuntimeSettingsAccountChoice[] array2 = runtimeSettingsAccountComboBox.Items.Cast<object>().OfType<RuntimeSettingsAccountChoice>().ToArray();
		if (array2.Length == array.Length + 1 && array2[0].AccountId == null && (from choice in array2.Skip(1)
			select choice.AccountId).SequenceEqual(array.Select((LoginCredential account) => account.Id), StringComparer.Ordinal) && (from choice in array2.Skip(1)
			select choice.DisplayName).SequenceEqual(array.Select((LoginCredential account) => account.Account + " (" + account.Region + ")"), StringComparer.Ordinal))
		{
			return;
		}
		string runtimeSettingsEditingAccountId = _runtimeSettingsEditingAccountId;
		bool loadingSettingsIntoUi = _loadingSettingsIntoUi;
		_loadingSettingsIntoUi = true;
		try
		{
			runtimeSettingsAccountComboBox.BeginUpdate();
			runtimeSettingsAccountComboBox.Items.Clear();
			runtimeSettingsAccountComboBox.Items.Add(new RuntimeSettingsAccountChoice(null, "全部"));
			LoginCredential[] array3 = array;
			foreach (LoginCredential loginCredential in array3)
			{
				runtimeSettingsAccountComboBox.Items.Add(new RuntimeSettingsAccountChoice(loginCredential.Id, loginCredential.Account + " (" + loginCredential.Region + ")"));
			}
			int selectedIndex = 0;
			if (!string.IsNullOrWhiteSpace(runtimeSettingsEditingAccountId))
			{
				for (int num2 = 1; num2 < runtimeSettingsAccountComboBox.Items.Count; num2++)
				{
					if (runtimeSettingsAccountComboBox.Items[num2] is RuntimeSettingsAccountChoice runtimeSettingsAccountChoice && string.Equals(runtimeSettingsAccountChoice.AccountId, runtimeSettingsEditingAccountId, StringComparison.Ordinal))
					{
						selectedIndex = num2;
						break;
					}
				}
			}
			runtimeSettingsAccountComboBox.SelectedIndex = selectedIndex;
			_runtimeSettingsEditingAccountId = (runtimeSettingsAccountComboBox.SelectedItem as RuntimeSettingsAccountChoice)?.AccountId;
			constructedDeckRotationNamesTextBox.Enabled = !string.IsNullOrWhiteSpace(_runtimeSettingsEditingAccountId);
		}
		finally
		{
			runtimeSettingsAccountComboBox.EndUpdate();
			_loadingSettingsIntoUi = loadingSettingsIntoUi;
		}
	}

	private void LoadRuntimeModeSettingsIntoUi(BotSettings settings)
	{
		bool loadingSettingsIntoUi = _loadingSettingsIntoUi;
		_loadingSettingsIntoUi = true;
		try
		{
			LoadOpponentEmoteSettings(settings);
			runtimeRewardTrackCheckBox.Checked = settings.AutoClaimRewardTrack;
			runtimeAchievementsCheckBox.Checked = settings.AutoClaimAchievements;
			UpdateCollectionSettingsControls(settings);
			constructedAutoConcedeCheckBox.Checked = settings.ConstructedAutoConcede;
			constructedWinThenConcedeCheckBox.Checked = settings.ConstructedWinThenConcede;
			constructedWinsBeforeConcedeNumeric.Value = Math.Clamp(settings.ConstructedWinsBeforeConcede, (int)constructedWinsBeforeConcedeNumeric.Minimum, (int)constructedWinsBeforeConcedeNumeric.Maximum);
			constructedConcedesAfterWinsNumeric.Value = Math.Clamp(settings.ConstructedConcedesAfterWins, (int)constructedConcedesAfterWinsNumeric.Minimum, (int)constructedConcedesAfterWinsNumeric.Maximum);
			constructedWinsBeforeConcedeNumeric.Enabled = constructedWinThenConcedeCheckBox.Checked;
			constructedConcedesAfterWinsNumeric.Enabled = constructedWinThenConcedeCheckBox.Checked;
			enableConstructedRankControlCheckBox.Checked = settings.EnableConstructedRankControl;
			constructedRankControlTargetComboBox.SelectedItem = ConstructedRankControlPolicy.GetTarget(settings.ConstructedRankControlTarget).DisplayName;
			constructedRankControlTargetComboBox.Enabled = enableConstructedRankControlCheckBox.Checked;
			neteaseBoxLowWinRateAutoConcedeCheckBox.Checked = settings.EnableNeteaseBoxLowWinRateAutoConcede;
			neteaseConstructedStallConcedeProtectionCheckBox.Checked = settings.EnableNeteaseConstructedStallConcedeProtection;
			neteaseBoxLowWinRateThresholdNumeric.Value = Math.Clamp(settings.NeteaseBoxLowWinRateConcedeThresholdPercent, (int)neteaseBoxLowWinRateThresholdNumeric.Minimum, (int)neteaseBoxLowWinRateThresholdNumeric.Maximum);
			neteaseBoxLowWinRateThresholdNumeric.Enabled = neteaseBoxLowWinRateAutoConcedeCheckBox.Checked;
			constructedDeckRotationCheckBox.Checked = settings.EnableConstructedDeckRotation;
			constructedDeckRotationNumeric.Value = Math.Clamp(settings.ConstructedDeckRotationInterval, (int)constructedDeckRotationNumeric.Minimum, (int)constructedDeckRotationNumeric.Maximum);
			constructedDeckRotationNumeric.Enabled = constructedDeckRotationCheckBox.Checked;
			constructedDeckRotationNamesTextBox.Text = (string.IsNullOrWhiteSpace(_runtimeSettingsEditingAccountId) ? "" : settings.ConstructedDeckRotationDeckNames);
			constructedDeckRotationNamesTextBox.Enabled = !string.IsNullOrWhiteSpace(_runtimeSettingsEditingAccountId);
			stopAtConstructedRankCheckBox.Checked = settings.EnableStopAtConstructedRank;
			stopAtConstructedRankComboBox.SelectedItem = AccountRunStopPolicy.GetConstructedRankTarget(settings.StopAtConstructedRank).DisplayName;
			stopAtConstructedRankComboBox.Enabled = stopAtConstructedRankCheckBox.Checked;
			stopAtLegendRankCheckBox.Checked = settings.EnableStopAtLegendRank;
			stopAtLegendRankNumeric.Value = Math.Clamp(settings.StopAtLegendRank, (int)stopAtLegendRankNumeric.Minimum, (int)stopAtLegendRankNumeric.Maximum);
			stopAtLegendRankNumeric.Enabled = stopAtLegendRankCheckBox.Checked;
			neteaseBoxConstructedAutoRecoveryCheckBox.Checked = settings.EnableNeteaseBoxConstructedAutoRecovery;
			strongAiHumanizedPacingCheckBox.Checked = settings.HumanizedAutomationEnabled;
			ai3BoxSamplingWaitCheckBox.Checked = settings.EnableAi3BoxSamplingWait;
			ai3BoxSamplingWaitSecondsNumeric.Value = (decimal)BotSettingsPolicy.NormalizeAi3BoxSamplingWaitMs(settings.Ai3BoxSamplingWaitMs) / 1000m;
			ai3BoxSamplingWaitSecondsNumeric.Enabled = settings.EnableAi3BoxSamplingWait;
			neteaseBoxConstructedRecoveryCooldownSecondsNumeric.Value = Math.Clamp(settings.NeteaseBoxConstructedRecoveryCooldownSeconds, (int)neteaseBoxConstructedRecoveryCooldownSecondsNumeric.Minimum, (int)neteaseBoxConstructedRecoveryCooldownSecondsNumeric.Maximum);
			neteaseBoxConstructedStallTimeoutSecondsNumeric.Value = Math.Clamp(settings.NeteaseBoxConstructedStallTimeoutSeconds, (int)neteaseBoxConstructedStallTimeoutSecondsNumeric.Minimum, (int)neteaseBoxConstructedStallTimeoutSecondsNumeric.Maximum);
			battlegroundsQuickCombatCheckBox.Checked = settings.EnableBattlegroundsQuickCombat;
			battlegroundsTimeGearCheckBox.Checked = settings.EnableBattlegroundsTimeGear;
			battlegroundsTimeGearNumeric.Value = Math.Clamp(settings.BattlegroundsTimeGearMultiplier, battlegroundsTimeGearNumeric.Minimum, battlegroundsTimeGearNumeric.Maximum);
			battlegroundsTimeGearNumeric.Enabled = battlegroundsTimeGearCheckBox.Checked;
			battlegroundsScoreControlCheckBox.Checked = settings.EnableBattlegroundsScoreControl;
			battlegroundsTopFourConcedeCheckBox.Checked = settings.EnableBattlegroundsTopFourConcede;
			battlegroundsScoreTargetNumeric.Value = Math.Clamp(settings.BattlegroundsScoreTarget, (int)battlegroundsScoreTargetNumeric.Minimum, (int)battlegroundsScoreTargetNumeric.Maximum);
			battlegroundsScoreTargetNumeric.Enabled = battlegroundsScoreControlCheckBox.Checked;
			neteaseBoxBattlegroundsAutoRecoveryCheckBox.Checked = settings.EnableNeteaseBoxBattlegroundsAutoRecovery;
			neteaseBoxBattlegroundsRecoveryCooldownSecondsNumeric.Value = Math.Clamp(settings.NeteaseBoxBattlegroundsRecoveryCooldownSeconds, (int)neteaseBoxBattlegroundsRecoveryCooldownSecondsNumeric.Minimum, (int)neteaseBoxBattlegroundsRecoveryCooldownSecondsNumeric.Maximum);
			neteaseBoxBattlegroundsStallTimeoutSecondsNumeric.Value = Math.Clamp(settings.NeteaseBoxBattlegroundsStallTimeoutSeconds, (int)neteaseBoxBattlegroundsStallTimeoutSecondsNumeric.Minimum, (int)neteaseBoxBattlegroundsStallTimeoutSecondsNumeric.Maximum);
			stopAfterArenaRoundsCheckBox.Checked = settings.EnableStopAfterArenaRounds;
			stopAfterArenaRoundsNumeric.Value = Math.Clamp(settings.StopAfterArenaRounds, (int)stopAfterArenaRoundsNumeric.Minimum, (int)stopAfterArenaRoundsNumeric.Maximum);
			stopAfterArenaRoundsNumeric.Enabled = stopAfterArenaRoundsCheckBox.Checked;
			doNotPurchaseArenaTicketsWithGoldCheckBox.Checked = settings.DoNotPurchaseArenaTicketsWithGold;
			stopAfterUndergroundArenaUnlockedCheckBox.Checked = settings.StopAfterUndergroundArenaUnlocked;
			spendAllGoldOnArenaTicketsCheckBox.Checked = settings.SpendAllGoldOnArenaTickets;
			LoadArenaTicketBudgetSettings(settings);
			ApplyArenaAi2WinRateSettings(settings);
		}
		finally
		{
			_loadingSettingsIntoUi = loadingSettingsIntoUi;
		}
	}

	private void RuntimeSettingsAccountComboBox_SelectedIndexChanged(object? sender, EventArgs e)
	{
		if (!_loadingSettingsIntoUi && runtimeSettingsAccountComboBox.SelectedItem is RuntimeSettingsAccountChoice runtimeSettingsAccountChoice)
		{
			BotSettings settings = ReadSettingsFromUi();
			SaveSettings(settings);
			_runtimeSettingsEditingAccountId = runtimeSettingsAccountChoice.AccountId;
			LoadRuntimeModeSettingsIntoUi(AccountModeRuntimeSettingsResolver.Resolve(settings, runtimeSettingsAccountChoice.AccountId));
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 运行设置已切换到" + (string.IsNullOrWhiteSpace(runtimeSettingsAccountChoice.AccountId) ? "全部账号统一项；点击“保存全部设置”后才会覆盖已有账号独立配置。" : (runtimeSettingsAccountChoice.DisplayName + " 独立项。")));
		}
	}

	private void WireRuntimeModeSettingsAutoSave()
	{
		EventHandler value = RuntimeModeSettingAutoSave;
		constructedDeckRotationCheckBox.CheckedChanged += value;
		constructedDeckRotationNumeric.ValueChanged += value;
		constructedDeckRotationNamesTextBox.Leave += value;
		neteaseBoxBattlegroundsAutoRecoveryCheckBox.CheckedChanged += value;
		neteaseBoxBattlegroundsRecoveryCooldownSecondsNumeric.ValueChanged += value;
		neteaseBoxBattlegroundsStallTimeoutSecondsNumeric.ValueChanged += value;
		neteaseBoxConstructedAutoRecoveryCheckBox.CheckedChanged += value;
		strongAiHumanizedPacingCheckBox.CheckedChanged += value;
		ai3BoxSamplingWaitCheckBox.CheckedChanged += value;
		ai3BoxSamplingWaitSecondsNumeric.ValueChanged += value;
		neteaseBoxConstructedRecoveryCooldownSecondsNumeric.ValueChanged += value;
		neteaseBoxConstructedStallTimeoutSecondsNumeric.ValueChanged += value;
	}

	private void RuntimeModeSettingAutoSave(object? sender, EventArgs e)
	{
		if (!_loadingSettingsIntoUi && IsHandleCreated && !IsDisposed)
		{
			BotSettings settings = ReadSettingsFromUi();
			SaveSettings(settings);
			if (sender == strongAiHumanizedPacingCheckBox)
			{
				ApplyHumanizedAutomationToRunningAccounts(settings);
			}
		}
	}

	private void ClientDisconnectRecoverySettingChanged(object? sender, EventArgs e)
	{
		clientDisconnectRecoveryDelaySecondsNumeric.Enabled = clientDisconnectAutoRecoveryCheckBox.Checked;
		if (!_loadingSettingsIntoUi && IsHandleCreated && !IsDisposed)
		{
			BotSettings botSettings = ReadSettingsFromUi();
			SaveSettings(botSettings);
			BotAccountSession[] array;
			lock (_botSessionsLock)
			{
				array = _botSessions.Values.ToArray();
			}
			BotAccountSession[] array2 = array;
			for (int i = 0; i < array2.Length; i++)
			{
				array2[i].ConfigureClientDisconnectRecovery(botSettings.EnableClientDisconnectAutoRecovery, botSettings.ClientDisconnectRecoveryDelaySeconds);
			}
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 被顶下线自动重启已" + (botSettings.EnableClientDisconnectAutoRecovery ? $"开启，持续离线 {botSettings.ClientDisconnectRecoveryDelaySeconds} 秒后重启游戏和脚本。" : "关闭。"));
		}
	}

	private void StartWithWindowsCheckBox_CheckedChanged(object? sender, EventArgs e)
	{
		if (_loadingSettingsIntoUi || !IsHandleCreated || IsDisposed)
		{
			return;
		}
		bool flag = startWithWindowsCheckBox.Checked;
		try
		{
			WindowsStartupRegistration.SetEnabled(flag, RuntimeImageLauncher.CanonicalExecutablePath);
			SaveSettings(ReadSettingsFromUi());
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 开机自动启动已{(flag ? "开启" : "关闭")}。" + (flag ? " 定时接管且勾选自动运行的账号会按配置时段自动启动。" : ""));
		}
		catch (Exception ex)
		{
			_loadingSettingsIntoUi = true;
			try
			{
				startWithWindowsCheckBox.Checked = !flag;
			}
			finally
			{
				_loadingSettingsIntoUi = false;
			}
			MessageBox.Show(this, "设置开机自动启动失败：" + ex.Message, "设置失败", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
		}
	}

	private async void ProcessUserUiExecutionCheckBox_CheckedChanged(object? sender, EventArgs e)
	{
		if (_loadingSettingsIntoUi || !IsHandleCreated || IsDisposed)
		{
			return;
		}
		if (processUserUiExecutionCheckBox.Checked)
		{
			_loadingSettingsIntoUi = true;
			try
			{
				humanizedVisualsCheckBox.Checked = false;
			}
			finally
			{
				_loadingSettingsIntoUi = false;
			}
		}
		BotSettings settings = ReadSettingsFromUi();
		SaveSettings(settings);
		try
		{
			await ApplyTrafficCaptureConfigurationToRunningClientsAsync(settings);
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 进程内 UserUI 模拟上报已{(settings.EnableProcessUserUiExecution ? "开启" : "关闭")}；" + "配置已按炉石进程独立同步，不操作系统输入和窗口焦点。");
		}
		catch (Exception ex)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 进程内 UserUI 模拟上报配置同步失败：{ex.Message}");
		}
	}

	private async void HumanizedVisualsCheckBox_CheckedChanged(object? sender, EventArgs e)
	{
		if (_loadingSettingsIntoUi || !IsHandleCreated || IsDisposed)
		{
			return;
		}
		_loadingSettingsIntoUi = true;
		try
		{
			processUserUiExecutionCheckBox.Checked = !humanizedVisualsCheckBox.Checked;
		}
		finally
		{
			_loadingSettingsIntoUi = false;
		}
		BotSettings settings = ReadSettingsFromUi();
		SaveSettings(settings);
		try
		{
			await ApplyTrafficCaptureConfigurationToRunningClientsAsync(settings);
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 传统/竞技场进程内拖牌与悬浮已{(settings.EnableHumanizedVisuals ? "开启" : "关闭")}，各账号独立生效。");
		}
		catch (Exception ex)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 拖牌与悬浮配置同步失败：{ex.Message}");
		}
	}

	private static string FormatCompactRank(HearthstoneConstructedRankSnapshot? rank)
	{
		if ((object)rank == null || !rank.Available)
		{
			return "--";
		}
		if (!rank.IsLegend)
		{
			if (!string.IsNullOrWhiteSpace(rank.DisplayName))
			{
				return rank.DisplayName;
			}
			if (!string.IsNullOrWhiteSpace(rank.RankName))
			{
				return rank.RankName;
			}
			return "未定级";
		}
		if (rank.LegendRank <= 0)
		{
			return "传说";
		}
		return $"传说{rank.LegendRank}";
	}

	private async void ExportAccountsButton_Click(object? sender, EventArgs e)
	{
		exportAccountsButton.Enabled = false;
		try
		{
			CommitAccountGridEdits();
			RefreshAccountUi();
			AccountConsoleBackup backup = CaptureAccountConsoleBackup();
			if (backup.Accounts.Count == 0)
			{
				MessageBox.Show(this, "当前没有可导出的账号。", "导出账号信息", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
				return;
			}
			string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
			string value = await Task.Run(() => DesktopAccountBackupWriter.Write(AccountConsoleBackupCodec.Serialize(backup), desktop, DateTime.Now, daily: false));
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 已将 {backup.Accounts.Count} 个账号的完整 JSON 保存到桌面。");
			MessageBox.Show(this, $"已导出 {backup.Accounts.Count} 个账号。\n\n保存位置：{value}\n文件包含 Token，请妥善保管。", "导出完成", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
		}
		catch (Exception ex)
		{
			MessageBox.Show(this, "导出失败：" + ex.Message, "导出账号信息", MessageBoxButtons.OK, MessageBoxIcon.Hand);
		}
		finally
		{
			if (!IsDisposed)
			{
				exportAccountsButton.Enabled = true;
			}
		}
	}

	private LoginCredential SaveImportedAccountConfiguration(LoginCredential? existing, TokenAccountConfigLine importedConfiguration, bool tokenAlreadySaved)
	{
		bool usesExtendedFormat = importedConfiguration.UsesExtendedFormat;
		bool? flag = ((existing == null) ? new bool?(LoadSettings().NewcomerTutorialEnabled) : ((bool?)null));
		return LoginCredentialStore.SaveAccount(importedConfiguration.Account, existing?.Region ?? (importedConfiguration.HasRegion ? LoginCredentialStore.ResolveRegion(importedConfiguration.Region, importedConfiguration.Token) : LoginCredentialStore.InferRegion(importedConfiguration.Token)), tokenAlreadySaved ? null : importedConfiguration.Token, existing?.Id, importedConfiguration.AutoRunEnabled, importedConfiguration.RunStartTime, importedConfiguration.RunEndTime, importedConfiguration.RunMode, importedConfiguration.StrategyName, constructedStrategyName: importedConfiguration.ConstructedStrategyName, arenaStrategyName: importedConfiguration.ArenaStrategyName, constructedAutoQueue: importedConfiguration.ConstructedAutoQueue, constructedDryRun: importedConfiguration.ConstructedDryRun, note: importedConfiguration.Note, schedulePeriods: importedConfiguration.SchedulePeriods, accountExpiresAtUtcTicks: importedConfiguration.UsesCompleteFormat ? new long?(importedConfiguration.AccountExpiresAtUtc?.ToUniversalTime().Ticks ?? 0) : ((long?)null), constructedFormat: importedConfiguration.ConstructedFormat, constructedDeckName: importedConfiguration.HasConstructedDeck ? (importedConfiguration.ConstructedDeckName ?? "") : null, constructedDeckIndex: importedConfiguration.HasConstructedDeck ? new int?(importedConfiguration.ConstructedDeckIndex ?? (-1)) : ((int?)null), newcomerTutorialEnabled: importedConfiguration.NewcomerTutorialEnabled ?? flag, hearthstonePath: importedConfiguration.HasHearthstonePath ? (importedConfiguration.HearthstonePath ?? "") : (usesExtendedFormat ? "" : null));
	}

	private void MultiScheduleButton_Click(object? sender, EventArgs e)
	{
		IReadOnlyList<LoginCredential> readOnlyList = LoginCredentialStore.LoadAll();
		if (readOnlyList.Count == 0)
		{
			MessageBox.Show(this, "请先添加至少一个账号。", "设置多时段", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
			return;
		}
		using MultiScheduleForm multiScheduleForm = new MultiScheduleForm(readOnlyList, Font, CanUseUndergroundArena, CanUseStrongAi20, CanUseStrongAi30, GetSelectedGridAccountId());
		multiScheduleForm.AccountSaved += (LoginCredential saved) =>
		{
			_accountCache[saved.Id] = saved;
			RefreshAccountRuntimeDisplay();
			ObserveAccountConfigurationChangeAsync(saved);
			if (saved.AutoRunEnabled)
			{
				ArmScheduleForAccount(saved);
			}
			else
			{
				DisarmScheduleForAccount(saved.Id);
			}
			PersistScheduleArmedAccountIds();
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 已保存 {GetLogAccount(saved)} ({saved.Region}) 的多时段定时：" + (saved.AutoRunEnabled ? FormatAccountSchedule(saved) : "未启用") + "。");
		};
		ShowBaiDialog(multiScheduleForm);
		RefreshAccountUi(GetSelectedAccount()?.Id);
		EvaluateScheduleAsync();
	}

	private string? ShowTokenBatchImportDialog()
	{
		Form dialog = CreateTokenTextDialog("导入账号", "粘贴简洁版或完整版账号文本，每行一个账号。也可粘贴完整 JSON 备份，恢复账号配置、资源和段位。", "", readOnly: false, "确认导入", out TextBox textBox, out Button actionButton);
		try
		{
			string result = null;
			actionButton.Click += (object? _, EventArgs _) =>
			{
				if (string.IsNullOrWhiteSpace(textBox.Text))
				{
					MessageBox.Show(dialog, "请先粘贴账号 JSON 或账号与 Token 文本。", "批量导入", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
				}
				else
				{
					result = textBox.Text;
					dialog.DialogResult = DialogResult.OK;
					dialog.Close();
				}
			};
			dialog.AcceptButton = actionButton;
			return (ShowBaiDialog(dialog) == DialogResult.OK) ? result : null;
		}
		finally
		{
			if (dialog != null)
			{
				((IDisposable)dialog).Dispose();
			}
		}
	}

	private Form CreateAccountExportDialog(TokenAccountConfigLine[] accounts)
	{
		Form form = CreateTokenTextDialog("导出账号", "", "", readOnly: true, "复制全部", out TextBox textBox, out Button actionButton);
		Label description = (Label)form.Controls.Find("AccountTextHint", searchAllChildren: true).Single();
		Button toggle = CreateButton("切换到完整版", SecondaryButtonColor);
		toggle.Name = "AccountExportFormat";
		toggle.Dock = DockStyle.None;
		toggle.Size = new Size(136, 36);
		actionButton.Parent.Controls.Add(toggle);
		bool full = false;
		Button button = toggle;
		bool enabled = (actionButton.Enabled = accounts.Length != 0);
		button.Enabled = enabled;
		toggle.Click += (object? _, EventArgs _) =>
		{
			Render(full = !full);
		};
		Render(complete: false);
		actionButton.Click += (object? _, EventArgs _) =>
		{
			if (!string.IsNullOrEmpty(textBox.Text))
			{
				Clipboard.SetText(textBox.Text);
			}
		};
		form.FormClosed += (object? _, FormClosedEventArgs _) =>
		{
			textBox.Clear();
		};
		return form;
		void Render(bool complete)
		{
			description.Text = ((accounts.Length == 0) ? "暂无可导出的账号。请先登录游戏账号或导入有效的 Token。" : ((complete ? "完整版包含区服、备注、到期时间、策略、卡组、多时段和路径等配置。" : "简洁版每行仅含账号和 Token，以空格分隔。需要保留配置时请切换到完整版。") + "请妥善保管，勿发给他人。"));
			toggle.Text = (complete ? "切换到简洁版" : "切换到完整版");
			textBox.Text = string.Join(Environment.NewLine, accounts.Select((TokenAccountConfigLine a) => (!complete) ? TokenAccountConfigLineCodec.FormatSimple(a) : TokenAccountConfigLineCodec.FormatComplete(a)));
			textBox.Select(0, 0);
			textBox.ScrollToCaret();
		}
	}

	private Form CreateTokenTextDialog(string title, string description, string text, bool readOnly, string actionText, out TextBox textBox, out Button actionButton)
	{
		Form dialog = new Form
		{
			Text = title,
			Icon = AppVisuals.CreateApplicationIcon(),
			StartPosition = FormStartPosition.CenterParent,
			AutoScaleDimensions = new SizeF(96f, 96f),
			AutoScaleMode = AutoScaleMode.Dpi,
			MinimumSize = new Size(460, 280),
			ClientSize = new Size(780, 500),
			BackColor = AppBackColor,
			ForeColor = PrimaryTextColor,
			Font = Font,
			ShowInTaskbar = false
		};
		TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			Padding = new Padding(18),
			ColumnCount = 1,
			RowCount = 3
		};
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		dialog.Controls.Add(tableLayoutPanel);
		tableLayoutPanel.Controls.Add(new Label
		{
			Name = "AccountTextHint",
			AutoSize = true,
			Margin = new Padding(3, 0, 3, 10),
			Dock = DockStyle.Fill,
			ForeColor = MutedTextColor,
			TextAlign = ContentAlignment.MiddleLeft,
			Text = description
		}, 0, 0);
		textBox = new TextBox
		{
			Dock = DockStyle.Fill,
			Multiline = true,
			ScrollBars = ScrollBars.Both,
			MaxLength = 16777216,
			WordWrap = false,
			AcceptsReturn = true,
			AcceptsTab = false,
			ReadOnly = readOnly,
			BackColor = InputColor,
			ForeColor = PrimaryTextColor,
			BorderStyle = BorderStyle.FixedSingle,
			Font = new Font("Consolas", 10f),
			Text = text
		};
		tableLayoutPanel.Controls.Add(textBox, 0, 1);
		FlowLayoutPanel flowLayoutPanel = new FlowLayoutPanel
		{
			AutoSize = true,
			AutoSizeMode = AutoSizeMode.GrowAndShrink,
			Dock = DockStyle.Fill,
			FlowDirection = FlowDirection.RightToLeft,
			WrapContents = true,
			Padding = new Padding(0, 6, 0, 0)
		};
		actionButton = CreateButton(actionText, PrimaryButtonColor);
		actionButton.Dock = DockStyle.None;
		actionButton.Size = new Size(118, 36);
		Button button = CreateButton("关闭", SecondaryButtonColor);
		button.Dock = DockStyle.None;
		button.Size = new Size(96, 36);
		button.Click += (object? _, EventArgs _) =>
		{
			dialog.Close();
		};
		flowLayoutPanel.Controls.Add(actionButton);
		flowLayoutPanel.Controls.Add(button);
		tableLayoutPanel.Controls.Add(flowLayoutPanel, 0, 2);
		dialog.CancelButton = button;
		dialog.Load += (object? _, EventArgs _) =>
		{
			Rectangle workingArea = Screen.FromControl(this).WorkingArea;
			dialog.MinimumSize = Size.Empty;
			dialog.Size = new Size(Math.Min(dialog.Width, workingArea.Width), Math.Min(dialog.Height, workingArea.Height));
			dialog.MinimumSize = new Size(Math.Min(460 * dialog.DeviceDpi / 96, dialog.Width), Math.Min(280 * dialog.DeviceDpi / 96, dialog.Height));
			dialog.Location = new Point(Math.Clamp(Left + (Width - dialog.Width) / 2, workingArea.Left, workingArea.Right - dialog.Width), Math.Clamp(Top + (Height - dialog.Height) / 2, workingArea.Top, workingArea.Bottom - dialog.Height));
		};
		return dialog;
	}

	private static string BuildAccountRegionKey(string account, string region)
	{
		return account.Trim() + "|" + region.Trim().ToUpperInvariant();
	}

	private void ImportTokenForAccount(LoginCredential account)
	{
		string text = ShowTokenImportDialog(account);
		if (text == null)
		{
			RefreshAccountUi(account.Id);
			return;
		}
		TokenUpdateResult tokenUpdateResult = LoginCredentialStore.TryUpdateToken(account.Id, text);
		if (tokenUpdateResult != TokenUpdateResult.Updated)
		{
			RefreshAccountUi(account.Id);
			MessageBox.Show(this, BuildTokenImportError(tokenUpdateResult), "Token 导入失败", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
			return;
		}
		LoginCredential loginCredential = LoginCredentialStore.LoadById(account.Id) ?? account;
		LoginCredentialStore.SelectAccount(loginCredential.Id);
		_accountCache[loginCredential.Id] = loginCredential;
		SetAccountRowStatus(loginCredential.Id, "Token 已导入");
		RefreshAccountUi(loginCredential.Id);
		AppendLog($"[{DateTime.Now:HH:mm:ss}] 已为 {GetLogAccount(loginCredential)} 导入 Token 并加密保存。");
		MessageBox.Show(this, loginCredential.Account + " 的 Token 已导入并加密保存。\n后续可直接启动客户端或启动脚本。", "Token 已导入", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
	}

	private string? ShowTokenImportDialog(LoginCredential account)
	{
		Form dialog = new Form
		{
			Text = "导入账号 Token",
			Icon = AppVisuals.CreateApplicationIcon(),
			StartPosition = FormStartPosition.CenterParent,
			FormBorderStyle = FormBorderStyle.FixedDialog,
			MinimizeBox = false,
			MaximizeBox = false,
			ShowInTaskbar = false,
			ClientSize = new Size(620, 230),
			BackColor = AppBackColor,
			ForeColor = Color.Gainsboro,
			Font = Font
		};
		try
		{
			TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
			{
				Dock = DockStyle.Fill,
				Padding = new Padding(18),
				ColumnCount = 1,
				RowCount = 5
			};
			tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
			tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
			tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
			tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
			tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
			dialog.Controls.Add(tableLayoutPanel);
			tableLayoutPanel.Controls.Add(new Label
			{
				AutoSize = true,
				Font = new Font(Font, FontStyle.Bold),
				ForeColor = Color.White,
				Text = $"账号：{account.Account}（{account.Region}）"
			}, 0, 0);
			tableLayoutPanel.Controls.Add(new Label
			{
				AutoSize = true,
				ForeColor = MutedTextColor,
				Margin = new Padding(0, 8, 0, 8),
				Text = "粘贴从 Battle.net/HearthManager 获取的完整 WTCG Token。导入后会使用 Windows DPAPI 加密保存。"
			}, 0, 1);
			TextBox tokenTextBox = new TextBox
			{
				Dock = DockStyle.Fill,
				Multiline = true,
				ScrollBars = ScrollBars.Vertical,
				BackColor = InputColor,
				ForeColor = Color.Gainsboro,
				BorderStyle = BorderStyle.FixedSingle
			};
			tableLayoutPanel.Controls.Add(tokenTextBox, 0, 2);
			Label errorLabel = new Label
			{
				AutoSize = true,
				ForeColor = Color.FromArgb(255, 180, 120),
				Margin = new Padding(0, 8, 0, 4),
				Text = ""
			};
			tableLayoutPanel.Controls.Add(errorLabel, 0, 3);
			FlowLayoutPanel flowLayoutPanel = new FlowLayoutPanel
			{
				Dock = DockStyle.Fill,
				FlowDirection = FlowDirection.RightToLeft,
				Height = 36
			};
			Button button = CreateButton("导入", PrimaryButtonColor);
			button.Width = 96;
			Button button2 = CreateButton("取消", SecondaryButtonColor);
			button2.Width = 96;
			flowLayoutPanel.Controls.Add(button);
			flowLayoutPanel.Controls.Add(button2);
			tableLayoutPanel.Controls.Add(flowLayoutPanel, 0, 4);
			string result = null;
			button.Click += (object? _, EventArgs _) =>
			{
				string text = tokenTextBox.Text.Trim();
				if (string.IsNullOrWhiteSpace(text))
				{
					errorLabel.Text = "请先粘贴 Token。";
				}
				else if (string.IsNullOrWhiteSpace(LoginCredentialStore.GetTokenOwnerKey(text)))
				{
					errorLabel.Text = "Token 格式看起来不完整，请确认包含区域和账号编号。";
				}
				else
				{
					result = text;
					dialog.DialogResult = DialogResult.OK;
					dialog.Close();
				}
			};
			button2.Click += (object? _, EventArgs _) =>
			{
				dialog.DialogResult = DialogResult.Cancel;
				dialog.Close();
			};
			dialog.AcceptButton = button;
			dialog.CancelButton = button2;
			return (ShowBaiDialog(dialog) == DialogResult.OK) ? result : null;
		}
		finally
		{
			if (dialog != null)
			{
				((IDisposable)dialog).Dispose();
			}
		}
	}

	private void ShowScheduleConfigDialog(DataGridViewRow row, LoginCredential account)
	{
		if (LoginCredentialStore.GetSchedulePeriods(account).Count > 1)
		{
			return;
		}
		TimeSpan value = ParseTime(row.Cells["StartTime"].Value?.ToString(), ParseTime(account.RunStartTime, TimeSpan.Zero));
		TimeSpan value2 = ParseTime(row.Cells["EndTime"].Value?.ToString(), ParseTime(account.RunEndTime, TimeSpan.Zero));
		Form dialog = new Form
		{
			Text = "配置脚本启停时间",
			Icon = AppVisuals.CreateApplicationIcon(),
			StartPosition = FormStartPosition.CenterParent,
			FormBorderStyle = FormBorderStyle.FixedDialog,
			MinimizeBox = false,
			MaximizeBox = false,
			ShowInTaskbar = false,
			ClientSize = new Size(380, 190),
			BackColor = AppBackColor,
			ForeColor = Color.Gainsboro,
			Font = Font
		};
		try
		{
			TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
			{
				Dock = DockStyle.Fill,
				Padding = new Padding(18),
				ColumnCount = 2,
				RowCount = 4
			};
			tableLayoutPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 92f));
			tableLayoutPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
			tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 34f));
			tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 42f));
			tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 42f));
			tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
			dialog.Controls.Add(tableLayoutPanel);
			Label control = new Label
			{
				Dock = DockStyle.Fill,
				Font = new Font(Font, FontStyle.Bold),
				ForeColor = Color.White,
				TextAlign = ContentAlignment.MiddleLeft,
				Text = account.Account
			};
			tableLayoutPanel.Controls.Add(control, 0, 0);
			tableLayoutPanel.SetColumnSpan(control, 2);
			tableLayoutPanel.Controls.Add(CreateFieldLabel("开始时间"), 0, 1);
			DateTimePicker startPicker = CreateTimePicker();
			startPicker.Value = DateTime.Today.Add(value);
			tableLayoutPanel.Controls.Add(startPicker, 1, 1);
			tableLayoutPanel.Controls.Add(CreateFieldLabel("结束时间"), 0, 2);
			DateTimePicker endPicker = CreateTimePicker();
			endPicker.Value = DateTime.Today.Add(value2);
			tableLayoutPanel.Controls.Add(endPicker, 1, 2);
			FlowLayoutPanel flowLayoutPanel = new FlowLayoutPanel
			{
				Dock = DockStyle.Fill,
				FlowDirection = FlowDirection.RightToLeft,
				WrapContents = false,
				Padding = new Padding(0, 8, 0, 0)
			};
			Button button = CreateButton("保存", PrimaryButtonColor);
			button.Width = 92;
			button.Dock = DockStyle.None;
			Button button2 = CreateButton("取消", SecondaryButtonColor);
			button2.Width = 92;
			button2.Dock = DockStyle.None;
			flowLayoutPanel.Controls.Add(button);
			flowLayoutPanel.Controls.Add(button2);
			tableLayoutPanel.Controls.Add(flowLayoutPanel, 0, 3);
			tableLayoutPanel.SetColumnSpan(flowLayoutPanel, 2);
			button.Click += (object? _, EventArgs _) =>
			{
				row.Cells["StartTime"].Value = startPicker.Value.ToString("HH:mm:ss");
				row.Cells["EndTime"].Value = endPicker.Value.ToString("HH:mm:ss");
				SaveAccountSettingsFromRow(row);
				dialog.DialogResult = DialogResult.OK;
				dialog.Close();
			};
			button2.Click += (object? _, EventArgs _) =>
			{
				dialog.DialogResult = DialogResult.Cancel;
				dialog.Close();
			};
			dialog.AcceptButton = button;
			dialog.CancelButton = button2;
			ShowBaiDialog(dialog);
		}
		finally
		{
			if (dialog != null)
			{
				((IDisposable)dialog).Dispose();
			}
		}
	}

	private static string BuildTokenImportError(TokenUpdateResult result)
	{
		return result switch
		{
			TokenUpdateResult.InvalidToken => "Token 为空或不是可长期复用的 STS 格式。", 
			TokenUpdateResult.AccountNotFound => "没有找到要导入的账号，请刷新列表后重试。", 
			TokenUpdateResult.TokenOwnerMismatch => "这个 Token 与该账号原来保存的身份不一致。请确认没有粘贴错账号，或先删除后重新添加。", 
			TokenUpdateResult.TokenOwnerConflict => "这个 Token 已经属于另一个已保存账号，不能重复导入。", 
			_ => "导入失败，请确认 Token 是否完整。", 
		};
	}

	private static string FormatAccountExpiry(long utcTicks)
	{
		if (utcTicks <= 0)
		{
			return "";
		}
		try
		{
			DateTime dateTime = new DateTime(utcTicks, DateTimeKind.Utc).ToLocalTime();
			int value = (int)Math.Ceiling((dateTime - DateTime.Now).TotalDays);
			return $"{dateTime:yyyy-MM-dd HH:mm:ss}（{value}天）";
		}
		catch
		{
			return "";
		}
	}

	private static bool TryParseAccountExpiry(object? value, out long utcTicks)
	{
		string text = value?.ToString()?.Trim() ?? "";
		if (string.IsNullOrWhiteSpace(text))
		{
			utcTicks = 0L;
			return true;
		}
		int num = text.IndexOf('（');
		if (num >= 0)
		{
			text = text.Substring(0, num).Trim();
		}
		if (DateTime.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out var result) || DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out result))
		{
			utcTicks = DateTime.SpecifyKind(result, DateTimeKind.Local).ToUniversalTime().Ticks;
			return true;
		}
		utcTicks = 0L;
		return false;
	}

	private void SaveAccountSettingsFromRow(DataGridViewRow row)
	{
		string text = row.Cells["Id"].Value?.ToString();
		LoginCredential loginCredential = (string.IsNullOrWhiteSpace(text) ? null : LoginCredentialStore.LoadById(text));
		if (loginCredential == null)
		{
			return;
		}
		SyncScheduleCellsFromRange(row);
		if (!TryNormalizeScheduleTime(row.Cells["StartTime"].Value, out string normalized) || !TryNormalizeScheduleTime(row.Cells["EndTime"].Value, out string normalized2))
		{
			_suppressAccountGridSave = true;
			try
			{
				SetAccountScheduleCells(row, loginCredential);
			}
			finally
			{
				_suppressAccountGridSave = false;
			}
			MessageBox.Show(this, "时间格式不正确，请输入 00:00:00 到 23:59:59，例如 08:30:15。", "运行时间格式", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
			return;
		}
		if (!TryParseAccountExpiry(row.Cells["AccountExpiry"].Value, out var utcTicks))
		{
			MessageBox.Show(this, "账号到期时间格式不正确，请输入例如 2026-09-28 12:00:00，或留空。", "账号到期时间", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
			row.Cells["AccountExpiry"].Value = FormatAccountExpiry(loginCredential.AccountExpiresAtUtcTicks);
			return;
		}
		int num;
		object value;
		if (!GameAccountRestrictionClassifier.IsRestrictedState(loginCredential.GameAccountRestrictionState))
		{
			value = row.Cells["AutoRun"].Value;
			num = ((value is bool && (bool)value) ? 1 : 0);
		}
		else
		{
			num = 0;
		}
		bool value2 = (byte)num != 0;
		value = row.Cells["NewcomerTutorial"].Value;
		bool value3 = value is bool && (bool)value;
		string text2 = ParseAccountRunModeLabel(row.Cells["RunMode"].Value?.ToString());
		bool flag = ScriptRunMode.IsConstructed(text2);
		bool flag2 = ScriptRunMode.IsArena(text2);
		string text3 = row.Cells["AccountStrategy"].Value?.ToString();
		TimeSpan timeOfDay = DateTime.Now.TimeOfDay;
		LoginCredential loginCredential2 = (row.Tag as LoginCredential) ?? LoginCredentialStore.GetEffectiveProfile(loginCredential, timeOfDay);
		string text4 = loginCredential2.StrategyName;
		string text5 = loginCredential2.ConstructedStrategyName;
		string text6 = loginCredential2.ArenaStrategyName;
		if (flag2)
		{
			text6 = ArenaStrategyCatalog.Normalize(text3);
		}
		else if (flag)
		{
			if (!string.Equals(text3, "内置酒馆", StringComparison.OrdinalIgnoreCase) && !string.Equals(text3, "超强AI", StringComparison.OrdinalIgnoreCase) && !string.Equals(text3, "超强AI3.0", StringComparison.OrdinalIgnoreCase) && !string.Equals(text3, "超强AI2.0", StringComparison.OrdinalIgnoreCase))
			{
				text5 = ParseConstructedStrategyName(text3);
			}
		}
		else if (!string.Equals(text3, "传统基础", StringComparison.OrdinalIgnoreCase) && !string.Equals(text3, "最强AI", StringComparison.OrdinalIgnoreCase) && !string.Equals(text3, "最强AI2.0", StringComparison.OrdinalIgnoreCase) && !string.Equals(text3, "最强AI2.1", StringComparison.OrdinalIgnoreCase) && !string.Equals(text3, "最强AI3.0", StringComparison.OrdinalIgnoreCase) && !string.Equals(text3, "网易盒子", StringComparison.OrdinalIgnoreCase) && (object)HbConstructedStrategyCatalog.Find(text3) == null)
		{
			text4 = (ScriptRunMode.IsBattlegroundsDuos(text2) ? BattlegroundsDuosStrategyCatalog.Normalize(text3) : ParseBattlegroundsStrategyName(text3));
		}
		string text7 = row.Cells["ConstructedDeck"].Value?.ToString()?.Trim() ?? "";
		int? num2 = TryParseDeckIndex(text7);
		bool value4 = loginCredential.ConstructedAutoQueue ?? constructedAutoQueueCheckBox.Checked;
		bool value5 = loginCredential.ConstructedDryRun ?? constructedDryRunCheckBox.Checked;
		ConstructedFormat format = (flag ? ParseAccountConstructedFormatLabel(row.Cells["RunMode"].Value?.ToString(), loginCredential2.ConstructedFormat) : ConstructedSettings.ParseFormat(loginCredential2.ConstructedFormat));
		List<LoginSchedulePeriod> list = (from loginSchedulePeriod in LoginCredentialStore.GetSchedulePeriods(loginCredential)
			select new LoginSchedulePeriod
			{
				StartTime = loginSchedulePeriod.StartTime,
				EndTime = loginSchedulePeriod.EndTime,
				RunMode = loginSchedulePeriod.RunMode,
				StrategyName = loginSchedulePeriod.StrategyName,
				ConstructedFormat = loginSchedulePeriod.ConstructedFormat,
				ConstructedDeckName = loginSchedulePeriod.ConstructedDeckName,
				ConstructedDeckIndex = loginSchedulePeriod.ConstructedDeckIndex,
				ConstructedStrategyName = loginSchedulePeriod.ConstructedStrategyName,
				ArenaStrategyName = loginSchedulePeriod.ArenaStrategyName
			}).ToList();
		if (list.Count == 0)
		{
			list.Add(new LoginSchedulePeriod());
		}
		value = row.Cells["ScheduleRange"].Tag;
		int num3;
		if (value is ValueTuple<string, string>)
		{
			(string, string) displayed = ((string, string))value;
			num3 = list.FindIndex((LoginSchedulePeriod loginSchedulePeriod) => loginSchedulePeriod.StartTime == displayed.Item1 && loginSchedulePeriod.EndTime == displayed.Item2);
		}
		else
		{
			num3 = -1;
		}
		int num4 = num3;
		if (num4 < 0)
		{
			LoginSchedulePeriod period = LoginCredentialStore.GetCurrentOrNextSchedulePeriod(loginCredential, timeOfDay);
			num4 = list.FindIndex((LoginSchedulePeriod item) => item.StartTime == period.StartTime && item.EndTime == period.EndTime);
		}
		if (num4 >= 0)
		{
			bool flag3 = list.Count > 1;
			if (!flag3)
			{
				list[num4].StartTime = normalized;
				list[num4].EndTime = normalized2;
			}
			string account = loginCredential.Account;
			string region = loginCredential.Region;
			string token = loginCredential.Token;
			string id = loginCredential.Id;
			bool? autoRunEnabled = value2;
			string startTime = list[0].StartTime;
			string endTime = list[0].EndTime;
			string runMode = (flag3 ? loginCredential.RunMode : text2);
			string strategyName = (flag3 ? loginCredential.StrategyName : text4);
			string constructedFormat = (flag3 ? loginCredential.ConstructedFormat : ConstructedSettings.FormatToSettingValue(format));
			string? constructedDeckName;
			if (flag3)
			{
				constructedDeckName = loginCredential.ConstructedDeckName;
			}
			else
			{
				constructedDeckName = (num2.HasValue ? "" : text7);
			}
			LoginCredential loginCredential3 = LoginCredentialStore.SaveAccount(account, region, token, id, autoRunEnabled, startTime, endTime, runMode, strategyName, constructedFormat, constructedDeckName, flag3 ? loginCredential.ConstructedDeckIndex : (num2 ?? (-1)), flag3 ? loginCredential.ConstructedStrategyName : text5, flag3 ? loginCredential.ArenaStrategyName : text6, value4, value5, value3, row.Cells["Note"].Value?.ToString(), NormalizeAccountHearthstonePathCellValue(row.Cells["HearthstonePath"].Value), list, utcTicks);
			bool flag4 = !flag3 && AccountConsoleProfileKey(loginCredential2) != AccountConsoleProfileKey(loginCredential3);
			if (!flag3 && LoginCredentialStore.SynchronizeEditedProfile(loginCredential2, loginCredential3, timeOfDay))
			{
				LoginCredentialStore.Save(loginCredential3);
			}
			if (loginCredential3.AutoRunEnabled)
			{
				ArmScheduleForAccount(loginCredential3);
				PersistScheduleArmedAccountIds();
			}
			else if (DisarmScheduleForAccount(loginCredential3.Id))
			{
				PersistScheduleArmedAccountIds();
			}
			_accountCache[loginCredential3.Id] = loginCredential3;
			if (!num2.HasValue && !string.IsNullOrWhiteSpace(text7))
			{
				IReadOnlyList<string> deckNames = _constructedDeckCacheStore.MergeAndSave(loginCredential3.Id, format, new string[1] { text7 });
				SetConstructedDeckOptions(loginCredential3.Id, format, deckNames);
			}
			_suppressAccountGridSave = true;
			try
			{
				row.Cells["AutoRun"].Value = loginCredential3.AutoRunEnabled;
				SetAccountScheduleCells(row, loginCredential3);
				row.Cells["Note"].Value = loginCredential3.Note;
				row.Cells["AccountExpiry"].Value = FormatAccountExpiry(loginCredential3.AccountExpiresAtUtcTicks);
				row.Cells["HearthstonePath"].Value = loginCredential3.HearthstonePath;
				row.Cells["RunMode"].Value = GetAccountRunModeLabel(loginCredential3);
				row.Cells["NewcomerTutorial"].Value = loginCredential3.NewcomerTutorialEnabled;
				ConfigureAccountModeCells(row, loginCredential3);
				row.Cells["RuntimeStatus"].Value = GetAccountRuntimeStatusText(loginCredential3);
				SetAccountActionCellValues(row, loginCredential3);
			}
			finally
			{
				_suppressAccountGridSave = false;
			}
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 已保存 {GetLogAccount(loginCredential3)} 的账号运行设置：" + (loginCredential3.AutoRunEnabled ? FormatAccountSchedule(loginCredential3) : "仅手动运行") + "，模式 " + GetAccountRunModeLabel(loginCredential3) + "。");
			if (flag4 || loginCredential2.NewcomerTutorialEnabled != loginCredential3.NewcomerTutorialEnabled)
			{
				ObserveAccountConfigurationChangeAsync(loginCredential3);
			}
		}
	}

	private static string ParseAccountRunModeLabel(string? value)
	{
		if (ScriptRunMode.IsBattlegroundsDuos(value))
		{
			return "BattlegroundsDuos";
		}
		if (string.Equals(value, "地下竞技场", StringComparison.Ordinal) || string.Equals(value, "ArenaUnderground", StringComparison.OrdinalIgnoreCase))
		{
			return "ArenaUnderground";
		}
		if (string.Equals(value, "地上竞技场", StringComparison.Ordinal) || string.Equals(value, "ArenaNormal", StringComparison.OrdinalIgnoreCase))
		{
			return "ArenaNormal";
		}
		if (!string.Equals(value, "传统对战", StringComparison.Ordinal) && !string.Equals(value, "标准模式", StringComparison.Ordinal) && !string.Equals(value, "狂野模式", StringComparison.Ordinal) && !string.Equals(value, "休闲模式", StringComparison.Ordinal) && !string.Equals(value, "Constructed", StringComparison.OrdinalIgnoreCase))
		{
			return "Battlegrounds";
		}
		return "Constructed";
	}

	private static string NormalizeAccountHearthstonePathCellValue(object? value)
	{
		return value?.ToString()?.Trim() ?? "";
	}

	private static ConstructedFormat ParseAccountConstructedFormatLabel(string? value, string? fallbackValue)
	{
		return value switch
		{
			"狂野模式" => ConstructedFormat.Wild, 
			"休闲模式" => ConstructedFormat.Casual, 
			"标准模式" => ConstructedFormat.Standard, 
			_ => ConstructedSettings.ParseFormat(fallbackValue), 
		};
	}

	private static string BuildScheduleRangeValue(string? startTime, string? endTime)
	{
		return NormalizeScheduleTime(startTime) + "|" + NormalizeScheduleTime(endTime);
	}

	private static void SyncScheduleCellsFromRange(DataGridViewRow row)
	{
		DataGridView? dataGridView = row.DataGridView;
		if (dataGridView != null && dataGridView.Columns.Contains("ScheduleRange") && ScheduleRangeValue.TryParse(row.Cells["ScheduleRange"].Value?.ToString(), out string start, out string end))
		{
			row.Cells["StartTime"].Value = start;
			row.Cells["EndTime"].Value = end;
		}
	}

	private static bool TryNormalizeScheduleTime(object? value, out string normalized)
	{
		if (TimeSpan.TryParse(value?.ToString(), out var result) && result >= TimeSpan.Zero && result < TimeSpan.FromDays(1.0))
		{
			normalized = result.ToString("hh\\:mm\\:ss");
			return true;
		}
		normalized = "";
		return false;
	}

	private static string NormalizeScheduleTime(string? value)
	{
		if (!TryNormalizeScheduleTime(value, out string normalized))
		{
			return "00:00:00";
		}
		return normalized;
	}

	private async void DeleteAccountButton_Click(object? sender, EventArgs e)
	{
		IReadOnlyList<LoginCredential> checkedAccounts = GetCheckedAccounts();
		object obj;
		if (checkedAccounts.Count <= 0)
		{
			string selectedGridAccountId = GetSelectedGridAccountId();
			if (selectedGridAccountId != null)
			{
				LoginCredential loginCredential = LoginCredentialStore.LoadById(selectedGridAccountId);
				if (loginCredential != null)
				{
					obj = new LoginCredential[1] { loginCredential };
					goto IL_004f;
				}
			}
			obj = Array.Empty<LoginCredential>();
			goto IL_004f;
		}
		IReadOnlyList<LoginCredential> readOnlyList = checkedAccounts;
		goto IL_0056;
		IL_0056:
		IReadOnlyList<LoginCredential> readOnlyList2 = readOnlyList;
		if (readOnlyList2.Count != 0)
		{
			await DeleteAccountsAsync(readOnlyList2);
		}
		return;
		IL_004f:
		IReadOnlyList<LoginCredential> readOnlyList3 = (IReadOnlyList<LoginCredential>)obj;
		readOnlyList = readOnlyList3;
		goto IL_0056;
	}

	private async void AccountDeleteMenuItem_Click(object? sender, EventArgs e)
	{
		CommitAccountGridEdits();
		string selectedGridAccountId = GetSelectedGridAccountId();
		LoginCredential loginCredential = (string.IsNullOrWhiteSpace(selectedGridAccountId) ? null : LoginCredentialStore.LoadById(selectedGridAccountId));
		if (loginCredential != null)
		{
			await DeleteAccountsAsync(new LoginCredential[1] { loginCredential });
		}
	}

	private async Task DeleteAccountsAsync(IReadOnlyList<LoginCredential> accounts)
	{
		if (accounts.Count == 0)
		{
			return;
		}
		string text = ((accounts.Count == 1) ? ("删除账号 " + accounts[0].Account + "？\n对应的加密 Token 也会被删除，运行中的客户端不会被关闭。") : $"删除已勾选的 {accounts.Count} 个账号？\n{"对应的加密 Token 也会被删除，运行中的客户端不会被关闭。"}");
		if (MessageBox.Show(this, text, "删除账号", MessageBoxButtons.YesNo, MessageBoxIcon.Exclamation) != DialogResult.Yes)
		{
			return;
		}
		string originalText = deleteAccountButton.Text;
		deleteAccountButton.Enabled = false;
		deleteAccountButton.Text = "删除中...";
		try
		{
			foreach (LoginCredential account in accounts)
			{
				SetAccountRowStatus(account.Id, "正在删除账号...");
				CancelAccountStart(account.Id);
				CancelAccountRecovery(account.Id);
				if (DisarmScheduleForAccount(account.Id))
				{
					PersistScheduleArmedAccountIds();
				}
				await _accountOperations.RunAsync(account.Id, async (CancellationToken _) =>
				{
					await StopBotForAccountAsync(account.Id);
					LoginCredentialStore.DeleteAccount(account.Id);
				});
				AppendLog($"[{DateTime.Now:HH:mm:ss}] 账号已删除: {GetLogAccount(account)}。");
			}
			RefreshAccountUi();
		}
		finally
		{
			deleteAccountButton.Text = originalText;
			deleteAccountButton.Enabled = true;
		}
	}

	private void RefreshAccountsButton_Click(object? sender, EventArgs e)
	{
		string text = refreshAccountsButton.Text;
		refreshAccountsButton.Enabled = false;
		refreshAccountsButton.Text = "刷新中...";
		try
		{
			RefreshAccountUi(GetSelectedAccount()?.Id);
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 账号列表已刷新。");
		}
		finally
		{
			refreshAccountsButton.Text = text;
			refreshAccountsButton.Enabled = true;
		}
	}

	private async void BattleNetAddAccountButton_Click(object? sender, EventArgs e)
	{
		await RunWithButtonFeedbackAsync(battleNetAddAccountButton, "网页登录中...", async () =>
		{
			await OpenWebLoginForAccountAsync(null);
		});
	}

	private async Task OpenWebLoginForAccountAsync(LoginCredential? account)
	{
		accountGridView.Enabled = false;
		try
		{
			bool flag = account?.HasToken ?? false;
			using BattleNetAccountLoginForm battleNetAccountLoginForm = new BattleNetAccountLoginForm(account, LoadSettings().NewcomerTutorialEnabled);
			if (ShowBaiDialog(battleNetAccountLoginForm) != DialogResult.OK || string.IsNullOrWhiteSpace(battleNetAccountLoginForm.SavedAccountId))
			{
				RefreshAccountUi(account?.Id ?? GetSelectedAccount()?.Id);
				return;
			}
			LoginCredentialStore.SelectAccount(battleNetAccountLoginForm.SavedAccountId);
			RefreshAccountUi(battleNetAccountLoginForm.SavedAccountId);
			LoginCredential loginCredential = LoginCredentialStore.LoadById(battleNetAccountLoginForm.SavedAccountId);
			if (loginCredential != null)
			{
				string text = (flag ? (GetLogAccount(loginCredential) + " 已完成网页登录验证，原 Token 已保留。") : (GetLogAccount(loginCredential) + " 网页登录成功，首次 STS Token 已加密保存。"));
				AppendLog($"[{DateTime.Now:HH:mm:ss}] {text}");
				MessageBox.Show(this, text, "网页登录成功", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
			}
		}
		catch (Exception ex)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 内嵌网页登录处理失败: {ex.Message}");
			MessageBox.Show(this, "内嵌网页登录处理失败：" + ex.Message, "处理失败", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
		}
		finally
		{
			accountGridView.Enabled = true;
			RefreshAccountUi(account?.Id ?? GetSelectedAccount()?.Id);
			await RefreshStatusAsync();
		}
	}

	private async void SchedulerTimer_Tick(object? sender, EventArgs e)
	{
		if (_shutdownCloseInProgress || await HandleDailyPowerAsync())
		{
			return;
		}
		foreach (DataGridViewRow item in (IEnumerable)accountGridView.Rows)
		{
			if (item.Cells["Id"].Value is string key && _accountCache.TryGetValue(key, out LoginCredential value))
			{
				RefreshAccountScheduleProfileCells(item, value);
			}
		}
		ReconcileAccountClientHealth();
		if (!(await HandleGameUpdateTimerAsync()) && Volatile.Read(in _loggingModeSwitchInProgress) == 0)
		{
			ScheduleApplicationDataMaintenanceIfDue();
			if (await EnforceRuntimePolicyIfDueAsync() && _requiredUpdateVersion == null && !_updateRestartRequested && !_shutdownCloseInProgress)
			{
				await ProcessConcurrencyQueueAsync();
				await EvaluateScheduleAsync();
			}
		}
	}

	private void ScheduleApplicationDataMaintenanceIfDue()
	{
		if (DateTime.UtcNow < _nextApplicationDataMaintenanceUtc || Interlocked.Exchange(ref _applicationDataMaintenanceRunning, 1) != 0)
		{
			return;
		}
		_nextApplicationDataMaintenanceUtc = GetNextApplicationDataMaintenanceUtc(DateTime.Now);
		Task.Run(() =>
		{
			try
			{
				LogCleanupResult logCleanupResult = StartupLogMaintenance.CleanupApplicationLogs(DateTime.UtcNow);
				if (logCleanupResult.DeletedFileCount > 0 || logCleanupResult.FailureCount > 0)
				{
					AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] 定期缓存清理完成：处理 {logCleanupResult.DeletedFileCount} 个文件，释放 {FormatByteSize(logCleanupResult.FreedBytes)}" + ((logCleanupResult.FailureCount > 0) ? $"，失败 {logCleanupResult.FailureCount} 项。" : "。"));
				}
			}
			finally
			{
				Interlocked.Exchange(ref _applicationDataMaintenanceRunning, 0);
			}
		});
	}

	private void UpdateAccountResourcesCell(string accountId, AccountProgressSummary? summary)
	{
		RunOnUi(() =>
		{
			_remoteProgressByAccountId[accountId] = summary;
			foreach (DataGridViewRow item in (IEnumerable)accountGridView.Rows)
			{
				if (string.Equals(item.Cells["Id"].Value?.ToString(), accountId, StringComparison.Ordinal))
				{
					SetAccountResourcesCell(item, summary);
					accountGridView.InvalidateCell(item.Cells["AccountResources"]);
					SetAccountRanksCell(item, summary);
					accountGridView.InvalidateCell(item.Cells["AccountRanks"]);
					break;
				}
			}
		});
	}

	private static void SetAccountResourcesCell(DataGridViewRow row, AccountProgressSummary? summary)
	{
		if (row.DataGridView != null && row.DataGridView.Columns.Contains("AccountResources"))
		{
			string value = (((object)summary == null) ? "--" : Math.Max(0, summary.CurrentLevel).ToString(CultureInfo.InvariantCulture));
			string value2 = (((object)summary == null) ? "--" : Math.Max(0L, summary.Gold).ToString(CultureInfo.InvariantCulture));
			string value3 = (((object)summary != null && summary.DustAvailable) ? Math.Max(0L, summary.TotalDust).ToString(CultureInfo.InvariantCulture) : "--");
			string value4 = (((object)summary != null && summary.ArenaTicketsAvailable) ? Math.Max(0L, summary.ArenaTickets).ToString(CultureInfo.InvariantCulture) : "--");
			DataGridViewCell dataGridViewCell = row.Cells["AccountResources"];
			dataGridViewCell.Value = $"{value}级/{value2}金/{value3}粉/{value4}票";
			dataGridViewCell.Tag = summary;
			DataGridViewCell dataGridViewCell2 = dataGridViewCell;
			string toolTipText;
			if ((object)summary == null)
			{
				toolTipText = "等待客户端读取通行证等级、金币、粉尘和竞技场门票";
			}
			else
			{
				toolTipText = (summary.DustAvailable ? $"粉尘 {summary.TotalDust} = 可用 {summary.SpendableDust} + 分解多余卡牌 {summary.MassDisenchantDust}" : "等级和金币已缓存；等待客户端完成收藏数据加载后读取粉尘");
			}
			dataGridViewCell2.ToolTipText = toolTipText;
		}
	}

	private static void SetAccountRanksCell(DataGridViewRow row, AccountProgressSummary? summary)
	{
		if (row.DataGridView != null && row.DataGridView.Columns.Contains("AccountRanks"))
		{
			DataGridViewCell dataGridViewCell = row.Cells["AccountRanks"];
			dataGridViewCell.Value = "标 " + FormatCompactRank(summary?.StandardRank) + " / 狂 " + FormatCompactRank(summary?.WildRank);
			dataGridViewCell.Tag = summary;
			dataGridViewCell.ToolTipText = "炉石客户端实时读取的标准/狂野天梯段位；传说显示实时排名。";
		}
	}

	private void ApplyAccountGridColumnOrder(IReadOnlyList<string>? savedOrder)
	{
		if (accountGridView != null && !accountGridView.IsDisposed)
		{
			IReadOnlyList<string>? readOnlyList;
			if (savedOrder == null || savedOrder.Count <= 0)
			{
				IReadOnlyList<string> defaultAccountGridColumnOrder = DefaultAccountGridColumnOrder;
				readOnlyList = defaultAccountGridColumnOrder;
			}
			else
			{
				readOnlyList = savedOrder;
			}
			IReadOnlyList<string> source = readOnlyList;
			string[] array = (from name in FixedAccountGridColumnOrder.Concat(source.Where((string name) => !FixedAccountGridColumnOrder.Contains(name, StringComparer.Ordinal))).Concat(DefaultAccountGridColumnOrder).Distinct(StringComparer.Ordinal)
				where accountGridView.Columns.Contains(name)
				select name).ToArray();
			for (int num = 0; num < array.Length; num++)
			{
				accountGridView.Columns[array[num]].DisplayIndex = num;
			}
			accountGridView.Columns["Id"].Frozen = true;
			accountGridView.Columns["Selected"].Frozen = true;
			accountGridView.Columns["Sequence"].Frozen = true;
			accountGridView.Columns["Account"].Frozen = true;
			_accountGridColumnOrder = (from DataGridViewColumn column in accountGridView.Columns
				orderby column.DisplayIndex
				select column.Name).ToArray();
		}
	}

	private void AccountColumnOrderButton_Click(object? sender, EventArgs e)
	{
		CommitAndReleaseAccountGridEdit();
		AccountColumnOrderItem[] array = (from DataGridViewColumn column in accountGridView.Columns
			where column.Visible && !FixedAccountGridColumnOrder.Contains(column.Name, StringComparer.Ordinal)
			orderby column.DisplayIndex
			select new AccountColumnOrderItem(column.Name, string.IsNullOrWhiteSpace(column.HeaderText) ? column.Name : column.HeaderText)).ToArray();
		if (array.Length == 0)
		{
			return;
		}
		HashSet<string> hashSet = array.Select((AccountColumnOrderItem column) => column.Name).ToHashSet(StringComparer.Ordinal);
		string[] defaultOrder = DefaultAccountGridColumnOrder.Where(hashSet.Contains).ToArray();
		using AccountColumnOrderForm accountColumnOrderForm = new AccountColumnOrderForm(array, defaultOrder);
		if (ShowBaiDialog(accountColumnOrderForm) == DialogResult.OK)
		{
			string[] second = accountColumnOrderForm.OrderedColumnNames.ToArray();
			_accountGridColumnOrder = FixedAccountGridColumnOrder.Concat(second).Concat(from DataGridViewColumn column in accountGridView.Columns
				orderby column.DisplayIndex
				select column.Name).Distinct(StringComparer.Ordinal)
				.ToArray();
			ApplyAccountGridColumnOrder(_accountGridColumnOrder);
			SaveSettings(LoadSettings() with
			{
				AccountGridColumnOrder = _accountGridColumnOrder
			});
			accountGridView.ClearSelection();
			accountGridView.Invalidate(invalidateChildren: true);
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 账号列表列顺序已保存并应用。");
		}
	}

	internal static DateTime GetNextApplicationDataMaintenanceUtc(DateTime nowLocal)
	{
		return nowLocal.Date.AddDays(1.0).ToUniversalTime();
	}

	private async Task EvaluateScheduleAsync()
	{
		if (_schedulerBusy || _pendingPowerAction != null || IsDisposed || _hearthstoneUpdatePaused || Volatile.Read(in _loggingModeSwitchInProgress) != 0)
		{
			return;
		}
		_schedulerBusy = true;
		try
		{
			BotSettings settings = LoadSettings();
			UpdateScheduleLabels(settings);
			if (!settings.EnableRunSchedule)
			{
				await RefreshAccountClientConnectionsAsync();
				return;
			}
			IReadOnlyList<LoginCredential> accounts = LoginCredentialStore.LoadAll();
			KeyValuePair<string, DeckImportJob>[] array = _deckImports.ToArray();
			for (int i = 0; i < array.Length; i++)
			{
				KeyValuePair<string, DeckImportJob> entry = array[i];
				if (!IsBotRunning(entry.Key) && Volatile.Read(in entry.Value.Executing) == 0)
				{
					LoginCredential loginCredential = accounts.FirstOrDefault((LoginCredential a) => a.Id == entry.Key);
					if (loginCredential != null)
					{
						QueueDeckImport(loginCredential, entry.Value, null);
					}
				}
			}
			foreach (string key in _oneGameStops.Keys)
			{
				ClearUnstartedOneGameStop(key);
			}
			foreach (LoginCredential expired in accounts.Where(IsExpiredAccount))
			{
				if (expired.AutoRunEnabled || IsBotRunning(expired.Id) || IsClientRunning(expired.Id))
				{
					await StopAccountManuallyAsync(expired, closeClient: true);
				}
				SetAccountRowStatus(expired.Id, "账号已到期，等待云端归档后移除");
			}
			foreach (LoginCredential account in accounts.Where((LoginCredential item) => item.AutoRunEnabled && !IsExpiredAccount(item) && !GameAccountRestrictionClassifier.IsRestrictedState(item.GameAccountRestrictionState)))
			{
				if (HasPendingDeckImport(account.Id) || _packJobs.ContainsKey(account.Id) || HasOneGameStopRequest(account.Id) || (TryGetBotSession(account.Id, out BotAccountSession session) && session.IsScheduleStopCompletionStarted) || _concurrencyQueue.ContainsKey(account.Id) || !_scheduleArmedAccountIds.Contains(account.Id))
				{
					continue;
				}
				if (_manualScheduleResumeNotBeforeUtc.TryGetValue(account.Id, out var value))
				{
					if (DateTime.UtcNow < value)
					{
						continue;
					}
					_manualScheduleResumeNotBeforeUtc.Remove(account.Id);
					_lastAutoStartAttempts.Remove(account.Id);
				}
				if (!string.IsNullOrEmpty(account.GoldStudioMetadata))
				{
					GoldStudioRunState studioState = GetGoldStudioRunState(account);
					LogGoldStudioRunState(account, studioState);
					bool flag;
					switch (studioState)
					{
					case GoldStudioRunState.SynchronizationPending:
					{
						if (TryGetBotSession(account.Id, out BotAccountSession session2))
						{
							session2.ClearScheduleStopRequest();
						}
						continue;
					}
					case GoldStudioRunState.Finalizing:
						continue;
					case GoldStudioRunState.AuthorizationUnavailable:
					case GoldStudioRunState.JournalUnavailable:
					case GoldStudioRunState.DeckCompatibilityUnavailable:
						flag = true;
						break;
					default:
						flag = false;
						break;
					}
					if (flag)
					{
						await _accountOperations.RunAsync(account.Id, async (CancellationToken _) =>
						{
							await StopBotForAccountAsync(account.Id);
						});
						SetAccountRowStatus(account.Id, GoldStudioRunPolicy.Describe(studioState));
						continue;
					}
				}
				bool flag2 = IsAccountWithinSchedule(account, DateTime.Now.TimeOfDay);
				if (HasPendingAccountRecovery(account.Id))
				{
					if (flag2)
					{
						continue;
					}
					CancelAccountRecovery(account.Id);
				}
				if (flag2 && _accountStarts.ContainsKey(account.Id))
				{
					continue;
				}
				if (flag2 && account.HasToken)
				{
					bool botRunning = IsBotRunning(account.Id);
					LoginSchedulePeriod activePeriod = LoginCredentialStore.GetActiveSchedulePeriod(account, DateTime.Now.TimeOfDay);
					BridgeInstanceInfo bridgeInstanceInfo = await TryGetBridgeInfoAsync(account);
					if (bridgeInstanceInfo != null)
					{
						_connectedClientAccountIds.Add(account.Id);
						_managedProcessIds[account.Id] = bridgeInstanceInfo.ProcessId;
					}
					if (botRunning)
					{
						BotAccountSession session4;
						if (TryGetBotSession(account.Id, out BotAccountSession session3) && !string.Equals(session3.ScheduleProfileKey, BuildAccountScheduleProfileKey(account, activePeriod, settings), StringComparison.Ordinal))
						{
							if (session3.RequestScheduleStop())
							{
								AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 已进入新的时段，本局及结算完成后应用新模式、策略和卡组。");
							}
						}
						else if (TryGetBotSession(account.Id, out session4))
						{
							session4.ClearScheduleStopRequest();
						}
					}
					else
					{
						DateTime valueOrDefault = _lastAutoStartAttempts.GetValueOrDefault(account.Id);
						if (DateTime.Now - valueOrDefault > TimeSpan.FromSeconds(30.0))
						{
							_lastAutoStartAttempts[account.Id] = DateTime.Now;
							await StartAccountAsync(account, startBot: true, "账号定时自动启动");
						}
					}
				}
				else if (!flag2)
				{
					await _accountOperations.RunAsync(account.Id, async (CancellationToken _) =>
					{
						await StopAccountAtScheduleBoundaryAsync(account);
					}, () =>
					{
						AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 正在恢复，计划停止操作等待恢复流程完成。");
					});
				}
			}
			await RefreshAccountClientConnectionsAsync();
		}
		finally
		{
			_schedulerBusy = false;
		}
	}

	private async Task StopAccountAtScheduleBoundaryAsync(LoginCredential account)
	{
		if (!GoldStudioMayCloseClient(account))
		{
			return;
		}
		CancelAccountRecovery(account.Id);
		if (!TryGetBotSession(account.Id, out BotAccountSession session))
		{
			bool flag = _connectedClientAccountIds.Contains(account.Id) || _managedProcessIds.ContainsKey(account.Id);
			if (!flag)
			{
				flag = await TryGetBridgeInfoAsync(account) != null;
			}
			if (flag)
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} {ScheduleStopDescription(account)}，客户端未运行脚本，正在关闭客户端。");
				if (GoldStudioMayCloseClient(account))
				{
					await StopClientForAccountAsync(account);
				}
			}
			return;
		}
		if (session.Cancellation.IsCancellationRequested || !session.Client.IsRunning() || session.Snapshot.ConnectionState == ClientConnectionState.Disconnected)
		{
			await StopBotForAccountAsync(account.Id);
			if (GoldStudioMayCloseClient(account))
			{
				await StopClientForRecoveryIdentityAsync(account, session.Client);
			}
			return;
		}
		if (session.Snapshot.IsActiveGameplay || session.AwaitingSettlement)
		{
			if (session.RequestScheduleStop())
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} {ScheduleStopDescription(account)}，当前正在对局；" + "本局会继续完成，结算确认后再停止脚本并关闭客户端。");
			}
			return;
		}
		ScheduledMatchmakingCancellationState scheduledMatchmakingCancellationState = await TryCancelScheduledMatchmakingAsync(account);
		bool flag2;
		if (scheduledMatchmakingCancellationState == ScheduledMatchmakingCancellationState.Cancelled)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} {ScheduleStopDescription(account)}，" + "已通过内部取消按钮退出匹配，正在停止脚本和客户端。");
		}
		else
		{
			bool flag = (uint)(scheduledMatchmakingCancellationState - 2) <= 1u;
			flag2 = flag;
			if (!flag2)
			{
				MatchmakingActivityState matchmakingActivityState = session.Snapshot.MatchmakingActivityState;
				bool flag3 = (uint)(matchmakingActivityState - 1) <= 1u;
				flag2 = flag3;
			}
			if (flag2)
			{
				if (session.RequestScheduleStop())
				{
					AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} {ScheduleStopDescription(account)}，匹配已进入对局切换边界；" + "为避免中途退出，将等待本局完成后再停止脚本并关闭客户端。");
				}
				return;
			}
			AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} {ScheduleStopDescription(account)}，" + "当前未在对局或匹配中，正在停止脚本和客户端。");
		}
		await StopBotForAccountAsync(account.Id);
		flag2 = _connectedClientAccountIds.Contains(account.Id) || _managedProcessIds.ContainsKey(account.Id);
		if (!flag2)
		{
			flag2 = await TryGetBridgeInfoAsync(account) != null;
		}
		if (flag2 && GoldStudioMayCloseClient(account))
		{
			await StopClientForAccountAsync(account);
		}
	}

	private async Task<ScheduledMatchmakingCancellationState> TryCancelScheduledMatchmakingAsync(LoginCredential account)
	{
		UnityBridgeClient client = new UnityBridgeClient(GetPipeName(account.Id));
		BridgeResponse bridgeResponse;
		try
		{
			bridgeResponse = await client.SendAsync("matchmakingState", new { }, 5000);
		}
		catch (Exception ex)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 计划停止时暂时无法确认匹配状态：{ex.Message}");
			return ScheduledMatchmakingCancellationState.Unknown;
		}
		if (!bridgeResponse.Ok)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 计划停止时匹配状态读取失败：{bridgeResponse.Error ?? "UnityBridge 未返回成功"}");
			return ScheduledMatchmakingCancellationState.Unknown;
		}
		if (!ReadBridgeBoolean(bridgeResponse.Data, "isMatching"))
		{
			return ScheduledMatchmakingCancellationState.NotMatching;
		}
		int num = ReadBridgeInt32(bridgeResponse.Data, "popupInstanceId");
		int num2 = ReadBridgeInt32(bridgeResponse.Data, "cancelButtonInstanceId");
		if (!ReadBridgeBoolean(bridgeResponse.Data, "canCancel") || !HearthstoneMatchmakingMonitor.IsValidUnityInstanceId(num) || !HearthstoneMatchmakingMonitor.IsValidUnityInstanceId(num2))
		{
			return ScheduledMatchmakingCancellationState.Unknown;
		}
		BridgeResponse bridgeResponse2;
		try
		{
			bridgeResponse2 = await client.SendAsync("cancelMatchmaking", new
			{
				expectedPopupInstanceId = num,
				expectedCancelButtonInstanceId = num2
			}, 5000);
		}
		catch
		{
			return ScheduledMatchmakingCancellationState.TransitioningToGame;
		}
		if (!bridgeResponse2.Ok || !ReadBridgeBoolean(bridgeResponse2.Data, "accepted"))
		{
			return ScheduledMatchmakingCancellationState.TransitioningToGame;
		}
		for (int attempt = 0; attempt < 20; attempt++)
		{
			await Task.Delay(250);
			try
			{
				bridgeResponse = await client.SendAsync("matchmakingState", new { }, 5000);
				if (bridgeResponse.Ok && !ReadBridgeBoolean(bridgeResponse.Data, "isMatching"))
				{
					return ScheduledMatchmakingCancellationState.Cancelled;
				}
			}
			catch
			{
				return ScheduledMatchmakingCancellationState.Unknown;
			}
		}
		return ScheduledMatchmakingCancellationState.Unknown;
	}

	private void TryCompleteScheduledStopAfterGame(LoginCredential account, BotAccountSession session)
	{
		session.AwaitingSettlement = true;
		LoginCredential loginCredential = LoginCredentialStore.LoadById(account.Id);
		if (loginCredential == null || !RequiresScheduleBoundary(loginCredential, session))
		{
			session.ClearScheduleStopRequest();
		}
		else
		{
			session.RequestScheduleStop();
		}
	}

	private async Task CompleteScheduledStopAfterGameAsync(LoginCredential account, BotAccountSession session)
	{
		await _hearthstoneUpdateGate.WaitAsync(_recoveryCancellation.Token);
		try
		{
			await _accountOperations.RunAsync(account.Id, async (CancellationToken _) =>
			{
				if ((TryGetBotSession(account.Id, out BotAccountSession session2) ? session2 : null) == session)
				{
					await StopBotForAccountAsync(account.Id);
					LoginCredential latest = LoginCredentialStore.LoadById(account.Id);
					if (latest != null && ((latest.AutoRunEnabled && _scheduleArmedAccountIds.Contains(account.Id) && IsAccountWithinSchedule(latest, DateTime.Now.TimeOfDay)) || (session.ConfigurationChangePending && !latest.AutoRunEnabled)))
					{
						if (session.Task != null)
						{
							await session.Task.WaitAsync(TimeSpan.FromSeconds(20.0), _recoveryCancellation.Token);
						}
						AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(latest)} 结算已完成，保留炉石客户端并启动当前时段方案。");
						if (!(await StartBotForAccountWithTrafficCaptureContextAsync(latest, preserveConstructedBoxRecoveryState: false, newcomerEligibilityChecked: false, null, trafficCaptureContextAlreadyActive: false, _recoveryCancellation.Token)))
						{
							AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(latest)} 当前时段脚本未启动，请查看前置检查结果。");
						}
					}
					else if (latest?.AutoRunEnabled ?? false)
					{
						await StopClientForRecoveryIdentityAsync(latest, session.Client);
					}
				}
			}, () =>
			{
				AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 正在执行其他账号操作，" + "赛后计划停止会在该操作完成后继续。");
			}, _recoveryCancellation.Token);
		}
		catch (StartupClientRecoveryException failure)
		{
			await QueueStartupClientRecoveryAsync(account, failure, _recoveryCancellation.Token);
		}
		finally
		{
			_hearthstoneUpdateGate.Release();
		}
	}

	private static bool ReadBridgeBoolean(JsonElement data, string property)
	{
		if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty(property, out var value))
		{
			return value.ValueKind == JsonValueKind.True;
		}
		return false;
	}

	private static int ReadBridgeInt32(JsonElement data, string property)
	{
		if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(property, out var value))
		{
			return 0;
		}
		switch (value.ValueKind)
		{
		case JsonValueKind.Number:
		{
			if (value.TryGetInt32(out var value2))
			{
				return value2;
			}
			break;
		}
		case JsonValueKind.String:
		{
			if (int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
			{
				return result;
			}
			break;
		}
		}
		return 0;
	}

	private void UpdateScheduleLabels(BotSettings settings)
	{
		int configuredCount = Enumerable.Count(LoginCredentialStore.LoadAll(), (LoginCredential item) => item.AutoRunEnabled && !GameAccountRestrictionClassifier.IsRestrictedState(item.GameAccountRestrictionState));
		int armedCount = _scheduleArmedAccountIds.Count;
		string title = ((!settings.EnableRunSchedule) ? "定时限制未启用" : $"定时限制运行中 · 已接管 {armedCount}/{configuredCount}");
		RunOnUi(() =>
		{
			scheduleHomeStatusLabel.Text = title;
			scheduleHomeDetailLabel.Text = "";
			scheduleStatusLabel.Text = (settings.EnableRunSchedule ? $"账号运行时段限制已启用  ·  已接管 {armedCount}/{configuredCount}" : "账号运行时段限制未启用");
		});
	}

	private bool IsAccountWithinSchedule(LoginCredential account, TimeSpan now)
	{
		if (!string.IsNullOrEmpty(account.GoldStudioMetadata))
		{
			if (account.AutoRunEnabled)
			{
				return GoldStudioWithinSlot(account);
			}
			return false;
		}
		if (!account.AutoRunEnabled || GameAccountRestrictionClassifier.IsRestrictedState(account.GameAccountRestrictionState))
		{
			return false;
		}
		return LoginCredentialStore.IsWithinSchedule(account, now);
	}

	private static string FormatAccountSchedule(LoginCredential account)
	{
		if (!account.AutoRunEnabled)
		{
			return "仅手动";
		}
		IReadOnlyList<LoginSchedulePeriod> schedulePeriods = LoginCredentialStore.GetSchedulePeriods(account);
		if (schedulePeriods.Any((LoginSchedulePeriod period) => ParseTime(period.StartTime, TimeSpan.Zero) == ParseTime(period.EndTime, TimeSpan.Zero)))
		{
			return "全天 24 小时";
		}
		return string.Join("、", schedulePeriods.Select((LoginSchedulePeriod period) => $"{ParseTime(period.StartTime, TimeSpan.Zero):hh\\:mm\\:ss}-{ParseTime(period.EndTime, TimeSpan.Zero):hh\\:mm\\:ss}"));
	}

	private static string BuildScheduleWaitText(LoginCredential account)
	{
		TimeSpan now = DateTime.Now.TimeOfDay;
		TimeSpan value = (from period in LoginCredentialStore.GetSchedulePeriods(account)
			select ParseTime(period.StartTime, TimeSpan.Zero) into start
			orderby (!(start > now)) ? (TimeSpan.FromDays(1.0) - now + start) : (start - now)
			select start).FirstOrDefault();
		return $"当前休息中 · 下一时段 {value:hh\\:mm\\:ss}";
	}

	private static TimeSpan ParseTime(string? value, TimeSpan fallback)
	{
		if (!TimeSpan.TryParse(value, out var result))
		{
			return fallback;
		}
		return result;
	}

	private void AccountSnapshotChanged(string accountId, BotRunSnapshot snapshot, BotAccountSession sourceSession)
	{
		if (TryGetBotSession(accountId, out BotAccountSession session) && session == sourceSession)
		{
			if (session.DuplicateLoginDetected)
			{
				snapshot = snapshot with
				{
					ConnectionState = ClientConnectionState.Disconnected,
					Status = "客户端离线，等待自动重启",
					IsActiveGameplay = false
				};
			}
			session.Snapshot = snapshot;
			if (_oneGameStops.TryGetValue(accountId, out OneGameStopRequest value))
			{
				value.ObserveGameplay(snapshot.IsActiveGameplay);
			}
			TryRequestImmediateClientRecovery(accountId, session, snapshot.Status);
			UpdateWatchdogHeartbeat(accountId, snapshot);
			Interlocked.Exchange(ref _runtimeDisplayDirty, 1);
		}
	}

	private void RefreshRuntimeSnapshotUi()
	{
		if (Interlocked.Exchange(ref _runtimeDisplayDirty, 0) != 0 && !IsDisposed)
		{
			LoginCredential selectedAccount = GetSelectedAccount();
			if (selectedAccount != null && TryGetBotSession(selectedAccount.Id, out BotAccountSession session))
			{
				BotRunSnapshot snapshot = session.Snapshot;
				runtimeStatusLabel.Text = $"运行时间: {(int)snapshot.Elapsed.TotalSeconds}秒";
				sequenceStatusLabel.Text = $"局面: {snapshot.LastStateSequence}";
				decisionStatusLabel.Text = (((object)snapshot.LastDecision == null) ? "动作: -" : $"动作: {snapshot.LastDecision.Actions.Count}");
			}
			RefreshAccountRuntimeDisplay();
		}
	}

	private void SetRunningUi()
	{
		bool flag = GetRunningBotAccountIds().Count > 0;
		runModeComboBox.Enabled = !flag;
		strategyComboBox.Enabled = !flag && !IsConstructedModeSelected();
		constructedFormatComboBox.Enabled = !flag && IsConstructedModeSelected();
		constructedStrategyComboBox.Enabled = !flag && IsConstructedModeSelected();
		constructedDryRunCheckBox.Enabled = !flag && IsConstructedModeSelected();
		constructedAutoQueueCheckBox.Enabled = !flag && IsConstructedModeSelected();
		if (!flag)
		{
			UpdateRunModeUiState();
		}
		if (!accountGridView.IsDisposed)
		{
			accountGridView.Invalidate();
		}
	}

	private bool IsBotRunning(string accountId)
	{
		if (TryGetBotSession(accountId, out BotAccountSession session))
		{
			Task task = session.Task;
			if (task != null)
			{
				return !task.IsCompleted;
			}
			return false;
		}
		return false;
	}

	private bool IsNeteaseBoxChannelOwnedByAnotherAccount(string accountId)
	{
		lock (_botSessionsLock)
		{
			return _botSessions.Values.Any((BotAccountSession session) =>
			{
				if (!string.Equals(session.AccountId, accountId, StringComparison.Ordinal) && session.UsesNeteaseBoxStrategy)
				{
					Task task = session.Task;
					if (task != null)
					{
						return !task.IsCompleted;
					}
					return false;
				}
				return false;
			});
		}
	}

	private bool TryGetBotSession(string accountId, out BotAccountSession session)
	{
		lock (_botSessionsLock)
		{
			return _botSessions.TryGetValue(accountId, out session);
		}
	}

	private IReadOnlyList<string> GetRunningBotAccountIds()
	{
		lock (_botSessionsLock)
		{
			return (from item in _botSessions.Where((KeyValuePair<string, BotAccountSession> item) =>
				{
					Task task = item.Value.Task;
					return task != null && !task.IsCompleted;
				})
				select item.Key).ToArray();
		}
	}

	private bool IsManagedProcessRunning(string accountId)
	{
		if (!_managedProcessIds.TryGetValue(accountId, out var value))
		{
			return false;
		}
		try
		{
			using Process process = Process.GetProcessById(value);
			if (!process.HasExited && process.ProcessName.Equals("Hearthstone", StringComparison.OrdinalIgnoreCase) && (!TryGetBotSession(accountId, out BotAccountSession session) || session.Client.Matches(process)))
			{
				return true;
			}
		}
		catch
		{
		}
		((ICollection<KeyValuePair<string, int>>)_managedProcessIds).Remove(new KeyValuePair<string, int>(accountId, value));
		_connectedClientAccountIds.Remove(accountId);
		return false;
	}

	private void CancelAllBotSessions()
	{
		string[] array = _recoveryJobs.Keys.ToArray();
		foreach (string accountId in array)
		{
			CancelAccountRecovery(accountId);
		}
		BotAccountSession[] array2;
		lock (_botSessionsLock)
		{
			array2 = _botSessions.Values.ToArray();
		}
		BotAccountSession[] array3 = array2;
		foreach (BotAccountSession botAccountSession in array3)
		{
			CompleteAccountDetailsRuntime(botAccountSession);
			botAccountSession.Cancellation.Cancel();
		}
	}

	private static string GetLogAccount(LoginCredential account)
	{
		return EmailLoginInput.GetLogAccountLabel(account.Account) + " " + RuntimeLogFilter.AccountMarker(account.Id);
	}

	private void AppendLogThreadSafe(string message)
	{
		message = RuntimeLogFilter.PreserveMultilineScope(message);
		QueueAppLog(message);
		QueueUiLog(message);
	}

	private void AppendLog(string message)
	{
		message = RuntimeLogFilter.PreserveMultilineScope(message);
		QueueAppLog(message);
		if (_baiView != null)
		{
			_uiLogQueue.Enqueue(message);
		}
		else
		{
			AppendLogToUi(message);
		}
	}

	private void QueueAppLog(string message)
	{
		_appLogChannel.Writer.TryWrite(message);
	}

	private void QueueUiLog(string message)
	{
		_uiLogQueue.Enqueue(message);
		if (_baiView == null && Interlocked.Exchange(ref _uiLogFlushScheduled, 1) == 0)
		{
			RunOnUi(FlushUiLogQueue);
		}
	}

	private void FlushUiLogQueue()
	{
		if (_baiView != null)
		{
			for (int i = 0; i < 2000; i++)
			{
				if (!_uiLogQueue.TryDequeue(out string result))
				{
					break;
				}
				AppendBaiDisplayLog(result);
			}
			Interlocked.Exchange(ref _uiLogFlushScheduled, 0);
		}
		else
		{
			if (logTextBox.IsDisposed)
			{
				return;
			}
			StringBuilder stringBuilder = new StringBuilder();
			string result2;
			while (_uiLogQueue.TryDequeue(out result2))
			{
				AppendBaiDisplayLog(result2);
				string[] array = result2.Split('\n');
				foreach (string text in array)
				{
					if (RuntimeLogFilter.Matches(text, _logAccountId))
					{
						stringBuilder.AppendLine(RuntimeLogFilter.Display(text.TrimEnd('\r')));
					}
				}
			}
			if (stringBuilder.Length > 0)
			{
				if (logTextBox.TextLength > 200000)
				{
					logTextBox.Clear();
				}
				logTextBox.AppendText(stringBuilder.ToString());
			}
			Interlocked.Exchange(ref _uiLogFlushScheduled, 0);
			if (_baiView == null && !_uiLogQueue.IsEmpty && Interlocked.Exchange(ref _uiLogFlushScheduled, 1) == 0)
			{
				RunOnUi(FlushUiLogQueue);
			}
		}
	}

	private void AppendLogToUi(string message)
	{
		AppendBaiDisplayLog(message);
		if (logTextBox.IsDisposed)
		{
			return;
		}
		if (logTextBox.TextLength > 200000)
		{
			logTextBox.Clear();
		}
		string[] array = message.Split('\n');
		foreach (string text in array)
		{
			if (RuntimeLogFilter.Matches(text, _logAccountId))
			{
				logTextBox.AppendText(RuntimeLogFilter.Display(text.TrimEnd('\r')) + Environment.NewLine);
			}
		}
	}

	private async Task ProcessAppLogQueueAsync()
	{
		_ = 1;
		try
		{
			while (await _appLogChannel.Reader.WaitToReadAsync())
			{
				List<string> list = new List<string>(256);
				string item;
				while (list.Count < 256 && _appLogChannel.Reader.TryRead(out item))
				{
					list.Add(item);
				}
				if (list.Count != 0)
				{
					Directory.CreateDirectory(Path.GetDirectoryName(_appLogPath));
					int num = list.Sum((string message) => Encoding.UTF8.GetByteCount(message) + 2);
					RotateAppLogIfNeeded(num);
					await File.AppendAllLinesAsync(_appLogPath, list, Encoding.UTF8);
				}
			}
		}
		catch
		{
		}
	}

	private void RotateAppLogIfNeeded(long incomingBytes)
	{
		if (!File.Exists(_appLogPath) || new FileInfo(_appLogPath).Length + incomingBytes <= 10485760)
		{
			return;
		}
		string path = _appLogPath + $".{4}";
		if (File.Exists(path))
		{
			File.Delete(path);
		}
		for (int num = 3; num >= 1; num--)
		{
			string text = _appLogPath + $".{num}";
			if (File.Exists(text))
			{
				File.Move(text, _appLogPath + $".{num + 1}", overwrite: true);
			}
		}
		File.Move(_appLogPath, _appLogPath + ".1", overwrite: true);
	}

	private void RunOnUi(Action action)
	{
		if (!IsDisposed)
		{
			if (!IsHandleCreated || !InvokeRequired)
			{
				action();
			}
			else
			{
				BeginInvoke(action);
			}
		}
	}

	private async Task RunWithButtonFeedbackAsync(Button button, string busyText, Func<Task> action)
	{
		string originalText = button.Text;
		Cursor originalCursor = button.Cursor;
		button.Enabled = false;
		button.Text = busyText;
		button.Cursor = Cursors.WaitCursor;
		try
		{
			await action();
		}
		finally
		{
			if (!button.IsDisposed)
			{
				button.Text = originalText;
				button.Enabled = true;
				button.Cursor = originalCursor;
			}
		}
	}

	private bool BridgeGoldStudioEnabled()
	{
		LocalRuntimeSession localSession = _localSession;
		return ((object)localSession != null && localSession.GoldStudioEnabled) || _studioSyncClient.Enabled || _goldStudioEnabled;
	}

	private string GetPipeName(string accountId)
	{
		if (_bridgePipeNameResolver != null)
		{
			return _bridgePipeNameResolver(accountId);
		}
		string text = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_bridgePipeSessionId + "|" + accountId))).Substring(0, 24);
		string text2 = "HsAuto.UnityBridge." + _bridgePipeSessionId.Substring(0, 16) + "." + text;
		LocalRuntimeSession localSession = _localSession;
		if ((object)localSession != null && localSession.IsOnline && localSession.BridgeToken != null && localSession.BridgeSecret != null)
		{
			UnityBridgeSecurityRegistry.Register(text2, localSession.BridgeToken, localSession.BridgeSecret, localSession.ClientInstanceId, BridgeGoldStudioEnabled());
		}
		else
		{
			UnityBridgeSecurityRegistry.Remove(text2);
		}
		return text2;
	}

	private bool TryConfigureBridgeSecurity(string pipeName)
	{
		LocalRuntimeSession localSession = _localSession;
		if ((object)localSession == null || !localSession.IsOnline || localSession.BridgeToken == null || localSession.BridgeSecret == null)
		{
			return false;
		}
		UnityBridgeSecurityRegistry.Register(pipeName, localSession.BridgeToken, localSession.BridgeSecret, localSession.ClientInstanceId, BridgeGoldStudioEnabled());
		return true;
	}

	private bool EnsureHearthstoneInstallationConfigured()
	{
		if (File.Exists(HearthstoneExePath))
		{
			return true;
		}
		using FolderBrowserDialog folderBrowserDialog = new FolderBrowserDialog
		{
			Description = "请选择包含 Hearthstone.exe 的炉石传说根目录",
			UseDescriptionForTitle = true,
			ShowNewFolderButton = false,
			InitialDirectory = (Directory.Exists(_hearthstoneRoot) ? _hearthstoneRoot : Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles))
		};
		if (ShowBaiDialog(folderBrowserDialog) != DialogResult.OK)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 已取消选择炉石客户端目录。");
			return false;
		}
		string fullPath = Path.GetFullPath(folderBrowserDialog.SelectedPath);
		if (!File.Exists(Path.Combine(fullPath, "Hearthstone.exe")))
		{
			MessageBox.Show(this, "所选目录中没有 Hearthstone.exe，请选择炉石传说根目录。", "客户端目录无效", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
			return false;
		}
		_hearthstoneRoot = fullPath;
		SaveSettings(ReadSettingsFromUi() with
		{
			HearthstoneRoot = fullPath
		});
		AppendLog($"[{DateTime.Now:HH:mm:ss}] 炉石客户端目录已保存: {fullPath}");
		LogCleanupResult logCleanupResult = StartupLogMaintenance.CleanupHearthstoneLogs(fullPath, DateTime.UtcNow);
		if (logCleanupResult.DeletedFileCount > 0 || logCleanupResult.FailureCount > 0)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 炉石日志清理：删除超过 1 天的日志 {logCleanupResult.DeletedFileCount} 个，释放 {FormatByteSize(logCleanupResult.FreedBytes)}" + ((logCleanupResult.FailureCount > 0) ? $"，{logCleanupResult.FailureCount} 个文件暂时无法处理。" : "。"));
		}
		return true;
	}

	private static string ResolveHearthstoneRoot(string? configuredRoot)
	{
		List<string> list = new List<string>
		{
			Environment.GetEnvironmentVariable("HSAUTO_HEARTHSTONE_ROOT"),
			configuredRoot,
			TryGetRunningHearthstoneRoot(),
			TryGetRegisteredHearthstoneRoot(),
			Path.Combine(AppContext.BaseDirectory, "Hearthstone")
		};
		foreach (DriveInfo item in from drive in DriveInfo.GetDrives()
			where drive.DriveType == DriveType.Fixed && drive.IsReady
			select drive)
		{
			list.Add(Path.Combine(item.RootDirectory.FullName, "Hearthstone"));
			list.Add(Path.Combine(item.RootDirectory.FullName, "Games", "Hearthstone"));
			list.Add(Path.Combine(item.RootDirectory.FullName, "Game", "Hearthstone"));
			list.Add(Path.Combine(item.RootDirectory.FullName, "GameData", "Hearthstone"));
			list.Add(Path.Combine(item.RootDirectory.FullName, "Program Files", "Hearthstone"));
			list.Add(Path.Combine(item.RootDirectory.FullName, "Program Files (x86)", "Hearthstone"));
		}
		return list.Where((string path) => !string.IsNullOrWhiteSpace(path)).Select((string path) =>
		{
			try
			{
				return Path.GetFullPath(path);
			}
			catch
			{
				return "";
			}
		}).FirstOrDefault((string path) => File.Exists(Path.Combine(path, "Hearthstone.exe"))) ?? configuredRoot?.Trim() ?? "";
	}

	private static string NormalizeHearthstoneRoot(string? configuredPath)
	{
		string text = (configuredPath ?? "").Trim().Trim('"');
		if (string.IsNullOrWhiteSpace(text))
		{
			return "";
		}
		if (string.Equals(Path.GetFileName(text), "Hearthstone.exe", StringComparison.OrdinalIgnoreCase))
		{
			text = Path.GetDirectoryName(text) ?? text;
		}
		try
		{
			return Path.GetFullPath(text).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		}
		catch
		{
			return text.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		}
	}

	private static string? TryGetRegisteredHearthstoneRoot()
	{
		RegistryHive[] array = new RegistryHive[2]
		{
			RegistryHive.LocalMachine,
			RegistryHive.CurrentUser
		};
		foreach (RegistryHive hKey in array)
		{
			RegistryView[] array2 = new RegistryView[2]
			{
				RegistryView.Registry64,
				RegistryView.Registry32
			};
			foreach (RegistryView view in array2)
			{
				try
				{
					using RegistryKey registryKey = RegistryKey.OpenBaseKey(hKey, view);
					using RegistryKey registryKey2 = registryKey.OpenSubKey("SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\Hearthstone");
					string[] array3 = new string[3] { "InstallLocation", "InstallSource", "DisplayIcon" };
					foreach (string name in array3)
					{
						string text = NormalizeRegisteredHearthstonePath(registryKey2?.GetValue(name)?.ToString());
						if (text != null && File.Exists(Path.Combine(text, "Hearthstone.exe")))
						{
							return text;
						}
					}
				}
				catch
				{
				}
			}
		}
		return null;
	}

	private static string? NormalizeRegisteredHearthstonePath(string? value)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			return null;
		}
		string text = value.Trim().Trim('"');
		int num = text.LastIndexOf(",", StringComparison.Ordinal);
		if (num > 0)
		{
			string text2 = text;
			int num2 = num + 1;
			if (int.TryParse(text2.Substring(num2, text2.Length - num2), out var _))
			{
				text = text.Substring(0, num).Trim().Trim('"');
			}
		}
		if (text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
		{
			text = Path.GetDirectoryName(text) ?? "";
		}
		try
		{
			return Path.GetFullPath(text);
		}
		catch
		{
			return null;
		}
	}

	private static string? TryGetRunningHearthstoneRoot()
	{
		Process[] processesByName = Process.GetProcessesByName("Hearthstone");
		foreach (Process process in processesByName)
		{
			using (process)
			{
				try
				{
					string text = process.MainModule?.FileName;
					if (!string.IsNullOrWhiteSpace(text))
					{
						return Path.GetDirectoryName(text);
					}
				}
				catch
				{
				}
			}
		}
		return null;
	}

	private static string ResolveBridgeSourcePath()
	{
		string baseDirectory = AppContext.BaseDirectory;
		return new[]
		{
			Path.Combine(baseDirectory, UnityBridgePluginFileName),
			Path.GetFullPath(Path.Combine(baseDirectory, @"..\..\..\..\plugin-src\bin\Release\netstandard2.0", UnityBridgePluginFileName)),
			Path.GetFullPath(Path.Combine(baseDirectory, @"..\..\..\..\plugin-src\bin\Debug\netstandard2.0", UnityBridgePluginFileName)),
			Path.GetFullPath(Path.Combine(baseDirectory, @"..\..\..\..\artifacts\HsAuto-Package-win-x64", UnityBridgePluginFileName))
		}.FirstOrDefault(File.Exists) ?? throw new FileNotFoundException($"未找到 {UnityBridgePluginFileName} 插件，请先构建插件项目。");
	}

	[DllImport("user32.dll")]
	private static extern bool ShowWindow(nint hWnd, int command);

	[DllImport("user32.dll", SetLastError = true)]
	private static extern bool SetWindowPos(nint hWnd, nint insertAfter, int x, int y, int width, int height, uint flags);

	[DllImport("user32.dll")]
	private static extern bool GetWindowRect(nint hWnd, out WindowRect rect);

	[DllImport("user32.dll")]
	private static extern bool GetClientRect(nint hWnd, out WindowRect rect);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

	private bool HasPendingDeckImport(string id)
	{
		return _deckImports.ContainsKey(id);
	}

	private string GetDeckImportStrategy()
	{
		LocalRuntimeSession localSession = _localSession;
		if (localSession == null)
		{
			throw new InvalidOperationException("请先完成账号登录验证。");
		}
		return DeckImportProfilePolicy.ResolveStrategy(true, CanUseStrongAi30);
	}

	private void ReportDeckImport(string accountId, DeckImportStatus status)
	{
		_deckImportStatuses[accountId] = status;
		AppendLogThreadSafe(RuntimeLogFilter.AccountMarker(accountId) + " [导入卡组] " + status.Message);
		RunOnUi(() =>
		{
			RefreshAccountUi(accountId);
		});
	}

	private async Task<string> RequestDeckImportAsync(LoginCredential account, string text, string? name, string? requestId = null)
	{
		DeckImportInput input = DeckImportInput.Parse(text, name);
		if (!(await EnsureLicenseValidForActionAsync("静默导入卡组")))
		{
			throw new InvalidOperationException("请先完成账号登录验证。");
		}
		GetDeckImportStrategy();
		account = LoginCredentialStore.LoadById(account.Id) ?? throw new InvalidOperationException("账号已移除。");
		if (_packJobs.ContainsKey(account.Id))
		{
			throw new InvalidOperationException("账号正在开包，请稍后再导入卡组。");
		}
		if (!account.HasToken || IsExpiredAccount(account))
		{
			throw new InvalidOperationException("账号缺少Token或已到期，无法导入卡组。");
		}
		if (!string.IsNullOrEmpty(account.GoldStudioMetadata))
		{
			throw new InvalidOperationException("金币工作室账号由云端卡组预设管理，请先移出工作室托管。");
		}
		if (_pendingPowerAction != null || _stopAfterCurrentGames.ContainsKey(account.Id) || HasOneGameStopRequest(account.Id))
		{
			throw new InvalidOperationException("账号有赛后停止或电源计划，请取消该请求后再导入。");
		}
		if (requestId == null)
		{
			requestId = Guid.NewGuid().ToString("N");
		}
		if (_deckImportStatuses.TryGetValue(account.Id, out DeckImportStatus value) && value.RequestId == requestId)
		{
			return value.Message;
		}
		DeckImportJob deckImportJob = new DeckImportJob(requestId, input, IsBotRunning(account.Id), _recoveryCancellation.Token);
		if (!_deckImports.TryAdd(account.Id, deckImportJob))
		{
			deckImportJob.Cancellation.Dispose();
			throw new InvalidOperationException("此账号已有卡组导入任务，请等待完成。");
		}
		string text2 = (deckImportJob.WasRunning ? "已接受导入，等待本局和结算结束后静默创建。" : "已接受导入，正在准备炉石客户端。");
		ReportDeckImport(account.Id, new DeckImportStatus(deckImportJob.Id, "waiting", text2));
		if (!deckImportJob.WasRunning)
		{
			QueueDeckImport(account, deckImportJob, null);
		}
		return text2;
	}

	private MatchStartPreflightResult? CheckDeckImportBeforeMatch(LoginCredential account, BotAccountSession session)
	{
		if (!_deckImports.TryGetValue(account.Id, out DeckImportJob value) || value.Cancellation.IsCancellationRequested || Volatile.Read(in value.Executing) != 0)
		{
			return null;
		}
		session.Cancellation.Cancel();
		QueueDeckImport(account, value, session);
		return MatchStartPreflightResult.StopFor("本局及结算已结束，正在静默导入卡组。");
	}

	private void QueueDeckImport(LoginCredential account, DeckImportJob job, BotAccountSession? session)
	{
		if (Interlocked.Exchange(ref job.Executing, 1) == 0)
		{
			RunOnUi(async () =>
			{
				await ExecuteDeckImportAsync(account, job, session);
			});
		}
	}

	private void CancelDeckImport(string accountId)
	{
		if (_deckImports.TryGetValue(accountId, out DeckImportJob value))
		{
			value.Cancellation.Cancel();
			if (Volatile.Read(in value.Executing) == 0)
			{
				_deckImports.TryRemove(accountId, out DeckImportJob _);
				ReportDeckImport(accountId, new DeckImportStatus(value.Id, "cancelled", "卡组导入已取消，原运行配置保留。"));
				value.Cancellation.Dispose();
			}
		}
	}

	private async Task ExecuteDeckImportAsync(LoginCredential account, DeckImportJob job, BotAccountSession? expectedSession)
	{
		CancellationToken ct = job.Cancellation.Token;
		ImportedUserDeck created = null;
		int applied = 0;
		string appliedStrategy = "";
		try
		{
			_ = 5;
			try
			{
				GetDeckImportStrategy();
				if (expectedSession != null)
				{
					await _accountOperations.RunAsync(account.Id, async (CancellationToken _) =>
					{
						if ((TryGetBotSession(account.Id, out BotAccountSession session) ? session : null) != expectedSession)
						{
							throw new InvalidOperationException("账号会话已变化，请重新提交导入。");
						}
						await StopBotForAccountAsync(account.Id);
					}, null, ct);
				}
				ct.ThrowIfCancellationRequested();
				if (!IsClientRunning(account.Id))
				{
					ReportDeckImport(account.Id, new DeckImportStatus(job.Id, "starting", "正在启动炉石并等待登录…"));
					await StartAccountAsync(account, startBot: false, "静默导入卡组", ignoreScheduleWindow: true);
					ct.ThrowIfCancellationRequested();
					if (!IsClientRunning(account.Id))
					{
						CancelConcurrencyStart(account.Id);
						throw new InvalidOperationException("客户端未启动或并发名额不足，请稍后重试。");
					}
				}
				UnityBridgeClient client = new UnityBridgeClient(GetPipeName(account.Id));
				DateTime deadline = DateTime.UtcNow.AddHours(1.0);
				while (true)
				{
					ct.ThrowIfCancellationRequested();
					ManagedClientIdentity identity = GetCurrentManagedClientIdentity(account.Id);
					BridgeResponse bridgeResponse = await client.SendAsync("powerOperationState", null, 5000, ct);
					if (PowerLobbyMatches(bridgeResponse, account, identity) || (bridgeResponse.Ok && (object)identity != null && identity.StartedAtUtcTicks > 0 && identity.IsRunning() && ReadBridgeInt32(bridgeResponse.Data, "processId") == identity.ProcessId && bridgeResponse.Data.GetProperty("accountId").GetString() == account.Id && bridgeResponse.Data.GetProperty("mode").GetString() == "LOGIN"))
					{
						break;
					}
					if (DateTime.UtcNow >= deadline)
					{
						throw new TimeoutException("等待本局结束超时，请稍后重试。");
					}
					await Task.Delay(5000, ct);
				}
				await _hearthstoneUpdateGate.WaitAsync(ct);
				try
				{
					await _accountOperations.RunAsync(account.Id, async (CancellationToken _) =>
					{
						if (IsBotRunning(account.Id))
						{
							throw new InvalidOperationException("账号脚本状态发生变化，请重新提交导入。");
						}
						await PrepareDeckImportMainMenuAsync(account, client, ct);
						GetDeckImportStrategy();
						ImportedUserDeck importedUserDeck = await new UserDeckImportCoordinator(client)
						{
							Progress = (string message) =>
							{
								ReportDeckImport(account.Id, new DeckImportStatus(job.Id, "creating", message));
							}
						}.ImportAsync(job.Input, ct);
						created = importedUserDeck;
						await RefreshStartupDeckCatalogAsync(account.Id, ct);
						ct.ThrowIfCancellationRequested();
						LoginCredential loginCredential = LoginCredentialStore.LoadById(account.Id) ?? throw new InvalidOperationException("账号已移除。");
						appliedStrategy = GetDeckImportStrategy();
						applied = DeckImportProfilePolicy.Apply(loginCredential, created.Format, created.Name, appliedStrategy);
						if (applied > 0)
						{
							LoginCredentialStore.Save(loginCredential);
							_accountCache[loginCredential.Id] = loginCredential;
						}
					}, null, ct);
				}
				finally
				{
					_hearthstoneUpdateGate.Release();
				}
				ReportDeckImport(account.Id, new DeckImportStatus(job.Id, "succeeded", (applied == 0) ? ("已创建「" + created.Name + "」，没有同模式时段，原运行计划保持不变。") : $"已创建「{created.Name}」，已启用{FormatConstructedStrategyLabel(appliedStrategy)}并更新{applied}个同模式时段。", created.Name, created.DeckId));
			}
			catch (OperationCanceledException)
			{
				ReportDeckImport(account.Id, new DeckImportStatus(job.Id, "cancelled", "卡组导入已取消；已确认合成的卡牌保留在收藏中。"));
			}
			catch (Exception ex2)
			{
				ReportDeckImport(account.Id, new DeckImportStatus(job.Id, "failed", "导入失败，原运行配置保留：" + ex2.GetBaseException().Message));
			}
		}
		finally
		{
			if (!ct.IsCancellationRequested && !IsDisposed)
			{
				try
				{
					LoginCredential latest = LoginCredentialStore.LoadById(account.Id);
					if (latest != null)
					{
						if (latest.AutoRunEnabled)
						{
							ArmScheduleForAccount(latest);
						}
						if (_pendingPowerAction == null && !_stopAfterCurrentGames.ContainsKey(account.Id) && ((latest.AutoRunEnabled && IsAccountWithinSchedule(latest, DateTime.Now.TimeOfDay)) || (job.WasRunning && !latest.AutoRunEnabled)))
						{
							await StartAccountAsync(latest, startBot: true, "静默导入卡组");
						}
						else if (IsClientRunning(account.Id))
						{
							await _accountOperations.RunAsync(account.Id, async (CancellationToken _) =>
							{
								await StopClientForAccountAsync(latest);
							});
						}
					}
				}
				catch (Exception ex3)
				{
					AppendLog(RuntimeLogFilter.AccountMarker(account.Id) + " 卡组导入后恢复运行状态失败：" + ex3.Message);
				}
			}
			_deckImports.TryRemove(account.Id, out DeckImportJob _);
			job.Cancellation.Dispose();
			RefreshAccountUi(account.Id);
			try
			{
				await _studioSyncClient.ForceSyncAsync();
			}
			catch (Exception ex4)
			{
				AppendLog(RuntimeLogFilter.AccountMarker(account.Id) + " 卡组导入结果将在远程连接恢复后同步：" + ex4.Message);
			}
		}
	}

	private async Task PrepareDeckImportMainMenuAsync(LoginCredential account, UnityBridgeClient client, CancellationToken ct)
	{
		if ((uint)(await TryCancelScheduledMatchmakingAsync(account)) > 1u)
		{
			throw new InvalidOperationException("尚未确认退出匹配，未执行导入，请稍后重试。");
		}
		await WaitForAccountMainMenuAsync(account, client, "导入卡组", ct);
	}

	private async Task WaitForAccountMainMenuAsync(LoginCredential account, UnityBridgeClient client, string operation, CancellationToken ct)
	{
		MainMenuStartupCoordinator startup = new MainMenuStartupCoordinator(client);
		DateTime deadline = DateTime.UtcNow.AddMinutes(3.0);
		while (DateTime.UtcNow < deadline)
		{
			ct.ThrowIfCancellationRequested();
			BridgeResponse state;
			try
			{
				state = await client.SendAsync("mainMenuState", null, 8000, ct);
			}
			catch (Exception ex) when ((ex is TimeoutException || ex is IOException) ? true : false)
			{
				AppendLogThreadSafe(RuntimeLogFilter.AccountMarker(account.Id) + " [" + operation + "] 主界面暂未回应，继续等待启动完成。");
				await Task.Delay(1500, ct);
				continue;
			}
			if (!state.Ok)
			{
				if (state.Error?.Contains("timed out", StringComparison.OrdinalIgnoreCase) ?? false)
				{
					AppendLogThreadSafe(RuntimeLogFilter.AccountMarker(account.Id) + " [" + operation + "] 主界面暂未回应，继续等待启动完成。");
					await Task.Delay(1500, ct);
					continue;
				}
				throw new InvalidOperationException(state.Error);
			}
			if (state.Data.ValueKind != JsonValueKind.Object || !state.Data.TryGetProperty("scene", out var sceneValue) || sceneValue.ValueKind != JsonValueKind.String)
			{
				await Task.Delay(1500, ct);
				continue;
			}
			if (ReadBridgeBoolean(state.Data, "activeGameplay"))
			{
				throw new InvalidOperationException("游戏已进入对局，未执行" + operation + "。");
			}
			string text = sceneValue.GetString();
			if ((!(text == "HUB") && !(text == "LOGIN")) || 1 == 0)
			{
				await client.SendAsync("returnAccountDetailsToMainMenu", null, 8000, ct);
			}
			else if (!(await startup.TryHandleAsync(claimRewards: false, (string message) =>
			{
				AppendLogThreadSafe($"{RuntimeLogFilter.AccountMarker(account.Id)} [{operation}] {message}");
			}, ct)) && ReadBridgeBoolean(state.Data, "ready"))
			{
				return;
			}
			if (startup.StartScreenVisible)
			{
				await client.SendAsync("dismissStartScreen", null, 8000, ct);
			}
			await Task.Delay(500, ct);
		}
		throw new TimeoutException("等待炉石主界面稳定超时。");
	}

	private void ShowDeckImportDialog(string accountId)
	{
		Form dialog = new Form
		{
			Text = "导入卡组",
			StartPosition = FormStartPosition.CenterParent,
			ClientSize = new Size(620, 420),
			MinimumSize = new Size(420, 350),
			MaximizeBox = false,
			Font = new Font("Microsoft YaHei UI", 10f),
			BackColor = Color.White,
			AutoScaleMode = AutoScaleMode.Dpi
		};
		try
		{
			TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
			{
				Dock = DockStyle.Fill,
				Padding = new Padding(20),
				ColumnCount = 1,
				RowCount = 5
			};
			tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
			tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
			tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
			tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 45f));
			tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 48f));
			TextBox text = new TextBox
			{
				Name = "DeckImportText",
				Multiline = true,
				ScrollBars = ScrollBars.Vertical,
				Dock = DockStyle.Fill,
				MaxLength = 32768,
				PlaceholderText = "粘贴纯卡组代码，或含 ### 卡组名的完整分享文本"
			};
			TextBox name = new TextBox
			{
				Name = "DeckImportName",
				Dock = DockStyle.Fill,
				MaxLength = 24,
				PlaceholderText = "可选：留空使用分享名称或随机名称"
			};
			Button create = new Button
			{
				Name = "DeckImportCreate",
				Text = "创建该卡组并启用",
				Dock = DockStyle.Fill,
				BackColor = Color.FromArgb(15, 118, 110),
				ForeColor = Color.White,
				FlatStyle = FlatStyle.Flat
			};
			tableLayoutPanel.Controls.Add(new Label
			{
				AutoSize = true,
				Text = "静默创建 · 缺卡自动用粉尘合成普通版本",
				Margin = new Padding(0, 0, 0, 12)
			});
			tableLayoutPanel.Controls.Add(text);
			tableLayoutPanel.Controls.Add(new Label
			{
				AutoSize = true,
				Text = "卡组名称",
				Margin = new Padding(0, 12, 0, 4)
			});
			tableLayoutPanel.Controls.Add(name);
			tableLayoutPanel.Controls.Add(create);
			dialog.Controls.Add(tableLayoutPanel);
			create.Click += async (object? _, EventArgs _) =>
			{
				create.Enabled = false;
				try
				{
					LoginCredential account = LoginCredentialStore.LoadById(accountId) ?? throw new InvalidOperationException("账号已移除。");
					await RequestDeckImportAsync(account, text.Text, name.Text);
					dialog.Close();
				}
				catch (Exception ex)
				{
					MessageBox.Show(dialog, ex.GetBaseException().Message, "导入卡组", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
				}
				finally
				{
					create.Enabled = true;
				}
			};
			dialog.ShowDialog(this);
		}
		finally
		{
			if (dialog != null)
			{
				((IDisposable)dialog).Dispose();
			}
		}
	}

	protected override void Dispose(bool disposing)
	{
		if (disposing)
		{
			if (_trafficCaptureStore != null)
			{
				_trafficCaptureStore.DisposeAsync().AsTask().GetAwaiter()
					.GetResult();
			}
			components?.Dispose();
		}
		base.Dispose(disposing);
	}

	private void InitializeComponent()
	{
		base.SuspendLayout();
		this.components = new System.ComponentModel.Container();
		this.uiToolTip = new System.Windows.Forms.ToolTip(this.components)
		{
			AutoPopDelay = 12000,
			InitialDelay = 300,
			ReshowDelay = 120,
			ShowAlways = true
		};
		this.BackColor = HsAuto.App.Form1.AppBackColor;
		this.ForeColor = HsAuto.App.Form1.PrimaryTextColor;
		base.Icon = HsAuto.App.AppVisuals.CreateApplicationIcon();
		this.Font = new System.Drawing.Font("Microsoft YaHei UI", 9f, System.Drawing.FontStyle.Regular, System.Drawing.GraphicsUnit.Point);
		base.AutoScaleDimensions = new System.Drawing.SizeF(96f, 96f);
		base.AutoScaleMode = System.Windows.Forms.AutoScaleMode.Dpi;
		this.MinimumSize = new System.Drawing.Size(820, 600);
		System.Drawing.Rectangle workingArea = System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Cursor.Position).WorkingArea;
		float num = (float)base.DeviceDpi / 96f;
		base.ClientSize = new System.Drawing.Size(System.Math.Min(1180, System.Math.Max(640, (int)((float)workingArea.Width / num) - 96)), System.Math.Min(760, System.Math.Max(480, (int)((float)workingArea.Height / num) - 96)));
		base.StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen;
		this.Text = "HsAuto 酒馆战棋 AI";
		this.mainRootLayout = new System.Windows.Forms.TableLayoutPanel
		{
			Dock = System.Windows.Forms.DockStyle.Fill,
			BackColor = HsAuto.App.Form1.PageBackColor,
			ColumnCount = 1,
			RowCount = 4,
			Padding = new System.Windows.Forms.Padding(0)
		};
		this.mainRootLayout.RowStyles.Add(new System.Windows.Forms.RowStyle(System.Windows.Forms.SizeType.Absolute, 78f));
		this.mainRootLayout.ColumnStyles.Add(new System.Windows.Forms.ColumnStyle(System.Windows.Forms.SizeType.Percent, 100f));
		this.mainRootLayout.RowStyles.Add(new System.Windows.Forms.RowStyle(System.Windows.Forms.SizeType.Percent, 100f));
		this.mainRootLayout.RowStyles.Add(new System.Windows.Forms.RowStyle(System.Windows.Forms.SizeType.Absolute, 120f));
		this.mainRootLayout.RowStyles.Add(new System.Windows.Forms.RowStyle(System.Windows.Forms.SizeType.Absolute, 30f));
		base.Controls.Add(this.mainRootLayout);
		this.mainRootLayout.Controls.Add(this.BuildHeader(), 0, 0);
		this.mainRootLayout.Controls.Add(this.BuildTabs(), 0, 1);
		this.mainRootLayout.Controls.Add(this.BuildLogPanel(), 0, 2);
		this.mainRootLayout.Controls.Add(this.BuildStatusStrip(), 0, 3);
		this.writeActionsCheckBox = new System.Windows.Forms.CheckBox
		{
			Checked = true
		};
		this.minGoldUpgradeNumeric = new System.Windows.Forms.NumericUpDown
		{
			Minimum = 0m,
			Maximum = 10m
		};
		this.minGoldBuyNumeric = new System.Windows.Forms.NumericUpDown
		{
			Minimum = 0m,
			Maximum = 10m
		};
		base.SizeChanged += (object? _, System.EventArgs _) =>
		{
			this.UpdateResponsiveLayout();
		};
		base.DpiChanged += (object? _, System.Windows.Forms.DpiChangedEventArgs _) =>
		{
			base.BeginInvoke(() =>
			{
				this.FitWindowToWorkArea();
				this.UpdateResponsiveLayout();
				HsAuto.App.Form1.RefreshScaledContainerLayout(this);
			});
		};
		base.Shown += (object? _, System.EventArgs _) =>
		{
			this.FitWindowToWorkArea();
			this.UpdateResponsiveLayout();
		};
		base.ResumeLayout(true);
		this.UpdateResponsiveLayout();
	}

	private void UpdateResponsiveLayout()
	{
		if (_baiView == null && mainRootLayout.RowStyles.Count >= 4)
		{
			float num = (float)DeviceDpi / 96f;
			mainRootLayout.RowStyles[2].Height = Math.Clamp((float)ClientSize.Height * 0.13f, 84f * num, 140f * num);
			mainRootLayout.RowStyles[3].Height = Math.Max(30f * num, statusStrip.PreferredSize.Height);
			int width = Math.Clamp((tabControl.ClientSize.Width - 24) / Math.Max(1, tabControl.TabCount), (int)(110f * num), (int)(150f * num));
			tabControl.ItemSize = new Size(width, (int)(38f * num));
		}
	}

	private void FitWindowToWorkArea()
	{
		if (Location.X > -30000 && Location.Y > -30000 && WindowState == FormWindowState.Normal)
		{
			Rectangle workingArea = Screen.FromControl(this).WorkingArea;
			int num = (int)((float)(24 * DeviceDpi) / 96f);
			int val = Math.Max(1, workingArea.Width - num * 2);
			int val2 = Math.Max(1, workingArea.Height - num * 2);
			int num2 = ((_baiView == null) ? 820 : 560);
			int num3 = ((_baiView == null) ? 600 : 360);
			MinimumSize = new Size(Math.Min((int)((float)(num2 * DeviceDpi) / 96f), val), Math.Min((int)((float)(num3 * DeviceDpi) / 96f), val2));
			Size = new Size(Math.Min(Width, val), Math.Min(Height, val2));
			Location = new Point(Math.Clamp(Left, workingArea.Left + num, workingArea.Right - num - Width), Math.Clamp(Top, workingArea.Top + num, workingArea.Bottom - num - Height));
		}
	}

	private static void RefreshScaledContainerLayout(Control parent)
	{
		parent.PerformLayout();
		foreach (Control control in parent.Controls)
		{
			if (control.HasChildren)
			{
				RefreshScaledContainerLayout(control);
			}
		}
	}

	private Control BuildHeader()
	{
		headerPanel = new Panel
		{
			Dock = DockStyle.Fill,
			BackColor = HeaderColor,
			Padding = new Padding(28, 10, 28, 10)
		};
		TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			BackColor = HeaderColor,
			ColumnCount = 4,
			RowCount = 1,
			Margin = new Padding(0),
			Padding = new Padding(0)
		};
		tableLayoutPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		tableLayoutPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 0f));
		tableLayoutPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 0f));
		tableLayoutPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
		headerPanel.Controls.Add(tableLayoutPanel);
		FlowLayoutPanel flowLayoutPanel = new FlowLayoutPanel
		{
			Dock = DockStyle.Fill,
			BackColor = HeaderColor,
			FlowDirection = FlowDirection.TopDown,
			WrapContents = false,
			Margin = new Padding(0),
			Padding = new Padding(0)
		};
		tableLayoutPanel.Controls.Add(flowLayoutPanel, 0, 0);
		titleLabel = new Label
		{
			Dock = DockStyle.None,
			AutoSize = true,
			Font = new Font("Microsoft YaHei UI", 14f, FontStyle.Bold),
			ForeColor = PrimaryTextColor,
			Margin = new Padding(0, 1, 0, 0),
			Text = "HsAuto 酒馆战棋 AI"
		};
		flowLayoutPanel.Controls.Add(titleLabel);
		versionLabel = new Label
		{
			Dock = DockStyle.None,
			AutoSize = true,
			ForeColor = MutedTextColor,
			Margin = new Padding(1, 2, 0, 0),
			Text = "多账号自动登录 · 定时运行 · UnityBridge"
		};
		flowLayoutPanel.Controls.Add(versionLabel);
		bridgeStatusHeaderLabel = CreateHeaderBadge("桥接状态：未连接");
		bridgeStatusHeaderLabel.Visible = false;
		tableLayoutPanel.Controls.Add(bridgeStatusHeaderLabel, 1, 0);
		clientStatusLabel = CreateHeaderBadge("客户端状态：未运行");
		clientStatusLabel.Visible = false;
		tableLayoutPanel.Controls.Add(clientStatusLabel, 2, 0);
		Button button = new Button
		{
			Name = "SwitchToNewUiButton",
			Text = "切换到新版 UI",
			AutoSize = true,
			Anchor = AnchorStyles.Right,
			Padding = new Padding(10, 4, 10, 4),
			BackColor = AppVisuals.PrimaryButtonColor,
			ForeColor = AppVisuals.PrimaryButtonTextColor,
			FlatStyle = FlatStyle.Flat
		};
		button.Click += async (object? _, EventArgs _) =>
		{
			await ShowNewUiAsync();
		};
		tableLayoutPanel.Controls.Add(button, 3, 0);
		return headerPanel;
	}

	private Control BuildTabs()
	{
		tabControl = new BufferedTabControl
		{
			Dock = DockStyle.Fill,
			Appearance = TabAppearance.FlatButtons,
			ItemSize = new Size(150, 38),
			SizeMode = TabSizeMode.Fixed,
			Multiline = true,
			Padding = new Point(18, 6),
			BackColor = PageBackColor,
			Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold)
		};
		homeTab = CreateTab("账号控制台");
		accountsTab = homeTab;
		settingsTab = CreateTab("运行设置");
		accountDetailsTab = CreateTab("账号详情");
		matchHistoryTab = CreateTab("战绩统计");
		versionTab = CreateTab("版本查看");
		homeTab.AutoScroll = true;
		homeTab.AutoScrollMinSize = new Size(820, 500);
		settingsTab.AutoScroll = false;
		accountDetailsTab.AutoScroll = true;
		accountDetailsTab.AutoScrollMinSize = new Size(0, 638);
		matchHistoryTab.AutoScroll = true;
		matchHistoryTab.AutoScrollMinSize = new Size(820, 620);
		versionTab.AutoScroll = true;
		versionTab.AutoScrollMinSize = new Size(0, 680);
		tabControl.TabPages.AddRange(new TabPage[5] { accountDetailsTab, matchHistoryTab, settingsTab, homeTab, versionTab });
		tabControl.SelectedTab = homeTab;
		homeTab.Controls.Add(BuildHomePage());
		settingsTab.Controls.Add(BuildSettingsPage());
		accountDetailsTab.Controls.Add(BuildAccountDetailsPage());
		matchHistoryTab.Controls.Add(BuildMatchHistoryPage());
		versionTab.Controls.Add(BuildVersionPage());
		return tabControl;
	}

	private Control BuildVersionPage()
	{
		TableLayoutPanel page = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			BackColor = PageBackColor,
			Padding = new Padding(14, 10, 14, 10),
			ColumnCount = 3,
			RowCount = 2
		};
		page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
		page.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 960f));
		page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
		page.RowStyles.Add(new RowStyle(SizeType.Absolute, 680f));
		page.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
		Panel panel = CreateCard();
		panel.Margin = new Padding(0);
		panel.BorderStyle = BorderStyle.FixedSingle;
		page.Controls.Add(panel, 1, 0);
		page.SizeChanged += (object? _, EventArgs _) =>
		{
			int num2 = Math.Max(1, page.ClientSize.Width - page.Padding.Horizontal);
			page.ColumnStyles[1].Width = Math.Min((float)(960 * DeviceDpi) / 96f, num2);
			RefreshScaledContainerLayout(page);
		};
		TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			ColumnCount = 1,
			RowCount = 6,
			Padding = new Padding(24, 20, 24, 20)
		};
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 54f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 48f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 42f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 18f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 36f));
		panel.Controls.Add(tableLayoutPanel);
		TableLayoutPanel tableLayoutPanel2 = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			ColumnCount = 2,
			RowCount = 1,
			Margin = new Padding(0)
		};
		tableLayoutPanel2.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		tableLayoutPanel2.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150f));
		Label label = CreateSectionTitle("版本查看");
		label.Font = new Font("Microsoft YaHei UI", 13f, FontStyle.Bold);
		tableLayoutPanel2.Controls.Add(label, 0, 0);
		versionCurrentLabel = new Label
		{
			Dock = DockStyle.Fill,
			BackColor = StatusReadyBackColor,
			ForeColor = StatusReadyTextColor,
			Font = new Font("Microsoft YaHei UI", 11f, FontStyle.Bold),
			TextAlign = ContentAlignment.MiddleCenter,
			Text = "当前版本  v" + CurrentApplicationVersion
		};
		tableLayoutPanel2.Controls.Add(versionCurrentLabel, 1, 0);
		tableLayoutPanel.Controls.Add(tableLayoutPanel2, 0, 0);
		versionStatusLabel = new Label
		{
			Dock = DockStyle.Fill,
			ForeColor = MutedTextColor,
			TextAlign = ContentAlignment.MiddleLeft,
			Text = "更新检查尚未执行"
		};
		tableLayoutPanel.Controls.Add(versionStatusLabel, 0, 1);
		FlowLayoutPanel flowLayoutPanel = new FlowLayoutPanel
		{
			Dock = DockStyle.Fill,
			FlowDirection = FlowDirection.LeftToRight,
			WrapContents = false,
			Margin = new Padding(0),
			Padding = new Padding(0, 2, 0, 0)
		};
		checkForUpdatesButton = CreateButton("检查更新", PrimaryButtonColor);
		checkForUpdatesButton.Dock = DockStyle.None;
		checkForUpdatesButton.Size = new Size(150, 38);
		checkForUpdatesButton.Click += CheckForUpdatesButton_Click;
		flowLayoutPanel.Controls.Add(checkForUpdatesButton);
		tableLayoutPanel.Controls.Add(flowLayoutPanel, 0, 2);
		Panel panel2 = new Panel
		{
			Dock = DockStyle.Fill,
			BackColor = Color.FromArgb(248, 250, 252),
			BorderStyle = BorderStyle.FixedSingle,
			Padding = new Padding(18, 12, 18, 12),
			Margin = new Padding(0, 6, 0, 0)
		};
		TableLayoutPanel tableLayoutPanel3 = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			ColumnCount = 1,
			RowCount = 2,
			Margin = new Padding(0)
		};
		tableLayoutPanel3.RowStyles.Add(new RowStyle(SizeType.Absolute, 34f));
		tableLayoutPanel3.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
		panel2.Controls.Add(tableLayoutPanel3);
		Label label2 = CreateSectionTitle("近期版本更新内容");
		label2.Font = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold);
		tableLayoutPanel3.Controls.Add(label2, 0, 0);
		RichTextBox richTextBox = new RichTextBox
		{
			Dock = DockStyle.Fill,
			ReadOnly = true,
			TabStop = false,
			DetectUrls = false,
			BorderStyle = BorderStyle.None,
			BackColor = Color.FromArgb(248, 250, 252),
			ForeColor = PrimaryTextColor,
			Font = new Font("Microsoft YaHei UI", 9.25f),
			ScrollBars = RichTextBoxScrollBars.Vertical,
			WordWrap = true,
			Name = "RecentVersionNotes",
			Text = "v0.9.75-clean.6（D16）\r\n• 原生登录时自动处理协议弹窗，独立监控进程负责异常恢复。\r\n\r\nv0.9.75-clean.5（移植官方 0.9.92–0.9.97）\r\n• 账号详情支持一键开启所有可用传统卡包：确认数量后静默开包，可中途取消并记录日志。\r\n• 新增“不换友谊赛”与当前版本卡牌收藏进度统计（按品质显示，可在账号详情刷新），两项开关默认关闭，可按全部或单账号设置。\r\n• 控制台底栏新增“自动做任务”“启动后缩小炉石窗口”快捷开关；账号到期时间旁显示剩余天数；统一使用“导入账号”“导出账号”，导出默认简洁版并可切换完整版。\r\n• 启动时校验 overlay_bridge.dll 与随包插件一致，遇到外部文件或内容不一致时提示恢复；优化启动、并发及对局稳定性。\r\n• “关闭窗口进入托盘”默认关闭，已保存设置保持不变。\r\n• 同步传统对局流畅度、烧绳动画恢复、AI3.0 开局读取重试与金币号工作室大厅复核。\r\n\r\nv0.9.75-clean.4（D14 架构与稳定性更新）\r\n• 彻底退役闭源原生组件与旧网页兼容层，切换为纯托管桥接插件 overlay_bridge.dll，支持安全升级清理旧残留。\r\n• 桌面窗口与内置页面标题同步随机化，提升运行环境一致性。\r\n• 新增内存溢出异常自动识别与单账号客户端即刻恢复。\r\n• 补齐竞技场、传统与双人酒馆 AI2/AI3 直连选牌、原生读局与多时段排程保存。\r\n• 新增旅途任务完成后自动继续（全局默认关闭）、全局炉石安装目录选择与退环境新手弹窗自动关闭。\r\n• 普通盒子绑定等待放宽至 3 分钟；支持战网 401 密码错误即时提示、开局前延迟停机复核及竞技场预算即时校验。\r\n\r\nv0.9.75-clean.3（移植官方 0.9.89）\r\n• 酒馆战棋时空酒馆结束后，未购买的卡牌不再叠在普通商店上方；中文卡牌库更新至 36,803 条。\r\n• 新增每周重启电脑（全局、零点、可选星期），与每日重启二选一。\r\n• 竞技场新增购票累计金额上限，可按账号跨重启限额购买并重设额度。\r\n• 主界面稳定等待由固定 8 秒改为随机 3–8 秒。\r\n• 优化传统对局拖牌与瞄准时长，按移动距离调整；调整连续操作间隔。\r\n• 修复最强AI3.0墓地随从超过 100 个时推荐失败的问题。\r\n• 一键修复脚本时保留全局与账号奖励设置，并清理旧运行残留目录。\r\n\r\nv0.9.75\r\n• 修复已有金色、异画或钻石卡时导入卡组仍提示缺卡的问题，自动匹配已有卡牌版本。\r\n• 按账号查看或导出日志时，完整保留卡组导入的预检、合成进度和最终结果。\r\n\r\nv0.9.74\r\n• 金币号工作室登录代理支持Shadowsocks，可按IP、端口、加密方式、密码和到期时间导入。\r\n• 代理到期时间支持仅填写日期；使用Shadowsocks的设备需升级到本版本。\r\n• 兼容战网新版外服邮箱登录页面，继续沿用原有验证码处理规则。\r\n• 原有代理类型、轮换冷却及工作室账号分配继续沿用现有规则。\r\n\r\nv0.9.73\r\n• 客户端策略名称统一。\r\n• 代练智能分配选择标准、狂野或休闲模式时，默认使用最强AI3.0。\r\n• 客户端导入卡组后按当前账号策略运行。\r\n• 导入完成提示显示实际策略，同模式时段统一应用；自动开关和时段时间保持原设置。\r\n\r\nv0.9.72\r\n• 客户端右键菜单新增导入卡组，支持纯代码及含名称的分享文本，全程静默创建。\r\n• 缺卡自动用粉尘合成普通版本，粉尘不足或槽位已满时提示并保留原运行配置。\r\n• 对局中等待本局及结算结束后导入，同模式时段统一启用新卡组和最强AI3.0；时段外创建后继续等待。\r\n• 远程导入弹窗适配手机、平板与桌面，显示等待、创建及最终结果；QQ机器人支持同一导入接口。\r\n\r\nv0.9.71\r\n• 最强AI4.0更名为最强AI2.1；传统策略按基础、最强AI、2.0、2.1、3.0排序；移除狂野暗牧、偶数萨策略。\r\n• 新增每日定时重启电脑、定时关机，默认关闭；设置时间后等待全部账号本局及结算结束再执行。\r\n• 关闭窗口默认进入托盘，可在运行设置调整；托盘支持恢复窗口和退出。\r\n• 一键修复增加二次确认；取消旧运行目录的自动清理。\r\n• 账号控制台新增打完这局停止，默认使用一行一个账号的列表布局。\r\n• 账号列表按搜索条件排序，保留置顶。\r\n\r\nv0.9.70\r\n• 启动后自动清理炉石目录中旧版遗留的 .hsauto-runtime 文件夹，无需手动操作。\r\n• 后续升级不再创建这些目录；保留正在使用、尚未完成或含有未知文件的目录，避免误删。\r\n\r\nv0.9.69\r\n• 运行设置恢复紧凑布局，选项名称右对齐，开关和输入框紧邻显示。\r\n• 对应参数分别成行并统一对齐，适配不同窗口尺寸和DPI缩放，窄窗口自动调整排版。\r\n"
		};
		int num = richTextBox.Text.IndexOf("\nv0.", StringComparison.Ordinal);
		richTextBox.Select(0, (num < 0) ? richTextBox.TextLength : num);
		using (Font selectionFont = new Font(richTextBox.Font, FontStyle.Bold))
		{
			richTextBox.SelectionFont = selectionFont;
		}
		richTextBox.SelectionColor = Color.FromArgb(161, 98, 7);
		richTextBox.SelectionBackColor = Color.FromArgb(255, 247, 224);
		richTextBox.Select(0, 0);
		tableLayoutPanel3.Controls.Add(richTextBox, 0, 1);
		tableLayoutPanel.Controls.Add(panel2, 0, 3);
		Label control = new Label
		{
			Dock = DockStyle.Fill,
			ForeColor = MutedTextColor,
			TextAlign = ContentAlignment.MiddleLeft,
			Text = "版本说明保留最近 7 个版本，最新版本已突出显示。"
		};
		tableLayoutPanel.Controls.Add(control, 0, 5);
		return page;
	}

	private Control BuildHomePage()
	{
		TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			BackColor = PageBackColor,
			Padding = new Padding(14, 10, 14, 10),
			ColumnCount = 1,
			RowCount = 1
		};
		tableLayoutPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
		Panel panel = CreateCard();
		panel.Margin = new Padding(0);
		tableLayoutPanel.Controls.Add(panel, 0, 0);
		TableLayoutPanel tableLayoutPanel2 = new TableLayoutPanel
		{
			Name = "AccountListLayout",
			Dock = DockStyle.Fill,
			ColumnCount = 1,
			RowCount = 3,
			Padding = new Padding(12, 6, 12, 8)
		};
		tableLayoutPanel2.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		tableLayoutPanel2.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel2.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
		tableLayoutPanel2.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		panel.Controls.Add(tableLayoutPanel2);
		FlowLayoutPanel flowLayoutPanel = new FlowLayoutPanel
		{
			Name = "AccountToolbar",
			Dock = DockStyle.Fill,
			AutoSize = true,
			AutoSizeMode = AutoSizeMode.GrowAndShrink,
			AutoScroll = false,
			FlowDirection = FlowDirection.LeftToRight,
			WrapContents = true,
			Margin = new Padding(0),
			Padding = new Padding(0)
		};
		Label label = CreateSectionTitle("账号列表");
		label.Dock = DockStyle.None;
		label.AutoSize = false;
		label.Size = new Size(116, 34);
		flowLayoutPanel.Controls.Add(label);
		repairScriptButton = CreateButton("一键修复脚本", Color.FromArgb(126, 34, 206), 8.5f);
		repairScriptButton.Name = "RepairScriptButton";
		repairScriptButton.Padding = new Padding(2, 0, 2, 0);
		repairScriptButton.Margin = new Padding(3, 0, 3, 4);
		repairScriptButton.Dock = DockStyle.None;
		repairScriptButton.Size = new Size(128, 34);
		repairScriptButton.Click += RepairScriptButton_Click;
		uiToolTip.SetToolTip(repairScriptButton, "关闭全部炉石并清理插件与本地缓存。已保存的账号、登录凭据、远程设备绑定及远程设置都会保留，然后重启脚本客户端。");
		flowLayoutPanel.Controls.Add(repairScriptButton);
		importTokensButton = CreateButton("导入账号", PrimaryButtonColor, 8.5f);
		importTokensButton.Padding = new Padding(2, 0, 2, 0);
		importTokensButton.Margin = new Padding(3, 0, 3, 4);
		importTokensButton.Dock = DockStyle.None;
		importTokensButton.Size = new Size(108, 34);
		importTokensButton.Click += ImportTokensButton_Click;
		flowLayoutPanel.Controls.Add(importTokensButton);
		viewTokensButton = CreateButton("导出账号", SecondaryButtonColor, 8.5f);
		viewTokensButton.Padding = new Padding(2, 0, 2, 0);
		viewTokensButton.Margin = new Padding(3, 0, 3, 4);
		viewTokensButton.Dock = DockStyle.None;
		viewTokensButton.Size = new Size(108, 34);
		viewTokensButton.Click += ViewTokensButton_Click;
		flowLayoutPanel.Controls.Add(viewTokensButton);
		exportAccountsButton = CreateButton("导出所有账号信息", PrimaryButtonColor, 8.5f);
		exportAccountsButton.Padding = new Padding(2, 0, 2, 0);
		exportAccountsButton.Margin = new Padding(3, 0, 3, 4);
		exportAccountsButton.Dock = DockStyle.None;
		exportAccountsButton.Size = new Size(144, 34);
		exportAccountsButton.Click += ExportAccountsButton_Click;
		uiToolTip.SetToolTip(exportAccountsButton, "将所有账号和控制台全部列导出为 JSON，直接保存到用户桌面；客户端运行期间每天 0 点自动备份，错过后在下次启动补备份。");
		flowLayoutPanel.Controls.Add(exportAccountsButton);
		multiScheduleButton = CreateButton("设置多时段", SecondaryButtonColor, 8.5f);
		multiScheduleButton.Padding = new Padding(2, 0, 2, 0);
		multiScheduleButton.Margin = new Padding(3, 0, 3, 4);
		multiScheduleButton.Dock = DockStyle.None;
		multiScheduleButton.Size = new Size(120, 34);
		multiScheduleButton.Click += MultiScheduleButton_Click;
		flowLayoutPanel.Controls.Add(multiScheduleButton);
		accountColumnOrderButton = CreateButton("切换列排序", Color.FromArgb(109, 40, 217), 8.5f);
		accountColumnOrderButton.Name = "AccountColumnOrderButton";
		accountColumnOrderButton.Padding = new Padding(2, 0, 2, 0);
		accountColumnOrderButton.Margin = new Padding(3, 0, 3, 4);
		accountColumnOrderButton.Dock = DockStyle.None;
		accountColumnOrderButton.Size = new Size(126, 34);
		accountColumnOrderButton.Click += AccountColumnOrderButton_Click;
		uiToolTip.SetToolTip(accountColumnOrderButton, "在简易排序界面中调整除“选”和“账号”外的所有可见列，保存后立即生效并长期保留。");
		flowLayoutPanel.Controls.Add(accountColumnOrderButton);
		Button button = CreateButton("最小化并排列窗口", Color.FromArgb(14, 165, 233), 8.5f);
		button.Name = "AccountArrangeWindowsButton";
		button.Padding = new Padding(2, 0, 2, 0);
		button.Margin = new Padding(3, 0, 3, 4);
		button.Dock = DockStyle.None;
		button.Size = new Size(156, 34);
		button.Click += (object? _, EventArgs _) =>
		{
			QueueStudioWindowLayout(forceMinimum: true);
		};
		flowLayoutPanel.Controls.Add(button);
		shrinkHearthstoneWindowCheckBox = CreateCheckBox("启动后缩小炉石窗口");
		shrinkHearthstoneWindowCheckBox.Dock = DockStyle.None;
		shrinkHearthstoneWindowCheckBox.Margin = new Padding(10, 7, 6, 4);
		shrinkHearthstoneWindowCheckBox.Click += ShrinkHearthstoneWindowCheckBox_Click;
		uiToolTip.SetToolTip(shrinkHearthstoneWindowCheckBox, "勾选后，脚本每次启动炉石客户端都会解除客户端尺寸限制，并把可见客户区缩到约 144×108；不会最小化到任务栏。");
		flowLayoutPanel.Controls.Add(shrinkHearthstoneWindowCheckBox);
		autoClaimRewardTrackCheckBox = CreateCheckBox("自动领取通行证");
		autoClaimRewardTrackCheckBox.Dock = DockStyle.None;
		autoClaimRewardTrackCheckBox.Margin = new Padding(6, 7, 6, 4);
		autoClaimRewardTrackCheckBox.Click += AutoClaimRewardTrackCheckBox_Click;
		uiToolTip.SetToolTip(autoClaimRewardTrackCheckBox, "所有模式生效。匹配前先领取通行证并完成奖励收尾，再领取成就点；默认开启。");
		flowLayoutPanel.Controls.Add(autoClaimRewardTrackCheckBox);
		autoManageQuestsCheckBox = CreateCheckBox("自动做任务");
		autoManageQuestsCheckBox.Checked = true;
		autoManageQuestsCheckBox.Dock = DockStyle.None;
		autoManageQuestsCheckBox.Margin = new Padding(6, 7, 6, 4);
		autoManageQuestsCheckBox.Click += AutoManageQuestsCheckBox_Click;
		uiToolTip.SetToolTip(autoManageQuestsCheckBox, "默认开启。脚本只在对局结束后读取每日/每周任务；任务已有进度时保护，连续超过3局仍为0才自动切换。取消后不读取、不统计也不切换任务。");
		flowLayoutPanel.Controls.Add(autoManageQuestsCheckBox);
		autoClaimAchievementsCheckBox = CreateCheckBox("自动领取成就与活动奖励");
		autoClaimAchievementsCheckBox.Checked = true;
		autoClaimAchievementsCheckBox.Dock = DockStyle.None;
		autoClaimAchievementsCheckBox.Margin = new Padding(6, 7, 6, 4);
		autoClaimAchievementsCheckBox.Click += AutoClaimAchievementsCheckBox_Click;
		uiToolTip.SetToolTip(autoClaimAchievementsCheckBox, "默认开启。所有模式每局匹配前依次领取成就点、暗月宝藏免费抽奖和活动奖励；关闭后这三项均不领取。暗月宝藏与活动奖励分别最多等待20秒，超时跳过。");
		flowLayoutPanel.Controls.Add(autoClaimAchievementsCheckBox);
		startWithWindowsCheckBox = CreateCheckBox("开机自动启动");
		startWithWindowsCheckBox.Name = "StartWithWindowsCheckBox";
		startWithWindowsCheckBox.Checked = true;
		startWithWindowsCheckBox.Dock = DockStyle.None;
		startWithWindowsCheckBox.Margin = new Padding(6, 7, 6, 4);
		startWithWindowsCheckBox.CheckedChanged += StartWithWindowsCheckBox_CheckedChanged;
		uiToolTip.SetToolTip(startWithWindowsCheckBox, "默认开启。当前 Windows 用户登录后以管理员权限启动脚本；勾选自动运行的账号仍按各自时段启动。");
		flowLayoutPanel.Controls.Add(startWithWindowsCheckBox);
		neteaseBoxLegendRankPatchCheckBox = CreateCheckBox("最强AI传说3万名后推荐补丁");
		neteaseBoxLegendRankPatchCheckBox.Dock = DockStyle.None;
		neteaseBoxLegendRankPatchCheckBox.Margin = new Padding(6, 7, 6, 4);
		neteaseBoxLegendRankPatchCheckBox.Click += NeteaseBoxLegendRankPatchCheckBox_Click;
		uiToolTip.SetToolTip(neteaseBoxLegendRankPatchCheckBox, "勾选会关闭炉石传说盒子、安装官方排名推荐补丁并重新启动盒子；取消勾选会自动还原原版 DLL。");
		flowLayoutPanel.Controls.Add(neteaseBoxLegendRankPatchCheckBox);
		multiClientProcessLimitCheckBox = CreateCheckBox("破限5个炉石进程（请先关闭所有脚本和炉石）");
		multiClientProcessLimitCheckBox.Name = "MultiClientProcessLimitCheckBox";
		multiClientProcessLimitCheckBox.Checked = false;
		multiClientProcessLimitCheckBox.Dock = DockStyle.None;
		multiClientProcessLimitCheckBox.Margin = new Padding(6, 7, 6, 4);
		multiClientProcessLimitCheckBox.Click += MultiClientProcessLimitCheckBox_Click;
		uiToolTip.SetToolTip(multiClientProcessLimitCheckBox, "默认关闭；开启后关闭 BepInEx 共享 LogOutput.log，改用各进程独立异步诊断日志，从而同时运行超过 5 个炉石进程。切换不会改变任何 AI 策略。");
		flowLayoutPanel.Controls.Add(multiClientProcessLimitCheckBox);
		accountConcurrencyTipLabel = new Label
		{
			AutoSize = false,
			Size = new Size(280, 34),
			Margin = new Padding(8, 0, 0, 4),
			ForeColor = DangerButtonColor,
			AutoEllipsis = true,
			TextAlign = ContentAlignment.MiddleRight,
			Text = "并发建议：正在读取本机配置..."
		};
		flowLayoutPanel.Controls.Add(accountConcurrencyTipLabel);
		flowLayoutPanel.Controls.Add(BuildConcurrencyControl());
		concurrencyStatusLabel = new Label
		{
			Name = "ConcurrencyStatusLabel",
			AutoSize = true,
			ForeColor = MutedTextColor,
			Margin = new Padding(8, 10, 0, 4)
		};
		flowLayoutPanel.Controls.Add(concurrencyStatusLabel);
		_accountCountLabel = new Label
		{
			Name = "AccountCountLabel",
			AutoSize = true,
			ForeColor = Color.FromArgb(174, 112, 255),
			Margin = new Padding(12, 10, 0, 4),
			Text = "当前设备共添加 0 个账号"
		};
		flowLayoutPanel.Controls.Add(_accountCountLabel);
		tableLayoutPanel2.Controls.Add(flowLayoutPanel, 0, 0);
		accountGridView = new BufferedDataGridView
		{
			Name = "AccountGridView",
			Dock = DockStyle.Fill,
			BackgroundColor = CardColor,
			BorderStyle = BorderStyle.FixedSingle,
			ReadOnly = false,
			AllowUserToAddRows = false,
			AllowUserToDeleteRows = false,
			AllowUserToResizeRows = false,
			AllowUserToOrderColumns = false,
			MultiSelect = false,
			SelectionMode = DataGridViewSelectionMode.FullRowSelect,
			RowHeadersVisible = false,
			AutoGenerateColumns = false,
			EnableHeadersVisualStyles = false,
			GridColor = BorderColor,
			ShowCellToolTips = true,
			EditMode = DataGridViewEditMode.EditOnEnter,
			RowTemplate = 
			{
				Height = 38
			},
			CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
			ColumnHeadersHeight = 38,
			ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing
		};
		accountGridView.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
		{
			BackColor = Color.FromArgb(242, 244, 247),
			ForeColor = PrimaryTextColor,
			SelectionBackColor = Color.FromArgb(242, 244, 247),
			SelectionForeColor = PrimaryTextColor,
			Alignment = DataGridViewContentAlignment.MiddleCenter,
			WrapMode = DataGridViewTriState.False,
			Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold),
			Padding = new Padding(4, 0, 4, 0)
		};
		accountGridView.DefaultCellStyle = new DataGridViewCellStyle
		{
			BackColor = CardColor,
			ForeColor = PrimaryTextColor,
			SelectionBackColor = Color.FromArgb(232, 241, 255),
			SelectionForeColor = PrimaryTextColor,
			Padding = new Padding(4, 0, 4, 0)
		};
		accountGridView.AlternatingRowsDefaultCellStyle = new DataGridViewCellStyle
		{
			BackColor = Color.FromArgb(249, 250, 251),
			ForeColor = PrimaryTextColor,
			SelectionBackColor = Color.FromArgb(232, 241, 255),
			SelectionForeColor = PrimaryTextColor
		};
		accountGridView.Columns.Add(new DataGridViewTextBoxColumn
		{
			Name = "Id",
			Visible = false,
			ReadOnly = true,
			Frozen = true
		});
		accountGridView.Columns.Add(new DataGridViewCheckBoxColumn
		{
			Name = "Selected",
			HeaderText = "选",
			Width = 42,
			MinimumWidth = 42,
			ReadOnly = false,
			Frozen = true
		});
		accountGridView.Columns.Add(new DataGridViewTextBoxColumn
		{
			Name = "Sequence",
			HeaderText = "序号",
			Width = 55,
			MinimumWidth = 50,
			ReadOnly = true,
			Frozen = true,
			SortMode = DataGridViewColumnSortMode.NotSortable
		});
		accountGridView.Columns.Add(new DataGridViewTextBoxColumn
		{
			Name = "Account",
			HeaderText = "账号",
			Width = 190,
			MinimumWidth = 170,
			ReadOnly = false,
			Frozen = true
		});
		accountGridView.Columns.Add(new DataGridViewTextBoxColumn
		{
			Name = "Region",
			HeaderText = "区域",
			Width = 58,
			MinimumWidth = 58,
			ReadOnly = true
		});
		accountGridView.Columns.Add(new DataGridViewTextBoxColumn
		{
			Name = "Token",
			HeaderText = "登录",
			Width = 64,
			MinimumWidth = 64,
			ReadOnly = true
		});
		accountGridView.Columns.Add(new DataGridViewTextBoxColumn
		{
			Name = "Note",
			HeaderText = "备注",
			AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
			FillWeight = 80f,
			MinimumWidth = 128,
			MaxInputLength = 120,
			DefaultCellStyle = new DataGridViewCellStyle
			{
				BackColor = InputColor,
				ForeColor = PrimaryTextColor,
				SelectionBackColor = Color.FromArgb(232, 241, 255),
				SelectionForeColor = PrimaryTextColor,
				Padding = new Padding(5, 0, 5, 0)
			}
		});
		accountGridView.Columns.Add(new DataGridViewTextBoxColumn
		{
			Name = "AccountExpiry",
			HeaderText = "账号到期时间",
			Width = 210,
			MinimumWidth = 185,
			MaxInputLength = 32,
			ToolTipText = "可选；输入本地时间，例如 2026-09-28 12:00:00，留空不显示",
			DefaultCellStyle = new DataGridViewCellStyle
			{
				BackColor = InputColor,
				ForeColor = DangerButtonColor,
				SelectionBackColor = Color.FromArgb(255, 235, 238),
				SelectionForeColor = DangerButtonColor,
				Padding = new Padding(5, 0, 5, 0)
			}
		});
		accountGridView.Columns.Add(new DataGridViewCheckBoxColumn
		{
			Name = "AutoRun",
			HeaderText = "自动",
			Width = 58,
			MinimumWidth = 58
		});
		accountGridView.Columns.Add(new DataGridViewTextBoxColumn
		{
			Name = "StartTime",
			Visible = false
		});
		accountGridView.Columns.Add(new DataGridViewTextBoxColumn
		{
			Name = "EndTime",
			Visible = false
		});
		ScheduleRangeColumn scheduleRangeColumn = new ScheduleRangeColumn
		{
			Name = "ScheduleRange",
			HeaderText = "启停时间",
			Width = 214,
			MinimumWidth = 198,
			SortMode = DataGridViewColumnSortMode.NotSortable
		};
		scheduleRangeColumn.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;
		scheduleRangeColumn.DefaultCellStyle = new DataGridViewCellStyle
		{
			BackColor = InputColor,
			ForeColor = PrimaryTextColor,
			SelectionBackColor = Color.FromArgb(232, 241, 255),
			SelectionForeColor = PrimaryTextColor,
			Alignment = DataGridViewContentAlignment.MiddleCenter,
			Padding = new Padding(3, 0, 3, 0)
		};
		accountGridView.Columns.Add(scheduleRangeColumn);
		DataGridViewButtonColumn dataGridViewButtonColumn = new DataGridViewButtonColumn
		{
			Name = "ScriptToggle",
			HeaderText = "脚本",
			Text = "开脚本",
			UseColumnTextForButtonValue = true,
			Width = 84,
			MinimumWidth = 84,
			FlatStyle = FlatStyle.Flat
		};
		dataGridViewButtonColumn.DefaultCellStyle = CreateActionButtonCellStyle();
		accountGridView.Columns.Add(dataGridViewButtonColumn);
		DataGridViewButtonColumn dataGridViewButtonColumn2 = new DataGridViewButtonColumn
		{
			Name = "ClientToggle",
			HeaderText = "炉石",
			Text = "开炉石",
			UseColumnTextForButtonValue = true,
			Width = 84,
			MinimumWidth = 84,
			FlatStyle = FlatStyle.Flat
		};
		dataGridViewButtonColumn2.DefaultCellStyle = CreateActionButtonCellStyle();
		accountGridView.Columns.Add(dataGridViewButtonColumn2);
		accountGridView.Columns.Add(new DataGridViewTextBoxColumn
		{
			Name = "AccountResources",
			HeaderText = "等级/金币/粉尘/门票",
			Width = 248,
			MinimumWidth = 224,
			ReadOnly = true,
			SortMode = DataGridViewColumnSortMode.NotSortable,
			DefaultCellStyle = new DataGridViewCellStyle
			{
				Alignment = DataGridViewContentAlignment.MiddleCenter,
				Padding = new Padding(3, 0, 3, 0)
			}
		});
		accountGridView.Columns.Add(new DataGridViewTextBoxColumn
		{
			Name = "AccountRanks",
			HeaderText = "标准/狂野",
			Width = 210,
			MinimumWidth = 180,
			ReadOnly = true,
			SortMode = DataGridViewColumnSortMode.NotSortable,
			DefaultCellStyle = new DataGridViewCellStyle
			{
				Alignment = DataGridViewContentAlignment.MiddleCenter,
				Padding = new Padding(3, 0, 3, 0)
			}
		});
		accountGridView.Columns.Add(new DataGridViewTextBoxColumn
		{
			Name = "RuntimeStatus",
			HeaderText = "状态",
			Width = 148,
			MinimumWidth = 120,
			ReadOnly = true
		});
		DataGridViewComboBoxColumn dataGridViewComboBoxColumn = new DataGridViewComboBoxColumn
		{
			Name = "RunMode",
			HeaderText = "脚本模式",
			Width = 116,
			MinimumWidth = 108,
			FlatStyle = FlatStyle.Flat,
			DisplayStyle = DataGridViewComboBoxDisplayStyle.ComboBox,
			DefaultCellStyle = CreateAccountSelectorCellStyle(RunModeSelectorBackColor, RunModeSelectorTextColor, RunModeSelectorSelectionColor)
		};
		ApplyAccountSelectorHeaderStyle(dataGridViewComboBoxColumn, RunModeSelectorBackColor, RunModeSelectorTextColor);
		dataGridViewComboBoxColumn.Items.AddRange(GetAvailableAccountRunModeLabels());
		accountGridView.Columns.Add(dataGridViewComboBoxColumn);
		EditableComboBoxColumn editableComboBoxColumn = new EditableComboBoxColumn
		{
			Name = "ConstructedDeck",
			HeaderText = "卡组选择",
			Width = 148,
			MinimumWidth = 132,
			FlatStyle = FlatStyle.Flat,
			DisplayStyle = DataGridViewComboBoxDisplayStyle.ComboBox,
			DefaultCellStyle = CreateAccountSelectorCellStyle(DeckSelectorBackColor, DeckSelectorTextColor, DeckSelectorSelectionColor)
		};
		ApplyAccountSelectorHeaderStyle(editableComboBoxColumn, DeckSelectorBackColor, DeckSelectorTextColor);
		editableComboBoxColumn.HeaderCell.ToolTipText = "输入卡组名称（支持纯数字）；按位置选择时使用“第 N 副卡组”。";
		accountGridView.Columns.Add(editableComboBoxColumn);
		DataGridViewComboBoxColumn dataGridViewComboBoxColumn2 = new DataGridViewComboBoxColumn
		{
			Name = "AccountStrategy",
			HeaderText = "策略",
			Width = 132,
			MinimumWidth = 124,
			FlatStyle = FlatStyle.Flat,
			DisplayStyle = DataGridViewComboBoxDisplayStyle.ComboBox,
			DefaultCellStyle = CreateAccountSelectorCellStyle(StrategySelectorBackColor, StrategySelectorTextColor, StrategySelectorSelectionColor)
		};
		ApplyAccountSelectorHeaderStyle(dataGridViewComboBoxColumn2, StrategySelectorBackColor, StrategySelectorTextColor);
		dataGridViewComboBoxColumn2.Items.Add("传统基础");
		dataGridViewComboBoxColumn2.Items.Add("最强AI");
		dataGridViewComboBoxColumn2.Items.Add("最强AI2.0");
		dataGridViewComboBoxColumn2.Items.Add("最强AI2.1");
		dataGridViewComboBoxColumn2.Items.Add("最强AI3.0");
		accountGridView.Columns.Add(dataGridViewComboBoxColumn2);
		accountGridView.Columns.Add(new DataGridViewCheckBoxColumn
		{
			Name = "NewcomerTutorial",
			HeaderText = "新手教程",
			ToolTipText = "是否启用新手教程；默认关闭，完成学徒路线后自动关闭并恢复原脚本模式",
			Width = 78,
			MinimumWidth = 78
		});
		DataGridViewButtonColumn dataGridViewButtonColumn3 = new DataGridViewButtonColumn
		{
			Name = "RefreshToken",
			HeaderText = "网页",
			Text = "网页登录",
			UseColumnTextForButtonValue = true,
			Width = 88,
			MinimumWidth = 88,
			FlatStyle = FlatStyle.Flat
		};
		dataGridViewButtonColumn3.DefaultCellStyle = CreateActionButtonCellStyle();
		accountGridView.Columns.Add(dataGridViewButtonColumn3);
		accountGridView.Columns.Add(new DataGridViewTextBoxColumn
		{
			Name = "HearthstonePath",
			HeaderText = "炉石启动路径（留空使用默认）",
			Width = 260,
			MaxInputLength = 520,
			DefaultCellStyle = new DataGridViewCellStyle
			{
				BackColor = InputColor,
				ForeColor = PrimaryTextColor,
				SelectionBackColor = Color.FromArgb(232, 241, 255),
				SelectionForeColor = PrimaryTextColor,
				Padding = new Padding(5, 0, 5, 0)
			}
		});
		accountGridView.CurrentCellDirtyStateChanged += AccountGridView_CurrentCellDirtyStateChanged;
		accountGridView.CellValueChanged += AccountGridView_CellValueChanged;
		accountGridView.CellEnter += AccountGridView_CellEnter;
		accountGridView.CellEndEdit += AccountGridView_CellEndEdit;
		accountGridView.CellValidating += AccountGridView_CellValidating;
		accountGridView.MouseDown += AccountGridView_MouseDown;
		accountGridView.CellContentClick += AccountGridView_CellContentClick;
		accountGridView.EditingControlShowing += AccountGridView_EditingControlShowing;
		accountGridView.ColumnHeaderMouseClick += AccountGridView_ColumnHeaderMouseClick;
		accountGridView.CellBeginEdit += BeginAccountNameEdit;
		accountGridView.CellEndEdit += EndAccountNameEdit;
		accountGridView.RowsAdded += (object? _, DataGridViewRowsAddedEventArgs _) =>
		{
			UpdateAccountCountAndSequence();
		};
		accountGridView.RowsRemoved += (object? _, DataGridViewRowsRemovedEventArgs _) =>
		{
			UpdateAccountCountAndSequence();
		};
		accountGridView.Sorted += (object? _, EventArgs _) =>
		{
			UpdateAccountCountAndSequence();
		};
		accountGridView.CellFormatting += AccountGridView_CellFormatting;
		accountGridView.CellPainting += AccountGridView_CellPainting;
		accountGridView.RowPostPaint += AccountGridView_OneGameStopRowPostPaint;
		accountGridView.DataError += AccountGridView_DataError;
		accountRowContextMenu = new ContextMenuStrip(components)
		{
			ShowImageMargin = false,
			Font = new Font("Microsoft YaHei UI", 9f),
			BackColor = Color.White
		};
		accountMoveTopMenuItem = new ToolStripMenuItem("置顶");
		accountFocusMenuItem = new ToolStripMenuItem("聚焦")
		{
			ForeColor = PrimaryButtonColor,
			Padding = new Padding(12, 7, 12, 7)
		};
		accountFocusMenuItem.Click += AccountFocusMenuItem_Click;
		accountStopAfterOneGameMenuItem = new ToolStripMenuItem("本账号打完一局停止");
		accountStopAfterOneGameMenuItem.Click += AccountStopAfterOneGameMenuItem_Click;
		_importDeckMenuItem = new ToolStripMenuItem("导入卡组（卡组代码）");
		_importDeckMenuItem.Click += (object? _, EventArgs _) =>
		{
			if (_importDeckMenuItem.Tag is string accountId)
			{
				ShowDeckImportDialog(accountId);
			}
		};
		accountRowContextMenu.ShowItemToolTips = true;
		accountRowContextMenu.Padding = new Padding(5);
		accountMoveUpMenuItem = new ToolStripMenuItem("上移");
		accountMoveDownMenuItem = new ToolStripMenuItem("下移");
		accountDeleteMenuItem = new ToolStripMenuItem("删除")
		{
			ForeColor = DangerButtonColor
		};
		accountMoveTopMenuItem.Click += AccountMoveTopMenuItem_Click;
		accountMoveUpMenuItem.Click += AccountMoveUpMenuItem_Click;
		accountMoveDownMenuItem.Click += AccountMoveDownMenuItem_Click;
		accountDeleteMenuItem.Click += AccountDeleteMenuItem_Click;
		accountRestrictedTopMenuItem = new ToolStripMenuItem("封禁账号置顶");
		accountRestrictedBottomMenuItem = new ToolStripMenuItem("封禁账号置底");
		accountRestrictedTopMenuItem.Click += (object? _, EventArgs _) =>
		{
			SetRestrictedAccountPlacement(atBottom: false);
		};
		accountRestrictedBottomMenuItem.Click += (object? _, EventArgs _) =>
		{
			SetRestrictedAccountPlacement(atBottom: true);
		};
		ToolStripMenuItem toolStripMenuItem = new ToolStripMenuItem("封禁账号排序");
		toolStripMenuItem.DropDownItems.AddRange(new ToolStripItem[2] { accountRestrictedTopMenuItem, accountRestrictedBottomMenuItem });
		accountRowContextMenu.Items.AddRange(new ToolStripItem[10]
		{
			accountFocusMenuItem,
			accountStopAfterOneGameMenuItem,
			_importDeckMenuItem,
			new ToolStripSeparator(),
			accountMoveTopMenuItem,
			accountMoveUpMenuItem,
			accountMoveDownMenuItem,
			accountDeleteMenuItem,
			new ToolStripSeparator(),
			toolStripMenuItem
		});
		foreach (ToolStripMenuItem item in accountRowContextMenu.Items.OfType<ToolStripMenuItem>())
		{
			item.Padding = new Padding(12, 7, 12, 7);
		}
		tableLayoutPanel2.Controls.Add(accountGridView, 0, 1);
		FlowLayoutPanel flowLayoutPanel2 = new FlowLayoutPanel
		{
			Name = "AccountFooterToolbar",
			Dock = DockStyle.Fill,
			AutoSize = true,
			AutoSizeMode = AutoSizeMode.GrowAndShrink,
			AutoScroll = false,
			FlowDirection = FlowDirection.LeftToRight,
			WrapContents = true,
			Margin = new Padding(0),
			Padding = new Padding(0)
		};
		startAllAccountsButton = CreateButton("启动勾选账号", PrimaryButtonColor);
		startAllAccountsButton.Dock = DockStyle.None;
		startAllAccountsButton.Size = new Size(188, 38);
		startAllAccountsButton.Click += StartAllAccountsButton_Click;
		battleNetAddAccountButton = CreateButton("添加游戏账号", PrimaryButtonColor);
		battleNetAddAccountButton.Dock = DockStyle.None;
		battleNetAddAccountButton.Size = new Size(188, 38);
		battleNetAddAccountButton.Click += BattleNetAddAccountButton_Click;
		deleteAccountButton = CreateButton("删除账号", DangerButtonColor);
		deleteAccountButton.Dock = DockStyle.None;
		deleteAccountButton.Size = new Size(160, 38);
		deleteAccountButton.Click += DeleteAccountButton_Click;
		refreshAccountsButton = CreateButton("刷新列表", SecondaryButtonColor);
		refreshAccountsButton.Dock = DockStyle.None;
		refreshAccountsButton.Size = new Size(160, 38);
		refreshAccountsButton.Click += RefreshAccountsButton_Click;
		flowLayoutPanel2.Controls.Add(startAllAccountsButton);
		flowLayoutPanel2.Controls.Add(battleNetAddAccountButton);
		_emailLoginButton = CreateButton("邮箱密码批量登录", Color.FromArgb(117, 50, 211));
		_emailLoginButton.Dock = DockStyle.None;
		_emailLoginButton.Size = new Size(188, 38);
		_emailLoginButton.Click += EmailLoginButton_Click;
		flowLayoutPanel2.Controls.Add(_emailLoginButton);
		flowLayoutPanel2.Controls.Add(deleteAccountButton);
		flowLayoutPanel2.Controls.Add(refreshAccountsButton);
		tableLayoutPanel2.Controls.Add(flowLayoutPanel2, 0, 2);
		return tableLayoutPanel;
	}

	private Control BuildSettingsPage()
	{
		TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			BackColor = PageBackColor,
			Padding = new Padding(14, 10, 14, 10),
			ColumnCount = 1,
			RowCount = 2
		};
		tableLayoutPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 52f));
		TableLayoutPanel tableLayoutPanel2 = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			ColumnCount = 1,
			RowCount = 2,
			Margin = new Padding(0)
		};
		tableLayoutPanel2.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		tableLayoutPanel2.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel2.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
		tableLayoutPanel.Controls.Add(tableLayoutPanel2, 0, 0);
		BuildClientStatusCard().Visible = false;
		Panel panel = CreateCard();
		panel.Margin = new Padding(0);
		panel.AutoScroll = true;
		panel.Name = "SettingsScrollViewport";
		tableLayoutPanel2.Controls.Add(panel, 0, 1);
		TableLayoutPanel tableLayoutPanel3 = new TableLayoutPanel
		{
			Dock = DockStyle.Top,
			AutoSize = true,
			AutoSizeMode = AutoSizeMode.GrowAndShrink,
			ColumnCount = 1,
			RowCount = 10,
			Padding = new Padding(18, 12, 18, 12)
		};
		tableLayoutPanel3.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		tableLayoutPanel3.RowStyles.Add(new RowStyle(SizeType.Absolute, 0f));
		tableLayoutPanel3.RowStyles.Add(new RowStyle(SizeType.Absolute, 0f));
		tableLayoutPanel3.RowStyles.Add(new RowStyle(SizeType.Absolute, 38f));
		tableLayoutPanel3.RowStyles.Add(new RowStyle(SizeType.Absolute, 42f));
		tableLayoutPanel3.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel3.RowStyles.Add(new RowStyle(SizeType.Absolute, 34f));
		tableLayoutPanel3.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel3.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel3.RowStyles.Add(new RowStyle(SizeType.Absolute, 34f));
		tableLayoutPanel3.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		panel.Controls.Add(tableLayoutPanel3);
		tableLayoutPanel3.Controls.Add(CreateSectionTitle("脚本策略"), 0, 2);
		tableLayoutPanel3.Controls.Add(new Label
		{
			Dock = DockStyle.Fill,
			ForeColor = MutedTextColor,
			TextAlign = ContentAlignment.MiddleLeft,
			Text = "基础操作已按推荐配置固定启用；这里只保留需要按使用场景调整的策略项。"
		}, 0, 3);
		dryRunCheckBox = CreateCheckBox("演练模式（不操作）");
		autoNavigateCheckBox = CreateCheckBox("自动进入战棋");
		spendAllGoldCheckBox = CreateCheckBox("自动花完金币");
		autoEndTurnCheckBox = CreateCheckBox("金币花完等待下一回合");
		autoEndTurnCheckBox.Checked = true;
		autoEndTurnCheckBox.AutoCheck = false;
		allowBuyCheckBox = CreateCheckBox("允许购买");
		allowSellCheckBox = CreateCheckBox("允许出售");
		allowSpellsCheckBox = CreateCheckBox("允许法术");
		allowUpgradeCheckBox = CreateCheckBox("允许升本");
		allowDiscoverCheckBox = CreateCheckBox("允许发现");
		executeBridgeCheckBox = CreateCheckBox("启用 UnityBridge");
		reconnectDiagnosticsCheckBox = CreateCheckBox("启用离线诊断日志");
		strongAiDiagnosticsCheckBox = CreateCheckBox("最强AI诊断日志（排查问题时开启）");
		uiToolTip.SetToolTip(strongAiDiagnosticsCheckBox, "记录最强AI盒子/CEF 版本、权限和内存扫描详情。默认关闭，仅排查问题时开启。");
		newcomerTutorialCheckBox = CreateCheckBox("启用新手教程（所有账号默认）");
		automaticUpdateInstallCheckBox = CreateCheckBox("自动安装脚本更新（全局，默认关闭）");
		automaticUpdateInstallCheckBox.Click += AutomaticUpdateInstallCheckBox_Click;
		uiToolTip.SetToolTip(automaticUpdateInstallCheckBox, "开启后发现新版即停止脚本和炉石并自动安装；关闭后仍可手动更新，并保留强制更新。");
		newcomerTutorialCheckBox.Click += NewcomerTutorialCheckBox_Click;
		uiToolTip.SetToolTip(newcomerTutorialCheckBox, "默认关闭。切换时同步所有现有账号，并作为以后新增账号的默认值；每个账号完成后独立退出新手流程。");
		strongAiHumanizedPacingCheckBox = CreateCheckBox("最强AI拟人");
		strongAiHumanizedPacingCheckBox.Name = "StrongAiHumanizedPacingCheckBox";
		strongAiHumanizedPacingCheckBox.Checked = true;
		strongAiHumanizedPacingCheckBox.Dock = DockStyle.None;
		strongAiHumanizedPacingCheckBox.Margin = new Padding(4, 2, 22, 2);
		uiToolTip.SetToolTip(strongAiHumanizedPacingCheckBox, "适用于传统最强AI、最强AI2.0、最强AI3.0、最强AI2.1和竞技场更强AI、更强AI2.0、更强AI3.0：换牌和连续攻击不增加等待；我方回合会先等右侧抽牌入手，普通连续操作随机等待0.5~1.2秒，烧绳立即放行。");
		ai3BoxSamplingWaitCheckBox = CreateCheckBox("最强AI3.0操作速度间隔");
		ai3BoxSamplingWaitCheckBox.Name = "Ai3BoxSamplingWaitCheckBox";
		ai3BoxSamplingWaitCheckBox.Checked = true;
		ai3BoxSamplingWaitCheckBox.Dock = DockStyle.None;
		ai3BoxSamplingWaitCheckBox.Margin = new Padding(4, 2, 4, 2);
		ai3BoxSamplingWaitSecondsNumeric = CreateNumeric(0m, 2m, 0.1m);
		ai3BoxSamplingWaitSecondsNumeric.Name = "Ai3BoxSamplingWaitSecondsNumeric";
		ai3BoxSamplingWaitSecondsNumeric.DecimalPlaces = 1;
		ai3BoxSamplingWaitSecondsNumeric.Value = 1.2m;
		ai3BoxSamplingWaitSecondsNumeric.Width = 76;
		ai3BoxSamplingWaitSecondsNumeric.Margin = new Padding(2, 1, 4, 2);
		ai3BoxSamplingWaitCheckBox.CheckedChanged += (object? _, EventArgs _) =>
		{
			ai3BoxSamplingWaitSecondsNumeric.Enabled = ai3BoxSamplingWaitCheckBox.Checked;
		};
		uiToolTip.SetToolTip(ai3BoxSamplingWaitCheckBox, "默认开启、1.2秒，与0.9.63保持一致；适用于传统最强AI3.0和竞技场更强AI3.0。可调整为0～2秒或关闭，烧绳和连续随从攻击沿用原有跳过规则。");
		uiToolTip.SetToolTip(ai3BoxSamplingWaitSecondsNumeric, "默认开启、1.2秒，与0.9.63保持一致；适用于传统最强AI3.0和竞技场更强AI3.0。可调整为0～2秒或关闭，烧绳和连续随从攻击沿用原有跳过规则。");
		clientDisconnectAutoRecoveryCheckBox = CreateCheckBox("被顶下线自动重启");
		clientDisconnectAutoRecoveryCheckBox.Name = "ClientDisconnectAutoRecoveryCheckBox";
		clientDisconnectAutoRecoveryCheckBox.Checked = true;
		clientDisconnectAutoRecoveryCheckBox.Dock = DockStyle.None;
		clientDisconnectAutoRecoveryCheckBox.Margin = new Padding(4, 2, 4, 2);
		clientDisconnectRecoveryDelaySecondsNumeric = CreateNumeric(5m, 3600m, 5m);
		clientDisconnectRecoveryDelaySecondsNumeric.Name = "ClientDisconnectRecoveryDelaySecondsNumeric";
		clientDisconnectRecoveryDelaySecondsNumeric.Value = 30m;
		clientDisconnectRecoveryDelaySecondsNumeric.Width = 76;
		clientDisconnectRecoveryDelaySecondsNumeric.Margin = new Padding(2, 1, 4, 2);
		clientDisconnectAutoRecoveryCheckBox.CheckedChanged += ClientDisconnectRecoverySettingChanged;
		clientDisconnectRecoveryDelaySecondsNumeric.ValueChanged += ClientDisconnectRecoverySettingChanged;
		uiToolTip.SetToolTip(clientDisconnectAutoRecoveryCheckBox, "默认开启。同账号被其他客户端顶下线并持续达到设置时间后，只重启该账号的炉石客户端和脚本；期间恢复在线会取消重启。");
		uiToolTip.SetToolTip(clientDisconnectRecoveryDelaySecondsNumeric, "被顶下线后等待多少秒再自动重启。默认 30 秒，可设置 5 到 3600 秒。");
		FlowLayoutPanel flowLayoutPanel = new FlowLayoutPanel
		{
			Name = "BasicOperationsLayout",
			Dock = DockStyle.Top,
			AutoSize = true,
			AutoSizeMode = AutoSizeMode.GrowAndShrink,
			AutoScroll = false,
			FlowDirection = FlowDirection.LeftToRight,
			WrapContents = true,
			BackColor = InputColor,
			BorderStyle = BorderStyle.FixedSingle,
			Margin = new Padding(4),
			Padding = new Padding(8, 7, 8, 4),
			MinimumSize = new Size(0, 50)
		};
		processUserUiExecutionCheckBox = CreateCheckBox("进程内 UserUI 模拟上报");
		processUserUiExecutionCheckBox.Name = "ProcessUserUiExecutionCheckBox";
		processUserUiExecutionCheckBox.Checked = false;
		processUserUiExecutionCheckBox.ForeColor = Color.FromArgb(88, 70, 155);
		processUserUiExecutionCheckBox.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
		processUserUiExecutionCheckBox.Dock = DockStyle.None;
		processUserUiExecutionCheckBox.Margin = new Padding(4, 2, 22, 2);
		processUserUiExecutionCheckBox.CheckedChanged += ProcessUserUiExecutionCheckBox_CheckedChanged;
		uiToolTip.SetToolTip(processUserUiExecutionCheckBox, "与“进程内拖牌与悬浮”互斥，开启本项会自动关闭拖牌与悬浮。自动化出牌时由当前炉石进程自己的 Network 单例发送原生 UserUI 状态包；不移动系统鼠标或键盘、不抢窗口焦点，也不增加高频桥接请求。");
		reconnectDiagnosticsCheckBox.Dock = DockStyle.None;
		reconnectDiagnosticsCheckBox.Margin = new Padding(4, 2, 22, 2);
		strongAiDiagnosticsCheckBox.Dock = DockStyle.None;
		strongAiDiagnosticsCheckBox.Margin = new Padding(4, 2, 22, 2);
		newcomerTutorialCheckBox.Dock = DockStyle.None;
		newcomerTutorialCheckBox.Margin = new Padding(4, 2, 22, 2);
		trafficCaptureCheckBox = CreateCheckBox("监听所有上报请求包（含下发）");
		trafficCaptureCheckBox.Name = "TrafficCaptureCheckBox";
		trafficCaptureCheckBox.Dock = DockStyle.None;
		trafficCaptureCheckBox.Margin = new Padding(4, 2, 8, 2);
		trafficCaptureCheckBox.CheckedChanged += (object? _, EventArgs _) =>
		{
			UpdateTrafficCaptureUiState();
		};
		trafficCaptureDatabasePathTextBox = new TextBox
		{
			Name = "TrafficCaptureDatabasePathTextBox",
			ReadOnly = true,
			BackColor = Color.White,
			ForeColor = PrimaryTextColor,
			BorderStyle = BorderStyle.FixedSingle,
			Width = 430,
			Margin = new Padding(4, 3, 4, 3)
		};
		trafficCaptureBrowseButton = CreateButton("选择 SQLite", SecondaryButtonColor);
		trafficCaptureBrowseButton.Name = "TrafficCaptureBrowseButton";
		trafficCaptureBrowseButton.AutoSize = false;
		trafficCaptureBrowseButton.Size = new Size(110, 30);
		trafficCaptureBrowseButton.Margin = new Padding(4, 1, 10, 2);
		trafficCaptureBrowseButton.Click += TrafficCaptureBrowseButton_Click;
		uiToolTip.SetToolTip(trafficCaptureCheckBox, "默认关闭。开启后，只点“开炉石”也会从客户端启动起旁路记录炉石 HTTP、T5 长连接及 Battle.net/Aurora RPC 上下行包；脚本运行前后会自动切换 manual/automation 标记，不阻断或修改真实请求。数据库可能包含授权头等敏感内容，请妥善保管。");
		uiToolTip.SetToolTip(trafficCaptureDatabasePathTextBox, "请求包保存为 SQLite 数据库；包含本地/UTC 日期时间、账号、PID、manual/automation 模式、自动化会话、方向、URL/包类型、头部、正文、状态码和耗时等字段。");
		flowLayoutPanel.Controls.Add(processUserUiExecutionCheckBox);
		humanizedVisualsCheckBox = CreateCheckBox("进程内拖牌与悬浮");
		humanizedVisualsCheckBox.Name = "HumanizedVisualsCheckBox";
		humanizedVisualsCheckBox.Checked = true;
		humanizedVisualsCheckBox.Dock = DockStyle.None;
		humanizedVisualsCheckBox.Margin = new Padding(4, 2, 22, 2);
		humanizedVisualsCheckBox.CheckedChanged += HumanizedVisualsCheckBox_CheckedChanged;
		uiToolTip.SetToolTip(humanizedVisualsCheckBox, "传统和竞技场全部策略默认开启，与 UserUI 模拟上报互斥；关闭本项恢复原有 UserUI 模拟上报。拖牌与攻击时显示原生动画、指向箭头与移动光标，对手回合低频随机观察随从和己方手牌，发现最后停在要选的牌上。各炉石进程独立显示，不移动系统鼠标；烧绳跳过可选动画。");
		flowLayoutPanel.Controls.Add(humanizedVisualsCheckBox);
		flowLayoutPanel.Controls.Add(strongAiHumanizedPacingCheckBox);
		flowLayoutPanel.Controls.Add(UiLayout.Inline(ai3BoxSamplingWaitCheckBox, ai3BoxSamplingWaitSecondsNumeric, CreateFieldLabel("秒")));
		flowLayoutPanel.Controls.Add(UiLayout.Inline(clientDisconnectAutoRecoveryCheckBox, CreateFieldLabel("等待"), clientDisconnectRecoveryDelaySecondsNumeric, CreateFieldLabel("秒")));
		flowLayoutPanel.Controls.Add(newcomerTutorialCheckBox);
		flowLayoutPanel.Controls.Add(automaticUpdateInstallCheckBox);
		flowLayoutPanel.Controls.Add(BuildGlobalHearthstonePathControl());
		flowLayoutPanel.Controls.Add(BuildPowerSettings());
		new FlowLayoutPanel
		{
			Name = "TrafficCaptureLayout",
			AutoSize = true,
			Dock = DockStyle.Top,
			FlowDirection = FlowDirection.LeftToRight,
			WrapContents = true,
			Margin = new Padding(0, 0, 8, 2),
			Padding = new Padding(0),
			Controls = 
			{
				(Control?)trafficCaptureCheckBox,
				(Control?)trafficCaptureDatabasePathTextBox,
				(Control?)trafficCaptureBrowseButton
			},
			Visible = false
		};
		trafficCaptureCheckBox.Enabled = false;
		flowLayoutPanel.Controls.Add(BuildWindowLayoutControl());
		flowLayoutPanel.Controls.Add(BuildManualStartManagementControl());
		flowLayoutPanel.Controls.Add(BuildLoanerDeckControls());
		flowLayoutPanel.Controls.Add(BuildAccountRewardControls());
		flowLayoutPanel.Controls.Add(BuildCollectionSettings());
		flowLayoutPanel.Controls.Add(BuildJourneyControls());
		flowLayoutPanel.Controls.Add(BuildOpponentEmoteReplyControls());
		tableLayoutPanel3.Controls.Add(flowLayoutPanel, 0, 4);
		battlegroundsMaxMatchMinutesNumeric = CreateNumeric(1m, 240m, 1m);
		constructedMaxMatchMinutesNumeric = CreateNumeric(1m, 240m, 1m);
		battlegroundsMatchTimeoutCheckBox = CreateCheckBox("对局超时重启");
		constructedMatchTimeoutCheckBox = CreateCheckBox("对局超时重启");
		battlegroundsMatchTimeoutCheckBox.CheckedChanged += (object? _, EventArgs _) =>
		{
			battlegroundsMaxMatchMinutesNumeric.Enabled = battlegroundsMatchTimeoutCheckBox.Checked;
		};
		constructedMatchTimeoutCheckBox.CheckedChanged += (object? _, EventArgs _) =>
		{
			constructedMaxMatchMinutesNumeric.Enabled = constructedMatchTimeoutCheckBox.Checked;
		};
		uiToolTip.SetToolTip(constructedMatchTimeoutCheckBox, "默认关闭。开启后从起手换牌开始计算整局时间，达到设定分钟数即重启本账号客户端和脚本，正常进行中的对局也会触发。保存后下次启动脚本生效。此项全账号共用。");
		uiToolTip.SetToolTip(battlegroundsMatchTimeoutCheckBox, "默认关闭。开启后从选择英雄开始计算整局时间，达到设定分钟数即重启本账号客户端和脚本，正常进行中的对局也会触发。保存后下次启动脚本生效。此项全账号共用。");
		matchmakingTimeoutMinutesNumeric = CreateNumeric(1m, 60m, 1m);
		matchmakingTimeoutMinutesNumeric.Name = "MatchmakingTimeoutMinutesNumeric";
		stopAtConstructedRankCheckBox = CreateCheckBox("达到段位停止");
		stopAtConstructedRankCheckBox.Name = "StopAtConstructedRankCheckBox";
		stopAtConstructedRankComboBox = new ComboBox
		{
			Name = "StopAtConstructedRankComboBox",
			DropDownStyle = ComboBoxStyle.DropDownList,
			FlatStyle = FlatStyle.Flat,
			BackColor = CardColor,
			ForeColor = PrimaryTextColor,
			Font = new Font("Microsoft YaHei UI", 9f),
			Width = 92,
			Margin = new Padding(4, 3, 8, 3)
		};
		stopAtConstructedRankComboBox.Items.AddRange(AccountRunStopPolicy.ConstructedRankTargets.Select((ConstructedRankTarget target) => target.DisplayName).Cast<object>().ToArray());
		stopAtConstructedRankComboBox.SelectedItem = AccountRunStopPolicy.GetConstructedRankTarget("Legend").DisplayName;
		stopAtLegendRankCheckBox = CreateCheckBox("传说排名 ≤");
		stopAtLegendRankCheckBox.Name = "StopAtLegendRankCheckBox";
		stopAtLegendRankNumeric = CreateNumeric(1m, 1000000m, 1000m);
		stopAtLegendRankNumeric.Name = "StopAtLegendRankNumeric";
		stopAtLegendRankNumeric.Value = 30000m;
		stopAtGoldCheckBox = CreateCheckBox("金币达到");
		stopAtGoldCheckBox.Name = "StopAtGoldCheckBox";
		stopAtGoldNumeric = CreateNumeric(0m, 1000000m, 100m);
		stopAtGoldNumeric.Name = "StopAtGoldNumeric";
		stopAtGoldNumeric.Value = 1500m;
		doNotPurchaseArenaTicketsWithGoldCheckBox = CreateCheckBox("不用金币主动购买通票");
		doNotPurchaseArenaTicketsWithGoldCheckBox.Name = "DoNotPurchaseArenaTicketsWithGoldCheckBox";
		doNotPurchaseArenaTicketsWithGoldCheckBox.CheckedChanged += RunLimitSettingsControlChanged;
		stopAfterUndergroundArenaUnlockedCheckBox = CreateCheckBox("解锁地下城以后停止");
		stopAfterUndergroundArenaUnlockedCheckBox.Name = "StopAfterUndergroundArenaUnlockedCheckBox";
		stopAfterUndergroundArenaUnlockedCheckBox.CheckedChanged += RunLimitSettingsControlChanged;
		uiToolTip.SetToolTip(stopAfterUndergroundArenaUnlockedCheckBox, "仅地上、地下竞技场生效。每次入场和匹配前检查地下竞技场解锁状态（地上7胜）；已解锁时停止本账号脚本并关闭炉石。默认关闭。");
		spendAllGoldOnArenaTicketsCheckBox = CreateCheckBox("将金币全部购买门票");
		spendAllGoldOnArenaTicketsCheckBox.Name = "SpendAllGoldOnArenaTicketsCheckBox";
		spendAllGoldOnArenaTicketsCheckBox.CheckedChanged += RunLimitSettingsControlChanged;
		uiToolTip.SetToolTip(spendAllGoldOnArenaTicketsCheckBox, "仅地上、地下竞技场生效。逐张购买通票并确认到账；金额留空时买到金币不足，填写金额后按本账号跨重启累计上限购买。本项优先于解锁停止和“不用金币主动购买通票”。默认关闭。");
		uiToolTip.SetToolTip(doNotPurchaseArenaTicketsWithGoldCheckBox, "仅竞技场模式生效。只消耗账号已有通票；通票不足以入场时停止该账号脚本，不使用金币购买。新配置默认开启。");
		stopAfterArenaRoundsCheckBox = CreateCheckBox("运行");
		stopAfterArenaRoundsCheckBox.Name = "StopAfterArenaRoundsCheckBox";
		stopAfterArenaRoundsNumeric = CreateNumeric(1m, 999m, 1m);
		stopAfterArenaRoundsNumeric.Name = "StopAfterArenaRoundsNumeric";
		stopAfterArenaRoundsNumeric.Value = 10m;
		stopAtConstructedRankCheckBox.CheckedChanged += RunLimitSettingsControlChanged;
		stopAtConstructedRankComboBox.SelectedIndexChanged += RunLimitSettingsControlChanged;
		stopAtLegendRankCheckBox.CheckedChanged += RunLimitSettingsControlChanged;
		stopAtLegendRankNumeric.ValueChanged += RunLimitSettingsControlChanged;
		stopAtGoldCheckBox.CheckedChanged += RunLimitSettingsControlChanged;
		stopAtGoldNumeric.ValueChanged += RunLimitSettingsControlChanged;
		stopAfterArenaRoundsCheckBox.CheckedChanged += RunLimitSettingsControlChanged;
		stopAfterArenaRoundsNumeric.ValueChanged += RunLimitSettingsControlChanged;
		stopAtConstructedRankComboBox.Enabled = false;
		stopAtLegendRankNumeric.Enabled = false;
		stopAtGoldNumeric.Enabled = false;
		stopAfterArenaRoundsNumeric.Enabled = false;
		uiToolTip.SetToolTip(stopAtConstructedRankCheckBox, "仅传统排名对局生效。启动脚本和每局结束后读取当前模式段位，达到或超过所选段位就停止该账号脚本。默认关闭。");
		uiToolTip.SetToolTip(stopAtLegendRankCheckBox, "仅传统排名对局生效。进入传说后，排名数字小于或等于输入值就停止该账号脚本。默认 30000，默认关闭。");
		uiToolTip.SetToolTip(stopAtGoldCheckBox, "所有账号和模式生效。启动脚本及每局结束后，金币达到输入值就停止该账号脚本。默认 1500，默认关闭。");
		uiToolTip.SetToolTip(stopAfterArenaRoundsCheckBox, "仅竞技场模式生效。每领取一次终极奖励计为一轮，达到指定轮数后停止该账号脚本。默认 10，默认关闭。");
		neteaseBoxBattlegroundsRecoveryCooldownSecondsNumeric = CreateNumeric(15m, 3600m, 5m);
		neteaseBoxBattlegroundsRecoveryCooldownSecondsNumeric.Value = 120m;
		uiToolTip.SetToolTip(neteaseBoxBattlegroundsRecoveryCooldownSecondsNumeric, "超强AI 前后两次盒子重启之间至少间隔多少秒。默认 120 秒。");
		neteaseBoxConstructedRecoveryCooldownSecondsNumeric = CreateNumeric(15m, 3600m, 5m);
		neteaseBoxConstructedRecoveryCooldownSecondsNumeric.Value = 120m;
		uiToolTip.SetToolTip(neteaseBoxConstructedRecoveryCooldownSecondsNumeric, "传统最强AI 前后两次盒子恢复之间至少间隔多少秒。默认 120 秒。");
		neteaseBoxBattlegroundsStallTimeoutSecondsNumeric = CreateNumeric(5m, 300m, 5m);
		neteaseBoxBattlegroundsStallTimeoutSecondsNumeric.Value = 30m;
		uiToolTip.SetToolTip(neteaseBoxBattlegroundsStallTimeoutSecondsNumeric, "酒馆阶段持续没有有效推荐或成功动作达到该时间后，重启盒子。默认 30 秒。");
		neteaseBoxConstructedStallTimeoutSecondsNumeric = CreateNumeric(5m, 300m, 5m);
		neteaseBoxConstructedStallTimeoutSecondsNumeric.Value = 15m;
		uiToolTip.SetToolTip(neteaseBoxConstructedStallTimeoutSecondsNumeric, "我方回合持续没有可执行推荐达到该时间后，重启盒子。默认 15 秒。");
		neteaseBoxConstructedMaxRecoveryAttemptsNumeric = CreateNumeric(1m, 10m, 1m);
		neteaseBoxConstructedMaxRecoveryAttemptsNumeric.Value = 3m;
		uiToolTip.SetToolTip(neteaseBoxConstructedMaxRecoveryAttemptsNumeric, "兼容旧设置保留；当前版本无恢复上限，无论第几次都只重启盒子。");
		neteaseBoxBattlegroundsAutoRecoveryCheckBox = CreateCheckBox("超强AI 自动卡死重启（默认关闭）");
		neteaseBoxBattlegroundsAutoRecoveryCheckBox.Dock = DockStyle.None;
		neteaseBoxBattlegroundsAutoRecoveryCheckBox.Margin = new Padding(4, 5, 4, 5);
		uiToolTip.SetToolTip(neteaseBoxBattlegroundsAutoRecoveryCheckBox, "关闭时不启动 30 秒无动作计时；开启后无论第几次都只重启盒子。");
		neteaseBoxConstructedAutoRecoveryCheckBox = CreateCheckBox("最强AI 自动卡死重启（默认关闭）");
		neteaseBoxConstructedAutoRecoveryCheckBox.Dock = DockStyle.None;
		neteaseBoxConstructedAutoRecoveryCheckBox.Margin = new Padding(4, 5, 4, 5);
		uiToolTip.SetToolTip(neteaseBoxConstructedAutoRecoveryCheckBox, "关闭时不启动 15 秒无推荐/无动作计时；开启后无论第几次都只重启盒子。");
		neteaseBoxBattlegroundsAutoRecoveryCheckBox.CheckedChanged += (object? _, EventArgs _) =>
		{
			neteaseBoxBattlegroundsStallTimeoutSecondsNumeric.Enabled = neteaseBoxBattlegroundsAutoRecoveryCheckBox.Checked;
			neteaseBoxBattlegroundsRecoveryCooldownSecondsNumeric.Enabled = neteaseBoxBattlegroundsAutoRecoveryCheckBox.Checked;
		};
		neteaseBoxConstructedAutoRecoveryCheckBox.CheckedChanged += (object? _, EventArgs _) =>
		{
			bool enabled = neteaseBoxConstructedAutoRecoveryCheckBox.Checked;
			neteaseBoxConstructedStallTimeoutSecondsNumeric.Enabled = enabled;
			neteaseBoxConstructedRecoveryCooldownSecondsNumeric.Enabled = enabled;
		};
		neteaseBoxBattlegroundsStallTimeoutSecondsNumeric.Enabled = false;
		neteaseBoxBattlegroundsRecoveryCooldownSecondsNumeric.Enabled = false;
		neteaseBoxConstructedStallTimeoutSecondsNumeric.Enabled = false;
		neteaseBoxConstructedRecoveryCooldownSecondsNumeric.Enabled = false;
		neteaseBoxConstructedMaxRecoveryAttemptsNumeric.Enabled = false;
		tableLayoutPanel3.Controls.Add(CreateSubsectionTitle("运行限制"), 0, 5);
		FlowLayoutPanel flowLayoutPanel2 = new FlowLayoutPanel
		{
			Dock = DockStyle.Top,
			AutoSize = true,
			AutoSizeMode = AutoSizeMode.GrowAndShrink,
			AutoScroll = false,
			FlowDirection = FlowDirection.LeftToRight,
			WrapContents = true,
			BackColor = InputColor,
			BorderStyle = BorderStyle.FixedSingle,
			Margin = new Padding(4, 0, 4, 8),
			Padding = new Padding(8, 8, 8, 4)
		};
		flowLayoutPanel2.Controls.Add(CreateNumericField("匹配超时重启(分钟)", matchmakingTimeoutMinutesNumeric));
		flowLayoutPanel2.Controls.Add(CreateRunStopField(stopAtGoldCheckBox, stopAtGoldNumeric, "金"));
		tableLayoutPanel3.Controls.Add(flowLayoutPanel2, 0, 6);
		battlegroundsQuickCombatCheckBox = CreateCheckBox("战棋快速战斗");
		battlegroundsQuickCombatCheckBox.Dock = DockStyle.None;
		battlegroundsQuickCombatCheckBox.CheckedChanged += BattlegroundsAccelerationSettingChanged;
		uiToolTip.SetToolTip(battlegroundsQuickCombatCheckBox, "跳过酒馆战棋攻击、死亡和触发的主要演出流程。默认关闭，仅在战棋对局内生效。");
		battlegroundsTimeGearCheckBox = CreateCheckBox("战棋齿轮加速");
		battlegroundsTimeGearCheckBox.Dock = DockStyle.None;
		battlegroundsTimeGearCheckBox.CheckedChanged += BattlegroundsAccelerationSettingChanged;
		uiToolTip.SetToolTip(battlegroundsTimeGearCheckBox, "加快酒馆战棋客户端动画时间；不会改变服务器倒计时。停止脚本后自动恢复正常速度。");
		battlegroundsTimeGearNumeric = CreateNumeric(1.0m, 8.0m, 0.5m);
		battlegroundsTimeGearNumeric.DecimalPlaces = 1;
		battlegroundsTimeGearNumeric.Value = 2.0m;
		battlegroundsTimeGearNumeric.Dock = DockStyle.None;
		battlegroundsTimeGearNumeric.Size = new Size(76, 30);
		battlegroundsTimeGearNumeric.ValueChanged += BattlegroundsAccelerationSettingChanged;
		battlegroundsTimeGearCheckBox.CheckedChanged += (object? _, EventArgs _) =>
		{
			battlegroundsTimeGearNumeric.Enabled = battlegroundsTimeGearCheckBox.Checked;
		};
		battlegroundsTimeGearNumeric.Enabled = false;
		battlegroundsScoreControlCheckBox = CreateCheckBox("酒馆战棋控分");
		battlegroundsScoreControlCheckBox.Dock = DockStyle.None;
		battlegroundsScoreControlCheckBox.CheckedChanged += BattlegroundsScoreControlSettingChanged;
		uiToolTip.SetToolTip(battlegroundsScoreControlCheckBox, "启用后，当前战棋分数超过目标时，会在英雄与首轮酒馆就绪后立即投降；每 500 分保护线会自动修正目标。");
		battlegroundsScoreTargetNumeric = CreateNumeric(0m, 50000m, 100m);
		battlegroundsScoreTargetNumeric.Value = 6000m;
		battlegroundsScoreTargetNumeric.Dock = DockStyle.None;
		battlegroundsScoreTargetNumeric.Size = new Size(88, 30);
		battlegroundsScoreTargetNumeric.ValueChanged += BattlegroundsScoreControlSettingChanged;
		battlegroundsScoreControlCheckBox.CheckedChanged += (object? _, EventArgs _) =>
		{
			battlegroundsScoreTargetNumeric.Enabled = battlegroundsScoreControlCheckBox.Checked;
		};
		battlegroundsScoreTargetNumeric.Enabled = false;
		prioritizeUpgradeCheckBox = CreateCheckBox("金币足够时优先升级酒馆");
		constructedAutoConcedeCheckBox = CreateCheckBox("自动投降");
		constructedAutoConcedeCheckBox.Click += ConstructedAutoConcedeCheckBox_Click;
		uiToolTip.SetToolTip(constructedAutoConcedeCheckBox, "仅传统对战生效。勾选后，每局双方英雄出现后随机等待 1~3 秒投降。默认关闭。");
		constructedWinThenConcedeCheckBox = CreateCheckBox("赢");
		constructedWinThenConcedeCheckBox.Click += ConstructedWinThenConcedeCheckBox_Click;
		constructedWinsBeforeConcedeNumeric = CreateNumeric(1m, 999m, 1m);
		constructedWinsBeforeConcedeNumeric.Name = "ConstructedWinsBeforeConcedeNumeric";
		constructedWinsBeforeConcedeNumeric.Value = 1m;
		constructedWinsBeforeConcedeNumeric.Size = new Size(56, 30);
		constructedWinsBeforeConcedeNumeric.ValueChanged += ConstructedWinConcedeCountChanged;
		constructedConcedesAfterWinsNumeric = CreateNumeric(1m, 999m, 1m);
		constructedConcedesAfterWinsNumeric.Name = "ConstructedConcedesAfterWinsNumeric";
		constructedConcedesAfterWinsNumeric.Value = 1m;
		constructedConcedesAfterWinsNumeric.Size = new Size(56, 30);
		constructedConcedesAfterWinsNumeric.ValueChanged += ConstructedWinConcedeCountChanged;
		constructedWinThenConcedeCheckBox.CheckedChanged += (object? _, EventArgs _) =>
		{
			constructedWinsBeforeConcedeNumeric.Enabled = constructedWinThenConcedeCheckBox.Checked;
			constructedConcedesAfterWinsNumeric.Enabled = constructedWinThenConcedeCheckBox.Checked;
		};
		constructedWinsBeforeConcedeNumeric.Enabled = false;
		constructedConcedesAfterWinsNumeric.Enabled = false;
		uiToolTip.SetToolTip(constructedWinThenConcedeCheckBox, "仅传统对战生效。累计赢够左侧场数后，连续投降右侧场数；两个数字留用默认值时即赢一投一。默认关闭。");
		enableConstructedRankControlCheckBox = CreateCheckBox("控制分段");
		enableConstructedRankControlCheckBox.Name = "EnableConstructedRankControlCheckBox";
		constructedRankControlTargetComboBox = new ComboBox
		{
			Name = "ConstructedRankControlTargetComboBox",
			DropDownStyle = ComboBoxStyle.DropDownList,
			DrawMode = DrawMode.OwnerDrawFixed,
			ItemHeight = 25,
			FlatStyle = FlatStyle.Flat,
			BackColor = Color.FromArgb(35, 43, 56),
			ForeColor = Color.White,
			Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold),
			Width = 96,
			Margin = new Padding(4, 3, 8, 3)
		};
		constructedRankControlTargetComboBox.Items.AddRange(ConstructedRankControlPolicy.Targets.Select((ConstructedRankControlTarget target) => target.DisplayName).Cast<object>().ToArray());
		constructedRankControlTargetComboBox.SelectedItem = ConstructedRankControlPolicy.GetTarget("Diamond5").DisplayName;
		constructedRankControlTargetComboBox.DrawItem += (object? _, DrawItemEventArgs e) =>
		{
			if (e.Index < 0)
			{
				return;
			}
			using SolidBrush brush = new SolidBrush(((e.State & DrawItemState.Selected) != 0) ? Color.FromArgb(64, 78, 101) : Color.FromArgb(35, 43, 56));
			e.Graphics.FillRectangle(brush, e.Bounds);
			string text = constructedRankControlTargetComboBox.Items[e.Index]?.ToString() ?? "";
			Color foreColor = ConstructedRankControlPolicy.GetTarget(text).Tier switch
			{
				"Legend" => Color.FromArgb(255, 153, 204), 
				"Diamond" => Color.FromArgb(103, 232, 249), 
				"Platinum" => Color.FromArgb(229, 231, 235), 
				"Gold" => Color.FromArgb(250, 204, 21), 
				"Silver" => Color.FromArgb(203, 213, 225), 
				_ => Color.FromArgb(205, 127, 50), 
			};
			TextRenderer.DrawText(e.Graphics, text, constructedRankControlTargetComboBox.Font, e.Bounds, foreColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
			e.DrawFocusRectangle();
		};
		enableConstructedRankControlCheckBox.CheckedChanged += RunLimitSettingsControlChanged;
		constructedRankControlTargetComboBox.SelectedIndexChanged += RunLimitSettingsControlChanged;
		constructedRankControlTargetComboBox.Enabled = false;
		uiToolTip.SetToolTip(enableConstructedRankControlCheckBox, "仅传统排名模式生效。点击开始匹配前读取精确星数；目标分段达到 2 星后投降回 0 星。若实际保护分段更高，会自动上调本账号目标。");
		neteaseBoxLowWinRateAutoConcedeCheckBox = CreateCheckBox("最强AI胜率低于");
		neteaseBoxLowWinRateAutoConcedeCheckBox.Name = "NeteaseBoxLowWinRateAutoConcedeCheckBox";
		neteaseBoxLowWinRateAutoConcedeCheckBox.Click += NeteaseBoxLowWinRateAutoConcedeCheckBox_Click;
		neteaseBoxLowWinRateThresholdNumeric = CreateNumeric(1m, 100m, 1m);
		neteaseBoxLowWinRateThresholdNumeric.Name = "NeteaseBoxLowWinRateThresholdNumeric";
		neteaseBoxLowWinRateThresholdNumeric.Value = 10m;
		neteaseBoxLowWinRateThresholdNumeric.Size = new Size(58, 30);
		neteaseBoxLowWinRateThresholdNumeric.ValueChanged += NeteaseBoxLowWinRateThresholdNumeric_ValueChanged;
		neteaseBoxLowWinRateAutoConcedeCheckBox.CheckedChanged += (object? _, EventArgs _) =>
		{
			neteaseBoxLowWinRateThresholdNumeric.Enabled = neteaseBoxLowWinRateAutoConcedeCheckBox.Checked;
		};
		neteaseBoxLowWinRateThresholdNumeric.Enabled = false;
		uiToolTip.SetToolTip(neteaseBoxLowWinRateAutoConcedeCheckBox, "传统模式的最强AI、最强AI2.0、最强AI3.0、最强AI2.1共用开关和阈值。胜率为 AI 预测的本局获胜概率，单位为百分比；最强AI达到4费后读取盒子最新预测结果，过期结果不触发。AI2.0、AI3.0、AI2.1从第4个我方回合抽牌完成后检查推荐附带胜率。新配置默认开启、阈值10%。");
		neteaseConstructedStallConcedeProtectionCheckBox = CreateCheckBox("最强AI卡住烧绳投降保护");
		neteaseConstructedStallConcedeProtectionCheckBox.Name = "NeteaseConstructedStallConcedeProtectionCheckBox";
		uiToolTip.SetToolTip(neteaseConstructedStallConcedeProtectionCheckBox, "传统最强AI、最强AI2.0、最强AI3.0、最强AI2.1共用。整回合无成功操作且推荐/鉴权故障持续到烧绳，或推荐动作执行失败未恢复且已烧绳时投降。后续动作成功即清除失败状态，正常连续操作自然烧绳不触发。连续3局因此投降会停止该账号脚本并关闭自动运行。新配置默认开启。");
		constructedDeckRotationCheckBox = CreateCheckBox("每");
		constructedDeckRotationCheckBox.Name = "ConstructedDeckRotationCheckBox";
		constructedDeckRotationNumeric = CreateNumeric(0m, 999m, 1m);
		constructedDeckRotationNumeric.Name = "ConstructedDeckRotationNumeric";
		constructedDeckRotationNumeric.Value = 0m;
		constructedDeckRotationNumeric.Enabled = false;
		constructedDeckRotationCheckBox.CheckedChanged += (object? _, EventArgs _) =>
		{
			constructedDeckRotationNumeric.Enabled = constructedDeckRotationCheckBox.Checked;
			if (constructedDeckRotationCheckBox.Checked && constructedDeckRotationNumeric.Value == 0m)
			{
				constructedDeckRotationNumeric.Value = 1m;
			}
		};
		uiToolTip.SetToolTip(constructedDeckRotationCheckBox, "仅传统模式生效。每完成指定轮数自动切换到下一副卡组，并按卡组所属格式自动切换标准/狂野。默认关闭、轮数为 0。");
		constructedDeckRotationNamesTextBox = new TextBox
		{
			Name = "ConstructedDeckRotationNamesTextBox",
			BorderStyle = BorderStyle.FixedSingle,
			BackColor = CardColor,
			ForeColor = PrimaryTextColor,
			Font = new Font("Microsoft YaHei UI", 9f),
			PlaceholderText = "留空=全部；多副用逗号分隔",
			Enabled = false,
			Margin = new Padding(4, 3, 4, 3)
		};
		uiToolTip.SetToolTip(constructedDeckRotationNamesTextBox, "只在选择单独账号时可填写。留空轮换该账号全部卡组；多副卡组可用逗号、分号或换行分隔，名称需与炉石一致。");
		prioritizeUpgradeCheckBox.Checked = true;
		SettingsModePanel advancedGroups = new SettingsModePanel(() => DeviceDpi)
		{
			Name = "SettingsModeGroups",
			Dock = DockStyle.Top,
			Margin = new Padding(0)
		};
		Panel value = CreateSettingsGroup("传统模式", out FlowLayoutPanel options);
		constructedAutoConcedeCheckBox.Dock = DockStyle.None;
		constructedWinThenConcedeCheckBox.Dock = DockStyle.None;
		neteaseBoxLowWinRateAutoConcedeCheckBox.Dock = DockStyle.None;
		neteaseConstructedStallConcedeProtectionCheckBox.Dock = DockStyle.None;
		prioritizeUpgradeCheckBox.Dock = DockStyle.None;
		constructedAutoConcedeCheckBox.Margin = new Padding(4, 5, 14, 5);
		constructedWinThenConcedeCheckBox.Margin = new Padding(4, 5, 14, 5);
		neteaseBoxLowWinRateAutoConcedeCheckBox.Margin = new Padding(4, 5, 14, 5);
		neteaseConstructedStallConcedeProtectionCheckBox.Margin = new Padding(4, 5, 14, 5);
		prioritizeUpgradeCheckBox.Margin = new Padding(4, 5, 18, 5);
		options.Controls.Add(constructedAutoConcedeCheckBox);
		FlowLayoutPanel flowLayoutPanel3 = new FlowLayoutPanel
		{
			AutoSize = true,
			FlowDirection = FlowDirection.LeftToRight,
			WrapContents = false,
			Margin = new Padding(4, 0, 8, 2)
		};
		flowLayoutPanel3.Controls.Add(constructedWinThenConcedeCheckBox);
		flowLayoutPanel3.Controls.Add(constructedWinsBeforeConcedeNumeric);
		flowLayoutPanel3.Controls.Add(new Label
		{
			Text = "场，投",
			AutoSize = true,
			ForeColor = PrimaryTextColor,
			Margin = new Padding(2, 8, 2, 0)
		});
		flowLayoutPanel3.Controls.Add(constructedConcedesAfterWinsNumeric);
		flowLayoutPanel3.Controls.Add(new Label
		{
			Text = "场",
			AutoSize = true,
			ForeColor = PrimaryTextColor,
			Margin = new Padding(2, 8, 0, 0)
		});
		options.Controls.Add(flowLayoutPanel3);
		FlowLayoutPanel flowLayoutPanel4 = new FlowLayoutPanel
		{
			AutoSize = true,
			FlowDirection = FlowDirection.LeftToRight,
			WrapContents = false,
			Margin = new Padding(4, 0, 8, 2)
		};
		flowLayoutPanel4.Controls.Add(neteaseBoxLowWinRateAutoConcedeCheckBox);
		flowLayoutPanel4.Controls.Add(neteaseBoxLowWinRateThresholdNumeric);
		flowLayoutPanel4.Controls.Add(new Label
		{
			Text = "% 投降",
			AutoSize = true,
			ForeColor = MutedTextColor,
			Margin = new Padding(2, 8, 0, 0)
		});
		options.Controls.Add(flowLayoutPanel4);
		options.Controls.Add(neteaseConstructedStallConcedeProtectionCheckBox);
		includeStandardDecksInWildCheckBox = CreateCheckBox("狂野卡组下拉包含标准卡组（全局）");
		includeStandardDecksInWildCheckBox.Name = "IncludeStandardDecksInWildCheckBox";
		includeStandardDecksInWildCheckBox.CheckedChanged += (object? _, EventArgs _) =>
		{
			_includeStandardDecksInWildDropdown = includeStandardDecksInWildCheckBox.Checked;
			_constructedDeckOptionsByAccountId.Clear();
			_constructedDeckOptionFormatsByAccountId.Clear();
		};
		includeStandardDecksInWildCheckBox.Click += RunLimitSettingsControlChanged;
		uiToolTip.SetToolTip(includeStandardDecksInWildCheckBox, "默认关闭。开启后，狂野模式的卡组下拉包含标准卡组；只改变下拉列表，不切换对战模式。");
		options.Controls.Add(includeStandardDecksInWildCheckBox);
		FlowLayoutPanel flowLayoutPanel5 = new FlowLayoutPanel
		{
			AutoSize = true,
			FlowDirection = FlowDirection.LeftToRight,
			WrapContents = false,
			Margin = new Padding(4, 0, 8, 2)
		};
		constructedDeckRotationCheckBox.Dock = DockStyle.None;
		constructedDeckRotationCheckBox.Size = new Size(42, 30);
		constructedDeckRotationNumeric.Dock = DockStyle.None;
		constructedDeckRotationNumeric.Size = new Size(72, 30);
		flowLayoutPanel5.Controls.Add(constructedDeckRotationCheckBox);
		flowLayoutPanel5.Controls.Add(constructedDeckRotationNumeric);
		flowLayoutPanel5.Controls.Add(new Label
		{
			AutoSize = false,
			Size = new Size(142, 30),
			ForeColor = PrimaryTextColor,
			TextAlign = ContentAlignment.MiddleLeft,
			Text = "轮换卡组"
		});
		TableLayoutPanel tableLayoutPanel4 = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			AutoSize = true,
			ColumnCount = 2,
			RowCount = 1,
			Margin = new Padding(0),
			Padding = new Padding(0)
		};
		tableLayoutPanel4.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
		tableLayoutPanel4.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		tableLayoutPanel4.Controls.Add(new Label
		{
			Anchor = AnchorStyles.Left,
			AutoSize = true,
			ForeColor = PrimaryTextColor,
			TextAlign = ContentAlignment.MiddleLeft,
			Text = "轮换卡组名称"
		}, 0, 0);
		constructedDeckRotationNamesTextBox.Dock = DockStyle.Fill;
		tableLayoutPanel4.Controls.Add(constructedDeckRotationNamesTextBox, 1, 0);
		Panel deckRotationPair = new Panel
		{
			AutoSize = true,
			AutoSizeMode = AutoSizeMode.GrowAndShrink,
			Width = 320,
			MinimumSize = new Size(320, 0),
			BackColor = InputColor,
			Margin = new Padding(4, 2, 8, 5),
			Padding = new Padding(7)
		};
		TableLayoutPanel tableLayoutPanel5 = new TableLayoutPanel
		{
			Dock = DockStyle.Top,
			AutoSize = true,
			ColumnCount = 1,
			RowCount = 2,
			Margin = new Padding(0),
			Padding = new Padding(0)
		};
		tableLayoutPanel5.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		tableLayoutPanel5.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel5.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		flowLayoutPanel5.Dock = DockStyle.Fill;
		flowLayoutPanel5.Margin = new Padding(0);
		tableLayoutPanel5.Controls.Add(flowLayoutPanel5, 0, 0);
		tableLayoutPanel5.Controls.Add(tableLayoutPanel4, 0, 1);
		deckRotationPair.Controls.Add(tableLayoutPanel5);
		deckRotationPair.Paint += (object? _, PaintEventArgs e) =>
		{
			using Pen pen = new Pen(Color.FromArgb(232, 105, 165), 1f)
			{
				DashStyle = DashStyle.Dot
			};
			e.Graphics.DrawRectangle(pen, 0, 0, Math.Max(0, deckRotationPair.ClientSize.Width - 1), Math.Max(0, deckRotationPair.ClientSize.Height - 1));
		};
		options.Controls.Add(deckRotationPair);
		advancedGroups.Controls.Add(value);
		Panel value2 = CreateSettingsGroup("酒馆战棋", out FlowLayoutPanel options2);
		battlegroundsQuickCombatCheckBox.Margin = new Padding(4, 5, 14, 5);
		battlegroundsTimeGearCheckBox.Margin = new Padding(4, 5, 6, 5);
		Label label = CreateFieldLabel("倍率");
		label.Dock = DockStyle.None;
		label.AutoSize = true;
		label.Margin = new Padding(0, 7, 6, 5);
		battlegroundsTimeGearNumeric.Margin = new Padding(0, 3, 18, 5);
		battlegroundsScoreControlCheckBox.Margin = new Padding(4, 5, 6, 5);
		Label label2 = CreateFieldLabel("目标分");
		label2.Dock = DockStyle.None;
		label2.AutoSize = true;
		label2.Margin = new Padding(0, 7, 6, 5);
		battlegroundsScoreTargetNumeric.Margin = new Padding(0, 3, 18, 5);
		options2.Controls.Add(battlegroundsQuickCombatCheckBox);
		battlegroundsTopFourConcedeCheckBox = CreateCheckBox("超过30分钟且已保前四时自动投降");
		battlegroundsTopFourConcedeCheckBox.Click += RunLimitSettingsControlChanged;
		uiToolTip.SetToolTip(battlegroundsTopFourConcedeCheckBox, "默认关闭。从本局选择英雄开始计时，超过30分钟且自己仍存活、全场仅剩4人或更少时投降；中途接管或人数未知时不触发。保存后下次启动脚本生效。");
		options2.Controls.Add(battlegroundsTopFourConcedeCheckBox);
		options2.Controls.Add(UiLayout.Inline(battlegroundsTimeGearCheckBox, label, battlegroundsTimeGearNumeric));
		options2.Controls.Add(UiLayout.Inline(battlegroundsScoreControlCheckBox, label2, battlegroundsScoreTargetNumeric));
		advancedGroups.Controls.Add(value2);
		Panel value3 = CreateSettingsGroup("竞技场", out FlowLayoutPanel options3);
		advancedGroups.Controls.Add(value3);
		DpiChanged += (object? _, DpiChangedEventArgs _) =>
		{
			BeginInvoke(() =>
			{
				advancedGroups.PerformLayout();
			});
		};
		runtimeSettingsAccountComboBox = new ComboBox
		{
			Name = "RuntimeSettingsAccountComboBox",
			DropDownStyle = ComboBoxStyle.DropDownList,
			DrawMode = DrawMode.OwnerDrawFixed,
			ItemHeight = 26,
			FlatStyle = FlatStyle.Flat,
			BackColor = Color.FromArgb(239, 248, 255),
			ForeColor = Color.FromArgb(15, 73, 114),
			Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold),
			Width = 280,
			DropDownWidth = 360,
			Margin = new Padding(8, 5, 8, 5)
		};
		runtimeSettingsAccountComboBox.Items.Add(new RuntimeSettingsAccountChoice(null, "全部"));
		runtimeSettingsAccountComboBox.SelectedIndex = 0;
		runtimeSettingsAccountComboBox.DrawItem += (object? _, DrawItemEventArgs e) =>
		{
			if (e.Index < 0)
			{
				return;
			}
			using SolidBrush brush = new SolidBrush(((e.State & DrawItemState.Selected) != 0) ? Color.FromArgb(125, 198, 245) : Color.FromArgb(239, 248, 255));
			e.Graphics.FillRectangle(brush, e.Bounds);
			RuntimeSettingsAccountChoice runtimeSettingsAccountChoice = runtimeSettingsAccountComboBox.Items[e.Index] as RuntimeSettingsAccountChoice;
			Color foreColor = (((object)runtimeSettingsAccountChoice == null || runtimeSettingsAccountChoice.AccountId == null) ? Color.FromArgb(3, 84, 139) : Color.FromArgb(18, 87, 135));
			TextRenderer.DrawText(e.Graphics, runtimeSettingsAccountChoice?.DisplayName ?? runtimeSettingsAccountComboBox.Items[e.Index]?.ToString() ?? "", runtimeSettingsAccountComboBox.Font, e.Bounds, foreColor, TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter);
			e.DrawFocusRectangle();
		};
		FlowLayoutPanel flowLayoutPanel6 = new FlowLayoutPanel
		{
			Name = "RuntimeSettingsAccountRow",
			Dock = DockStyle.Fill,
			FlowDirection = FlowDirection.LeftToRight,
			WrapContents = false,
			BackColor = Color.FromArgb(219, 239, 255),
			BorderStyle = BorderStyle.FixedSingle,
			Margin = new Padding(0, 0, 0, 8),
			Padding = new Padding(12, 5, 12, 5)
		};
		flowLayoutPanel6.Controls.Add(new Label
		{
			AutoSize = false,
			Size = new Size(82, 34),
			ForeColor = Color.FromArgb(18, 87, 135),
			Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold),
			TextAlign = ContentAlignment.MiddleLeft,
			Text = "选择账号"
		});
		flowLayoutPanel6.Controls.Add(runtimeSettingsAccountComboBox);
		flowLayoutPanel6.Controls.Add(new Label
		{
			AutoSize = false,
			Size = new Size(460, 34),
			ForeColor = Color.FromArgb(50, 96, 128),
			TextAlign = ContentAlignment.MiddleLeft,
			Text = "选择“全部”后保存会覆盖所有账号配置；选择单个账号可保存独立的传统、战棋和竞技场设置。"
		});
		flowLayoutPanel6.AutoSize = true;
		flowLayoutPanel6.WrapContents = true;
		tableLayoutPanel2.Controls.Add(flowLayoutPanel6, 0, 0);
		tableLayoutPanel3.RowStyles[7].SizeType = SizeType.AutoSize;
		tableLayoutPanel3.Controls.Add(advancedGroups, 0, 7);
		tableLayoutPanel3.Controls.Add(CreateSubsectionTitle("AI策略配置"), 0, 8);
		TableLayoutPanel tableLayoutPanel6 = new TableLayoutPanel
		{
			Dock = DockStyle.Top,
			AutoSize = true,
			AutoSizeMode = AutoSizeMode.GrowAndShrink,
			ColumnCount = 2,
			RowCount = 4,
			BackColor = InputColor,
			BorderStyle = BorderStyle.FixedSingle,
			Margin = new Padding(4, 0, 4, 8),
			Padding = new Padding(6)
		};
		tableLayoutPanel6.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
		tableLayoutPanel6.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
		for (int num = 0; num < tableLayoutPanel6.RowCount; num++)
		{
			tableLayoutPanel6.RowStyles.Add(new RowStyle(SizeType.Absolute, 44f));
		}
		tableLayoutPanel6.Controls.Add(neteaseBoxBattlegroundsAutoRecoveryCheckBox, 0, 0);
		tableLayoutPanel6.SetColumnSpan(neteaseBoxBattlegroundsAutoRecoveryCheckBox, 2);
		tableLayoutPanel6.Controls.Add(CreateAiStrategyField("超强AI 无动作等待", neteaseBoxBattlegroundsStallTimeoutSecondsNumeric, "秒"), 0, 1);
		tableLayoutPanel6.Controls.Add(CreateAiStrategyField("超强AI 重启间隔", neteaseBoxBattlegroundsRecoveryCooldownSecondsNumeric, "秒"), 1, 1);
		tableLayoutPanel6.Controls.Add(neteaseBoxConstructedAutoRecoveryCheckBox, 0, 2);
		tableLayoutPanel6.SetColumnSpan(neteaseBoxConstructedAutoRecoveryCheckBox, 2);
		tableLayoutPanel6.Controls.Add(CreateAiStrategyField("最强AI 无推荐等待", neteaseBoxConstructedStallTimeoutSecondsNumeric, "秒"), 0, 3);
		tableLayoutPanel6.Controls.Add(CreateAiStrategyField("最强AI 重启间隔", neteaseBoxConstructedRecoveryCooldownSecondsNumeric, "秒"), 1, 3);
		tableLayoutPanel3.Controls.Add(tableLayoutPanel6, 0, 9);
		options.Controls.Add(CreateRunStopField(stopAtConstructedRankCheckBox, stopAtConstructedRankComboBox, ""));
		options.Controls.Add(CreateRunStopField(enableConstructedRankControlCheckBox, constructedRankControlTargetComboBox, ""));
		options.Controls.Add(CreateRunStopField(stopAtLegendRankCheckBox, stopAtLegendRankNumeric, "名"));
		options.Controls.Add(neteaseBoxConstructedAutoRecoveryCheckBox);
		options.Controls.Add(CreateAiStrategyField("最强AI 无推荐等待", neteaseBoxConstructedStallTimeoutSecondsNumeric, "秒"));
		options.Controls.Add(CreateAiStrategyField("最强AI 重启间隔", neteaseBoxConstructedRecoveryCooldownSecondsNumeric, "秒"));
		options2.Controls.Add(neteaseBoxBattlegroundsAutoRecoveryCheckBox);
		options2.Controls.Add(CreateAiStrategyField("超强AI 无动作等待", neteaseBoxBattlegroundsStallTimeoutSecondsNumeric, "秒"));
		options2.Controls.Add(CreateAiStrategyField("超强AI 重启间隔", neteaseBoxBattlegroundsRecoveryCooldownSecondsNumeric, "秒"));
		options3.Controls.Add(doNotPurchaseArenaTicketsWithGoldCheckBox);
		options3.Controls.Add(stopAfterUndergroundArenaUnlockedCheckBox);
		options3.Controls.Add(BuildArenaTicketBudgetSettings());
		arenaAi2LowWinRateCheckBox = CreateCheckBox("更强AI2.0/3.0胜率低于");
		arenaAi2LowWinRateCheckBox.Name = "ArenaAi2LowWinRateCheckBox";
		arenaAi2LowWinRateThresholdNumeric = CreateNumeric(1m, 100m, 1m);
		arenaAi2LowWinRateThresholdNumeric.Name = "ArenaAi2LowWinRateThresholdNumeric";
		arenaAi2LowWinRateThresholdNumeric.Value = 20m;
		arenaAi2LowWinRateThresholdNumeric.Enabled = false;
		arenaAi2LowWinRateCheckBox.CheckedChanged += ArenaAi2LowWinRateSettingsChanged;
		arenaAi2LowWinRateThresholdNumeric.ValueChanged += ArenaAi2LowWinRateSettingsChanged;
		uiToolTip.SetToolTip(arenaAi2LowWinRateCheckBox, "仅地上、地下竞技场的更强AI2.0、更强AI3.0生效，默认关闭、阈值20%。前3个我方回合不检查；从第4回合抽牌完成后，预测胜率严格低于阈值时投降。胜率缺失或超时继续打牌。");
		FlowLayoutPanel flowLayoutPanel7 = new FlowLayoutPanel
		{
			AutoSize = true,
			FlowDirection = FlowDirection.LeftToRight,
			WrapContents = false,
			Margin = new Padding(4, 0, 8, 6)
		};
		arenaAi2LowWinRateCheckBox.Dock = DockStyle.None;
		arenaAi2LowWinRateCheckBox.AutoSize = true;
		arenaAi2LowWinRateThresholdNumeric.Width = 60;
		flowLayoutPanel7.Controls.Add(arenaAi2LowWinRateCheckBox);
		flowLayoutPanel7.Controls.Add(arenaAi2LowWinRateThresholdNumeric);
		flowLayoutPanel7.Controls.Add(new Label
		{
			Text = "% 投降",
			AutoSize = true,
			Margin = new Padding(3, 6, 0, 0)
		});
		options3.Controls.Add(flowLayoutPanel7);
		options3.Controls.Add(CreateRunStopField(stopAfterArenaRoundsCheckBox, stopAfterArenaRoundsNumeric, "轮停止"));
		tableLayoutPanel6.Visible = false;
		tableLayoutPanel3.RowStyles[8].SizeType = SizeType.Absolute;
		tableLayoutPanel3.RowStyles[8].Height = 0f;
		runModeComboBox = CreateComboBox();
		runModeComboBox.Items.AddRange(new object[2] { "酒馆战棋", "传统对战" });
		runModeComboBox.SelectedIndexChanged += (object? _, EventArgs _) =>
		{
			UpdateRunModeUiState();
		};
		strategyComboBox = CreateComboBox();
		strategyComboBox.Items.AddRange(new object[5] { "内置酒馆", "超强AI", "超强AI2.0", "超强AI3.0", "AI3.0 双人" });
		constructedFormatComboBox = CreateComboBox();
		constructedFormatComboBox.Items.AddRange(new object[3] { "标准模式", "狂野模式", "休闲模式" });
		constructedStrategyComboBox = CreateComboBox();
		constructedStrategyComboBox.Items.Add("传统基础");
		constructedStrategyComboBox.Items.Add("最强AI");
		constructedStrategyComboBox.Items.Add("最强AI2.0");
		constructedStrategyComboBox.Items.Add("最强AI2.1");
		constructedStrategyComboBox.Items.Add("最强AI3.0");
		constructedDryRunCheckBox = CreateCheckBox("传统演练（不操作）");
		uiToolTip.SetToolTip(constructedDryRunCheckBox, "只演算传统对战策略，不真实点击或出牌。");
		constructedAutoQueueCheckBox = CreateCheckBox("对局后继续");
		scheduleStatusLabel = new Label
		{
			Visible = false,
			Text = ""
		};
		scheduleHomeStatusLabel = new Label
		{
			Visible = false,
			Text = ""
		};
		scheduleHomeDetailLabel = new Label
		{
			Visible = false,
			Text = ""
		};
		FlowLayoutPanel flowLayoutPanel8 = new FlowLayoutPanel
		{
			Dock = DockStyle.Fill,
			FlowDirection = FlowDirection.RightToLeft,
			WrapContents = false,
			Padding = new Padding(0, 4, 0, 0)
		};
		saveButton = CreateButton("保存全部设置", PrimaryButtonColor);
		saveButton.AutoSize = false;
		saveButton.Size = new Size(210, 40);
		saveButton.Dock = DockStyle.None;
		saveButton.Click += SaveButton_Click;
		flowLayoutPanel8.Controls.Add(saveButton);
		tableLayoutPanel.Controls.Add(flowLayoutPanel8, 0, 1);
		runtimeSettingsAccountComboBox.SelectedIndexChanged += RuntimeSettingsAccountComboBox_SelectedIndexChanged;
		startTimePicker = CreateTimePicker();
		startTimePicker.Visible = false;
		endTimePicker = CreateTimePicker();
		endTimePicker.Visible = false;
		channelTextBox = new TextBox
		{
			Text = "HsAutoBattlegrounds",
			Visible = false
		};
		FlowLayoutPanel[] array = new FlowLayoutPanel[3] { flowLayoutPanel3, flowLayoutPanel4, flowLayoutPanel7 };
		foreach (FlowLayoutPanel flowLayoutPanel9 in array)
		{
			Control? parent = flowLayoutPanel9.Parent;
			int childIndex = parent.Controls.GetChildIndex(flowLayoutPanel9);
			TableLayoutPanel tableLayoutPanel7 = UiLayout.Inline(flowLayoutPanel9.Controls.Cast<Control>().ToArray());
			parent.Controls.Remove(flowLayoutPanel9);
			parent.Controls.Add(tableLayoutPanel7);
			parent.Controls.SetChildIndex(tableLayoutPanel7, childIndex);
			flowLayoutPanel9.Dispose();
		}
		return tableLayoutPanel;
	}

	private Control BuildClientStatusCard()
	{
		Panel panel = CreateCard();
		panel.Margin = new Padding(0);
		TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			ColumnCount = 1,
			RowCount = 6,
			Padding = new Padding(14, 12, 14, 12)
		};
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 40f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 42f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 42f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 42f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 48f));
		panel.Controls.Add(tableLayoutPanel);
		tableLayoutPanel.Controls.Add(CreateSectionTitle("客户端状态"), 0, 0);
		clientHomeStatusLabel = CreateStatusLine("客户端", "未运行");
		bridgeStatusLabel = CreateStatusLine("UnityBridge", "未连接");
		pluginStatusLabel = CreateStatusLine("客户端插件", "未检测");
		clientHomeStatusLabel.ForeColor = StatusClientTextColor;
		bridgeStatusLabel.ForeColor = StatusBridgeTextColor;
		pluginStatusLabel.ForeColor = StatusPluginTextColor;
		tableLayoutPanel.Controls.Add(clientHomeStatusLabel, 0, 1);
		tableLayoutPanel.Controls.Add(bridgeStatusLabel, 0, 2);
		tableLayoutPanel.Controls.Add(pluginStatusLabel, 0, 3);
		tableLayoutPanel.Controls.Add(new Label
		{
			Dock = DockStyle.Fill,
			ForeColor = MutedTextColor,
			TextAlign = ContentAlignment.TopLeft,
			Padding = new Padding(2, 12, 2, 0),
			Text = "插件状态与当前账号连接状态在此集中显示。基础脚本能力已按推荐配置固定启用。"
		}, 0, 4);
		TableLayoutPanel tableLayoutPanel2 = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			ColumnCount = 2,
			RowCount = 1,
			Margin = new Padding(0)
		};
		tableLayoutPanel2.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
		tableLayoutPanel2.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
		installPluginButton = CreateButton("安装/更新插件", SecondaryButtonColor);
		installPluginButton.Click += InstallPluginButton_Click;
		refreshStatusButton = CreateButton("刷新状态", SecondaryButtonColor);
		refreshStatusButton.Click += RefreshStatusButton_Click;
		tableLayoutPanel2.Controls.Add(installPluginButton, 0, 0);
		tableLayoutPanel2.Controls.Add(refreshStatusButton, 1, 0);
		tableLayoutPanel.Controls.Add(tableLayoutPanel2, 0, 5);
		return panel;
	}

	private static Label CreateSubsectionTitle(string text)
	{
		return new Label
		{
			Dock = DockStyle.Fill,
			Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold),
			ForeColor = PrimaryTextColor,
			TextAlign = ContentAlignment.MiddleLeft,
			Padding = new Padding(4, 0, 0, 0),
			Text = text
		};
	}

	private static Control CreateNumericField(string labelText, NumericUpDown numeric)
	{
		numeric.Width = 72;
		return UiLayout.Inline(CreateFieldLabel(labelText), numeric);
	}

	private static Control CreateRunStopField(CheckBox toggle, Control input, string unit)
	{
		input.Width = 104;
		if (!string.IsNullOrWhiteSpace(unit))
		{
			return UiLayout.Inline(toggle, input, CreateFieldLabel(unit));
		}
		return UiLayout.Inline(toggle, input);
	}

	private static Control CreateAiStrategyField(string title, NumericUpDown numeric, string unit)
	{
		numeric.Width = 76;
		return UiLayout.Inline(CreateFieldLabel(title), numeric, CreateFieldLabel(unit));
	}

	private static Panel CreateSettingsGroup(string title, out FlowLayoutPanel options)
	{
		options = new FlowLayoutPanel
		{
			Dock = DockStyle.Fill,
			AutoSize = true,
			AutoSizeMode = AutoSizeMode.GrowAndShrink,
			AutoScroll = false,
			FlowDirection = FlowDirection.LeftToRight,
			WrapContents = true,
			BackColor = InputColor,
			Margin = new Padding(0),
			Padding = new Padding(0)
		};
		return new SettingsGroupPanel(new Label
		{
			Dock = DockStyle.Top,
			AutoSize = true,
			Margin = new Padding(0, 4, 0, 12),
			BackColor = InputColor,
			ForeColor = PrimaryTextColor,
			Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold),
			TextAlign = ContentAlignment.MiddleLeft,
			Text = title
		}, options)
		{
			Name = "SettingsGroup",
			Dock = DockStyle.Top,
			BackColor = InputColor,
			BorderStyle = BorderStyle.FixedSingle,
			Margin = new Padding(4),
			Padding = new Padding(10, 6, 10, 6)
		};
	}

	private Control BuildLogPanel()
	{
		TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			BackColor = PageBackColor,
			Padding = new Padding(18, 8, 18, 12),
			ColumnCount = 1,
			RowCount = 2,
			ColumnStyles = 
			{
				new ColumnStyle(SizeType.Percent, 100f)
			},
			RowStyles = 
			{
				new RowStyle(SizeType.AutoSize),
				new RowStyle(SizeType.Percent, 100f)
			}
		};
		Label label = new Label
		{
			Dock = DockStyle.Top,
			AutoSize = true,
			Height = 26,
			Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold),
			ForeColor = PrimaryTextColor,
			Text = "运行日志"
		};
		FlowLayoutPanel flowLayoutPanel = new FlowLayoutPanel
		{
			Dock = DockStyle.Fill,
			AutoSize = true,
			WrapContents = true,
			Margin = Padding.Empty
		};
		label.Dock = DockStyle.None;
		label.Margin = new Padding(0, 7, 12, 7);
		flowLayoutPanel.Controls.Add(label);
		_logAccountFilter = new ComboBox
		{
			DropDownStyle = ComboBoxStyle.DropDownList,
			Width = 240,
			AccessibleName = "日志账号",
			Margin = new Padding(0, 3, 8, 5)
		};
		_logAccountFilter.SelectedIndexChanged += (object? _, EventArgs _) =>
		{
			if (!_refreshingLogAccounts)
			{
				SelectLogAccount((_logAccountFilter.SelectedItem as LogAccountChoice)?.Id ?? "");
			}
		};
		flowLayoutPanel.Controls.Add(_logAccountFilter);
		_exportLogButton = new Button
		{
			Text = "一键导出日志",
			AutoSize = true,
			Height = 30,
			FlatStyle = FlatStyle.Flat,
			BackColor = Color.White,
			ForeColor = PrimaryTextColor,
			Margin = new Padding(0, 2, 0, 5)
		};
		_exportLogButton.Click += async (object? _, EventArgs _) =>
		{
			try
			{
				MessageBox.Show(this, "日志已保存到桌面：\n" + Path.GetFileName(await ExportRuntimeLogAsync()), "导出日志", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
			}
			catch (Exception ex)
			{
				MessageBox.Show(this, ex.Message, "导出日志失败", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
			}
		};
		flowLayoutPanel.Controls.Add(_exportLogButton);
		tableLayoutPanel.Controls.Add(flowLayoutPanel, 0, 0);
		logTextBox = new TextBox
		{
			Dock = DockStyle.Fill,
			Multiline = true,
			ReadOnly = true,
			ScrollBars = ScrollBars.Vertical,
			BackColor = Color.FromArgb(19, 23, 29),
			ForeColor = Color.FromArgb(206, 215, 225),
			BorderStyle = BorderStyle.None,
			Font = new Font("Consolas", 9f),
			Padding = new Padding(8)
		};
		tableLayoutPanel.Controls.Add(logTextBox, 0, 1);
		return tableLayoutPanel;
	}

	private Control BuildStatusStrip()
	{
		statusStrip = new StatusStrip
		{
			Dock = DockStyle.Fill,
			SizingGrip = false,
			BackColor = HeaderColor,
			ForeColor = MutedTextColor,
			Padding = new Padding(12, 0, 0, 0)
		};
		runtimeStatusLabel = new ToolStripStatusLabel("运行时间: 0秒");
		sequenceStatusLabel = new ToolStripStatusLabel("局面: -");
		decisionStatusLabel = new ToolStripStatusLabel("动作: -");
		statusStrip.Items.AddRange(new ToolStripItem[3] { runtimeStatusLabel, sequenceStatusLabel, decisionStatusLabel });
		return statusStrip;
	}

	private static TabPage CreateTab(string text)
	{
		return new TabPage
		{
			Text = text,
			BackColor = PageBackColor,
			ForeColor = PrimaryTextColor,
			Padding = new Padding(0)
		};
	}

	private static Panel CreateCard()
	{
		return new Panel
		{
			Dock = DockStyle.Fill,
			BackColor = CardColor,
			BorderStyle = BorderStyle.FixedSingle,
			Margin = new Padding(0),
			Padding = new Padding(0)
		};
	}

	private static Label CreateSectionTitle(string text)
	{
		return new Label
		{
			Dock = DockStyle.Fill,
			Font = new Font("Microsoft YaHei UI", 11f, FontStyle.Bold),
			ForeColor = PrimaryTextColor,
			TextAlign = ContentAlignment.MiddleLeft,
			Text = text
		};
	}

	private static Label CreateFieldLabel(string text)
	{
		return new Label
		{
			Dock = DockStyle.Fill,
			ForeColor = MutedTextColor,
			TextAlign = ContentAlignment.MiddleLeft,
			Text = text
		};
	}

	private static Label CreateStatusLine(string title, string value)
	{
		return new Label
		{
			Dock = DockStyle.Fill,
			BackColor = InputColor,
			ForeColor = PrimaryTextColor,
			TextAlign = ContentAlignment.MiddleLeft,
			Padding = new Padding(10, 0, 10, 0),
			Text = title + "  ·  " + value
		};
	}

	private static DataGridViewCellStyle CreateActionButtonCellStyle()
	{
		return new DataGridViewCellStyle
		{
			BackColor = CardColor,
			ForeColor = PrimaryTextColor,
			SelectionBackColor = CardColor,
			SelectionForeColor = PrimaryTextColor,
			Alignment = DataGridViewContentAlignment.MiddleCenter,
			Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold),
			Padding = new Padding(4, 2, 4, 2)
		};
	}

	private static DataGridViewCellStyle CreateAccountSelectorCellStyle(Color backColor, Color foreColor, Color selectionBackColor)
	{
		return new DataGridViewCellStyle
		{
			BackColor = backColor,
			ForeColor = foreColor,
			SelectionBackColor = selectionBackColor,
			SelectionForeColor = foreColor,
			Alignment = DataGridViewContentAlignment.MiddleLeft,
			Font = new Font("Microsoft YaHei UI", 8.75f, FontStyle.Regular),
			Padding = new Padding(7, 0, 7, 0)
		};
	}

	private static void ApplyAccountSelectorHeaderStyle(DataGridViewColumn column, Color backColor, Color foreColor)
	{
		column.HeaderCell.Style.BackColor = backColor;
		column.HeaderCell.Style.ForeColor = foreColor;
		column.HeaderCell.Style.SelectionBackColor = backColor;
		column.HeaderCell.Style.SelectionForeColor = foreColor;
		column.HeaderCell.Style.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
		column.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;
	}

	private static Label CreateHeaderBadge(string text)
	{
		return new Label
		{
			AutoSize = false,
			AutoEllipsis = true,
			MinimumSize = new Size(172, 34),
			BackColor = StatusWarningBackColor,
			ForeColor = StatusWarningTextColor,
			Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold),
			Padding = new Padding(8, 0, 8, 0),
			TextAlign = ContentAlignment.MiddleCenter,
			Text = text
		};
	}

	private static Button CreateButton(string text, Color backColor, float fontSize = 9f)
	{
		bool flag = backColor.ToArgb() == DangerButtonColor.ToArgb();
		bool flag2 = backColor.ToArgb() == PrimaryButtonColor.ToArgb();
		Button button = new Button();
		button.Dock = DockStyle.Fill;
		button.FlatStyle = FlatStyle.Flat;
		button.BackColor = backColor;
		button.ForeColor = (flag2 ? PrimaryButtonTextColor : Color.White);
		button.Text = text;
		button.Font = new Font("Microsoft YaHei UI", fontSize, FontStyle.Bold);
		button.Cursor = Cursors.Hand;
		button.Margin = new Padding(4);
		button.Padding = new Padding(8, 0, 8, 0);
		button.MinimumSize = new Size(96, 34);
		button.AutoEllipsis = true;
		button.TextAlign = ContentAlignment.MiddleCenter;
		button.UseVisualStyleBackColor = false;
		button.FlatAppearance.BorderSize = 1;
		button.FlatAppearance.BorderColor = ControlPaint.Dark(backColor, 0.08f);
		button.FlatAppearance.MouseOverBackColor = (flag ? Color.FromArgb(185, 28, 28) : ControlPaint.Light(backColor, 0.08f));
		button.FlatAppearance.MouseDownBackColor = ControlPaint.Dark(backColor, 0.08f);
		return button;
	}

	private static TextBox CreateTextBox(string placeholder)
	{
		return new TextBox
		{
			Dock = DockStyle.Fill,
			BackColor = InputColor,
			ForeColor = PrimaryTextColor,
			BorderStyle = BorderStyle.FixedSingle,
			PlaceholderText = placeholder,
			Margin = new Padding(0, 4, 0, 4)
		};
	}

	private static ComboBox CreateComboBox()
	{
		return new ComboBox
		{
			Dock = DockStyle.Fill,
			DropDownStyle = ComboBoxStyle.DropDownList,
			BackColor = InputColor,
			ForeColor = PrimaryTextColor,
			FlatStyle = FlatStyle.Popup,
			Margin = new Padding(4)
		};
	}

	private static CheckBox CreateCheckBox(string text)
	{
		return new CheckBox
		{
			Dock = DockStyle.Fill,
			AutoSize = true,
			ForeColor = PrimaryTextColor,
			Text = text,
			Padding = new Padding(4, 0, 0, 0)
		};
	}

	private static NumericUpDown CreateNumeric(decimal minimum, decimal maximum, decimal increment)
	{
		return new NumericUpDown
		{
			Dock = DockStyle.Fill,
			Minimum = minimum,
			Maximum = maximum,
			Increment = increment,
			BackColor = InputColor,
			ForeColor = PrimaryTextColor,
			BorderStyle = BorderStyle.FixedSingle
		};
	}

	private static DateTimePicker CreateTimePicker()
	{
		return new DateTimePicker
		{
			Dock = DockStyle.Fill,
			Format = DateTimePickerFormat.Custom,
			CustomFormat = "HH:mm:ss",
			ShowUpDown = true,
			BackColor = InputColor,
			ForeColor = PrimaryTextColor
		};
	}

	private async void EmailLoginButton_Click(object? sender, EventArgs e)
	{
		using EmailLoginImportForm import = new EmailLoginImportForm();
		if (ShowBaiDialog(import) != DialogResult.OK)
		{
			return;
		}
		if (!(await _emailLoginGate.WaitAsync(0)))
		{
			MessageBox.Show(this, "正在处理邮箱登录队列，请等待当前批次完成。");
			return;
		}
		_emailLoginButton.Enabled = false;
		int success = 0;
		int failed = 0;
		int queued = 0;
		string license = GoldStudioLicenseHash;
		bool useStudio = _localSession?.GoldStudioEnabled ?? false;
		try
		{
			foreach (EmailLoginInput input in import.Accounts)
			{
				if (IsDisposed || GoldStudioLicenseHash != license)
				{
					break;
				}
				string operation = Guid.NewGuid().ToString("N");
				string previous = "";
				bool saved = false;
				int verifications = 0;
				bool credentialRejected = false;
				bool stoppedForCredentials = false;
				for (int attempt = 1; attempt <= ((!useStudio) ? 1 : 3); attempt++)
				{
					EmailLoginLease lease = null;
					if (useStudio)
					{
						if (await FlushEmailLoginReceiptAsync(license) == null)
						{
							throw new InvalidOperationException("登录结果尚未同步，请等待云端连接恢复。");
						}
						lease = await _studioSyncClient.TakeEmailLoginAsync(new EmailLoginLeaseRequest
						{
							LocalOperationId = operation,
							PreviousProxyId = previous,
							OriginalLine = input.OriginalLine
						});
						if (lease == null)
						{
							throw new InvalidOperationException("当前设备有待处理的云端登录，请稍后重试。");
						}
					}
					using (BattleNetAccountLoginForm dialog = new BattleNetAccountLoginForm(null, newcomerTutorialDefault: false, input, lease?.Proxy))
					{
						DialogResult result = ShowBaiDialog(dialog);
						LogEmailLoginRoute(lease?.Proxy, dialog.ProxyLoginConnections);
						if (lease != null)
						{
							previous = lease.Proxy?.Id ?? "";
							EmailLoginReceiptStore.Save(license, new EmailLoginOutcome
							{
								LeaseId = lease.LeaseId,
								Token = dialog.CapturedToken,
								FailureCode = dialog.FailureCode
							});
							string text = await FlushEmailLoginReceiptAsync(license);
							if (text == null)
							{
								throw new InvalidOperationException("登录结果已加密暂存，连接恢复后自动同步。");
							}
							if (result == DialogResult.OK && text != "success")
							{
								result = DialogResult.Abort;
							}
						}
						if (result == DialogResult.OK)
						{
							if (lease != null)
							{
								await _studioSyncClient.ForceSyncAsync();
							}
							else
							{
								LoginCredential loginCredential = LoginCredentialStore.LoadAll().FirstOrDefault((LoginCredential a) => a.Account == input.OriginalLine && a.Region == input.Region);
								if (loginCredential != null && loginCredential.HasToken && LoginCredentialStore.GetTokenOwnerKey(loginCredential.Token) != LoginCredentialStore.GetTokenOwnerKey(dialog.CapturedToken))
								{
									throw new InvalidOperationException("Token 归属校验失败，未添加账号。");
								}
								string originalLine = input.OriginalLine;
								string region = input.Region;
								string token = ((loginCredential != null && loginCredential.HasToken) ? null : dialog.CapturedToken);
								string accountId = loginCredential?.Id;
								bool? newcomerTutorialEnabled = ((loginCredential == null) ? new bool?(LoadSettings().NewcomerTutorialEnabled) : ((bool?)null));
								LoginCredential loginCredential2 = LoginCredentialStore.SaveAccount(originalLine, region, token, accountId, null, null, null, null, null, null, null, null, null, null, null, null, newcomerTutorialEnabled);
								RefreshAccountUi(loginCredential2.Id);
							}
							saved = true;
							success++;
							break;
						}
						AppendLog($"[邮箱登录] 第 {success + failed + queued + 1} 个账号，第 {attempt} 次尝试失败（{dialog.FailureCode}）。");
						if (result == DialogResult.Cancel)
						{
							failed++;
							return;
						}
						if (credentialRejected || (lease?.RetryAfterCredentialRejection ?? false))
						{
							stoppedForCredentials = true;
							AppendLog("[邮箱登录] 已确认账号或密码错误，重试仍未登录成功，已停止该账号自动登录。");
							break;
						}
						credentialRejected = dialog.FailureCode == "credentials-rejected";
						if (!(dialog.FailureCode == "verification-required"))
						{
							goto IL_0775;
						}
						int num = verifications + 1;
						verifications = num;
						if (num < 2)
						{
							goto IL_0775;
						}
						goto end_IL_032f;
						IL_0775:
						await Task.Delay(TimeSpan.FromSeconds(2.0));
						continue;
						end_IL_032f:;
					}
					break;
				}
				if (!saved)
				{
					if (useStudio && !stoppedForCredentials)
					{
						queued++;
					}
					else
					{
						failed++;
					}
				}
				await Task.Delay(TimeSpan.FromSeconds(2.0));
			}
		}
		catch (Exception)
		{
			AppendLog("[邮箱登录] 队列暂停：云端连接、账号归属或保存失败，请检查状态后重试。");
		}
		finally
		{
			_emailLoginGate.Release();
			_emailLoginButton.Enabled = true;
			RefreshAccountUi();
			AppendLog($"[邮箱登录] 本批已成功 {success} 个，失败 {failed} 个；{queued} 个已交云端处理，请查看待重试或手动验证状态。");
			_studioSyncClient.RequestGoldStudioSync();
		}
	}

	private async Task<string?> FlushEmailLoginReceiptAsync(string license)
	{
		EmailLoginOutcome emailLoginOutcome = EmailLoginReceiptStore.Load(license);
		if (emailLoginOutcome == null)
		{
			return "empty";
		}
		string text = await _studioSyncClient.FinishEmailLoginAsync(emailLoginOutcome);
		if (text == null)
		{
			return null;
		}
		EmailLoginReceiptStore.Clear(license);
		return text;
	}

	private async Task ProcessCloudEmailLoginsAsync()
	{
		bool flag = IsDisposed || !_goldStudioEnabled || !_studioSyncClient.Connected;
		if (!flag)
		{
			flag = !(await _emailLoginGate.WaitAsync(0));
		}
		if (flag)
		{
			return;
		}
		string license = GoldStudioLicenseHash;
		if (_emailLoginButton != null)
		{
			_emailLoginButton.Enabled = false;
		}
		try
		{
			while (!IsDisposed && _goldStudioEnabled && license == GoldStudioLicenseHash && _studioSyncClient.Connected && await FlushEmailLoginReceiptAsync(license) != null)
			{
				EmailLoginLease lease = await _studioSyncClient.TakeEmailLoginAsync(new EmailLoginLeaseRequest());
				if (lease == null || lease.AccountId.Length == 0)
				{
					break;
				}
				EmailLoginOutcome outcome;
				try
				{
					EmailLoginInput automation = EmailLoginInput.Parse(lease.OriginalLine);
					using BattleNetAccountLoginForm battleNetAccountLoginForm = new BattleNetAccountLoginForm(null, newcomerTutorialDefault: false, automation, lease.Proxy, lease.ManualVerification);
					_cloudEmailLoginDialog = battleNetAccountLoginForm;
					try
					{
						ShowBaiDialog(battleNetAccountLoginForm);
					}
					finally
					{
						_cloudEmailLoginDialog = null;
					}
					LogEmailLoginRoute(lease.Proxy, battleNetAccountLoginForm.ProxyLoginConnections);
					outcome = new EmailLoginOutcome
					{
						LeaseId = lease.LeaseId,
						Token = battleNetAccountLoginForm.CapturedToken,
						FailureCode = battleNetAccountLoginForm.FailureCode
					};
				}
				catch
				{
					outcome = new EmailLoginOutcome
					{
						LeaseId = lease.LeaseId,
						FailureCode = "initialization-failed"
					};
				}
				EmailLoginReceiptStore.Save(license, outcome);
				string text = await FlushEmailLoginReceiptAsync(license);
				if (text != null)
				{
					AppendLog($"[云端邮箱登录] 账号 {lease.AccountId.Substring(0, 8)} 第 {lease.Attempt} 次：{((text == "success") ? "成功，Token 已同步云端" : ("未完成，已上报重试原因：" + text))}");
					await _studioSyncClient.ForceSyncAsync();
					if (outcome.FailureCode == "cancelled")
					{
						break;
					}
					await Task.Delay(TimeSpan.FromSeconds(2.0));
					outcome = null;
					continue;
				}
				break;
			}
		}
		catch
		{
			AppendLog("[云端邮箱登录] 暂时无法处理队列，连接恢复后继续；已捕获结果保留在加密回执中。");
		}
		finally
		{
			_emailLoginGate.Release();
			if (_emailLoginButton != null)
			{
				_emailLoginButton.Enabled = true;
			}
		}
	}

	private void LogEmailLoginRoute(LoginProxyConnection? proxy, int connections)
	{
		AppendLog((proxy == null) ? "[邮箱登录网络] 本次使用直连。" : ($"[邮箱登录网络] {proxy.Type.ToUpperInvariant()} {proxy.Host}:{proxy.Port}；已建立 {connections} 条战网登录代理连接。" + ((connections == 0) ? "未确认代理连接成功。" : "")));
	}

	private Control BuildOpponentEmoteReplyControls()
	{
		_opponentEmoteReplyCheckBox = CreateCheckBox("自动回复对手表情");
		_opponentEmoteReplyCheckBox.Name = "OpponentEmoteReplyCheckBox";
		_opponentEmoteReplyCheckBox.Checked = true;
		_opponentEmoteReplyComboBox = new ComboBox
		{
			Name = "OpponentEmoteReplyComboBox",
			DropDownStyle = ComboBoxStyle.DropDownList,
			Width = 112
		};
		_opponentEmoteReplyComboBox.Items.AddRange(((IEnumerable<(string, string)>)ReplyEmotes).Select((Func<(string, string), object>)(((string Id, string Label) e) => e.Label)).ToArray());
		_opponentEmoteReplyComboBox.SelectedIndex = 0;
		_opponentEmoteMinimum = Seconds("OpponentEmoteReplyMinSeconds", 1.1m);
		_opponentEmoteMaximum = Seconds("OpponentEmoteReplyMaxSeconds", 2.6m);
		FlowLayoutPanel flowLayoutPanel = new FlowLayoutPanel
		{
			Name = "OpponentEmoteReplyControls",
			AutoSize = true,
			WrapContents = true,
			FlowDirection = FlowDirection.LeftToRight,
			Margin = new Padding(0, 3, 0, 3)
		};
		flowLayoutPanel.Controls.Add(_opponentEmoteReplyCheckBox);
		flowLayoutPanel.Controls.Add(_opponentEmoteReplyComboBox);
		flowLayoutPanel.Controls.Add(UiLayout.Inline(CreateFieldLabel("随机延迟"), _opponentEmoteMinimum, CreateFieldLabel("～"), _opponentEmoteMaximum, CreateFieldLabel("秒")));
		uiToolTip.SetToolTip(_opponentEmoteReplyCheckBox, "可在上方选择账号单独设置。收到对手表情后随机延迟回复，每局最多随机回复 2～5 次；停止脚本后不回复。");
		_opponentEmoteReplyCheckBox.CheckedChanged += OpponentEmoteSettingsChanged;
		_opponentEmoteReplyComboBox.SelectedIndexChanged += OpponentEmoteSettingsChanged;
		_opponentEmoteMinimum.ValueChanged += OpponentEmoteSettingsChanged;
		_opponentEmoteMaximum.ValueChanged += OpponentEmoteSettingsChanged;
		return flowLayoutPanel;
		static NumericUpDown Seconds(string name, decimal value)
		{
			return new NumericUpDown
			{
				Name = name,
				Minimum = 0m,
				Maximum = 60m,
				DecimalPlaces = 1,
				Increment = 0.1m,
				Value = value,
				Width = 75
			};
		}
	}

	private void LoadOpponentEmoteSettings(BotSettings settings)
	{
		_opponentEmoteReplyCheckBox.Checked = settings.EnableOpponentEmoteReply;
		_opponentEmoteReplyComboBox.SelectedIndex = Array.FindIndex(ReplyEmotes, ((string Id, string Label) e) => e.Id == OpponentEmoteReplyPolicy.NormalizeType(settings.OpponentEmoteReplyType));
		_opponentEmoteMinimum.Value = (decimal)OpponentEmoteReplyPolicy.NormalizeSeconds(settings.OpponentEmoteReplyMinSeconds, 1.1);
		_opponentEmoteMaximum.Value = (decimal)OpponentEmoteReplyPolicy.NormalizeMaximum(settings.OpponentEmoteReplyMinSeconds, settings.OpponentEmoteReplyMaxSeconds);
		UpdateOpponentEmoteControls();
	}

	private void UpdateOpponentEmoteControls()
	{
		ComboBox opponentEmoteReplyComboBox = _opponentEmoteReplyComboBox;
		NumericUpDown opponentEmoteMinimum = _opponentEmoteMinimum;
		bool flag = (_opponentEmoteMaximum.Enabled = _opponentEmoteReplyCheckBox.Checked);
		bool enabled = (opponentEmoteMinimum.Enabled = flag);
		opponentEmoteReplyComboBox.Enabled = enabled;
	}

	private async void OpponentEmoteSettingsChanged(object? sender, EventArgs e)
	{
		if (_loadingSettingsIntoUi || !IsHandleCreated || IsDisposed)
		{
			return;
		}
		_loadingSettingsIntoUi = true;
		try
		{
			if (_opponentEmoteMinimum.Value > _opponentEmoteMaximum.Value)
			{
				if (sender == _opponentEmoteMaximum)
				{
					_opponentEmoteMinimum.Value = _opponentEmoteMaximum.Value;
				}
				else
				{
					_opponentEmoteMaximum.Value = _opponentEmoteMinimum.Value;
				}
			}
			UpdateOpponentEmoteControls();
		}
		finally
		{
			_loadingSettingsIntoUi = false;
		}
		SaveSettings(ReadSettingsFromUi());
		string accountId = _runtimeSettingsEditingAccountId;
		await _emoteConfigurationGate.WaitAsync();
		try
		{
			if (!IsDisposed)
			{
				await ApplyTrafficCaptureConfigurationToRunningClientsAsync(LoadSettings(), accountId);
			}
		}
		catch (Exception ex)
		{
			AppendLogThreadSafe("表情回复设置已保存，当前客户端同步失败：" + ex.Message);
		}
		finally
		{
			_emoteConfigurationGate.Release();
		}
	}

	private void InitializeGoldStudio()
	{
		try
		{
			foreach (GoldStudioLocalItem item in GoldStudioLocalStore.Load())
			{
				_goldStudioItems[item.ClaimId] = item;
			}
		}
		catch
		{
			_goldStudioJournalReady = false;
		}
		foreach (LoginCredential item2 in LoginCredentialStore.LoadAll())
		{
			if (string.IsNullOrWhiteSpace(item2.GoldStudioMetadata))
			{
				continue;
			}
			try
			{
				GoldStudioLocalItem goldStudioLocalItem = JsonSerializer.Deserialize<GoldStudioLocalItem>(item2.GoldStudioMetadata);
				if (goldStudioLocalItem != null && !_goldStudioItems.ContainsKey(goldStudioLocalItem.ClaimId))
				{
					_goldStudioItems[goldStudioLocalItem.ClaimId] = goldStudioLocalItem;
				}
			}
			catch
			{
				_goldStudioJournalReady = false;
			}
		}
		_studioSyncClient.GoldStudioRequest = BuildGoldStudioRequest;
		_studioSyncClient.EmailLoginRequested = () =>
		{
			if (!IsDisposed && IsHandleCreated)
			{
				BeginInvoke(async () =>
				{
					await ProcessCloudEmailLoginsAsync();
				});
			}
		};
		foreach (GoldStudioLocalItem item3 in _goldStudioItems.Values.Where((GoldStudioLocalItem i) => i.State == "completed" && i.CompletionSnapshot == null))
		{
			item3.State = "finalizing";
		}
		_studioSyncClient.GoldStudioResponse = ApplyGoldStudioResponseAsync;
		_studioSyncClient.DiagnosticLog = (string message) =>
		{
			AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] {message}");
		};
	}

	private GoldStudioLocalItem? GoldStudioItem(LoginCredential account)
	{
		return _goldStudioItems.Values.FirstOrDefault((GoldStudioLocalItem i) => i.LocalAccountId == account.Id);
	}

	private bool GoldStudioCanRun(LoginCredential account)
	{
		if (string.IsNullOrEmpty(account.GoldStudioMetadata))
		{
			return true;
		}
		return GetGoldStudioRunState(account) == GoldStudioRunState.Ready;
	}

	private GoldStudioRunState GetGoldStudioRunState(LoginCredential account)
	{
		GoldStudioLocalItem goldStudioLocalItem = GoldStudioItem(account);
		DateTime utcNow = DateTime.UtcNow;
		bool goldStudioJournalReady = _goldStudioJournalReady;
		bool flag = goldStudioLocalItem != null && goldStudioLocalItem.LicenseHash == GoldStudioLicenseHash;
		if (flag)
		{
			bool flag2;
			switch (goldStudioLocalItem.State)
			{
			case "completed":
			case "banned":
			case "abnormal":
			case "removed":
				flag2 = true;
				break;
			default:
				flag2 = false;
				break;
			}
			flag = !flag2;
		}
		bool journalReady = goldStudioJournalReady;
		bool assignmentValid = flag && (_goldStudioLastSyncUtc == DateTime.MinValue || _goldStudioConfirmedClaims.Contains(goldStudioLocalItem.ClaimId));
		LocalRuntimeSession localSession = _localSession;
		GoldStudioRunState goldStudioRunState = GoldStudioRunPolicy.Evaluate(journalReady, assignmentValid, (object)localSession != null && localSession.IsOnline && localSession.GoldStudioEnabled, _studioSyncClient.Enabled, _studioSyncClient.GoldStudioAuthorizationRejected, _goldStudioLastSyncUtc != DateTime.MinValue, _goldStudioEnabled, _goldStudioRunningEnabled, GoldStudioWithinTimeSlot(account), _studioSyncClient.Connected, utcNow - _goldStudioLastSyncUtc);
		if (goldStudioRunState == GoldStudioRunState.Ready && _goldStudioDeckCompatibilityBlocks.ContainsKey(account.Id))
		{
			return GoldStudioRunState.DeckCompatibilityUnavailable;
		}
		flag = ((goldStudioRunState == GoldStudioRunState.Ready || goldStudioRunState == GoldStudioRunState.ScheduleEnded) ? true : false);
		if (!flag || !(goldStudioLocalItem?.State == "finalizing"))
		{
			return goldStudioRunState;
		}
		return GoldStudioRunState.Finalizing;
	}

	private bool GoldStudioWithinSlot(LoginCredential account)
	{
		return GoldStudioCanRun(account);
	}

	private bool GoldStudioWithinTimeSlot(LoginCredential account)
	{
		GoldStudioLocalItem goldStudioLocalItem = GoldStudioItem(account);
		if (goldStudioLocalItem == null)
		{
			return false;
		}
		double totalMinutes = (DateTime.UtcNow + _goldStudioClockOffset).AddHours(8.0).TimeOfDay.TotalMinutes;
		if (totalMinutes >= (double)goldStudioLocalItem.StartMinute)
		{
			return totalMinutes < (double)goldStudioLocalItem.EndMinute;
		}
		return false;
	}

	private void LogGoldStudioRunState(LoginCredential account, GoldStudioRunState state)
	{
		GoldStudioLocalItem goldStudioLocalItem = GoldStudioItem(account);
		if (goldStudioLocalItem != null && Interlocked.Exchange(ref goldStudioLocalItem.LastLoggedRunState, (int)state) != (int)state)
		{
			double value = ((_goldStudioLastSyncUtc == DateTime.MinValue) ? (-1.0) : Math.Max(0.0, (DateTime.UtcNow - _goldStudioLastSyncUtc).TotalSeconds));
			AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [工作室] {GoldStudioRunPolicy.Describe(state)}；reason={state} licenseId={_localSession?.ConcurrencyLicenseId} deviceId={_studioSyncClient.DeviceId} accountId={account.Id} connected={_studioSyncClient.Connected} syncAgeSeconds={value:0} slot={goldStudioLocalItem.StartMinute}-{goldStudioLocalItem.EndMinute} leaseValid={_localSession?.IsOnline ?? false}");
		}
	}

	private bool GoldStudioMayCloseClient(LoginCredential account)
	{
		if (!string.IsNullOrEmpty(account.GoldStudioMetadata))
		{
			return GoldStudioRunPolicy.ShouldCloseClient(GetGoldStudioRunState(account));
		}
		return true;
	}

	private void EnsureGoldStudioRecoveryReady(LoginCredential account)
	{
		if (!string.IsNullOrEmpty(account.GoldStudioMetadata))
		{
			GoldStudioRunState goldStudioRunState = GetGoldStudioRunState(account);
			if (goldStudioRunState != GoldStudioRunState.Ready && !GoldStudioRunPolicy.ShouldCloseClient(goldStudioRunState))
			{
				throw new GoldStudioPreparationPausedException(goldStudioRunState);
			}
		}
	}

	private string ScheduleStopDescription(LoginCredential account)
	{
		if (!string.IsNullOrEmpty(account.GoldStudioMetadata))
		{
			return GoldStudioRunPolicy.Describe(GetGoldStudioRunState(account));
		}
		return "已到计划关闭时段";
	}

	private MatchStartPreflightResult? CheckGoldStudioBeforeMatch(LoginCredential account, BotAccountSession session)
	{
		GoldStudioRunState goldStudioRunState = GetGoldStudioRunState(account);
		if (goldStudioRunState == GoldStudioRunState.Ready)
		{
			return null;
		}
		LogGoldStudioRunState(account, goldStudioRunState);
		string text = GoldStudioRunPolicy.Describe(goldStudioRunState);
		QueueAccountStopAfterPreflight(account, session, text, disarmSchedule: false, GoldStudioRunPolicy.ShouldCloseClient(goldStudioRunState));
		return MatchStartPreflightResult.StopFor(text);
	}

	private bool GoldStudioHasStartCapacity(LoginCredential account)
	{
		return (from i in _goldStudioItems.Values
			where i.LocalAccountId != account.Id
			select i.LocalAccountId).Distinct(StringComparer.OrdinalIgnoreCase).Count((string id) => _goldStudioStarting.Contains(id) || IsBotRunning(id) || IsClientRunning(id)) < _goldStudioCapacity;
	}

	private Task<T> GoldUiAsync<T>(Func<Task<T>> action)
	{
		if (!InvokeRequired)
		{
			return action();
		}
		TaskCompletionSource<T> completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
		BeginInvoke(async () =>
		{
			try
			{
				TaskCompletionSource<T> taskCompletionSource = completion;
				taskCompletionSource.TrySetResult(await action());
			}
			catch (Exception exception)
			{
				completion.TrySetException(exception);
			}
		});
		return completion.Task;
	}

	private GoldStudioDeviceRequest BuildGoldStudioRequest()
	{
		if (InvokeRequired)
		{
			return Invoke((Func<GoldStudioDeviceRequest>)BuildGoldStudioRequest);
		}
		GoldStudioDeviceRequest goldStudioDeviceRequest = new GoldStudioDeviceRequest
		{
			Protocol = 4
		};
		if (!_goldStudioJournalReady)
		{
			return goldStudioDeviceRequest;
		}
		goldStudioDeviceRequest.LocalAccounts.AddRange(_accountCache.Values.Where((LoginCredential a) => string.IsNullOrEmpty(a.GoldStudioMetadata) && GoldStudioItem(a) == null).Select(ToRemoteAccount));
		foreach (GoldStudioLocalItem item in _goldStudioItems.Values.Where((GoldStudioLocalItem i) => i.LicenseHash == GoldStudioLicenseHash))
		{
			_accountCache.TryGetValue(item.LocalAccountId, out LoginCredential value);
			bool flag = value != null && GameAccountRestrictionClassifier.IsRestrictedState(value.GameAccountRestrictionState);
			List<GoldStudioReport> reports = goldStudioDeviceRequest.Reports;
			GoldStudioReport goldStudioReport = new GoldStudioReport();
			goldStudioReport.AccountId = item.AccountId;
			goldStudioReport.ClaimId = item.ClaimId;
			goldStudioReport.LocalAccountId = item.LocalAccountId;
			goldStudioReport.LocalPresent = value != null;
			GoldStudioReport goldStudioReport2 = goldStudioReport;
			bool flag2;
			switch (item.State)
			{
			case "completed":
			case "banned":
			case "abnormal":
			case "removed":
				flag2 = true;
				break;
			default:
				flag2 = false;
				break;
			}
			GoldStudioReport goldStudioReport3 = goldStudioReport2;
			string state;
			if (flag2)
			{
				state = item.State;
			}
			else if (flag)
			{
				state = "banned";
			}
			else if (item.State == "finalizing")
			{
				state = "finalizing";
			}
			else
			{
				state = (IsBotRunning(item.LocalAccountId) ? "running" : "assigned");
			}
			goldStudioReport3.State = state;
			goldStudioReport.CompletionSnapshot = item.CompletionSnapshot;
			goldStudioReport.DeferReviewRevision = ((item.ReviewDeferred && item.State == "finalizing" && value != null && item.CompletionSnapshot == null && !IsClientRunning(value.Id) && !IsBotRunning(value.Id) && GetGoldStudioRunState(value) == GoldStudioRunState.Finalizing) ? new long?(item.ConfigurationRevision) : ((long?)null));
			goldStudioReport.FailureKind = item.FailureKind;
			goldStudioReport.Gold = item.Gold ?? GetRemoteProgressFromGrid(item.LocalAccountId)?.Gold;
			goldStudioReport.RestrictionCode = value?.GameAccountRestrictionErrorCode ?? item.RestrictionCode;
			goldStudioReport.RestrictionName = value?.GameAccountRestrictionErrorName ?? item.RestrictionName;
			GoldStudioReport goldStudioReport4 = goldStudioReport;
			string error;
			if (item.Error.Length > 0)
			{
				error = item.Error;
			}
			else if (item.State == "removed")
			{
				error = "已从设备移除";
			}
			else if (item.State == "completed")
			{
				error = "工作室目标已达标，等待云端确认";
			}
			else if (flag)
			{
				error = "游戏已明确标记账号受限";
			}
			else
			{
				error = ((value == null) ? "等待导入" : GetAccountRuntimeStatusText(value));
			}
			goldStudioReport4.Error = error;
			reports.Add(goldStudioReport);
			if (value != null && item.State == "finalizing" && item.CompletionSnapshot == null)
			{
				QueueGoldStudioFinalization(value, item);
			}
		}
		return goldStudioDeviceRequest;
	}

	private Task ApplyGoldStudioResponseAsync(GoldStudioDeviceResponse response)
	{
		return GoldUiAsync(async () =>
		{
			if (!_goldStudioJournalReady)
			{
				throw new InvalidOperationException("金币工作室本地回执文件无法读取，请保留文件并联系维护者。");
			}
			_goldStudioEnabled = response.Enabled;
			_goldStudioRunningEnabled = response.RunningEnabled;
			_goldStudioConfirmedClaims = (from a in response.Assignments
				where !a.Completed && !a.Banned && !a.Abnormal && !a.DeleteRequested
				select a.ClaimId).ToHashSet(StringComparer.OrdinalIgnoreCase);
			_goldStudioCapacity = response.PerSlotCapacity;
			_goldStudioLastSyncUtc = DateTime.UtcNow;
			if (response.ServerTimeUtc != default(DateTime))
			{
				_goldStudioClockOffset = response.ServerTimeUtc - _goldStudioLastSyncUtc;
			}
			if (!response.Enabled && response.Assignments.Count == 0 && _goldStudioItems.IsEmpty)
			{
				return true;
			}
			string journalBefore = JsonSerializer.Serialize(_goldStudioItems.Values.OrderBy((GoldStudioLocalItem i) => i.ClaimId));
			bool accountsChanged = false;
			bool scheduleChanged = false;
			if (!response.RunningEnabled)
			{
				LoginCredential[] array = _accountCache.Values.Where((LoginCredential a) =>
				{
					if (!(GoldStudioItem(a)?.LicenseHash == GoldStudioLicenseHash))
					{
						if (response.Enabled)
						{
							LocalRuntimeSession? localSession = _localSession;
							if ((object)localSession != null && localSession.GoldStudioEnabled)
							{
								return string.IsNullOrEmpty(a.GoldStudioMetadata);
							}
						}
						return false;
					}
					return true;
				}).ToArray();
				foreach (LoginCredential local in array)
				{
					await _accountOperations.RunAsync(local.Id, async (CancellationToken _) =>
					{
						scheduleChanged |= DisarmScheduleForAccount(local.Id);
						if (local.AutoRunEnabled)
						{
							local.AutoRunEnabled = false;
							LoginCredentialStore.Save(local);
							accountsChanged = true;
						}
						if (IsBotRunning(local.Id))
						{
							await StopBotForAccountAsync(local.Id);
						}
						if (IsClientRunning(local.Id))
						{
							await StopClientForAccountAsync(local);
						}
					});
				}
			}
			if (response.LocalAdoptionPaused)
			{
				BattleNetAccountLoginForm cloudEmailLoginDialog = _cloudEmailLoginDialog;
				if (cloudEmailLoginDialog != null && !cloudEmailLoginDialog.IsDisposed)
				{
					cloudEmailLoginDialog.Close();
				}
			}
			foreach (string removedClaimId in response.RemovedClaimIds)
			{
				_goldStudioItems.TryRemove(removedClaimId, out GoldStudioLocalItem _);
			}
			foreach (GoldStudioAssignment assignment in response.Assignments)
			{
				if (!_goldStudioItems.TryGetValue(assignment.ClaimId, out GoldStudioLocalItem item))
				{
					item = new GoldStudioLocalItem
					{
						AccountId = assignment.AccountId,
						ClaimId = assignment.ClaimId,
						LocalAccountId = (string.IsNullOrEmpty(assignment.LocalAccountId) ? Guid.NewGuid().ToString("N") : assignment.LocalAccountId),
						LicenseHash = GoldStudioLicenseHash,
						TargetGold = assignment.TargetGold,
						StopCondition = assignment.StopCondition,
						TargetRank = assignment.TargetRank,
						DeckPreset = assignment.DeckPreset,
						Mode = GoldStudioAssignmentMode(assignment),
						StartMinute = assignment.StartMinute,
						EndMinute = assignment.EndMinute
					};
					_goldStudioItems[item.ClaimId] = item;
					GoldStudioLocalStore.Save(_goldStudioItems.Values);
				}
				if (!(item.LicenseHash != GoldStudioLicenseHash))
				{
					_accountCache.TryGetValue(item.LocalAccountId, out LoginCredential account);
					if (assignment.Completed || assignment.Banned || assignment.Abnormal || assignment.DeleteRequested)
					{
						GoldStudioLocalItem goldStudioLocalItem = item;
						string state = (assignment.DeleteRequested ? "removed" : (assignment.Abnormal ? "abnormal" : (assignment.Banned ? "banned" : "completed")));
						goldStudioLocalItem.State = state;
						if (account != null)
						{
							await _accountOperations.RunAsync(account.Id, async (CancellationToken _) =>
							{
								DisarmScheduleForAccount(account.Id);
								scheduleChanged = true;
								await StopBotForAccountAsync(account.Id);
								if (IsClientRunning(account.Id))
								{
									await StopClientForAccountAsync(account);
								}
								item.State = "removed";
								GoldStudioLocalStore.Save(_goldStudioItems.Values);
								LoginCredentialStore.DeleteAccount(account.Id);
								accountsChanged = true;
							});
						}
						else
						{
							item.State = "removed";
						}
					}
					else if (!response.Enabled)
					{
						if (account != null)
						{
							await _accountOperations.RunAsync(account.Id, async (CancellationToken _) =>
							{
								await StopAccountAtScheduleBoundaryAsync(account);
							});
						}
					}
					else
					{
						if (item.ReviewDeferred && item.State == "finalizing" && response.RunningEnabled && item.ConfigurationRevision == assignment.ConfigurationRevision && DateTime.UtcNow - item.ReviewDeferredAtUtc > TimeSpan.FromMinutes(2.0))
						{
							item.ReviewDeferred = false;
							item.ReviewFailures = 0;
							item.Error = "云端仍保留本次分配，重新登录复核。";
						}
						if (account == null && item.State != "removed" && !string.IsNullOrEmpty(assignment.Configuration.Token))
						{
							try
							{
								RemoteAccountSyncItem config = assignment.Configuration;
								if (LoginCredentialStore.LoadAll().Any((LoginCredential a) => a.Account.Equals(config.Account, StringComparison.OrdinalIgnoreCase) && a.Region.Equals(config.Region, StringComparison.OrdinalIgnoreCase)))
								{
									throw new InvalidOperationException("设备已存在同名同区服普通账号，未覆盖；请先处理账号冲突。");
								}
								LoginCredentialStore.Save(new LoginCredential
								{
									Id = item.LocalAccountId,
									Account = config.Account,
									Region = config.Region,
									Token = config.Token,
									AutoRunEnabled = response.RunningEnabled,
									RunStartTime = config.RunStartTime,
									RunEndTime = config.RunEndTime,
									RunMode = config.RunMode,
									ConstructedFormat = config.ConstructedFormat,
									StrategyName = config.StrategyName,
									ConstructedStrategyName = config.ConstructedStrategyName,
									ArenaStrategyName = config.ArenaStrategyName,
									ConstructedAutoQueue = true,
									ConstructedDryRun = false,
									ConstructedDeckIndex = 0,
									Note = "金币号工作室",
									GoldStudioMetadata = JsonSerializer.Serialize(item)
								});
								account = LoginCredentialStore.LoadById(item.LocalAccountId);
								item.Error = "";
								accountsChanged = true;
							}
							catch
							{
								item.Error = "账号导入失败：请检查本地同名账号、Token 归属或磁盘状态。";
							}
						}
						bool flag = account != null;
						if (flag)
						{
							bool flag2;
							switch (item.State)
							{
							case "completed":
							case "banned":
							case "abnormal":
							case "removed":
								flag2 = true;
								break;
							default:
								flag2 = false;
								break;
							}
							flag = !flag2;
						}
						if (flag && !GameAccountRestrictionClassifier.IsRestrictedState(account.GameAccountRestrictionState))
						{
							if (item.ConfigurationRevision != assignment.ConfigurationRevision || string.IsNullOrEmpty(account.GoldStudioMetadata))
							{
								await _accountOperations.RunAsync(account.Id, async (CancellationToken _) =>
								{
									if (IsBotRunning(account.Id))
									{
										await StopBotForAccountAsync(account.Id);
									}
									if (IsClientRunning(account.Id))
									{
										await StopClientForAccountAsync(account);
									}
									RemoteAccountSyncItem configuration = assignment.Configuration;
									item.TargetGold = assignment.TargetGold;
									item.StartMinute = assignment.StartMinute;
									item.EndMinute = assignment.EndMinute;
									item.StopCondition = assignment.StopCondition;
									item.TargetRank = assignment.TargetRank;
									item.DeckPreset = assignment.DeckPreset;
									item.Mode = GoldStudioAssignmentMode(assignment);
									item.ConfigurationRevision = assignment.ConfigurationRevision;
									if (item.State == "finalizing")
									{
										item.State = "assigned";
										item.CompletionSnapshot = null;
										item.Gold = null;
										item.Error = "";
										item.ReviewFailures = 0;
										item.ReviewDeferred = false;
									}
									account.RunMode = configuration.RunMode;
									account.ConstructedFormat = configuration.ConstructedFormat;
									if (!string.IsNullOrEmpty(configuration.StrategyName))
									{
										account.StrategyName = configuration.StrategyName;
									}
									if (!string.IsNullOrEmpty(configuration.ConstructedStrategyName))
									{
										account.ConstructedStrategyName = configuration.ConstructedStrategyName;
									}
									if (!string.IsNullOrEmpty(configuration.ArenaStrategyName))
									{
										account.ArenaStrategyName = configuration.ArenaStrategyName;
									}
									account.RunStartTime = configuration.RunStartTime;
									account.RunEndTime = configuration.RunEndTime;
									account.SchedulePeriods.Clear();
									account.AccountExpiresAtUtcTicks = 0L;
									account.ConstructedDeckName = "";
									account.ConstructedDeckIndex = 0;
									account.ConstructedAutoQueue = true;
									account.ConstructedDryRun = false;
									account.AutoRunEnabled = response.RunningEnabled;
									account.GoldStudioMetadata = JsonSerializer.Serialize(item);
									LoginCredentialStore.Save(account);
									accountsChanged = true;
								});
							}
							if (account.AutoRunEnabled != response.RunningEnabled)
							{
								account.AutoRunEnabled = response.RunningEnabled;
								LoginCredentialStore.Save(account);
								accountsChanged = true;
							}
							if (response.RunningEnabled && !_scheduleArmedAccountIds.Contains(account.Id))
							{
								ArmScheduleForAccount(account);
								scheduleChanged = true;
							}
						}
					}
				}
			}
			if (journalBefore != JsonSerializer.Serialize(_goldStudioItems.Values.OrderBy((GoldStudioLocalItem i) => i.ClaimId)))
			{
				GoldStudioLocalStore.Save(_goldStudioItems.Values);
			}
			if (scheduleChanged)
			{
				PersistScheduleArmedAccountIds();
			}
			if (accountsChanged)
			{
				RefreshAccountUi();
			}
			BeginInvoke(async () =>
			{
				await EvaluateScheduleAsync();
			});
			return true;
		});
	}

	private BotSettings ApplyGoldStudioRuntimeSettings(LoginCredential account, BotSettings settings)
	{
		if (_goldStudioEnabled && !(GoldStudioItem(account)?.LicenseHash != GoldStudioLicenseHash))
		{
			return settings with
			{
				EnableConstructedDeckRotation = true,
				ConstructedDeckRotationInterval = 1,
				ConstructedDeckRotationDeckNames = "",
				ConstructedDeckName = (string.IsNullOrWhiteSpace(account.ConstructedDeckName) ? "" : settings.ConstructedDeckName),
				ConstructedDeckIndex = (string.IsNullOrWhiteSpace(account.ConstructedDeckName) ? new int?(Math.Max(0, account.ConstructedDeckIndex)) : settings.ConstructedDeckIndex)
			};
		}
		return settings;
	}

	private async Task InitializeGoldStudioFirstDeckAsync(LoginCredential account, IReadOnlyList<ConstructedRotationDeck> catalog, UnityBridgeClient client, CancellationToken ct)
	{
		if (GoldStudioItem(account) == null)
		{
			return;
		}
		if (catalog.Count == 0)
		{
			throw new InvalidOperationException("没有可匹配的完整卡组，请在炉石中补齐卡牌后重试。");
		}
		bool preset = !string.IsNullOrWhiteSpace(GoldStudioItem(account)?.DeckPreset);
		ConstructedRotationDeck first = (preset ? catalog[0] : catalog.FirstOrDefault((ConstructedRotationDeck d) => d.Name.Equals(account.ConstructedDeckName, StringComparison.OrdinalIgnoreCase)));
		if (first == null)
		{
			BridgeResponse bridgeResponse = await client.SendAsync("constructedDecks", new { }, 8000, ct);
			if (!bridgeResponse.Ok || !bridgeResponse.Data.TryGetProperty("decks", out var value) || value.ValueKind != JsonValueKind.Array)
			{
				throw new InvalidOperationException("无法确认首个可用卡组的顺序，暂不开始匹配。");
			}
			first = (from d in value.EnumerateArray()
				where d.TryGetProperty("index", out var value2) && value2.TryGetInt32(out var _)
				orderby d.GetProperty("index").GetInt32()
				select (!d.TryGetProperty("normalizedName", out var value2)) ? null : value2.GetString() into name
				select catalog.FirstOrDefault((ConstructedRotationDeck d) => d.Name.Equals(name, StringComparison.OrdinalIgnoreCase))).FirstOrDefault((ConstructedRotationDeck d) => d != null);
		}
		if (first == null)
		{
			throw new InvalidOperationException("当前选卡界面未找到可匹配卡组，暂不开始匹配。");
		}
		ConstructedFormat targetFormat = ((ConstructedSettings.ParseFormat(account.ConstructedFormat) == ConstructedFormat.Casual) ? ConstructedFormat.Casual : first.Format);
		if (preset)
		{
			await SaveGoldStudioSelectedDeckAsync(account.Id, targetFormat, first.Name, ct);
		}
		else
		{
			if (account.ConstructedDeckName == first.Name && ConstructedSettings.ParseFormat(account.ConstructedFormat) == targetFormat)
			{
				return;
			}
			await GoldUiAsync(() =>
			{
				LoginCredential loginCredential = LoginCredentialStore.LoadById(account.Id);
				if (loginCredential == null)
				{
					return Task.FromResult(result: false);
				}
				loginCredential.ConstructedDeckName = first.Name;
				loginCredential.ConstructedDeckIndex = -1;
				loginCredential.ConstructedFormat = ConstructedSettings.FormatToSettingValue(targetFormat);
				LoginCredentialStore.Save(loginCredential);
				_accountCache[loginCredential.Id] = loginCredential;
				AppendLog($"[{GetLogAccount(loginCredential)}] 金币工作室已选择可用卡组：{first.Name}（{loginCredential.ConstructedFormat}）。");
				RefreshAccountUi(loginCredential.Id);
				return Task.FromResult(result: true);
			});
		}
	}

	private bool MarkGoldStudioTokenFailure(LoginCredential account)
	{
		GoldStudioLocalItem goldStudioLocalItem = GoldStudioItem(account);
		if (goldStudioLocalItem == null || goldStudioLocalItem.LicenseHash != GoldStudioLicenseHash)
		{
			return false;
		}
		goldStudioLocalItem.State = "abnormal";
		goldStudioLocalItem.FailureKind = "token-rejected";
		goldStudioLocalItem.Error = "Token 登录失败，已停止本账号，等待云端确认后自动替换账号。";
		GoldStudioLocalStore.Save(_goldStudioItems.Values);
		LoginCredential loginCredential = LoginCredentialStore.LoadById(account.Id);
		if (loginCredential != null)
		{
			loginCredential.AutoRunEnabled = false;
			loginCredential.GoldStudioMetadata = JsonSerializer.Serialize(goldStudioLocalItem);
			LoginCredentialStore.Save(loginCredential);
		}
		DisarmScheduleForAccount(account.Id);
		PersistScheduleArmedAccountIds();
		RunOnUi(() =>
		{
			RefreshAccountUi(account.Id);
		});
		return true;
	}

	private static string GoldStudioAssignmentMode(GoldStudioAssignment assignment)
	{
		if (!(assignment.Configuration.RunMode == "Constructed"))
		{
			return assignment.Configuration.RunMode;
		}
		return "Constructed:" + assignment.Configuration.ConstructedFormat;
	}

	private static int GoldStudioRankLevel(HearthstoneConstructedRankSnapshot rank)
	{
		if (rank.Available && !rank.IsNewPlayer)
		{
			if (!rank.IsLegend)
			{
				int starLevel = rank.StarLevel;
				if (starLevel < 1 || starLevel > 50)
				{
					return -1;
				}
				return rank.StarLevel;
			}
			return 51;
		}
		return -1;
	}

	private static bool? GoldStudioTargetMet(GoldStudioLocalItem item, HearthstoneAccountDetailsSnapshot snapshot)
	{
		if (snapshot.InGame || !snapshot.LoggedIn)
		{
			return null;
		}
		if (item.StopCondition == "Gold")
		{
			if (!snapshot.GoldAvailable)
			{
				return null;
			}
			return snapshot.Gold >= item.TargetGold;
		}
		if (item.StopCondition != "Rank" || !GoldStudioConfigurationPolicy.IsRankedMode(item.Mode))
		{
			return null;
		}
		HearthstoneConstructedRankSnapshot hearthstoneConstructedRankSnapshot = ((item.Mode == "Constructed:Wild") ? snapshot.WildRank : snapshot.StandardRank);
		if (!hearthstoneConstructedRankSnapshot.Available)
		{
			return null;
		}
		return GoldStudioConfigurationPolicy.RankReached(item.TargetRank, GoldStudioRankLevel(hearthstoneConstructedRankSnapshot));
	}

	private static string GoldStudioTargetDescription(GoldStudioLocalItem item)
	{
		if (!(item.StopCondition == "Rank"))
		{
			return $"金币 {item.TargetGold}";
		}
		return ((item.Mode == "Constructed:Wild") ? "狂野段位 " : "标准段位 ") + GoldStudioConfigurationPolicy.RankLabel(item.TargetRank);
	}

	private async Task<string?> EvaluateGoldStudioSnapshotAsync(LoginCredential account, HearthstoneAccountDetailsSnapshot snapshot)
	{
		GoldStudioLocalItem item = GoldStudioItem(account);
		if (item == null || item.LicenseHash != GoldStudioLicenseHash)
		{
			return null;
		}
		if (item.State == "finalizing")
		{
			return "工作室目标已达标，正在复核并同步最终账号数据。";
		}
		if (item.State == "completed")
		{
			return "已达到工作室目标 " + GoldStudioTargetDescription(item) + "，等待云端确认。";
		}
		if (GoldStudioTargetMet(item, snapshot) != true)
		{
			return null;
		}
		await GoldUiAsync(() =>
		{
			item.Gold = snapshot.Gold;
			item.State = "finalizing";
			item.CompletionSnapshot = null;
			item.IdleReviewClient = GetCurrentManagedClientIdentity(account.Id);
			item.ReviewFailures = 0;
			item.ReviewDeferred = false;
			item.Error = "工作室目标已达标，正在重新读取最终账号数据，尚未完成。";
			GoldStudioLocalStore.Save(_goldStudioItems.Values);
			LoginCredential loginCredential = LoginCredentialStore.LoadById(account.Id);
			if (loginCredential != null)
			{
				loginCredential.GoldStudioMetadata = JsonSerializer.Serialize(item);
				LoginCredentialStore.Save(loginCredential);
			}
			QueueGoldStudioFinalization(account, item);
			return Task.FromResult(result: true);
		});
		return "已达到工作室目标 " + GoldStudioTargetDescription(item) + "，保留炉石，复核数据并等待云端确认后自动换号。";
	}

	private void LogStudioReview(LoginCredential account, string message)
	{
		AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [{GetLogAccount(account)}] [工作室] {message}");
	}

	private bool CurrentReview(LoginCredential account, GoldStudioLocalItem item, long revision)
	{
		if (GoldStudioItem(account) == item && item.State == "finalizing" && item.ConfigurationRevision == revision && item.CompletionSnapshot == null && !_hearthstoneUpdatePaused && IsConcurrencyStartCurrent(account.Id))
		{
			return GetGoldStudioRunState(account) == GoldStudioRunState.Finalizing;
		}
		return false;
	}

	private void QueueGoldStudioFinalization(LoginCredential account, GoldStudioLocalItem item)
	{
		if (item.ReviewDeferred || item.CompletionSnapshot != null || GetGoldStudioRunState(account) != GoldStudioRunState.Finalizing || !_goldStudioFinalizing.Add(item.ClaimId))
		{
			return;
		}
		if (IsDisposed || Disposing)
		{
			_goldStudioFinalizing.Remove(item.ClaimId);
			return;
		}
		long revision = item.ConfigurationRevision;
		Action finalizeReview = async () =>
		{
			try
			{
				await _accountOperations.RunAsync(account.Id, async (CancellationToken ct) =>
				{
					if (CurrentReview(account, item, revision))
					{
						await StopBotForAccountAsync(account.Id);
						if (CurrentReview(account, item, revision))
						{
							if (!IsClientRunning(account.Id))
							{
								if (!GoldStudioHasStartCapacity(account) || !_goldStudioStarting.Add(account.Id))
								{
									return;
								}
								try
								{
									if (!(await EnsureClientForAccountAsync(account, ct, stopUnauthenticatedClientOnFailure: true)))
									{
										return;
									}
								}
								finally
								{
									_goldStudioStarting.Remove(account.Id);
								}
							}
							if (CurrentReview(account, item, revision))
							{
								ManagedClientIdentity identity = GetCurrentManagedClientIdentity(account.Id);
								if (identity == null || !identity.IsRunning())
								{
									item.Error = "等待确认本账号客户端进程，稍后复核。";
									LogStudioReview(account, item.Error);
								}
								else
								{
									UnityBridgeClient client = new UnityBridgeClient(GetPipeName(account.Id));
									GoldStudioReview review = new GoldStudioReview();
									try
									{
										if (await WaitForGoldStudioCompletionMainMenuAsync(account, client, ct, review) && CurrentReview(account, item, revision) && identity.IsRunning())
										{
											await CaptureGoldStudioCompletionAsync(account, item, review, client, identity, ct);
										}
									}
									catch (Exception ex3) when ((ex3 is TimeoutException || ex3 is IOException) ? true : false)
									{
										review.Reason = "游戏通信暂时中断 " + ex3.GetType().Name;
									}
									if (CurrentReview(account, item, revision))
									{
										await HandleFailedReviewAsync(account, item, revision, identity, client, review, ct);
									}
								}
							}
						}
					}
				}, null, _accountDetailsCancellation.Token);
			}
			catch (OperationCanceledException) when (_accountDetailsCancellation.IsCancellationRequested)
			{
			}
			catch (Exception ex2) when (!MemoryFailure.Is(ex2))
			{
				if (CurrentReview(account, item, revision))
				{
					item.Error = "复核暂未完成（" + ex2.GetType().Name + "），等待重试。";
				}
				LogStudioReview(account, "最终数据复核暂未完成，原因=" + ex2.GetType().Name);
			}
			finally
			{
				_goldStudioFinalizing.Remove(item.ClaimId);
			}
		};
		try
		{
			BeginInvoke(finalizeReview);
		}
		catch (InvalidOperationException) when (IsDisposed || Disposing)
		{
			_goldStudioFinalizing.Remove(item.ClaimId);
		}
	}

	private async Task HandleFailedReviewAsync(LoginCredential account, GoldStudioLocalItem item, long revision, ManagedClientIdentity identity, UnityBridgeClient client, GoldStudioReview review, CancellationToken ct)
	{
		item.Error = "最终复核等待重试，" + review.Reason + "。";
		LogStudioReview(account, item.Error + " " + review.MenuState);
		if (!identity.IsRunning() || IsBotRunning(account.Id))
		{
			return;
		}
		BridgeResponse bridgeResponse = await client.SendAsync("mainMenuState", new
		{
			finalReview = true
		}, 8000, ct);
		if (bridgeResponse.Ok)
		{
			if (bridgeResponse.Data.ValueKind != JsonValueKind.Object || !bridgeResponse.Data.TryGetProperty("activeGameplay", out var value) || value.ValueKind != JsonValueKind.False
				|| !bridgeResponse.Data.TryGetProperty("scene", out var reviewScene) || reviewScene.ValueKind != JsonValueKind.String)
			{
				item.IdleReviewClient = null;
				return;
			}
			if (GoldStudioReview.AtReviewHub(bridgeResponse.Data))
			{
				item.IdleReviewClient = identity;
			}
		}
		else
		{
			review.MenuUnavailable(bridgeResponse.Error, DateTimeOffset.UtcNow);
			bool flag = (!review.SawIdleHub && item.IdleReviewClient != identity) || !review.SustainedTimeout(DateTimeOffset.UtcNow);
			if (!flag)
			{
				flag = !(await Task.Run(() => IsUnresponsiveReviewWindow(identity), ct));
			}
			if (flag)
			{
				return;
			}
			LogStudioReview(account, "已确认的局外进程持续通信超时，且游戏窗口无响应。");
		}
		if (!CurrentReview(account, item, revision) || IsBotRunning(account.Id) || !identity.IsRunning() || GetCurrentManagedClientIdentity(account.Id) != identity)
		{
			return;
		}
		item.ReviewFailures++;
		SaveGoldStudioCompletionState(account, item);
		if (item.ReviewFailures == 2 || item.ReviewFailures >= 4)
		{
			ct.ThrowIfCancellationRequested();
			await StopClientForRecoveryIdentityAsync(account, identity);
			await ReleaseIdleClientCapacityAsync(account.Id);
			if (CurrentReview(account, item, revision) && !identity.IsRunning() && !IsClientRunning(account.Id))
			{
				item.ReviewDeferred = item.ReviewFailures >= 4;
				item.ReviewDeferredAtUtc = (item.ReviewDeferred ? DateTime.UtcNow : default(DateTime));
				item.IdleReviewClient = null;
				item.Error = (item.ReviewDeferred ? ("重登后复核仍未通过（" + review.Reason + "），等待云端安排稍后复核。") : ("复核连续未通过（" + review.Reason + "），将重新登录本账号刷新数据。"));
				SaveGoldStudioCompletionState(account, item);
				LogStudioReview(account, item.Error);
				_studioSyncClient.RequestGoldStudioSync();
			}
		}
	}

	private static bool IsUnresponsiveReviewWindow(ManagedClientIdentity identity)
	{
		try
		{
			using Process process = Process.GetProcessById(identity.ProcessId);
			return identity.Matches(process) && process.MainWindowHandle != IntPtr.Zero && !process.Responding;
		}
		catch (Exception ex) when ((ex is ArgumentException || ex is InvalidOperationException || ex is Win32Exception) ? true : false)
		{
			return false;
		}
	}

	private async Task<bool> WaitForGoldStudioCompletionMainMenuAsync(LoginCredential account, UnityBridgeClient client, CancellationToken ct, GoldStudioReview? review = null)
	{
		MainMenuStartupCoordinator startup = new MainMenuStartupCoordinator(client)
		{
			IncludeEndOfGameXp = (review != null)
		};
		DateTimeOffset deadline = DateTimeOffset.UtcNow.AddMinutes(2.0);
		LogStudioReview(account, "返回主界面，等待动画和账号数据稳定后复核。");
		DateTimeOffset nextDiagnostic = DateTimeOffset.UtcNow.AddSeconds(12.0);
		while (DateTimeOffset.UtcNow < deadline)
		{
			ct.ThrowIfCancellationRequested();
			GoldStudioRunState goldStudioRunState = GetGoldStudioRunState(account);
			bool stopWaiting;
			if (review != null)
			{
				stopWaiting = goldStudioRunState != GoldStudioRunState.Finalizing;
			}
			else
			{
				stopWaiting = goldStudioRunState != GoldStudioRunState.Ready && goldStudioRunState != GoldStudioRunState.Finalizing;
			}
			if (stopWaiting)
			{
				LogGoldStudioRunState(account, goldStudioRunState);
				return false;
			}
			BridgeResponse state = await client.SendAsync("mainMenuState", new
			{
				finalReview = (review != null)
			}, 8000, ct);
			if (!state.Ok || state.Data.ValueKind != JsonValueKind.Object
				|| !state.Data.TryGetProperty("activeGameplay", out var gameplay) || gameplay.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
				|| !state.Data.TryGetProperty("scene", out var sceneValue) || sceneValue.ValueKind != JsonValueKind.String)
			{
				review?.MenuUnavailable(state.Error, DateTimeOffset.UtcNow);
				if (review != null)
				{
					GoldStudioLocalItem goldStudioLocalItem = GoldStudioItem(account);
					if (goldStudioLocalItem != null && goldStudioLocalItem.State == "finalizing")
					{
						goldStudioLocalItem.Error = "最终复核中，" + review.Reason + "，等待游戏恢复响应。";
					}
				}
				LogStudioReview(account, (review?.Reason ?? "主界面状态暂时不可用") + "，稍后重试。");
				await Task.Delay(2000, ct);
				continue;
			}
			if (gameplay.GetBoolean())
			{
				if (review != null)
				{
					review.Reason = "仍在对局中";
					GoldStudioLocalItem goldStudioLocalItem2 = GoldStudioItem(account);
					if (goldStudioLocalItem2 != null)
					{
						goldStudioLocalItem2.IdleReviewClient = null;
					}
				}
				LogStudioReview(account, "仍在对局中，等待结算后复核。");
				return false;
			}
			string scene = sceneValue.GetString();
			if (review != null)
			{
				review.Reason = startup.Status;
				if (review.ObserveMenu(state.Data, DateTimeOffset.UtcNow))
				{
					LogStudioReview(account, "大厅已稳定25秒，" + review.Reason + "，改为只读复核三次。" + review.MenuState);
					return true;
				}
				if (DateTimeOffset.UtcNow >= nextDiagnostic)
				{
					GoldStudioLocalItem goldStudioLocalItem3 = GoldStudioItem(account);
					if (goldStudioLocalItem3 != null && goldStudioLocalItem3.State == "finalizing")
					{
						goldStudioLocalItem3.Error = "最终复核中，" + review.Reason + "。" + review.MenuState;
					}
					LogStudioReview(account, "复核准备中，" + review.Reason + "，" + review.MenuState);
					nextDiagnostic = DateTimeOffset.UtcNow.AddSeconds(30.0);
				}
			}
			if (scene == "TOURNAMENT")
			{
				await client.SendAsync("returnNewcomerToMainMenu", null, 8000, ct);
			}
			else
			{
				bool mainMenuScene = string.IsNullOrEmpty(scene) || scene == "HUB" || scene == "LOGIN";
				if (!mainMenuScene && (review != null || !ReadBridgeBoolean(state.Data, "atMainMenu")))
				{
					if (!(await client.SendAsync("returnAccountDetailsToMainMenu", null, 8000, ct)).Ok && review != null)
					{
						review.Reason = "从" + scene + "返回大厅失败";
					}
				}
				else if (!(await startup.TryHandleAsync(claimRewards: false, (string message) =>
				{
					LogStudioReview(account, message);
				}, ct)))
				{
					if (startup.StartScreenVisible)
					{
						await client.SendAsync("dismissStartScreen", null, 8000, ct);
					}
					else if (ReadBridgeBoolean(state.Data, "ready") && (review == null || GoldStudioReview.AtReviewHub(state.Data)))
					{
						return true;
					}
				}
			}
			if (startup.Status == "主界面奖励收尾超时请求恢复" && (review == null || !GoldStudioReview.AtReviewHub(state.Data)))
			{
				break;
			}
			await Task.Delay(1000, ct);
		}
		LogStudioReview(account, "主界面尚未稳定，" + startup.Status + "，" + review?.MenuState);
		return false;
	}

	private async Task CaptureGoldStudioCompletionAsync(LoginCredential account, GoldStudioLocalItem item, GoldStudioReview review, UnityBridgeClient client, ManagedClientIdentity identity, CancellationToken ct)
	{
		long revision = item.ConfigurationRevision;
		for (int attempt = 0; attempt < 9; attempt++)
		{
			ct.ThrowIfCancellationRequested();
			if (!CurrentReview(account, item, revision) || !identity.IsRunning())
			{
				break;
			}
			if (attempt > 0 && review.ReadOnlyFallback)
			{
				BridgeResponse bridgeResponse = await client.SendAsync("mainMenuState", new
				{
					finalReview = true
				}, 8000, ct);
				if (!bridgeResponse.Ok || !GoldStudioReview.AtReviewHub(bridgeResponse.Data))
				{
					review.Reason = "大厅状态已改变";
					break;
				}
			}
			HearthstoneAccountDetailsSnapshot snapshot;
			try
			{
				snapshot = await ReadAccountDetailsSnapshotAsync(account.Id, allowInGame: false, ct, "工作室目标达标最终复核");
			}
			catch (TimeoutException) when (attempt < 2)
			{
				review.InterruptData();
				LogStudioReview(account, "本次读取超时，重新读取连续快照。");
				await Task.Delay(2000, ct);
				continue;
			}
			if (!CurrentReview(account, item, revision) || !identity.IsRunning() || GetCurrentManagedClientIdentity(account.Id) != identity)
			{
				break;
			}
			bool? flag = GoldStudioTargetMet(item, snapshot);
			bool flag2 = review.ObserveData(snapshot);
			if (snapshot.InGame)
			{
				break;
			}
			if ((flag == false) & flag2)
			{
				item.State = "assigned";
				item.Gold = null;
				item.Error = "最终目标复核未达标，继续运行。";
				item.ReviewFailures = 0;
				item.ReviewDeferred = false;
				if (snapshot.Ready)
				{
					UpdateAccountResourcesCell(account.Id, _accountProgressCacheStore.Merge(account.Id, snapshot, DateTimeOffset.Now));
				}
				SaveGoldStudioCompletionState(account, item);
				break;
			}
			if (snapshot.Ready)
			{
				AccountProgressSummary summary = _accountProgressCacheStore.Merge(account.Id, snapshot, DateTimeOffset.Now);
				UpdateAccountResourcesCell(account.Id, summary);
			}
			if ((flag == true) & flag2)
			{
				LoginCredential loginCredential = LoginCredentialStore.LoadById(account.Id);
				if (loginCredential == null || item.State != "finalizing" || revision != item.ConfigurationRevision || item.LicenseHash != GoldStudioLicenseHash)
				{
					break;
				}
				AccountProgressSummary accountProgressSummary = _accountProgressCacheStore.Load(account.Id, DateTimeOffset.Now);
				RemoteAccountSyncItem remoteAccountSyncItem = ToRemoteAccount(loginCredential);
				List<RemoteSelectOption> source;
				if (remoteAccountSyncItem.RunMode == "Constructed")
				{
					source = remoteAccountSyncItem.ConstructedStrategies;
				}
				else
				{
					source = (remoteAccountSyncItem.RunMode.StartsWith("Arena", StringComparison.Ordinal) ? remoteAccountSyncItem.ArenaStrategies : remoteAccountSyncItem.BattlegroundsStrategies);
				}
				string strategy;
				if (remoteAccountSyncItem.RunMode == "Constructed")
				{
					strategy = remoteAccountSyncItem.ConstructedStrategyName;
				}
				else
				{
					strategy = (remoteAccountSyncItem.RunMode.StartsWith("Arena", StringComparison.Ordinal) ? remoteAccountSyncItem.ArenaStrategyName : remoteAccountSyncItem.StrategyName);
				}
				item.CompletionSnapshot = new GoldStudioCompletionSnapshot
				{
					ConfigurationRevision = revision,
					CapturedAtUtc = DateTime.UtcNow,
					Gold = snapshot.Gold,
					Level = snapshot.CurrentLevel,
					Dust = snapshot.TotalDust,
					ArenaTickets = snapshot.ArenaTickets,
					CardPackCount = snapshot.CardPackCount.Value,
					UndergroundArenaUnlocked = ((accountProgressSummary?.UndergroundArenaUnlocked ?? false) ? new bool?(true) : snapshot.UndergroundArenaUnlocked),
					StandardRank = FormatCompactRank(snapshot.StandardRank),
					WildRank = FormatCompactRank(snapshot.WildRank),
					StandardRankLevel = GoldStudioRankLevel(snapshot.StandardRank),
					WildRankLevel = GoldStudioRankLevel(snapshot.WildRank),
					BattlegroundsRating = snapshot.BattlegroundsRating,
					TotalRuntimeSeconds = (accountProgressSummary?.TotalRuntimeSeconds ?? 0),
					Mode = ((remoteAccountSyncItem.RunMode == "Constructed") ? ("Constructed:" + remoteAccountSyncItem.ConstructedFormat) : remoteAccountSyncItem.RunMode),
					StrategyKey = strategy,
					Strategy = (source.FirstOrDefault((RemoteSelectOption s) => s.Value == strategy)?.Label ?? strategy),
					Deck = remoteAccountSyncItem.ConstructedDeckName,
					AutoRunEnabled = remoteAccountSyncItem.AutoRunEnabled,
					AccountExpiresAtUtc = remoteAccountSyncItem.AccountExpiresAtUtc
				};
				item.Gold = snapshot.Gold;
				if (!item.CompletionSnapshot.IsComplete)
				{
					item.CompletionSnapshot = null;
					review.Reason = "最终段位或配置字段未通过完整性校验";
					break;
				}
				item.Error = "最终账号数据已复核，等待云端保存并确认完成。";
				try
				{
					SaveGoldStudioCompletionState(account, item);
				}
				catch
				{
					item.CompletionSnapshot = null;
					throw;
				}
				_studioSyncClient.RequestGoldStudioSync();
				LogStudioReview(account, $"最终数据已复核，金币={snapshot.Gold} 门票={snapshot.ArenaTickets} 卡包={snapshot.CardPackCount} 地下解锁={snapshot.UndergroundArenaUnlocked}，等待云端确认后下机。");
				break;
			}
			item.Error = "最终数据复核中，" + review.Reason + "。";
			LogStudioReview(account, $"第{attempt + 1}次复核，{review.Reason}。");
			if (attempt < 8)
			{
				await Task.Delay(TimeSpan.FromSeconds((attempt < 3) ? 2 : 4), ct);
			}
		}
	}

	private void SaveGoldStudioCompletionState(LoginCredential account, GoldStudioLocalItem item)
	{
		GoldStudioLocalStore.Save(_goldStudioItems.Values);
		LoginCredential loginCredential = LoginCredentialStore.LoadById(account.Id);
		if (loginCredential != null)
		{
			loginCredential.GoldStudioMetadata = JsonSerializer.Serialize(item);
			LoginCredentialStore.Save(loginCredential);
		}
	}

	private async Task SaveGoldStudioSelectedDeckAsync(string accountId, ConstructedFormat format, string deck, CancellationToken ct)
	{
		await GoldUiAsync(() =>
		{
			ct.ThrowIfCancellationRequested();
			LoginCredential loginCredential = LoginCredentialStore.LoadById(accountId) ?? throw new InvalidOperationException("账号已移除。");
			if (!GoldStudioDecksAuthorized(loginCredential))
			{
				throw new GoldStudioPreparationPausedException(GetGoldStudioRunState(loginCredential));
			}
			TimeSpan timeOfDay = DateTime.Now.TimeOfDay;
			LoginCredential effectiveProfile = LoginCredentialStore.GetEffectiveProfile(loginCredential, timeOfDay);
			loginCredential.ConstructedDeckName = deck;
			loginCredential.ConstructedDeckIndex = -1;
			loginCredential.ConstructedFormat = ConstructedSettings.FormatToSettingValue(format);
			LoginCredentialStore.SynchronizeEditedProfile(effectiveProfile, loginCredential, timeOfDay);
			LoginCredentialStore.Save(loginCredential);
			_accountCache[accountId] = loginCredential;
			if (TryGetBotSession(accountId, out BotAccountSession session))
			{
				session.RuntimeProfileKey = AccountRuntimeProfileKey(loginCredential);
				session.ScheduleProfileKey = BuildAccountScheduleProfileKey(loginCredential, LoginCredentialStore.GetActiveSchedulePeriod(loginCredential, timeOfDay), LoadSettings());
				ConstructedSettings runningConstructedProfile = session.RunningConstructedProfile;
				if ((object)runningConstructedProfile != null)
				{
					session.RunningConstructedProfile = runningConstructedProfile with
					{
						Format = format,
						DeckName = deck,
						DeckIndex = null
					};
				}
			}
			RefreshAccountUi(accountId);
			return Task.FromResult(result: true);
		});
	}

	private bool GoldStudioDecksAuthorized(LoginCredential account)
	{
		return GetGoldStudioRunState(account) == GoldStudioRunState.Ready;
	}

	private async Task<IReadOnlyList<string>?> PrepareGoldStudioDecksAsync(LoginCredential account, UnityBridgeClient client, CancellationToken ct)
	{
		if (GoldStudioItem(account) == null)
		{
			return null;
		}
		if (!GoldStudioDecksAuthorized(account))
		{
			throw new GoldStudioPreparationPausedException(GetGoldStudioRunState(account));
		}
		await EnsureGoldStudioMainMenuAsync(account, client, ct);
		string deckPreset = GoldStudioItem(account).DeckPreset;
		string path = GoldStudioDeckSetupStore.PathFor(account) + (string.IsNullOrWhiteSpace(deckPreset) ? "" : ".preset");
		GoldStudioDeckSetupState setup = GoldStudioDeckSetupStore.Load(path);
		GoldStudioDeckCoordinator goldStudioDeckCoordinator = new GoldStudioDeckCoordinator(client, () => GoldStudioDecksAuthorized(account))
		{
			RestoreMainMenu = (CancellationToken token) => EnsureGoldStudioMainMenuAsync(account, client, token)
		};
		goldStudioDeckCoordinator.Log += (string s) =>
		{
			AppendLogThreadSafe("[" + GetLogAccount(account) + "] " + s);
		};
		try
		{
			if (!string.IsNullOrWhiteSpace(deckPreset))
			{
				return await goldStudioDeckCoordinator.EnsurePresetAsync(deckPreset, setup, () =>
				{
					GoldStudioDeckSetupStore.Save(path, setup);
				}, ct);
			}
			return (await goldStudioDeckCoordinator.EnsureAsync(setup, () =>
			{
				GoldStudioDeckSetupStore.Save(path, setup);
			}, ct)).Select((StudioManagedDeck d) => d.Name).ToArray();
		}
		catch (InvalidOperationException) when (!GoldStudioDecksAuthorized(account))
		{
			throw new GoldStudioPreparationPausedException(GetGoldStudioRunState(account));
		}
	}

	private async Task EnsureGoldStudioMainMenuAsync(LoginCredential account, UnityBridgeClient client, CancellationToken ct)
	{
		MainMenuStartupCoordinator startup = new MainMenuStartupCoordinator(client);
		bool ready = false;
		DateTimeOffset deadline = DateTimeOffset.UtcNow.AddMinutes(3.0);
		while (DateTimeOffset.UtcNow < deadline)
		{
			ct.ThrowIfCancellationRequested();
			if (!GoldStudioDecksAuthorized(account))
			{
				throw new GoldStudioPreparationPausedException(GetGoldStudioRunState(account));
			}
			BridgeResponse state = await client.SendAsync("mainMenuState", null, 8000, ct);
			if (!state.Ok)
			{
				throw new InvalidOperationException(state.Error);
			}
			if (state.Data.GetProperty("activeGameplay").GetBoolean())
			{
				throw new InvalidOperationException("账号正在对局中，本次不会处理卡组，请在主界面重新启动脚本。");
			}
			if (state.Data.GetProperty("scene").GetString() == "TOURNAMENT")
			{
				await client.SendAsync("returnNewcomerToMainMenu", null, 8000, ct);
			}
			else if (!(await startup.TryHandleAsync(claimRewards: false, (string s) =>
			{
				AppendLogThreadSafe("[" + GetLogAccount(account) + "] " + s);
			}, ct)))
			{
				if (startup.StartScreenVisible)
				{
					await client.SendAsync("dismissStartScreen", null, 8000, ct);
				}
				else if (state.Data.GetProperty("ready").GetBoolean())
				{
					ready = true;
					break;
				}
			}
			if (startup.Status == "主界面奖励收尾超时请求恢复")
			{
				break;
			}
			await Task.Delay(500, ct);
		}
		if (!ready)
		{
			throw new InvalidOperationException("主界面准备超时，已保留卡组初始化进度。");
		}
	}

	private void CancelAccountStart(string accountId)
	{
		if (_accountStarts.Remove(accountId, out CancellationTokenSource value))
		{
			value.Cancel();
		}
	}

	private void LoadGameUpdateJournal()
	{
		if (_hearthstoneUpdateJournalLoaded)
		{
			return;
		}
		if (!File.Exists(GameUpdateJournalPath))
		{
			_hearthstoneUpdateJournalLoaded = true;
			return;
		}
		_hearthstoneUpdatePaused = true;
		_gameUpdateJournal = JsonSerializer.Deserialize<GameUpdateJournal>(File.ReadAllText(GameUpdateJournalPath)) ?? throw new InvalidDataException("炉石更新恢复记录损坏，请检查本地 hearthstone-update.json。");
		if (string.IsNullOrWhiteSpace(_gameUpdateJournal.Root) || string.IsNullOrWhiteSpace(_gameUpdateJournal.Region) || _gameUpdateJournal.Targets == null || _gameUpdateJournal.Targets.Any((GameUpdateTarget t) => string.IsNullOrWhiteSpace(t.AccountId)))
		{
			throw new InvalidDataException("炉石更新恢复记录不完整，已暂停自动启动。");
		}
		_hearthstoneUpdateJournalLoaded = true;
	}

	private void SaveGameUpdateJournal()
	{
		string gameUpdateJournalPath = GameUpdateJournalPath;
		Directory.CreateDirectory(Path.GetDirectoryName(gameUpdateJournalPath));
		string text = gameUpdateJournalPath + ".tmp";
		File.WriteAllText(text, JsonSerializer.Serialize(_gameUpdateJournal));
		File.Move(text, gameUpdateJournalPath, overwrite: true);
	}

	private string GetGameUpdateRoot(LoginCredential account)
	{
		return GetHearthstonePathOverride()
			?? NormalizeHearthstoneRoot(string.IsNullOrWhiteSpace(account.HearthstonePath) ? _hearthstoneRoot : account.HearthstonePath);
	}

	private async Task StartAccountWithGameUpdateAsync(LoginCredential account, bool startBot, string source, bool ignoreScheduleWindow, CancellationToken cancellationToken)
	{
		await _hearthstoneUpdateGate.WaitAsync(cancellationToken);
		try
		{
			account = LoginCredentialStore.LoadById(account.Id) ?? account;
			if (!IsConcurrencyStartCurrent(account.Id) || (source == "账号定时自动启动" && (!account.AutoRunEnabled || !_scheduleArmedAccountIds.Contains(account.Id))) || !(await EnsureLicenseValidForActionAsync(source)))
			{
				return;
			}
			LoadGameUpdateJournal();
			if ((!_hearthstoneUpdatePaused & startBot) && account.AutoRunEnabled && !ignoreScheduleWindow && !HasOneGameStopRequest(account.Id) && !IsAccountWithinSchedule(account, DateTime.Now.TimeOfDay))
			{
				await _accountOperations.RunAsync(account.Id, (CancellationToken token) => StartAccountCoreAsync(account, startBot, source, ignoreScheduleWindow, token), null, cancellationToken);
				return;
			}
			if ((string.IsNullOrWhiteSpace(GetGameUpdateRoot(account)) && !EnsureHearthstoneInstallationConfigured()) || !(await EnsureGameUpdatedAsync(account, new GameUpdateTarget(account.Id, startBot))))
			{
				return;
			}
			cancellationToken.ThrowIfCancellationRequested();
			await _accountOperations.RunAsync(account.Id, (CancellationToken token) => StartAccountCoreAsync(account, startBot, source, ignoreScheduleWindow, token), null, cancellationToken);
			if (_hearthstoneUpdateDetectedAccountId != null)
			{
				await EnsureGameUpdatedAsync(account, new GameUpdateTarget(account.Id, startBot), force: true);
			}
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (StartupClientRecoveryException failure)
		{
			await QueueStartupClientRecoveryAsync(account, failure, cancellationToken);
		}
		catch (GoldStudioPreparationPausedException ex2)
		{
			LogGoldStudioRunState(account, ex2.State);
			SetAccountRowStatus(account.Id, GoldStudioRunPolicy.Describe(ex2.State));
		}
		catch (Exception ex3)
		{
			GameUpdateLog("启动前检查失败：" + ex3.Message);
		}
		finally
		{
			_hearthstoneUpdateGate.Release();
		}
	}

	private async Task<bool> HandleGameUpdateTimerAsync()
	{
		if (IsDisposed || _shutdownCloseInProgress || _requiredUpdateVersion != null || _updateRestartRequested || Volatile.Read(in _loggingModeSwitchInProgress) != 0)
		{
			return _hearthstoneUpdatePaused;
		}
		if (!_hearthstoneUpdateGate.Wait(0))
		{
			return true;
		}
		try
		{
			if (_hearthstoneUpdatePaused && DateTime.UtcNow < _nextHearthstoneUpdateCheckUtc && _hearthstoneUpdateDetectedAccountId == null)
			{
				return true;
			}
			LoadGameUpdateJournal();
			if (DateTime.UtcNow < _nextHearthstoneUpdateCheckUtc && _hearthstoneUpdateDetectedAccountId == null)
			{
				return _hearthstoneUpdatePaused;
			}
			LoginCredential loginCredential = LoginCredentialStore.LoadById(_hearthstoneUpdateDetectedAccountId ?? "") ?? ((_gameUpdateJournal == null) ? null : LoginCredentialStore.LoadById(_gameUpdateJournal.Targets.FirstOrDefault()?.AccountId ?? "")) ?? LoginCredentialStore.LoadAll().FirstOrDefault((LoginCredential a) => IsClientRunning(a.Id) || IsBotRunning(a.Id));
			if (loginCredential == null && _gameUpdateJournal == null)
			{
				return _hearthstoneUpdatePaused;
			}
			_nextHearthstoneUpdateCheckUtc = DateTime.UtcNow.AddMinutes(2.0);
			await EnsureGameUpdatedAsync(loginCredential, null, force: true);
			return _hearthstoneUpdatePaused;
		}
		catch (OperationCanceledException) when (_recoveryCancellation.IsCancellationRequested)
		{
			return true;
		}
		catch (Exception ex2)
		{
			_nextHearthstoneUpdateCheckUtc = DateTime.UtcNow.AddMinutes(2.0);
			GameUpdateLog(ex2.Message);
			return _hearthstoneUpdatePaused;
		}
		finally
		{
			_hearthstoneUpdateGate.Release();
		}
	}

	private async Task<bool> EnsureGameUpdatedAsync(LoginCredential? account, GameUpdateTarget? requested, bool force = false)
	{
		string root = _gameUpdateJournal?.Root ?? GetGameUpdateRoot(account);
		string region = _gameUpdateJournal?.Region ?? account.Region;
		string cacheKey = root + "|" + region;
		bool serverRejected = _hearthstoneUpdateDetectedAccountId != null;
		if (!_hearthstoneUpdatePaused && !serverRejected && !force && _gameVersionCheckedAt.TryGetValue(cacheKey, out var value) && DateTime.UtcNow - value < TimeSpan.FromMinutes(2.0))
		{
			return true;
		}
		if (_gameUpdateJournal != null && requested != null)
		{
			MergeGameUpdateTarget(_gameUpdateJournal.Targets, requested);
			SaveGameUpdateJournal();
		}
		try
		{
			using BattleNetHearthstoneUpdater updater = await Task.Run(() => BattleNetHearthstoneUpdater.ConnectAsync(_recoveryCancellation.Token));
			HearthstoneUpdateState hearthstoneUpdateState = await updater.CheckAsync(root, region, _recoveryCancellation.Token);
			if (!_hearthstoneUpdatePaused && !serverRejected && !hearthstoneUpdateState.NeedsUpdate && hearthstoneUpdateState.DownloadComplete && hearthstoneUpdateState.PatchApplied)
			{
				_gameVersionCheckedAt[cacheKey] = DateTime.UtcNow;
				return true;
			}
			if (!_hearthstoneUpdatePaused && !serverRejected && !hearthstoneUpdateState.NeedsUpdate)
			{
				GameUpdateLog("炉石补丁尚未完整应用，正在恢复更新。");
			}
			if (_gameUpdateJournal == null)
			{
				List<GameUpdateTarget> targets = (from a in LoginCredentialStore.LoadAll()
					where IsClientRunning(a.Id) || IsBotRunning(a.Id) || HasPendingAccountRecovery(a.Id)
					select new GameUpdateTarget(a.Id, IsBotRunning(a.Id) || HasPendingAccountRecovery(a.Id))).ToList();
				if (requested != null)
				{
					MergeGameUpdateTarget(targets, requested);
				}
				_gameUpdateJournal = new GameUpdateJournal(root, region, targets);
				SaveGameUpdateJournal();
			}
			_hearthstoneUpdatePaused = true;
			string[] array = _recoveryJobs.Keys.ToArray();
			foreach (string accountId in array)
			{
				CancelAccountRecovery(accountId);
			}
			_hearthstoneUpdateDetectedAccountId = null;
			if (!_gameUpdateJournal.PatchVerified || !hearthstoneUpdateState.IsReady)
			{
				_gameUpdateJournal.PatchVerified = false;
				SaveGameUpdateJournal();
				GameUpdateLog($"检测到炉石更新：{hearthstoneUpdateState.LocalVersion} → {hearthstoneUpdateState.TargetVersion}；暂停所有账号并保存恢复状态。");
				StopAllWatchdogs();
				foreach (LoginCredential item in LoginCredentialStore.LoadAll())
				{
					await _accountOperations.RunAsync(item.Id, async (CancellationToken _) =>
					{
						if (IsBotRunning(item.Id) || IsClientRunning(item.Id))
						{
							await StopBotForAccountAsync(item.Id);
						}
					});
				}
				await CloseAllHearthstoneForUpdateAsync();
				using BattleNetHearthstoneUpdater patcher = await Task.Run(() => BattleNetHearthstoneUpdater.ConnectAsync(_recoveryCancellation.Token));
				DateTime lastReport = DateTime.MinValue;
				GameUpdateLog("炉石 " + (await patcher.UpdateAsync(root, region, (HearthstoneUpdateState hearthstoneUpdateState2) =>
				{
					if (!(DateTime.UtcNow - lastReport < TimeSpan.FromSeconds(10.0)))
					{
						lastReport = DateTime.UtcNow;
						GameUpdateLog($"后台更新 {hearthstoneUpdateState2.Progress:P0}，本机 {hearthstoneUpdateState2.LocalVersion}，目标 {hearthstoneUpdateState2.TargetVersion}。");
					}
				}, _recoveryCancellation.Token)).LocalVersion + " 已完整更新并可运行，正在恢复账号。");
				_gameUpdateJournal.PatchVerified = true;
				SaveGameUpdateJournal();
			}
			await EnsureLatestPluginBeforeClientLaunchAsync(root, _recoveryCancellation.Token);
			GameUpdateTarget[] array2 = _gameUpdateJournal.Targets.ToArray();
			foreach (GameUpdateTarget target in array2)
			{
				LoginCredential latest = LoginCredentialStore.LoadById(target.AccountId);
				if (latest == null)
				{
					continue;
				}
				_hearthstoneRestoringAccountId = latest.Id;
				try
				{
					await _accountOperations.RunAsync(latest.Id, (CancellationToken _) => StartAccountCoreAsync(latest, target.StartBot, "炉石更新完成后恢复", ignoreScheduleWindow: true));
					if (!(target.StartBot ? IsBotRunning(latest.Id) : IsClientRunning(latest.Id)))
					{
						throw new InvalidOperationException(GetLogAccount(latest) + " 尚未恢复，已保留恢复记录。");
					}
				}
				finally
				{
					_hearthstoneRestoringAccountId = null;
				}
			}
			File.Delete(GameUpdateJournalPath);
			_gameUpdateJournal = null;
			_hearthstoneUpdatePaused = false;
			_hearthstoneUpdateDetectedAccountId = null;
			_gameVersionCheckedAt[cacheKey] = DateTime.UtcNow;
			GameUpdateLog("全部账号已按更新前状态恢复。");
			return true;
		}
		catch (Exception ex) when (!(ex is OperationCanceledException))
		{
			if (serverRejected && _gameUpdateJournal == null)
			{
				List<GameUpdateTarget> list = (from a in LoginCredentialStore.LoadAll()
					where IsClientRunning(a.Id) || IsBotRunning(a.Id) || HasPendingAccountRecovery(a.Id)
					select new GameUpdateTarget(a.Id, IsBotRunning(a.Id) || HasPendingAccountRecovery(a.Id))).ToList();
				if (requested != null)
				{
					MergeGameUpdateTarget(list, requested);
				}
				_gameUpdateJournal = new GameUpdateJournal(root, region, list);
				SaveGameUpdateJournal();
				_hearthstoneUpdatePaused = true;
				string[] array = _recoveryJobs.Keys.ToArray();
				foreach (string accountId2 in array)
				{
					CancelAccountRecovery(accountId2);
				}
				StopAllWatchdogs();
				foreach (GameUpdateTarget item2 in list)
				{
					await StopBotForAccountAsync(item2.AccountId);
				}
				await CloseAllHearthstoneForUpdateAsync();
			}
			_nextHearthstoneUpdateCheckUtc = DateTime.UtcNow.AddMinutes(2.0);
			_hearthstoneUpdateDetectedAccountId = null;
			GameUpdateLog(_hearthstoneUpdatePaused ? ("更新或恢复未完成：" + ex.Message + " 两分钟后自动重试，恢复记录已保留。") : ("暂时无法检查炉石版本：" + ex.Message + " 将继续正常启动并监听游戏明确的版本拒绝。"));
			return !_hearthstoneUpdatePaused;
		}
	}

	private static void MergeGameUpdateTarget(List<GameUpdateTarget> targets, GameUpdateTarget requested)
	{
		int num = targets.FindIndex((GameUpdateTarget t) => t.AccountId == requested.AccountId);
		if (num < 0)
		{
			targets.Add(requested);
			return;
		}
		targets[num] = requested with
		{
			StartBot = (requested.StartBot || targets[num].StartBot)
		};
	}

	private async Task CloseAllHearthstoneForUpdateAsync()
	{
		Process[] processesByName = Process.GetProcessesByName("Hearthstone");
		foreach (Process process in processesByName)
		{
			using (process)
			{
				if (process.HasExited)
				{
					continue;
				}
				string text = process.MainModule?.FileName;
				if (text == null || !string.Equals(Path.GetFileName(text), "Hearthstone.exe", StringComparison.OrdinalIgnoreCase))
				{
					throw new InvalidOperationException("无法确认残留炉石进程身份，已取消游戏更新。");
				}
				DateTime startTime = process.StartTime;
				process.Refresh();
				if (!process.HasExited)
				{
					if (process.StartTime != startTime || process.MainModule?.FileName != text)
					{
						throw new InvalidOperationException("炉石进程身份发生变化，稍后重试。");
					}
					process.Kill(entireProcessTree: true);
					await process.WaitForExitAsync(_recoveryCancellation.Token).WaitAsync(TimeSpan.FromSeconds(30.0));
					GameUpdateLog($"已关闭炉石 PID={process.Id}。");
				}
			}
		}
		_managedProcessIds.Clear();
		_connectedClientAccountIds.Clear();
		Process[] processesByName2 = Process.GetProcessesByName("Hearthstone");
		foreach (Process process2 in processesByName2)
		{
			using (process2)
			{
				if (!process2.HasExited)
				{
					throw new InvalidOperationException("仍有炉石进程正在启动，稍后重试更新。");
				}
			}
		}
	}

	private void GameUpdateLog(string message)
	{
		AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [炉石更新] {message}");
	}

	private Control BuildLoanerDeckControls()
	{
		preferredLoanerDeckCheckBox = CreateCheckBox("指定备阵套牌领取（全局）");
		preferredLoanerDeckCheckBox.Name = "PreferredLoanerDeckCheckBox";
		preferredLoanerDeckComboBox = new ComboBox
		{
			Name = "PreferredLoanerDeckComboBox",
			DropDownStyle = ComboBoxStyle.DropDownList,
			Width = 170,
			Enabled = false,
			Margin = new Padding(4, 2, 12, 2)
		};
		preferredLoanerDeckComboBox.Items.AddRange(new object[6] { "备阵萨满祭司", "备阵圣骑士", "备阵牧师", "备阵术士", "备阵德鲁伊", "备阵战士" });
		preferredLoanerDeckComboBox.SelectedIndex = 0;
		uiToolTip.SetToolTip(preferredLoanerDeckCheckBox, "主界面稳定后自动领取可用备阵套牌并关闭奖励。未勾选时默认领取备阵萨满祭司；勾选后按下拉框领取。传统模式未指定套牌时优先使用已领取套牌。");
		preferredLoanerDeckCheckBox.CheckedChanged += (object? _, EventArgs _) =>
		{
			preferredLoanerDeckComboBox.Enabled = preferredLoanerDeckCheckBox.Checked;
			if (!_loadingSettingsIntoUi && IsHandleCreated && !IsDisposed)
			{
				SaveSettings(ReadSettingsFromUi());
			}
		};
		preferredLoanerDeckComboBox.SelectedIndexChanged += (object? _, EventArgs _) =>
		{
			if (!_loadingSettingsIntoUi && IsHandleCreated && !IsDisposed)
			{
				SaveSettings(ReadSettingsFromUi());
			}
		};
		return UiLayout.Inline(preferredLoanerDeckCheckBox, preferredLoanerDeckComboBox);
	}

	private void LoadLoanerDeckSettings(BotSettings settings)
	{
		string text = (string.IsNullOrWhiteSpace(settings.PreferredLoanerDeckName) ? "备阵萨满祭司" : settings.PreferredLoanerDeckName.Trim());
		if (!preferredLoanerDeckComboBox.Items.Contains(text))
		{
			preferredLoanerDeckComboBox.Items.Add(text);
		}
		preferredLoanerDeckComboBox.SelectedItem = text;
		preferredLoanerDeckCheckBox.Checked = settings.UsePreferredLoanerDeck;
		preferredLoanerDeckComboBox.Enabled = settings.UsePreferredLoanerDeck;
	}

	private async Task PrepareLoanerDeckAtStableMainMenuAsync(string accountId, CancellationToken token)
	{
		LoginCredential account = LoginCredentialStore.LoadById(accountId);
		if (account == null || account.NewcomerTutorialEnabled || !string.IsNullOrWhiteSpace(account.GoldStudioMetadata))
		{
			return;
		}
		BotSettings botSettings = LoadSettings();
		HearthstoneShamanLoanerDeckCoordinator hearthstoneShamanLoanerDeckCoordinator = new HearthstoneShamanLoanerDeckCoordinator(new UnityBridgeClient(GetPipeName(accountId))
		{
			FailOnDuplicateLogin = true
		});
		hearthstoneShamanLoanerDeckCoordinator.Log += (string message) =>
		{
			AppendLogThreadSafe("[" + GetLogAccount(account) + "] " + message);
		};
		ShamanLoanerDeckPreparation result = await hearthstoneShamanLoanerDeckCoordinator.EnsureClaimedAsync(token, botSettings.UsePreferredLoanerDeck ? botSettings.PreferredLoanerDeckName : null);
		if (!result.Ready)
		{
			throw new InvalidOperationException(result.Reason);
		}
		if (!result.Claimed)
		{
			return;
		}
		account = LoginCredentialStore.LoadById(accountId);
		if (account != null)
		{
			LoginCredential effectiveProfile = LoginCredentialStore.GetEffectiveProfile(account, DateTime.Now.TimeOfDay);
			if (ScriptRunMode.IsConstructed(effectiveProfile.RunMode) && string.IsNullOrWhiteSpace(effectiveProfile.ConstructedDeckName) && effectiveProfile.ConstructedDeckIndex < 0)
			{
				await SaveAutomaticConstructedDeckAsync(accountId, ConstructedSettings.ParseFormat(effectiveProfile.ConstructedFormat), result.DeckName, token);
				AppendLogThreadSafe($"[{GetLogAccount(account)}] 未指定传统套牌，使用已领取的{result.DeckName}，保留所选模式和AI。");
			}
		}
	}

	private void RefreshLogAccounts()
	{
		if (_logAccountFilter == null)
		{
			return;
		}
		_refreshingLogAccounts = true;
		try
		{
			_logAccountFilter.Items.Clear();
			_logAccountFilter.Items.Add(new LogAccountChoice("", "全部账号"));
			foreach (LoginCredential value in _accountCache.Values)
			{
				_logAccountFilter.Items.Add(new LogAccountChoice(value.Id, $"{GetAccountDisplayName(value)} · {value.Region} · {value.Id.Substring(0, Math.Min(6, value.Id.Length))}"));
			}
			_logAccountFilter.SelectedItem = _logAccountFilter.Items.Cast<LogAccountChoice>().FirstOrDefault((LogAccountChoice c) => c.Id == _logAccountId) ?? _logAccountFilter.Items[0];
		}
		finally
		{
			_refreshingLogAccounts = false;
		}
		SelectLogAccount((_logAccountFilter.SelectedItem as LogAccountChoice)?.Id ?? "");
	}

	private void SelectLogAccount(string id)
	{
		if (id.Length > 0 && !_accountCache.ContainsKey(id))
		{
			throw new ArgumentException("日志账号已不存在，请重新选择。");
		}
		_logAccountId = id;
		_baiLogDirty = true;
		if ((_logAccountFilter.SelectedItem as LogAccountChoice)?.Id != id)
		{
			_logAccountFilter.SelectedItem = _logAccountFilter.Items.Cast<LogAccountChoice>().FirstOrDefault((LogAccountChoice c) => c.Id == id);
		}
		if (_baiView == null)
		{
			logTextBox.Lines = SelectedLogLines();
		}
	}

	private string[] SelectedLogLines()
	{
		return _baiLogBuffer.Where((string line) => RuntimeLogFilter.Matches(line, _logAccountId)).Select(RuntimeLogFilter.Display).ToArray();
	}

	private async Task<string> ExportRuntimeLogAsync()
	{
		if (!_exportLogButton.Enabled)
		{
			throw new InvalidOperationException("日志正在导出，请稍候。");
		}
		_exportLogButton.Enabled = false;
		string accountId = _logAccountId;
		try
		{
			string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
			string destination = Path.Combine(desktop, $"酒章-运行日志-{((accountId.Length == 0) ? "全部" : accountId)}-{DateTime.Now:yyyyMMdd-HHmmss-fff}.log");
			await Task.Run(async () =>
			{
				byte[] bytes = Array.Empty<byte>();
				int attempt = 0;
				while (true)
				{
					try
					{
						await using FileStream source = new FileStream(_appLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
						bytes = new byte[checked((int)source.Length)];
						await source.ReadExactlyAsync(bytes);
					}
					catch (FileNotFoundException) when (attempt < 2)
					{
						await Task.Delay(100);
						goto IL_026d;
					}
					break;
					IL_026d:
					attempt++;
				}
				Directory.CreateDirectory(desktop);
				if (accountId.Length == 0)
				{
					await File.WriteAllBytesAsync(destination, bytes);
				}
				else
				{
					IEnumerable<string> source2 = from line in Encoding.UTF8.GetString(bytes).Split('\n')
						where RuntimeLogFilter.Matches(line, accountId)
						select line;
					await File.WriteAllLinesAsync(destination, source2.Select((string line) => line.TrimEnd('\r')), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
				}
			});
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 日志已导出到桌面：{Path.GetFileName(destination)}");
			return destination;
		}
		finally
		{
			if (!_exportLogButton.IsDisposed)
			{
				_exportLogButton.Enabled = true;
			}
		}
	}

	private async Task TryContinueLoginLegalChallengeAsync(LoginCredential account, BridgeInstanceInfo bridge, CancellationToken cancellationToken)
	{
		if (bridge.LoginLegalPopupId != 0 && !bridge.GameUpdateRequired && !bridge.DuplicateLoginDetected && bridge.NativeLoginState == "native")
		{
			BridgeResponse bridgeResponse = await new UnityBridgeClient(GetPipeName(account.Id)).SendAsync("continueLoginLegalChallenge", new
			{
				expectedPopupId = bridge.LoginLegalPopupId,
				expectedAccountId = account.Id,
				expectedProcessId = bridge.ProcessId
			}, 3000, cancellationToken);
			if (bridgeResponse.Ok && bridgeResponse.Data.TryGetProperty("continued", out var value) && value.GetBoolean())
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 已在登录协议弹窗选择“继续”，正在等待 Token 登录完成。");
			}
		}
	}

	private async Task<string> BeginBattleNetLaunchAsync(string source)
	{
		if (Volatile.Read(in _remoteUpdateScheduled) != 0 || _updateRestartRequested)
		{
			throw new InvalidOperationException("软件更新已经安排，无法同时启动 Battle.net 维护。");
		}
		if (Interlocked.CompareExchange(ref _battleNetLaunchRunning, 1, 0) != 0)
		{
			throw new InvalidOperationException("Battle.net 启动操作已经在进行中。");
		}
		try
		{
			_schedulerTimer.Stop();
			DeleteLegacyBattleNetMaintenanceState();
			LoginCredential[] array = LoginCredentialStore.LoadAll().ToArray();
			_scheduleArmedAccountIds.Clear();
			_lastAutoStartAttempts.Clear();
			_manualScheduleResumeNotBeforeUtc.Clear();
			LoginCredential[] array2 = array;
			foreach (LoginCredential loginCredential in array2)
			{
				loginCredential.AutoRunEnabled = false;
				LoginCredentialStore.Save(loginCredential);
				_accountCache[loginCredential.Id] = loginCredential;
			}
			PersistScheduleArmedAccountIds();
			RefreshAccountUi();
			UpdateScheduleLabels(LoadSettings());
			AppendLog($"[{DateTime.Now:HH:mm:ss}] {source}: 已取消全部账号自动运行，正在停止脚本和炉石客户端。");
			string[] array3;
			lock (_botSessionsLock)
			{
				array3 = _botSessions.Keys.ToArray();
			}
			string[] array4 = array3;
			foreach (string accountId in array4)
			{
				await StopBotForAccountAsync(accountId);
			}
			StopAllWatchdogs();
			await CloseAllHearthstoneClientsAsync();
			_managedProcessIds.Clear();
			_connectedClientAccountIds.Clear();
			await RefreshStatusAsync();
			BattleNetLaunchResult battleNetLaunchResult = BattleNetLauncher.Launch();
			AppendLog($"[{DateTime.Now:HH:mm:ss}] {source}: 已停止全部脚本并关闭所有炉石客户端，Battle.net {(battleNetLaunchResult.AlreadyRunning ? "已在运行" : "已启动")}。路径={battleNetLaunchResult.ExecutablePath}");
			return "已停止全部脚本、关闭所有炉石客户端并关闭账号自动运行，Battle.net " + (battleNetLaunchResult.AlreadyRunning ? "已在运行" : "已启动") + "。";
		}
		finally
		{
			if (!IsDisposed && !Disposing)
			{
				_schedulerTimer.Start();
			}
			Interlocked.Exchange(ref _battleNetLaunchRunning, 0);
		}
	}

	private static async Task CloseAllHearthstoneClientsAsync()
	{
		Process[] processesByName = Process.GetProcessesByName("Hearthstone");
		foreach (Process process in processesByName)
		{
			using (process)
			{
				try
				{
					if (!process.HasExited)
					{
						process.Kill(entireProcessTree: true);
						await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15.0));
					}
				}
				catch (ArgumentException)
				{
				}
			}
		}
	}

	private void DeleteLegacyBattleNetMaintenanceState()
	{
		try
		{
			if (File.Exists(LegacyBattleNetMaintenanceStatePath))
			{
				File.Delete(LegacyBattleNetMaintenanceStatePath);
				AppendLog($"[{DateTime.Now:HH:mm:ss}] 已清理旧版 Battle.net 维护倒计时状态；不会自动恢复账号。");
			}
		}
		catch (Exception ex)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 清理旧版 Battle.net 维护状态失败：{ex.Message}");
		}
	}

	private void InvalidateBaiHistory()
	{
		_baiHistoryCache = null;
		_remoteMatchStatistics = null;
		_baiHistoryRevision++;
		if (_studioSyncClient.Enabled)
		{
			LoadBaiHistoryAsync();
		}
	}

	private async void LoadBaiHistoryAsync()
	{
		if (_baiHistoryLoadRunning)
		{
			return;
		}
		_baiHistoryLoadRunning = true;
		try
		{
			while (!IsDisposed && !_shutdownCloseInProgress)
			{
				int revision = _baiHistoryRevision;
				(IReadOnlyList<MatchHistoryEntry>, IReadOnlyDictionary<string, RemoteMatchStatistics.Snapshot>) tuple = await Task.Run(() =>
				{
					IReadOnlyList<MatchHistoryEntry> readOnlyList = _matchHistoryStore.ReadAll();
					return (Entries: readOnlyList, Statistics: RemoteMatchStatistics.Build(readOnlyList));
				});
				if (IsDisposed || _shutdownCloseInProgress)
				{
					break;
				}
				if (revision == _baiHistoryRevision)
				{
					(_baiHistoryCache, _remoteMatchStatistics) = tuple;
					if (_baiView != null)
					{
						RefreshMatchHistoryView();
					}
					SendBaiState(force: true);
					break;
				}
			}
		}
		catch (Exception ex)
		{
			if (!IsDisposed && !_shutdownCloseInProgress)
			{
				matchHistoryRangeHintLabel.Text = "战绩读取失败，请重新选择账号重试。";
				AppendLog("战绩读取失败：" + ex.Message);
				SendBaiState(force: true);
			}
		}
		finally
		{
			_baiHistoryLoadRunning = false;
		}
	}

	private Control BuildMatchHistoryPage()
	{
		matchHistoryPageLayout = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			MinimumSize = new Size(680, 560),
			BackColor = PageBackColor,
			Padding = new Padding(18, 14, 18, 18),
			ColumnCount = 1,
			RowCount = 6,
			Margin = new Padding(0)
		};
		matchHistoryPageLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		matchHistoryPageLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		matchHistoryPageLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 108f));
		matchHistoryPageLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		matchHistoryPageLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 54f));
		matchHistoryPageLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36f));
		matchHistoryPageLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 46f));
		matchHistoryPageLayout.Controls.Add(BuildMatchHistoryHeader(), 0, 0);
		matchHistoryPageLayout.Controls.Add(BuildMatchHistoryModeBar(), 0, 1);
		matchHistorySummaryLayout = new TableLayoutPanel
		{
			Name = "MatchHistorySummary",
			AutoSize = true,
			Dock = DockStyle.Fill,
			BackColor = PageBackColor,
			ColumnCount = 4,
			RowCount = 1,
			Margin = new Padding(0, 8, 0, 8)
		};
		for (int i = 0; i < 4; i++)
		{
			matchHistorySummaryLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25f));
		}
		matchHistoryPageLayout.Controls.Add(matchHistorySummaryLayout, 0, 2);
		matchHistorySummaryLayout.SizeChanged += (object? _, EventArgs _) =>
		{
			if (_baiView == null)
			{
				float num = (float)matchHistorySummaryLayout.ClientSize.Width * 96f / (float)DeviceDpi;
				int num2 = ((num < 620f) ? 1 : ((num < 920f) ? 2 : 3));
				if (num2 != _matchHistoryResponsiveBucket)
				{
					_matchHistoryResponsiveBucket = num2;
					if (IsHandleCreated && !IsDisposed)
					{
						BeginInvoke(RefreshMatchHistoryView);
					}
				}
			}
		};
		DpiChanged += (object? _, DpiChangedEventArgs _) =>
		{
			if (_baiView == null)
			{
				BeginInvoke(RefreshMatchHistoryView);
			}
		};
		Disposed += (object? _, EventArgs _) =>
		{
			_matchHistoryEmphasisFont?.Dispose();
		};
		matchHistoryBreakdownCard = CreateCard();
		matchHistoryBreakdownCard.Margin = new Padding(0, 0, 0, 8);
		matchHistoryBreakdownCard.Padding = new Padding(12, 6, 12, 10);
		TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			ColumnCount = 1,
			RowCount = 2,
			Margin = new Padding(0)
		};
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 36f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
		matchHistoryBreakdownTitle = CreateSectionTitle("传统对战 · 卡组胜率");
		tableLayoutPanel.Controls.Add(matchHistoryBreakdownTitle, 0, 0);
		matchHistoryBreakdownGrid = CreateMatchHistoryGrid("MatchHistoryBreakdownGrid");
		TabControl tabControl = new TabControl
		{
			Dock = DockStyle.Fill
		};
		TabControl tabControl2 = tabControl;
		matchHistoryBreakdownTabs = tabControl;
		TabControl tabControl3 = tabControl2;
		matchHistoryBreakdownTab = new TabPage("卡组胜率")
		{
			BackColor = CardColor
		};
		matchHistoryBreakdownTab.Controls.Add(matchHistoryBreakdownGrid);
		tabControl3.TabPages.Add(matchHistoryBreakdownTab);
		tableLayoutPanel.Controls.Add(tabControl3, 0, 1);
		matchHistoryBreakdownCard.Controls.Add(tableLayoutPanel);
		matchHistoryPageLayout.Controls.Add(matchHistoryBreakdownCard, 0, 3);
		TableLayoutPanel tableLayoutPanel2 = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			ColumnCount = 2,
			RowCount = 1,
			Margin = new Padding(0)
		};
		tableLayoutPanel2.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		tableLayoutPanel2.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 320f));
		tableLayoutPanel2.Controls.Add(CreateSectionTitle("全部对局记录"), 0, 0);
		matchHistoryRangeHintLabel = new Label
		{
			Dock = DockStyle.Fill,
			ForeColor = MutedTextColor,
			TextAlign = ContentAlignment.MiddleRight,
			AutoEllipsis = true
		};
		tableLayoutPanel2.Controls.Add(matchHistoryRangeHintLabel, 1, 0);
		matchHistoryPageLayout.Controls.Add(tableLayoutPanel2, 0, 4);
		Panel panel = CreateCard();
		panel.Padding = new Padding(12, 8, 12, 10);
		matchHistoryRecentGrid = CreateMatchHistoryGrid("MatchHistoryRecentGrid");
		matchHistoryEmptyLabel = new Label
		{
			Dock = DockStyle.Fill,
			BackColor = CardColor,
			ForeColor = MutedTextColor,
			Font = new Font("Microsoft YaHei UI", 11f),
			TextAlign = ContentAlignment.MiddleCenter,
			Text = "当前筛选范围暂无战绩"
		};
		panel.Controls.Add(matchHistoryRecentGrid);
		panel.Controls.Add(matchHistoryEmptyLabel);
		matchHistoryPageLayout.Controls.Add(panel, 0, 5);
		return matchHistoryPageLayout;
	}

	private Control BuildMatchHistoryHeader()
	{
		Panel panel = CreateCard();
		panel.AutoSize = true;
		panel.AutoSizeMode = AutoSizeMode.GrowAndShrink;
		panel.Dock = DockStyle.Top;
		panel.Padding = new Padding(12, 8, 12, 8);
		FlowLayoutPanel flowLayoutPanel = new FlowLayoutPanel
		{
			Dock = DockStyle.Top,
			AutoSize = true,
			WrapContents = true,
			Margin = Padding.Empty
		};
		matchHistoryAccountComboBox = CreateComboBox();
		matchHistoryAccountComboBox.Name = "MatchHistoryAccountComboBox";
		matchHistoryAccountComboBox.Width = 200;
		matchHistoryAccountComboBox.SelectedIndexChanged += (object? _, EventArgs _) =>
		{
			RefreshMatchHistoryView();
		};
		flowLayoutPanel.Controls.Add(UiLayout.Inline(CreateFieldLabel("查看账号"), matchHistoryAccountComboBox));
		matchHistoryFromPicker = CreateMatchHistoryDatePicker("MatchHistoryFromPicker");
		matchHistoryToPicker = CreateMatchHistoryDatePicker("MatchHistoryToPicker");
		DateTimePicker dateTimePicker = matchHistoryFromPicker;
		int width = (matchHistoryToPicker.Width = 128);
		dateTimePicker.Width = width;
		flowLayoutPanel.Controls.Add(UiLayout.Inline(CreateFieldLabel("从"), matchHistoryFromPicker, CreateFieldLabel("至"), matchHistoryToPicker));
		matchHistoryClearButton = UiLayout.ActionButton("清空当前", DangerButtonColor);
		matchHistoryClearButton.Name = "MatchHistoryClearButton";
		matchHistoryClearButton.Click += MatchHistoryClearButton_Click;
		matchHistoryClearAllButton = UiLayout.ActionButton("清空所有数据", DangerButtonColor);
		matchHistoryClearAllButton.Name = "MatchHistoryClearAllButton";
		matchHistoryClearAllButton.Click += MatchHistoryClearAllButton_Click;
		flowLayoutPanel.Controls.Add(matchHistoryClearButton);
		flowLayoutPanel.Controls.Add(matchHistoryClearAllButton);
		panel.Controls.Add(flowLayoutPanel);
		return panel;
	}

	private Control BuildMatchHistoryModeBar()
	{
		TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			BackColor = PageBackColor,
			ColumnCount = 3,
			RowCount = 1,
			Margin = new Padding(0, 8, 0, 4),
			Padding = new Padding(0)
		};
		foreach (int item in Enumerable.Range(0, 3))
		{
			_ = item;
			tableLayoutPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.333f));
		}
		tableLayoutPanel.Controls.Add(BuildMatchHistoryModeCard(MatchHistorySection.Constructed, "传统对战", "标准与狂野", 0), 0, 0);
		tableLayoutPanel.Controls.Add(BuildMatchHistoryModeCard(MatchHistorySection.Battlegrounds, "酒馆战棋", "英雄与排名", 1), 1, 0);
		tableLayoutPanel.Controls.Add(BuildMatchHistoryModeCard(MatchHistorySection.Arena, "竞技场", "", 2), 2, 0);
		return tableLayoutPanel;
	}

	private Control BuildMatchHistoryModeCard(MatchHistorySection section, string title, string subtitle, int column)
	{
		MatchHistoryModePalette matchHistoryModePalette = GetMatchHistoryModePalette(section);
		TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
		{
			Dock = DockStyle.Fill,
			ColumnCount = 1,
			RowCount = 2,
			Margin = new Padding((column != 0) ? 5 : 0, 0, (column != 2) ? 5 : 0, 0),
			Padding = new Padding(0),
			BackColor = matchHistoryModePalette.Border,
			CellBorderStyle = TableLayoutPanelCellBorderStyle.Single
		};
		tableLayoutPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 52f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
		Button button = new Button
		{
			Name = $"MatchHistoryMode{section}Button",
			Dock = DockStyle.Fill,
			Tag = section,
			BackColor = matchHistoryModePalette.Background,
			ForeColor = matchHistoryModePalette.Foreground,
			FlatStyle = FlatStyle.Flat,
			UseVisualStyleBackColor = false,
			Cursor = Cursors.Hand,
			Font = new Font("Microsoft YaHei UI", 11f, FontStyle.Bold),
			TextAlign = ContentAlignment.MiddleCenter,
			Text = title,
			Margin = new Padding(0),
			TabStop = true
		};
		button.FlatAppearance.BorderSize = 0;
		button.FlatAppearance.MouseOverBackColor = ControlPaint.Light(matchHistoryModePalette.SelectedBackground, 0.25f);
		button.FlatAppearance.MouseDownBackColor = matchHistoryModePalette.SelectedBackground;
		button.Click += (object? _, EventArgs _) =>
		{
			SelectMatchHistoryMode(section);
		};
		_matchHistoryModeButtons[section] = button;
		tableLayoutPanel.Controls.Add(button, 0, 0);
		Control control;
		if (section == MatchHistorySection.Battlegrounds)
		{
			matchHistoryBattlegroundsVariantComboBox = new ComboBox
			{
				Name = "MatchHistoryBattlegroundsVariantComboBox",
				Dock = DockStyle.Fill,
				DropDownStyle = ComboBoxStyle.DropDownList,
				FlatStyle = FlatStyle.Flat,
				BackColor = matchHistoryModePalette.FooterBackground,
				ForeColor = matchHistoryModePalette.Foreground,
				Font = new Font("Microsoft YaHei UI", 8.75f, FontStyle.Bold),
				Margin = new Padding(10, 2, 10, 2)
			};
			matchHistoryBattlegroundsVariantComboBox.Items.AddRange(new object[2] { "单人战棋", "双人战棋" });
			matchHistoryBattlegroundsVariantComboBox.SelectedIndex = 0;
			matchHistoryBattlegroundsVariantComboBox.SelectedIndexChanged += (object? _, EventArgs _) =>
			{
				if (_selectedMatchHistorySection != MatchHistorySection.Battlegrounds)
				{
					SelectMatchHistoryMode(MatchHistorySection.Battlegrounds);
				}
				else
				{
					RefreshMatchHistoryView();
				}
			};
			control = matchHistoryBattlegroundsVariantComboBox;
		}
		else if (section == MatchHistorySection.Arena)
		{
			matchHistoryArenaVariantComboBox = new ComboBox
			{
				Name = "MatchHistoryArenaVariantComboBox",
				Dock = DockStyle.Fill,
				DropDownStyle = ComboBoxStyle.DropDownList,
				FlatStyle = FlatStyle.Flat,
				BackColor = matchHistoryModePalette.FooterBackground,
				ForeColor = matchHistoryModePalette.Foreground,
				Font = new Font("Microsoft YaHei UI", 8.75f, FontStyle.Bold),
				IntegralHeight = false,
				DropDownHeight = 78,
				Margin = new Padding(10, 2, 10, 2)
			};
			matchHistoryArenaVariantComboBox.Items.AddRange(new object[2] { "地上竞技场", "地下竞技场" });
			matchHistoryArenaVariantComboBox.SelectedIndex = 0;
			matchHistoryArenaVariantComboBox.SelectedIndexChanged += (object? _, EventArgs _) =>
			{
				if (_selectedMatchHistorySection != MatchHistorySection.Arena)
				{
					SelectMatchHistoryMode(MatchHistorySection.Arena);
				}
				else
				{
					RefreshMatchHistoryView();
				}
			};
			uiToolTip.SetToolTip(matchHistoryArenaVariantComboBox, "切换查看地上竞技场或地下竞技场的完整轮次战绩");
			control = matchHistoryArenaVariantComboBox;
		}
		else
		{
			Label label = new Label();
			label.Dock = DockStyle.Fill;
			label.BackColor = matchHistoryModePalette.FooterBackground;
			label.ForeColor = matchHistoryModePalette.Foreground;
			label.Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold);
			label.TextAlign = ContentAlignment.MiddleCenter;
			label.Text = subtitle;
			label.Cursor = Cursors.Hand;
			label.Margin = new Padding(0);
			label.Click += (object? _, EventArgs _) =>
			{
				SelectMatchHistoryMode(section);
			};
			control = label;
		}
		_matchHistoryModeFooters[section] = control;
		tableLayoutPanel.Controls.Add(control, 0, 1);
		return tableLayoutPanel;
	}

	private static Label CreateMatchHistoryInlineLabel(string text)
	{
		return new Label
		{
			Dock = DockStyle.Fill,
			ForeColor = MutedTextColor,
			TextAlign = ContentAlignment.MiddleCenter,
			Text = text
		};
	}

	private DateTimePicker CreateMatchHistoryDatePicker(string name)
	{
		DateTimePicker dateTimePicker = new DateTimePicker();
		dateTimePicker.Name = name;
		dateTimePicker.Dock = DockStyle.Fill;
		dateTimePicker.Format = DateTimePickerFormat.Custom;
		dateTimePicker.CustomFormat = "yyyy-MM-dd";
		dateTimePicker.BackColor = InputColor;
		dateTimePicker.ForeColor = PrimaryTextColor;
		dateTimePicker.CalendarForeColor = PrimaryTextColor;
		dateTimePicker.CalendarMonthBackground = CardColor;
		dateTimePicker.Margin = new Padding(2, 8, 2, 8);
		dateTimePicker.ValueChanged += (object? _, EventArgs _) =>
		{
			RefreshMatchHistoryView();
		};
		return dateTimePicker;
	}

	private static DataGridView CreateMatchHistoryGrid(string name)
	{
		return new BufferedDataGridView
		{
			Name = name,
			Dock = DockStyle.Fill,
			BackgroundColor = CardColor,
			BorderStyle = BorderStyle.None,
			ReadOnly = true,
			AllowUserToAddRows = false,
			AllowUserToDeleteRows = false,
			AllowUserToResizeRows = false,
			MultiSelect = false,
			SelectionMode = DataGridViewSelectionMode.FullRowSelect,
			RowHeadersVisible = false,
			AutoGenerateColumns = false,
			EnableHeadersVisualStyles = false,
			GridColor = BorderColor,
			RowTemplate = 
			{
				Height = 46
			},
			CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
			ColumnHeadersHeight = 38,
			ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
			ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
			{
				BackColor = Color.FromArgb(242, 244, 247),
				ForeColor = MutedTextColor,
				SelectionBackColor = Color.FromArgb(242, 244, 247),
				SelectionForeColor = MutedTextColor,
				Alignment = DataGridViewContentAlignment.MiddleCenter,
				Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold)
			},
			DefaultCellStyle = new DataGridViewCellStyle
			{
				BackColor = CardColor,
				ForeColor = PrimaryTextColor,
				SelectionBackColor = Color.FromArgb(239, 246, 255),
				SelectionForeColor = PrimaryTextColor,
				Alignment = DataGridViewContentAlignment.MiddleCenter
			},
			AlternatingRowsDefaultCellStyle = 
			{
				BackColor = Color.FromArgb(249, 250, 251)
			}
		};
	}

	private void InitializeMatchHistory()
	{
		DateTime today = DateTime.Today;
		_suppressMatchHistoryRefresh = true;
		matchHistoryFromPicker.Value = new DateTime(today.Year, today.Month, 1);
		matchHistoryToPicker.Value = today;
		_suppressMatchHistoryRefresh = false;
		SelectMatchHistoryMode(MatchHistorySection.Constructed);
		tabControl.SelectedIndexChanged += (object? _, EventArgs _) =>
		{
			if (tabControl.SelectedTab == matchHistoryTab)
			{
				SetMatchHistoryEndDate(DateTime.Today);
				RefreshMatchHistoryView();
			}
		};
	}

	private void SetMatchHistoryEndDate(DateTime date)
	{
		_suppressMatchHistoryRefresh = true;
		try
		{
			matchHistoryToPicker.Value = date.Date;
		}
		finally
		{
			_suppressMatchHistoryRefresh = false;
		}
	}

	private void InitializeTabRepaintProtection()
	{
		tabControl.Deselecting += (object? _, TabControlCancelEventArgs _) =>
		{
			CommitAndReleaseAccountGridEdit();
		};
		tabControl.Selected += (object? _, TabControlEventArgs _) =>
		{
			if (IsHandleCreated && !IsDisposed)
			{
				BeginInvoke(() =>
				{
					TabPage? selectedTab = tabControl.SelectedTab;
					selectedTab?.PerformLayout();
					selectedTab?.Invalidate(invalidateChildren: true);
					if (selectedTab == homeTab)
					{
						accountGridView.ClearSelection();
						accountGridView.Invalidate(invalidateChildren: true);
						accountGridView.Update();
					}
					selectedTab?.Update();
				});
			}
		};
	}

	private void RefreshMatchHistoryAccountList(string? preferredAccountId = null)
	{
		if (matchHistoryAccountComboBox == null || matchHistoryAccountComboBox.IsDisposed)
		{
			return;
		}
		string selectedId = (matchHistoryAccountComboBox.SelectedItem as MatchHistoryAccountItem)?.AccountId ?? preferredAccountId;
		_suppressMatchHistoryRefresh = true;
		try
		{
			matchHistoryAccountComboBox.Items.Clear();
			foreach (LoginCredential value in _accountCache.Values)
			{
				matchHistoryAccountComboBox.Items.Add(new MatchHistoryAccountItem(value.Id, value.Account + "  ·  " + value.Region));
			}
			int num = matchHistoryAccountComboBox.Items.Cast<MatchHistoryAccountItem>().Select((MatchHistoryAccountItem item, int index) => new { item, index }).FirstOrDefault(candidate => string.Equals(candidate.item.AccountId, selectedId, StringComparison.Ordinal))?.index ?? (-1);
			matchHistoryAccountComboBox.SelectedIndex = ((num >= 0) ? num : ((matchHistoryAccountComboBox.Items.Count <= 0) ? (-1) : 0));
			matchHistoryAccountComboBox.Enabled = matchHistoryAccountComboBox.Items.Count > 0;
		}
		finally
		{
			_suppressMatchHistoryRefresh = false;
		}
		RefreshMatchHistoryView();
	}

	private void SelectMatchHistoryMode(MatchHistorySection section)
	{
		_selectedMatchHistorySection = section;
		foreach (var (matchHistorySection2, button2) in _matchHistoryModeButtons)
		{
			bool flag = matchHistorySection2 == section;
			MatchHistoryModePalette matchHistoryModePalette = GetMatchHistoryModePalette(matchHistorySection2);
			button2.BackColor = (flag ? matchHistoryModePalette.SelectedBackground : matchHistoryModePalette.Background);
			button2.ForeColor = (flag ? Color.White : matchHistoryModePalette.Foreground);
			button2.FlatAppearance.MouseOverBackColor = (flag ? ControlPaint.Light(matchHistoryModePalette.SelectedBackground, 0.08f) : ControlPaint.Light(matchHistoryModePalette.SelectedBackground, 0.25f));
			if (_matchHistoryModeFooters.TryGetValue(matchHistorySection2, out Control value))
			{
				value.BackColor = (flag ? ControlPaint.Light(matchHistoryModePalette.FooterBackground, 0.18f) : matchHistoryModePalette.FooterBackground);
				value.ForeColor = matchHistoryModePalette.Foreground;
			}
		}
		matchHistoryArenaVariantComboBox.Enabled = true;
		matchHistoryClearButton.Enabled = matchHistoryAccountComboBox.Items.Count > 0;
		RefreshMatchHistoryView();
	}

	private void RefreshMatchHistoryView()
	{
		if (!_suppressMatchHistoryRefresh && matchHistoryRecentGrid != null && (_baiView == null || !(_baiPage != "stats")))
		{
			ConfigureMatchHistorySectionLayout();
			if (_baiView != null && _baiHistoryCache == null)
			{
				LoadBaiHistoryAsync();
			}
			string value = (matchHistoryAccountComboBox.SelectedItem as MatchHistoryAccountItem)?.AccountId;
			bool flag = matchHistoryFromPicker.Value.Date <= matchHistoryToPicker.Value.Date;
			MatchHistoryEntry[] array = ((string.IsNullOrWhiteSpace(value) || !flag) ? Array.Empty<MatchHistoryEntry>() : ReadSelectedMatchHistoryEntries().ToArray());
			Label label = matchHistoryRangeHintLabel;
			string text;
			if (_baiView != null && _baiHistoryCache == null)
			{
				text = "正在读取战绩…";
			}
			else
			{
				text = (flag ? ($"{matchHistoryFromPicker.Value:yyyy-MM-dd} 至 {matchHistoryToPicker.Value:yyyy-MM-dd} · " + ((_selectedMatchHistorySection == MatchHistorySection.Arena) ? $"{array.Count((MatchHistoryEntry e) => e.IsArenaRound)} 轮" : $"{array.Count((MatchHistoryEntry e) => !e.IsArenaRound)} 局")) : "开始日期不能晚于结束日期");
			}
			label.Text = text;
			matchHistoryClearButton.Enabled = !string.IsNullOrWhiteSpace(value);
			matchHistoryClearAllButton.Enabled = ((_baiView == null) ? _matchHistoryStore.ReadAll().Count : (_baiHistoryCache?.Count ?? 0)) > 0;
			RenderMatchHistorySummary(array);
			RenderMatchHistoryBreakdown(array);
			RenderMatchHistoryRecent(array);
		}
	}

	private void ConfigureMatchHistorySectionLayout()
	{
		MatchHistorySection selectedMatchHistorySection = _selectedMatchHistorySection;
		bool flag = (uint)(selectedMatchHistorySection - 1) <= 1u;
		bool flag2 = flag;
		matchHistoryBreakdownCard.Visible = !flag2;
		matchHistoryPageLayout.RowStyles[3].SizeType = (flag2 ? SizeType.Absolute : SizeType.Percent);
		matchHistoryPageLayout.RowStyles[3].Height = (flag2 ? 0f : 54f);
		matchHistoryPageLayout.RowStyles[5].SizeType = SizeType.Percent;
		matchHistoryPageLayout.RowStyles[5].Height = (flag2 ? 100f : 46f);
	}

	private void RenderMatchHistorySummary(IReadOnlyList<MatchHistoryEntry> entries)
	{
		matchHistorySummaryLayout.SuspendLayout();
		Control[] array = matchHistorySummaryLayout.Controls.Cast<Control>().ToArray();
		for (int i = 0; i < array.Length; i++)
		{
			array[i].Dispose();
		}
		if (_selectedMatchHistorySection == MatchHistorySection.Battlegrounds)
		{
			ConfigureMatchHistorySummaryColumns(7);
			MatchHistoryEntry[] array2 = entries.Where((MatchHistoryEntry entry) => entry.Placement > 0).ToArray();
			MatchHistoryEntry[] source = entries.Where((MatchHistoryEntry entry) => entry.RatingBefore >= 0 && entry.RatingAfter >= 0 && (entry.RatingAuthoritative || entry.RatingBefore != entry.RatingAfter)).ToArray();
			AddSummaryCard(0, "总场次", entries.Count.ToString(CultureInfo.InvariantCulture), "当前日期范围");
			AddSummaryCard(1, "平均排名", (array2.Length == 0) ? "--" : array2.Average((MatchHistoryEntry entry) => entry.Placement).ToString("0.00"), "越低越好");
			AddSummaryCard(2, "第一名", array2.Count((MatchHistoryEntry entry) => entry.Placement == 1).ToString(CultureInfo.InvariantCulture), "吃鸡次数");
			bool duos = SelectedBattlegroundsHistoryMode() == MatchHistoryMode.BattlegroundsDuos;
			AddSummaryCard(3, duos ? "前二" : "前四", array2.Count((MatchHistoryEntry entry) => entry.Placement <= (duos ? 2 : 4)).ToString(CultureInfo.InvariantCulture), duos ? "队伍前二次数" : "前四次数");
			AddSummaryCard(4, "MMR 变化", FormatSigned(source.Sum((MatchHistoryEntry entry) => entry.RatingAfter - entry.RatingBefore)), "可读取的对局");
		}
		else if (_selectedMatchHistorySection == MatchHistorySection.Arena)
		{
			ConfigureMatchHistorySummaryColumns(6);
			MatchHistoryEntry[] array3 = entries.Where((MatchHistoryEntry e) => e.IsArenaRound).ToArray();
			int perfect = ((SelectedArenaHistoryVariant() == ArenaVariant.Normal) ? 5 : 12);
			AddSummaryCard(0, "完成轮数", array3.Length.ToString(CultureInfo.InvariantCulture), "已结束整轮");
			AddSummaryCard(1, "平均胜场", (array3.Length == 0) ? "--" : array3.Average((MatchHistoryEntry entry) => entry.ArenaWins).ToString("0.00"), "按完整轮次统计");
			AddSummaryCard(2, "最高胜场", (array3.Length == 0) ? "--" : array3.Max((MatchHistoryEntry entry) => entry.ArenaWins).ToString(CultureInfo.InvariantCulture), "当前日期范围");
			AddSummaryCard(3, (perfect == 5) ? "五胜" : "十二胜", array3.Count((MatchHistoryEntry entry) => entry.ArenaWins >= perfect).ToString(CultureInfo.InvariantCulture), "满胜轮次");
		}
		else
		{
			ConfigureMatchHistorySummaryColumns(6);
			int num = Enumerable.Count(entries, (MatchHistoryEntry entry) => entry.Outcome == MatchHistoryOutcome.Win);
			int num2 = Enumerable.Count(entries, (MatchHistoryEntry entry) => entry.Outcome == MatchHistoryOutcome.Loss);
			int num3 = num + num2;
			AddSummaryCard(0, "有效对局", num3.ToString(CultureInfo.InvariantCulture), "仅统计胜负");
			AddSummaryCard(1, "总胜率", (num3 == 0) ? "--" : $"{(double)num * 100.0 / (double)num3:0.0}%", "全部构筑卡组");
			AddSummaryCard(2, "胜场", num.ToString(CultureInfo.InvariantCulture), "标准与狂野");
			AddSummaryCard(3, "败场", num2.ToString(CultureInfo.InvariantCulture), "标准与狂野");
		}
		MatchHistoryEntry[] source2 = entries.Where((MatchHistoryEntry e) => (_selectedMatchHistorySection != MatchHistorySection.Arena) ? (!e.IsArenaRound) : e.IsArenaRound).ToArray();
		MatchHistoryEntry[] array4 = source2.Where((MatchHistoryEntry e) => e.DurationSeconds.HasValue).ToArray();
		MatchHistoryEntry[] array5 = source2.Where((MatchHistoryEntry e) => e.ExperienceGained.HasValue).ToArray();
		int num4 = ((_selectedMatchHistorySection == MatchHistorySection.Battlegrounds) ? 5 : 4);
		string value = ((_selectedMatchHistorySection == MatchHistorySection.Arena) ? "轮" : "局");
		AddSummaryCard(num4, "总时长", (array4.Length == 0) ? "—" : FormatHistoryDuration(array4.Sum((MatchHistoryEntry e) => e.DurationSeconds.Value)), (array4.Length == 0) ? "时长尚未完整记录" : $"平均 {FormatHistoryDuration(array4.Average((MatchHistoryEntry e) => e.DurationSeconds.Value))} / {value} · {array4.Length} {value}");
		AddSummaryCard(num4 + 1, "总经验", (array5.Length == 0) ? "—" : $"+{array5.Sum((MatchHistoryEntry e) => e.ExperienceGained.Value):N0}", (array5.Length == 0) ? "经验尚未完整记录" : $"平均 +{array5.Average((MatchHistoryEntry e) => e.ExperienceGained.Value):0.0} / {value} · {array5.Length} {value}");
		matchHistorySummaryLayout.ResumeLayout(performLayout: true);
	}

	private void ConfigureMatchHistorySummaryColumns(int columnCount)
	{
		float num = (float)matchHistorySummaryLayout.ClientSize.Width * 96f / (float)DeviceDpi;
		int num2;
		if (num < 620f)
		{
			num2 = Math.Min(2, columnCount);
		}
		else
		{
			num2 = ((num < 920f) ? Math.Min((columnCount == 4) ? 2 : 3, columnCount) : Math.Min(columnCount, 4));
		}
		int num3 = (int)Math.Ceiling((double)columnCount / (double)num2);
		_matchHistorySummaryColumnCount = num2;
		matchHistorySummaryLayout.ColumnCount = num2;
		matchHistorySummaryLayout.RowCount = num3;
		matchHistorySummaryLayout.ColumnStyles.Clear();
		matchHistorySummaryLayout.RowStyles.Clear();
		for (int i = 0; i < num2; i++)
		{
			matchHistorySummaryLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / (float)num2));
		}
		for (int j = 0; j < num3; j++)
		{
			matchHistorySummaryLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		}
		float num4 = (float)DeviceDpi / 96f;
		matchHistoryPageLayout.RowStyles[2].SizeType = SizeType.AutoSize;
		matchHistoryPageLayout.MinimumSize = new Size((int)(680f * num4), (int)((float)(732 + 124 * (num3 - 1)) * num4));
		matchHistoryTab.AutoScrollMinSize = matchHistoryPageLayout.MinimumSize;
	}

	private void AddSummaryCard(int column, string title, string value, string hint)
	{
		MatchHistoryModePalette palette = GetMatchHistoryModePalette(_selectedMatchHistorySection);
		Panel card = new Panel
		{
			Dock = DockStyle.Fill,
			AutoSize = true,
			AutoSizeMode = AutoSizeMode.GrowAndShrink,
			BackColor = palette.SummaryBackground,
			BorderStyle = BorderStyle.FixedSingle,
			Margin = new Padding((column % _matchHistorySummaryColumnCount != 0) ? 5 : 0, 3, (column % _matchHistorySummaryColumnCount + 1 < _matchHistorySummaryColumnCount) ? 5 : 0, 3),
			Padding = new Padding(18, 8, 14, 6)
		};
		TableLayoutPanel tableLayoutPanel = new TableLayoutPanel
		{
			Dock = DockStyle.Top,
			AutoSize = true,
			BackColor = palette.SummaryBackground,
			ColumnCount = 1,
			RowCount = 3,
			Margin = new Padding(0)
		};
		tableLayoutPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
		tableLayoutPanel.Controls.Add(new Label
		{
			Dock = DockStyle.Fill,
			AutoSize = true,
			ForeColor = palette.Foreground,
			Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold),
			Text = title,
			TextAlign = ContentAlignment.MiddleLeft
		}, 0, 0);
		tableLayoutPanel.Controls.Add(new Label
		{
			Dock = DockStyle.Fill,
			AutoSize = true,
			Margin = new Padding(3, 6, 3, 8),
			ForeColor = palette.SelectedBackground,
			Font = new Font("Microsoft YaHei UI", 17f, FontStyle.Bold),
			Text = value,
			TextAlign = ContentAlignment.MiddleLeft
		}, 0, 1);
		tableLayoutPanel.Controls.Add(new Label
		{
			Dock = DockStyle.Fill,
			AutoSize = true,
			ForeColor = MutedTextColor,
			Font = new Font("Microsoft YaHei UI", 7.5f),
			Text = hint,
			TextAlign = ContentAlignment.MiddleLeft
		}, 0, 2);
		card.Controls.Add(tableLayoutPanel);
		card.Paint += (object? _, PaintEventArgs e) =>
		{
			using SolidBrush brush = new SolidBrush(palette.SelectedBackground);
			e.Graphics.FillRectangle(brush, 0, 0, Math.Max(3, card.DeviceDpi / 24), card.Height);
		};
		matchHistorySummaryLayout.Controls.Add(card, column % _matchHistorySummaryColumnCount, column / _matchHistorySummaryColumnCount);
	}

	private void RenderMatchHistoryBreakdown(IReadOnlyList<MatchHistoryEntry> entries)
	{
		matchHistoryBreakdownGrid.Columns.Clear();
		matchHistoryBreakdownGrid.Rows.Clear();
		if (_selectedMatchHistorySection == MatchHistorySection.Arena)
		{
			matchHistoryBreakdownTitle.Text = "竞技场 · 完整轮次统计";
			matchHistoryBreakdownTab.Text = "终局战绩";
			AddTextColumn(matchHistoryBreakdownGrid, "Time", "结算时间", 160);
			AddTextColumn(matchHistoryBreakdownGrid, "Variant", "竞技场类型", 170, fill: true);
			AddTextColumn(matchHistoryBreakdownGrid, "Result", "终局战绩", 150);
			foreach (MatchHistoryEntry item in entries.Where((MatchHistoryEntry e) => e.IsArenaRound))
			{
				int index = matchHistoryBreakdownGrid.Rows.Add(item.CompletedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm"), (item.ArenaVariant == ArenaVariant.Underground) ? "地下竞技场" : "地上竞技场", $"{item.ArenaWins} 胜 / {Math.Max(0, item.ArenaLosses)} 负");
				StyleHistoryCell(matchHistoryBreakdownGrid.Rows[index].Cells["Result"], ArenaHistoryStyle(item));
			}
			matchHistoryBreakdownGrid.ClearSelection();
			return;
		}
		if (_selectedMatchHistorySection == MatchHistorySection.Battlegrounds)
		{
			matchHistoryBreakdownTitle.Text = "";
			return;
		}
		matchHistoryBreakdownTitle.Text = "传统对战 · 卡组胜率";
		matchHistoryBreakdownTab.Text = "卡组胜率";
		AddTextColumn(matchHistoryBreakdownGrid, "Deck", "使用卡组", 220, fill: true);
		AddTextColumn(matchHistoryBreakdownGrid, "Rate", "总胜率", 120);
		AddTextColumn(matchHistoryBreakdownGrid, "Wins", "胜场", 110);
		AddTextColumn(matchHistoryBreakdownGrid, "Losses", "败场", 110);
		foreach (IGrouping<string, MatchHistoryEntry> item2 in (from entry in entries
			group entry by (!string.IsNullOrWhiteSpace(entry.DeckName)) ? entry.DeckName.Trim() : "未命名卡组" into @group
			orderby @group.Count((MatchHistoryEntry entry) =>
			{
				MatchHistoryOutcome outcome = entry.Outcome;
				return (uint)(outcome - 1) <= 1u;
			}) descending
			select @group).ThenBy((IGrouping<string, MatchHistoryEntry> group) => group.Key, StringComparer.CurrentCulture))
		{
			int num = item2.Count((MatchHistoryEntry entry) => entry.Outcome == MatchHistoryOutcome.Win);
			int num2 = item2.Count((MatchHistoryEntry entry) => entry.Outcome == MatchHistoryOutcome.Loss);
			int num3 = num + num2;
			matchHistoryBreakdownGrid.Rows.Add(item2.Key, (num3 == 0) ? "--" : $"{(double)num * 100.0 / (double)num3:0.0}%", num, num2);
		}
		matchHistoryBreakdownGrid.ClearSelection();
	}

	private void RenderMatchHistoryRecent(IReadOnlyList<MatchHistoryEntry> entries)
	{
		entries = entries.Where((MatchHistoryEntry e) => (_selectedMatchHistorySection != MatchHistorySection.Arena) ? (!e.IsArenaRound) : e.IsArenaRound).ToArray();
		matchHistoryRecentGrid.Columns.Clear();
		matchHistoryRecentGrid.Rows.Clear();
		AddTextColumn(matchHistoryRecentGrid, "Time", "结算时间", 150);
		if (_selectedMatchHistorySection == MatchHistorySection.Battlegrounds)
		{
			AddTextColumn(matchHistoryRecentGrid, "Subject", "英雄", 170, fill: true);
			AddTextColumn(matchHistoryRecentGrid, "Result", "排名", 100);
			AddTextColumn(matchHistoryRecentGrid, "Rating", "分数", 130);
			AddTextColumn(matchHistoryRecentGrid, "DurationExperience", "时长 / 经验", 170);
			foreach (MatchHistoryEntry entry in entries)
			{
				string text = (string.IsNullOrWhiteSpace(entry.HeroName) ? entry.HeroCardId : entry.HeroName);
				string text2 = ((entry.Placement > 0) ? $"第 {entry.Placement} 名" : "未知");
				string text3 = ((entry.RatingBefore >= 0 && entry.RatingAfter >= 0 && (entry.RatingAuthoritative || entry.RatingBefore != entry.RatingAfter)) ? $"{entry.RatingBefore} → {entry.RatingAfter}" : "--");
				int index = matchHistoryRecentGrid.Rows.Add(entry.CompletedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm"), string.IsNullOrWhiteSpace(text) ? "未知" : text, text2, text3, FormatHistoryDurationExperience(entry));
				StyleHistoryCell(matchHistoryRecentGrid.Rows[index].Cells["Result"], $"placement-{entry.Placement}");
				if (entry.RatingAfter >= 0)
				{
					StyleHistoryCell(matchHistoryRecentGrid.Rows[index].Cells["Rating"], $"rating-{entry.RatingAfter / 1000}");
				}
			}
		}
		else if (_selectedMatchHistorySection == MatchHistorySection.Constructed)
		{
			AddTextColumn(matchHistoryRecentGrid, "Deck", "使用卡组", 190, fill: true);
			AddTextColumn(matchHistoryRecentGrid, "Result", "结果", 100);
			AddTextColumn(matchHistoryRecentGrid, "Opponent", "对手职业", 110);
			AddTextColumn(matchHistoryRecentGrid, "DurationExperience", "时长 / 经验", 170);
			foreach (MatchHistoryEntry entry2 in entries)
			{
				matchHistoryRecentGrid.Rows.Add(entry2.CompletedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm"), string.IsNullOrWhiteSpace(entry2.DeckName) ? "未命名卡组" : entry2.DeckName, OutcomeLabel(entry2.Outcome), HistoryClassLabel(entry2.OpponentClass), FormatHistoryDurationExperience(entry2));
			}
		}
		else if (_selectedMatchHistorySection == MatchHistorySection.Arena)
		{
			AddTextColumn(matchHistoryRecentGrid, "Variant", "竞技场类型", 150, fill: true);
			AddTextColumn(matchHistoryRecentGrid, "LocalClass", "己方职业", 110);
			AddTextColumn(matchHistoryRecentGrid, "Result", "终局战绩", 130);
			AddTextColumn(matchHistoryRecentGrid, "DurationExperience", "时长 / 经验", 170);
			foreach (MatchHistoryEntry entry3 in entries)
			{
				int index2 = matchHistoryRecentGrid.Rows.Add(entry3.CompletedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm"), (entry3.ArenaVariant == ArenaVariant.Underground) ? "地下竞技场" : "地上竞技场", HistoryClassLabel(entry3.LocalClass), $"{entry3.ArenaWins} 胜 / {Math.Max(0, entry3.ArenaLosses)} 负", FormatHistoryDurationExperience(entry3));
				StyleHistoryCell(matchHistoryRecentGrid.Rows[index2].Cells["Result"], ArenaHistoryStyle(entry3));
			}
		}
		matchHistoryRecentGrid.ClearSelection();
		matchHistoryEmptyLabel.Text = "当前账号与日期范围暂无战绩";
		matchHistoryEmptyLabel.Visible = entries.Count == 0;
		matchHistoryEmptyLabel.BringToFront();
	}

	private static void AddImageColumn(DataGridView grid, string name, int width)
	{
		width = (int)Math.Ceiling((float)(width * (grid.FindForm()?.DeviceDpi ?? grid.DeviceDpi)) / 96f);
		grid.Columns.Add(new DataGridViewImageColumn
		{
			Name = name,
			HeaderText = "",
			Width = width,
			MinimumWidth = width,
			ImageLayout = DataGridViewImageCellLayout.Zoom
		});
	}

	private static void AddTextColumn(DataGridView grid, string name, string header, int width, bool fill = false)
	{
		float num = (float)(grid.FindForm()?.DeviceDpi ?? grid.DeviceDpi) / 96f;
		grid.Columns.Add(new DataGridViewTextBoxColumn
		{
			Name = name,
			HeaderText = header,
			Width = (int)Math.Ceiling((float)width * num),
			MinimumWidth = (int)Math.Ceiling((float)Math.Min(width, 70) * num),
			AutoSizeMode = ((!fill) ? DataGridViewAutoSizeColumnMode.None : DataGridViewAutoSizeColumnMode.Fill)
		});
	}

	private Image GetMatchHistoryIcon(string key, string label)
	{
		lock (_matchHistoryIconLock)
		{
			if (_matchHistoryIconCache.TryGetValue(key, out Image value))
			{
				return value;
			}
			Image image = CreateFallbackMatchHistoryIcon(label);
			_matchHistoryIconCache[key] = image;
			QueueMatchHistoryIconLoad(key);
			return image;
		}
	}

	private void QueueMatchHistoryIconLoad(string key)
	{
		if (string.Equals(key, "DECK", StringComparison.OrdinalIgnoreCase))
		{
			return;
		}
		string key2 = NormalizeClass(key);
		string configuredUrl = HearthstoneClassHeroPortraitUrls.GetValueOrDefault(key2);
		string cardId = HearthstoneClassHeroCardIds.GetValueOrDefault(key2) ?? (string.Equals(key, "UNKNOWN", StringComparison.OrdinalIgnoreCase) ? "" : key);
		if ((string.IsNullOrWhiteSpace(configuredUrl) && string.IsNullOrWhiteSpace(cardId)) || !_matchHistoryIconLoadsInFlight.Add(key))
		{
			return;
		}
		Task.Run(async () =>
		{
			try
			{
				string requestUri = ((!string.IsNullOrWhiteSpace(configuredUrl)) ? configuredUrl : ("https://art.hearthstonejson.com/v1/render/latest/zhCN/256x/" + Uri.EscapeDataString(cardId) + ".png"));
				using MemoryStream stream = new MemoryStream(await _httpClient.GetByteArrayAsync(requestUri), writable: false);
				using Image original = Image.FromStream(stream);
				Bitmap value = new Bitmap(original);
				lock (_matchHistoryIconLock)
				{
					_matchHistoryIconCache[key] = value;
				}
				RunOnUi(() =>
				{
					if (tabControl.SelectedTab == matchHistoryTab)
					{
						RenderMatchHistoryBreakdown(ReadSelectedMatchHistoryEntries());
					}
				});
			}
			catch
			{
			}
			finally
			{
				lock (_matchHistoryIconLock)
				{
					_matchHistoryIconLoadsInFlight.Remove(key);
				}
			}
		});
	}

	private static IReadOnlyDictionary<string, string> LoadHearthstoneClassHeroPortraitUrls()
	{
		try
		{
			using Stream stream = typeof(Form1).Assembly.GetManifestResourceStream("HsAuto.App.Assets.hearthstone-hero-portraits.json");
			if (stream == null)
			{
				return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			}
			using JsonDocument jsonDocument = JsonDocument.Parse(stream);
			Dictionary<string, string> dictionary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			(string, string, string)[] hearthstoneClasses = HearthstoneClasses;
			for (int i = 0; i < hearthstoneClasses.Length; i++)
			{
				(string, string, string) tuple = hearthstoneClasses[i];
				if (jsonDocument.RootElement.TryGetProperty(tuple.Item2, out var value) && value.TryGetProperty("url", out var value2))
				{
					string text = value2.GetString();
					if (text != null && text.Length > 0)
					{
						dictionary[tuple.Item1] = text;
					}
				}
			}
			return dictionary;
		}
		catch
		{
			return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		}
	}

	private IReadOnlyList<MatchHistoryEntry> ReadSelectedMatchHistoryEntries()
	{
		string accountId = (matchHistoryAccountComboBox.SelectedItem as MatchHistoryAccountItem)?.AccountId;
		if (string.IsNullOrWhiteSpace(accountId) || matchHistoryFromPicker.Value.Date > matchHistoryToPicker.Value.Date)
		{
			return Array.Empty<MatchHistoryEntry>();
		}
		DateTimeOffset from = new DateTimeOffset(matchHistoryFromPicker.Value.Date);
		DateTimeOffset to = new DateTimeOffset(matchHistoryToPicker.Value.Date.AddDays(1.0));
		if (_baiView != null)
		{
			return (from entry in _baiHistoryCache ?? Array.Empty<MatchHistoryEntry>()
				where entry.AccountId == accountId && entry.CompletedAt >= @from && entry.CompletedAt < to
				where _selectedMatchHistorySection switch
				{
					MatchHistorySection.Constructed => Enumerable.Contains(ConstructedHistoryModes, entry.Mode), 
					MatchHistorySection.Battlegrounds => entry.Mode == SelectedBattlegroundsHistoryMode() && entry.Placement > 0, 
					MatchHistorySection.Arena => entry.Mode == MatchHistoryMode.Arena && entry.IsArenaRound && entry.ArenaVariant == SelectedArenaHistoryVariant(), 
					_ => false, 
				}
				select entry).ToArray();
		}
		return _selectedMatchHistorySection switch
		{
			MatchHistorySection.Constructed => _matchHistoryStore.Query(accountId, ConstructedHistoryModes, from, to), 
			MatchHistorySection.Battlegrounds => (from entry in _matchHistoryStore.Query(accountId, SelectedBattlegroundsHistoryMode(), @from, to)
				where entry.Placement > 0
				select entry).ToArray(), 
			MatchHistorySection.Arena => (from entry in _matchHistoryStore.Query(accountId, MatchHistoryMode.Arena, @from, to)
				where entry.IsArenaRound && entry.ArenaVariant == SelectedArenaHistoryVariant()
				select entry).ToArray(), 
			_ => Array.Empty<MatchHistoryEntry>(), 
		};
	}

	private static Image CreateFallbackMatchHistoryIcon(string label)
	{
		Bitmap bitmap = new Bitmap(48, 48);
		using Graphics graphics = Graphics.FromImage(bitmap);
		graphics.SmoothingMode = SmoothingMode.AntiAlias;
		graphics.Clear(Color.Transparent);
		using SolidBrush brush = new SolidBrush(Color.FromArgb(219, 234, 254));
		using Pen pen = new Pen(AccentColor, 2f);
		graphics.FillEllipse(brush, 3, 3, 42, 42);
		graphics.DrawEllipse(pen, 3, 3, 42, 42);
		string text = (string.IsNullOrWhiteSpace(label) ? "?" : label.Substring(0, 1));
		TextRenderer.DrawText(graphics, text, new Font("Microsoft YaHei UI", 14f, FontStyle.Bold), new Rectangle(3, 3, 42, 42), AccentColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
		return bitmap;
	}

	private async void MatchHistoryClearButton_Click(object? sender, EventArgs e)
	{
		MatchHistoryAccountItem account = matchHistoryAccountComboBox.SelectedItem as MatchHistoryAccountItem;
		if ((object)account == null)
		{
			return;
		}
		string sectionLabel = MatchHistorySectionLabel(_selectedMatchHistorySection);
		if (MessageBox.Show(this, $"确定清空 {account.DisplayName} 的{sectionLabel}战绩吗？\n此操作不会影响其他账号和模式。", "清空战绩", MessageBoxButtons.YesNo, MessageBoxIcon.Exclamation, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
		{
			matchHistoryClearButton.Enabled = false;
			int value = await Task.Run(() => _selectedMatchHistorySection switch
			{
				MatchHistorySection.Constructed => _matchHistoryStore.Clear(account.AccountId, ConstructedHistoryModes), 
				MatchHistorySection.Battlegrounds => _matchHistoryStore.Clear(account.AccountId, SelectedBattlegroundsHistoryMode()), 
				MatchHistorySection.Arena => ClearSelectedArenaHistory(account.AccountId), 
				_ => 0, 
			});
			InvalidateBaiHistory();
			RefreshMatchHistoryView();
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 已清空 {account.DisplayName} 的{sectionLabel}战绩 {value} 条。");
		}
	}

	private async void MatchHistoryClearAllButton_Click(object? sender, EventArgs e)
	{
		if (MessageBox.Show(this, "确定清空全部账号、全部模式的所有战绩吗？\n此操作不可撤销，但不会影响账号配置。", "清空所有战绩", MessageBoxButtons.YesNo, MessageBoxIcon.Exclamation, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
		{
			matchHistoryClearAllButton.Enabled = false;
			matchHistoryClearButton.Enabled = false;
			int value = await Task.Run((Func<int>)_matchHistoryStore.ClearAll);
			InvalidateBaiHistory();
			RefreshMatchHistoryView();
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 已清空全部战绩数据 {value} 条。");
		}
	}

	private void PersistMatchHistory(LoginCredential account, CompletedGameSummary summary)
	{
		MatchHistoryEntry entry = MatchHistoryEntry.FromSummary(account.Id, account.Account, summary);
		Task.Run(() =>
		{
			try
			{
				if (_matchHistoryStore.Append(entry))
				{
					string text = $"[{GetLogAccount(account)}] 战绩已保存：{ModeLabel(entry.Mode)}，";
					MatchHistoryMode mode = entry.Mode;
					bool flag = ((mode == MatchHistoryMode.Battlegrounds || mode == MatchHistoryMode.BattlegroundsDuos) ? true : false);
					Form1 form = this;
					string text2 = text;
					string text3 = ((!flag) ? (entry.IsArenaRound ? $"{Math.Max(0, entry.ArenaWins)} 胜 / {Math.Max(0, entry.ArenaLosses)} 负" : OutcomeLabel(entry.Outcome)) : ((entry.Placement > 0) ? $"第 {entry.Placement} 名" : "名次待客户端提供"));
					form.AppendLogThreadSafe(text2 + text3);
					RunOnUi(() =>
					{
						InvalidateBaiHistory();
						DateTime date = entry.CompletedAt.LocalDateTime.Date;
						if (matchHistoryToPicker.Value.Date < date)
						{
							SetMatchHistoryEndDate(date);
						}
						string a = (matchHistoryAccountComboBox.SelectedItem as MatchHistoryAccountItem)?.AccountId;
						if (tabControl.SelectedTab == matchHistoryTab && string.Equals(a, entry.AccountId, StringComparison.Ordinal) && IsMatchHistorySectionMode(_selectedMatchHistorySection, entry.Mode))
						{
							RefreshMatchHistoryView();
						}
					});
				}
			}
			catch (Exception ex)
			{
				AppendLogThreadSafe("[" + GetLogAccount(account) + "] 战绩保存失败：" + ex.Message);
			}
		});
	}

	private static string NormalizeClass(string value)
	{
		string text = (value ?? "").Replace("_", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant();
		return text switch
		{
			"DEATHKNIGHT" => "DEATHKNIGHT", 
			"DEMONHUNTER" => "DEMONHUNTER", 
			"DRUID" => "DRUID", 
			"HUNTER" => "HUNTER", 
			"MAGE" => "MAGE", 
			"PALADIN" => "PALADIN", 
			"PRIEST" => "PRIEST", 
			"ROGUE" => "ROGUE", 
			"SHAMAN" => "SHAMAN", 
			"WARLOCK" => "WARLOCK", 
			"WARRIOR" => "WARRIOR", 
			_ => text, 
		};
	}

	private static string OutcomeLabel(MatchHistoryOutcome outcome)
	{
		return outcome switch
		{
			MatchHistoryOutcome.Win => "胜利", 
			MatchHistoryOutcome.Loss => "负场", 
			MatchHistoryOutcome.Draw => "平局", 
			_ => "未知", 
		};
	}

	private static string ModeLabel(MatchHistoryMode mode)
	{
		return mode switch
		{
			MatchHistoryMode.Standard => "标准模式", 
			MatchHistoryMode.Wild => "狂野模式", 
			MatchHistoryMode.Battlegrounds => "酒馆战棋", 
			MatchHistoryMode.BattlegroundsDuos => "酒馆双人", 
			MatchHistoryMode.Arena => "竞技场", 
			_ => mode.ToString(), 
		};
	}

	private static bool IsMatchHistorySectionMode(MatchHistorySection section, MatchHistoryMode mode)
	{
		return section switch
		{
			MatchHistorySection.Constructed => (uint)mode <= 1u, 
			MatchHistorySection.Battlegrounds => (mode == MatchHistoryMode.Battlegrounds || mode == MatchHistoryMode.BattlegroundsDuos) ? true : false, 
			MatchHistorySection.Arena => mode == MatchHistoryMode.Arena, 
			_ => false, 
		};
	}

	private static string MatchHistorySectionLabel(MatchHistorySection section)
	{
		return section switch
		{
			MatchHistorySection.Constructed => "传统对战", 
			MatchHistorySection.Battlegrounds => "酒馆战棋", 
			MatchHistorySection.Arena => "竞技场", 
			_ => section.ToString(), 
		};
	}

	private static string FormatSigned(int value)
	{
		if (value <= 0)
		{
			return value.ToString(CultureInfo.InvariantCulture);
		}
		return $"+{value}";
	}

	private MatchHistoryMode SelectedBattlegroundsHistoryMode()
	{
		if (matchHistoryBattlegroundsVariantComboBox.SelectedIndex != 1)
		{
			return MatchHistoryMode.Battlegrounds;
		}
		return MatchHistoryMode.BattlegroundsDuos;
	}

	private ArenaVariant SelectedArenaHistoryVariant()
	{
		if (matchHistoryArenaVariantComboBox.SelectedIndex != 1)
		{
			return ArenaVariant.Normal;
		}
		return ArenaVariant.Underground;
	}

	private int ClearSelectedArenaHistory(string accountId)
	{
		ArenaVariant selectedVariant = SelectedArenaHistoryVariant();
		HashSet<string> selectedIds = (from entry in _matchHistoryStore.Query(accountId, MatchHistoryMode.Arena)
			where entry.ArenaVariant == selectedVariant
			select entry.Id).ToHashSet(StringComparer.Ordinal);
		return _matchHistoryStore.ClearWhere((MatchHistoryEntry entry) => selectedIds.Contains(entry.Id));
	}

	private static MatchHistoryModePalette GetMatchHistoryModePalette(MatchHistorySection section)
	{
		return section switch
		{
			MatchHistorySection.Constructed => new MatchHistoryModePalette(Color.FromArgb(238, 242, 255), Color.FromArgb(67, 56, 202), Color.FromArgb(199, 210, 254), Color.FromArgb(79, 70, 229), Color.FromArgb(224, 231, 255), Color.FromArgb(247, 248, 255)), 
			MatchHistorySection.Battlegrounds => new MatchHistoryModePalette(Color.FromArgb(236, 253, 245), Color.FromArgb(4, 120, 87), Color.FromArgb(167, 243, 208), Color.FromArgb(5, 150, 105), Color.FromArgb(209, 250, 229), Color.FromArgb(244, 253, 248)), 
			_ => new MatchHistoryModePalette(Color.FromArgb(255, 247, 237), Color.FromArgb(194, 65, 12), Color.FromArgb(254, 215, 170), Color.FromArgb(234, 88, 12), Color.FromArgb(255, 237, 213), Color.FromArgb(255, 250, 244)), 
		};
	}

	private static string FormatHistoryDuration(double seconds)
	{
		TimeSpan timeSpan = TimeSpan.FromSeconds(Math.Max(0.0, seconds));
		if (timeSpan.TotalHours >= 1.0)
		{
			return $"{(long)timeSpan.TotalHours}:{timeSpan.Minutes:00}:{timeSpan.Seconds:00}";
		}
		return $"{(int)timeSpan.TotalMinutes:00}:{timeSpan.Seconds:00}";
	}

	private static string FormatHistoryDurationExperience(MatchHistoryEntry entry)
	{
		double? durationSeconds = entry.DurationSeconds;
		string text;
		if (durationSeconds.HasValue)
		{
			double valueOrDefault = durationSeconds.GetValueOrDefault();
			text = FormatHistoryDuration(valueOrDefault);
		}
		else
		{
			text = "—";
		}
		long? experienceGained = entry.ExperienceGained;
		string text2;
		if (experienceGained.HasValue)
		{
			long valueOrDefault2 = experienceGained.GetValueOrDefault();
			text2 = $"+{valueOrDefault2:N0}";
		}
		else
		{
			text2 = "—";
		}
		return text + " / " + text2;
	}

	private static string HistoryClassLabel(string value)
	{
		return HearthstoneClasses.FirstOrDefault(((string Key, string Label, string Glyph) c) => c.Key == NormalizeClass(value) || c.Label == value).Label ?? "未记录";
	}

	private static string ArenaHistoryStyle(MatchHistoryEntry entry)
	{
		if (entry.ArenaVariant != ArenaVariant.Normal)
		{
			if (entry.ArenaWins < 6)
			{
				return "";
			}
			return $"arena-underground-{entry.ArenaWins}";
		}
		if (entry.ArenaWins != 5)
		{
			return "";
		}
		return "arena-normal-5";
	}

	private void StyleHistoryCell(DataGridViewCell cell, string tone)
	{
		string text;
		if (tone != null)
		{
			int length = tone.Length;
			if (length <= 14)
			{
				if (length != 11)
				{
					if (length != 14 || !(tone == "arena-normal-5"))
					{
						goto IL_0287;
					}
					text = "#B08400";
				}
				else
				{
					switch (tone[10])
					{
					case '1':
						break;
					case '2':
						goto IL_00cf;
					case '3':
						goto IL_00e4;
					case '4':
						goto IL_00f9;
					case '5':
						goto IL_010e;
					case '6':
						goto IL_0123;
					case '7':
						goto IL_0138;
					case '8':
						goto IL_014d;
					default:
						goto IL_0287;
					}
					if (!(tone == "placement-1"))
					{
						goto IL_0287;
					}
					text = "#A67500";
				}
				goto IL_028d;
			}
			if (length != 19)
			{
				if (length == 20)
				{
					switch (tone[19])
					{
					case '0':
						break;
					case '1':
						goto IL_01e0;
					case '2':
						goto IL_01f5;
					default:
						goto IL_0287;
					}
					if (tone == "arena-underground-10")
					{
						text = "#B72C82";
						goto IL_028d;
					}
				}
			}
			else
			{
				switch (tone[18])
				{
				case '6':
					break;
				case '7':
					goto IL_018c;
				case '8':
					goto IL_01a1;
				case '9':
					goto IL_01b6;
				default:
					goto IL_0287;
				}
				if (tone == "arena-underground-6")
				{
					text = "#087F8C";
					goto IL_028d;
				}
			}
		}
		goto IL_0287;
		IL_010e:
		if (!(tone == "placement-5"))
		{
			goto IL_0287;
		}
		text = "#718026";
		goto IL_028d;
		IL_00cf:
		if (!(tone == "placement-2"))
		{
			goto IL_0287;
		}
		text = "#7C3AED";
		goto IL_028d;
		IL_0123:
		if (!(tone == "placement-6"))
		{
			goto IL_0287;
		}
		text = "#C66B15";
		goto IL_028d;
		IL_01f5:
		if (!(tone == "arena-underground-12"))
		{
			goto IL_0287;
		}
		text = "#A67500";
		goto IL_028d;
		IL_01e0:
		if (!(tone == "arena-underground-11"))
		{
			goto IL_0287;
		}
		text = "#C45316";
		goto IL_028d;
		IL_018c:
		if (!(tone == "arena-underground-7"))
		{
			goto IL_0287;
		}
		text = "#2563EB";
		goto IL_028d;
		IL_028d:
		string text2 = text;
		if (tone.StartsWith("rating-", StringComparison.Ordinal))
		{
			text = tone;
			if (int.TryParse(text.Substring(7, text.Length - 7), out var result))
			{
				string[] array = new string[12]
				{
					"#667085", "#677B37", "#26824B", "#087F7C", "#157C9E", "#2563EB", "#4B50CE", "#713EB3", "#9933B3", "#B53483",
					"#C04B3C", "#A67500"
				};
				text2 = ((result < array.Length) ? array[Math.Max(0, result)] : $"#{8400976 + result * 1223 % 3158064:X6}");
			}
		}
		if (text2.Length != 0)
		{
			cell.Tag = tone;
			cell.Style.ForeColor = ColorTranslator.FromHtml(text2);
			cell.Style.SelectionForeColor = cell.Style.ForeColor;
			cell.Style.Font = _matchHistoryEmphasisFont ?? (_matchHistoryEmphasisFont = new Font(matchHistoryRecentGrid.Font, FontStyle.Bold));
		}
		return;
		IL_01a1:
		if (!(tone == "arena-underground-8"))
		{
			goto IL_0287;
		}
		text = "#5145CD";
		goto IL_028d;
		IL_0287:
		text = "";
		goto IL_028d;
		IL_01b6:
		if (!(tone == "arena-underground-9"))
		{
			goto IL_0287;
		}
		text = "#8B35C2";
		goto IL_028d;
		IL_014d:
		if (!(tone == "placement-8"))
		{
			goto IL_0287;
		}
		text = "#667085";
		goto IL_028d;
		IL_00f9:
		if (!(tone == "placement-4"))
		{
			goto IL_0287;
		}
		text = "#087F6F";
		goto IL_028d;
		IL_00e4:
		if (!(tone == "placement-3"))
		{
			goto IL_0287;
		}
		text = "#2563EB";
		goto IL_028d;
		IL_0138:
		if (!(tone == "placement-7"))
		{
			goto IL_0287;
		}
		text = "#C5404A";
		goto IL_028d;
	}

	private static bool UsesSharedNeteaseAuthentication(BotSettings settings)
	{
		_ = settings;
		return false;
	}

	private Task<MatchStartPreflightResult> CheckNeteaseCaptureBeforeMatchAsync(BotSettings settings, CancellationToken token)
	{
		_ = settings;
		_ = token;
		return Task.FromResult(MatchStartPreflightResult.AllowStart);
	}

	private void LogNeteaseRunnerMessage(LoginCredential account, string message)
	{
		AppendLogThreadSafe("[" + GetLogAccount(account) + "] " + message);
		if (message.Contains("未检测到运行中的网易炉石盒子，已暂停匹配并尝试自动启动。确认盒子运行并绑定炉石后才会进入对局采集鉴权；其他账号等待共享采集完成。采集成功后退出脚本启动的盒子。若无法启动，请前往群文件“网易盒子”下载安装并登录。", StringComparison.Ordinal))
		{
			RunOnUi(ShowNeteaseAuthenticationNotice);
		}
	}

	private static bool IsBoxRunning(Process process)
	{
		try
		{
			return !process.HasExited;
		}
		catch (InvalidOperationException)
		{
			return false;
		}
	}

	private void ShowNeteaseAuthenticationNotice()
	{
		if (IsDisposed)
		{
			return;
		}
		Form neteaseAuthenticationNotice = _neteaseAuthenticationNotice;
		if (neteaseAuthenticationNotice == null || neteaseAuthenticationNotice.IsDisposed)
		{
			Form notice = new Form
			{
				Text = "网易盒子鉴权提醒",
				ClientSize = new Size(490, 190),
				FormBorderStyle = FormBorderStyle.FixedDialog,
				StartPosition = FormStartPosition.CenterParent,
				MaximizeBox = false,
				MinimizeBox = false,
				ShowInTaskbar = false
			};
			Label value = new Label
			{
				Text = "未检测到运行中的网易炉石盒子，已暂停匹配并尝试自动启动。确认盒子运行并绑定炉石后才会进入对局采集鉴权；其他账号等待共享采集完成。采集成功后退出脚本启动的盒子。若无法启动，请前往群文件“网易盒子”下载安装并登录。",
				AutoSize = false,
				Dock = DockStyle.Fill,
				Padding = new Padding(18),
				UseMnemonic = false
			};
			Button button = new Button
			{
				Text = "知道了",
				Dock = DockStyle.Bottom,
				Height = 36
			};
			button.Click += (object? _, EventArgs _) =>
			{
				notice.Close();
			};
			notice.Controls.Add(value);
			notice.Controls.Add(button);
			notice.AcceptButton = button;
			notice.CancelButton = button;
			_neteaseAuthenticationNotice = notice;
			notice.FormClosed += (object? _, FormClosedEventArgs _) =>
			{
				_neteaseAuthenticationNotice = null;
				notice.Dispose();
			};
			notice.Show(this);
			AppendLog("未检测到盒子进程，已显示鉴权提醒；匹配已暂停，等待盒子启动和绑定。");
		}
	}

	private bool HasOneGameStopRequest(string accountId)
	{
		return _oneGameStops.ContainsKey(accountId);
	}

	private async void AccountStopAfterOneGameMenuItem_Click(object? sender, EventArgs e)
	{
		object tag = accountStopAfterOneGameMenuItem.Tag;
		if (!(tag is string accountId))
		{
			return;
		}
		CommitAccountGridEdits();
		LoginCredential account = LoginCredentialStore.LoadById(accountId);
		if (account == null)
		{
			return;
		}
		if (_oneGameStops.TryGetValue(accountId, out OneGameStopRequest value))
		{
			if (!value.Completed)
			{
				CancelOneGameStopRequest(accountId);
			}
			return;
		}
		OneGameStopRequest request = new OneGameStopRequest(TryGetBotSession(accountId, out BotAccountSession session) && session.Snapshot.IsActiveGameplay);
		if (!_oneGameStops.TryAdd(accountId, request))
		{
			return;
		}
		EnsureOneGameStopPulse();
		session?.ClearScheduleStopRequest();
		AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 已设置本账号打完一局停止，结算后停止脚本并关闭自动。");
		try
		{
			_oneGameStopStarting.Add(accountId);
			if (!IsBotRunning(accountId))
			{
				await StartAccountAsync(account, startBot: true, "本账号打完一局停止");
			}
		}
		catch (Exception ex)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 单局启动失败：{ex.Message}");
		}
		finally
		{
			_oneGameStopStarting.Remove(accountId);
			ClearUnstartedOneGameStop(accountId, request);
		}
	}

	private void ClearUnstartedOneGameStop(string accountId, OneGameStopRequest? expected = null)
	{
		if (!_oneGameStopStarting.Contains(accountId) && _concurrencyDequeuingAccount != accountId && !IsBotRunning(accountId) && !_concurrencyQueue.ContainsKey(accountId) && !HasPendingAccountRecovery(accountId) && _oneGameStops.TryGetValue(accountId, out OneGameStopRequest value) && !value.Completed && (expected == null || expected == value))
		{
			CancelOneGameStopRequest(accountId);
		}
	}

	private void CancelOneGameStopRequest(string accountId)
	{
		if (_oneGameStops.TryRemove(accountId, out OneGameStopRequest value))
		{
			value.Cancel();
		}
		InvalidateOneGameStopRows(accountId);
		if (_oneGameStops.IsEmpty)
		{
			_oneGameStopPulseTimer?.Stop();
		}
	}

	private bool TryCompleteOneGameStop(LoginCredential account, BotAccountSession session)
	{
		if (!TryGetBotSession(account.Id, out BotAccountSession session2) || session2 != session || !_oneGameStops.TryGetValue(account.Id, out OneGameStopRequest request) || !request.TryComplete())
		{
			return false;
		}
		session.Cancellation.Cancel();
		RunOnUi(async () =>
		{
			InvalidateOneGameStopRows(account.Id);
			try
			{
				if (_oneGameStops.TryGetValue(account.Id, out OneGameStopRequest value) && request == value)
				{
					await StopAccountManuallyCoreAsync(account, closeClient: false, session);
					AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 本局已完成，已停止脚本并关闭自动。");
				}
			}
			catch (Exception ex)
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 单局停止清理失败：{ex.Message}");
			}
			finally
			{
				if (_oneGameStops.TryGetValue(account.Id, out OneGameStopRequest value2) && request == value2)
				{
					CancelOneGameStopRequest(account.Id);
				}
			}
		});
		return true;
	}

	private void EnsureOneGameStopPulse()
	{
		if (_oneGameStopPulseTimer == null)
		{
			_oneGameStopPulseTimer = new System.Windows.Forms.Timer(components)
			{
				Interval = 650
			};
			_oneGameStopPulseTimer.Tick += (object? _, EventArgs _) =>
			{
				_oneGameStopPulse = !_oneGameStopPulse;
				InvalidateOneGameStopRows();
			};
		}
		_oneGameStopPulseTimer.Start();
		InvalidateOneGameStopRows();
	}

	private void InvalidateOneGameStopRows(string? clearedAccountId = null)
	{
		if (IsDisposed)
		{
			return;
		}
		foreach (DataGridViewRow item in (IEnumerable)accountGridView.Rows)
		{
			if (item.Displayed && item.Cells["Id"].Value is string text && (text == clearedAccountId || HasOneGameStopRequest(text)))
			{
				accountGridView.InvalidateRow(item.Index);
			}
		}
	}

	private void AccountGridView_OneGameStopRowPostPaint(object? sender, DataGridViewRowPostPaintEventArgs e)
	{
		if (!(accountGridView.Rows[e.RowIndex].Cells["Id"].Value is string key) || !_oneGameStops.TryGetValue(key, out OneGameStopRequest value) || value.Completed)
		{
			return;
		}
		Rectangle rect = Rectangle.Intersect(e.RowBounds, accountGridView.ClientRectangle);
		rect.Inflate(-1, -1);
		if (rect.Width <= 0 || rect.Height <= 0)
		{
			return;
		}
		using Pen pen = new Pen(_oneGameStopPulse ? Color.FromArgb(123, 194, 240) : Color.FromArgb(181, 220, 247), 2f);
		e.Graphics.DrawRectangle(pen, rect);
	}

	private Control BuildPowerSettings()
	{
		_closeToTrayCheckBox = CreateCheckBox("关闭窗口时进入托盘（全局）");
		_closeToTrayCheckBox.Name = "CloseToTrayCheckBox";
		_dailyRestartCheckBox = CreateCheckBox("每日重启电脑（全局）");
		_dailyRestartCheckBox.Name = "DailyRestartCheckBox";
		_dailyShutdownCheckBox = CreateCheckBox("每日关机（全局）");
		_dailyShutdownCheckBox.Name = "DailyShutdownCheckBox";
		_dailyRestartTime = new TextBox
		{
			Name = "DailyRestartTime",
			Width = 100,
			MaxLength = 8,
			PlaceholderText = "HH:mm"
		};
		_dailyShutdownTime = new TextBox
		{
			Name = "DailyShutdownTime",
			Width = 100,
			MaxLength = 8,
			PlaceholderText = "HH:mm"
		};
		_weeklyRestartCheckBox = CreateCheckBox("每周重启电脑（全局，零点）");
		_weeklyRestartCheckBox.Name = "WeeklyRestartCheckBox";
		_weeklyRestartDay = new ComboBox
		{
			Name = "WeeklyRestartDay",
			Width = 100,
			DropDownStyle = ComboBoxStyle.DropDownList
		};
		_weeklyRestartDay.Items.AddRange(new object[7] { "周一", "周二", "周三", "周四", "周五", "周六", "周日" });
		_weeklyRestartDay.SelectedIndex = 0;
		_dailyRestartCheckBox.CheckedChanged += (object? _, EventArgs _) =>
		{
			_dailyRestartTime.Enabled = _dailyRestartCheckBox.Checked;
			if (_dailyRestartCheckBox.Checked)
			{
				_weeklyRestartCheckBox.Checked = false;
			}
		};
		_weeklyRestartCheckBox.CheckedChanged += (object? _, EventArgs _) =>
		{
			_weeklyRestartDay.Enabled = _weeklyRestartCheckBox.Checked;
			if (_weeklyRestartCheckBox.Checked)
			{
				_dailyRestartCheckBox.Checked = false;
			}
		};
		_dailyShutdownCheckBox.CheckedChanged += (object? _, EventArgs _) =>
		{
			_dailyShutdownTime.Enabled = _dailyShutdownCheckBox.Checked;
		};
		FlowLayoutPanel flowLayoutPanel = new FlowLayoutPanel
		{
			Name = "PowerSettingsLayout",
			AutoSize = true,
			AutoSizeMode = AutoSizeMode.GrowAndShrink,
			Dock = DockStyle.Top,
			WrapContents = true,
			FlowDirection = FlowDirection.LeftToRight,
			Margin = new Padding(0, 4, 0, 0)
		};
		flowLayoutPanel.Controls.Add(UiLayout.Inline(_closeToTrayCheckBox));
		flowLayoutPanel.Controls.Add(UiLayout.Inline(_dailyRestartCheckBox, _dailyRestartTime));
		flowLayoutPanel.Controls.Add(UiLayout.WrappingInline(_weeklyRestartCheckBox, _weeklyRestartDay));
		flowLayoutPanel.Controls.Add(UiLayout.Inline(_dailyShutdownCheckBox, _dailyShutdownTime));
		Control[] array = new Control[4] { _dailyRestartCheckBox, _dailyRestartTime, _dailyShutdownCheckBox, _dailyShutdownTime };
		foreach (Control control in array)
		{
			uiToolTip.SetToolTip(control, "默认关闭，开启必须填写电脑本地时间。到点不再续排，等全部受管账号完成本局及结算后执行；软件未运行时不补执行。保存后生效。");
		}
		Control[] weeklyControls = new Control[2] { _weeklyRestartCheckBox, _weeklyRestartDay };
		foreach (Control control2 in weeklyControls)
		{
			uiToolTip.SetToolTip(control2, "与每日重启二选一。每周所选日期本地时间00:00停止续排，等待全部账号完成本局和结算后重启；软件未运行时不补执行。保存后生效。");
		}
		uiToolTip.SetToolTip(_closeToTrayCheckBox, "默认关闭，点击右上角关闭会退出程序。开启后会留在托盘运行，双击图标恢复，右键可退出。保存后生效。");
		return flowLayoutPanel;
	}

	private void LoadPowerSettings(BotSettings settings)
	{
		_closeToTrayCheckBox.Checked = settings.CloseToTray;
		_dailyRestartCheckBox.Checked = settings.EnableDailyRestart;
		_dailyShutdownCheckBox.Checked = settings.EnableDailyShutdown;
		_dailyRestartTime.Text = settings.DailyRestartTime;
		_dailyShutdownTime.Text = settings.DailyShutdownTime;
		_dailyRestartTime.Enabled = settings.EnableDailyRestart;
		_weeklyRestartCheckBox.Checked = settings.EnableWeeklyRestart;
		_weeklyRestartDay.SelectedIndex = (Enum.IsDefined(settings.WeeklyRestartDay) ? ((int)(settings.WeeklyRestartDay + 6) % 7) : 0);
		_weeklyRestartDay.Enabled = settings.EnableWeeklyRestart;
		_dailyShutdownTime.Enabled = settings.EnableDailyShutdown;
		ConfigurePowerSettings(settings);
	}

	private void ConfigurePowerSettings(BotSettings settings)
	{
		_closeToTray = settings.CloseToTray;
		if (_dailyPowerSchedule.Configure(settings, DateTime.Now) && _pendingPowerAction != null)
		{
			_pendingPowerAction = null;
			AppendLog("定时电源设置已更改，已取消尚未执行的重启或关机。");
		}
	}

	private Control BuildGlobalHearthstonePathControl()
	{
		_globalHearthstonePathEnabled = CreateCheckBox("全局炉石安装目录（默认关闭）");
		_globalHearthstonePathEnabled.Name = "GlobalHearthstonePathEnabled";
		_globalHearthstonePath = new TextBox
		{
			Name = "GlobalHearthstonePath",
			ReadOnly = true,
			Width = 300,
			PlaceholderText = "请选择炉石安装目录",
			Enabled = false
		};
		_browseGlobalHearthstonePath = new Button
		{
			Name = "BrowseGlobalHearthstonePath",
			Text = "选择安装目录",
			AutoSize = true,
			Enabled = false
		};
		_globalHearthstonePathEnabled.CheckedChanged += (object? _, EventArgs _) =>
		{
			TextBox globalHearthstonePath = _globalHearthstonePath;
			bool enabled = (_browseGlobalHearthstonePath.Enabled = _globalHearthstonePathEnabled.Checked);
			globalHearthstonePath.Enabled = enabled;
		};
		_browseGlobalHearthstonePath.Click += (object? _, EventArgs _) =>
		{
			using FolderBrowserDialog folderBrowserDialog = new FolderBrowserDialog
			{
				Description = "选择炉石安装目录（包含 Hearthstone.exe 的文件夹）",
				UseDescriptionForTitle = true,
				ShowNewFolderButton = false,
				SelectedPath = (string.IsNullOrWhiteSpace(_globalHearthstonePath.Text) ? _hearthstoneRoot : _globalHearthstonePath.Text)
			};
			if (folderBrowserDialog.ShowDialog(this) == DialogResult.OK)
			{
				if (!File.Exists(Path.Combine(folderBrowserDialog.SelectedPath, "Hearthstone.exe")))
				{
					MessageBox.Show(this, "此目录未找到 Hearthstone.exe，请选择炉石的安装目录。", "炉石安装目录", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
				}
				else
				{
					_globalHearthstonePath.Text = folderBrowserDialog.SelectedPath;
				}
			}
		};
		FlowLayoutPanel flowLayoutPanel = new FlowLayoutPanel
		{
			Name = "GlobalHearthstonePathLayout",
			AutoSize = true,
			AutoSizeMode = AutoSizeMode.GrowAndShrink,
			Dock = DockStyle.Top,
			WrapContents = true
		};
		flowLayoutPanel.Controls.AddRange(new Control[3] { _globalHearthstonePathEnabled, _globalHearthstonePath, _browseGlobalHearthstonePath });
		foreach (Control control in flowLayoutPanel.Controls)
		{
			uiToolTip.SetToolTip(control, "开启并保存后，所有账号下次启动或更新炉石时优先使用此目录。");
		}
		return flowLayoutPanel;
	}

	private static void ValidateGlobalHearthstonePath(BotSettings settings)
	{
		if (settings.UseGlobalHearthstonePath && (string.IsNullOrWhiteSpace(settings.GlobalHearthstonePath) || !File.Exists(Path.Combine(NormalizeHearthstoneRoot(settings.GlobalHearthstonePath), "Hearthstone.exe"))))
		{
			throw new ArgumentException("已启用全局炉石安装目录，请先选择包含 Hearthstone.exe 的安装文件夹。");
		}
	}

	private string? GetHearthstonePathOverride()
	{
		BotSettings settings = LoadSettings();
		if (!settings.UseGlobalHearthstonePath || string.IsNullOrWhiteSpace(settings.GlobalHearthstonePath))
		{
			return null;
		}
		return NormalizeHearthstoneRoot(settings.GlobalHearthstonePath);
	}

	private BotSettings PreserveSavedLaunchPathIfIncomplete(BotSettings settings)
	{
		if (!settings.UseGlobalHearthstonePath || !string.IsNullOrWhiteSpace(settings.GlobalHearthstonePath))
		{
			return settings;
		}
		try
		{
			BotSettings botSettings = LoadSettings();
			return settings with
			{
				UseGlobalHearthstonePath = botSettings.UseGlobalHearthstonePath,
				GlobalHearthstonePath = botSettings.GlobalHearthstonePath
			};
		}
		catch
		{
			return settings;
		}
	}

	private BotSettings PreserveSavedPowerSettingsIfIncomplete(BotSettings settings)
	{
		try
		{
			DailyPowerSchedule.Validate(settings);
			return settings;
		}
		catch (ArgumentException)
		{
			BotSettings botSettings = LoadSettings();
			try
			{
				DailyPowerSchedule.Validate(botSettings);
			}
			catch (ArgumentException)
			{
				botSettings = botSettings with
				{
					EnableDailyRestart = false,
					EnableWeeklyRestart = false,
					EnableDailyShutdown = false
				};
			}
			return settings with
			{
				EnableDailyRestart = botSettings.EnableDailyRestart,
				DailyRestartTime = botSettings.DailyRestartTime,
				EnableWeeklyRestart = botSettings.EnableWeeklyRestart,
				WeeklyRestartDay = botSettings.WeeklyRestartDay,
				EnableDailyShutdown = botSettings.EnableDailyShutdown,
				DailyShutdownTime = botSettings.DailyShutdownTime
			};
		}
	}

	protected override void WndProc(ref Message m)
	{
		if (m.Msg == 274 && (((IntPtr)m.WParam).ToInt64() & 0xFFF0) == 61536 && !_shutdownCloseInProgress)
		{
			HandleWindowCloseRequest();
		}
		else
		{
			base.WndProc(ref m);
		}
	}

	private void HandleWindowCloseRequest()
	{
		if (!_closeToTray)
		{
			ExitController();
			return;
		}
		if (_trayIcon == null)
		{
			ContextMenuStrip contextMenuStrip = new ContextMenuStrip(components);
			contextMenuStrip.Items.Add("显示主窗口", null, (object? _, EventArgs _) =>
			{
				RestoreFromTray();
			});
			contextMenuStrip.Items.Add("退出脚本客户端", null, (object? _, EventArgs _) =>
			{
				ExitController();
			});
			_trayIcon = new NotifyIcon(components)
			{
				Icon = (Icon ?? SystemIcons.Application),
				Text = "酒章",
				ContextMenuStrip = contextMenuStrip
			};
			_trayIcon.DoubleClick += (object? _, EventArgs _) =>
			{
				RestoreFromTray();
			};
		}
		_trayRestoreState = ((WindowState != FormWindowState.Minimized) ? WindowState : FormWindowState.Normal);
		_trayIcon.Visible = true;
		Hide();
	}

	private void RestoreFromTray()
	{
		Show();
		WindowState = _trayRestoreState;
		Activate();
		if (_trayIcon != null)
		{
			_trayIcon.Visible = false;
		}
	}

	private void ExitController()
	{
		if (_trayIcon != null)
		{
			_trayIcon.Visible = false;
		}
		Close();
	}

	private async Task<string> RequestStopAfterCurrentGameAsync(LoginCredential account)
	{
		if (!IsBotRunning(account.Id))
		{
			await StopAccountManuallyAsync(account, closeClient: false);
			return "脚本未在运行，已取消自动运行，炉石窗口保留。";
		}
		_stopAfterCurrentGames.TryAdd(account.Id, 0);
		RefreshAccountUi(account.Id);
		return "已设置打完这局停止；本局及结算结束后停止脚本、取消自动运行，保留炉石窗口。";
	}

	private MatchStartPreflightResult? CheckDeferredStopBeforeMatch(LoginCredential account, BotAccountSession session)
	{
		if ((TryGetBotSession(account.Id, out BotAccountSession session2) ? session2 : null) != session)
		{
			return MatchStartPreflightResult.StopFor("账号会话已更新。");
		}
		if (_pendingPowerAction == null && !_stopAfterCurrentGames.ContainsKey(account.Id))
		{
			return CheckDeckImportBeforeMatch(account, session);
		}
		if (_deferredStopsCompleting.TryAdd(account.Id, 0))
		{
			session.Cancellation.Cancel();
			RunOnUi(async () =>
			{
				_ = 1;
				try
				{
					if ((TryGetBotSession(account.Id, out BotAccountSession session3) ? session3 : null) == session)
					{
						BotAccountSession session4;
						if (_stopAfterCurrentGames.ContainsKey(account.Id))
						{
							await StopAccountManuallyCoreAsync(account, closeClient: false, session);
						}
						else if ((TryGetBotSession(account.Id, out session4) ? session4 : null) == session)
						{
							await StopBotForAccountAsync(account.Id);
						}
						AppendLog(GetLogAccount(account) + " 本局及结算已完成，停止续排，炉石窗口保留。");
					}
				}
				catch (Exception ex)
				{
					AppendLog("赛后停止暂未完成：" + ex.Message);
				}
				finally
				{
					_deferredStopsCompleting.TryRemove(account.Id, out var _);
				}
			});
		}
		return MatchStartPreflightResult.StopFor("本局及结算已结束，不再开始下一局。");
	}

	private async Task<bool> HandleDailyPowerAsync()
	{
		if (_powerTickBusy)
		{
			return _pendingPowerAction != null;
		}
		_powerTickBusy = true;
		try
		{
			DailyPowerAction? dailyPowerAction = _dailyPowerSchedule.Poll(DateTime.Now);
			if (dailyPowerAction.HasValue && (_pendingPowerAction == null || dailyPowerAction == DailyPowerAction.Shutdown))
			{
				_pendingPowerAction = ((dailyPowerAction == DailyPowerAction.Restart) ? "重启" : "关机");
				AppendLog("定时" + _pendingPowerAction + "时间已到：停止续排，等待全部账号本局及结算结束。可在运行设置关闭此项并保存以取消。");
			}
			foreach (string key in _stopAfterCurrentGames.Keys)
			{
				if (!IsBotRunning(key) && !_deferredStopsCompleting.ContainsKey(key) && _accountCache.TryGetValue(key, out LoginCredential value))
				{
					await StopAccountManuallyAsync(value, closeClient: false);
				}
			}
			if (_pendingPowerAction == null)
			{
				return false;
			}
			KeyValuePair<string, DeckImportJob>[] array = _deckImports.ToArray();
			for (int i = 0; i < array.Length; i++)
			{
				KeyValuePair<string, DeckImportJob> keyValuePair = array[i];
				if (Volatile.Read(in keyValuePair.Value.Executing) == 0)
				{
					CancelDeckImport(keyValuePair.Key);
				}
			}
			if (!_deckImports.IsEmpty)
			{
				return true;
			}
			if (_accountStarts.Count > 0 || !_deferredStopsCompleting.IsEmpty || !_preMatchStopOperations.IsEmpty)
			{
				return true;
			}
			LoginCredential[] array2 = _accountCache.Values.ToArray();
			foreach (LoginCredential account in array2)
			{
				if (IsBotRunning(account.Id) || HasPendingAccountRecovery(account.Id))
				{
					return true;
				}
				if (!IsClientRunning(account.Id))
				{
					continue;
				}
				try
				{
					UnityBridgeClient bridge = new UnityBridgeClient(GetPipeName(account.Id));
					ManagedClientIdentity identity = GetCurrentManagedClientIdentity(account.Id);
					if (!PowerLobbyMatches(await bridge.SendAsync("powerOperationState", null, 2000), account, identity))
					{
						return true;
					}
					if ((uint)(await TryCancelScheduledMatchmakingAsync(account)) > 1u)
					{
						return true;
					}
					if (_pendingPowerAction == null)
					{
						return false;
					}
					if (!PowerLobbyMatches(await bridge.SendAsync("powerOperationState", null, 2000), account, identity))
					{
						return true;
					}
					await StopClientForRecoveryIdentityAsync(account, identity);
				}
				catch
				{
					return true;
				}
			}
			if (_pendingPowerAction == null)
			{
				return false;
			}
			StopAllWatchdogs();
			string action = _pendingPowerAction;
			await RequestComputerPowerActionAsync(action == "重启");
			AppendLog("全部账号已安全停止，已请求电脑" + action + "。");
			ExitController();
			return true;
		}
		catch (Exception ex)
		{
			AppendLog("定时电源操作失败，本次不再重试：" + ex.Message);
			_pendingPowerAction = null;
			return true;
		}
		finally
		{
			_powerTickBusy = false;
		}
	}

	private static bool PowerLobbyMatches(BridgeResponse response, LoginCredential account, ManagedClientIdentity? identity)
	{
		if ((object)identity != null && identity.StartedAtUtcTicks > 0 && identity.IsRunning() && response.Ok && ReadBridgeBoolean(response.Data, "safeAtLobby") && ReadBridgeInt32(response.Data, "processId") == identity.ProcessId && response.Data.TryGetProperty("accountId", out var value))
		{
			return value.GetString() == account.Id;
		}
		return false;
	}

	protected virtual async Task RequestComputerPowerActionAsync(bool restart)
	{
		using Process process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"))
		{
			Arguments = (restart ? "/r /t 0" : "/s /t 0"),
			UseShellExecute = false,
			CreateNoWindow = true,
			WindowStyle = ProcessWindowStyle.Hidden
		}) ?? throw new InvalidOperationException("无法启动 Windows 电源命令。");
		await process.WaitForExitAsync();
		if (process.ExitCode != 0)
		{
			throw new InvalidOperationException($"Windows 电源命令失败（{process.ExitCode}）。");
		}
	}

	private async Task InitializeStudioSyncAsync()
	{
		if (!_startRuntimeServices)
		{
			return;
		}
		try
		{
			await _studioSyncClient.InitializeAsync(_localSession);
		}
		catch (Exception ex) when (!MemoryFailure.Is(ex))
		{
			AppendLogThreadSafe("[工作室同步] 初始化失败：" + ex.Message);
		}
	}

	private void ApplyRemoteAccountMappings(IReadOnlyList<RemoteAccountMapping> mappings)
	{
		if (!IsDisposed && IsHandleCreated && mappings.Count != 0)
		{
			if (InvokeRequired)
			{
				BeginInvoke(Apply);
			}
			else
			{
				Apply();
			}
		}
		void Apply()
		{
			Dictionary<string, string> dictionary = mappings.Where((RemoteAccountMapping item) => !string.IsNullOrWhiteSpace(item.LocalAccountId) && !string.IsNullOrWhiteSpace(item.RemoteAccountId)).GroupBy((RemoteAccountMapping item) => item.LocalAccountId, StringComparer.Ordinal).ToDictionary((IGrouping<string, RemoteAccountMapping> group) => group.Key, (IGrouping<string, RemoteAccountMapping> group) => group.Last().RemoteAccountId, StringComparer.Ordinal);
			LoginCredentialStore.SetRemoteAccountIds(dictionary);
			foreach (KeyValuePair<string, string> item in dictionary)
			{
				if (_accountCache.TryGetValue(item.Key, out LoginCredential value))
				{
					value.RemoteAccountId = item.Value;
				}
			}
		}
	}

	private RemoteDeviceSyncRequest BuildRemoteSyncRequest(bool includeAccounts)
	{
		if (InvokeRequired)
		{
			return Invoke(() => BuildRemoteSyncRequest(includeAccounts));
		}
		long sequence = Interlocked.Increment(ref _remoteStateSequence);
		if (_remoteMatchStatistics == null && !_baiHistoryLoadRunning)
		{
			LoadBaiHistoryAsync();
		}
		RemoteDeviceSyncRequest remoteDeviceSyncRequest = new RemoteDeviceSyncRequest
		{
			AppVersion = (Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown"),
			Sequence = sequence
		};
		if (includeAccounts)
		{
			BotSettings botSettings = LoadSettings();
			remoteDeviceSyncRequest.ClientSettings = new RemoteClientSettings
			{
				AutoManageQuests = botSettings.AutoManageQuests,
				ShrinkHearthstoneWindowOnLaunch = botSettings.ShrinkHearthstoneWindowOnLaunch,
				SoftwareAutoUpdateEnabled = botSettings.EnableSoftwareAutoUpdate,
				BattleNetMaintenanceEnabled = botSettings.EnableBattleNetMaintenance
			};
		}
		LoginCredential[] array = _accountCache.Values.Where((LoginCredential a) => string.IsNullOrEmpty(a.GoldStudioMetadata) || GoldStudioItem(a)?.LicenseHash == GoldStudioLicenseHash).ToArray();
		if (includeAccounts)
		{
			remoteDeviceSyncRequest.Accounts.AddRange(array.Select(ToRemoteAccount));
		}
		LoginCredential[] array2 = array;
		foreach (LoginCredential loginCredential in array2)
		{
			BotRunSnapshot botRunSnapshot = null;
			int num2;
			if (TryGetBotSession(loginCredential.Id, out BotAccountSession session))
			{
				Task task = session.Task;
				num2 = ((task != null && !task.IsCompleted) ? 1 : 0);
			}
			else
			{
				num2 = 0;
			}
			bool flag = (byte)num2 != 0;
			if (flag)
			{
				botRunSnapshot = session.Snapshot;
			}
			AccountProgressSummary remoteProgressFromGrid = GetRemoteProgressFromGrid(loginCredential.Id);
			RemoteMatchStatistics.Snapshot snapshot = ((!flag || _remoteMatchStatistics == null) ? null : _remoteMatchStatistics.GetValueOrDefault(loginCredential.Id, RemoteMatchStatistics.Empty));
			remoteDeviceSyncRequest.States.Add(new RemoteRuntimeState
			{
				LocalAccountId = loginCredential.Id,
				RemoteAccountId = NullIfEmpty(loginCredential.RemoteAccountId),
				RuntimeStatus = GetAccountRuntimeStatusText(loginCredential),
				ScriptRunning = flag,
				ClientRunning = IsClientRunning(loginCredential.Id),
				RuntimeSeconds = (flag ? Math.Max(0L, (long)(DateTimeOffset.Now - session.StartedAt).TotalSeconds) : 0),
				StateSequence = (botRunSnapshot?.LastStateSequence ?? (-1)),
				Phase = (botRunSnapshot?.Status ?? ""),
				MatchStatisticsJson = snapshot?.Json,
				MatchStatisticsRevision = snapshot?.Revision,
				ProgressJson = JsonSerializer.Serialize(new
				{
					stateSequence = (botRunSnapshot?.LastStateSequence ?? (-1)),
					actions = (botRunSnapshot?.LastDecision?.Actions.Count).GetValueOrDefault(),
					activeGameplay = (botRunSnapshot?.IsActiveGameplay ?? false),
					stopAfterCurrentGame = _stopAfterCurrentGames.ContainsKey(loginCredential.Id),
					deckImport = (_deckImportStatuses.TryGetValue(loginCredential.Id, out DeckImportStatus value) ? new
					{
						requestId = value.RequestId,
						state = value.State,
						message = value.Message,
						deckName = value.DeckName,
						deckId = value.DeckId
					} : null),
					level = remoteProgressFromGrid?.CurrentLevel,
					rewardTrack = ((remoteProgressFromGrid == null) ? null : new
					{
						trackId = remoteProgressFromGrid.TrackId,
						name = remoteProgressFromGrid.TrackName,
						season = remoteProgressFromGrid.Season,
						level = remoteProgressFromGrid.CurrentLevel,
						currentLevelExperience = remoteProgressFromGrid.CurrentLevelExperience,
						nextLevelExperience = remoteProgressFromGrid.NextLevelExperience,
						totalExperience = remoteProgressFromGrid.TotalExperience,
						levelCap = remoteProgressFromGrid.LevelHardCap,
						endDate = remoteProgressFromGrid.TrackEndDate,
						updatedAt = remoteProgressFromGrid.LastOnlineAt
					}),
					battleTag = (remoteProgressFromGrid?.BattleTag ?? ""),
					gold = remoteProgressFromGrid?.Gold,
					dust = (((object)remoteProgressFromGrid != null && remoteProgressFromGrid.DustAvailable) ? new long?(remoteProgressFromGrid.TotalDust) : ((long?)null)),
					arenaTickets = (((object)remoteProgressFromGrid != null && remoteProgressFromGrid.ArenaTicketsAvailable) ? new long?(remoteProgressFromGrid.ArenaTickets) : ((long?)null)),
					cardPackCount = remoteProgressFromGrid?.CardPackCount,
					collectionEnabled = TracksCollection(loginCredential.Id),
					expansionCollection = ((flag && TracksCollection(loginCredential.Id) && _collectionSuccess.GetValueOrDefault(loginCredential.Id) == session.Client) ? remoteProgressFromGrid?.ExpansionCollection : null),
					undergroundArenaUnlocked = remoteProgressFromGrid?.UndergroundArenaUnlocked,
					standardRank = ((remoteProgressFromGrid == null) ? "" : FormatCompactRank(remoteProgressFromGrid.StandardRank)),
					wildRank = ((remoteProgressFromGrid == null) ? "" : FormatCompactRank(remoteProgressFromGrid.WildRank)),
					battlegroundsRating = (((object)remoteProgressFromGrid != null && remoteProgressFromGrid.BattlegroundsRatingAvailable) ? new int?(remoteProgressFromGrid.BattlegroundsRating) : ((int?)null)),
					todayExperience = remoteProgressFromGrid?.TodayExperienceGained,
					todayGold = remoteProgressFromGrid?.TodayGoldGained,
					todayRuntimeSeconds = remoteProgressFromGrid?.TodayRuntimeSeconds,
					totalRuntimeSeconds = remoteProgressFromGrid?.TotalRuntimeSeconds,
					lastOnlineAt = remoteProgressFromGrid?.LastOnlineAt
				}),
				CapturedAtUtc = DateTime.UtcNow
			});
		}
		return remoteDeviceSyncRequest;
	}

	private RemoteAccountSyncItem ToRemoteAccount(LoginCredential account)
	{
		return new RemoteAccountSyncItem
		{
			GoldStudioAccountId = (GoldStudioItem(account)?.AccountId ?? ""),
			LocalAccountId = account.Id,
			RemoteAccountId = NullIfEmpty(account.RemoteAccountId),
			Account = account.Account,
			Region = account.Region,
			Token = account.Token,
			TokenOwnerKey = LoginCredentialStore.GetTokenOwnerKey(account.Token),
			Note = account.Note,
			HearthstonePath = account.HearthstonePath,
			AutoRunEnabled = account.AutoRunEnabled,
			RunStartTime = account.RunStartTime,
			RunEndTime = account.RunEndTime,
			SchedulePeriodsJson = JsonSerializer.Serialize(LoginCredentialStore.GetSchedulePeriods(account)),
			ScheduleUtcOffsetMinutes = (int)TimeZoneInfo.Local.GetUtcOffset(DateTime.Now).TotalMinutes,
			ConfigurationStamp = account.UpdatedAtUtcTicks.ToString(CultureInfo.InvariantCulture),
			RunMode = account.RunMode,
			StrategyName = account.StrategyName,
			ConstructedFormat = account.ConstructedFormat,
			ConstructedDeckName = account.ConstructedDeckName,
			ConstructedDeckIndex = account.ConstructedDeckIndex,
			StandardDeckNames = GetRemoteDeckNames(account, ConstructedFormat.Standard),
			WildDeckNames = GetRemoteDeckNames(account, ConstructedFormat.Wild),
			BattlegroundsStrategies = GetRemoteBattlegroundsStrategies(),
			ConstructedStrategies = GetRemoteConstructedStrategies(),
			ArenaStrategies = GetRemoteArenaStrategies(),
			ConstructedStrategyName = account.ConstructedStrategyName,
			ArenaStrategyName = account.ArenaStrategyName,
			ConstructedAutoQueue = account.ConstructedAutoQueue,
			ConstructedDryRun = account.ConstructedDryRun,
			NewcomerTutorialEnabled = account.NewcomerTutorialEnabled,
			AccountExpiresAtUtc = ((account.AccountExpiresAtUtcTicks > 0) ? new DateTime?(new DateTime(account.AccountExpiresAtUtcTicks, DateTimeKind.Utc)) : ((DateTime?)null)),
			UpdatedAtUtcTicks = account.UpdatedAtUtcTicks
		};
	}

	private AccountProgressSummary? GetRemoteProgressFromGrid(string accountId)
	{
		if (!_remoteProgressByAccountId.TryGetValue(accountId, out AccountProgressSummary value))
		{
			return null;
		}
		return value;
	}

	private static List<RemoteSelectOption> GetRemoteBattlegroundsStrategies()
	{
		int num = 4;
		List<RemoteSelectOption> list = new List<RemoteSelectOption>(num);
		CollectionsMarshal.SetCount(list, num);
		Span<RemoteSelectOption> span = CollectionsMarshal.AsSpan(list);
		int num2 = 0;
		span[num2] = new RemoteSelectOption
		{
			Value = "BuiltInHeuristic",
			Label = "内置酒馆"
		};
		num2++;
		span[num2] = new RemoteSelectOption
		{
			Value = "NeteaseBoxBattlegroundsMax10",
			Label = "超强AI"
		};
		num2++;
		span[num2] = new RemoteSelectOption
		{
			Value = "NeteaseDirectBattlegrounds",
			Label = "超强AI2.0"
		};
		num2++;
		span[num2] = new RemoteSelectOption
		{
			Value = "NeteaseNativeBattlegrounds",
			Label = "超强AI3.0"
		};
		return list;
	}

	private static List<RemoteSelectOption> GetRemoteConstructedStrategies()
	{
		int num = 5;
		List<RemoteSelectOption> list = new List<RemoteSelectOption>(num);
		CollectionsMarshal.SetCount(list, num);
		Span<RemoteSelectOption> span = CollectionsMarshal.AsSpan(list);
		int num2 = 0;
		span[num2] = new RemoteSelectOption
		{
			Value = "BuiltInConstructedBasic",
			Label = "传统基础"
		};
		num2++;
		span[num2] = new RemoteSelectOption
		{
			Value = "NeteaseBoxConstructed",
			Label = "最强AI"
		};
		num2++;
		span[num2] = new RemoteSelectOption
		{
			Value = "NeteaseDirectConstructed",
			Label = "最强AI2.0"
		};
		num2++;
		span[num2] = new RemoteSelectOption
		{
			Value = "NeteaseFileConstructed",
			Label = "最强AI2.1"
		};
		num2++;
		span[num2] = new RemoteSelectOption
		{
			Value = "NeteaseNativeConstructed",
			Label = "最强AI3.0"
		};
		return list;
	}

	private static List<RemoteSelectOption> GetRemoteArenaStrategies()
	{
		int num = 3;
		List<RemoteSelectOption> list = new List<RemoteSelectOption>(num);
		CollectionsMarshal.SetCount(list, num);
		Span<RemoteSelectOption> span = CollectionsMarshal.AsSpan(list);
		int num2 = 0;
		span[num2] = new RemoteSelectOption
		{
			Value = "NeteaseBoxArena",
			Label = "更强AI"
		};
		num2++;
		span[num2] = new RemoteSelectOption
		{
			Value = "NeteaseDirectArena",
			Label = "更强AI2.0"
		};
		num2++;
		span[num2] = new RemoteSelectOption
		{
			Value = "NeteaseNativeArena",
			Label = "更强AI3.0"
		};
		return list;
	}

	private List<string> GetRemoteDeckNames(LoginCredential account, ConstructedFormat format)
	{
		ConstructedFormat constructedFormat = ConstructedSettings.ParseFormat(account.ConstructedFormat);
		return (from name in GetConstructedDeckOptions(account.Id, format).Concat((constructedFormat != format || string.IsNullOrWhiteSpace(account.ConstructedDeckName)) ? Array.Empty<string>() : new string[1] { account.ConstructedDeckName })
			select name.Trim() into name
			where name.Length > 0
			select name).Distinct(StringComparer.OrdinalIgnoreCase).Take(100).ToList();
	}

	private static LoginCredential RequireRemoteAccount(LoginCredential? account)
	{
		return account ?? throw new InvalidOperationException("当前设备中找不到该账号，请先迁移账号配置。");
	}

	private string GetRemoteScriptStartResult(LoginCredential account)
	{
		if (!IsBotRunning(account.Id) && account.AutoRunEnabled && !IsAccountWithinSchedule(account, DateTime.Now.TimeOfDay) && _scheduleArmedAccountIds.Contains(account.Id))
		{
			return GetLogAccount(account) + " 已进入托管，等待下一个设定时段运行。";
		}
		if (_concurrencyQueue.ContainsKey(account.Id))
		{
			return GetLogAccount(account) + " 已排队，等待客户端并发名额。";
		}
		if (!IsBotRunning(account.Id) || !TryGetBotSession(account.Id, out BotAccountSession session) || !session.Client.IsRunning() || session.Snapshot.ConnectionState == ClientConnectionState.Disconnected)
		{
			throw new InvalidOperationException(GetLogAccount(account) + " 脚本未能启动，请检查客户端账号状态与日志后重试。");
		}
		return GetLogAccount(account) + " 脚本已启动。";
	}

	private LoginCredential SetRemoteAutoRun(LoginCredential account, bool enabled)
	{
		LoginCredential loginCredential = LoginCredentialStore.SaveAccount(account.Account, account.Region, null, account.Id, enabled, account.RunStartTime, account.RunEndTime, account.RunMode, account.StrategyName, account.ConstructedFormat, account.ConstructedDeckName, account.ConstructedDeckIndex, account.ConstructedStrategyName, account.ArenaStrategyName, account.ConstructedAutoQueue, account.ConstructedDryRun, account.NewcomerTutorialEnabled, account.Note, account.HearthstonePath, LoginCredentialStore.GetSchedulePeriods(account), account.AccountExpiresAtUtcTicks);
		_accountCache[loginCredential.Id] = loginCredential;
		RefreshAccountUi(loginCredential.Id);
		return loginCredential;
	}

	private LoginCredential ApplyRemoteAccountConfiguration(LoginCredential account, RemoteAccountSyncItem? config)
	{
		if (config == null)
		{
			throw new InvalidOperationException("账号配置内容无效。");
		}
		if (!string.IsNullOrEmpty(config.ConfigurationStamp) && config.ConfigurationStamp != account.UpdatedAtUtcTicks.ToString(CultureInfo.InvariantCulture))
		{
			throw new InvalidOperationException("客户端账号配置已更新，请刷新网页后重试；本地新配置已保留。");
		}
		LoginCredential loginCredential = LoginCredentialStore.SaveAccount(config.Account, config.Region, null, account.Id, config.AutoRunEnabled, config.RunStartTime, config.RunEndTime, config.RunMode, config.StrategyName, config.ConstructedFormat, config.ConstructedDeckName, config.ConstructedDeckIndex, config.ConstructedStrategyName, config.ArenaStrategyName, config.ConstructedAutoQueue, config.ConstructedDryRun, config.NewcomerTutorialEnabled, config.Note, config.HearthstonePath, ParseSchedulePeriods(config.SchedulePeriodsJson), config.AccountExpiresAtUtc?.ToUniversalTime().Ticks ?? 0);
		LoginCredentialStore.SetRemoteAccountId(account.Id, account.RemoteAccountId);
		if (LoginCredentialStore.SynchronizeRemoteProfile(account, loginCredential))
		{
			LoginCredentialStore.Save(loginCredential);
		}
		_accountCache[loginCredential.Id] = loginCredential;
		if (loginCredential.AutoRunEnabled)
		{
			ArmScheduleForAccount(loginCredential);
		}
		else
		{
			DisarmScheduleForAccount(loginCredential.Id);
		}
		PersistScheduleArmedAccountIds();
		return loginCredential;
	}

	private LoginCredential SaveRemoteCredential(RemoteAccountSyncItem config, string remoteAccountId)
	{
		LoginCredential loginCredential = LoginCredentialStore.LoadAll().FirstOrDefault((LoginCredential item) => string.Equals(item.RemoteAccountId, remoteAccountId, StringComparison.OrdinalIgnoreCase) || (string.Equals(item.Account, config.Account, StringComparison.OrdinalIgnoreCase) && string.Equals(item.Region, config.Region, StringComparison.OrdinalIgnoreCase)));
		LoginCredential loginCredential2 = LoginCredentialStore.SaveAccount(config.Account, config.Region, config.Token, loginCredential?.Id, config.AutoRunEnabled, config.RunStartTime, config.RunEndTime, config.RunMode, config.StrategyName, config.ConstructedFormat, config.ConstructedDeckName, config.ConstructedDeckIndex, config.ConstructedStrategyName, config.ArenaStrategyName, config.ConstructedAutoQueue, config.ConstructedDryRun, config.NewcomerTutorialEnabled, config.Note, config.HearthstonePath, ParseSchedulePeriods(config.SchedulePeriodsJson), config.AccountExpiresAtUtc?.ToUniversalTime().Ticks ?? 0);
		LoginCredentialStore.SetRemoteAccountId(loginCredential2.Id, remoteAccountId);
		return LoginCredentialStore.LoadById(loginCredential2.Id) ?? loginCredential2;
	}

	private int ImportRemoteTokenText(string input)
	{
		int num = 0;
		Dictionary<string, LoginCredential> dictionary = LoginCredentialStore.LoadAll().ToDictionary((LoginCredential item) => BuildAccountRegionKey(item.Account, item.Region), (LoginCredential item) => item, StringComparer.OrdinalIgnoreCase);
		string[] array = input.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
		for (int num2 = 0; num2 < array.Length; num2++)
		{
			if (!TokenAccountConfigLineCodec.TryParse(array[num2].Trim(), out TokenAccountConfigLine configuration, out string _))
			{
				continue;
			}
			string region = (configuration.HasRegion ? LoginCredentialStore.ResolveRegion(configuration.Region, configuration.Token) : LoginCredentialStore.InferRegion(configuration.Token));
			string key = BuildAccountRegionKey(configuration.Account, region);
			try
			{
				if (dictionary.TryGetValue(key, out var value))
				{
					if (LoginCredentialStore.TryUpdateToken(value.Id, configuration.Token) == TokenUpdateResult.Updated)
					{
						dictionary[key] = SaveImportedAccountConfiguration(value, configuration, tokenAlreadySaved: true);
						goto IL_010d;
					}
					continue;
				}
				dictionary[key] = SaveImportedAccountConfiguration(null, configuration, tokenAlreadySaved: false);
				goto IL_010d;
				IL_010d:
				num++;
			}
			catch
			{
			}
		}
		if (num == 0)
		{
			throw new InvalidOperationException("未找到可导入的有效账号行，请确认格式与客户端一致。");
		}
		return num;
	}

	private static IReadOnlyList<LoginSchedulePeriod> ParseSchedulePeriods(string? json)
	{
		List<LoginSchedulePeriod> list = RemoteCommandPayloadCodec.Deserialize<List<LoginSchedulePeriod>>(json ?? "[]") ?? new List<LoginSchedulePeriod>();
		if (list.Count > 0)
		{
			LoginCredentialStore.ValidateSchedulePeriods(list);
		}
		return list;
	}

	private static string? NullIfEmpty(string? value)
	{
		if (!string.IsNullOrWhiteSpace(value))
		{
			return value;
		}
		return null;
	}

	private Control BuildCollectionSettings()
	{
		runtimeKeepFriendlyCheckBox = CreateCheckBox("不换友谊赛");
		runtimeCollectionCheckBox = CreateCheckBox("统计当前版本卡牌收藏进度");
		runtimeKeepFriendlyCheckBox.Name = "KeepFriendlyChallengeQuest";
		runtimeCollectionCheckBox.Name = "TrackExpansionCollection";
		uiToolTip.SetToolTip(runtimeKeepFriendlyCheckBox, "启用自动做任务时生效，保留友谊赛和观战好友获胜任务，其他任务照常切换。");
		uiToolTip.SetToolTip(runtimeCollectionCheckBox, "登录后统计已上线的最新扩展和配套迷你系列，同名卡只计一次。可在账号详情刷新。");
		CheckBox[] array = new CheckBox[2] { runtimeKeepFriendlyCheckBox, runtimeCollectionCheckBox };
		foreach (CheckBox obj in array)
		{
			obj.Dock = DockStyle.None;
			obj.Click += RuntimeRewardSettingChanged;
		}
		return UiLayout.WrappingInline(runtimeKeepFriendlyCheckBox, runtimeCollectionCheckBox);
	}

	private void UpdateCollectionSettingsControls(BotSettings settings)
	{
		runtimeKeepFriendlyCheckBox.Checked = settings.KeepFriendlyChallengeQuest;
		runtimeCollectionCheckBox.Checked = settings.TrackExpansionCollection;
	}

	private Control BuildJourneyControls()
	{
		runtimeJourneyCheckBox = CreateCheckBox("旅途任务完成后自动继续（全局，默认关闭）");
		runtimeJourneyCheckBox.Name = "RuntimeJourneyCheckBox";
		uiToolTip.SetToolTip(runtimeJourneyCheckBox, "每局匹配前，在成就和活动奖励检查后静默继续已完成的旅途；分支选择第一项。失败或超过20秒跳过，不影响对局。所有账号共用。");
		runtimeJourneyCheckBox.Click += (object? _, EventArgs _) =>
		{
			if (!_loadingSettingsIntoUi)
			{
				BotSettings botSettings = ReadSettingsFromUi();
				SaveSettings(botSettings);
				ApplyRewardSettingsToRunningAccounts(botSettings);
				AppendLog($"[{DateTime.Now:HH:mm:ss}] 旅途任务完成后自动继续已{(botSettings.AutoContinueJourney ? "启用" : "关闭")}，下次开始匹配前生效；分支选择第一项。");
			}
		};
		return runtimeJourneyCheckBox;
	}

	private Control BuildAccountRewardControls()
	{
		runtimeRewardTrackCheckBox = CreateCheckBox("自动领取通行证");
		runtimeRewardTrackCheckBox.Name = "RuntimeRewardTrackCheckBox";
		runtimeAchievementsCheckBox = CreateCheckBox("自动领取成就点");
		runtimeAchievementsCheckBox.Name = "RuntimeAchievementsCheckBox";
		CheckBox[] array = new CheckBox[2] { runtimeRewardTrackCheckBox, runtimeAchievementsCheckBox };
		foreach (CheckBox checkBox in array)
		{
			checkBox.Dock = DockStyle.None;
			uiToolTip.SetToolTip(checkBox, "默认跟随账号控制台；为单个账号修改后，该项独立保存，不再跟随全局开关。");
			checkBox.Click += RuntimeRewardSettingChanged;
		}
		return UiLayout.Inline(runtimeRewardTrackCheckBox, runtimeAchievementsCheckBox);
	}

	private void RuntimeRewardSettingChanged(object? sender, EventArgs e)
	{
		if (_loadingSettingsIntoUi)
		{
			return;
		}
		BotSettings botSettings = ReadSettingsFromUi();
		if (string.IsNullOrWhiteSpace(_runtimeSettingsEditingAccountId))
		{
			if (sender == runtimeRewardTrackCheckBox)
			{
				autoClaimRewardTrackCheckBox.Checked = runtimeRewardTrackCheckBox.Checked;
				botSettings = botSettings with
				{
					AutoClaimRewardTrack = runtimeRewardTrackCheckBox.Checked
				};
			}
			else if (sender == runtimeCollectionCheckBox)
			{
				botSettings = botSettings with
				{
					TrackExpansionCollection = runtimeCollectionCheckBox.Checked
				};
			}
			else if (sender == runtimeKeepFriendlyCheckBox)
			{
				botSettings = botSettings with
				{
					KeepFriendlyChallengeQuest = runtimeKeepFriendlyCheckBox.Checked
				};
			}
			else
			{
				autoClaimAchievementsCheckBox.Checked = runtimeAchievementsCheckBox.Checked;
				botSettings = botSettings with
				{
					AutoClaimAchievements = runtimeAchievementsCheckBox.Checked
				};
			}
		}
		else
		{
			string runtimeSettingsEditingAccountId = _runtimeSettingsEditingAccountId;
			AccountModeRuntimeSettings accountModeRuntimeSettings = botSettings.AccountModeSettings.GetValueOrDefault(runtimeSettingsEditingAccountId) ?? AccountModeRuntimeSettings.FromBotSettings(botSettings);
			if (sender == runtimeRewardTrackCheckBox)
			{
				accountModeRuntimeSettings = accountModeRuntimeSettings with
				{
					AutoClaimRewardTrack = runtimeRewardTrackCheckBox.Checked
				};
			}
			else if (sender == runtimeCollectionCheckBox)
			{
				accountModeRuntimeSettings = accountModeRuntimeSettings with
				{
					TrackExpansionCollection = runtimeCollectionCheckBox.Checked
				};
			}
			else if (sender == runtimeKeepFriendlyCheckBox)
			{
				accountModeRuntimeSettings = accountModeRuntimeSettings with
				{
					KeepFriendlyChallengeQuest = runtimeKeepFriendlyCheckBox.Checked
				};
			}
			else
			{
				accountModeRuntimeSettings = accountModeRuntimeSettings with
				{
					AutoClaimAchievements = runtimeAchievementsCheckBox.Checked
				};
			}
			botSettings = botSettings with
			{
				AccountModeSettings = AccountModeRuntimeSettingsResolver.SetAccount(botSettings.AccountModeSettings, runtimeSettingsEditingAccountId, accountModeRuntimeSettings)
			};
		}
		SaveSettings(botSettings);
		ApplyRewardSettingsToRunningAccounts(botSettings);
	}

	private void ApplyRewardSettingsToRunningAccounts(BotSettings settings)
	{
		lock (_botSessionsLock)
		{
			foreach (BotAccountSession value in _botSessions.Values)
			{
				BotSettings botSettings = AccountModeRuntimeSettingsResolver.Resolve(settings, value.AccountId);
				value.QuestCoordinator.SetKeepFriendlyChallenge(botSettings.KeepFriendlyChallengeQuest);
				if (value.Runner is BotRunner botRunner)
				{
					botRunner.SetAutoClaimAchievementsEnabled(botSettings.AutoClaimAchievements);
					botRunner.SetAutoClaimRewardTrackEnabled(botSettings.AutoClaimRewardTrack);
					botRunner.SetAutoContinueJourneyEnabled(settings.AutoContinueJourney);
				}
			}
		}
		BotSettings botSettings2 = AccountModeRuntimeSettingsResolver.Resolve(settings, _runtimeSettingsEditingAccountId);
		runtimeRewardTrackCheckBox.Checked = botSettings2.AutoClaimRewardTrack;
		runtimeAchievementsCheckBox.Checked = botSettings2.AutoClaimAchievements;
		UpdateCollectionSettingsControls(botSettings2);
	}

	private static string AccountConsoleProfileKey(LoginCredential account)
	{
		return string.Join("|", account.RunMode, account.StrategyName, account.ConstructedFormat, account.ConstructedDeckName, account.ConstructedDeckIndex, account.ConstructedStrategyName, account.ArenaStrategyName);
	}

	private void RefreshAccountScheduleProfileCells(DataGridViewRow row, LoginCredential account)
	{
		if (row.Cells.Cast<DataGridViewCell>().Any((DataGridViewCell cell) => cell.IsInEditMode) || _pendingConstructedDeckTextsByAccountId.ContainsKey(account.Id))
		{
			return;
		}
		string accountRunModeLabel = GetAccountRunModeLabel(account);
		string accountConstructedDeckText = GetAccountConstructedDeckText(account);
		string accountStrategyLabel = GetAccountStrategyLabel(account);
		LoginSchedulePeriod currentOrNextSchedulePeriod = LoginCredentialStore.GetCurrentOrNextSchedulePeriod(account, DateTime.Now.TimeOfDay);
		if (object.Equals(row.Cells["RunMode"].Value, accountRunModeLabel) && object.Equals(row.Cells["ConstructedDeck"].Value, accountConstructedDeckText) && object.Equals(row.Cells["AccountStrategy"].Value, accountStrategyLabel) && object.Equals(row.Cells["ScheduleRange"].Value, BuildScheduleRangeValue(currentOrNextSchedulePeriod.StartTime, currentOrNextSchedulePeriod.EndTime)))
		{
			return;
		}
		bool suppressAccountGridSave = _suppressAccountGridSave;
		_suppressAccountGridSave = true;
		try
		{
			SetAccountScheduleCells(row, account);
			row.Cells["RunMode"].Value = accountRunModeLabel;
			ConfigureAccountModeCells(row, account);
		}
		finally
		{
			_suppressAccountGridSave = suppressAccountGridSave;
		}
	}

	private static void SetAccountScheduleCells(DataGridViewRow row, LoginCredential account)
	{
		LoginSchedulePeriod currentOrNextSchedulePeriod = LoginCredentialStore.GetCurrentOrNextSchedulePeriod(account, DateTime.Now.TimeOfDay);
		row.Cells["StartTime"].Value = currentOrNextSchedulePeriod.StartTime;
		row.Cells["EndTime"].Value = currentOrNextSchedulePeriod.EndTime;
		row.Cells["ScheduleRange"].Value = BuildScheduleRangeValue(currentOrNextSchedulePeriod.StartTime, currentOrNextSchedulePeriod.EndTime);
		row.Cells["ScheduleRange"].Tag = (currentOrNextSchedulePeriod.StartTime, currentOrNextSchedulePeriod.EndTime);
	}

	private bool RequiresScheduleBoundary(LoginCredential account, BotAccountSession session)
	{
		if (_pendingPowerAction != null || _stopAfterCurrentGames.ContainsKey(account.Id))
		{
			return false;
		}
		if (HasOneGameStopRequest(account.Id))
		{
			return false;
		}
		if (session.ConfigurationChangePending)
		{
			return true;
		}
		if (!account.AutoRunEnabled || !_scheduleArmedAccountIds.Contains(account.Id) || !string.IsNullOrEmpty(account.GoldStudioMetadata))
		{
			return false;
		}
		TimeSpan timeOfDay = DateTime.Now.TimeOfDay;
		if (IsAccountWithinSchedule(account, timeOfDay))
		{
			return session.ScheduleProfileKey != BuildAccountScheduleProfileKey(account, LoginCredentialStore.GetActiveSchedulePeriod(account, timeOfDay), LoadSettings());
		}
		return true;
	}

	private MatchStartPreflightResult? CheckLatestScheduleBeforeMatch(LoginCredential account, BotAccountSession session)
	{
		MatchStartPreflightResult matchStartPreflightResult = CheckDeferredStopBeforeMatch(account, session);
		if ((object)matchStartPreflightResult != null)
		{
			return matchStartPreflightResult;
		}
		LoginCredential loginCredential = LoginCredentialStore.LoadById(account.Id);
		session.AwaitingSettlement = false;
		if (loginCredential == null)
		{
			return MatchStartPreflightResult.StopFor("账号已移除。");
		}
		if (!RequiresScheduleBoundary(loginCredential, session))
		{
			return CheckGoldStudioBeforeMatchIfAssigned(loginCredential, session);
		}
		QueueScheduleBoundaryCompletion(loginCredential, session);
		session.MatchStartWait.Reset();
		return MatchStartPreflightResult.StopFor("当前时段已结束，本次不再开始匹配，正在应用最新时段安排。");
	}

	private MatchStartPreflightResult? CheckGoldStudioBeforeMatchIfAssigned(LoginCredential account, BotAccountSession session)
	{
		if (!string.IsNullOrEmpty(account.GoldStudioMetadata))
		{
			return CheckGoldStudioBeforeMatch(account, session);
		}
		return null;
	}

	private void QueueScheduleBoundaryCompletion(LoginCredential account, BotAccountSession session)
	{
		session.RequestScheduleStop();
		if (!session.TryBeginScheduleStopCompletion())
		{
			return;
		}
		session.Cancellation.Cancel();
		RunOnUi(async () =>
		{
			try
			{
				await CompleteScheduledStopAfterGameAsync(account, session);
			}
			catch (OperationCanceledException)
			{
			}
			catch (Exception ex2)
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] {GetLogAccount(account)} 定时时段交接失败，调度将重试：{ex2.Message}");
			}
			finally
			{
				session.ResetScheduleStopCompletion();
			}
		});
	}

	private async Task QueueStartupClientRecoveryAsync(LoginCredential account, StartupClientRecoveryException failure, CancellationToken ct)
	{
		ManagedClientIdentity client = failure.Client;
		await _accountOperations.RunAsync(account.Id, async (CancellationToken token) =>
		{
			token.ThrowIfCancellationRequested();
			if (client.ProcessId > 0 && !IsBotRunning(account.Id) && !HasPendingAccountRecovery(account.Id) && _managedProcessIds.GetValueOrDefault(account.Id) == client.ProcessId)
			{
				ManagedClientIdentity managedClientIdentity = ManagedClientIdentity.Capture(client.ProcessId);
				if (managedClientIdentity.StartedAtUtcTicks == 0L || !(managedClientIdentity != client))
				{
					await StopBotForAccountCoreAsync(account.Id, stopWatchdog: true);
					token.ThrowIfCancellationRequested();
					AccountRecoveryJob accountRecoveryJob = new AccountRecoveryJob(new AccountRecoveryRequest(new AccountRecoveryTarget(account.Id, Guid.NewGuid().ToString("N"), client.ProcessId)
					{
						ProcessStartedAtUtcTicks = client.StartedAtUtcTicks
					}, failure.Message), _recoveryCancellation.Token)
					{
						RetiredOriginalSession = true,
						AccountName = account.Account
					};
					_recoveryJobs.Add(account.Id, accountRecoveryJob);
					AppendLog($"[{DateTime.Now:HH:mm:ss}] [自动恢复] {GetLogAccount(account)} {failure.Message}，PID={client.ProcessId}，已进入恢复队列。");
					RunAccountRecoveryJobAsync(accountRecoveryJob);
				}
			}
		}, null, ct);
	}

	private async Task<bool> PauseGoldStudioRecoveryAsync(AccountRecoveryJob job, LoginCredential account, GoldStudioRunState state, CancellationToken ct)
	{
		LogGoldStudioRunState(account, state);
		await _accountOperations.RunAsync(account.Id, async (CancellationToken _) =>
		{
			if (IsRecoveryTargetCurrent(job.Request))
			{
				await StopBotForAccountCoreAsync(account.Id, stopWatchdog: true);
				job.RetiredOriginalSession = true;
				SetAccountRowStatus(account.Id, GoldStudioRunPolicy.Describe(state));
			}
		}, null, ct);
		job.WaitingForStudioSync = state == GoldStudioRunState.SynchronizationPending;
		return !job.WaitingForStudioSync;
	}

	private Control BuildManualStartManagementControl()
	{
		autoRunOnManualScriptStartCheckBox = new CheckBox
		{
			Name = "AutoRunOnManualScriptStartCheckBox",
			Text = "开脚本时自动勾选“自动”（全局）",
			AutoSize = true,
			Checked = true,
			Margin = new Padding(4, 2, 22, 2)
		};
		uiToolTip.SetToolTip(autoRunOnManualScriptStartCheckBox, "默认开启。已有定时的账号在本地、批量或网页开启脚本时自动进入托管；关闭后不再自动勾选，已有托管状态保持不变。");
		autoRunOnManualScriptStartCheckBox.CheckedChanged += (object? _, EventArgs _) =>
		{
			if (!_loadingSettingsIntoUi && IsHandleCreated && !IsDisposed)
			{
				SaveSettings(ReadSettingsFromUi());
			}
		};
		return autoRunOnManualScriptStartCheckBox;
	}

	private Control BuildWindowLayoutControl()
	{
		studioWindowLayoutCheckBox = new CheckBox
		{
			Name = "AutoArrangeWindowsCheckBox",
			Text = "自动排列窗口",
			AutoSize = true,
			Checked = true,
			Margin = new Padding(4, 2, 22, 2)
		};
		studioWindowLayoutCheckBox.CheckedChanged += (object? _, EventArgs _) =>
		{
			if (!_loadingStudioSettings && !_loadingSettingsIntoUi && IsHandleCreated && !IsDisposed)
			{
				SaveSettings(ReadSettingsFromUi());
				QueueStudioWindowLayout();
			}
		};
		return studioWindowLayoutCheckBox;
	}

	private void LoadStudioSettings(BotSettings settings)
	{
		_loadingStudioSettings = true;
		try
		{
			studioWindowLayoutCheckBox.Checked = settings.ArrangeConcurrentHearthstoneWindows;
		}
		finally
		{
			_loadingStudioSettings = false;
		}
	}

	private async void AutomaticUpdateInstallCheckBox_Click(object? sender, EventArgs e)
	{
		if (!_loadingSettingsIntoUi)
		{
			SaveSettings(ReadSettingsFromUi());
			_nextAutomaticUpdateCheckUtc = DateTime.MinValue;
			AppendLog("自动安装脚本更新已" + (automaticUpdateInstallCheckBox.Checked ? "开启，发现新版即停止脚本并安装" : "关闭") + "。");
			if (_startRuntimeServices)
			{
				await CheckAndInstallAutomaticUpdateAsync();
			}
		}
	}

	private Task CheckAndInstallAutomaticUpdateAsync()
	{
		// 自动安装更新已移除。
		return Task.CompletedTask;
	}

	private void ScheduleAutomaticUpdateRetry(TimeSpan? retryAfter = null)
	{
		_automaticUpdateFailures = AutomaticUpdateRetryState.NextAttempt(_automaticUpdateFailures);
		_nextAutomaticUpdateCheckUtc = DateTime.UtcNow + UpdateRetryPolicy.RetryDelay(_automaticUpdateFailures, retryAfter, 0.0);
	}

	private Task CheckForAppUpdateOnStartupAsync()
	{
		// 自动更新已移除。
		return Task.CompletedTask;
	}

	private Task<bool> EnforceRuntimePolicyIfDueAsync()
	{
		// 强制更新/运行时策略刷新已移除。
		return Task.FromResult(true);
	}

	private void ScheduleRequiredUpdateRetry(string reason, TimeSpan? retryAfter = null)
	{
		_requiredUpdateCheckFailures = AutomaticUpdateRetryState.NextAttempt(_requiredUpdateCheckFailures);
		ScheduleRequiredUpdateCheck(reason, UpdateRetryPolicy.RetryDelay(_requiredUpdateCheckFailures, retryAfter, _forceAllUpdate ? ((double?)null) : new double?(0.0)));
	}

	private void ScheduleRequiredUpdateCheck(string reason, TimeSpan delay)
	{
		if (_shutdownCloseInProgress || IsDisposed || Disposing)
		{
			return;
		}
		_nextRuntimePolicyRefreshUtc = DateTime.UtcNow + delay;
		string text = _nextRuntimePolicyRefreshUtc.ToLocalTime().ToString("HH:mm:ss");
		versionStatusLabel.Text = reason + "，将在 " + text + " 自动尝试…";
		AppendLog($"[{DateTime.Now:HH:mm:ss}] 强制更新：{reason}，将在 {text} 自动尝试。");
		if (_requiredUpdateRetryTimer == null)
		{
			_requiredUpdateRetryTimer = new System.Windows.Forms.Timer();
			_requiredUpdateRetryTimer.Tick += async (object? _, EventArgs _) =>
			{
				if (!(DateTime.UtcNow < _nextRuntimePolicyRefreshUtc))
				{
					_requiredUpdateRetryTimer.Stop();
					await EnforceRuntimePolicyIfDueAsync();
				}
			};
		}
		_requiredUpdateRetryTimer.Stop();
		_requiredUpdateRetryTimer.Interval = Math.Max(1, (int)Math.Ceiling(delay.TotalMilliseconds));
		_requiredUpdateRetryTimer.Start();
	}

	private async Task HandleRequiredUpdateNotificationAsync()
	{
		if (_requiredUpdateVersion == null)
		{
			_requiredUpdateVersion = CurrentApplicationVersion;
			_nextRuntimePolicyRefreshUtc = DateTime.MinValue;
		}
		_schedulerTimer.Stop();
		CancelAllBotSessions();
		StopAllWatchdogs();
		await EnforceRuntimePolicyIfDueAsync();
	}

	private async void CheckForUpdatesButton_Click(object? sender, EventArgs e)
	{
		if (_manualUpdateCheckInProgress || _updateRestartRequested)
		{
			return;
		}
		_manualUpdateCheckInProgress = true;
		checkForUpdatesButton.Enabled = false;
		versionStatusLabel.Text = "正在检查更新…";
		try
		{
			HsAutoUpdateChecker hsAutoUpdateChecker = new HsAutoUpdateChecker(_httpClient, AppContext.BaseDirectory, HsAutoUpdateChecker.GetLocalDataDirectory());
			using CancellationTokenSource checkTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15.0));
			UpdateCheckResult updateCheckResult = await hsAutoUpdateChecker.CheckAsync("win-x64", checkTimeout.Token);
			versionStatusLabel.Text = $"{updateCheckResult.Message}  ·  {DateTime.Now:HH:mm:ss}";
			if (updateCheckResult.UpdateAvailable && updateCheckResult.Manifest != null)
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] 手动更新检查：当前 v{updateCheckResult.CurrentVersion}，发现 v{updateCheckResult.Manifest.Version}。");
				ShowUpdatePrompt(updateCheckResult);
				return;
			}
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 手动更新检查：{updateCheckResult.Message}");
			MessageBox.Show(this, updateCheckResult.Message, "检查更新", MessageBoxButtons.OK, updateCheckResult.Message.Contains("失败", StringComparison.Ordinal) ? MessageBoxIcon.Exclamation : MessageBoxIcon.Asterisk);
		}
		catch (Exception ex)
		{
			versionStatusLabel.Text = "检查更新失败，请稍后重试。";
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 手动更新检查失败: {ex.Message}");
			MessageBox.Show(this, "检查更新失败：" + ex.Message, "检查更新", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
		}
		finally
		{
			_manualUpdateCheckInProgress = false;
			if (!IsDisposed && !Disposing && !_updateRestartRequested)
			{
				checkForUpdatesButton.Enabled = true;
			}
		}
	}

	private void ShowUpdatePrompt(UpdateCheckResult result)
	{
		UpdateManifest updateManifest = result.Manifest ?? throw new InvalidOperationException("Missing update manifest.");
		if (updateManifest.Mandatory || _requiredUpdateVersion != null)
		{
			if (_requiredUpdateVersion == null)
			{
				_requiredUpdateVersion = updateManifest.Version;
			}
			LaunchUpdaterAndExit(updateManifest, required: true);
			return;
		}
		if (LoadSettings().InstallSoftwareUpdatesAutomatically)
		{
			LaunchUpdaterAndExit(updateManifest, required: false, automatic: true);
			return;
		}
		string value = (string.IsNullOrWhiteSpace(updateManifest.ReleaseNotes) ? "本次更新未填写更新说明。" : updateManifest.ReleaseNotes.Trim());
		string value2 = ((updateManifest.PackageSize > 0) ? $"{(double)updateManifest.PackageSize / 1024.0 / 1024.0:0.0} MB" : "未知大小");
		string text = $"检测到 HsAuto 新版本。\r\n\r\n当前版本：v{result.CurrentVersion}\r\n最新版本：v{updateManifest.Version}\r\n更新包：{value2}\r\n\r\n更新说明：\r\n{value}\r\n\r\n点击“是”立即更新；点击“否”忽略此版本；点击“取消”稍后提醒。\r\n更新会自动关闭 HsAuto、所有监控进程和炉石客户端，完成后自动重启 HsAuto。";
		switch (MessageBox.Show(this, text, "发现新版本", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Asterisk, MessageBoxDefaultButton.Button1))
		{
		case DialogResult.No:
			IgnoreVersion(updateManifest.Version);
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 自动更新: 用户已忽略 v{updateManifest.Version}。");
			break;
		default:
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 自动更新: 用户选择稍后提醒。");
			break;
		case DialogResult.Yes:
			LaunchUpdaterAndExit(updateManifest);
			break;
		}
	}

	private void LaunchUpdaterAndExit(UpdateManifest manifest, bool required = false, bool automatic = false)
	{
		if (_updateRestartRequested)
		{
			return;
		}
		required |= manifest.Mandatory || _requiredUpdateVersion != null;
		if (required)
		{
			if (_requiredUpdateVersion == null)
			{
				_requiredUpdateVersion = manifest.Version;
			}
			_schedulerTimer.Stop();
			CancelAllBotSessions();
			StopAllWatchdogs();
		}
		if (!AppUpdateLauncher.TryLaunch(manifest, Environment.ProcessId, out string error, 1, automaticRetry: true, required))
		{
			if (required)
			{
				ScheduleRequiredUpdateRetry("更新器启动失败");
			}
			else if (automatic)
			{
				AppendLog("自动更新器启动失败，将自动重试：" + error);
				ScheduleAutomaticUpdateRetry();
			}
			else
			{
				MessageBox.Show(this, "无法启动自动更新：" + error, "无法启动更新器", MessageBoxButtons.OK, MessageBoxIcon.Hand);
			}
			return;
		}
		_updateRestartRequested = true;
		if (automatic)
		{
			_schedulerTimer.Stop();
			CancelAllBotSessions();
			StopAllWatchdogs();
		}
		_requiredUpdateRetryTimer?.Stop();
		AppendLog($"[{DateTime.Now:HH:mm:ss}] 自动更新: 更新器已启动，控制台即将退出。");
		BeginInvoke(Application.Exit);
	}

	private async Task<string> BeginRemoteSoftwareUpdateAsync()
	{
		if (Volatile.Read(in _battleNetLaunchRunning) != 0)
		{
			throw new InvalidOperationException("设备正在停止脚本并启动 Battle.net，请稍后再更新脚本。");
		}
		if (Interlocked.CompareExchange(ref _remoteUpdateScheduled, 1, 0) != 0)
		{
			return "软件更新已经安排，客户端即将退出。";
		}
		try
		{
			HsAutoUpdateChecker hsAutoUpdateChecker = new HsAutoUpdateChecker(_httpClient, AppContext.BaseDirectory, HsAutoUpdateChecker.GetLocalDataDirectory());
			using CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20.0));
			UpdateCheckResult updateCheckResult = await hsAutoUpdateChecker.CheckAsync("win-x64", timeout.Token);
			if (!updateCheckResult.UpdateAvailable || updateCheckResult.Manifest == null)
			{
				Interlocked.Exchange(ref _remoteUpdateScheduled, 0);
				versionStatusLabel.Text = $"{updateCheckResult.Message}  ·  {DateTime.Now:HH:mm:ss}";
				return updateCheckResult.Message;
			}
			versionStatusLabel.Text = "已收到远程更新命令，即将更新到 v" + updateCheckResult.Manifest.Version;
			AppendLog($"[{DateTime.Now:HH:mm:ss}] 网页远程更新：已发现 v{updateCheckResult.Manifest.Version}，等待命令确认后启动更新器。");
			UpdateManifest manifest = updateCheckResult.Manifest;
			System.Windows.Forms.Timer exitTimer = new System.Windows.Forms.Timer
			{
				Interval = 3000
			};
			exitTimer.Tick += (object? _, EventArgs _) =>
			{
				exitTimer.Stop();
				exitTimer.Dispose();
				LaunchUpdaterAndExit(manifest);
				if (!_updateRestartRequested)
				{
					Interlocked.Exchange(ref _remoteUpdateScheduled, 0);
				}
			};
			exitTimer.Start();
			return "已安排更新到 v" + manifest.Version + "；客户端将在三秒后关闭所有炉石并开始更新。";
		}
		catch
		{
			Interlocked.Exchange(ref _remoteUpdateScheduled, 0);
			throw;
		}
	}

	private bool IsVersionIgnored(string version)
	{
		try
		{
			if (!File.Exists(UpdateStatePath))
			{
				return false;
			}
			return string.Equals(JsonSerializer.Deserialize<UpdateState>(File.ReadAllText(UpdateStatePath), HsAutoUpdateChecker.CreateJsonOptions())?.IgnoredVersion, version, StringComparison.OrdinalIgnoreCase);
		}
		catch
		{
			return false;
		}
	}

	private void IgnoreVersion(string version)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(UpdateStatePath));
		UpdateState value = new UpdateState
		{
			IgnoredVersion = version,
			IgnoredAtUtc = DateTimeOffset.UtcNow
		};
		File.WriteAllText(UpdateStatePath, JsonSerializer.Serialize(value, HsAutoUpdateChecker.CreateJsonOptions()));
	}

	private bool HasPendingAccountRecovery(string accountId)
	{
		return _recoveryJobs.ContainsKey(accountId);
	}

	private void CancelAccountRecovery(string accountId)
	{
		if (_recoveryJobs.Remove(accountId, out AccountRecoveryJob value))
		{
			value.Cancellation.Cancel();
		}
	}

	private void ReconcileAccountClientHealth()
	{
		if (DateTime.UtcNow < _nextClientHealthCheckUtc || _hearthstoneUpdatePaused || _shutdownCloseInProgress || Volatile.Read(in _loggingModeSwitchInProgress) != 0)
		{
			return;
		}
		_nextClientHealthCheckUtc = DateTime.UtcNow.AddSeconds(5.0);
		BotAccountSession[] array;
		lock (_botSessionsLock)
		{
			array = _botSessions.Values.ToArray();
		}
		BotAccountSession[] array2 = array;
		foreach (BotAccountSession botAccountSession in array2)
		{
			Task task = botAccountSession.Task;
			if (task == null || task.IsCompleted || botAccountSession.Cancellation.IsCancellationRequested || HasPendingAccountRecovery(botAccountSession.AccountId))
			{
				continue;
			}
			botAccountSession.ClientExited = !botAccountSession.Client.IsRunning();
			if (botAccountSession.ClientExited)
			{
				_connectedClientAccountIds.Remove(botAccountSession.AccountId);
				((ICollection<KeyValuePair<string, int>>)_managedProcessIds).Remove(new KeyValuePair<string, int>(botAccountSession.AccountId, botAccountSession.Client.ProcessId));
				RecoverAccountAsync(CreateAccountRecoveryRequest(botAccountSession, "受管炉石进程已退出"));
				continue;
			}
			if (!botAccountSession.WatchdogRestartPending)
			{
				Process watchdogProcess = botAccountSession.WatchdogProcess;
				if (watchdogProcess == null || !watchdogProcess.HasExited)
				{
					continue;
				}
			}
			try
			{
				LoginCredential loginCredential = LoginCredentialStore.LoadById(botAccountSession.AccountId);
				if (loginCredential != null)
				{
					StartWatchdog(loginCredential, LoadSettings(), botAccountSession);
				}
			}
			catch (Exception ex)
			{
				botAccountSession.WatchdogRestartPending = true;
				AppendLog($"[{DateTime.Now:HH:mm:ss}] {EmailLoginInput.GetLogAccountLabel(botAccountSession.AccountName)} 的监控进程暂未启动，将重试：{ex.Message}");
			}
		}
		Interlocked.Exchange(ref _runtimeDisplayDirty, 1);
	}

	private void StartRecoveryServer()
	{
		_recoveryServerTask = Task.Run(() => RecoveryServerLoopAsync(_recoveryCancellation.Token));
	}

	private async Task RecoveryServerLoopAsync(CancellationToken cancellationToken)
	{
		while (!cancellationToken.IsCancellationRequested)
		{
			NamedPipeServerStream pipe = null;
			try
			{
				pipe = new NamedPipeServerStream(RecoveryPipeName, PipeDirection.InOut, -1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
				await pipe.WaitForConnectionAsync(cancellationToken);
				HandleRecoveryConnectionAsync(pipe, cancellationToken);
				pipe = null;
			}
			catch (OperationCanceledException)
			{
				break;
			}
			catch
			{
				await Task.Delay(500, cancellationToken);
			}
			finally
			{
				pipe?.Dispose();
			}
		}
	}

	private async Task HandleRecoveryConnectionAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
	{
		using (pipe)
		{
			_ = 5;
			try
			{
				using StreamReader reader = new StreamReader(pipe, null, detectEncodingFromByteOrderMarks: true, -1, leaveOpen: true);
				using StreamWriter writer = new StreamWriter(pipe, null, -1, leaveOpen: true)
				{
					AutoFlush = true
				};
				if (!AccountRecoveryRequest.TryParse(await reader.ReadLineAsync(cancellationToken), out AccountRecoveryRequest request))
				{
					await writer.WriteLineAsync("failed");
					return;
				}
				Task<bool> recoveryTask = RequestRecoveryOnUiAsync(request);
				while (!recoveryTask.IsCompleted && await Task.WhenAny(recoveryTask, Task.Delay(TimeSpan.FromSeconds(10.0), cancellationToken)) != recoveryTask)
				{
					await writer.WriteLineAsync("working");
				}
				await writer.WriteLineAsync((await recoveryTask) ? "ok" : "failed");
			}
			catch (OperationCanceledException)
			{
			}
			catch
			{
			}
		}
	}

	private AccountRecoveryRequest CreateAccountRecoveryRequest(BotAccountSession session, string reason)
	{
		return new AccountRecoveryRequest(new AccountRecoveryTarget(session.AccountId, session.SessionId, session.Client.ProcessId)
		{
			ProcessStartedAtUtcTicks = session.Client.StartedAtUtcTicks
		}, reason);
	}

	private bool IsRecoveryTargetCurrent(AccountRecoveryRequest request)
	{
		if (TryGetBotSession(request.Target.AccountId, out BotAccountSession session))
		{
			if (!session.Cancellation.IsCancellationRequested && request.Matches(session.AccountId, session.SessionId, session.Client.ProcessId) && request.Target.ProcessStartedAtUtcTicks == session.Client.StartedAtUtcTicks)
			{
				if (_managedProcessIds.GetValueOrDefault(session.AccountId) != 0)
				{
					return _managedProcessIds.GetValueOrDefault(session.AccountId) == session.Client.ProcessId;
				}
				return true;
			}
			return false;
		}
		if (_recoveryJobs.TryGetValue(request.Target.AccountId, out AccountRecoveryJob value) && value.Request.Target == request.Target && value.RetiredOriginalSession && !value.Cancellation.IsCancellationRequested)
		{
			if (_managedProcessIds.GetValueOrDefault(request.Target.AccountId) != 0)
			{
				return _managedProcessIds.GetValueOrDefault(request.Target.AccountId) == value.Client.ProcessId;
			}
			return true;
		}
		return false;
	}

	private Task<bool> RequestRecoveryOnUiAsync(AccountRecoveryRequest request, BotAccountSession? requestingSession = null)
	{
		TaskCompletionSource<bool> completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		RunOnUi(async () =>
		{
			try
			{
				TaskCompletionSource<bool> taskCompletionSource = completion;
				taskCompletionSource.TrySetResult(!_shutdownCloseInProgress
					&& (requestingSession == null || !requestingSession.Cancellation.IsCancellationRequested)
					&& await RecoverAccountAsync(request));
			}
			catch
			{
				completion.TrySetResult(result: false);
			}
		});
		return completion.Task;
	}

	private Task<bool> RecoverAccountAsync(AccountRecoveryRequest request)
	{
		if (!request.IsValid)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] [自动恢复] 恢复目标缺少账号、会话或客户端 PID，已拒绝无效请求。");
			return Task.FromResult(result: false);
		}
		if (_recoveryJobs.TryGetValue(request.Target.AccountId, out AccountRecoveryJob value))
		{
			if (!(value.Request.Target == request.Target))
			{
				return Task.FromResult(result: true);
			}
			return value.Completion.Task;
		}
		if (!IsRecoveryTargetCurrent(request))
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] [Watchdog] 已忽略旧会话或旧客户端 PID={request.Target.HearthstoneProcessId} 的恢复请求。");
			return Task.FromResult(result: true);
		}
		AccountRecoveryJob accountRecoveryJob = new AccountRecoveryJob(request, _recoveryCancellation.Token);
		_recoveryJobs.Add(request.Target.AccountId, accountRecoveryJob);
		RunAccountRecoveryJobAsync(accountRecoveryJob);
		return accountRecoveryJob.Completion.Task;
	}

	private async Task RunAccountRecoveryJobAsync(AccountRecoveryJob job)
	{
		AccountRecoveryRequest request = job.Request;
		try
		{
			bool result = await _recoveryRequests.RunAsync(request, _hearthstoneUpdateGate, () => !job.Cancellation.IsCancellationRequested && IsRecoveryTargetCurrent(request), async (CancellationToken token) =>
			{
				job.Status = "正在恢复客户端和脚本";
				job.WaitingForStudioSync = false;
				LoadGameUpdateJournal();
				LoginCredential account = LoginCredentialStore.LoadById(request.Target.AccountId);
				if (account != null)
				{
					job.AccountName = account.Account;
				}
				if (account == null || !account.HasToken || GameAccountRestrictionClassifier.IsRestrictedState(account.GameAccountRestrictionState) || (account.AutoRunEnabled && !HasOneGameStopRequest(account.Id) && !IsAccountWithinSchedule(account, DateTime.Now.TimeOfDay) && GoldStudioMayCloseClient(account)))
				{
					AppendLog($"[{DateTime.Now:HH:mm:ss}] [自动恢复] 账号已删除、登录失效、受限或已到停止时段，结束恢复。");
					await _accountOperations.RunAsync(request.Target.AccountId, async (CancellationToken _) =>
					{
						if (IsRecoveryTargetCurrent(request))
						{
							await StopBotForAccountCoreAsync(request.Target.AccountId, stopWatchdog: true);
							if (account != null && GoldStudioMayCloseClient(account))
							{
								await StopClientForRecoveryIdentityAsync(account, job.Client);
							}
						}
					}, null, token);
					return true;
				}
				try
				{
					EnsureGoldStudioRecoveryReady(account);
					if (!(await EnsureGameUpdatedAsync(account, new GameUpdateTarget(account.Id, StartBot: true))))
					{
						return false;
					}
					if (!IsRecoveryTargetCurrent(request))
					{
						return true;
					}
					token.ThrowIfCancellationRequested();
					return await RecoverAccountCoreAsync(job);
				}
				catch (GoldStudioPreparationPausedException ex3)
				{
					return await PauseGoldStudioRecoveryAsync(job, account, ex3.State, token);
				}
				catch (Exception ex4) when (!(ex4 is OperationCanceledException))
				{
					AppendLog($"[{DateTime.Now:HH:mm:ss}] [自动恢复] {GetLogAccount(account)} 本次尝试失败：{ex4.Message}");
					return false;
				}
			}, () =>
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] [Watchdog] 同一账号会话的重复恢复请求已合并，不再二次重启。");
			}, () =>
			{
				AppendLog($"[{DateTime.Now:HH:mm:ss}] [Watchdog] 已忽略旧会话或旧客户端 PID={request.Target.HearthstoneProcessId} 的恢复请求。");
			}, job.Cancellation.Token, (int attempt) => TimeSpan.FromSeconds(job.WaitingForStudioSync ? 10 : Math.Min(60, 10 * Math.Min(attempt, 6))), (int attempt, TimeSpan delay) =>
			{
				job.Status = (job.WaitingForStudioSync ? "等待工作室同步恢复" : $"第 {attempt} 次恢复未成功，等待重试");
				AppendLog($"[{DateTime.Now:HH:mm:ss}] [自动恢复] {EmailLoginInput.GetLogAccountLabel(job.AccountName)} {job.Status}；{delay.TotalSeconds:0} 秒后重新排队，保留本账号运行任务，其他账号可继续恢复。");
				RefreshAccountRuntimeDisplay();
			});
			job.Completion.TrySetResult(result);
		}
		catch (OperationCanceledException) when (job.Cancellation.IsCancellationRequested)
		{
			job.Completion.TrySetResult(result: true);
		}
		catch (Exception ex2)
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] [自动恢复] 任务异常：{ex2.Message}");
			job.Completion.TrySetResult(result: false);
		}
		finally
		{
			if (_recoveryJobs.TryGetValue(request.Target.AccountId, out AccountRecoveryJob value) && value == job)
			{
				_recoveryJobs.Remove(request.Target.AccountId);
			}
			job.Cancellation.Dispose();
			RefreshAccountRuntimeDisplay();
		}
	}

	private async Task<bool> RecoverAccountCoreAsync(AccountRecoveryJob job)
	{
		AccountRecoveryRequest request = job.Request;
		LoginCredential account = LoginCredentialStore.LoadById(request.Target.AccountId);
		if (account == null)
		{
			return false;
		}
		AppendLog($"[{DateTime.Now:HH:mm:ss}] [Watchdog] 检测到异常: {request.Reason}");
		LoginCredentialStore.SelectAccount(account.Id);
		RefreshAccountUi(account.Id);
		bool usesNeteaseBoxStrategy = TryGetBotSession(account.Id, out BotAccountSession session) && session.UsesNeteaseBoxStrategy;
		usesNeteaseBoxStrategy |= UsesNeteaseBoxInOriginalAccountMode(account, LoginCredentialStore.GetActiveSchedulePeriod(account, DateTime.Now.TimeOfDay));
		switch (await _accountRecoveryWorkflow.RunAsync(account.Id, new AccountRecoveryOperations(async (CancellationToken token) =>
		{
			EnsureGoldStudioRecoveryReady(account);
			StopWatchdog(account.Id);
			if (usesNeteaseBoxStrategy)
			{
				await NeteaseBoxRecommendationSource.StopAllBoxProcessesAsync(token);
			}
			await StopBotForAccountCoreAsync(account.Id, stopWatchdog: true);
			job.RetiredOriginalSession = true;
		}, async (CancellationToken _) =>
		{
			EnsureGoldStudioRecoveryReady(account);
			await StopClientForRecoveryIdentityAsync(account, job.Client);
		}, async (CancellationToken token) =>
		{
			await Task.Delay(1200, token);
		}, async (CancellationToken token) =>
		{
			EnsureGoldStudioRecoveryReady(account);
			try
			{
				return await EnsureClientForAccountAsync(account, token, stopUnauthenticatedClientOnFailure: true);
			}
			finally
			{
				int valueOrDefault = _managedProcessIds.GetValueOrDefault(account.Id);
				if (valueOrDefault > 0)
				{
					job.Client = ManagedClientIdentity.Capture(valueOrDefault);
				}
			}
		}, async (CancellationToken token) =>
		{
			token.ThrowIfCancellationRequested();
			bool started = false;
			bool result;
			try
			{
				started = await StartBotForAccountWithTrafficCaptureContextAsync(account, preserveConstructedBoxRecoveryState: true, newcomerEligibilityChecked: false, null, trafficCaptureContextAlreadyActive: false, token);
				token.ThrowIfCancellationRequested();
				result = started;
			}
			finally
			{
				if (!started || token.IsCancellationRequested)
				{
					await StopBotForAccountCoreAsync(account.Id, stopWatchdog: true);
				}
				if (token.IsCancellationRequested && GoldStudioMayCloseClient(account))
				{
					await StopClientForRecoveryIdentityAsync(account, job.Client);
				}
			}
			return result;
		}), () =>
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] [Watchdog] 另一账号正在恢复，{GetLogAccount(account)} 已进入恢复队列。");
		}, () =>
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] [Watchdog] {GetLogAccount(account)} 正在执行启动或停止任务，恢复操作等待其完成。");
		}, () =>
		{
			AppendLog($"[{DateTime.Now:HH:mm:ss}] [Watchdog] {GetLogAccount(account)} 的重复恢复请求已合并，不再二次重启。");
		}, job.Cancellation.Token, () => !job.Cancellation.IsCancellationRequested && IsRecoveryTargetCurrent(request)))
		{
		case AccountRecoveryOutcome.Superseded:
			AppendLog($"[{DateTime.Now:HH:mm:ss}] [Watchdog] {GetLogAccount(account)} 会话已变化，取消过期恢复请求。");
			return true;
		case AccountRecoveryOutcome.ClientStartFailed:
			AppendLog($"[{DateTime.Now:HH:mm:ss}] [Watchdog] {GetLogAccount(account)} 客户端尚未恢复，等待下一次重试。");
			return false;
		case AccountRecoveryOutcome.BotStartFailed:
			AppendLog($"[{DateTime.Now:HH:mm:ss}] [Watchdog] {GetLogAccount(account)} 客户端已启动，脚本尚未恢复，等待下一次重试。");
			return false;
		default:
			AppendLog($"[{DateTime.Now:HH:mm:ss}] [Watchdog] {GetLogAccount(account)} 客户端、脚本和监控进程均已恢复。");
			return true;
		}
	}

	private void TryRequestImmediateClientRecovery(string accountId, BotAccountSession session, string status)
	{
		if (session.Snapshot.ConnectionState == ClientConnectionState.Disconnected || ClientRecoveryPolicy.IsDelayedClientDisconnectStatus(status))
		{
			int generation;
			if (!session.ClientDisconnectAutoRecoveryEnabled)
			{
				session.DelayedRecovery.Cancel();
			}
			else if (session.DelayedRecovery.TrySchedule(out generation))
			{
				TimeSpan recoveryDelay = TimeSpan.FromSeconds(session.ClientDisconnectRecoveryDelaySeconds);
				AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [自动恢复] {EmailLoginInput.GetLogAccountLabel(session.AccountName)} 已确认客户端离线；若离线持续 {recoveryDelay.TotalSeconds:0} 秒，将重启客户端和脚本。");
				CompleteDelayedClientRecoveryAsync(accountId, session, status, generation, recoveryDelay);
			}
		}
		else
		{
			if (session.Snapshot.ConnectionState == ClientConnectionState.Connected)
			{
				session.DelayedRecovery.Cancel();
			}
			if (session.ImmediateRecovery.TryRequest(status))
			{
				AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [自动恢复] {EmailLoginInput.GetLogAccountLabel(session.AccountName)} 触发恢复：{status}。立即重启客户端和脚本。");
				CompleteImmediateClientRecoveryAsync(accountId, session, status);
			}
		}
	}

	private async Task CompleteDelayedClientRecoveryAsync(string accountId, BotAccountSession requestingSession, string status, int generation, TimeSpan recoveryDelay)
	{
		try
		{
			await Task.Delay(recoveryDelay, requestingSession.Cancellation.Token);
		}
		catch (OperationCanceledException)
		{
			return;
		}
		if (!requestingSession.DelayedRecovery.IsCurrent(generation) || !TryGetBotSession(accountId, out BotAccountSession session) || session != requestingSession)
		{
			requestingSession.DelayedRecovery.Cancel();
			return;
		}
		AppendLogThreadSafe($"[{DateTime.Now:HH:mm:ss}] [自动恢复] {EmailLoginInput.GetLogAccountLabel(requestingSession.AccountName)} 已持续离线 {recoveryDelay.TotalSeconds:0} 秒，" + "正在重启客户端和脚本。");
		bool recovered = false;
		try
		{
			recovered = await RequestRecoveryOnUiAsync(CreateAccountRecoveryRequest(requestingSession, $"账号客户端持续离线 {recoveryDelay.TotalSeconds:0} 秒: {status}"));
		}
		catch
		{
		}
		if (!recovered && TryGetBotSession(accountId, out session) && session == requestingSession)
		{
			requestingSession.DelayedRecovery.Cancel();
		}
	}

	private async Task CompleteImmediateClientRecoveryAsync(string accountId, BotAccountSession requestingSession, string status)
	{
		bool recovered = false;
		try
		{
			recovered = await RequestRecoveryOnUiAsync(CreateAccountRecoveryRequest(requestingSession, "账号脚本请求自动恢复: " + status), requestingSession);
		}
		catch
		{
		}
		if (!recovered && TryGetBotSession(accountId, out BotAccountSession session) && session == requestingSession)
		{
			requestingSession.ImmediateRecovery.Reset();
		}
	}

	private async Task RecoverAfterControllerRestartAsync(string accountId)
	{
		LoginCredential loginCredential = LoginCredentialStore.LoadById(accountId);
		if (loginCredential != null)
		{
			LoginCredentialStore.SelectAccount(loginCredential.Id);
			RefreshAccountUi(loginCredential.Id);
			AppendLog($"[{DateTime.Now:HH:mm:ss}] [Watchdog] 控制器已重新启动，继续恢复 {GetLogAccount(loginCredential)}。");
			await StartSelectedAccountAsync(startBot: true, "监控进程恢复");
		}
	}

	private void StartWatchdog(LoginCredential account, BotSettings settings, BotAccountSession session)
	{
		StopWatchdog(account.Id, deleteHeartbeat: true);
		if (!settings.EnableWatchdog)
			return;
		WriteInitialHeartbeat(account, session);
		var start = new ProcessStartInfo(RuntimeImageLauncher.CanonicalExecutablePath)
		{
			UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
			WorkingDirectory = AppContext.BaseDirectory,
			ArgumentList = { "--watchdog", account.Id, session.SessionId, Environment.ProcessId.ToString(),
				settings.WatchdogHeartbeatTimeoutSeconds.ToString(), settings.WatchdogRepeatedLoopLimit.ToString() }
		};
		session.WatchdogProcess = Process.Start(start) ?? throw new InvalidOperationException("独立监控进程启动失败");
		AppendLog($"[Watchdog] {GetLogAccount(account)} 独立监控已启动 PID={session.WatchdogProcess.Id}。");
	}

	private void StopWatchdog(string accountId, bool deleteHeartbeat = true)
	{
		TryGetBotSession(accountId, out BotAccountSession session);
		if (session != null)
		{
			Interlocked.Increment(ref session.HeartbeatWriteGeneration);
		}
		try
		{
			Process process = session?.WatchdogProcess;
			if (process != null && !process.HasExited)
			{
				process.Kill();
				process.WaitForExit(3000);
			}
		}
		catch (InvalidOperationException ex)
		{
			AppendLogThreadSafe($"[Watchdog] 监控进程已退出：{ex.Message}");
		}
		finally
		{
			session?.WatchdogProcess?.Dispose();
			if (session != null)
			{
				session.WatchdogProcess = null;
				session.WatchdogRestartPending = false;
			}
		}
		if (!deleteHeartbeat)
		{
			return;
		}
		if (session == null)
		{
			WatchdogHeartbeatStore.Delete(accountId);
			return;
		}
		lock (session.HeartbeatWriteLock)
		{
			WatchdogHeartbeatStore.Delete(accountId);
		}
	}

	private void StopAllWatchdogs()
	{
		string[] array;
		lock (_botSessionsLock)
		{
			array = _botSessions.Keys.ToArray();
		}
		string[] array2 = array;
		foreach (string accountId in array2)
		{
			StopWatchdog(accountId);
		}
	}

	private void WriteInitialHeartbeat(LoginCredential account, BotAccountSession session)
	{
		Interlocked.Increment(ref session.HeartbeatWriteGeneration);
		lock (session.HeartbeatLock)
		{
			session.LastProgressKey = "";
			session.RepeatedProgressCount = 0;
			session.LastHeartbeatProgressKey = "";
			session.LastHeartbeatMonitorRepeatedProgress = false;
			session.LastHeartbeatRepeatedProgressCount = 0;
			session.LastHeartbeatWriteUtc = DateTime.UtcNow;
			WatchdogHeartbeat heartbeat = new WatchdogHeartbeat
			{
				AccountId = account.Id,
				AccountName = account.Account,
				SessionId = session.SessionId,
				AppProcessId = Environment.ProcessId,
				HearthstoneProcessId = session.Client.ProcessId,
				ProcessStartedAtUtcTicks = session.Client.StartedAtUtcTicks,
				BotRunning = true,
				UpdatedAtUtc = DateTime.UtcNow,
				Status = "脚本启动中"
			};
			lock (session.HeartbeatWriteLock)
			{
				WatchdogHeartbeatStore.Write(heartbeat);
			}
		}
	}

	private void UpdateWatchdogHeartbeat(string accountId, BotRunSnapshot snapshot)
	{
		if (!TryGetBotSession(accountId, out BotAccountSession session))
		{
			return;
		}
		try
		{
			Process watchdogProcess = session.WatchdogProcess;
			if (watchdogProcess == null || watchdogProcess.HasExited)
			{
				return;
			}
		}
		catch
		{
			return;
		}
		bool flag = ShouldMonitorRepeatedProgress(snapshot);
		string text = (flag ? BuildProgressKey(snapshot) : BuildHealthyProgressKey(snapshot));
		WatchdogHeartbeat heartbeat = null;
		lock (session.HeartbeatLock)
		{
			bool lastHeartbeatMonitorRepeatedProgress = session.LastHeartbeatMonitorRepeatedProgress;
			int lastHeartbeatRepeatedProgressCount = session.LastHeartbeatRepeatedProgressCount;
			if (!flag)
			{
				session.LastProgressKey = text;
				session.RepeatedProgressCount = 0;
			}
			else if (string.Equals(session.LastProgressKey, text, StringComparison.Ordinal))
			{
				session.RepeatedProgressCount++;
			}
			else
			{
				session.LastProgressKey = text;
				session.RepeatedProgressCount = 0;
			}
			DateTime utcNow = DateTime.UtcNow;
			if (string.Equals(session.LastHeartbeatProgressKey, text, StringComparison.Ordinal) && lastHeartbeatMonitorRepeatedProgress == flag && (flag || lastHeartbeatRepeatedProgressCount == 0) && !(utcNow - session.LastHeartbeatWriteUtc >= TimeSpan.FromSeconds(5.0)))
			{
				return;
			}
			session.LastHeartbeatProgressKey = text;
			session.LastHeartbeatMonitorRepeatedProgress = flag;
			session.LastHeartbeatRepeatedProgressCount = session.RepeatedProgressCount;
			session.LastHeartbeatWriteUtc = utcNow;
			heartbeat = new WatchdogHeartbeat
			{
				AccountId = session.AccountId,
				AccountName = session.AccountName,
				SessionId = session.SessionId,
				AppProcessId = Environment.ProcessId,
				HearthstoneProcessId = session.Client.ProcessId,
				ProcessStartedAtUtcTicks = session.Client.StartedAtUtcTicks,
				BotRunning = true,
				UpdatedAtUtc = utcNow,
				Status = snapshot.Status,
				ProgressKey = text,
				RepeatedProgressCount = session.RepeatedProgressCount,
				MonitorRepeatedProgress = flag
			};
		}
		QueueWatchdogHeartbeatWrite(session, heartbeat);
	}

	private static string BuildHealthyProgressKey(BotRunSnapshot snapshot)
	{
		BattlegroundsGameState lastState = snapshot.LastState;
		if (!(lastState == null))
		{
			return $"healthy:{lastState.MatchId}:{lastState.Phase}";
		}
		return "healthy";
	}

	private static void QueueWatchdogHeartbeatWrite(BotAccountSession session, WatchdogHeartbeat heartbeat)
	{
		int generation = Volatile.Read(in session.HeartbeatWriteGeneration);
		Task.Run(() =>
		{
			lock (session.HeartbeatWriteLock)
			{
				if (generation != Volatile.Read(in session.HeartbeatWriteGeneration))
				{
					return;
				}
				try
				{
					WatchdogHeartbeatStore.Write(heartbeat);
				}
				catch
				{
				}
			}
		});
	}

	private static bool ShouldMonitorRepeatedProgress(BotRunSnapshot snapshot)
	{
		BattlegroundsGameState lastState = snapshot.LastState;
		if (snapshot.ConnectionState == ClientConnectionState.Disconnected || ClientRecoveryPolicy.IsDelayedClientDisconnectStatus(snapshot.Status))
		{
			return false;
		}
		if (ShouldRecoverImmediately(snapshot.Status))
		{
			return true;
		}
		if ((object)lastState != null && lastState.Phase == BattlegroundsPhase.GameOver && snapshot.Status.Contains("等待关闭结算界面", StringComparison.Ordinal))
		{
			return true;
		}
		if (IsGameplayOrSettlementState(lastState))
		{
			return false;
		}
		if (IsBlockingNavigationStatus(snapshot.Status) && !IsGameplayOrSettlementState(lastState))
		{
			return true;
		}
		return false;
	}

	private static bool IsGameplayOrSettlementState(BattlegroundsGameState? state)
	{
		bool flag = (object)state != null;
		if (flag)
		{
			BattlegroundsPhase phase = state.Phase;
			bool flag2 = (uint)(phase - 1) <= 3u;
			flag = flag2;
		}
		return flag;
	}

	private static string BuildProgressKey(BotRunSnapshot snapshot)
	{
		BattlegroundsGameState lastState = snapshot.LastState;
		string s;
		if (IsBlockingNavigationStatus(snapshot.Status))
		{
			s = snapshot.Status;
		}
		else
		{
			s = ((lastState == null) ? snapshot.Status : JsonSerializer.Serialize(new
			{
				Status = snapshot.Status,
				MatchId = lastState.MatchId,
				Turn = lastState.Turn,
				Phase = lastState.Phase,
				Gold = lastState.Gold,
				TavernTier = lastState.TavernTier,
				IsShopFrozen = lastState.IsShopFrozen,
				Shop = lastState.Shop.Select(EntityKey),
				Hand = lastState.Hand.Select(EntityKey),
				Board = lastState.Board.Select(EntityKey),
				Discover = lastState.DiscoverOptions.Select(EntityKey),
				Decision = snapshot.LastDecision?.Summary
			}));
		}
		return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
	}

	private static bool IsBlockingNavigationStatus(string status)
	{
		if (!status.Contains("等待网络重连", StringComparison.Ordinal) && !status.Contains("客户端离线", StringComparison.Ordinal) && !status.Contains("等待进入酒馆战棋", StringComparison.Ordinal) && !status.Contains("等待进入传统对战", StringComparison.Ordinal) && !status.Contains("传统对战匹配中", StringComparison.Ordinal) && !status.Contains("等待返回主界面", StringComparison.Ordinal) && !status.Contains("等待关闭结算界面", StringComparison.Ordinal) && !status.Contains("等待关闭任务弹层", StringComparison.Ordinal))
		{
			return status.Contains("等待关闭任务提示", StringComparison.Ordinal);
		}
		return true;
	}

	private static bool ShouldRecoverImmediately(string status)
	{
		return ImmediateRecoveryRequestGate.IsImmediateRecoveryStatus(status);
	}

	private static string EntityKey(BattlegroundsEntity entity)
	{
		return $"{entity.EntityId}:{entity.CardId}:{entity.Attack}:{entity.Health}:{entity.Zone}";
	}

	private void CheckStudioWindowMembership()
	{
		string text = string.Join(";", from p in _managedProcessIds
			orderby p.Key
			select $"{p.Key}:{p.Value}");
		if (!(text == _studioWindowMembership))
		{
			_studioWindowMembership = text;
			QueueStudioWindowLayout();
		}
	}

	private void QueueStudioWindowLayout(bool forceMinimum = false)
	{
		if (IsDisposed || Disposing || !IsHandleCreated)
		{
			return;
		}
		RunOnUi(() =>
		{
			int revision = ++_studioLayoutRevision;
			_studioManualLayoutPending |= forceMinimum;
			if (_studioManualLayoutPending)
			{
				MinimizeAndArrangeAllHearthstoneWindowsAsync(revision);
			}
			else if (studioWindowLayoutCheckBox.Checked)
			{
				ArrangeStudioWindowsWhenReadyAsync(revision);
			}
		});
	}

	private async Task MinimizeAndArrangeAllHearthstoneWindowsAsync(int revision)
	{
		try
		{
			List<int> order = (from id in (from DataGridViewRow row in accountGridView.Rows
					select row.Cells["Id"].Value?.ToString()).OfType<string>().Where(_managedProcessIds.ContainsKey)
				select _managedProcessIds[id]).Distinct().ToList();
			List<LayoutWindow> windows = new List<LayoutWindow>();
			Process[] processesByName = Process.GetProcessesByName("Hearthstone");
			int outerWidth;
			for (outerWidth = 0; outerWidth < processesByName.Length; outerWidth++)
			{
				Process process = processesByName[outerWidth];
				using (process)
				{
					try
					{
						LayoutWindow layoutWindow = new LayoutWindow(process.Id, process.StartTime.ToUniversalTime().Ticks, process.MainWindowHandle);
						if (IsLayoutWindowCurrent(layoutWindow))
						{
							windows.Add(layoutWindow);
						}
					}
					catch (Exception ex) when ((ex is InvalidOperationException || ex is Win32Exception) ? true : false)
					{
					}
				}
			}
			windows = windows.OrderBy((LayoutWindow layoutWindow2) =>
			{
				int num4 = order.IndexOf(layoutWindow2.ProcessId);
				return (num4 < 0) ? int.MaxValue : num4;
			}).ThenBy((LayoutWindow layoutWindow2) => layoutWindow2.StartedAt).ToList();
			if (windows.Count == 0)
			{
				AppendLog("没有可整理的炉石窗口。");
				return;
			}
			int attempt = 0;
			while (attempt < 12)
			{
				if (IsDisposed || Disposing || revision != _studioLayoutRevision)
				{
					return;
				}
				bool flag = false;
				foreach (LayoutWindow item in windows)
				{
					if (IsLayoutWindowCurrent(item))
					{
						int clientWidth;
						int clientHeight;
						int outerWidth2;
						int outerHeight;
						if (IsIconic(item.Handle) || IsZoomed(item.Handle))
						{
							ShowWindowAsync(item.Handle, 4);
							flag = true;
						}
						else if (TryGetWindowSizes(item.Handle, out clientWidth, out clientHeight, out outerWidth2, out outerHeight) && (clientWidth != 144 || clientHeight != 108))
						{
							SetWindowPos(item.Handle, IntPtr.Zero, 0, 0, 144 + Math.Max(0, outerWidth2 - clientWidth), 108 + Math.Max(0, outerHeight - clientHeight), 16406u);
							flag = true;
						}
					}
				}
				if (!flag)
				{
					break;
				}
				await Task.Delay(250);
				outerWidth = attempt++;
			}
			if (IsDisposed || Disposing || revision != _studioLayoutRevision)
			{
				return;
			}
			(LayoutWindow, Size)[] array = (from item in windows.Where(IsLayoutWindowCurrent)
				where !IsIconic(item.Handle) && !IsZoomed(item.Handle)
				select (Window: item, Size: GetWindowRect(item.Handle, out var rect) ? new Size(rect.Right - rect.Left, rect.Bottom - rect.Top) : Size.Empty) into item
				where !item.Size.IsEmpty
				select item).ToArray();
			if (array.Length == 0)
			{
				return;
			}
			Screen primary = Screen.FromHandle(Handle);
			Rectangle[] workAreas = (from s in new Screen[1] { primary }.Concat(from s in Screen.AllScreens
					where s.DeviceName != primary.DeviceName
					orderby s.Bounds.Right descending, s.Bounds.Top
					select s)
				select s.WorkingArea).ToArray();
			IReadOnlyList<Rectangle> readOnlyList = ConcurrentWindowLayout.Create(array.Length, new Size(array.Max(((LayoutWindow Window, Size Size) item) => item.Size.Width), array.Max(((LayoutWindow Window, Size Size) item) => item.Size.Height)), workAreas);
			int num = 0;
			int num2 = 0;
			for (int num3 = 0; num3 < Math.Min(array.Length, readOnlyList.Count); num3++)
			{
				var (window, size) = array[num3];
				if (IsLayoutWindowCurrent(window))
				{
					Rectangle rectangle = readOnlyList[num3];
					if (SetWindowPos(window.Handle, IntPtr.Zero, rectangle.Right - size.Width, rectangle.Top, 0, 0, 16405u))
					{
						num++;
					}
					if (TryGetWindowSizes(window.Handle, out var clientWidth2, out var clientHeight2, out outerWidth, out var _) && clientWidth2 == 144 && clientHeight2 == 108)
					{
						num2++;
					}
				}
			}
			AppendLog($"已整理 {num} 个炉石窗口，其中 {num2} 个客户区已恢复到最小尺寸 144×108（从上到下、从右到左）。" + ((num2 < array.Length) ? "部分客户端限制了缩小尺寸，已按其实际尺寸排列。" : ""));
		}
		catch (Exception ex2)
		{
			AppendLogThreadSafe("炉石窗口整理失败：" + ex2.Message);
		}
		finally
		{
			if (revision == _studioLayoutRevision)
			{
				_studioManualLayoutPending = false;
			}
		}
	}

	private static bool IsLayoutWindowCurrent(LayoutWindow window)
	{
		if (window.Handle == IntPtr.Zero || !IsWindow(window.Handle))
		{
			return false;
		}
		GetWindowThreadProcessId(window.Handle, out var processId);
		if (processId != window.ProcessId)
		{
			return false;
		}
		try
		{
			using Process process = Process.GetProcessById(window.ProcessId);
			return !process.HasExited && process.ProcessName.Equals("Hearthstone", StringComparison.OrdinalIgnoreCase) && process.StartTime.ToUniversalTime().Ticks == window.StartedAt && process.MainWindowHandle == window.Handle;
		}
		catch (Exception ex) when ((ex is ArgumentException || ex is InvalidOperationException || ex is Win32Exception) ? true : false)
		{
			return false;
		}
	}

	private async Task ArrangeStudioWindowsWhenReadyAsync(int revision)
	{
		_ = 1;
		try
		{
			await Task.Delay(750);
			for (int attempt = 0; attempt < 60; attempt++)
			{
				if (IsDisposed || Disposing || revision != _studioLayoutRevision || !studioWindowLayoutCheckBox.Checked)
				{
					break;
				}
				string[] source = (from DataGridViewRow r in accountGridView.Rows
					select r.Cells["Id"].Value?.ToString()).OfType<string>().Concat(_managedProcessIds.Keys.OrderBy((string id) => id)).Distinct()
					.ToArray();
				List<(string, nint, Size)> list = new List<(string, nint, Size)>();
				bool flag = false;
				foreach (string item in source.Where(_managedProcessIds.ContainsKey))
				{
					WindowRect rect;
					if (!TryGetManagedGameWindow(item, out var handle))
					{
						flag |= IsManagedProcessRunning(item);
					}
					else if (!IsIconic(handle) && GetWindowRect(handle, out rect))
					{
						list.Add((item, handle, new Size(rect.Right - rect.Left, rect.Bottom - rect.Top)));
					}
				}
				if (!flag || attempt >= 59)
				{
					if (list.Count == 0)
					{
						break;
					}
					Screen primary = Screen.FromHandle(Handle);
					Rectangle[] workAreas = (from s in new Screen[1] { primary }.Concat(from s in Screen.AllScreens
							where s.DeviceName != primary.DeviceName
							orderby s.Bounds.Right descending, s.Bounds.Top
							select s)
						select s.WorkingArea).ToArray();
					IReadOnlyList<Rectangle> readOnlyList = ConcurrentWindowLayout.Create(preferred: new Size(list.Max(((string Id, nint Handle, Size Size) w) => w.Size.Width), list.Max(((string Id, nint Handle, Size Size) w) => w.Size.Height)), count: list.Count, workAreas: workAreas);
					int num = 0;
					for (int num2 = 0; num2 < Math.Min(list.Count, readOnlyList.Count); num2++)
					{
						(string, nint, Size) tuple = list[num2];
						if (TryGetManagedGameWindow(tuple.Item1, out var handle2) && handle2 == tuple.Item2 && !IsIconic(handle2))
						{
							Rectangle rectangle = readOnlyList[num2];
							uint num3 = 16404u;
							if (tuple.Item3 == rectangle.Size)
							{
								num3 |= 1;
							}
							if (SetWindowPos(handle2, IntPtr.Zero, rectangle.X, rectangle.Y, rectangle.Width, rectangle.Height, num3))
							{
								num++;
							}
						}
					}
					AppendLog($"已自动排列 {num} 个炉石窗口（从上到下、从右到左）。");
					break;
				}
				await Task.Delay(500);
			}
		}
		catch (Exception ex)
		{
			AppendLogThreadSafe("自动排列窗口失败：" + ex.Message);
		}
	}

	private bool TryGetManagedGameWindow(string accountId, out nint handle)
	{
		handle = IntPtr.Zero;
		if (!_managedProcessIds.TryGetValue(accountId, out var value))
		{
			return false;
		}
		try
		{
			using Process process = Process.GetProcessById(value);
			if (process.HasExited || !process.ProcessName.Equals("Hearthstone", StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}
			process.Refresh();
			nint mainWindowHandle = process.MainWindowHandle;
			if (mainWindowHandle == IntPtr.Zero || !IsWindow(mainWindowHandle))
			{
				return false;
			}
			GetWindowThreadProcessId(mainWindowHandle, out var processId);
			if (processId != value || !_managedProcessIds.TryGetValue(accountId, out var value2) || value2 != value)
			{
				return false;
			}
			handle = mainWindowHandle;
			return true;
		}
		catch (Exception ex) when ((ex is ArgumentException || ex is InvalidOperationException || ex is Win32Exception) ? true : false)
		{
			return false;
		}
	}

	private async void AccountFocusMenuItem_Click(object? sender, EventArgs e)
	{
		object tag = accountFocusMenuItem.Tag;
		if (!(tag is string id))
		{
			return;
		}
		await Task.Yield();
		if (IsDisposed || !TryGetManagedGameWindow(id, out var handle))
		{
			AppendLog("聚焦失败：该账号的炉石窗口已关闭或尚未就绪。");
			return;
		}
		GetWindowThreadProcessId(handle, out var processId);
		HearthstoneForegroundGuard.AllowUserFocus((int)processId);
		if (IsIconic(handle))
		{
			ShowWindowAsync(handle, 9);
		}
		uint currentThreadId = GetCurrentThreadId();
		uint windowThreadProcessId = GetWindowThreadProcessId(GetForegroundWindow(), out var _);
		bool flag = windowThreadProcessId != 0 && windowThreadProcessId != currentThreadId && AttachThreadInput(currentThreadId, windowThreadProcessId, attach: true);
		try
		{
			SetForegroundWindow(handle);
		}
		finally
		{
			if (flag)
			{
				AttachThreadInput(currentThreadId, windowThreadProcessId, attach: false);
			}
		}
		if (GetForegroundWindow() != handle)
		{
			HearthstoneForegroundGuard.CancelUserFocus((int)processId);
			AppendLog("聚焦失败：系统暂未允许切换前台，请再次选择聚焦。");
			return;
		}
		AppendLog($"已聚焦账号对应的炉石窗口（PID={processId}）。");
	}

	[DllImport("user32.dll")]
	private static extern bool IsIconic(nint window);

	[DllImport("user32.dll")]
	private static extern bool IsZoomed(nint window);

	[DllImport("user32.dll")]
	private static extern bool IsWindow(nint window);

	[DllImport("user32.dll")]
	private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

	[DllImport("user32.dll")]
	private static extern nint GetForegroundWindow();

	[DllImport("user32.dll")]
	private static extern bool SetForegroundWindow(nint window);

	[DllImport("user32.dll")]
	private static extern bool ShowWindowAsync(nint window, int command);

	[DllImport("kernel32.dll")]
	private static extern uint GetCurrentThreadId();

	[DllImport("user32.dll")]
	private static extern bool AttachThreadInput(uint first, uint second, bool attach);
}
