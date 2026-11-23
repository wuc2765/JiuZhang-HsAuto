using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public sealed record HbConstructedStrategyDescriptor(string Name, string Label, string DeckName, ConstructedFormat Format, bool LiveTested);
