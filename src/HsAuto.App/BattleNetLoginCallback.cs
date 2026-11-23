using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace HsAuto.App;

internal static class BattleNetLoginCallback
{
	private static readonly Regex Token = new Regex("\\A[A-Z]{2,5}-[A-Za-z0-9]{20,}-(?<owner>[0-9]{4,})\\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

	internal static bool IsOfficialUri(string? value)
	{
		bool flag = Uri.TryCreate(value, UriKind.Absolute, out Uri result) && result.Scheme == "https" && result.Port == 443 && result.UserInfo.Length == 0;
		if (flag)
		{
			bool flag2;
			switch (result.Host)
			{
			case "account.battle.net":
			case "identity.battle.net":
			case "account.battlenet.com.cn":
				flag2 = true;
				break;
			default:
				flag2 = false;
				break;
			}
			flag = flag2;
		}
		return flag;
	}

	internal static bool TryRead(string? target, string? previousNavigation, out string token)
	{
		token = "";
		if (!IsOfficialUri(previousNavigation) || target == null || target.Length > 16384 || !Uri.TryCreate(target, UriKind.Absolute, out Uri result) || result.Scheme != "http" || result.Host != "localhost" || result.Port != 0 || result.AbsolutePath != "/" || result.UserInfo.Length != 0 || result.Fragment.Length != 0)
		{
			return false;
		}
		Dictionary<string, string> dictionary = new Dictionary<string, string>(StringComparer.Ordinal);
		try
		{
			string[] array = result.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
			for (int i = 0; i < array.Length; i++)
			{
				string[] array2 = array[i].Split('=', 2);
				if (array2.Length != 2 || !dictionary.TryAdd(Uri.UnescapeDataString(array2[0]), Uri.UnescapeDataString(array2[1])))
				{
					return false;
				}
			}
		}
		catch (UriFormatException)
		{
			return false;
		}
		if (!dictionary.TryGetValue("ST", out var value) || value.Length > 4096 || !dictionary.TryGetValue("accountId", out var value2))
		{
			return false;
		}
		Match match = Token.Match(value);
		if (!match.Success || match.Groups["owner"].Value != value2)
		{
			return false;
		}
		token = value;
		return true;
	}
}
