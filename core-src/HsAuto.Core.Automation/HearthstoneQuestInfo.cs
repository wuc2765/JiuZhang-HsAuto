namespace HsAuto.Core.Automation;

public sealed record HearthstoneQuestInfo(int QuestId, int PoolId, string PoolType, string Name, string Description, int Progress, int Quota, int RerollCount, int RewardTrackXp, bool IsChainQuest, string Status);
