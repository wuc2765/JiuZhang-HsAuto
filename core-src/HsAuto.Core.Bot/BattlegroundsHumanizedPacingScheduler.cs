using System;
using System.Globalization;
using System.Linq;
using HsAuto.Core.Automation;
using HsAuto.Core.Models;

namespace HsAuto.Core.Bot;

internal sealed class BattlegroundsHumanizedPacingScheduler
{
	private sealed record PendingAction(string ContextKey, BotDecisionEnvelope Decision, DateTimeOffset ExecuteNotBefore, int DelayMs);

	internal const int FirstActionMinimumDelayMs = 900;

	internal const int FirstActionMaximumDelayMs = 2600;

	internal const int OrdinaryActionMinimumDelayMs = 350;

	internal const int OrdinaryActionMaximumDelayMs = 1400;

	internal const int ChoiceMinimumDelayMs = 900;

	internal const int ChoiceMaximumDelayMs = 3200;

	internal const int ReorderMinimumDelayMs = 200;

	internal const int ReorderMaximumDelayMs = 850;

	internal const int EndTurnMinimumDelayMs = 400;

	internal const int EndTurnMaximumDelayMs = 1400;

	internal const int AcceleratedMinimumDelayMs = 120;

	internal const int AcceleratedMaximumDelayMs = 450;

	internal const int AcceleratedActionThreshold = 12;

	internal static readonly TimeSpan AcceleratedTurnAge = TimeSpan.FromSeconds(45.0);

	private readonly TimeProvider _timeProvider;

	private readonly Func<int, int, int>? _nextDelayMs;

	private readonly HumanizedDelayModel _delayModel;

	private PendingAction? _pending;

	private string _trackedTurnKey = "";

	private DateTimeOffset _trackedTurnStartedAt = DateTimeOffset.MinValue;

	private int _successfulActionCount;

	public BattlegroundsHumanizedPacingScheduler(TimeProvider? timeProvider = null, Func<int, int, int>? nextDelayMs = null, HumanizedDelayModel? delayModel = null)
	{
		_timeProvider = timeProvider ?? TimeProvider.System;
		_nextDelayMs = nextDelayMs;
		_delayModel = delayModel ?? new HumanizedDelayModel();
	}

	public HumanizedBattlegroundsPendingCheck CheckPending(BattlegroundsGameState state, bool enabled)
	{
		if (!enabled)
		{
			bool flag = (object)_pending != null;
			_pending = null;
			if (!flag)
			{
				return HumanizedBattlegroundsPendingCheck.None;
			}
			return HumanizedBattlegroundsPendingCheck.Canceled("全模式仿真人已关闭，立即恢复原执行路径");
		}
		if ((object)_pending == null)
		{
			return HumanizedBattlegroundsPendingCheck.None;
		}
		string text = BuildContextKey(state);
		if (!string.Equals(_pending.ContextKey, text, StringComparison.Ordinal))
		{
			string contextKey = _pending.ContextKey;
			_pending = null;
			return HumanizedBattlegroundsPendingCheck.Canceled("酒馆局面、回合或客户端选项已经变化，取消旧的拟人等待并重新获取推荐" + $"（旧={contextKey}；新={text}）");
		}
		DateTimeOffset utcNow = _timeProvider.GetUtcNow();
		if (IsRopeActive(state) || utcNow >= _pending.ExecuteNotBefore)
		{
			PendingAction pending = _pending;
			_pending = null;
			return HumanizedBattlegroundsPendingCheck.Ready(pending.Decision, pending.DelayMs, IsRopeActive(state));
		}
		return HumanizedBattlegroundsPendingCheck.Waiting(_pending.Decision, _pending.DelayMs, _pending.ExecuteNotBefore - utcNow);
	}

	public HumanizedBattlegroundsSchedule? TrySchedule(BattlegroundsGameState state, BotDecisionEnvelope decision, bool enabled)
	{
		if (!enabled || decision.DryRun || (object)_pending != null || IsRopeActive(state))
		{
			return null;
		}
		BotAction botAction = decision.Actions.FirstOrDefault(IsPaceableAction);
		bool flag = (object)botAction == null;
		if (!flag)
		{
			BattlegroundsPhase phase = state.Phase;
			bool flag2 = (uint)(phase - 1) <= 2u;
			flag = !flag2;
		}
		if (flag)
		{
			return null;
		}
		EnsureTrackedTurn(state);
		(int MinimumDelayMs, int MaximumDelayMs) delayRange = GetDelayRange(state, botAction);
		int item = delayRange.MinimumDelayMs;
		int item2 = delayRange.MaximumDelayMs;
		HumanizedActionCategory category = GetCategory(state, botAction);
		int num = Math.Clamp((_nextDelayMs == null) ? _delayModel.NextDelayMs(category, BuildTurnKey(state), item, item2, category != HumanizedActionCategory.Accelerated) : _nextDelayMs(item, item2), item, item2);
		DateTimeOffset utcNow = _timeProvider.GetUtcNow();
		_pending = new PendingAction(BuildContextKey(state), decision, utcNow.AddMilliseconds(num), num);
		return new HumanizedBattlegroundsSchedule(botAction, num);
	}

	public void RecordSuccessfulAction(BattlegroundsGameState state, BotAction action)
	{
		if (IsPaceableAction(action))
		{
			EnsureTrackedTurn(state);
			_successfulActionCount++;
		}
	}

	internal static bool IsRopeActive(BattlegroundsGameState state)
	{
		if (!IsTrueTag(state, "unity.turnTimerRopeActive"))
		{
			return IsTrueTag(state, "unity.turnTimer.ropeActive");
		}
		return true;
	}

	private static bool IsTrueTag(BattlegroundsGameState state, string key)
	{
		string value;
		bool result = default;
		return (state.Tags.TryGetValue(key, out value) && bool.TryParse(value, out result)) & result;
	}

	internal static string BuildContextKey(BattlegroundsGameState state)
	{
		state.Tags.TryGetValue("unity.optionsPacketId", out string value);
		IOrderedEnumerable<string> values = (from entity in state.Board.Concat(state.Hand).Concat(state.Shop).Concat(state.DiscoverOptions)
			select $"{entity.Zone}:{entity.EntityId}:{entity.CardId}").OrderBy((string result) => result, StringComparer.OrdinalIgnoreCase);
		return string.Join("|", state.MatchId, state.Phase, state.Gold.ToString(CultureInfo.InvariantCulture), state.TavernTier.ToString(CultureInfo.InvariantCulture), state.IsShopFrozen, value ?? "0", string.Join(",", values));
	}

	private static bool IsPaceableAction(BotAction action)
	{
		BotActionType type = action.Type;
		bool flag = (((uint)type <= 1u || type == BotActionType.Concede) ? true : false);
		return !flag;
	}

	private (int MinimumDelayMs, int MaximumDelayMs) GetDelayRange(BattlegroundsGameState state, BotAction action)
	{
		DateTimeOffset utcNow = _timeProvider.GetUtcNow();
		if (_successfulActionCount >= 12 || utcNow - _trackedTurnStartedAt >= AcceleratedTurnAge)
		{
			return (MinimumDelayMs: 120, MaximumDelayMs: 450);
		}
		switch (action.Type)
		{
		case BotActionType.ChooseDiscover:
			return (MinimumDelayMs: 900, MaximumDelayMs: 3200);
		case BotActionType.ReorderBoard:
			return (MinimumDelayMs: 200, MaximumDelayMs: 850);
		case BotActionType.EndTurn:
			return (MinimumDelayMs: 400, MaximumDelayMs: 1400);
		default:
			if (state.Phase == BattlegroundsPhase.Discover)
			{
				return (MinimumDelayMs: 900, MaximumDelayMs: 3200);
			}
			if (_successfulActionCount == 0)
			{
				return (MinimumDelayMs: 900, MaximumDelayMs: 2600);
			}
			return (MinimumDelayMs: 350, MaximumDelayMs: 1400);
		}
	}

	private HumanizedActionCategory GetCategory(BattlegroundsGameState state, BotAction action)
	{
		DateTimeOffset utcNow = _timeProvider.GetUtcNow();
		if (_successfulActionCount >= 12 || utcNow - _trackedTurnStartedAt >= AcceleratedTurnAge)
		{
			return HumanizedActionCategory.Accelerated;
		}
		switch (action.Type)
		{
		case BotActionType.ChooseDiscover:
			return HumanizedActionCategory.Choice;
		case BotActionType.ReorderBoard:
			return HumanizedActionCategory.Reorder;
		case BotActionType.EndTurn:
			return HumanizedActionCategory.EndTurn;
		default:
			if (state.Phase == BattlegroundsPhase.Discover)
			{
				return HumanizedActionCategory.Choice;
			}
			if (_successfulActionCount == 0)
			{
				return HumanizedActionCategory.FirstAction;
			}
			return HumanizedActionCategory.OrdinaryAction;
		}
	}

	private void EnsureTrackedTurn(BattlegroundsGameState state)
	{
		string text = BuildTurnKey(state);
		if (!string.Equals(_trackedTurnKey, text, StringComparison.Ordinal))
		{
			_trackedTurnKey = text;
			_trackedTurnStartedAt = _timeProvider.GetUtcNow();
			_successfulActionCount = 0;
		}
	}

	private static string BuildTurnKey(BattlegroundsGameState state)
	{
		return string.Join("|", state.MatchId, state.Turn.ToString(CultureInfo.InvariantCulture), state.Phase);
	}
}
