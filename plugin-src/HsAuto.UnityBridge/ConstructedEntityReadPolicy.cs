using System;
using System.Collections.Generic;

namespace HsAuto.UnityBridge;

internal static class ConstructedEntityReadPolicy
{
	internal static bool Include(string zone, int entityId, ISet<int> currentInputEntities)
	{
		if (currentInputEntities != null && string.Equals(zone, "SETASIDE", StringComparison.OrdinalIgnoreCase))
		{
			return currentInputEntities.Contains(entityId);
		}
		return true;
	}
}
