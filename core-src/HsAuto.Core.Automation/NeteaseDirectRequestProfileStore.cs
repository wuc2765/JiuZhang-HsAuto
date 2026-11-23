using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HsAuto.Core.Automation;

public static class NeteaseDirectRequestProfileStore
{
	private struct DataBlob
	{
		public int CbData;

		public nint PbData;
	}

	private const uint CryptProtectUiForbidden = 1u;

	private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("HsAuto.NeteaseDirectRequestProfile.v1");

	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);

	public static string ProfilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HsAuto", "Ai2", "request-profile.dpapi");

	public static bool HasUsableProfileForCurrentUser()
	{
		try
		{
			Load();
			return true;
		}
		catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException || ex is CryptographicException || ex is JsonException) ? true : false)
		{
			return false;
		}
	}

	public static void Save(NeteaseDirectRequestProfile profile)
	{
		ArgumentNullException.ThrowIfNull(profile, "profile");
		profile.Validate();
		if (!OperatingSystem.IsWindows())
		{
			throw new PlatformNotSupportedException("最强AI2.0 鉴权存储仅支持 Windows。");
		}
		Directory.CreateDirectory(Path.GetDirectoryName(ProfilePath));
		byte[] bytes = Protect(JsonSerializer.SerializeToUtf8Bytes(profile, JsonOptions));
		string text = ProfilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
		try
		{
			File.WriteAllBytes(text, bytes);
			File.Move(text, ProfilePath, overwrite: true);
		}
		finally
		{
			if (File.Exists(text))
			{
				File.Delete(text);
			}
		}
	}

	public static NeteaseDirectRequestProfile Load()
	{
		if (!File.Exists(ProfilePath))
		{
			throw new FileNotFoundException("AI2.0 本机鉴权尚未就绪，正在等待自动采集。", ProfilePath);
		}
		NeteaseDirectRequestProfile? neteaseDirectRequestProfile = JsonSerializer.Deserialize<NeteaseDirectRequestProfile>(Unprotect(File.ReadAllBytes(ProfilePath)), JsonOptions) ?? throw new InvalidDataException("最强AI2.0 鉴权文件为空。");
		neteaseDirectRequestProfile.Validate();
		return neteaseDirectRequestProfile;
	}

	public static void SaveRc4Key(ReadOnlySpan<byte> key)
	{
		if (key.Length != 16)
		{
			throw new InvalidDataException("最强AI2.0 RC4 会话键必须为 16 字节。");
		}
		Save(Load() with
		{
			Rc4Key = key.ToArray()
		});
	}

	private static byte[] Protect(byte[] plainText)
	{
		return Transform(plainText, protect: true);
	}

	private static byte[] Unprotect(byte[] cipherText)
	{
		return Transform(cipherText, protect: false);
	}

	private static byte[] Transform(byte[] input, bool protect)
	{
		if (!OperatingSystem.IsWindows())
		{
			throw new PlatformNotSupportedException("DPAPI 仅支持 Windows。");
		}
		DataBlob dataIn = CreateBlob(input);
		DataBlob optionalEntropy = CreateBlob(Entropy);
		DataBlob dataOut = default;
		try
		{
			if (!(protect ? CryptProtectData(ref dataIn, "HsAuto 最强AI2.0", ref optionalEntropy, IntPtr.Zero, IntPtr.Zero, 1u, ref dataOut) : CryptUnprotectData(ref dataIn, IntPtr.Zero, ref optionalEntropy, IntPtr.Zero, IntPtr.Zero, 1u, ref dataOut)))
			{
				throw new CryptographicException(protect ? "最强AI2.0 鉴权加密失败。" : "最强AI2.0 鉴权解密失败。", new Win32Exception(Marshal.GetLastWin32Error()));
			}
			byte[] array = new byte[dataOut.CbData];
			Marshal.Copy(dataOut.PbData, array, 0, array.Length);
			return array;
		}
		finally
		{
			FreeInputBlob(dataIn);
			FreeInputBlob(optionalEntropy);
			if (dataOut.PbData != IntPtr.Zero)
			{
				LocalFree(dataOut.PbData);
			}
		}
	}

	private static DataBlob CreateBlob(byte[] value)
	{
		DataBlob result = new DataBlob
		{
			CbData = value.Length
		};
		result.PbData = Marshal.AllocHGlobal(value.Length);
		Marshal.Copy(value, 0, result.PbData, value.Length);
		return result;
	}

	private static void FreeInputBlob(DataBlob blob)
	{
		if (blob.PbData != IntPtr.Zero)
		{
			Marshal.FreeHGlobal(blob.PbData);
		}
	}

	[DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool CryptProtectData(ref DataBlob dataIn, string description, ref DataBlob optionalEntropy, nint reserved, nint prompt, uint flags, ref DataBlob dataOut);

	[DllImport("crypt32.dll", SetLastError = true)]
	private static extern bool CryptUnprotectData(ref DataBlob dataIn, nint description, ref DataBlob optionalEntropy, nint reserved, nint prompt, uint flags, ref DataBlob dataOut);

	[DllImport("kernel32.dll")]
	private static extern nint LocalFree(nint memory);
}
