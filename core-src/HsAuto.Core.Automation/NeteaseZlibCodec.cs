using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;

namespace HsAuto.Core.Automation;

public static class NeteaseZlibCodec
{
	private sealed record NativeApi(CompressBoundDelegate CompressBound, Compress2Delegate Compress2);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	private delegate uint CompressBoundDelegate(uint sourceLength);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	private delegate int Compress2Delegate(nint destination, ref uint destinationLength, nint source, uint sourceLength, int level);

	private const string ResourceName = "HsAuto.Core.zlib1.dll";

	private const string FileName = "zlib1-1.2.13-x64.dll";

	private const int ZOk = 0;

	private const int CompressionLevel = 9;

	private static readonly Lazy<NativeApi> Api = new Lazy<NativeApi>(Load, LazyThreadSafetyMode.ExecutionAndPublication);

	public static void WarmUp()
	{
		_ = Api.Value;
	}

	public static byte[] Compress(byte[] input)
	{
		ArgumentNullException.ThrowIfNull(input, "input");
		NativeApi value = Api.Value;
		checked
		{
			uint num = value.CompressBound((uint)input.Length);
			byte[] array = new byte[num];
			uint destinationLength = num;
			GCHandle gCHandle = GCHandle.Alloc(input, GCHandleType.Pinned);
			GCHandle gCHandle2 = GCHandle.Alloc(array, GCHandleType.Pinned);
			try
			{
				int num2 = value.Compress2(gCHandle2.AddrOfPinnedObject(), ref destinationLength, gCHandle.AddrOfPinnedObject(), (uint)input.Length, 9);
				if (num2 != 0)
				{
					throw new InvalidOperationException($"zlib 1.2.13 压缩失败，返回码 {num2}。");
				}
			}
			finally
			{
				gCHandle2.Free();
				gCHandle.Free();
			}
			return array.AsSpan(0, (int)destinationLength).ToArray();
		}
	}

	private static NativeApi Load()
	{
		if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
		{
			throw new PlatformNotSupportedException("最强AI2.0 的盒子同构压缩仅支持 Windows x64。");
		}
		string text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HsAuto", "Ai2", "native");
		Directory.CreateDirectory(text);
		string text2 = Path.Combine(text, "zlib1-1.2.13-x64.dll");
		using Stream stream = typeof(NeteaseZlibCodec).Assembly.GetManifestResourceStream("HsAuto.Core.zlib1.dll") ?? throw new InvalidOperationException("最强AI2.0 缺少内嵌 zlib 1.2.13。");
		using MemoryStream memoryStream = new MemoryStream();
		stream.CopyTo(memoryStream);
		byte[] array = memoryStream.ToArray();
		bool flag = !File.Exists(text2);
		if (!flag)
		{
			try
			{
				flag = !Enumerable.SequenceEqual(SHA256.HashData(File.ReadAllBytes(text2)), SHA256.HashData(array));
			}
			catch (IOException)
			{
				flag = true;
			}
		}
		if (flag)
		{
			string text3 = text2 + ".tmp";
			File.WriteAllBytes(text3, array);
			File.Move(text3, text2, overwrite: true);
		}
		nint handle = NativeLibrary.Load(text2);
		return new NativeApi(Marshal.GetDelegateForFunctionPointer<CompressBoundDelegate>(NativeLibrary.GetExport(handle, "compressBound")), Marshal.GetDelegateForFunctionPointer<Compress2Delegate>(NativeLibrary.GetExport(handle, "compress2")));
	}
}
