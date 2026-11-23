using System;
using System.Collections.Generic;
using HsAuto.Core.Cards;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public static class HbConstructedStrategyCatalog
{
	public const string EvenShamanStrategyName = "BuiltInHbEvenShaman";

	public static IReadOnlyList<HbConstructedStrategyDescriptor> Strategies { get; } = new _003C_003Ez__ReadOnlySingleElementList<HbConstructedStrategyDescriptor>(new HbConstructedStrategyDescriptor("BuiltInHbEvenShaman", "偶数萨", "偶数萨", ConstructedFormat.Wild, LiveTested: false));

	public static IConstructedStrategy? Create(string? nameOrLabel, HearthstoneCardDatabase? cards = null)
	{
		if ((object)Find(nameOrLabel) != null)
		{
			return new EvenShamanConstructedStrategy(cards);
		}
		return null;
	}

	public static HbConstructedStrategyDescriptor? Find(string? nameOrLabel)
	{
		string value = NormalizeDisplayAlias(nameOrLabel?.Trim() ?? "");
		if (string.IsNullOrWhiteSpace(value))
		{
			return null;
		}
		HbConstructedStrategyDescriptor hbConstructedStrategyDescriptor = Strategies[0];
		if (!hbConstructedStrategyDescriptor.Name.Equals(value, StringComparison.OrdinalIgnoreCase) && !hbConstructedStrategyDescriptor.Label.Equals(value, StringComparison.OrdinalIgnoreCase) && !hbConstructedStrategyDescriptor.DeckName.Equals(value, StringComparison.OrdinalIgnoreCase))
		{
			return null;
		}
		return hbConstructedStrategyDescriptor;
	}

	private static string NormalizeDisplayAlias(string value)
	{
		string text = value.Trim();
		if (text.StartsWith("HB2.2 ", StringComparison.OrdinalIgnoreCase))
		{
			string text2 = text;
			text = text2.Substring(6, text2.Length - 6).Trim();
		}
		if (text.EndsWith("（待实测）", StringComparison.Ordinal))
		{
			string text2 = text;
			text = text2.Substring(0, text2.Length - 5).Trim();
		}
		if (text.EndsWith("策略", StringComparison.Ordinal))
		{
			string text2 = text;
			text = text2.Substring(0, text2.Length - 2).Trim();
		}
		return text;
	}
}
