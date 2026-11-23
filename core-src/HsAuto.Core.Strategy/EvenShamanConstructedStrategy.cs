using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Cards;
using HsAuto.Core.Configuration;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public sealed class EvenShamanConstructedStrategy : IConstructedStrategy
{
	private readonly BasicConstructedStrategy _strategy;

	public string Name => "BuiltInHbEvenShaman";

	public EvenShamanConstructedStrategy(HearthstoneCardDatabase? cards = null)
	{
		HearthstoneCardDatabase hearthstoneCardDatabase = cards ?? HearthstoneCardDatabase.Default;
		_strategy = new BasicConstructedStrategy(hearthstoneCardDatabase, new EvenShamanCardPolicy(hearthstoneCardDatabase));
	}

	public Task<IReadOnlyList<ConstructedAction>> DecideAsync(ConstructedGameState state, ConstructedSettings settings, CancellationToken cancellationToken)
	{
		return _strategy.DecideAsync(state, settings, cancellationToken);
	}
}
