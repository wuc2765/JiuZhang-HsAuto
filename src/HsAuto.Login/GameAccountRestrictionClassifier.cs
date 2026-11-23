using System;

namespace HsAuto.Login;

public static class GameAccountRestrictionClassifier
{
	public const string GameAccountBannedState = "game-account-banned";

	public const string GameAccountSuspendedState = "game-account-suspended";

	public const string BattleNetAccountBannedState = "battlenet-account-banned";

	public static bool TryClassify(int errorCode, string? errorName, out string restrictionState)
	{
		string text;
		if (errorCode != 52)
		{
			if (errorCode != 53)
			{
				if (errorCode != 96 || !(errorName == "ERROR_BATTLENET_ACCOUNT_BANNED"))
				{
					goto IL_0056;
				}
				text = "battlenet-account-banned";
			}
			else
			{
				if (!(errorName == "ERROR_GAME_ACCOUNT_SUSPENDED"))
				{
					goto IL_0056;
				}
				text = "game-account-suspended";
			}
		}
		else
		{
			if (!(errorName == "ERROR_GAME_ACCOUNT_BANNED"))
			{
				goto IL_0056;
			}
			text = "game-account-banned";
		}
		goto IL_005c;
		IL_0056:
		text = "";
		goto IL_005c;
		IL_005c:
		restrictionState = text;
		return restrictionState.Length > 0;
	}

	public static bool IsRestrictedState(string? restrictionState)
	{
		if (!string.Equals(restrictionState, "game-account-banned", StringComparison.Ordinal) && !string.Equals(restrictionState, "game-account-suspended", StringComparison.Ordinal))
		{
			return string.Equals(restrictionState, "battlenet-account-banned", StringComparison.Ordinal);
		}
		return true;
	}
}
