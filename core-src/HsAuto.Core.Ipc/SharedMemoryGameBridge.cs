using System;
using HsAuto.Core.Models;

namespace HsAuto.Core.Ipc;

public sealed class SharedMemoryGameBridge : IDisposable
{
	private readonly SharedMemorySlot<BattlegroundsGameState> _stateSlot;

	private readonly SharedMemorySlot<BotDecisionEnvelope> _decisionSlot;

	public string ChannelPrefix { get; }

	public SharedMemoryGameBridge(string channelPrefix = "HsAutoBattlegrounds")
	{
		ChannelPrefix = (string.IsNullOrWhiteSpace(channelPrefix) ? "HsAutoBattlegrounds" : channelPrefix.Trim());
		_stateSlot = new SharedMemorySlot<BattlegroundsGameState>(BuildStateSlotName(ChannelPrefix));
		_decisionSlot = new SharedMemorySlot<BotDecisionEnvelope>(BuildDecisionSlotName(ChannelPrefix));
	}

	public static string BuildStateSlotName(string channelPrefix)
	{
		return channelPrefix + ".State";
	}

	public static string BuildDecisionSlotName(string channelPrefix)
	{
		return channelPrefix + ".Decision";
	}

	public SlotReadResult<BattlegroundsGameState>? TryReadState(long afterSequence = -1L)
	{
		return _stateSlot.TryRead(afterSequence);
	}

	public SlotReadResult<BotDecisionEnvelope>? TryReadDecision(long afterSequence = -1L)
	{
		return _decisionSlot.TryRead(afterSequence);
	}

	public long PublishState(BattlegroundsGameState state)
	{
		return _stateSlot.Write(state);
	}

	public long PublishDecision(BotDecisionEnvelope decision)
	{
		return _decisionSlot.Write(decision);
	}

	public void Dispose()
	{
		_stateSlot.Dispose();
		_decisionSlot.Dispose();
	}
}
