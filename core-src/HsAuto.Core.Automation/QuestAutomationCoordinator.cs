using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Automation;

public sealed class QuestAutomationCoordinator
{
	private const int MinimumGamesWithoutProgress = 4;

	private static readonly TimeSpan AvailabilityProbeInterval = TimeSpan.FromMinutes(30.0);

	private static readonly TimeSpan PendingRequestTimeout = TimeSpan.FromMinutes(10.0);

	private readonly string _accountId;

	private readonly HearthstoneQuestClient _client;

	private readonly QuestAutomationStateStore _store;

	private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

	private volatile bool _enabled;

	private volatile bool _keepFriendlyChallenge;

	private bool _cycleComplete;

	private DateTimeOffset _nextAvailabilityProbeAt = DateTimeOffset.MinValue;

	public bool Enabled => _enabled;

	public event Action<string>? Log;

	public QuestAutomationCoordinator(string accountId, string pipeName, bool enabled, bool keepFriendlyChallenge = false)
	{
		if (string.IsNullOrWhiteSpace(accountId))
		{
			throw new ArgumentException("Account id is required.", "accountId");
		}
		_accountId = accountId.Trim();
		_client = new HearthstoneQuestClient(new UnityBridgeClient(pipeName));
		_store = new QuestAutomationStateStore(_accountId);
		_keepFriendlyChallenge = keepFriendlyChallenge;
		_enabled = enabled;
	}

	public void SetKeepFriendlyChallenge(bool value)
	{
		_keepFriendlyChallenge = value;
	}

	internal static bool ShouldKeepQuest(int questId, bool keepFriendlyChallenge)
	{
		if (!keepFriendlyChallenge)
		{
			return false;
		}
		return (uint)(questId - 29) <= 1u || questId == 114 || (uint)(questId - 342) <= 1u;
	}

	public void SetEnabled(bool enabled)
	{
		_enabled = enabled;
		if (enabled)
		{
			_cycleComplete = false;
			_nextAvailabilityProbeAt = DateTimeOffset.MinValue;
		}
	}

	public Task StartAsync(CancellationToken cancellationToken)
	{
		return RunSerializedAsync(gameCompleted: false, cancellationToken);
	}

	public Task NotifyGameCompletedAsync(CancellationToken cancellationToken)
	{
		return RunSerializedAsync(gameCompleted: true, cancellationToken);
	}

	private async Task RunSerializedAsync(bool gameCompleted, CancellationToken cancellationToken)
	{
		if (!_enabled)
		{
			return;
		}
		await _gate.WaitAsync(cancellationToken);
		try
		{
			if (!_enabled)
			{
				return;
			}
			if (gameCompleted && _cycleComplete)
			{
				DateTimeOffset now = DateTimeOffset.UtcNow;
				if (now < _nextAvailabilityProbeAt)
				{
					return;
				}
				HearthstoneQuestSnapshot hearthstoneQuestSnapshot = await _client.ReadAvailabilityAsync(cancellationToken);
				if (!_enabled || (object)hearthstoneQuestSnapshot == null || !hearthstoneQuestSnapshot.Ready)
				{
					_nextAvailabilityProbeAt = now + AvailabilityProbeInterval;
					return;
				}
				if (GetRemainingRerolls(hearthstoneQuestSnapshot, "DAILY") <= 0 && GetRemainingRerolls(hearthstoneQuestSnapshot, "WEEKLY") <= 0)
				{
					_nextAvailabilityProbeAt = now + AvailabilityProbeInterval;
					return;
				}
				_cycleComplete = false;
				gameCompleted = false;
				LogMessage("服务器已恢复任务切换次数，重新启动任务进度监控。");
			}
			await RefreshAndMaybeRerollAsync(gameCompleted, cancellationToken);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
		}
		catch (Exception ex2) when (!HsAuto.Core.Monitoring.MemoryFailure.Is(ex2))
		{
			LogMessage("任务管理暂时失败：" + ex2.Message);
		}
		finally
		{
			_gate.Release();
		}
	}

	private async Task RefreshAndMaybeRerollAsync(bool gameCompleted, CancellationToken cancellationToken)
	{
		HearthstoneQuestSnapshot snapshot = await _client.ReadStatusAsync(cancellationToken);
		if (_enabled)
		{
			if ((object)snapshot != null && snapshot.Ready)
			{
				QuestAutomationAccountState state = _store.Load();
				MergeSnapshot(state, snapshot, gameCompleted);
				ReconcilePendingRequests(state, snapshot);
				_store.Save(state);
				int remainingRerolls = GetRemainingRerolls(snapshot, "DAILY");
				int remainingRerolls2 = GetRemainingRerolls(snapshot, "WEEKLY");
				_cycleComplete = remainingRerolls <= 0 && remainingRerolls2 <= 0;
				if (_cycleComplete)
				{
					_nextAvailabilityProbeAt = DateTimeOffset.UtcNow + AvailabilityProbeInterval;
					LogMessage("每日和每周任务切换次数均已用完，停止任务进度监控。");
					return;
				}
				if (!gameCompleted || !_enabled)
				{
					LogSnapshotSummary(snapshot, state);
					return;
				}
				string[] array = new string[2] { "DAILY", "WEEKLY" };
				foreach (string poolType in array)
				{
					if (!_enabled || GetRemainingRerolls(snapshot, poolType) <= 0)
					{
						continue;
					}
					QuestAutomationPoolState poolState = GetPoolState(state, poolType);
					if (poolState.PendingQuestId > 0)
					{
						continue;
					}
					QuestAutomationTaskState candidate = (from task in state.Tasks
						where task.Active && !ShouldKeepQuest(task.QuestId, _keepFriendlyChallenge) && string.Equals(task.PoolType, poolType, StringComparison.OrdinalIgnoreCase) && !task.IsChainQuest && task.LastProgress == 0 && !task.EverHadProgress && task.GamesWithoutProgress >= 4
						orderby task.FirstSeenAtUtc, task.GamesWithoutProgress descending, task.QuestId
						select task).FirstOrDefault();
					if (candidate != null)
					{
						HearthstoneQuestInfo hearthstoneQuestInfo = snapshot.Tasks.FirstOrDefault((HearthstoneQuestInfo task) => task.QuestId == candidate.QuestId);
						if (!(hearthstoneQuestInfo == null) && hearthstoneQuestInfo.Progress <= 0)
						{
							await SubmitAndConfirmRerollAsync(state, snapshot, hearthstoneQuestInfo, poolState, cancellationToken);
						}
					}
				}
				return;
			}
		}
		if (_enabled)
		{
			LogMessage("任务状态尚未从服务器准备完成，本次不统计也不切换。");
		}
	}

	private async Task SubmitAndConfirmRerollAsync(QuestAutomationAccountState state, HearthstoneQuestSnapshot before, HearthstoneQuestInfo quest, QuestAutomationPoolState poolState, CancellationToken cancellationToken)
	{
		if (!_enabled || ShouldKeepQuest(quest.QuestId, _keepFriendlyChallenge))
		{
			return;
		}
		int remainingRerolls = GetRemainingRerolls(before, quest.PoolType);
		poolState.PendingQuestId = quest.QuestId;
		poolState.PendingRerollCountBefore = remainingRerolls;
		poolState.PendingSinceUtc = DateTimeOffset.UtcNow;
		_store.Save(state);
		LogMessage($"任务连续 {GetTaskState(state, quest.QuestId)?.GamesWithoutProgress ?? 0} 局无进度，准备切换{FormatPoolType(quest.PoolType)}：{FormatQuest(quest)}。");
		if (!_enabled || ShouldKeepQuest(quest.QuestId, _keepFriendlyChallenge))
		{
			ClearPending(poolState);
			_store.Save(state);
			return;
		}
		HearthstoneQuestRerollResult hearthstoneQuestRerollResult = await _client.RerollAsync(quest.QuestId, quest.PoolType, 0, dryRun: false, cancellationToken);
		if (!_enabled)
		{
			return;
		}
		if (!hearthstoneQuestRerollResult.RequestSubmitted)
		{
			ClearPending(poolState);
			_store.Save(state);
			LogMessage("任务切换请求未提交：" + hearthstoneQuestRerollResult.Error);
			return;
		}
		await Task.Delay(TimeSpan.FromSeconds(2.0), cancellationToken);
		HearthstoneQuestSnapshot hearthstoneQuestSnapshot = await _client.ReadStatusAsync(cancellationToken);
		if ((object)hearthstoneQuestSnapshot != null && hearthstoneQuestSnapshot.Ready)
		{
			MergeSnapshot(state, hearthstoneQuestSnapshot, gameCompleted: false);
			ReconcilePendingRequests(state, hearthstoneQuestSnapshot);
			_store.Save(state);
			if (poolState.PendingQuestId == 0)
			{
				HearthstoneQuestInfo hearthstoneQuestInfo = hearthstoneQuestSnapshot.Tasks.FirstOrDefault((HearthstoneQuestInfo item) => string.Equals(item.PoolType, quest.PoolType, StringComparison.OrdinalIgnoreCase) && item.QuestId != quest.QuestId && item.Progress == 0);
				LogMessage(FormatPoolType(quest.PoolType) + "切换成功：" + ((hearthstoneQuestInfo == null) ? "服务器已确认消耗切换次数。" : FormatQuest(hearthstoneQuestInfo)));
				return;
			}
		}
		LogMessage(FormatPoolType(quest.PoolType) + "切换请求已提交，等待服务器状态确认；不会重复提交。");
	}

	private void ReconcilePendingRequests(QuestAutomationAccountState state, HearthstoneQuestSnapshot snapshot)
	{
		DateTimeOffset utcNow = DateTimeOffset.UtcNow;
		string[] array = new string[2] { "DAILY", "WEEKLY" };
		foreach (string poolType in array)
		{
			QuestAutomationPoolState poolState = GetPoolState(state, poolType);
			if (poolState.PendingQuestId > 0)
			{
				int remainingRerolls = GetRemainingRerolls(snapshot, poolType);
				bool flag = snapshot.Tasks.Any((HearthstoneQuestInfo task) => task.QuestId == poolState.PendingQuestId);
				if (remainingRerolls < poolState.PendingRerollCountBefore || !flag)
				{
					poolState.LastConfirmedRerollAtUtc = utcNow;
					ClearPending(poolState);
				}
				else if ((utcNow - poolState.PendingSinceUtc >= PendingRequestTimeout && remainingRerolls >= poolState.PendingRerollCountBefore) & flag)
				{
					LogMessage(FormatPoolType(poolType) + "切换请求超过10分钟未被服务器接受，已解除待确认状态。");
					ClearPending(poolState);
				}
			}
		}
	}

	private static void MergeSnapshot(QuestAutomationAccountState state, HearthstoneQuestSnapshot snapshot, bool gameCompleted)
	{
		DateTimeOffset now = DateTimeOffset.UtcNow;
		HashSet<int> hashSet = (from task in state.Tasks
			where task.Active
			select task.QuestId).ToHashSet();
		foreach (QuestAutomationTaskState task in state.Tasks)
		{
			task.Active = false;
		}
		foreach (HearthstoneQuestInfo quest in snapshot.Tasks)
		{
			QuestAutomationTaskState questAutomationTaskState = state.Tasks.FirstOrDefault((QuestAutomationTaskState item) => item.QuestId == quest.QuestId);
			if (questAutomationTaskState == null)
			{
				questAutomationTaskState = new QuestAutomationTaskState
				{
					QuestId = quest.QuestId,
					FirstSeenAtUtc = now
				};
				state.Tasks.Add(questAutomationTaskState);
			}
			else if (!hashSet.Contains(questAutomationTaskState.QuestId))
			{
				questAutomationTaskState.FirstSeenAtUtc = now;
				questAutomationTaskState.GamesWithoutProgress = 0;
				questAutomationTaskState.EverHadProgress = false;
			}
			else if (gameCompleted && questAutomationTaskState.LastProgress == 0 && quest.Progress == 0)
			{
				questAutomationTaskState.GamesWithoutProgress++;
			}
			if (quest.Progress > 0)
			{
				questAutomationTaskState.GamesWithoutProgress = 0;
				questAutomationTaskState.EverHadProgress = true;
			}
			questAutomationTaskState.PoolType = quest.PoolType;
			questAutomationTaskState.Name = quest.Name;
			questAutomationTaskState.Description = quest.Description;
			questAutomationTaskState.IsChainQuest = quest.IsChainQuest;
			questAutomationTaskState.LastProgress = quest.Progress;
			questAutomationTaskState.Quota = quest.Quota;
			questAutomationTaskState.LastSeenAtUtc = now;
			questAutomationTaskState.Active = true;
		}
		HashSet<int> pendingQuestIds = (from pool in state.Pools
			where pool.PendingQuestId > 0
			select pool.PendingQuestId).ToHashSet();
		state.Tasks.RemoveAll((QuestAutomationTaskState task) => !task.Active && !pendingQuestIds.Contains(task.QuestId) && now - task.LastSeenAtUtc > TimeSpan.FromDays(30.0));
		state.LastUpdatedAtUtc = now;
	}

	private static int GetRemainingRerolls(HearthstoneQuestSnapshot snapshot, string poolType)
	{
		HearthstoneQuestInfo[] array = snapshot.Tasks.Where((HearthstoneQuestInfo task) => string.Equals(task.PoolType, poolType, StringComparison.OrdinalIgnoreCase)).ToArray();
		if (array.Length != 0)
		{
			return array.Max((HearthstoneQuestInfo task) => task.RerollCount);
		}
		return (from pool in snapshot.Pools
			where string.Equals(pool.PoolType, poolType, StringComparison.OrdinalIgnoreCase)
			select pool.RerollAvailableCount).DefaultIfEmpty(0).Max();
	}

	private static QuestAutomationPoolState GetPoolState(QuestAutomationAccountState state, string poolType)
	{
		QuestAutomationPoolState questAutomationPoolState = state.Pools.FirstOrDefault((QuestAutomationPoolState pool) => string.Equals(pool.PoolType, poolType, StringComparison.OrdinalIgnoreCase));
		if (questAutomationPoolState != null)
		{
			return questAutomationPoolState;
		}
		questAutomationPoolState = new QuestAutomationPoolState
		{
			PoolType = poolType
		};
		state.Pools.Add(questAutomationPoolState);
		return questAutomationPoolState;
	}

	private static QuestAutomationTaskState? GetTaskState(QuestAutomationAccountState state, int questId)
	{
		return state.Tasks.FirstOrDefault((QuestAutomationTaskState task) => task.QuestId == questId);
	}

	private static void ClearPending(QuestAutomationPoolState state)
	{
		state.PendingQuestId = 0;
		state.PendingRerollCountBefore = 0;
		state.PendingSinceUtc = DateTimeOffset.MinValue;
	}

	private void LogSnapshotSummary(HearthstoneQuestSnapshot snapshot, QuestAutomationAccountState state)
	{
		int value = Enumerable.Count(snapshot.Tasks, (HearthstoneQuestInfo task) => string.Equals(task.PoolType, "DAILY", StringComparison.OrdinalIgnoreCase));
		int value2 = Enumerable.Count(snapshot.Tasks, (HearthstoneQuestInfo task) => string.Equals(task.PoolType, "WEEKLY", StringComparison.OrdinalIgnoreCase));
		int value3 = Enumerable.Count(state.Tasks, (QuestAutomationTaskState task) => task.Active && !ShouldKeepQuest(task.QuestId, _keepFriendlyChallenge) && !task.IsChainQuest && task.LastProgress == 0 && !task.EverHadProgress);
		LogMessage($"任务监控已就绪：每日 {value} 个，每周 {value2} 个，零进度候选 {value3} 个。");
	}

	private static string FormatQuest(HearthstoneQuestInfo quest)
	{
		string value = (string.IsNullOrWhiteSpace(quest.Description) ? quest.Name : quest.Description);
		return $"{value}（{quest.Progress}/{quest.Quota}）";
	}

	private static string FormatPoolType(string poolType)
	{
		if (!string.Equals(poolType, "WEEKLY", StringComparison.OrdinalIgnoreCase))
		{
			return "每日任务";
		}
		return "每周任务";
	}

	private void LogMessage(string message)
	{
		Log?.Invoke($"[{DateTime.Now:HH:mm:ss}] {message}");
	}
}
