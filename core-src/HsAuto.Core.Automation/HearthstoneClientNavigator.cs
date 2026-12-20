using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Monitoring;

namespace HsAuto.Core.Automation;

public sealed class HearthstoneClientNavigator
{
	private enum BattlegroundsSoloModeResult
	{
		Ready,
		Waiting
	}

	private sealed record BattlegroundsLobbyModeState(bool Visible, string Mode, bool InParty = false, bool IsPartyLeader = true, bool PartyReady = true);

	private sealed record PageDiagnosticSample
	{
		public DateTimeOffset CapturedAt { get; set; }

		public string Source { get; set; } = "";

		public string Page { get; set; } = "";

		public string Scene { get; set; } = "";

		public int Frame { get; set; }

		public int ObjectCount { get; set; }

		public int TextScanCount { get; set; }

		public int GameTurn { get; set; }

		public bool HasReconnect { get; set; }

		public bool HasGameOver { get; set; }

		public bool HasQuestNotification { get; set; }

		public bool HasQuestPanel { get; set; }

		public bool HasQuest
		{
			get
			{
				if (!HasQuestNotification)
				{
					return HasQuestPanel;
				}
				return true;
			}
		}

		public bool HasReward { get; set; }

		public bool HasPopup { get; set; }

		public bool HasMatching { get; set; }

		public bool HasMainMenu { get; set; }

		public bool HasLobby { get; set; }

		public bool HasGameplay { get; set; }

		public bool HasReturnButton { get; set; }

		public bool HasRecruit { get; set; }

		public bool IsCombat { get; set; }

		public bool IsShop { get; set; }

		public bool HasChoice { get; set; }

		public bool HasHeroChoice { get; set; }

		public bool HasStandardChoice { get; set; }

		public bool HasTrinketChoice { get; set; }

		public IReadOnlyList<UnityDiagnosticObject> Objects { get; set; } = Array.Empty<UnityDiagnosticObject>();

		public string? Error { get; set; }
	}

	private sealed record UnityDiagnosticObject
	{
		public IReadOnlyList<string> Reasons { get; set; } = Array.Empty<string>();

		public string Name { get; set; } = "";

		public string Path { get; set; } = "";

		public string Scene { get; set; } = "";

		public string Text { get; set; } = "";

		public bool ActiveSelf { get; set; }

		public bool ActiveInHierarchy { get; set; }

		public IReadOnlyList<string> Components { get; set; } = Array.Empty<string>();
	}

	private const string MainMenuBattlegroundsButtonPath = "/TheBox(Clone)/RootObject/TheBox_Outer/TheBox_CoverRight_mesh/TheBox_CenterDisk/TheBox_CenterDisk_mesh/SecondButton";

	private const string BattlegroundsPlayButtonPath = "/Bacon(Clone)/BaconDisplay/BaconDisplay/Root/PlatformController/BaconLobby_PC/BaconLobby_PC/Button_Play/Button_Play/InteractionController";

	private const int MaxBattlegroundsSoloModeConfirmationPolls = 20;

	private const int MaxQuestPopupDismissAttempts = 8;

	private const int MaxRewardTrackPopupDismissAttempts = 180;

	private const int EndOfGameRewardFollowupMissingLimit = 40;

	private const int BattlegroundsLobbyQuestCheckDelayMs = 5500;

	private const int MaxTypedBattlegroundsEndGameDismissPolls = 80;

	private const int TypedBattlegroundsEndGameRetryEveryPolls = 6;

	private static readonly TimeSpan PostGameClickFallbackDelay = TimeSpan.FromSeconds(70.0);

	private static readonly TimeSpan PostGameClickFallbackCooldown = TimeSpan.FromSeconds(45.0);

	private static readonly TimeSpan DiagnosticHistoryWindow = TimeSpan.FromMinutes(3.0);

	private static readonly TimeSpan DiagnosticSampleInterval = TimeSpan.FromSeconds(15.0);

	private static readonly TimeSpan ReconnectDiagnosticLogInterval = TimeSpan.FromMinutes(2.0);

	private readonly UnityBridgeClient _client;

	private readonly HearthstoneStartScreenController _startScreenController;

	private readonly HearthstoneMatchmakingMonitor _matchmakingMonitor;

	private readonly bool _enableReconnectDiagnostics;

	private readonly bool _autoClaimRewardTrack;

	private readonly bool _enableStartScreenDismissal;

	private readonly bool _allowSingleButtonAlertPopupDismissal;

	private readonly bool _enableStaleBattlegroundsEndGameRecovery;

	private readonly TimeSpan _staleBattlegroundsEndGameRecoveryDelay;

	private readonly HumanizedInteractionPacer? _humanizedInteractionPacer;

	private readonly Func<bool>? _humanizedAutomationEnabled;

	private readonly SemaphoreSlim _navigationGate = new SemaphoreSlim(1, 1);

	private readonly MenuNavigationStallTracker _mainMenuEntryStall = new MenuNavigationStallTracker();

	private readonly StartScreenDismissRecoveryTracker _startScreenDismissRecovery = new StartScreenDismissRecoveryTracker(15);

	private readonly object _diagnosticGate = new object();

	private readonly Queue<PageDiagnosticSample> _recentPageDiagnostics = new Queue<PageDiagnosticSample>();

	private DateTimeOffset _lastStartScreenDismissAttemptAt = DateTimeOffset.MinValue;

	private DateTimeOffset _startScreenVisibleSince = DateTimeOffset.MinValue;

	private DateTimeOffset _lastDiagnosticSampleAt = DateTimeOffset.MinValue;

	private DateTimeOffset _lastReconnectDiagnosticLogAt = DateTimeOffset.MinValue;

	private string? _blockingStatus;

	private int _connectionState;

	private DateTimeOffset _suppressMatchStartUntil = DateTimeOffset.MinValue;

	private DateTimeOffset _suppressOpenBattlegroundsUntil = DateTimeOffset.MinValue;

	private DateTimeOffset _suppressReturnRecoveryUntil = DateTimeOffset.MinValue;

	private DateTimeOffset _suppressLegacyNavigationUntil = DateTimeOffset.MinValue;

	private DateTimeOffset _postGameBlockedSince = DateTimeOffset.MinValue;

	private DateTimeOffset _lastPostGameClickFallbackAt = DateTimeOffset.MinValue;

	private readonly MainMenuStartupCoordinator _mainMenuStartup;

	private int _matchmakingActivityState;

	public ClientConnectionState ConnectionState => (ClientConnectionState)Volatile.Read(in _connectionState);

	public Func<CancellationToken, Task>? MainMenuStable
	{
		get
		{
			return _mainMenuStartup.MainMenuStable;
		}
		set
		{
			_mainMenuStartup.MainMenuStable = value;
		}
	}

	public Func<Action<string>, CancellationToken, Task>? AnniversaryRewardClaim
	{
		get
		{
			return _mainMenuStartup.AnniversaryRewardClaim;
		}
		set
		{
			_mainMenuStartup.AnniversaryRewardClaim = value;
		}
	}

	public Func<CancellationToken, Task<MatchStartPreflightResult>>? BeforeMatchStartCheck { get; set; }

	public Func<MatchStartPreflightResult?>? BeforeQueuePreparationCheck { get; set; }

	public Func<bool>? AutoClaimAchievementsEnabled { get; set; }

	public Func<bool>? AutoContinueJourneyEnabled { get; set; }

	public Func<bool>? AutoClaimRewardTrackEnabled { get; set; }

	public string? BlockingStatus => Volatile.Read(in _blockingStatus);

	public long MatchmakingObservationSequence => _matchmakingMonitor.MatchingObservationSequence;

	public long MatchStartRequestSequence => _matchmakingMonitor.MatchStartRequestSequence;

	public MatchmakingActivityState MatchmakingActivityState => (MatchmakingActivityState)Volatile.Read(in _matchmakingActivityState);

	public bool BattlegroundsDuosEnabled { get; set; }

	public event Action<string>? Log;

	public HearthstoneClientNavigator(UnityBridgeClient client, int? processId = null, bool enableReconnectDiagnostics = false, bool autoClaimRewardTrack = true, TimeSpan? matchmakingTimeout = null, bool enableStartScreenDismissal = true, Func<bool>? humanizedAutomationEnabled = null, bool allowSingleButtonAlertPopupDismissal = false, bool enableStaleBattlegroundsEndGameRecovery = true, TimeSpan? staleBattlegroundsEndGameRecoveryDelay = null)
	{
		_client = client;
		_mainMenuStartup = new MainMenuStartupCoordinator(client);
		_enableReconnectDiagnostics = enableReconnectDiagnostics;
		_autoClaimRewardTrack = autoClaimRewardTrack;
		_enableStartScreenDismissal = enableStartScreenDismissal;
		_allowSingleButtonAlertPopupDismissal = allowSingleButtonAlertPopupDismissal;
		_enableStaleBattlegroundsEndGameRecovery = enableStaleBattlegroundsEndGameRecovery;
		_staleBattlegroundsEndGameRecoveryDelay = staleBattlegroundsEndGameRecoveryDelay ?? TimeSpan.FromSeconds(20.0);
		if (_staleBattlegroundsEndGameRecoveryDelay < TimeSpan.Zero)
		{
			throw new ArgumentOutOfRangeException("staleBattlegroundsEndGameRecoveryDelay");
		}
		_humanizedAutomationEnabled = humanizedAutomationEnabled;
		_humanizedInteractionPacer = ((humanizedAutomationEnabled == null) ? null : new HumanizedInteractionPacer());
		_startScreenController = new HearthstoneStartScreenController(processId);
		_matchmakingMonitor = new HearthstoneMatchmakingMonitor(client, matchmakingTimeout);
		_matchmakingMonitor.Log += LogMessage;
	}

	public async Task ResetForConfirmedGameOverAsync(CancellationToken cancellationToken)
	{
		await _navigationGate.WaitAsync(cancellationToken);
		try
		{
			_matchmakingMonitor.ResetForConfirmedGameOver();
			_suppressLegacyNavigationUntil = DateTimeOffset.MinValue;
			_suppressMatchStartUntil = DateTimeOffset.MinValue;
			_suppressOpenBattlegroundsUntil = DateTimeOffset.MinValue;
			_suppressReturnRecoveryUntil = DateTimeOffset.MinValue;
			_postGameBlockedSince = DateTimeOffset.MinValue;
			_mainMenuEntryStall.Reset();
			SetMatchmakingActivityState(MatchmakingActivityState.NotMatching);
			ClearBlockingStatus();
			LogMessage("已确认酒馆战棋 GameOver，已清除上一局匹配过渡状态");
		}
		finally
		{
			_navigationGate.Release();
		}
	}

	public async Task<bool> TryPrepareBattlegroundsAsync(CancellationToken cancellationToken)
	{
		await _navigationGate.WaitAsync(cancellationToken);
		try
		{
			return await TryPrepareBattlegroundsCoreAsync(cancellationToken);
		}
		finally
		{
			_navigationGate.Release();
		}
	}

	public async Task<bool> TryContinueEndGameOrStartNextMatchAsync(CancellationToken cancellationToken)
	{
		await _navigationGate.WaitAsync(cancellationToken);
		try
		{
			bool flag = await ReadBattlegroundsEndGameVisibilityAsync(cancellationToken) == true;
			if (flag)
			{
				flag = await TryDismissConfirmedBattlegroundsEndGameScreenOnlyAsync(cancellationToken);
			}
			return flag;
		}
		finally
		{
			_navigationGate.Release();
		}
	}

	public async Task<bool> TryHandleConfirmedGameOverAsync(CancellationToken cancellationToken)
	{
		await _navigationGate.WaitAsync(cancellationToken);
		try
		{
			if (await TryDismissRewardTrackPopupsIfVisibleAsync(cancellationToken) > 0)
			{
				await Task.Delay(800, cancellationToken);
				return true;
			}
			if (await ReadBattlegroundsEndGameVisibilityAsync(cancellationToken) != true)
			{
				return false;
			}
			if (!(await TryDismissConfirmedBattlegroundsEndGameScreenOnlyAsync(cancellationToken)))
			{
				return true;
			}
			await Task.Delay(800, cancellationToken);
			await TryDismissRewardTrackPopupsIfVisibleAsync(cancellationToken);
			return true;
		}
		finally
		{
			_navigationGate.Release();
		}
	}

	public async Task<bool> TryRecoverDisconnectedClientOnlyAsync(CancellationToken cancellationToken)
	{
		await _navigationGate.WaitAsync(cancellationToken);
		try
		{
			return await TryRecoverDisconnectedClientOnlyCoreAsync(clearBlockingStatusWhenHidden: true, cancellationToken);
		}
		finally
		{
			_navigationGate.Release();
		}
	}

	private async Task<bool?> ReadBattlegroundsEndGameVisibilityAsync(CancellationToken cancellationToken)
	{
		try
		{
			BridgeResponse bridgeResponse = await _client.SendAsync("battlegroundsEndGameState", new { }, 1500, cancellationToken);
			return bridgeResponse.Ok ? new bool?(ReadBool(bridgeResponse.Data, "visible")) : ((bool?)null);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch
		{
			return null;
		}
	}

	private async Task<bool> TryRecoverDisconnectedClientOnlyCoreAsync(bool clearBlockingStatusWhenHidden, CancellationToken cancellationToken)
	{
		BridgeResponse bridgeResponse = await _client.SendAsync("reconnectState", new { }, 1500, cancellationToken);
		if (!bridgeResponse.Ok)
		{
			return ConnectionState == ClientConnectionState.Disconnected;
		}
		if (!ReadBool(bridgeResponse.Data, "visible"))
		{
			if (ReadBool(bridgeResponse.Data, "networkLoggedIn"))
			{
				Volatile.Write(ref _connectionState, 1);
			}
			if (ConnectionState == ClientConnectionState.Disconnected)
			{
				return true;
			}
			if (clearBlockingStatusWhenHidden)
			{
				ClearBlockingStatus();
			}
			return false;
		}
		if (IsAuthoritativeClientDisconnect(bridgeResponse.Data))
		{
			Volatile.Write(ref _connectionState, 2);
			SetBlockingStatus("客户端离线，等待自动重启");
			LogMessage("检测到账号客户端已离线，将在运行设置指定的持续离线时间后重启客户端和脚本");
			return true;
		}
		Volatile.Write(ref _connectionState, 2);
		if (_enableReconnectDiagnostics)
		{
			return await TryRecoverDisconnectedClientAsync(cancellationToken);
		}
		SetBlockingStatus("客户端离线，等待自动重启");
		LogMessage("检测到客户端离线页面，将在运行设置指定的持续离线时间后重启客户端和脚本");
		return true;
	}

	private async Task<bool> TryDismissConfirmedBattlegroundsEndGameScreenOnlyAsync(CancellationToken cancellationToken)
	{
		SetBlockingStatus("等待关闭结算界面");
		DateTimeOffset startedAt = DateTimeOffset.UtcNow;
		bool forcedModeReturnLogged = false;
		for (int attempt = 0; attempt < 80; attempt++)
		{
			if (attempt % 6 == 0)
			{
				try
				{
					bool forceModeReturn = _enableStaleBattlegroundsEndGameRecovery && DateTimeOffset.UtcNow - startedAt >= _staleBattlegroundsEndGameRecoveryDelay;
					BridgeResponse bridgeResponse = await _client.SendAsync("continueBattlegroundsEndGame", new { forceModeReturn }, 3000, cancellationToken);
					if (forceModeReturn && bridgeResponse.Ok && ReadBool(bridgeResponse.Data, "forcedModeReturn") && !forcedModeReturnLogged)
					{
						forcedModeReturnLogged = true;
						LogMessage("酒馆战棋结算组件长时间未退出，已通过炉石内部返回模式流程恢复跨局导航");
					}
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch
				{
				}
			}
			if (await ReadBattlegroundsEndGameVisibilityAsync(cancellationToken) == false)
			{
				ClearBlockingStatus();
				LogMessage("已关闭本局名次结算页，准备自动开始下一局");
				return true;
			}
			await Task.Delay(350, cancellationToken);
		}
		return false;
	}

	private async Task<bool> TryPrepareBattlegroundsCoreAsync(CancellationToken cancellationToken)
	{
		if (await TryRecoverDisconnectedClientOnlyCoreAsync(clearBlockingStatusWhenHidden: true, cancellationToken))
		{
			return true;
		}
		MatchmakingMonitorResult matchmakingMonitorResult = await _matchmakingMonitor.CheckAndRecoverAsync(cancellationToken);
		if (matchmakingMonitorResult.IsMatching)
		{
			RefreshLegacyNavigationSuppression();
			SetMatchmakingActivityState(MatchmakingActivityState.Matching);
			SetBlockingStatus(matchmakingMonitorResult.RestartRequested ? ("匹配超时请求恢复：酒馆战棋已连续匹配 " + HearthstoneMatchmakingMonitor.FormatElapsed(matchmakingMonitorResult.Elapsed) + "，重启炉石客户端和脚本") : ("正在匹配对局 " + HearthstoneMatchmakingMonitor.FormatElapsed(matchmakingMonitorResult.Elapsed)));
			return matchmakingMonitorResult.RecoveryTriggered;
		}
		if (matchmakingMonitorResult.IsTransitioningToGame)
		{
			SetMatchmakingActivityState(MatchmakingActivityState.TransitioningToGame);
			SetBlockingStatus("已匹配到对手，等待进入对局");
			return false;
		}
		if (matchmakingMonitorResult.StateReadSucceeded)
		{
			_suppressLegacyNavigationUntil = DateTimeOffset.MinValue;
		}
		SetMatchmakingActivityState(MatchmakingActivityState.NotMatching);
		if (await ReadBattlegroundsEndGameVisibilityAsync(cancellationToken) == true)
		{
			_suppressLegacyNavigationUntil = DateTimeOffset.MinValue;
			await TryDismissConfirmedBattlegroundsEndGameScreenOnlyAsync(cancellationToken);
			await Task.Delay(800, cancellationToken);
			return true;
		}
		if (await IsActiveBattlegroundsGameplayVisibleFastAsync(cancellationToken))
		{
			_suppressLegacyNavigationUntil = DateTimeOffset.MinValue;
			_mainMenuEntryStall.Reset();
			ClearBlockingStatus();
			return false;
		}
		if (DateTimeOffset.UtcNow < _suppressLegacyNavigationUntil)
		{
			SetMatchmakingActivityState(MatchmakingActivityState.TransitioningToGame);
			SetBlockingStatus("已匹配到对手，等待对局状态稳定");
			return false;
		}
		if (await _mainMenuStartup.TryHandleAsync(claimRewards: false, LogMessage, cancellationToken, AutoClaimAchievementsEnabled?.Invoke() ?? false))
		{
			SetBlockingStatus(_mainMenuStartup.Status);
			return true;
		}
		if (_mainMenuStartup.StartScreenVisible)
		{
			await TryDismissStartScreenAsync(cancellationToken);
			return true;
		}
		if (await TryDismissInGameMessageModalAsync(cancellationToken))
		{
			await Task.Delay(800, cancellationToken);
			return true;
		}
		if (await TryDismissNavigationPopupsAsync(cancellationToken))
		{
			await Task.Delay(800, cancellationToken);
			return true;
		}
		if (await TryStartBattlegroundsMatchAsync(cancellationToken))
		{
			ClearBlockingStatus();
			await Task.Delay(2500, cancellationToken);
			return true;
		}
		if (await TryRecoverDisconnectedClientAsync(cancellationToken))
		{
			await Task.Delay(1500, cancellationToken);
			return true;
		}
		if (await TryDismissRewardTrackPopupsIfVisibleAsync(cancellationToken) > 0)
		{
			await Task.Delay(800, cancellationToken);
			return true;
		}
		if (await TryDismissEndGameScreenAsync(cancellationToken))
		{
			await Task.Delay(800, cancellationToken);
			if (await TryDismissRewardTrackPopupsIfVisibleAsync(cancellationToken) > 0)
			{
				await Task.Delay(800, cancellationToken);
			}
			return true;
		}
		if (await TryDismissStartGameErrorAsync(cancellationToken))
		{
			ClearBlockingStatus();
			await Task.Delay(1500, cancellationToken);
			return true;
		}
		if (await TryDismissQuestOverlaysAsync(cancellationToken))
		{
			await Task.Delay(800, cancellationToken);
			return true;
		}
		if (await TryDismissStartScreenAsync(cancellationToken))
		{
			await Task.Delay(1500, cancellationToken);
			return true;
		}
		if (await TryStartBattlegroundsMatchAsync(cancellationToken))
		{
			ClearBlockingStatus();
			await Task.Delay(2500, cancellationToken);
			return true;
		}
		if (await TryDismissEndGameScreenAsync(cancellationToken))
		{
			await Task.Delay(800, cancellationToken);
			if (await TryDismissRewardTrackPopupsIfVisibleAsync(cancellationToken) > 0)
			{
				await Task.Delay(800, cancellationToken);
			}
			return true;
		}
		if (await TryDismissQuestOverlaysAsync(cancellationToken))
		{
			await Task.Delay(1000, cancellationToken);
			return true;
		}
		if (await TryReturnFromExplicitOutOfMatchPageAsync(cancellationToken))
		{
			return true;
		}
		if (await TryOpenBattlegroundsAsync(cancellationToken))
		{
			await Task.Delay(5500, cancellationToken);
			if (await TryDismissRewardTrackPopupsIfVisibleAsync(cancellationToken) > 0)
			{
				await Task.Delay(800, cancellationToken);
			}
			if (await TryDismissQuestOverlaysAsync(cancellationToken))
			{
				await Task.Delay(800, cancellationToken);
			}
			return true;
		}
		if (await TryRecoverOutOfMatchScreenAsync(cancellationToken))
		{
			await Task.Delay(1200, cancellationToken);
			return true;
		}
		if (await TryPostGameClickFallbackIfStuckAsync(cancellationToken))
		{
			await Task.Delay(800, cancellationToken);
			return true;
		}
		return false;
	}

	private async Task<bool> TryDismissInGameMessageModalAsync(CancellationToken cancellationToken)
	{
		BridgeResponse bridgeResponse = await _client.SendAsync("dismissInGameMessageModal", new { }, 8000, cancellationToken);
		if (!bridgeResponse.Ok)
		{
			LogMessage("卡牌变动提示检测失败：" + (bridgeResponse.Error ?? "UnityBridge 未返回成功"));
			return false;
		}
		if (!ReadBool(bridgeResponse.Data, "dismissed"))
		{
			return false;
		}
		SetBlockingStatus("关闭卡牌变动提示");
		LogMessage("已通过 UnityBridge 关闭卡牌变动提示弹窗");
		return true;
	}

	private async Task<bool> TryDismissNavigationPopupsAsync(CancellationToken cancellationToken)
	{
		int dismissedCount = 0;
		HashSet<string> kinds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		for (int attempt = 0; attempt < 8; attempt++)
		{
			BridgeResponse bridgeResponse = await _client.SendAsync("dismissNavigationPopup", new
			{
				allowSingleButtonAlertPopupDismissal = _allowSingleButtonAlertPopupDismissal
			}, 8000, cancellationToken);
			if (!bridgeResponse.Ok)
			{
				LogMessage("通用弹窗检测失败：" + (bridgeResponse.Error ?? "UnityBridge 未返回成功"));
				break;
			}
			if (!ReadBool(bridgeResponse.Data, "dismissed"))
			{
				if (ReadBool(bridgeResponse.Data, "visible"))
				{
					LogMessage("检测到暂无法安全关闭的弹窗：" + ReadString(bridgeResponse.Data, "kind"));
				}
				break;
			}
			dismissedCount++;
			string text = ReadString(bridgeResponse.Data, "kind");
			if (!string.IsNullOrWhiteSpace(text))
			{
				kinds.Add(text);
			}
			SetBlockingStatus("关闭启动提示弹窗");
			await Task.Delay(500, cancellationToken);
		}
		if (dismissedCount == 0)
		{
			return false;
		}
		LogMessage($"已安全关闭通用提示弹窗 {dismissedCount} 个（{string.Join("、", kinds)}）");
		return true;
	}

	private async Task<int> TryDismissRewardTrackPopupsIfVisibleAsync(CancellationToken cancellationToken)
	{
		BridgeResponse bridgeResponse = await _client.SendAsync("dismissRewardPopup", new { }, 8000, cancellationToken);
		if (!bridgeResponse.Ok)
		{
			LogMessage("奖励弹窗检测失败：" + (bridgeResponse.Error ?? "UnityBridge 未返回成功"));
			return 0;
		}
		if (!ReadBool(bridgeResponse.Data, "dismissed"))
		{
			if (ReadBool(bridgeResponse.Data, "visible"))
			{
				SetBlockingStatus("等待奖励弹窗动画");
				return 1;
			}
			return 0;
		}
		SetBlockingStatus("关闭奖励弹窗");
		int dismissedCount = 1;
		int consecutiveMissingCount = 0;
		bool awaitingEndOfGameRewardFollowup = IsEndOfGameRewardXpDismissal(bridgeResponse.Data);
		await Task.Delay(800, cancellationToken);
		for (int attempt = 1; attempt < 180; attempt++)
		{
			BridgeResponse bridgeResponse2 = await _client.SendAsync("dismissRewardPopup", new { }, 8000, cancellationToken);
			if (!bridgeResponse2.Ok)
			{
				LogMessage("奖励弹窗关闭失败：" + (bridgeResponse2.Error ?? "UnityBridge 未返回成功"));
				break;
			}
			if (ReadBool(bridgeResponse2.Data, "dismissed"))
			{
				dismissedCount++;
				consecutiveMissingCount = 0;
				awaitingEndOfGameRewardFollowup |= IsEndOfGameRewardXpDismissal(bridgeResponse2.Data);
				await Task.Delay(800, cancellationToken);
				continue;
			}
			if (ReadBool(bridgeResponse2.Data, "visible"))
			{
				consecutiveMissingCount = 0;
				SetBlockingStatus("等待奖励弹窗动画");
				await Task.Delay(450, cancellationToken);
				continue;
			}
			consecutiveMissingCount++;
			int num = (awaitingEndOfGameRewardFollowup ? 40 : 3);
			if (consecutiveMissingCount >= num)
			{
				break;
			}
			await Task.Delay(450, cancellationToken);
		}
		LogMessage($"已关闭奖励弹窗 {dismissedCount} 个，继续下一局");
		return dismissedCount;
	}

	private async Task<bool> TryPostGameClickFallbackIfStuckAsync(CancellationToken cancellationToken)
	{
		bool flag = await IsBattlegroundsMatchmakingVisibleAsync(cancellationToken);
		if (!flag)
		{
			flag = await IsActiveBattlegroundsGameplayVisibleFastAsync(cancellationToken);
		}
		if (flag)
		{
			ResetPostGameClickFallbackTracking();
			return false;
		}
		DateTimeOffset now = DateTimeOffset.Now;
		if (now < _suppressMatchStartUntil)
		{
			ResetPostGameClickFallbackTracking();
			return false;
		}
		bool isEndGameVisible = await IsEndGameScreenVisibleAsync(cancellationToken);
		flag = !isEndGameVisible;
		if (flag)
		{
			flag = await IsBattlegroundsLobbyVisibleAsync(cancellationToken);
		}
		bool flag2 = flag;
		if (!isEndGameVisible && !flag2)
		{
			ResetPostGameClickFallbackTracking();
			return false;
		}
		if (_postGameBlockedSince == DateTimeOffset.MinValue)
		{
			_postGameBlockedSince = now;
			return false;
		}
		if (now - _postGameBlockedSince < PostGameClickFallbackDelay || now - _lastPostGameClickFallbackAt < PostGameClickFallbackCooldown)
		{
			return false;
		}
		if (await TryDismissRewardTrackPopupsIfVisibleAsync(cancellationToken) > 0)
		{
			await Task.Delay(800, cancellationToken);
			await TryStartBattlegroundsMatchAsync(cancellationToken);
			return true;
		}
		flag = isEndGameVisible;
		if (flag)
		{
			flag = await TryDismissEndGameScreenAsync(cancellationToken);
		}
		if (flag)
		{
			await Task.Delay(800, cancellationToken);
			await TryDismissRewardTrackPopupsIfVisibleAsync(cancellationToken);
			await TryStartBattlegroundsMatchAsync(cancellationToken);
			return true;
		}
		SetBlockingStatus("结算后点击兜底关闭弹窗");
		LogMessage(isEndGameVisible ? "结算后长时间未进入下一局，执行屏幕点击兜底关闭奖励弹窗" : "酒馆首页长时间未进入下一局，执行屏幕点击兜底关闭奖励弹窗");
		bool clicked = false;
		(double, double)[] array = new (double, double)[4]
		{
			(0.5, 0.78),
			(0.5, 0.58),
			(0.5, 0.42),
			(0.62, 0.68)
		};
		for (int i = 0; i < array.Length; i++)
		{
			var (xRatio, yRatio) = array[i];
			cancellationToken.ThrowIfCancellationRequested();
			clicked |= _startScreenController.TryClickRelative(xRatio, yRatio, 220);
			await Task.Delay(180, cancellationToken);
		}
		_lastPostGameClickFallbackAt = now;
		if (!clicked)
		{
			LogMessage("结算后点击兜底未找到炉石窗口，将继续等待后台恢复");
			return false;
		}
		await Task.Delay(900, cancellationToken);
		await TryDismissRewardTrackPopupsIfVisibleAsync(cancellationToken);
		await TryStartBattlegroundsMatchAsync(cancellationToken);
		return true;
	}

	private void ResetPostGameClickFallbackTracking()
	{
		_postGameBlockedSince = DateTimeOffset.MinValue;
		_lastPostGameClickFallbackAt = DateTimeOffset.MinValue;
	}

	private async Task<bool> TryReturnFromExplicitOutOfMatchPageAsync(CancellationToken cancellationToken)
	{
		bool flag = DateTimeOffset.Now < _suppressReturnRecoveryUntil;
		if (!flag)
		{
			flag = await IsBattlegroundsMatchmakingVisibleAsync(cancellationToken);
		}
		if (flag)
		{
			return false;
		}
		flag = await ExistsAsync(new
		{
			pathContains = "/Gameplay/"
		}, cancellationToken);
		if (!flag)
		{
			flag = !(await HasExplicitReturnButtonAsync(cancellationToken));
		}
		if (flag)
		{
			return false;
		}
		SetBlockingStatus("等待返回主界面");
		for (int attempt = 0; attempt < 4; attempt++)
		{
			if (!(await HasExplicitReturnButtonAsync(cancellationToken)))
			{
				LogMessage("返回按钮已消失，继续识别主界面");
				return true;
			}
			if (!(await TryClickReturnButtonAsync(cancellationToken)))
			{
				LogMessage("检测到对局外返回按钮，但内部触发失败，将继续监控并重试");
				return true;
			}
			LogMessage($"检测到对局外页面，已点击返回键（{attempt + 1}/4）");
			await Task.Delay(900, cancellationToken);
		}
		return true;
	}

	private async Task<bool> HasExplicitReturnButtonAsync(CancellationToken cancellationToken)
	{
		object[] array = new object[8]
		{
			new
			{
				pathContains = "/DeckPickerTray(Clone)/ExitButton"
			},
			new
			{
				name = "DoneButton"
			},
			new
			{
				name = "ReturnButton"
			},
			new
			{
				name = "BackButton"
			},
			new
			{
				name = "Button_Back"
			},
			new
			{
				name = "CancelButton"
			},
			new
			{
				textContains = "GLOBAL_BACK"
			},
			new
			{
				textContains = "返回"
			}
		};
		foreach (object selector in array)
		{
			if (await ExistsAsync(selector, cancellationToken))
			{
				return true;
			}
		}
		return false;
	}

	private async Task<bool> TryRecoverDisconnectedClientAsync(CancellationToken cancellationToken)
	{
		var dialogSelector = new
		{
			component = "ReconnectHelperDialog"
		};
		if (!_enableReconnectDiagnostics)
		{
			if (!(await ExistsAsync(dialogSelector, cancellationToken)))
			{
				return false;
			}
			SetBlockingStatus("客户端离线，等待自动重启");
			LogMessage("检测到客户端离线页面，将在运行设置指定的持续离线时间后重启客户端和脚本");
			return true;
		}
		await CapturePageDiagnosticSampleAsync("离线检测前", force: false, cancellationToken);
		IReadOnlyList<UnityDiagnosticObject> readOnlyList = await FindDiagnosticObjectsAsync(dialogSelector, 5, includeComponents: true, cancellationToken);
		if (readOnlyList.Count == 0)
		{
			return false;
		}
		SetBlockingStatus("客户端离线，等待自动重启");
		await LogReconnectDiagnosticsAsync(readOnlyList, cancellationToken);
		LogMessage("检测到客户端离线页面，将在运行设置指定的持续离线时间后重启客户端和脚本");
		return true;
	}

	private static bool IsAuthoritativeClientDisconnect(JsonElement data)
	{
		string text = ReadString(data, "state");
		string text2 = ReadString(data, "scanSource");
		if (!text.Contains("ERROR", StringComparison.OrdinalIgnoreCase) && !text.Contains("RESTART_REQUIRED", StringComparison.OrdinalIgnoreCase) && !text2.Equals("Network.IsLoggedIn()", StringComparison.OrdinalIgnoreCase))
		{
			return text2.Equals("Box.Get().GetState()", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private void SetBlockingStatus(string status)
	{
		Volatile.Write(ref _blockingStatus, status);
	}

	private void ClearBlockingStatus()
	{
		Volatile.Write(ref _blockingStatus, null);
	}

	private async Task<bool> IsActiveBattlegroundsGameplayVisibleFastAsync(CancellationToken cancellationToken)
	{
		try
		{
			BridgeResponse bridgeResponse = await _client.SendAsync("battlegroundsStateLite", new
			{
				maxCards = 80,
				mode = "Battlegrounds"
			}, 1500, cancellationToken);
			if (!bridgeResponse.Ok)
			{
				return false;
			}
			JsonElement data = bridgeResponse.Data;
			if (ReadBool(data, "hasBattlegroundsEndGameScreen"))
			{
				return false;
			}
			return ReadBool(data, "hasRecruitText") || ReadBool(data, "hasHeroChoicePrompt") || (ReadBool(data, "hasChoicePrompt") && ReadInt(data, "choiceCardCount") > 0) || (ReadBool(data, "hasStandardChoicePrompt") && ReadInt(data, "choiceCardCount") > 0) || ReadBool(data, "hasTrinketChoicePrompt");
		}
		catch
		{
			return false;
		}
	}

	private async Task<bool> TryDismissEndGameScreenAsync(CancellationToken cancellationToken)
	{
		if (!(await IsEndGameScreenVisibleAsync(cancellationToken)))
		{
			return false;
		}
		SetBlockingStatus("等待关闭结算界面");
		object endGameSelector = null;
		if (await ExistsAsync(new
		{
			nameContains = "BaconTwoScoop"
		}, cancellationToken))
		{
			endGameSelector = new
			{
				nameContains = "BaconTwoScoop"
			};
		}
		else if (await ExistsAsync(new
		{
			component = "BaconEndGameScreen"
		}, cancellationToken))
		{
			endGameSelector = new
			{
				component = "BaconEndGameScreen"
			};
		}
		if (endGameSelector != null && !(await _client.SendAsync("invokeMethod", new
		{
			selector = endGameSelector,
			componentContains = "BaconEndGameScreen",
			method = "ContinueEvents"
		}, 8000, cancellationToken)).Ok)
		{
			await ClickObjectAsync(endGameSelector, cancellationToken);
		}
		object[] array = new object[5]
		{
			new
			{
				textContains = "点击继续"
			},
			new
			{
				textContains = "继续"
			},
			new
			{
				nameContains = "Continue"
			},
			new
			{
				nameContains = "Done"
			},
			new
			{
				nameContains = "BaconTwoScoop"
			}
		};
		foreach (object selector in array)
		{
			if (await ExistsAsync(selector, cancellationToken))
			{
				await ClickObjectAsync(selector, cancellationToken);
			}
		}
		for (int i = 0; i < 12; i++)
		{
			if (!(await IsEndGameScreenVisibleAsync(cancellationToken)))
			{
				ClearBlockingStatus();
				LogMessage("已关闭本局名次结算页，准备自动开始下一局");
				return true;
			}
			await Task.Delay(350, cancellationToken);
		}
		return false;
	}

	private async Task<bool> IsEndGameScreenVisibleAsync(CancellationToken cancellationToken)
	{
		bool flag = await ExistsAsync(new
		{
			nameContains = "BaconTwoScoop"
		}, cancellationToken);
		if (!flag)
		{
			flag = await ExistsAsync(new
			{
				component = "BaconEndGameScreen"
			}, cancellationToken);
		}
		bool flag2 = flag;
		if (!flag2)
		{
			flag2 = await ExistsAsync(new
			{
				textContains = "点击继续"
			}, cancellationToken);
		}
		if (flag2)
		{
			return true;
		}
		string[] array = new string[16]
		{
			"第一名", "第二名", "第三名", "第四名", "第五名", "第六名", "第七名", "第八名", "第1名", "第2名",
			"第3名", "第4名", "第5名", "第6名", "第7名", "第8名"
		};
		foreach (string textContains in array)
		{
			if (await ExistsAsync(new { textContains }, cancellationToken))
			{
				return true;
			}
		}
		return false;
	}

	private async Task<bool> TryDismissStartScreenAsync(CancellationToken cancellationToken)
	{
		if (!_enableStartScreenDismissal)
		{
			_startScreenVisibleSince = DateTimeOffset.MinValue;
			_startScreenDismissRecovery.Reset();
			return false;
		}
		JsonElement? jsonElement = await ReadStartScreenStatusAsync(dryRun: true, cancellationToken);
		if (!jsonElement.HasValue || !ReadBool(jsonElement.Value, "visible"))
		{
			_startScreenVisibleSince = DateTimeOffset.MinValue;
			_startScreenDismissRecovery.Reset();
			return false;
		}
		SetBlockingStatus("等待关闭启动页");
		DateTimeOffset utcNow = DateTimeOffset.UtcNow;
		if (_startScreenVisibleSince == DateTimeOffset.MinValue)
		{
			_startScreenVisibleSince = utcNow;
		}
		bool flag = ReadBool(jsonElement.Value, "dismissable");
		TimeSpan timeSpan = utcNow - _startScreenVisibleSince;
		if (!flag && timeSpan < TimeSpan.FromSeconds(25.0))
		{
			LogMessage("启动页状态已出现，等待“点击开始”可点击目标加载完成");
			return true;
		}
		if (utcNow - _lastStartScreenDismissAttemptAt < TimeSpan.FromSeconds(2.0))
		{
			return true;
		}
		_lastStartScreenDismissAttemptAt = utcNow;
		BridgeResponse bridgeResponse = await _client.SendAsync("dismissStartScreen", new
		{
			force = !flag
		}, 8000, cancellationToken);
		if (bridgeResponse.Ok && ReadBool(bridgeResponse.Data, "dismissed"))
		{
			LogMessage("已触发 UnityBridge 内部启动页事件");
		}
		else if (bridgeResponse.Ok)
		{
			LogMessage("已尝试通过 UnityBridge 关闭启动页");
		}
		if (bridgeResponse.Ok && ReadBool(bridgeResponse.Data, "dismissed"))
		{
			bool flag2 = _startScreenDismissRecovery.RecordSuccessfulAttempt();
			int successfulAttemptCount = _startScreenDismissRecovery.SuccessfulAttemptCount;
			LogMessage($"已尝试关闭炉石启动页（连续第 {successfulAttemptCount} 次）");
			if (flag2)
			{
				SetBlockingStatus($"{"启动页关闭超限请求恢复"}：酒馆战棋启动已尝试关闭炉石启动页 {successfulAttemptCount} 次，立即重启炉石客户端和脚本");
				LogMessage("酒馆战棋启动连续关闭启动页已超过 15 次，已请求重启当前账号的炉石客户端和脚本");
				return true;
			}
		}
		for (int attempt = 0; attempt < 24; attempt++)
		{
			await Task.Delay(750, cancellationToken);
			jsonElement = await ReadStartScreenStatusAsync(dryRun: true, cancellationToken);
			if (jsonElement.HasValue && !ReadBool(jsonElement.Value, "visible"))
			{
				_startScreenVisibleSince = DateTimeOffset.MinValue;
				_startScreenDismissRecovery.Reset();
				ClearBlockingStatus();
				LogMessage("启动页已关闭，继续进入炉石主界面");
				return true;
			}
		}
		LogMessage("UnityBridge 内部启动页事件暂未生效，将继续等待并重试，不执行前台鼠标兜底");
		return true;
	}

	private async Task<JsonElement?> ReadStartScreenStatusAsync(bool dryRun, CancellationToken cancellationToken)
	{
		try
		{
			BridgeResponse bridgeResponse = await _client.SendAsync("dismissStartScreen", new { dryRun }, 8000, cancellationToken);
			return bridgeResponse.Ok ? new JsonElement?(bridgeResponse.Data) : ((JsonElement?)null);
		}
		catch
		{
			return null;
		}
	}

	private async Task<bool> TryDismissQuestNotificationPopupAsync(CancellationToken cancellationToken)
	{
		if (!(await IsQuestNotificationPopupVisibleAsync(cancellationToken)))
		{
			return false;
		}
		SetBlockingStatus("等待关闭任务提示");
		for (int attempt = 0; attempt < 8; attempt++)
		{
			if (!(await IsQuestNotificationPopupVisibleAsync(cancellationToken)))
			{
				ClearBlockingStatus();
				LogMessage("每日任务提示已关闭，继续进入酒馆战棋");
				return true;
			}
			bool flag = await TryHideQuestNotificationPopupAsync(cancellationToken);
			if (!flag)
			{
				flag = await TryPressReleaseAsync(new
				{
					component = "Hearthstone.Progression.QuestNotificationPopup"
				}, "PegUIElement", cancellationToken);
			}
			bool flag2 = flag;
			if (!flag2)
			{
				flag2 = await ClickObjectAsync(new
				{
					component = "Hearthstone.Progression.QuestNotificationPopup"
				}, cancellationToken);
			}
			bool flag3 = flag2;
			LogMessage(flag3 ? $"检测到每日任务提示，已通过 UnityBridge 关闭（{attempt + 1}/{8}）" : $"检测到每日任务提示，但内部关闭未生效（{attempt + 1}/{8}）");
			await Task.Delay(650, cancellationToken);
		}
		if (!(await IsQuestNotificationPopupVisibleAsync(cancellationToken)))
		{
			ClearBlockingStatus();
			LogMessage("连续每日任务提示已全部关闭，继续进入酒馆战棋");
		}
		else
		{
			LogMessage("每日任务提示仍未关闭，将在后台重试并交由监控恢复");
		}
		return true;
	}

	private async Task<bool> TryDismissQuestOverlaysAsync(CancellationToken cancellationToken)
	{
		bool handled = false;
		for (int attempt = 0; attempt < 8; attempt++)
		{
			bool dismissedNotification = await TryDismissQuestNotificationPopupAsync(cancellationToken);
			bool flag = await TryDismissQuestPanelAsync(cancellationToken);
			if (!dismissedNotification && !flag)
			{
				break;
			}
			handled = true;
			await Task.Delay(300, cancellationToken);
		}
		return handled;
	}

	private static bool IsEndOfGameRewardXpDismissal(JsonElement data)
	{
		return string.Equals(ReadString(data, "kind"), "EndOfGameRewardXp", StringComparison.Ordinal);
	}

	private async Task<bool> TryDismissQuestPanelAsync(CancellationToken cancellationToken)
	{
		if (!(await IsQuestPanelVisibleAsync(cancellationToken)))
		{
			return false;
		}
		SetBlockingStatus("等待关闭任务弹层");
		for (int attempt = 0; attempt < 8; attempt++)
		{
			if (!(await IsQuestPanelVisibleAsync(cancellationToken)))
			{
				ClearBlockingStatus();
				LogMessage("任务列表弹层已关闭，继续进入酒馆战棋");
				return true;
			}
			LogMessage((await TryDismissQuestPanelOnceAsync(cancellationToken)) ? $"检测到任务列表弹层，已尝试内部关闭（{attempt + 1}/{8}）" : $"检测到任务列表弹层，但未找到可用内部关闭对象（{attempt + 1}/{8}）");
			await Task.Delay(650, cancellationToken);
		}
		if (!(await IsQuestPanelVisibleAsync(cancellationToken)))
		{
			ClearBlockingStatus();
			LogMessage("连续任务列表弹层已全部关闭，继续进入酒馆战棋");
		}
		else
		{
			LogMessage("任务列表弹层暂无可用内部关闭对象，将在后台重试并交由监控恢复");
		}
		return true;
	}

	private async Task<bool> TryDismissQuestPanelOnceAsync(CancellationToken cancellationToken)
	{
		if (await TryHideQuestNotificationPopupAsync(cancellationToken))
		{
			return true;
		}
		var popupSelector = new
		{
			component = "Hearthstone.Progression.QuestNotificationPopup"
		};
		bool flag = await TryPressReleaseAsync(popupSelector, "PegUIElement", cancellationToken);
		if (!flag)
		{
			flag = await ClickObjectAsync(popupSelector, cancellationToken);
		}
		if (flag)
		{
			return true;
		}
		var journalButton = new
		{
			nameContains = "JournalButton"
		};
		flag = await ExistsAsync(journalButton, cancellationToken);
		if (flag)
		{
			bool flag2 = await TryPressReleaseAsync(journalButton, "QuestLogButton", cancellationToken);
			if (!flag2)
			{
				flag2 = await ClickObjectAsync(journalButton, cancellationToken);
			}
			flag = flag2;
		}
		if (flag)
		{
			return true;
		}
		if (await ClickObjectAsync(new
		{
			component = "QuestLogButton"
		}, cancellationToken))
		{
			return true;
		}
		object[] array = new object[9]
		{
			new
			{
				textContains = "关闭"
			},
			new
			{
				textContains = "返回"
			},
			new
			{
				textContains = "继续"
			},
			new
			{
				textContains = "好的"
			},
			new
			{
				textContains = "确定"
			},
			new
			{
				nameContains = "Close"
			},
			new
			{
				nameContains = "Done"
			},
			new
			{
				nameContains = "Back"
			},
			new
			{
				nameContains = "Return"
			}
		};
		foreach (object selector in array)
		{
			flag = await ExistsAsync(selector, cancellationToken);
			if (flag)
			{
				flag = await ClickObjectAsync(selector, cancellationToken);
			}
			if (flag)
			{
				return true;
			}
		}
		return false;
	}

	private async Task<bool> TryHideQuestNotificationPopupAsync(CancellationToken cancellationToken)
	{
		var popupSelector = new
		{
			component = "Hearthstone.Progression.QuestNotificationPopup"
		};
		bool invoked = false;
		string[] array = new string[2] { "Hearthstone.Progression.QuestNotificationPopup", "WidgetTemplate" };
		foreach (string componentContains in array)
		{
			string[] array2 = new string[2] { "AckQuests", "Hide" };
			foreach (string method in array2)
			{
				try
				{
					BridgeResponse bridgeResponse = await _client.SendAsync("invokeMethod", new
					{
						selector = popupSelector,
						componentContains = componentContains,
						method = method
					}, 8000, cancellationToken);
					invoked |= bridgeResponse.Ok;
					if (bridgeResponse.Ok)
					{
						await Task.Delay(180, cancellationToken);
					}
				}
				catch
				{
				}
			}
		}
		bool flag = invoked;
		if (flag)
		{
			flag = !(await IsQuestNotificationPopupVisibleAsync(cancellationToken));
		}
		return flag;
	}

	private async Task<bool> IsQuestPanelVisibleAsync(CancellationToken cancellationToken)
	{
		if (await IsQuestNotificationPopupVisibleAsync(cancellationToken))
		{
			return true;
		}
		string[] array = new string[3] { "你的任务", "任务列表", "每日任务" };
		foreach (string textContains in array)
		{
			if (await ExistsAsync(new { textContains }, cancellationToken))
			{
				return true;
			}
		}
		object[] array2 = new object[3]
		{
			new
			{
				nameContains = "QuestLogPanel"
			},
			new
			{
				nameContains = "QuestLogScreen"
			},
			new
			{
				nameContains = "QuestLogDialog"
			}
		};
		foreach (object selector in array2)
		{
			if (await ExistsAsync(selector, cancellationToken))
			{
				return true;
			}
		}
		return false;
	}

	private async Task<bool> IsQuestNotificationPopupVisibleAsync(CancellationToken cancellationToken)
	{
		bool flag = await ExistsAsync(new
		{
			pathContains = "/QuestNotificationPopup Popup Bone/QuestNotificationPopup/Root/QuestList_BoxPopup"
		}, cancellationToken);
		if (!flag)
		{
			flag = await ExistsAsync(new
			{
				pathContains = "QuestNotificationPopup",
				textContains = "0 /"
			}, cancellationToken);
		}
		return flag;
	}

	private async Task<bool> TryOpenBattlegroundsAsync(CancellationToken cancellationToken)
	{
		DateTimeOffset now = DateTimeOffset.Now;
		if (now < _suppressOpenBattlegroundsUntil)
		{
			return false;
		}
		var exactSelector = new
		{
			path = "/TheBox(Clone)/RootObject/TheBox_Outer/TheBox_CoverRight_mesh/TheBox_CenterDisk/TheBox_CenterDisk_mesh/SecondButton"
		};
		bool exactExists = await ExistsAsync(exactSelector, cancellationToken);
		var fallbackSelector = new
		{
			name = "SecondButton"
		};
		bool flag = exactExists;
		if (!flag)
		{
			flag = await ExistsAsync(fallbackSelector, cancellationToken);
		}
		bool fallbackExists = flag;
		if ((exactExists | fallbackExists) && TryRequestMainMenuEntryRecovery(now))
		{
			return true;
		}
		if (exactExists)
		{
			flag = await TryPressReleaseAsync(exactSelector, "BoxScrollButton", cancellationToken);
			if (!flag)
			{
				flag = await ClickObjectAsync(exactSelector, cancellationToken);
			}
			if (flag)
			{
				_mainMenuEntryStall.RecordAttempt(now);
				if (TryRequestMainMenuEntryRecovery(now))
				{
					return true;
				}
				_suppressOpenBattlegroundsUntil = DateTimeOffset.Now.AddSeconds(12.0);
				SetBlockingStatus("等待进入酒馆战棋");
				LogMessage("已点击主菜单的酒馆战棋入口，等待页面切换");
				return true;
			}
		}
		flag = await IsBattlegroundsLobbyVisibleAsync(cancellationToken);
		if (!flag)
		{
			flag = await IsGameplayVisibleAsync(cancellationToken);
		}
		if (flag)
		{
			_mainMenuEntryStall.Reset();
			return false;
		}
		if (!fallbackExists)
		{
			_mainMenuEntryStall.Reset();
			return false;
		}
		flag = await TryPressReleaseAsync(fallbackSelector, "BoxScrollButton", cancellationToken);
		if (!flag)
		{
			flag = await ClickObjectAsync(fallbackSelector, cancellationToken);
		}
		if (flag)
		{
			_mainMenuEntryStall.RecordAttempt(now);
			if (TryRequestMainMenuEntryRecovery(now))
			{
				return true;
			}
			_suppressOpenBattlegroundsUntil = DateTimeOffset.Now.AddSeconds(12.0);
			SetBlockingStatus("等待进入酒馆战棋");
			LogMessage("已点击主菜单的酒馆战棋入口，等待页面切换");
			return true;
		}
		return false;
	}

	private async Task<bool> TryStartBattlegroundsMatchAsync(CancellationToken cancellationToken)
	{
		if (DateTimeOffset.Now < _suppressMatchStartUntil)
		{
			return false;
		}
		bool flag;
		if (await ExistsAsync(new
		{
			path = "/Bacon(Clone)/BaconDisplay/BaconDisplay/Root/PlatformController/BaconLobby_PC/BaconLobby_PC/Button_Play/Button_Play/InteractionController"
		}, cancellationToken))
		{
			if (!(await PrepareBattlegroundsQueueAsync(cancellationToken)))
			{
				return true;
			}
			var selector = new
			{
				path = "/Bacon(Clone)/BaconDisplay/BaconDisplay/Root/PlatformController/BaconLobby_PC/BaconLobby_PC/Button_Play/Button_Play/InteractionController"
			};
			flag = await TryPressReleaseAsync(selector, "PlayButton", cancellationToken);
			if (!flag)
			{
				flag = await ClickObjectAsync(selector, cancellationToken);
			}
			if (flag)
			{
				ResetPostGameClickFallbackTracking();
				_suppressMatchStartUntil = DateTimeOffset.Now.AddSeconds(25.0);
				_suppressReturnRecoveryUntil = DateTimeOffset.Now.AddSeconds(90.0);
				_matchmakingMonitor.MarkMatchStartRequested();
				RefreshLegacyNavigationSuppression();
				SetMatchmakingActivityState(MatchmakingActivityState.Matching);
				SetBlockingStatus("正在匹配对局");
				LogMessage("已点击酒馆战棋开始对局");
				return true;
			}
		}
		flag = await ExistsAsync(new
		{
			textContains = "欢迎来到酒馆战棋"
		}, cancellationToken);
		if (!flag)
		{
			flag = await ExistsAsync(new
			{
				nameContains = "BaconLobby"
			}, cancellationToken);
		}
		bool flag2 = flag;
		if (flag2)
		{
			flag2 = !(await ExistsAsync(new
			{
				pathContains = "/Gameplay/"
			}, cancellationToken));
		}
		if (flag2)
		{
			if (!(await PrepareBattlegroundsQueueAsync(cancellationToken)))
			{
				return true;
			}
			object[] array = new object[4]
			{
				new
				{
					nameContains = "Button_Play"
				},
				new
				{
					nameContains = "PlayButton"
				},
				new
				{
					component = "PlayButton"
				},
				new
				{
					textContains = "开始"
				}
			};
			foreach (object selector2 in array)
			{
				if (await ExistsAsync(selector2, cancellationToken))
				{
					flag2 = await TryPressReleaseAsync(selector2, "PlayButton", cancellationToken);
					if (!flag2)
					{
						flag2 = await ClickObjectAsync(selector2, cancellationToken);
					}
					if (flag2)
					{
						ResetPostGameClickFallbackTracking();
						_suppressMatchStartUntil = DateTimeOffset.Now.AddSeconds(25.0);
						_suppressReturnRecoveryUntil = DateTimeOffset.Now.AddSeconds(90.0);
						_matchmakingMonitor.MarkMatchStartRequested();
						RefreshLegacyNavigationSuppression();
						SetMatchmakingActivityState(MatchmakingActivityState.Matching);
						SetBlockingStatus("正在匹配对局");
						LogMessage("已通过 UnityBridge 在酒馆战棋首页开始对局");
						return true;
					}
				}
			}
			LogMessage("已识别酒馆战棋首页，但未找到可用的内部开始按钮，将在后台重试");
		}
		return false;
	}

	private async Task<bool> TryClaimAchievementsBeforeMatchAsync(CancellationToken cancellationToken)
	{
		Func<bool>? autoClaimAchievementsEnabled = AutoClaimAchievementsEnabled;
		if (autoClaimAchievementsEnabled == null || !autoClaimAchievementsEnabled())
		{
			return true;
		}
		AchievementClaimResult achievementClaimResult = await new AchievementClaimCoordinator(_client).ClaimBeforeMatchAsync(LogMessage, cancellationToken);
		if (achievementClaimResult == AchievementClaimResult.Ready)
		{
			if (await new SeasonalRewardCoordinator(_client, AnniversaryRewardClaim).ClaimBeforeMatchAsync(AutoClaimAchievementsEnabled?.Invoke() ?? false, LogMessage, cancellationToken))
			{
				return true;
			}
			SetBlockingStatus("等待匹配界面稳定");
			return false;
		}
		SetBlockingStatus((achievementClaimResult == AchievementClaimResult.Recover) ? "成就奖励收尾超时请求恢复" : "等待匹配界面稳定");
		return false;
	}

	private async Task<bool> TryClaimRewardTrackBeforeMatchAsync(CancellationToken cancellationToken)
	{
		if (!(AutoClaimRewardTrackEnabled?.Invoke() ?? _autoClaimRewardTrack))
		{
			return true;
		}
		AchievementClaimResult achievementClaimResult = await new PreMatchRewardCoordinator(_client).ClaimBeforeMatchAsync(LogMessage, cancellationToken);
		if (achievementClaimResult == AchievementClaimResult.Ready)
		{
			return true;
		}
		SetBlockingStatus((achievementClaimResult == AchievementClaimResult.Recover) ? "通行证奖励收尾超时请求恢复" : "等待匹配界面稳定");
		return false;
	}

	private async Task DelayHumanizedMatchStartAsync(CancellationToken cancellationToken)
	{
		if (_humanizedInteractionPacer != null)
		{
			Func<bool>? humanizedAutomationEnabled = _humanizedAutomationEnabled;
			if (humanizedAutomationEnabled != null && humanizedAutomationEnabled())
			{
				HumanizedActionCategory category = ((_matchmakingMonitor.MatchStartRequestSequence > 0) ? HumanizedActionCategory.PostGameQueue : HumanizedActionCategory.MatchStart);
				int value = await _humanizedInteractionPacer.DelayAsync(category, enabled: true, cancellationToken);
				LogMessage((category == HumanizedActionCategory.PostGameQueue) ? $"全模式仿真人局间休息 {value} 毫秒后开始下一局酒馆战棋" : $"全模式仿真人观察大厅 {value} 毫秒后开始酒馆战棋匹配");
			}
		}
	}

	private async Task<bool> PrepareBattlegroundsQueueAsync(CancellationToken cancellationToken)
	{
		MatchStartPreflightResult matchStartPreflightResult = BeforeQueuePreparationCheck?.Invoke();
		if ((object)matchStartPreflightResult != null)
		{
			SetBlockingStatus(matchStartPreflightResult.Message);
			return false;
		}
		bool flag = await EnsureSoloBattlegroundsLobbyModeAsync(cancellationToken) != BattlegroundsSoloModeResult.Ready;
		if (!flag)
		{
			flag = !(await TryClaimRewardTrackBeforeMatchAsync(cancellationToken));
		}
		bool flag2 = flag;
		if (!flag2)
		{
			flag2 = !(await TryClaimAchievementsBeforeMatchAsync(cancellationToken));
		}
		bool flag3 = flag2;
		if (!flag3)
		{
			flag3 = !(await TryContinueJourneyBeforeMatchAsync(cancellationToken));
		}
		if (flag3)
		{
			return false;
		}
		await DelayHumanizedMatchStartAsync(cancellationToken);
		return !(await IsMatchStartBlockedAsync(cancellationToken));
	}

	private async Task<bool> TryContinueJourneyBeforeMatchAsync(CancellationToken cancellationToken)
	{
		if (await new JourneyProgressionCoordinator(_client).CheckBeforeMatchAsync(AutoContinueJourneyEnabled?.Invoke() ?? false, LogMessage, cancellationToken))
		{
			return true;
		}
		SetBlockingStatus("等待匹配界面稳定");
		return false;
	}

	private async Task<bool> IsMatchStartBlockedAsync(CancellationToken cancellationToken)
	{
		if (BeforeMatchStartCheck == null)
		{
			return false;
		}
		MatchStartPreflightResult matchStartPreflightResult = await BeforeMatchStartCheck(cancellationToken);
		if (matchStartPreflightResult.Decision == MatchStartPreflightDecision.Allow)
		{
			return false;
		}
		SetBlockingStatus(matchStartPreflightResult.Message);
		if (matchStartPreflightResult.ShouldLog && !string.IsNullOrWhiteSpace(matchStartPreflightResult.Message))
		{
			LogMessage(matchStartPreflightResult.Message + (string.IsNullOrEmpty(matchStartPreflightResult.Diagnostic) ? "" : ("；" + matchStartPreflightResult.Diagnostic)));
		}
		return true;
	}

	private async Task<BattlegroundsSoloModeResult> EnsureSoloBattlegroundsLobbyModeAsync(CancellationToken cancellationToken)
	{
		string expected = (BattlegroundsDuosEnabled ? "DUOS" : "REGULAR");
		string label = (BattlegroundsDuosEnabled ? "双人" : "单人");
		BattlegroundsLobbyModeState battlegroundsLobbyModeState = await ReadBattlegroundsLobbyModeAsync(cancellationToken);
		if (!battlegroundsLobbyModeState.Visible)
		{
			SetBlockingStatus("等待酒馆战棋大厅模式就绪");
			return BattlegroundsSoloModeResult.Waiting;
		}
		if (BattlegroundsDuosEnabled && battlegroundsLobbyModeState.InParty && !battlegroundsLobbyModeState.IsPartyLeader)
		{
			SetBlockingStatus("酒馆双人队伍已就绪，等待队长开始匹配");
			return BattlegroundsSoloModeResult.Waiting;
		}
		if (string.Equals(battlegroundsLobbyModeState.Mode, expected, StringComparison.OrdinalIgnoreCase))
		{
			if (BattlegroundsDuosEnabled && battlegroundsLobbyModeState.InParty && !battlegroundsLobbyModeState.PartyReady)
			{
				SetBlockingStatus("等待酒馆双人队友进入大厅并就绪");
				return BattlegroundsSoloModeResult.Waiting;
			}
			return BattlegroundsSoloModeResult.Ready;
		}
		string mode = battlegroundsLobbyModeState.Mode;
		if ((!(mode == "DUOS") && !(mode == "REGULAR")) || 1 == 0)
		{
			SetBlockingStatus("等待识别酒馆战棋" + label + "模式");
			LogMessage("酒馆战棋大厅模式暂未稳定为 REGULAR/DUOS（当前 " + battlegroundsLobbyModeState.Mode + "），已阻止点击开始并等待后台重试");
			return BattlegroundsSoloModeResult.Waiting;
		}
		BridgeResponse bridgeResponse = await _client.SendAsync(BattlegroundsDuosEnabled ? "ensureDuosBattlegroundsLobby" : "ensureSoloBattlegroundsLobby", new { }, 8000, cancellationToken);
		if (!bridgeResponse.Ok || !ReadBool(bridgeResponse.Data, "accepted"))
		{
			SetBlockingStatus("切换酒馆战棋" + label + "模式");
			LogMessage("酒馆战棋切换至" + label + "模式的内部请求失败：" + (bridgeResponse.Error ?? "UnityBridge 未确认切换"));
			return BattlegroundsSoloModeResult.Waiting;
		}
		SetBlockingStatus("正在切换酒馆战棋" + label + "模式");
		LogMessage("已通过内部按钮切换酒馆战棋至" + label + "模式");
		for (int attempt = 0; attempt < 20; attempt++)
		{
			await Task.Delay(250, cancellationToken);
			battlegroundsLobbyModeState = await ReadBattlegroundsLobbyModeAsync(cancellationToken);
			if (battlegroundsLobbyModeState.Visible && string.Equals(battlegroundsLobbyModeState.Mode, expected, StringComparison.OrdinalIgnoreCase))
			{
				LogMessage("已确认酒馆战棋大厅为" + label + "模式，继续开始对局");
				return (BattlegroundsDuosEnabled && battlegroundsLobbyModeState.InParty && !battlegroundsLobbyModeState.PartyReady) ? BattlegroundsSoloModeResult.Waiting : BattlegroundsSoloModeResult.Ready;
			}
		}
		LogMessage("酒馆战棋" + label + "模式切换尚未确认，已阻止点击开始并等待后台重试");
		return BattlegroundsSoloModeResult.Waiting;
	}

	private async Task<BattlegroundsLobbyModeState> ReadBattlegroundsLobbyModeAsync(CancellationToken cancellationToken)
	{
		BridgeResponse bridgeResponse = await _client.SendAsync("battlegroundsLobbyMode", new { }, 5000, cancellationToken);
		if (!bridgeResponse.Ok)
		{
			return new BattlegroundsLobbyModeState(Visible: false, "");
		}
		return new BattlegroundsLobbyModeState(ReadBool(bridgeResponse.Data, "visible"), ReadString(bridgeResponse.Data, "mode"), ReadBool(bridgeResponse.Data, "inParty"), ReadBool(bridgeResponse.Data, "isPartyLeader"), ReadBool(bridgeResponse.Data, "partyReady"));
	}

	private void SetMatchmakingActivityState(MatchmakingActivityState state)
	{
		Volatile.Write(ref _matchmakingActivityState, (int)state);
	}

	private void RefreshLegacyNavigationSuppression()
	{
		_suppressLegacyNavigationUntil = DateTimeOffset.UtcNow.AddMinutes(3.0);
	}

	private async Task<bool> TryRecoverOutOfMatchScreenAsync(CancellationToken cancellationToken)
	{
		if (!(await ShouldUseReturnRecoveryAsync(cancellationToken)))
		{
			return false;
		}
		for (int attempt = 0; attempt < 4; attempt++)
		{
			if (await TryStartBattlegroundsMatchAsync(cancellationToken))
			{
				ClearBlockingStatus();
				return true;
			}
			if (await TryOpenBattlegroundsAsync(cancellationToken))
			{
				await Task.Delay(1200, cancellationToken);
				continue;
			}
			if (!(await ShouldUseReturnRecoveryAsync(cancellationToken)))
			{
				ClearBlockingStatus();
				return attempt > 0;
			}
			if (await TryClickReturnButtonAsync(cancellationToken))
			{
				SetBlockingStatus("等待返回主界面");
				LogMessage("检测到对局外页面，已点击返回键");
				await Task.Delay(1300, cancellationToken);
				continue;
			}
			LogMessage("检测到对局外未知页面，但未找到内部返回按钮，将在后台重试");
			return false;
		}
		return true;
	}

	private async Task<bool> ShouldUseReturnRecoveryAsync(CancellationToken cancellationToken)
	{
		if (DateTimeOffset.Now < _suppressReturnRecoveryUntil)
		{
			return false;
		}
		if (await IsBattlegroundsMatchmakingVisibleAsync(cancellationToken))
		{
			return false;
		}
		if (await IsBattlegroundsLobbyVisibleAsync(cancellationToken))
		{
			return false;
		}
		if (await IsTrinketChoiceVisibleAsync(cancellationToken))
		{
			return false;
		}
		bool flag = await ExistsAsync(new
		{
			path = "/TheBox(Clone)/RootObject/TheBox_Outer/TheBox_CoverRight_mesh/TheBox_CenterDisk/TheBox_CenterDisk_mesh/SecondButton"
		}, cancellationToken);
		if (!flag)
		{
			flag = await ExistsAsync(new
			{
				name = "SecondButton"
			}, cancellationToken);
		}
		if (flag)
		{
			return true;
		}
		if (await ExistsAsync(new
		{
			pathContains = "/Gameplay/"
		}, cancellationToken))
		{
			return false;
		}
		string[] array = new string[9] { "选择你的英雄", "选择一位英雄", "选择一个", "选择一项", "发现", "招揽随从", "饰品商店", "正在战斗", "战斗中" };
		foreach (string textContains in array)
		{
			if (await ExistsAsync(new { textContains }, cancellationToken))
			{
				return false;
			}
		}
		if (await CountAsync(new
		{
			component = "Card"
		}, 6, cancellationToken) >= 4)
		{
			return false;
		}
		return true;
	}

	private async Task<bool> IsBattlegroundsMatchmakingVisibleAsync(CancellationToken cancellationToken)
	{
		object[] array = new object[6]
		{
			new
			{
				pathContains = "/MatchingPopup3D"
			},
			new
			{
				nameContains = "MatchingPopup"
			},
			new
			{
				textContains = "正在寻找对手"
			},
			new
			{
				textContains = "正在匹配"
			},
			new
			{
				textContains = "寻找对手"
			},
			new
			{
				textContains = "匹配中"
			}
		};
		foreach (object selector in array)
		{
			if (await ExistsAsync(selector, cancellationToken))
			{
				SetBlockingStatus("正在匹配对局");
				return true;
			}
		}
		return false;
	}

	private bool TryRequestMainMenuEntryRecovery(DateTimeOffset now)
	{
		if (!_mainMenuEntryStall.ShouldRequestRestart(now))
		{
			return false;
		}
		TimeSpan timeSpan = _mainMenuEntryStall.Elapsed(now);
		SetBlockingStatus("菜单入口长时间无响应，立即重启客户端（酒馆战棋）");
		LogMessage($"酒馆战棋入口已内部点击 {_mainMenuEntryStall.AttemptCount} 次，持续 {timeSpan.TotalSeconds:0} 秒仍停留主菜单；" + "判定炉石菜单模块初始化卡死，交给账号恢复流程重启同一客户端并续跑。");
		return true;
	}

	private async Task<bool> TryDismissStartGameErrorAsync(CancellationToken cancellationToken)
	{
		bool flag = await ExistsAsync(new
		{
			textContains = "开始游戏时发生了错误"
		}, cancellationToken);
		if (!flag)
		{
			flag = await ExistsAsync(new
			{
				textContains = "请等待几分钟"
			}, cancellationToken);
		}
		if (!flag)
		{
			return false;
		}
		object[] array = new object[3]
		{
			new
			{
				textContains = "关闭"
			},
			new
			{
				nameContains = "Close"
			},
			new
			{
				nameContains = "Cancel"
			}
		};
		foreach (object selector in array)
		{
			flag = await ExistsAsync(selector, cancellationToken);
			if (flag)
			{
				flag = await ClickObjectAsync(selector, cancellationToken);
			}
			if (flag)
			{
				_suppressMatchStartUntil = DateTimeOffset.Now.AddMinutes(3.0);
				LogMessage("检测到开始游戏错误提示，已关闭并暂停自动开始 3 分钟");
				return true;
			}
		}
		_suppressMatchStartUntil = DateTimeOffset.Now.AddMinutes(3.0);
		LogMessage("检测到开始游戏错误提示，暂停自动开始 3 分钟");
		return true;
	}

	private async Task<bool> IsBattlegroundsLobbyVisibleAsync(CancellationToken cancellationToken)
	{
		bool flag = await ExistsAsync(new
		{
			path = "/Bacon(Clone)/BaconDisplay/BaconDisplay/Root/PlatformController/BaconLobby_PC/BaconLobby_PC/Button_Play/Button_Play/InteractionController"
		}, cancellationToken);
		if (!flag)
		{
			flag = await ExistsAsync(new
			{
				nameContains = "BaconLobby"
			}, cancellationToken);
		}
		bool flag2 = flag;
		if (!flag2)
		{
			flag2 = await ExistsAsync(new
			{
				textContains = "欢迎来到酒馆战棋"
			}, cancellationToken);
		}
		return flag2;
	}

	private async Task<bool> IsGameplayVisibleAsync(CancellationToken cancellationToken)
	{
		if (await IsTrinketChoiceVisibleAsync(cancellationToken))
		{
			return true;
		}
		if (await ExistsAsync(new
		{
			pathContains = "/Gameplay/"
		}, cancellationToken))
		{
			return true;
		}
		string[] array = new string[9] { "选择你的英雄", "选择一位英雄", "选择一个", "选择一项", "发现", "招揽随从", "饰品商店", "正在战斗", "战斗中" };
		foreach (string textContains in array)
		{
			if (await ExistsAsync(new { textContains }, cancellationToken))
			{
				return true;
			}
		}
		return false;
	}

	private async Task<bool> IsTrinketChoiceVisibleAsync(CancellationToken cancellationToken)
	{
		bool flag = await ExistsAsync(new
		{
			name = "BGTrinketConfirmChoiceButton"
		}, cancellationToken);
		if (!flag)
		{
			flag = await ExistsAsync(new
			{
				nameContains = "BGTrinketConfirmChoiceButton"
			}, cancellationToken);
		}
		bool flag2 = flag;
		if (!flag2)
		{
			flag2 = await ExistsAsync(new
			{
				nameContains = "BGTrinketToggleChoiceButton"
			}, cancellationToken);
		}
		bool flag3 = flag2;
		if (!flag3)
		{
			flag3 = await ExistsAsync(new
			{
				nameContains = "BGTrinketFriendlyChoice"
			}, cancellationToken);
		}
		if (flag3)
		{
			return true;
		}
		flag3 = await ExistsAsync(new
		{
			pathContains = "MagicItem"
		}, cancellationToken);
		if (flag3)
		{
			flag3 = await ExistsAsync(new
			{
				nameContains = "Trinket"
			}, cancellationToken);
		}
		return flag3;
	}

	private async Task<bool> TryClickReturnButtonAsync(CancellationToken cancellationToken)
	{
		object[] array = new object[6]
		{
			new
			{
				pathContains = "/DeckPickerTray(Clone)/ExitButton"
			},
			new
			{
				name = "DoneButton"
			},
			new
			{
				name = "ReturnButton"
			},
			new
			{
				name = "BackButton"
			},
			new
			{
				name = "Button_Back"
			},
			new
			{
				name = "CancelButton"
			}
		};
		foreach (object selector in array)
		{
			if (await ExistsAsync(selector, cancellationToken))
			{
				bool flag = await TryPressReleaseAsync(selector, "UIBButton", cancellationToken);
				if (!flag)
				{
					flag = await TryPressReleaseAsync(selector, "PegUIElement", cancellationToken);
				}
				bool flag2 = flag;
				if (!flag2)
				{
					flag2 = await ClickObjectAsync(selector, cancellationToken);
				}
				if (flag2)
				{
					return true;
				}
			}
		}
		string[] array2 = new string[2] { "GLOBAL_BACK", "返回" };
		foreach (string textContains in array2)
		{
			var selector2 = new { textContains };
			bool flag2 = await ExistsAsync(selector2, cancellationToken);
			if (flag2)
			{
				flag2 = await ClickObjectAsync(selector2, cancellationToken);
			}
			if (flag2)
			{
				return true;
			}
		}
		return false;
	}

	private async Task<PageDiagnosticSample?> CapturePageDiagnosticSampleAsync(string source, bool force, CancellationToken cancellationToken)
	{
		DateTimeOffset now = DateTimeOffset.Now;
		if (!force)
		{
			lock (_diagnosticGate)
			{
				PruneDiagnosticHistory(now);
				if (now - _lastDiagnosticSampleAt < DiagnosticSampleInterval)
				{
					return null;
				}
				_lastDiagnosticSampleAt = now;
			}
		}
		PageDiagnosticSample pageDiagnosticSample = await ReadPageDiagnosticSampleAsync(source, now, force, cancellationToken);
		if ((object)pageDiagnosticSample == null)
		{
			return null;
		}
		lock (_diagnosticGate)
		{
			_recentPageDiagnostics.Enqueue(pageDiagnosticSample);
			PruneDiagnosticHistory(now);
		}
		return pageDiagnosticSample;
	}

	private async Task<PageDiagnosticSample?> ReadPageDiagnosticSampleAsync(string source, DateTimeOffset capturedAt, bool includeComponents, CancellationToken cancellationToken)
	{
		try
		{
			BridgeResponse bridgeResponse = await _client.SendAsync("pageDiagnostics", new
			{
				maxObjects = (includeComponents ? 56 : 36),
				includeComponents = includeComponents
			}, includeComponents ? 6000 : 4000, cancellationToken);
			if (!bridgeResponse.Ok)
			{
				return new PageDiagnosticSample
				{
					CapturedAt = capturedAt,
					Source = source,
					Page = "诊断不可用",
					Error = (bridgeResponse.Error ?? "UnityBridge pageDiagnostics returned failure.")
				};
			}
			return BuildPageDiagnosticSample(source, capturedAt, bridgeResponse.Data);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception ex2)
		{
			return new PageDiagnosticSample
			{
				CapturedAt = capturedAt,
				Source = source,
				Page = "诊断异常",
				Error = ex2.Message
			};
		}
	}

	private PageDiagnosticSample BuildPageDiagnosticSample(string source, DateTimeOffset capturedAt, JsonElement data)
	{
		PageDiagnosticSample pageDiagnosticSample = new PageDiagnosticSample
		{
			CapturedAt = capturedAt,
			Source = source,
			Scene = ReadString(data, "scene"),
			Frame = ReadInt(data, "frame"),
			ObjectCount = ReadInt(data, "objectCount"),
			TextScanCount = ReadInt(data, "textScanCount"),
			GameTurn = ReadInt(data, "gameTurn"),
			HasReconnect = ReadBool(data, "hasReconnectHelperDialog"),
			HasGameOver = ReadBool(data, "hasBattlegroundsEndGameScreen"),
			HasQuestNotification = ReadBool(data, "hasQuestNotificationPopup"),
			HasQuestPanel = ReadBool(data, "hasQuestPanel"),
			HasReward = ReadBool(data, "hasRewardPopup"),
			HasPopup = ReadBool(data, "hasGenericPopup"),
			HasMatching = ReadBool(data, "hasMatchingPopup"),
			HasMainMenu = ReadBool(data, "hasMainMenuBattlegroundsButton"),
			HasLobby = ReadBool(data, "hasBattlegroundsLobby"),
			HasGameplay = ReadBool(data, "hasGameplayPath"),
			HasReturnButton = ReadBool(data, "hasReturnButton"),
			HasRecruit = ReadBool(data, "hasRecruitText"),
			IsCombat = ReadBool(data, "isBattlegroundsCombatPhase"),
			IsShop = ReadBool(data, "isBattlegroundsShopPhase"),
			HasChoice = ReadBool(data, "hasChoicePrompt"),
			HasHeroChoice = ReadBool(data, "hasHeroChoicePrompt"),
			HasStandardChoice = ReadBool(data, "hasStandardChoicePrompt"),
			HasTrinketChoice = ReadBool(data, "hasTrinketChoicePrompt"),
			Objects = ReadDiagnosticObjects(data)
		};
		pageDiagnosticSample.Page = BuildPageLabel(pageDiagnosticSample);
		return pageDiagnosticSample;
	}

	private async Task LogReconnectDiagnosticsAsync(IReadOnlyList<UnityDiagnosticObject> reconnectObjects, CancellationToken cancellationToken)
	{
		DateTimeOffset now = DateTimeOffset.Now;
		lock (_diagnosticGate)
		{
			if (now - _lastReconnectDiagnosticLogAt < ReconnectDiagnosticLogInterval)
			{
				return;
			}
			_lastReconnectDiagnosticLogAt = now;
		}
		PageDiagnosticSample pageDiagnosticSample = await CapturePageDiagnosticSampleAsync("离线命中", force: true, cancellationToken);
		IReadOnlyList<PageDiagnosticSample> recentDiagnosticHistory = GetRecentDiagnosticHistory(now);
		LogMessage("离线诊断：检测到 ReconnectHelperDialog，当前对象=" + FormatDiagnosticObjects(reconnectObjects, 3));
		if ((object)pageDiagnosticSample != null)
		{
			LogMessage("离线诊断：当前页面 " + FormatDiagnosticSample(pageDiagnosticSample));
		}
		if (recentDiagnosticHistory.Count == 0)
		{
			LogMessage("离线诊断：最近 3 分钟暂无页面采样");
			return;
		}
		LogMessage($"离线诊断：最近 3 分钟页面采样 {recentDiagnosticHistory.Count} 条（按时间顺序）：");
		foreach (PageDiagnosticSample item in recentDiagnosticHistory.Skip(Math.Max(0, recentDiagnosticHistory.Count - 14)))
		{
			LogMessage("离线诊断：  " + FormatDiagnosticSample(item));
		}
	}

	private IReadOnlyList<PageDiagnosticSample> GetRecentDiagnosticHistory(DateTimeOffset now)
	{
		lock (_diagnosticGate)
		{
			PruneDiagnosticHistory(now);
			return _recentPageDiagnostics.ToArray();
		}
	}

	private void PruneDiagnosticHistory(DateTimeOffset now)
	{
		while (_recentPageDiagnostics.Count > 0 && now - _recentPageDiagnostics.Peek().CapturedAt > DiagnosticHistoryWindow)
		{
			_recentPageDiagnostics.Dequeue();
		}
	}

	private async Task<IReadOnlyList<UnityDiagnosticObject>> FindDiagnosticObjectsAsync(object selector, int maxObjects, bool includeComponents, CancellationToken cancellationToken)
	{
		try
		{
			BridgeResponse bridgeResponse = await _client.SendAsync("find", new
			{
				selector = selector,
				maxObjects = Math.Max(1, maxObjects),
				includeComponents = includeComponents
			}, includeComponents ? 6000 : 3500, cancellationToken);
			IReadOnlyList<UnityDiagnosticObject> result;
			if (!bridgeResponse.Ok)
			{
				IReadOnlyList<UnityDiagnosticObject> readOnlyList = Array.Empty<UnityDiagnosticObject>();
				result = readOnlyList;
			}
			else
			{
				result = ReadDiagnosticObjects(bridgeResponse.Data, "ReconnectHelperDialog");
			}
			return result;
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch
		{
			return Array.Empty<UnityDiagnosticObject>();
		}
	}

	private async Task<bool> ExistsAsync(object selector, CancellationToken cancellationToken)
	{
		return await CountAsync(selector, 1, cancellationToken) > 0;
	}

	private async Task<int> CountAsync(object selector, int maxObjects, CancellationToken cancellationToken)
	{
		try
		{
			BridgeResponse bridgeResponse = await _client.SendAsync("find", new
			{
				selector = selector,
				maxObjects = Math.Max(1, maxObjects),
				includeComponents = false
			}, 3500, cancellationToken);
			JsonElement value;
			return (bridgeResponse.Ok && bridgeResponse.Data.TryGetProperty("count", out value)) ? value.GetInt32() : 0;
		}
		catch
		{
			return 0;
		}
	}

	private static bool ReadBool(JsonElement data, string property)
	{
		if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty(property, out var value))
		{
			return value.ValueKind == JsonValueKind.True;
		}
		return false;
	}

	private static int ReadInt(JsonElement data, string property)
	{
		if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var value2))
		{
			return 0;
		}
		return value2;
	}

	private static string ReadString(JsonElement data, string property)
	{
		if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String)
		{
			return "";
		}
		return value.GetString() ?? "";
	}

	private static IReadOnlyList<UnityDiagnosticObject> ReadDiagnosticObjects(JsonElement data, string fallbackReason = "")
	{
		if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("objects", out var value) || value.ValueKind != JsonValueKind.Array)
		{
			return Array.Empty<UnityDiagnosticObject>();
		}
		List<UnityDiagnosticObject> list = new List<UnityDiagnosticObject>();
		foreach (JsonElement item in value.EnumerateArray())
		{
			if (item.ValueKind == JsonValueKind.Object)
			{
				IReadOnlyList<string> readOnlyList = ReadStringArray(item, "reasons");
				if (readOnlyList.Count == 0 && !string.IsNullOrWhiteSpace(fallbackReason))
				{
					readOnlyList = new string[1] { fallbackReason };
				}
				list.Add(new UnityDiagnosticObject
				{
					Reasons = readOnlyList,
					Name = ReadString(item, "name"),
					Path = ReadString(item, "path"),
					Scene = ReadString(item, "scene"),
					Text = ReadString(item, "text"),
					ActiveSelf = ReadBool(item, "activeSelf"),
					ActiveInHierarchy = ReadBool(item, "activeInHierarchy"),
					Components = ReadStringArray(item, "components")
				});
			}
		}
		return list;
	}

	private static IReadOnlyList<string> ReadStringArray(JsonElement data, string property)
	{
		if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Array)
		{
			return Array.Empty<string>();
		}
		return (from item in value.EnumerateArray()
			where item.ValueKind == JsonValueKind.String
			select item.GetString() ?? "" into item
			where !string.IsNullOrWhiteSpace(item)
			select item).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
	}

	private static string BuildPageLabel(PageDiagnosticSample sample)
	{
		if (sample.HasReconnect)
		{
			return "Reconnect离线弹窗";
		}
		if (sample.HasGameOver)
		{
			return "GameOver结算页";
		}
		if (sample.HasReward)
		{
			return "奖励弹层";
		}
		if (sample.HasQuest)
		{
			return "任务弹层";
		}
		if (sample.HasMatching)
		{
			return "匹配中";
		}
		if (sample.HasChoice)
		{
			return "发现/选择";
		}
		if (sample.IsCombat)
		{
			return "酒馆战斗中";
		}
		if (sample.IsShop || sample.HasRecruit)
		{
			return "酒馆购买阶段";
		}
		if (sample.HasLobby)
		{
			return "酒馆首页";
		}
		if (sample.HasMainMenu)
		{
			return "炉石主界面";
		}
		if (sample.HasGameplay)
		{
			return "Gameplay对象存在但页面未知";
		}
		if (sample.HasPopup)
		{
			return "通用弹窗";
		}
		if (!string.IsNullOrWhiteSpace(sample.Error))
		{
			return sample.Page;
		}
		return "未知页面";
	}

	private static string FormatDiagnosticSample(PageDiagnosticSample sample)
	{
		StringBuilder stringBuilder = new StringBuilder();
		StringBuilder stringBuilder2 = stringBuilder;
		StringBuilder stringBuilder3 = stringBuilder2;
		StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(5, 3, stringBuilder2);
		handler.AppendFormatted(sample.CapturedAt, "HH:mm:ss");
		handler.AppendLiteral(" ");
		handler.AppendFormatted(sample.Source);
		handler.AppendLiteral(" 页面=");
		handler.AppendFormatted(sample.Page);
		stringBuilder3.Append(ref handler);
		if (!string.IsNullOrWhiteSpace(sample.Scene))
		{
			stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder4 = stringBuilder2;
			handler = new StringBuilder.AppendInterpolatedStringHandler(8, 1, stringBuilder2);
			handler.AppendLiteral("; scene=");
			handler.AppendFormatted(sample.Scene);
			stringBuilder4.Append(ref handler);
		}
		if (sample.GameTurn > 0)
		{
			stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder5 = stringBuilder2;
			handler = new StringBuilder.AppendInterpolatedStringHandler(7, 1, stringBuilder2);
			handler.AppendLiteral("; turn=");
			handler.AppendFormatted(sample.GameTurn);
			stringBuilder5.Append(ref handler);
		}
		stringBuilder2 = stringBuilder;
		StringBuilder stringBuilder6 = stringBuilder2;
		handler = new StringBuilder.AppendInterpolatedStringHandler(11, 1, stringBuilder2);
		handler.AppendLiteral("; GameOver=");
		handler.AppendFormatted(YesNo(sample.HasGameOver));
		stringBuilder6.Append(ref handler);
		stringBuilder2 = stringBuilder;
		StringBuilder stringBuilder7 = stringBuilder2;
		handler = new StringBuilder.AppendInterpolatedStringHandler(5, 1, stringBuilder2);
		handler.AppendLiteral("; 奖励=");
		handler.AppendFormatted(YesNo(sample.HasReward));
		stringBuilder7.Append(ref handler);
		stringBuilder2 = stringBuilder;
		StringBuilder stringBuilder8 = stringBuilder2;
		handler = new StringBuilder.AppendInterpolatedStringHandler(5, 1, stringBuilder2);
		handler.AppendLiteral("; 任务=");
		handler.AppendFormatted(YesNo(sample.HasQuest));
		stringBuilder8.Append(ref handler);
		stringBuilder2 = stringBuilder;
		StringBuilder stringBuilder9 = stringBuilder2;
		handler = new StringBuilder.AppendInterpolatedStringHandler(5, 1, stringBuilder2);
		handler.AppendLiteral("; 弹窗=");
		handler.AppendFormatted(YesNo(sample.HasPopup));
		stringBuilder9.Append(ref handler);
		stringBuilder2 = stringBuilder;
		StringBuilder stringBuilder10 = stringBuilder2;
		handler = new StringBuilder.AppendInterpolatedStringHandler(5, 1, stringBuilder2);
		handler.AppendLiteral("; 匹配=");
		handler.AppendFormatted(YesNo(sample.HasMatching));
		stringBuilder10.Append(ref handler);
		stringBuilder2 = stringBuilder;
		StringBuilder stringBuilder11 = stringBuilder2;
		handler = new StringBuilder.AppendInterpolatedStringHandler(5, 1, stringBuilder2);
		handler.AppendLiteral("; 局内=");
		handler.AppendFormatted(YesNo(sample.HasGameplay || sample.IsShop || sample.IsCombat));
		stringBuilder11.Append(ref handler);
		stringBuilder2 = stringBuilder;
		StringBuilder stringBuilder12 = stringBuilder2;
		handler = new StringBuilder.AppendInterpolatedStringHandler(5, 1, stringBuilder2);
		handler.AppendLiteral("; 对象=");
		handler.AppendFormatted(FormatDiagnosticObjects(sample.Objects, 4));
		stringBuilder12.Append(ref handler);
		if (!string.IsNullOrWhiteSpace(sample.Error))
		{
			stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder13 = stringBuilder2;
			handler = new StringBuilder.AppendInterpolatedStringHandler(8, 1, stringBuilder2);
			handler.AppendLiteral("; error=");
			handler.AppendFormatted(sample.Error);
			stringBuilder13.Append(ref handler);
		}
		return stringBuilder.ToString();
	}

	private static string FormatDiagnosticObjects(IReadOnlyList<UnityDiagnosticObject> objects, int maxObjects)
	{
		if (objects.Count == 0)
		{
			return "无";
		}
		List<string> list = objects.Take(Math.Max(1, maxObjects)).Select(FormatDiagnosticObject).ToList();
		if (objects.Count > list.Count)
		{
			list.Add($"等{objects.Count}个");
		}
		return string.Join(" | ", list);
	}

	private static string FormatDiagnosticObject(UnityDiagnosticObject item)
	{
		string value = ((item.Reasons.Count > 0) ? (string.Join("/", item.Reasons) + ":") : "");
		string value2 = (string.IsNullOrWhiteSpace(item.Name) ? "(未命名对象)" : item.Name);
		string value3 = (item.ActiveInHierarchy ? "active" : "inactive");
		string value4 = (string.IsNullOrWhiteSpace(item.Path) ? "" : (" " + Shorten(item.Path, 120)));
		string value5 = (string.IsNullOrWhiteSpace(item.Text) ? "" : (" text=" + Shorten(item.Text.ReplaceLineEndings(" "), 40)));
		string value6 = ((item.Components.Count == 0) ? "" : (" comps=" + Shorten(string.Join(",", item.Components.Select(ShortTypeName)), 90)));
		return $"{value}{value2}({value3}){value4}{value5}{value6}";
	}

	private static string ShortTypeName(string typeName)
	{
		string text = typeName ?? "";
		int num = text.LastIndexOf('.');
		if (num < 0 || num >= text.Length - 1)
		{
			return text;
		}
		string text2 = text;
		int num2 = num + 1;
		return text2.Substring(num2, text2.Length - num2);
	}

	private static string Shorten(string value, int maxLength)
	{
		if (string.IsNullOrWhiteSpace(value) || value.Length <= maxLength)
		{
			return value ?? "";
		}
		return value.Substring(0, Math.Max(1, maxLength - 3)) + "...";
	}

	private static string YesNo(bool value)
	{
		if (!value)
		{
			return "否";
		}
		return "是";
	}

	private async Task<bool> TryPressReleaseAsync(object selector, string componentContains, CancellationToken cancellationToken)
	{
		if (!(await _client.SendAsync("invokeMethod", new
		{
			selector = selector,
			componentContains = componentContains,
			method = "TriggerPress"
		}, 8000, cancellationToken)).Ok)
		{
			return false;
		}
		await Task.Delay(140, cancellationToken);
		return (await _client.SendAsync("invokeMethod", new
		{
			selector = selector,
			componentContains = componentContains,
			method = "TriggerRelease"
		}, 8000, cancellationToken)).Ok;
	}

	private async Task<bool> ClickObjectAsync(object selector, CancellationToken cancellationToken)
	{
		return (await _client.SendAsync("clickObject", new { selector }, 8000, cancellationToken)).Ok;
	}

	private void LogMessage(string message)
	{
		Log?.Invoke($"[{DateTime.Now:HH:mm:ss}] [导航] {message}");
	}
}
