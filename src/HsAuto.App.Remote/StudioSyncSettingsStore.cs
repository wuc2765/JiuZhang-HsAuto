using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HsAuto.App.Remote;

internal static class StudioSyncSettingsStore
{
	private struct DataBlob
	{
		public int Size;

		public nint Data;
	}

	private const uint CryptProtectUiForbidden = 1u;

	private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("HsAuto.StudioSync.v1");

	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
	{
		WriteIndented = true
	};

	private static readonly object SyncRoot = new object();

	public static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HsAuto", "studio-sync.bin");

	public static StudioSyncSettings Load()
	{
		lock (SyncRoot)
		{
			try
			{
				if (!File.Exists(FilePath))
				{
					return new StudioSyncSettings();
				}
				return JsonSerializer.Deserialize<StudioSyncSettings>(Unprotect(File.ReadAllBytes(FilePath)), JsonOptions) ?? new StudioSyncSettings();
			}
			catch
			{
				return new StudioSyncSettings();
			}
		}
	}

	public static void Save(StudioSyncSettings settings)
	{
		lock (SyncRoot)
		{
			Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
			byte[] bytes = Protect(JsonSerializer.SerializeToUtf8Bytes(settings, JsonOptions));
			string text = FilePath + ".tmp";
			File.WriteAllBytes(text, bytes);
			File.Move(text, FilePath, overwrite: true);
		}
	}

	public static string HashLicenseKey(string key)
	{
		return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((key ?? "").Trim().ToUpperInvariant())));
	}

	private static byte[] Protect(byte[] value)
	{
		return Transform(value, protect: true);
	}

	private static byte[] Unprotect(byte[] value)
	{
		return Transform(value, protect: false);
	}

	private static byte[] Transform(byte[] value, bool protect)
	{
		DataBlob dataIn = CreateBlob(value);
		DataBlob entropy = CreateBlob(Entropy);
		try
		{
			if (!(protect ? CryptProtectData(ref dataIn, "HsAuto remote control", ref entropy, IntPtr.Zero, IntPtr.Zero, 1u, out var dataOut) : CryptUnprotectData(ref dataIn, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, 1u, out dataOut)))
			{
				throw new CryptographicException(Marshal.GetLastWin32Error());
			}
			try
			{
				byte[] array = new byte[dataOut.Size];
				Marshal.Copy(dataOut.Data, array, 0, dataOut.Size);
				return array;
			}
			finally
			{
				LocalFree(dataOut.Data);
			}
		}
		finally
		{
			FreeBlob(dataIn);
			FreeBlob(entropy);
		}
	}

	private static DataBlob CreateBlob(byte[] bytes)
	{
		DataBlob result = new DataBlob
		{
			Size = bytes.Length,
			Data = Marshal.AllocHGlobal(bytes.Length)
		};
		Marshal.Copy(bytes, 0, result.Data, bytes.Length);
		return result;
	}

	private static void FreeBlob(DataBlob blob)
	{
		if (blob.Data != IntPtr.Zero)
		{
			Marshal.FreeHGlobal(blob.Data);
		}
	}

	[DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool CryptProtectData(ref DataBlob dataIn, string description, ref DataBlob entropy, nint reserved, nint prompt, uint flags, out DataBlob dataOut);

	[DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool CryptUnprotectData(ref DataBlob dataIn, nint description, ref DataBlob entropy, nint reserved, nint prompt, uint flags, out DataBlob dataOut);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern nint LocalFree(nint memory);
}
