using System.Collections.Generic;

namespace HsAuto.Core.Automation;

public sealed record HearthstoneQuestSnapshot(bool Ready, IReadOnlyList<HearthstoneQuestInfo> Tasks, IReadOnlyList<HearthstoneQuestPoolInfo> Pools);
