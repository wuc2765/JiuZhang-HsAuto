namespace HsAuto.Core.Automation;

public sealed record AccountQuestProgress(int QuestId, string PoolType, string Name, string Description, int Progress, int Quota, int RewardTrackExperience, bool IsChainQuest);
