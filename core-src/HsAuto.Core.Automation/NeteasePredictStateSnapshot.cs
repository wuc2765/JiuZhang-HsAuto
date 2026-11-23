using System;
using System.Collections.Generic;

namespace HsAuto.Core.Automation;

internal sealed record NeteasePredictStateSnapshot(IReadOnlyDictionary<string, object?> Entities, IReadOnlyDictionary<string, object> PlayedCards, IReadOnlyDictionary<string, object> DeckCardCounter, int ChoiceId, int ChoiceSourceEntityId, string ChoiceType, int ChoiceCountMin, int ChoiceCountMax, long StateRevision, DateTimeOffset LastMutationAt, int PriorityEntityId = 0, IReadOnlyDictionary<int, long>? ActionSequenceByPriorityEntity = null, IReadOnlyList<int>? ChoiceEntityIds = null, bool IsBoxCompatible = false, int NativeOptionsId = 0, IReadOnlyList<Dictionary<string, object>>? NativeOptions = null, DateTimeOffset NativeOptionsObservedAt = default(DateTimeOffset), IReadOnlyDictionary<int, int>? BoxEntityControllers = null, int RewindSequence = 0, bool IsFrozenRewindOption = false, IReadOnlyDictionary<int, string>? BoxEntityCardIds = null);
