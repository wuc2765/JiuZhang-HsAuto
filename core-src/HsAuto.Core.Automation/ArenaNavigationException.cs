using System;

namespace HsAuto.Core.Automation;

public sealed class ArenaNavigationException : Exception
{
	public ArenaNavigationException(string message)
		: base(message)
	{
	}
}
