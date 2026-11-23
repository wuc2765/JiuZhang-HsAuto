using System;
using System.Collections.Generic;
using System.Linq;
using HsAuto.Core.Models;

namespace HsAuto.Core.Configuration;

public static class GoldStudioPresetDeckPolicy
{
	public static IReadOnlyList<ConstructedRotationDeck> Select(IReadOnlyList<ConstructedRotationDeck> catalog, IReadOnlyList<string> names, ConstructedFormat mode)
	{
		ConstructedRotationDeck[] usable = (from d in catalog
			where mode != ConstructedFormat.Standard || d.Format == ConstructedFormat.Standard
			select d with
			{
				Format = mode
			}).ToArray();
		if (names.Count == 0)
		{
			return usable.Take(1).ToArray();
		}
		return (from n in names
			select usable.FirstOrDefault((ConstructedRotationDeck d) => d.Name.Equals(n.Trim(), StringComparison.OrdinalIgnoreCase)) into d
			where d != null
			select (d)).DistinctBy((ConstructedRotationDeck d) => d.Name, StringComparer.OrdinalIgnoreCase).ToArray();
	}

	public static ConstructedRotationDeck? AvailableFrom(IReadOnlyList<ConstructedRotationDeck> ordered, string requestedName, IReadOnlyList<ConstructedRotationDeck> available)
	{
		int num = Enumerable.Range(0, ordered.Count).FirstOrDefault((int i) => ordered[i].Name.Equals(requestedName, StringComparison.OrdinalIgnoreCase), 0);
		for (int num2 = 0; num2 < ordered.Count; num2++)
		{
			ConstructedRotationDeck candidate = ordered[(num + num2) % ordered.Count];
			if (available.Any((ConstructedRotationDeck d) => d.Name.Equals(candidate.Name, StringComparison.OrdinalIgnoreCase) && (candidate.Format != ConstructedFormat.Standard || d.Format == ConstructedFormat.Standard)))
			{
				return candidate;
			}
		}
		return null;
	}
}
