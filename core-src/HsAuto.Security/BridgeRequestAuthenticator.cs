using System;
using System.Security.Cryptography;

namespace HsAuto.Security;

public static class BridgeRequestAuthenticator
{
	public static BridgeRequestAuthentication Create(string capabilityToken, DateTime utcNow)
	{
		long timestampUnixMilliseconds = new DateTimeOffset(utcNow.ToUniversalTime()).ToUnixTimeMilliseconds();
		byte[] array = new byte[16];
		using (RandomNumberGenerator randomNumberGenerator = RandomNumberGenerator.Create())
		{
			randomNumberGenerator.GetBytes(array);
		}
		string nonce = Convert.ToBase64String(array);
		return new BridgeRequestAuthentication
		{
			CapabilityToken = (capabilityToken ?? ""),
			TimestampUnixMilliseconds = timestampUnixMilliseconds,
			Nonce = nonce
		};
	}
}
