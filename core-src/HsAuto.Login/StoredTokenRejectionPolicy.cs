using System;

namespace HsAuto.Login;

public static class StoredTokenRejectionPolicy
{
	public static bool IsConfirmed(bool nativeRetryRejected, string? fetchedBefore, string? submittedBefore, string? savedToken)
	{
		if (nativeRetryRejected && !string.IsNullOrWhiteSpace(savedToken) && string.Equals(savedToken, fetchedBefore, StringComparison.Ordinal))
		{
			return string.Equals(savedToken, submittedBefore, StringComparison.Ordinal);
		}
		return false;
	}
}
