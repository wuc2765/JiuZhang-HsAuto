namespace HsAuto.Core.Automation;

public sealed record HearthstoneAccountQuestSnapshot(int QuestId, string PoolType, string Name, string Description, int Progress, int Quota, int RewardTrackExperience, string Status, bool IsChainQuest);
