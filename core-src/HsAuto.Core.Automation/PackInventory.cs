using System.Collections.Generic;
using System.Linq;

namespace HsAuto.Core.Automation;

public sealed class PackInventory
{
	public PackStack[] Stacks { get; }

	public bool Pending { get; }

	public int Total => Stacks.Sum((PackStack s) => s.Count);

	public PackInventory(PackStack[] stacks, bool pending)
	{
		Stacks = (from s in stacks
			orderby s.IsCatchup descending, s.Id
			select s).ToArray();
		Pending = pending;
	}

	public bool Matches(IEnumerable<PackStack> expected)
	{
		return Stacks.Select((PackStack s) => (Id: s.Id, Count: s.Count)).SequenceEqual(expected.Select((PackStack s) => (Id: s.Id, Count: s.Count)));
	}
}
