using System.Collections.Generic;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

internal interface IConstructedDeckPolicy
{
	string DisplayName { get; }

	bool? MulliganOverride(ConstructedGameState state, ConstructedEntity card, int sameCardCopiesAlreadyKept);

	bool ShouldDelayCard(ConstructedGameState state, ConstructedEntity card);

	bool ShouldDelayCardInSearch(ConstructedGameState state, ConstructedEntity card, int projectedFriendlyMinionCount)
	{
		return ShouldDelayCard(state, card);
	}

	int ImmediatePlayPriority(ConstructedGameState state, ConstructedEntity card);

	int PlayPriority(ConstructedGameState state, ConstructedEntity card);

	int SpellRemovalPriority(ConstructedGameState state, ConstructedEntity spell, ConstructedEntity target);

	int TargetedPlayPriority(ConstructedGameState state, ConstructedEntity source, ConstructedEntity target)
	{
		return 0;
	}

	int SearchSequencePriority(ConstructedGameState state, IReadOnlyList<ConstructedEntity> previousSources, ConstructedEntity source, ConstructedEntity? target)
	{
		return 0;
	}

	int SearchAttackPriority(ConstructedGameState state, IReadOnlyList<ConstructedEntity> previousSources, ConstructedEntity attacker, ConstructedEntity target)
	{
		return 0;
	}

	int CombinationRemovalPriority(ConstructedGameState state, ConstructedEntity target)
	{
		return 0;
	}

	int ChoiceAdjustment(ConstructedGameState state, ConstructedEntity option);

	int LocationPriority(ConstructedGameState state, ConstructedEntity location, ConstructedEntity? target);

	bool ShouldHoldFaceAttack(ConstructedGameState state, ConstructedEntity attacker);

	bool ShouldAttackBeforePlayingCards(ConstructedGameState state, ConstructedEntity attacker);

	bool ShouldDelayAttackForCard(ConstructedGameState state, ConstructedEntity attacker)
	{
		return false;
	}

	bool ShouldDelayAttackForCard(ConstructedGameState state, IReadOnlyList<ConstructedEntity> previousSources, ConstructedEntity attacker)
	{
		return ShouldDelayAttackForCard(state, attacker);
	}

	bool ShouldPrioritizeWeaponRemoval(ConstructedGameState state, ConstructedEntity attacker)
	{
		return false;
	}

	bool ShouldCommitToTwoTurnLethal(ConstructedGameState state)
	{
		return false;
	}

	bool ShouldPrioritizeLocationBeforeCombat(ConstructedGameState state, ConstructedEntity location, ConstructedEntity? target)
	{
		return false;
	}

	bool ShouldPrioritizeLocationBeforeFreshRush(ConstructedGameState state, ConstructedEntity location, ConstructedEntity? target)
	{
		return false;
	}

	bool ShouldForceLocationImmediately(ConstructedGameState state, ConstructedEntity location, ConstructedEntity? target)
	{
		return false;
	}

	bool ShouldPreferFace(ConstructedGameState state);

	bool ShouldAvoidRoutineRemoval(ConstructedGameState state)
	{
		return false;
	}
}
