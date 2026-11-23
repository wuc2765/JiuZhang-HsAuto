using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Configuration;
using HsAuto.Core.Models;
using HsAuto.Core.Monitoring;

namespace HsAuto.Core.Automation;

public sealed class HearthstoneNewcomerTutorialNavigator : IConstructedNavigator
{
	private enum RefreshStage
	{
		None,
		NeedReturnToMain,
		AwaitMainMenu,
		AwaitReentryLobby
	}

	private sealed record NewcomerPageState(bool ActiveGameplay, bool HasMainMenu, bool HasConstructedLobby, bool HasPlayButton, bool HasTutorialSkip, bool HasRewardScroll, string BoxState)
	{
		public static NewcomerPageState Empty { get; } = new NewcomerPageState(ActiveGameplay: false, HasMainMenu: false, HasConstructedLobby: false, HasPlayButton: false, HasTutorialSkip: false, HasRewardScroll: false, "");
	}

	private sealed record ApprenticeRewardStatus(bool Supported, bool LoggedIn, bool RewardTracksReady, int TrackCount, int DataModelUnclaimedCount, int ClaimableCount, int ChooseOneClaimableCount, bool IsComplete)
	{
		public static ApprenticeRewardStatus Empty { get; } = new ApprenticeRewardStatus(Supported: false, LoggedIn: false, RewardTracksReady: false, 0, 0, 0, 0, IsComplete: false);
	}

	private sealed record NewcomerQuestStatus(int QuestId, int Progress, int Quota);

	private const string MainMenuConstructedButtonPath = "/TheBox(Clone)/RootObject/TheBox_Outer/TheBox_CoverRight_mesh/TheBox_CenterDisk/TheBox_CenterDisk_mesh/FirstButton";

	private const string PlayButtonPath = "/Tournament(Clone)/DeckPickerTray(Clone)/Hierarchy_Details/Button_Play/Button_Play/InteractionController";

	private static readonly TimeSpan TraditionalEntryTimeout = TimeSpan.FromMinutes(2.0);

	private static readonly TimeSpan TraditionalEntryRetryInterval = TimeSpan.FromSeconds(5.0);

	private const int MaxTraditionalEntryAttempts = 15;

	private static readonly TimeSpan RewardCheckInterval = TimeSpan.FromSeconds(3.0);

	private static readonly TimeSpan DeckRefreshInterval = TimeSpan.FromSeconds(3.0);

	private static readonly TimeSpan InitialTutorialProbeWindow = TimeSpan.FromSeconds(15.0);

	private static readonly TimeSpan RewardPresentationHoldWindow = TimeSpan.FromSeconds(45.0);

	private static readonly TimeSpan RewardPresentationProbeWindow = TimeSpan.FromMinutes(2.0);

	private static readonly TimeSpan RewardPresentationSettleWindow = TimeSpan.FromSeconds(3.0);

	private static readonly TimeSpan PostApprenticeActionInterval = TimeSpan.FromSeconds(3.0);

	private const int ControlBoardQuestId = 660;

	private const int PurchasePackQuestId = 662;

	private static readonly int[] AutomaticPrerequisiteOrder = new int[5] { 662, 663, 666, 664, 665 };

	private readonly UnityBridgeClient _client;

	private readonly HearthstoneConstructedNavigator _settlementNavigator;

	private readonly HearthstoneMatchmakingMonitor _matchmakingMonitor;

	private readonly SemaphoreSlim _navigationGate = new SemaphoreSlim(1, 1);

	private DateTimeOffset _traditionalEntryRequestedAt = DateTimeOffset.MinValue;

	private DateTimeOffset _lastRewardCheckAt = DateTimeOffset.MinValue;

	private DateTimeOffset _lastDeckRefreshAt = DateTimeOffset.MinValue;

	private DateTimeOffset _suppressPlayUntil = DateTimeOffset.MinValue;

	private DateTimeOffset _tutorialSkipConfirmationUntil = DateTimeOffset.MinValue;

	private DateTimeOffset _initialTutorialProbeDeadline = DateTimeOffset.MinValue;

	private DateTimeOffset _rewardPresentationHoldUntil = DateTimeOffset.MinValue;

	private DateTimeOffset _rewardPresentationProbeUntil = DateTimeOffset.MinValue;

	private DateTimeOffset _rewardPresentationDismissedAt = DateTimeOffset.MinValue;

	private DateTimeOffset _lastPostApprenticeActionAt = DateTimeOffset.MinValue;

	private DateTimeOffset _guideRewardClaimSubmittedAt = DateTimeOffset.MinValue;

	private DateTimeOffset _setRotationReturnDeadline = DateTimeOffset.MinValue;

	private int _mainMenuStableSamples;

	private int _traditionalEntryAttempts;

	private int _lobbyStableSamples;

	private int _completionStableChecks;

	private int _missingApprenticeTrackStableChecks;

	private int _postApprenticeCompletionStableChecks;

	private int _rewardPopupStableChecks;

	private string _lastSelectedDeck = "";

	private IReadOnlyList<string> _cachedDecks = Array.Empty<string>();

	private bool _hasSeenApprenticeTrack;

	private bool _awaitingRewardConfirmation;

	private bool _rewardPresentationObserved;

	private bool _postApprenticeFlowActive;

	private bool _controlBoardQuestActive;

	private bool _setRotationEntrySubmitted;

	private bool _setRotationReturnSubmitted;

	private bool _hunterUnlocked;

	private DateTimeOffset _lastGraduationCheckAt = DateTimeOffset.MinValue;

	private DateTimeOffset _lastNormalQuestRefreshAt = DateTimeOffset.MinValue;

	private bool _graduationPending;

	private bool _graduationSkipPending;

	private string _controlBoardDeckName = "";

	private RefreshStage _refreshStage;

	private string? _blockingStatus;

	private int _matchmakingActivityState;

	public string? BlockingStatus => Volatile.Read(in _blockingStatus);

	public ClientConnectionState ConnectionState => _settlementNavigator.ConnectionState;

	public long MatchmakingObservationSequence => _matchmakingMonitor.MatchingObservationSequence;

	public long MatchStartRequestSequence => _matchmakingMonitor.MatchStartRequestSequence;

	public long PostGameTransitionProgressSequence => 0L;

	public bool PostGamePending => _settlementNavigator.PostGamePending;

	public MatchmakingActivityState MatchmakingActivityState => (MatchmakingActivityState)Volatile.Read(in _matchmakingActivityState);

	public bool TutorialCompleted { get; private set; }

	public Func<CancellationToken, Task<ApprenticeGraduationResult>>? ApprenticeGraduationCheck { get; set; }

	public bool ControlBoardQuestActive => _controlBoardQuestActive;

	public string ControlBoardDeckName => _controlBoardDeckName;

	public bool InitialTutorialProbePending { get; private set; } = true;

	public bool RequiresFrequentActiveProbe
	{
		get
		{
			if (!InitialTutorialProbePending)
			{
				return DateTimeOffset.Now < _rewardPresentationProbeUntil;
			}
			return true;
		}
	}

	public event Action<string>? Log;

	public event Action<ConstructedGameResult>? GameCompleted;

	public HearthstoneNewcomerTutorialNavigator(UnityBridgeClient client, int? processId = null, TimeSpan? matchmakingTimeout = null, bool enableStartScreenDismissal = true)
	{
		_client = client;
		_settlementNavigator = new HearthstoneConstructedNavigator(client, processId, matchmakingTimeout, enableStartScreenDismissal);
		_matchmakingMonitor = new HearthstoneMatchmakingMonitor(client, matchmakingTimeout ?? TraditionalEntryTimeout);
		_settlementNavigator.Log += LogMessage;
		_settlementNavigator.GameCompleted += (ConstructedGameResult result) =>
		{
			GameCompleted?.Invoke(result);
		};
		_matchmakingMonitor.Log += LogMessage;
	}

	public async Task<bool> TryPrepareConstructedAsync(ConstructedSettings settings, CancellationToken cancellationToken)
	{
		await _navigationGate.WaitAsync(cancellationToken);
		try
		{
			if (TutorialCompleted)
			{
				SetBlockingStatus("新手教程已完成，正在恢复账号原脚本模式");
				return false;
			}
			if (await _settlementNavigator.TryRecoverDisconnectedClientOnlyAsync(cancellationToken))
			{
				SetBlockingStatus(_settlementNavigator.BlockingStatus ?? "客户端离线，等待自动重启");
				return true;
			}
			bool flag = _graduationSkipPending;
			if (flag)
			{
				flag = await TryGraduateApprenticeAsync(cancellationToken);
			}
			if (flag)
			{
				return true;
			}
			if (DateTimeOffset.Now < _rewardPresentationProbeUntil && await TryHandleRewardPresentationAsync(await ReadPageStateAsync(cancellationToken), cancellationToken))
			{
				return true;
			}
			MatchmakingMonitorResult matchmakingMonitorResult = await _matchmakingMonitor.CheckAndRecoverAsync(cancellationToken);
			if (matchmakingMonitorResult.IsMatching)
			{
				SetMatchmakingActivityState(MatchmakingActivityState.Matching);
				SetBlockingStatus(matchmakingMonitorResult.RestartRequested ? ("匹配超时请求恢复：新手教程传统对战已连续匹配 " + HearthstoneMatchmakingMonitor.FormatElapsed(matchmakingMonitorResult.Elapsed) + "，重启炉石客户端和脚本") : ("新手教程匹配中 " + HearthstoneMatchmakingMonitor.FormatElapsed(matchmakingMonitorResult.Elapsed)));
				return matchmakingMonitorResult.RecoveryTriggered;
			}
			if (matchmakingMonitorResult.IsTransitioningToGame)
			{
				SetMatchmakingActivityState(MatchmakingActivityState.TransitioningToGame);
				SetBlockingStatus("新手教程已匹配到对手，等待进入对局");
				return false;
			}
			SetMatchmakingActivityState(MatchmakingActivityState.NotMatching);
			NewcomerPageState page = await ReadPageStateAsync(cancellationToken);
			if (await TryHandleRewardPresentationAsync(page, cancellationToken))
			{
				return true;
			}
			if (page.ActiveGameplay)
			{
				return await TryHandleActiveInitialTutorialAsync(page, cancellationToken);
			}
			ObserveStablePage(page);
			if (await TryDismissNewcomerTutorialAsync(cancellationToken))
			{
				return true;
			}
			if (await TryDismissNewcomerPopupLayersAsync(cancellationToken))
			{
				return true;
			}
			if (await _settlementNavigator.TryDismissPostGameLayerOnlyAsync(settings with
			{
				AutoClaimRewardTrack = false,
				AutoQueue = false
			}, cancellationToken, includeGenericRewardPopups: false))
			{
				SetBlockingStatus(_settlementNavigator.BlockingStatus ?? "清理新手教程结算弹窗");
				return true;
			}
			if (await TryDismissStartScreenAsync(cancellationToken))
			{
				return true;
			}
			if (page.HasMainMenu)
			{
				_setRotationEntrySubmitted = false;
				_setRotationReturnSubmitted = false;
				_setRotationReturnDeadline = DateTimeOffset.MinValue;
			}
			if (await TryHandleSetRotationTransitionAsync(page, cancellationToken))
			{
				return true;
			}
			if (!page.HasMainMenu && !page.HasConstructedLobby)
			{
				SetBlockingStatus("等待新手教程界面稳定");
				return false;
			}
			if (await TryGraduateApprenticeAsync(cancellationToken))
			{
				return true;
			}
			if (TutorialCompleted)
			{
				return false;
			}
			if (page.HasConstructedLobby)
			{
				_traditionalEntryRequestedAt = DateTimeOffset.MinValue;
				_traditionalEntryAttempts = 0;
				IReadOnlyList<string> decks = await ReadDeckNamesIfDueAsync(cancellationToken);
				ObserveHunterDeck(decks);
				if (await TryAdvanceRewardFlowAsync(page, cancellationToken))
				{
					return true;
				}
				if (TutorialCompleted)
				{
					return false;
				}
				if (_refreshStage == RefreshStage.NeedReturnToMain)
				{
					if (await TryReturnToMainMenuAsync(cancellationToken))
					{
						_refreshStage = RefreshStage.AwaitMainMenu;
						return true;
					}
					SetBlockingStatus("等待返回主界面刷新新职业");
					return false;
				}
				if (_refreshStage == RefreshStage.AwaitReentryLobby)
				{
					ObserveHunterDeck(decks);
					_refreshStage = RefreshStage.None;
					LogMessage(_hunterUnlocked ? "重新进入传统对战后已刷新到猎人套牌，后续奖励不再折返主界面。" : "已完成一次职业刷新，当前仍使用法师套牌。");
				}
				if (_refreshStage != RefreshStage.None)
				{
					SetBlockingStatus("等待刷新新手职业");
					return false;
				}
				if (ShouldHoldForRewardPresentation())
				{
					SetBlockingStatus("等待学徒奖励弹窗全部出现并关闭");
					return false;
				}
				if (_setRotationReturnSubmitted)
				{
					SetBlockingStatus("等待标准模式教学返回主界面");
					return true;
				}
				return await TrySelectDeckAndStartAsync(page, decks, cancellationToken);
			}
			if (await TryAdvanceRewardFlowAsync(page, cancellationToken))
			{
				_traditionalEntryRequestedAt = DateTimeOffset.MinValue;
				_traditionalEntryAttempts = 0;
				return true;
			}
			if (TutorialCompleted)
			{
				return false;
			}
			if (_refreshStage == RefreshStage.AwaitMainMenu)
			{
				_refreshStage = RefreshStage.AwaitReentryLobby;
				_mainMenuStableSamples = 0;
			}
			return await TryEnterTraditionalFromStableMainMenuAsync(cancellationToken);
		}
		finally
		{
			_navigationGate.Release();
		}
	}

	public async Task<bool> TryHandleConfirmedGameOverAsync(ConstructedSettings settings, CancellationToken cancellationToken)
	{
		await _navigationGate.WaitAsync(cancellationToken);
		try
		{
			_matchmakingMonitor.ResetForConfirmedGameOver();
			_lastRewardCheckAt = DateTimeOffset.MinValue;
			_completionStableChecks = 0;
			SetBlockingStatus("新手教程结算处理中");
			if (await TryDismissNewcomerPopupLayersAsync(cancellationToken))
			{
				return true;
			}
			if (await _settlementNavigator.TryDismissPostGameLayerOnlyAsync(settings with
			{
				AutoClaimRewardTrack = false,
				AutoQueue = false
			}, cancellationToken, includeGenericRewardPopups: false))
			{
				return true;
			}
			return false;
		}
		finally
		{
			_navigationGate.Release();
		}
	}

	public async Task<bool> TryRecoverDisconnectedClientOnlyAsync(CancellationToken cancellationToken)
	{
		if (RequiresFrequentActiveProbe)
		{
			NewcomerPageState page = await ReadPageStateAsync(cancellationToken);
			if (await TryHandleRewardPresentationAsync(page, cancellationToken))
			{
				return true;
			}
			if (page.ActiveGameplay)
			{
				return await TryHandleActiveInitialTutorialAsync(page, cancellationToken);
			}
		}
		bool flag = await _settlementNavigator.TryRecoverDisconnectedClientOnlyAsync(cancellationToken);
		if (flag)
		{
			SetBlockingStatus(_settlementNavigator.BlockingStatus ?? "客户端离线，等待自动重启");
		}
		return flag;
	}

	private async Task<bool> TryHandleActiveInitialTutorialAsync(NewcomerPageState page, CancellationToken cancellationToken)
	{
		if (!InitialTutorialProbePending)
		{
			ClearBlockingStatus();
			return false;
		}
		DateTimeOffset now = DateTimeOffset.Now;
		if (_initialTutorialProbeDeadline == DateTimeOffset.MinValue)
		{
			_initialTutorialProbeDeadline = now.Add(InitialTutorialProbeWindow);
		}
		bool flag = page.HasTutorialSkip || now < _tutorialSkipConfirmationUntil;
		if (flag)
		{
			flag = await TryDismissNewcomerTutorialAsync(cancellationToken);
		}
		if (flag)
		{
			return true;
		}
		if (now < _initialTutorialProbeDeadline)
		{
			SetBlockingStatus("等待识别初始教学跳过按钮");
			return true;
		}
		InitialTutorialProbePending = false;
		ClearBlockingStatus();
		LogMessage("活跃对局连续 15 秒未出现初始教学跳过按钮，恢复普通对局低频断线检查。");
		return false;
	}

	private async Task<bool> TryHandleSetRotationTransitionAsync(NewcomerPageState page, CancellationToken cancellationToken)
	{
		if (_setRotationReturnSubmitted)
		{
			if (DateTimeOffset.Now < _setRotationReturnDeadline)
			{
				SetBlockingStatus("等待标准模式教学返回主界面");
				return true;
			}
			_setRotationReturnSubmitted = false;
			_setRotationReturnDeadline = DateTimeOffset.MinValue;
		}
		if (page.HasConstructedLobby && _setRotationEntrySubmitted)
		{
			BridgeResponse bridgeResponse = await _client.SendAsync("returnNewcomerToMainMenu", new { }, 8000, cancellationToken);
			if (bridgeResponse.Ok && ReadBool(bridgeResponse.Data, "pending"))
			{
				_setRotationReturnSubmitted = true;
				_setRotationReturnDeadline = DateTimeOffset.Now.AddSeconds(15.0);
				SetBlockingStatus("确认标准模式教学并返回主界面");
				return true;
			}
			if (bridgeResponse.Ok && ReadBool(bridgeResponse.Data, "returned"))
			{
				_setRotationReturnSubmitted = true;
				_setRotationReturnDeadline = DateTimeOffset.Now.AddSeconds(15.0);
				SetBlockingStatus("返回主界面刷新标准模式");
				return true;
			}
		}
		if (page.HasMainMenu || page.HasConstructedLobby)
		{
			return false;
		}
		BridgeResponse bridgeResponse2 = await _client.SendAsync("returnNewcomerToMainMenu", new { }, 8000, cancellationToken);
		if (!bridgeResponse2.Ok || !ReadBool(bridgeResponse2.Data, "visible"))
		{
			return false;
		}
		if (string.Equals(ReadString(bridgeResponse2.Data, "stage"), "EnterSetRotationTutorial", StringComparison.OrdinalIgnoreCase) && !ReadBool(bridgeResponse2.Data, "returned") && !string.IsNullOrWhiteSpace(ReadString(bridgeResponse2.Data, "method")))
		{
			_setRotationEntrySubmitted = true;
			SetBlockingStatus("进入标准模式教学确认页");
			LogMessage("检测到 SET_ROTATION 标准模式过渡页，已通过 SetRotationButton 内部事件进入确认流程。");
			return true;
		}
		SetBlockingStatus("处理标准模式教学过渡页");
		return true;
	}

	private async Task<bool> TryAdvanceRewardFlowAsync(NewcomerPageState page, CancellationToken cancellationToken)
	{
		RefreshStage refreshStage = _refreshStage;
		if ((uint)(refreshStage - 1) <= 1u)
		{
			return false;
		}
		DateTimeOffset now = DateTimeOffset.Now;
		if (now - _lastRewardCheckAt < RewardCheckInterval)
		{
			return _postApprenticeFlowActive;
		}
		_lastRewardCheckAt = now;
		ApprenticeRewardStatus apprenticeRewardStatus = await ReadApprenticeRewardStatusAsync(cancellationToken);
		if (!apprenticeRewardStatus.Supported || !apprenticeRewardStatus.LoggedIn)
		{
			if (_hasSeenApprenticeTrack)
			{
				SetBlockingStatus("等待学徒奖励状态刷新");
			}
			return false;
		}
		if (IsConfirmedMissingApprenticeTrack(apprenticeRewardStatus.Supported, apprenticeRewardStatus.LoggedIn, apprenticeRewardStatus.RewardTracksReady, apprenticeRewardStatus.TrackCount))
		{
			_missingApprenticeTrackStableChecks++;
			if (_missingApprenticeTrackStableChecks < 2)
			{
				SetBlockingStatus("复核当前账号是否存在学徒通行证");
				return false;
			}
			BridgeResponse bridgeResponse = await _client.SendAsync("newcomerPrerequisiteStatus", new { }, 12000, cancellationToken);
			if (!CanActivateMissingTrackPostApprenticeFlow(bridgeResponse.Ok, ReadBool(bridgeResponse.Data, "supported"), ReadBool(bridgeResponse.Data, "gateReady")))
			{
				SetBlockingStatus("尚未确认学徒满级全领和普通通行证解锁，继续学徒流程");
				return false;
			}
			_postApprenticeFlowActive = true;
			SetBlockingStatus("未发现学徒通行证，复核新手前置任务");
			LogMessage("奖励数据已就绪且连续确认没有学徒通行证；转入前置任务和日/周任务刷新检查。");
			return await TryAdvancePostApprenticeFlowAsync(page, cancellationToken);
		}
		_missingApprenticeTrackStableChecks = 0;
		if (apprenticeRewardStatus.TrackCount == 0)
		{
			SetBlockingStatus("等待学徒通行证数据就绪");
			return false;
		}
		_hasSeenApprenticeTrack = true;
		if (apprenticeRewardStatus.ClaimableCount > 0 || apprenticeRewardStatus.ChooseOneClaimableCount > 0)
		{
			int num = await ClaimApprenticeRewardsAsync(cancellationToken);
			if (num > 0)
			{
				_awaitingRewardConfirmation = true;
				BeginRewardPresentationWatch();
				_completionStableChecks = 0;
				SetBlockingStatus($"已提交领取 {num} 个学徒奖励，等待服务器确认");
				LogMessage($"已通过 UnityBridge 仅领取学徒路线奖励 {num} 个；不会领取普通或战棋通行证。");
				return true;
			}
			SetBlockingStatus("等待领取学徒奖励");
			return false;
		}
		if (_awaitingRewardConfirmation)
		{
			_awaitingRewardConfirmation = false;
			if (!_hunterUnlocked)
			{
				_refreshStage = (page.HasConstructedLobby ? RefreshStage.NeedReturnToMain : RefreshStage.AwaitReentryLobby);
				LogMessage("学徒奖励已由服务器确认，准备返回主界面再进入传统对战刷新职业。");
				return false;
			}
			LogMessage("学徒奖励已由服务器确认；猎人已出现，直接继续下一局。");
		}
		if (!apprenticeRewardStatus.IsComplete || apprenticeRewardStatus.DataModelUnclaimedCount > 0)
		{
			_completionStableChecks = 0;
			return false;
		}
		if (!_hunterUnlocked && _refreshStage == RefreshStage.None)
		{
			_refreshStage = (page.HasConstructedLobby ? RefreshStage.NeedReturnToMain : RefreshStage.AwaitReentryLobby);
			SetBlockingStatus("学徒路线已满级，最后刷新一次已领取职业");
			return false;
		}
		_completionStableChecks++;
		if (_completionStableChecks < 2)
		{
			SetBlockingStatus("复核学徒奖励已全部领取");
			return false;
		}
		_postApprenticeFlowActive = true;
		_completionStableChecks = 0;
		SetBlockingStatus("学徒路线已完成，开始处理新手前置任务");
		LogMessage("学徒路线已满级且奖励全部领取；仅在此之后开始检查新手前置任务。");
		return await TryAdvancePostApprenticeFlowAsync(page, cancellationToken);
	}

	private async Task<bool> TryAdvancePostApprenticeFlowAsync(NewcomerPageState page, CancellationToken cancellationToken)
	{
		if (ApprenticeGraduationCheck != null)
		{
			await TryGraduateApprenticeAsync(cancellationToken);
			if (!TutorialCompleted && string.IsNullOrEmpty(BlockingStatus))
			{
				SetBlockingStatus("等待学徒奖励领取和跳过确认");
			}
			return !TutorialCompleted;
		}
		if (!_postApprenticeFlowActive)
		{
			return false;
		}
		DateTimeOffset now = DateTimeOffset.Now;
		if (now - _lastPostApprenticeActionAt < PostApprenticeActionInterval)
		{
			return true;
		}
		_lastPostApprenticeActionAt = now;
		BridgeResponse statusResponse = await _client.SendAsync("newcomerPrerequisiteStatus", new { }, 12000, cancellationToken);
		if (!statusResponse.Ok || !ReadBool(statusResponse.Data, "supported") || !ReadBool(statusResponse.Data, "gateReady"))
		{
			SetBlockingStatus("等待学徒奖励完成、普通通行证解锁和任务数据稳定");
			return true;
		}
		IReadOnlyList<NewcomerQuestStatus> source = ReadNewcomerQuestStatuses(statusResponse.Data);
		NewcomerQuestStatus[] activeQuests = source.Where((NewcomerQuestStatus quest) => quest.Quota <= 0 || quest.Progress < quest.Quota).ToArray();
		_controlBoardQuestActive = activeQuests.Any((NewcomerQuestStatus quest) => quest.QuestId == 660);
		BridgeResponse loaner = await _client.SendAsync("newcomerLoanerDeckStatus", new { }, 10000, cancellationToken);
		if (loaner.Ok && !ReadBool(loaner.Data, "alreadyClaimed") && ShouldClaimNewcomerShamanLoaner(ReadBool(loaner.Data, "ready"), ReadInt(loaner.Data, "claimedTemplateId"), ReadBool(loaner.Data, "canClaimNow"), ReadInt(loaner.Data, "shamanTemplateId")))
		{
			BridgeResponse bridgeResponse = await _client.SendAsync("claimNewcomerShamanLoanerDeck", new { }, 15000, cancellationToken);
			SetBlockingStatus(bridgeResponse.Ok ? "领取备阵萨满借用套牌" : "等待领取备阵萨满借用套牌");
			LogMessage(bridgeResponse.Ok ? "已提交领取含闪电风暴的备阵萨满借用套牌。" : ("备阵萨满借用套牌领取失败：" + bridgeResponse.Error));
			_rewardPopupStableChecks = 0;
			return true;
		}
		BridgeResponse guideStatus = await _client.SendAsync("newcomerTavernGuideRewardStatus", new { }, 10000, cancellationToken);
		if (guideStatus.Ok && ReadInt(guideStatus.Data, "pendingRewardCount") > 0)
		{
			BridgeResponse bridgeResponse2 = await _client.SendAsync("dismissRewardPopup", new { }, 8000, cancellationToken);
			if (bridgeResponse2.Ok && (ReadBool(bridgeResponse2.Data, "visible") || ReadBool(bridgeResponse2.Data, "dismissed")))
			{
				_guideRewardClaimSubmittedAt = DateTimeOffset.MinValue;
				_rewardPopupStableChecks = 0;
				SetBlockingStatus("关闭旅店指南体系奖励弹窗");
				return true;
			}
			if (_guideRewardClaimSubmittedAt != DateTimeOffset.MinValue && now - _guideRewardClaimSubmittedAt < TimeSpan.FromSeconds(10.0))
			{
				SetBlockingStatus("等待旅店指南体系奖励弹窗出现");
				return true;
			}
			BridgeResponse bridgeResponse3 = await _client.SendAsync("claimNewcomerTavernGuideRewards", new
			{
				maxClaims = 40
			}, 15000, cancellationToken);
			SetBlockingStatus(bridgeResponse3.Ok ? "领取旅店指南体系完成奖励" : "等待领取旅店指南体系完成奖励");
			LogMessage(bridgeResponse3.Ok ? "已提交领取全部可用的旅店指南体系完成奖励，等待连续奖励弹窗关闭。" : ("旅店指南体系完成奖励领取失败：" + bridgeResponse3.Error));
			_guideRewardClaimSubmittedAt = (bridgeResponse3.Ok ? now : DateTimeOffset.MinValue);
			_rewardPopupStableChecks = 0;
			return true;
		}
		if (ReadInt(statusResponse.Data, "normalRewardClaimableCount") > 0)
		{
			BridgeResponse bridgeResponse4 = await _client.SendAsync("claimRewardTrackRewards", new
			{
				maxClaims = 120,
				claimChooseOne = true,
				includeApprenticeTracks = false,
				onlyTrackType = 1,
				maxRewards = 240
			}, 20000, cancellationToken);
			SetBlockingStatus(bridgeResponse4.Ok ? "领取普通通行证奖励" : "等待领取普通通行证奖励");
			LogMessage(bridgeResponse4.Ok ? $"已提交领取普通通行证奖励 {ReadInt(bridgeResponse4.Data, "claimedCount")} 个。" : ("普通通行证奖励领取失败：" + bridgeResponse4.Error));
			_rewardPopupStableChecks = 0;
			return true;
		}
		bool flag = false;
		bool waitingForStore = false;
		int[] automaticPrerequisiteOrder = AutomaticPrerequisiteOrder;
		foreach (int questId in automaticPrerequisiteOrder)
		{
			NewcomerQuestStatus newcomerQuestStatus = activeQuests.FirstOrDefault((NewcomerQuestStatus item) => item.QuestId == questId);
			if ((object)newcomerQuestStatus == null)
			{
				continue;
			}
			if (questId == 662 && !IsNewcomerStoreReadyForPurchase(ReadBool(statusResponse.Data, "storeOpen"), ReadBool(statusResponse.Data, "goldPurchasesEnabled"), ReadBool(statusResponse.Data, "storeTransactionInProgress"), ReadBool(statusResponse.Data, "goldAvailable")))
			{
				waitingForStore = true;
				flag = true;
				continue;
			}
			BridgeResponse bridgeResponse5 = await _client.SendAsync("newcomerPrerequisiteAction", new
			{
				questId = questId,
				expectedProgress = newcomerQuestStatus.Progress
			}, 20000, cancellationToken);
			if (bridgeResponse5.Ok)
			{
				SetBlockingStatus($"处理新手前置任务 {questId}");
				LogMessage($"已提交新手前置任务 {questId} 的内部完成动作，等待服务器确认。");
				_rewardPopupStableChecks = 0;
				return true;
			}
			SetBlockingStatus($"等待新手前置任务 {questId} 可执行");
			LogMessage($"新手前置任务 {questId} 暂不能执行：{bridgeResponse5.Error}");
			flag = true;
		}
		if (_controlBoardQuestActive)
		{
			if (!loaner.Ok || !ReadBool(loaner.Data, "ready"))
			{
				SetBlockingStatus("等待备阵萨满借用套牌数据");
				return true;
			}
			int num2 = ReadInt(loaner.Data, "claimedTemplateId");
			if (!ReadBool(loaner.Data, "alreadyClaimed") && num2 <= 0)
			{
				SetBlockingStatus("等待备阵萨满借用套牌领取结果");
				return true;
			}
			_controlBoardDeckName = ReadString(loaner.Data, "claimedDeckName");
			if (string.IsNullOrWhiteSpace(_controlBoardDeckName))
			{
				_controlBoardDeckName = ReadString(loaner.Data, "shamanDeckName");
			}
			SetBlockingStatus(string.IsNullOrWhiteSpace(_controlBoardDeckName) ? "等待备阵萨满套牌出现在套牌列表" : ("控制场面任务使用套牌：" + _controlBoardDeckName));
			return false;
		}
		if (flag || activeQuests.Length != 0)
		{
			SetBlockingStatus(waitingForStore ? "等待商店开启并完成金币与商品数据加载" : "等待尚未满足条件的新手前置任务");
			return true;
		}
		_controlBoardDeckName = "";
		if (guideStatus.Ok && ReadInt(guideStatus.Data, "pendingRewardCount") > 0)
		{
			_rewardPopupStableChecks = 0;
			return true;
		}
		BridgeResponse bridgeResponse6 = await _client.SendAsync("dismissRewardPopup", new { }, 8000, cancellationToken);
		if (bridgeResponse6.Ok && (ReadBool(bridgeResponse6.Data, "visible") || ReadBool(bridgeResponse6.Data, "dismissed")))
		{
			_rewardPopupStableChecks = 0;
			SetBlockingStatus("关闭新手任务奖励弹窗");
			return true;
		}
		_rewardPopupStableChecks++;
		if (_rewardPopupStableChecks < 3)
		{
			SetBlockingStatus("复核所有新手奖励弹窗已关闭");
			return true;
		}
		_postApprenticeCompletionStableChecks++;
		if (_postApprenticeCompletionStableChecks < 2)
		{
			SetBlockingStatus("复核新手前置任务已全部清空");
			return true;
		}
		if ((!ReadBool(statusResponse.Data, "hasDailyQuest") || !ReadBool(statusResponse.Data, "hasWeeklyQuest")) && (!guideStatus.Ok || !ReadBool(guideStatus.Data, "ready") || ReadBool(guideStatus.Data, "active")))
		{
			if (now - _lastNormalQuestRefreshAt >= TimeSpan.FromSeconds(20.0))
			{
				BridgeResponse bridgeResponse7 = await _client.SendAsync("refreshNewcomerQuests", new { }, 10000, cancellationToken);
				_lastNormalQuestRefreshAt = now;
				LogMessage(bridgeResponse7.Ok ? "已请求服务器刷新正常日常和周常任务，等待确认。" : ("正常任务刷新暂未完成：" + bridgeResponse7.Error));
			}
			SetBlockingStatus("等待普通通行证日常和周常任务解锁");
			return true;
		}
		TutorialCompleted = true;
		SetBlockingStatus("新手教程已完成，正在恢复账号原脚本模式");
		LogMessage("学徒奖励、普通通行证、全部新手前置任务、体系卡包奖励和奖励弹窗均已处理；账号已进入正常模式。");
		return false;
	}

	private static IReadOnlyList<NewcomerQuestStatus> ReadNewcomerQuestStatuses(JsonElement data)
	{
		if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("prerequisiteQuests", out var value) || value.ValueKind != JsonValueKind.Array)
		{
			return Array.Empty<NewcomerQuestStatus>();
		}
		return (from quest in value.EnumerateArray()
			select new NewcomerQuestStatus(ReadInt(quest, "QuestId"), ReadInt(quest, "Progress"), ReadInt(quest, "Quota")) into quest
			where quest.QuestId > 0
			select quest).ToArray();
	}

	private static bool IsNewcomerStoreReadyForPurchase(bool storeOpen, bool goldPurchasesEnabled, bool transactionInProgress, bool goldAvailable)
	{
		return ((storeOpen & goldPurchasesEnabled) && !transactionInProgress) & goldAvailable;
	}

	private static bool ShouldClaimNewcomerShamanLoaner(bool ready, int claimedTemplateId, bool canClaimNow, int shamanTemplateId)
	{
		if ((ready && claimedTemplateId <= 0) & canClaimNow)
		{
			return shamanTemplateId > 0;
		}
		return false;
	}

	private void BeginRewardPresentationWatch()
	{
		DateTimeOffset now = DateTimeOffset.Now;
		_rewardPresentationHoldUntil = now.Add(RewardPresentationHoldWindow);
		_rewardPresentationProbeUntil = now.Add(RewardPresentationProbeWindow);
		_rewardPresentationDismissedAt = DateTimeOffset.MinValue;
		_rewardPresentationObserved = false;
	}

	private async Task<bool> TryHandleRewardPresentationAsync(NewcomerPageState page, CancellationToken cancellationToken)
	{
		DateTimeOffset now = DateTimeOffset.Now;
		if (page.HasRewardScroll)
		{
			_rewardPresentationObserved = true;
			_rewardPresentationDismissedAt = DateTimeOffset.MinValue;
			BridgeResponse bridgeResponse = await _client.SendAsync("dismissRewardScrollPopup", new { }, 8000, cancellationToken);
			if (!bridgeResponse.Ok || !ReadBool(bridgeResponse.Data, "visible"))
			{
				SetBlockingStatus("等待关闭延迟出现的学徒奖励弹窗");
				return true;
			}
			if (ReadBool(bridgeResponse.Data, "dismissed"))
			{
				_rewardPresentationDismissedAt = now;
				SetBlockingStatus("关闭延迟出现的学徒奖励弹窗");
				LogMessage("已通过 RewardScroll 精确内部事件关闭延迟出现的学徒奖励弹窗。");
			}
			else
			{
				SetBlockingStatus("学徒奖励弹窗仍可见，继续重试");
			}
			return true;
		}
		if (_rewardPresentationObserved && _rewardPresentationDismissedAt != DateTimeOffset.MinValue && now - _rewardPresentationDismissedAt >= RewardPresentationSettleWindow)
		{
			_rewardPresentationHoldUntil = DateTimeOffset.MinValue;
			_rewardPresentationProbeUntil = DateTimeOffset.MinValue;
			_rewardPresentationDismissedAt = DateTimeOffset.MinValue;
			_rewardPresentationObserved = false;
			LogMessage("延迟学徒奖励弹窗已连续确认消失，允许进入下一局。");
			return false;
		}
		if (_rewardPresentationProbeUntil != DateTimeOffset.MinValue && now >= _rewardPresentationProbeUntil)
		{
			_rewardPresentationHoldUntil = DateTimeOffset.MinValue;
			_rewardPresentationProbeUntil = DateTimeOffset.MinValue;
			_rewardPresentationDismissedAt = DateTimeOffset.MinValue;
			_rewardPresentationObserved = false;
		}
		return false;
	}

	private bool ShouldHoldForRewardPresentation()
	{
		DateTimeOffset now = DateTimeOffset.Now;
		if (_rewardPresentationObserved)
		{
			if (!(_rewardPresentationDismissedAt == DateTimeOffset.MinValue))
			{
				return now - _rewardPresentationDismissedAt < RewardPresentationSettleWindow;
			}
			return true;
		}
		return now < _rewardPresentationHoldUntil;
	}

	private async Task<bool> TrySelectDeckAndStartAsync(NewcomerPageState page, IReadOnlyList<string> decks, CancellationToken cancellationToken)
	{
		string targetDeck = (_controlBoardQuestActive ? SelectControlBoardDeck(decks, _controlBoardDeckName) : SelectNewcomerDeck(decks, _hunterUnlocked));
		if (string.IsNullOrWhiteSpace(targetDeck))
		{
			SetBlockingStatus(_controlBoardQuestActive ? "等待备阵萨满套牌出现在标准模式套牌列表" : "等待新手套牌出现");
			return false;
		}
		if (!string.Equals(_lastSelectedDeck, targetDeck, StringComparison.CurrentCultureIgnoreCase))
		{
			if (!(await _client.SendAsync("constructedSelectDeck", new
			{
				deckName = targetDeck,
				deckIndex = -1
			}, 8000, cancellationToken)).Ok)
			{
				SetBlockingStatus("等待选择新手套牌：" + targetDeck);
				return false;
			}
			_lastSelectedDeck = targetDeck;
			_lobbyStableSamples = 0;
			SetBlockingStatus("已选择新手套牌：" + targetDeck);
			LogMessage(_controlBoardQuestActive ? ("控制场面任务已选择备阵萨满套牌：" + targetDeck) : ("新手教程已选择" + (_hunterUnlocked ? "猎人" : "法师") + "套牌：" + targetDeck));
			return true;
		}
		if (!page.HasPlayButton || _lobbyStableSamples < 2 || DateTimeOffset.Now < _suppressPlayUntil)
		{
			SetBlockingStatus("等待新手对战页面稳定");
			return false;
		}
		if (await TryGraduateApprenticeAsync(cancellationToken, force: true))
		{
			return true;
		}
		if (TutorialCompleted)
		{
			return false;
		}
		if (!(await _client.SendAsync("clickObject", new
		{
			selector = new
			{
				path = "/Tournament(Clone)/DeckPickerTray(Clone)/Hierarchy_Details/Button_Play/Button_Play/InteractionController"
			}
		}, 8000, cancellationToken)).Ok)
		{
			SetBlockingStatus("等待点击新手传统对战开始按钮");
			return false;
		}
		_suppressPlayUntil = DateTimeOffset.Now.AddSeconds(25.0);
		_matchmakingMonitor.MarkMatchStartRequested();
		SetMatchmakingActivityState(MatchmakingActivityState.Matching);
		SetBlockingStatus("新手教程传统对战匹配中");
		LogMessage("已点击与普通传统模式相同的开始按钮，进入新手路线匹配。");
		return true;
	}

	private async Task<bool> TryGraduateApprenticeAsync(CancellationToken ct, bool force = false)
	{
		if (ApprenticeGraduationCheck == null)
		{
			return false;
		}
		if (!force && DateTimeOffset.Now - _lastGraduationCheckAt < RewardCheckInterval)
		{
			return _graduationPending;
		}
		_lastGraduationCheckAt = DateTimeOffset.Now;
		ApprenticeGraduationResult apprenticeGraduationResult = await ApprenticeGraduationCheck(ct);
		_graduationSkipPending = apprenticeGraduationResult.SkipRequestPending || apprenticeGraduationResult.RestartRequired;
		_graduationPending = !apprenticeGraduationResult.Completed && !apprenticeGraduationResult.ContinueTutorial && !apprenticeGraduationResult.ActiveGameplay;
		if (apprenticeGraduationResult.Completed)
		{
			TutorialCompleted = true;
			SetBlockingStatus("学徒阶段已完成，正在恢复账号原脚本模式");
			LogMessage("已确认学徒毕业、前置奖励和正常任务交接完成，恢复原脚本。");
		}
		else if (_graduationPending)
		{
			SetBlockingStatus(apprenticeGraduationResult.Reason);
		}
		return _graduationPending;
	}

	private static string SelectControlBoardDeck(IReadOnlyList<string> decks, string preferredName)
	{
		if (decks.Count == 0)
		{
			return "";
		}
		if (!string.IsNullOrWhiteSpace(preferredName))
		{
			string text = decks.FirstOrDefault((string name) => string.Equals(name, preferredName, StringComparison.CurrentCultureIgnoreCase));
			if (!string.IsNullOrWhiteSpace(text))
			{
				return text;
			}
		}
		return decks.FirstOrDefault((string name) => name.Contains("备阵萨满", StringComparison.CurrentCultureIgnoreCase) || name.Contains("萨满祭司", StringComparison.CurrentCultureIgnoreCase) || name.Contains("Shaman", StringComparison.OrdinalIgnoreCase)) ?? "";
	}

	private async Task<bool> TryEnterTraditionalFromStableMainMenuAsync(CancellationToken cancellationToken)
	{
		DateTimeOffset now = DateTimeOffset.Now;
		if (_traditionalEntryRequestedAt != DateTimeOffset.MinValue)
		{
			if (now - _traditionalEntryRequestedAt < TraditionalEntryRetryInterval)
			{
				SetBlockingStatus($"等待进入新手传统对战（第 {_traditionalEntryAttempts}/{15} 次）");
				return false;
			}
			if (_traditionalEntryAttempts >= 15)
			{
				SetBlockingStatus($"菜单入口长时间无响应，立即重启客户端（新手教程传统对战连续尝试 {15} 次）");
				LogMessage($"传统对战入口连续尝试 {15} 次仍停留主界面，" + "判定首次模式弹窗未触发并请求重启炉石客户端和脚本。");
				return true;
			}
		}
		if (_mainMenuStableSamples < 3)
		{
			SetBlockingStatus($"等待主界面稳定（{_mainMenuStableSamples}/3）");
			return false;
		}
		if (!(await TryPressMainMenuConstructedButtonAsync(cancellationToken)))
		{
			SetBlockingStatus("等待点击主界面传统对战");
			return false;
		}
		_traditionalEntryRequestedAt = now;
		_traditionalEntryAttempts++;
		_mainMenuStableSamples = 0;
		SetBlockingStatus($"等待进入新手传统对战（第 {_traditionalEntryAttempts}/{15} 次）");
		LogMessage($"主界面已稳定，第 {_traditionalEntryAttempts}/{15} 次点击传统对战入口。");
		return true;
	}

	private async Task<bool> TryPressMainMenuConstructedButtonAsync(CancellationToken cancellationToken)
	{
		var selector = new
		{
			path = "/TheBox(Clone)/RootObject/TheBox_Outer/TheBox_CoverRight_mesh/TheBox_CenterDisk/TheBox_CenterDisk_mesh/FirstButton"
		};
		if (!(await _client.SendAsync("invokeMethod", new
		{
			selector = selector,
			componentContains = "BoxScrollButton",
			method = "TriggerOver"
		}, 8000, cancellationToken)).Ok)
		{
			return false;
		}
		await Task.Delay(700, cancellationToken);
		if (!(await _client.SendAsync("invokeMethod", new
		{
			selector = selector,
			componentContains = "BoxScrollButton",
			method = "TriggerPress"
		}, 8000, cancellationToken)).Ok)
		{
			return false;
		}
		await Task.Delay(120, cancellationToken);
		return (await _client.SendAsync("invokeMethod", new
		{
			selector = selector,
			componentContains = "BoxScrollButton",
			method = "TriggerRelease"
		}, 8000, cancellationToken)).Ok;
	}

	private async Task<IReadOnlyList<string>> ReadDeckNamesIfDueAsync(CancellationToken cancellationToken)
	{
		DateTimeOffset now = DateTimeOffset.Now;
		if (now - _lastDeckRefreshAt < DeckRefreshInterval)
		{
			return _cachedDecks;
		}
		_lastDeckRefreshAt = now;
		BridgeResponse bridgeResponse = await _client.SendAsync("constructedDecks", new { }, 8000, cancellationToken);
		if (!bridgeResponse.Ok || bridgeResponse.Data.ValueKind != JsonValueKind.Object || !bridgeResponse.Data.TryGetProperty("decks", out var value) || value.ValueKind != JsonValueKind.Array)
		{
			return _cachedDecks;
		}
		_cachedDecks = (from deck in value.EnumerateArray()
			select ReadString(deck, "name") into name
			where !string.IsNullOrWhiteSpace(name)
			select name).Distinct(StringComparer.CurrentCultureIgnoreCase).ToArray();
		return _cachedDecks;
	}

	public static string SelectNewcomerDeck(IReadOnlyList<string> decks, bool hunterUnlocked)
	{
		if (decks.Count == 0)
		{
			return "";
		}
		string text = decks.FirstOrDefault(IsHunterDeck);
		if (hunterUnlocked && !string.IsNullOrWhiteSpace(text))
		{
			return text;
		}
		string text2 = decks.FirstOrDefault((string name) => name.Contains("法师", StringComparison.CurrentCultureIgnoreCase) || name.Contains("Mage", StringComparison.OrdinalIgnoreCase));
		if (string.IsNullOrWhiteSpace(text2))
		{
			return decks[0];
		}
		return text2;
	}

	private void ObserveHunterDeck(IReadOnlyList<string> decks)
	{
		if (!_hunterUnlocked && decks.Any(IsHunterDeck))
		{
			_hunterUnlocked = true;
			_refreshStage = RefreshStage.None;
			_lastSelectedDeck = "";
			LogMessage("已检测到猎人职业套牌；从本局起固定使用猎人，后续领取奖励不再返回主界面刷新。");
		}
	}

	private static bool IsHunterDeck(string name)
	{
		if (!name.Contains("猎人", StringComparison.CurrentCultureIgnoreCase))
		{
			return name.Contains("Hunter", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private async Task<ApprenticeRewardStatus> ReadApprenticeRewardStatusAsync(CancellationToken cancellationToken)
	{
		BridgeResponse bridgeResponse = await _client.SendAsync("rewardTrackStatus", new
		{
			includeApprenticeTracks = true,
			onlyTrackType = 8,
			maxRewards = 120
		}, 12000, cancellationToken);
		if (!bridgeResponse.Ok)
		{
			return ApprenticeRewardStatus.Empty;
		}
		bool flag = false;
		if (bridgeResponse.Data.ValueKind == JsonValueKind.Object && bridgeResponse.Data.TryGetProperty("tracks", out var value) && value.ValueKind == JsonValueKind.Array)
		{
			foreach (JsonElement item in value.EnumerateArray())
			{
				if (ReadInt(item, "typeValue") == 8)
				{
					flag |= ReadBool(item, "isComplete");
				}
			}
		}
		return new ApprenticeRewardStatus(ReadBool(bridgeResponse.Data, "supported"), ReadBool(bridgeResponse.Data, "loggedIn"), ReadBool(bridgeResponse.Data, "rewardTracksReady"), ReadInt(bridgeResponse.Data, "trackCount"), ReadInt(bridgeResponse.Data, "dataModelUnclaimedCount"), ReadInt(bridgeResponse.Data, "claimableCount"), ReadInt(bridgeResponse.Data, "chooseOneClaimableCount"), flag);
	}

	private static bool IsConfirmedMissingApprenticeTrack(bool supported, bool loggedIn, bool rewardTracksReady, int trackCount)
	{
		if (supported & loggedIn & rewardTracksReady)
		{
			return trackCount == 0;
		}
		return false;
	}

	private static bool CanActivateMissingTrackPostApprenticeFlow(bool prerequisiteStatusOk, bool prerequisiteStatusSupported, bool gateReady)
	{
		return prerequisiteStatusOk & prerequisiteStatusSupported & gateReady;
	}

	private async Task<int> ClaimApprenticeRewardsAsync(CancellationToken cancellationToken)
	{
		BridgeResponse bridgeResponse = await _client.SendAsync("claimRewardTrackRewards", new
		{
			maxClaims = 40,
			claimChooseOne = true,
			includeApprenticeTracks = true,
			onlyTrackType = 8,
			maxRewards = 160
		}, 20000, cancellationToken);
		return bridgeResponse.Ok ? ReadInt(bridgeResponse.Data, "claimedCount") : 0;
	}

	private async Task<bool> TryDismissNewcomerTutorialAsync(CancellationToken cancellationToken)
	{
		BridgeResponse bridgeResponse = await _client.SendAsync("dismissNewcomerTutorial", new { }, 8000, cancellationToken);
		if (!bridgeResponse.Ok)
		{
			return false;
		}
		if (!ReadBool(bridgeResponse.Data, "visible"))
		{
			if (DateTimeOffset.Now < _tutorialSkipConfirmationUntil)
			{
				SetBlockingStatus("等待新手教程跳过确认框");
				return true;
			}
			return false;
		}
		string text = ReadString(bridgeResponse.Data, "kind");
		if (string.Equals(text, "SkipTutorialButton", StringComparison.Ordinal) && ReadBool(bridgeResponse.Data, "dismissed"))
		{
			_tutorialSkipConfirmationUntil = DateTimeOffset.Now.AddSeconds(15.0);
		}
		else if (string.Equals(text, "SkipTutorialConfirmation", StringComparison.Ordinal) && ReadBool(bridgeResponse.Data, "dismissed"))
		{
			_tutorialSkipConfirmationUntil = DateTimeOffset.MinValue;
			InitialTutorialProbePending = false;
		}
		SetBlockingStatus("跳过炉石初始教学");
		LogMessage(ReadBool(bridgeResponse.Data, "dismissed") ? ("已处理新手教程跳过步骤：" + text) : ("检测到新手教程跳过步骤 " + text + "，等待安全重试"));
		return true;
	}

	private async Task<bool> TryDismissNewcomerPopupAsync(CancellationToken cancellationToken)
	{
		BridgeResponse bridgeResponse = await _client.SendAsync("dismissNewcomerPopup", new { }, 8000, cancellationToken);
		if (!bridgeResponse.Ok || !ReadBool(bridgeResponse.Data, "visible"))
		{
			return false;
		}
		string text = ReadString(bridgeResponse.Data, "kind");
		SetBlockingStatus("关闭新手弹窗：" + text);
		LogMessage(ReadBool(bridgeResponse.Data, "dismissed") ? ("已关闭新手流程弹窗：" + text) : ("新手流程弹窗 " + text + " 暂未关闭，将继续重试"));
		return true;
	}

	private async Task<bool> TryDismissNewcomerPopupLayersAsync(CancellationToken cancellationToken)
	{
		if (await TryDismissNewcomerPopupAsync(cancellationToken))
		{
			return true;
		}
		BridgeResponse bridgeResponse = await _client.SendAsync("dismissNavigationPopup", new { }, 8000, cancellationToken);
		if (bridgeResponse.Ok && ReadBool(bridgeResponse.Data, "visible"))
		{
			string text = ReadString(bridgeResponse.Data, "kind");
			SetBlockingStatus("关闭新手确认弹窗：" + text);
			LogMessage(ReadBool(bridgeResponse.Data, "dismissed") ? ("已点击确定关闭新手确认弹窗：" + text) : ("新手确认弹窗 " + text + " 仍可见，禁止开始匹配并继续重试"));
			return true;
		}
		BridgeResponse bridgeResponse2 = await _client.SendAsync("dismissRewardPopup", new { }, 8000, cancellationToken);
		if (!bridgeResponse2.Ok || !ReadBool(bridgeResponse2.Data, "visible"))
		{
			return false;
		}
		string text2 = ReadString(bridgeResponse2.Data, "kind");
		SetBlockingStatus("关闭新手结算奖励：" + text2);
		LogMessage(ReadBool(bridgeResponse2.Data, "dismissed") ? ("已关闭新手结算奖励弹窗：" + text2) : ("新手结算奖励弹窗 " + text2 + " 仍可见，禁止开始匹配并继续重试"));
		return true;
	}

	private async Task<bool> TryReturnToMainMenuAsync(CancellationToken cancellationToken)
	{
		BridgeResponse bridgeResponse = await _client.SendAsync("returnNewcomerToMainMenu", new { }, 8000, cancellationToken);
		if (!bridgeResponse.Ok || !ReadBool(bridgeResponse.Data, "returned"))
		{
			return false;
		}
		_lastSelectedDeck = "";
		_mainMenuStableSamples = 0;
		_traditionalEntryAttempts = 0;
		_lobbyStableSamples = 0;
		SetBlockingStatus("返回主界面刷新新手职业");
		LogMessage("已从传统对战返回主界面，准备重新进入以刷新已领取职业。");
		return true;
	}

	private async Task<bool> TryDismissStartScreenAsync(CancellationToken cancellationToken)
	{
		if (!_settlementNavigator.EnableStartScreenDismissal)
		{
			return false;
		}
		BridgeResponse bridgeResponse = await _client.SendAsync("dismissStartScreen", new
		{
			dryRun = true
		}, 5000, cancellationToken);
		if (!bridgeResponse.Ok || !ReadBool(bridgeResponse.Data, "visible"))
		{
			return false;
		}
		BridgeResponse bridgeResponse2 = await _client.SendAsync("dismissStartScreen", new
		{
			force = false
		}, 8000, cancellationToken);
		SetBlockingStatus("等待关闭国服启动页");
		LogMessage(bridgeResponse2.Ok ? "已按现有登录流程点击炉石启动页。" : ("炉石启动页点击失败：" + bridgeResponse2.Error));
		return true;
	}

	private async Task<NewcomerPageState> ReadPageStateAsync(CancellationToken cancellationToken)
	{
		BridgeResponse bridgeResponse = await _client.SendAsync("newcomerTutorialState", new { }, 5000, cancellationToken);
		return (!bridgeResponse.Ok) ? NewcomerPageState.Empty : new NewcomerPageState(ReadBool(bridgeResponse.Data, "activeGameplay"), ReadBool(bridgeResponse.Data, "hasMainMenu"), ReadBool(bridgeResponse.Data, "hasConstructedLobby"), ReadBool(bridgeResponse.Data, "hasPlayButton"), ReadBool(bridgeResponse.Data, "hasTutorialSkip"), ReadBool(bridgeResponse.Data, "hasRewardScroll"), ReadString(bridgeResponse.Data, "boxState"));
	}

	private void ObserveStablePage(NewcomerPageState page)
	{
		if (IsConfirmedMainMenu(page.HasMainMenu, page.BoxState))
		{
			_mainMenuStableSamples = Math.Min(3, _mainMenuStableSamples + 1);
		}
		else
		{
			_mainMenuStableSamples = 0;
		}
		if (page.HasConstructedLobby)
		{
			_lobbyStableSamples = Math.Min(3, _lobbyStableSamples + 1);
		}
		else
		{
			_lobbyStableSamples = 0;
		}
	}

	private static bool IsConfirmedMainMenu(bool hasMainMenu, string boxState)
	{
		if (hasMainMenu)
		{
			return string.Equals(boxState, "HUB_WITH_DRAWER", StringComparison.OrdinalIgnoreCase);
		}
		return false;
	}

	private void SetBlockingStatus(string status)
	{
		Volatile.Write(ref _blockingStatus, status);
	}

	private void ClearBlockingStatus()
	{
		Volatile.Write(ref _blockingStatus, null);
	}

	private void SetMatchmakingActivityState(MatchmakingActivityState state)
	{
		Volatile.Write(ref _matchmakingActivityState, (int)state);
	}

	private void LogMessage(string message)
	{
		Log?.Invoke(message);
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

	private static string ReadString(JsonElement data, string property)
	{
		if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(property, out var value))
		{
			return "";
		}
		if (value.ValueKind != JsonValueKind.String)
		{
			return value.ToString();
		}
		return value.GetString() ?? "";
	}
}
