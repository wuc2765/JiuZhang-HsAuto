using System;
using System.Linq;

namespace HsAuto.Core.Monitoring;

public static class RuntimeLogFilter
{
	public static string AccountMarker(string accountId)
	{
		return "[账号:" + accountId + "]";
	}

	public static bool Matches(string line, string? accountId)
	{
		if (!string.IsNullOrEmpty(accountId))
		{
			return line.Contains(AccountMarker(accountId), StringComparison.Ordinal);
		}
		return true;
	}

	public static string PreserveMultilineScope(string message)
	{
		if (!message.Contains('\n'))
		{
			return message;
		}
		int num = message.IndexOf("[账号:", StringComparison.Ordinal);
		if (num < 0)
		{
			return message;
		}
		int num2 = message.IndexOf(']', num);
		if (num2 < 0)
		{
			return message;
		}
		int num3 = num;
		string marker = message.Substring(num3, num2 + 1 - num3);
		return string.Join('\n', from line in message.Split('\n')
			select (line.Length != 0 && !line.Contains(marker, StringComparison.Ordinal)) ? (marker + " " + line) : line);
	}

	public static string Display(string line)
	{
		int num = line.IndexOf("[账号:", StringComparison.Ordinal);
		if (num < 0)
		{
			return line;
		}
		int num2 = line.IndexOf(']', num);
		if (num2 < 0)
		{
			return line;
		}
		if (num > 0 && line[num - 1] == ' ')
		{
			num--;
		}
		return line.Remove(num, num2 - num + 1);
	}
}
