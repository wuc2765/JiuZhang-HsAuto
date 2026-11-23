namespace HsAuto.Core.Automation;

public sealed record HearthstoneQuestPoolInfo(int PoolId, string PoolType, int RerollAvailableCount, int SecondsUntilNextGrant, int BankedQuestCount);
