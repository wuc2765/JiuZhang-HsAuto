using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace HsAuto.Login;

public static class BattleNetLaunchOptionStore
{
	private struct DataBlob
	{
		public int CbData;

		public nint PbData;
	}

	private const uint CryptProtectUiForbidden = 1u;

	private const string LaunchOptionsSubKey = "Software\\Blizzard Entertainment\\Battle.net\\Launch Options\\WTCG";

	private const string WebTokenValueName = "WEB_TOKEN";

	private const string RegionValueName = "REGION";

	private static readonly byte[] BattleNetEntropy = new byte[16]
	{
		200, 118, 244, 174, 76, 149, 46, 254, 242, 250,
		15, 84, 25, 192, 156, 67
	};

	public static void WriteWebToken(string token, string? region = null)
	{
		if (!OperatingSystem.IsWindows())
		{
			throw new PlatformNotSupportedException("Battle.net launch options are only supported on Windows.");
		}
		if (string.IsNullOrWhiteSpace(token))
		{
			throw new InvalidOperationException("账号没有可用于启动的 Token。");
		}
		byte[] value = ProtectForBattleNet(token.Trim());
		string value2 = NormalizeRegion(string.IsNullOrWhiteSpace(region) ? LoginCredentialStore.InferRegion(token) : region);
		using RegistryKey registryKey = Registry.CurrentUser.CreateSubKey("Software\\Blizzard Entertainment\\Battle.net\\Launch Options\\WTCG", writable: true) ?? throw new InvalidOperationException("无法打开 Battle.net 启动项注册表。");
		registryKey.SetValue("REGION", value2, RegistryValueKind.String);
		registryKey.SetValue("WEB_TOKEN", value, RegistryValueKind.Binary);
	}

	public static void ClearWebToken()
	{
		if (!OperatingSystem.IsWindows())
		{
			return;
		}
		try
		{
			using RegistryKey registryKey = Registry.CurrentUser.OpenSubKey("Software\\Blizzard Entertainment\\Battle.net\\Launch Options\\WTCG", writable: true);
			registryKey?.DeleteValue("WEB_TOKEN", throwOnMissingValue: false);
		}
		catch
		{
		}
	}

	private static byte[] ProtectForBattleNet(string token)
	{
		return Protect(Encoding.UTF8.GetBytes(token), BattleNetEntropy);
	}

	private static string NormalizeRegion(string? region)
	{
		string text = (region ?? "").Trim().ToUpperInvariant();
		if (!string.IsNullOrWhiteSpace(text))
		{
			return text;
		}
		return "CN";
	}

	private static byte[] Protect(byte[] plainText, byte[] optionalEntropy)
	{
		DataBlob blob = default;
		DataBlob blob2 = default;
		DataBlob dataOut = default;
		try
		{
			InitBlob(plainText, ref blob);
			InitBlob(optionalEntropy, ref blob2);
			if (!CryptProtectData(ref blob, "", ref blob2, IntPtr.Zero, IntPtr.Zero, 1u, ref dataOut))
			{
				throw new CryptographicException("Battle.net WEB_TOKEN DPAPI encryption failed.", new Win32Exception(Marshal.GetLastWin32Error()));
			}
			byte[] array = new byte[dataOut.CbData];
			Marshal.Copy(dataOut.PbData, array, 0, array.Length);
			return array;
		}
		finally
		{
			FreeBlob(blob);
			FreeBlob(blob2);
			FreeBlob(dataOut);
		}
	}

	private static void InitBlob(byte[] data, ref DataBlob blob)
	{
		blob.CbData = data.Length;
		blob.PbData = Marshal.AllocHGlobal(data.Length);
		Marshal.Copy(data, 0, blob.PbData, data.Length);
	}

	private static void FreeBlob(DataBlob blob)
	{
		if (blob.PbData != IntPtr.Zero)
		{
			Marshal.FreeHGlobal(blob.PbData);
		}
	}

	[DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool CryptProtectData(ref DataBlob dataIn, string? dataDescription, ref DataBlob optionalEntropy, nint reserved, nint promptStruct, uint flags, ref DataBlob dataOut);
}
