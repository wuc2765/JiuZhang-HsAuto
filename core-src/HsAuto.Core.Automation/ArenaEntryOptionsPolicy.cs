using System;

namespace HsAuto.Core.Automation;

public sealed class ArenaEntryOptionsPolicy(bool stopAfterUnlock, bool spendAllGold, ArenaTicketBudget? budget = null)
{
	private int _ticketsBefore = -1;

	private long _goldBefore;

	private int _cost;

	private DateTimeOffset _submittedAt;

	public void MarkPurchaseSubmitted(ArenaNavigationState state, DateTimeOffset now)
	{
		budget?.Reserve(state, now);
		_ticketsBefore = state.TicketsOwned;
		_goldBefore = state.Gold;
		_cost = state.TicketGoldCost;
		_submittedAt = now;
	}

	public ArenaEntryOptionAction Evaluate(ArenaNavigationState state, DateTimeOffset now)
	{
		if (!stopAfterUnlock && !spendAllGold)
		{
			return ArenaEntryOptionAction.Continue;
		}
		if (stopAfterUnlock && !spendAllGold)
		{
			bool? undergroundUnlocked = state.UndergroundUnlocked;
			if (undergroundUnlocked.HasValue && undergroundUnlocked == true && !state.MatchmakingVisible)
			{
				return ArenaEntryOptionAction.Stop;
			}
		}
		if (!state.Ready || !state.SceneReady || state.MatchmakingVisible)
		{
			return ArenaEntryOptionAction.Continue;
		}
		if (spendAllGold)
		{
			if (!state.ArenaLandingVisible || state.RewardsVisible || state.RewardListPopupVisible)
			{
				return ArenaEntryOptionAction.Continue;
			}
			ArenaEntryOptionAction? arenaEntryOptionAction = budget?.Reconcile(state, now);
			if (arenaEntryOptionAction.HasValue)
			{
				return arenaEntryOptionAction.GetValueOrDefault();
			}
			if (_ticketsBefore >= 0)
			{
				if (!state.GoldAvailable || state.TicketsOwned <= _ticketsBefore || state.Gold > _goldBefore - _cost)
				{
					if (!(now - _submittedAt >= TimeSpan.FromSeconds(45.0)))
					{
						return ArenaEntryOptionAction.Wait;
					}
					return ArenaEntryOptionAction.PurchaseUnconfirmed;
				}
				_ticketsBefore = -1;
			}
			if (!state.GoldAvailable || state.TicketsOwned < 0)
			{
				return ArenaEntryOptionAction.Wait;
			}
			if (state.TicketGoldCost > 0 && state.Gold >= state.TicketGoldCost && (budget == null || budget.CanPurchase(state.TicketGoldCost)))
			{
				return ArenaEntryOptionAction.PurchaseOneTicket;
			}
		}
		if (stopAfterUnlock)
		{
			if (state.UndergroundUnlocked ?? false)
			{
				return ArenaEntryOptionAction.Stop;
			}
			if (!state.UndergroundUnlocked.HasValue)
			{
				return ArenaEntryOptionAction.Wait;
			}
		}
		return ArenaEntryOptionAction.Continue;
	}
}
