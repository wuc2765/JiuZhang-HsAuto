using System;
using System.Linq;

namespace HsAuto.Core.Monitoring;

public static class MemoryFailure
{
	public static bool Is(string? message)
	{
		if (message == null || !message.Contains("OutOfMemoryException", StringComparison.OrdinalIgnoreCase))
		{
			return message?.Contains("System.OutOfMemory", StringComparison.OrdinalIgnoreCase) ?? false;
		}
		return true;
	}

	public static bool Is(Exception exception)
	{
		for (Exception ex = exception; ex != null; ex = ex.InnerException)
		{
			if (ex is OutOfMemoryException || Is(ex.Message))
			{
				return true;
			}
			if (ex is AggregateException { InnerExceptions: var innerExceptions } && innerExceptions.Any(Is))
			{
				return true;
			}
		}
		return false;
	}
}
