using System;
using System.Linq;

namespace HsAuto.Core.Automation;

public static class NeteaseDirectCipher
{
	public static byte[] Apply(byte[] input, NeteaseDirectRequestProfile profile)
	{
		ArgumentNullException.ThrowIfNull(input, "input");
		ArgumentNullException.ThrowIfNull(profile, "profile");
		return Apply(input.AsSpan(), profile);
	}

	internal static byte[] Apply(ReadOnlySpan<byte> input, NeteaseDirectRequestProfile profile)
	{
		byte[] array = CreateStream(profile, input.Length);
		byte[] array2 = new byte[input.Length];
		for (int i = 0; i < input.Length; i++)
		{
			array2[i] = (byte)(input[i] ^ array[i]);
		}
		return array2;
	}

	internal static byte[] CreateStream(NeteaseDirectRequestProfile profile, int length)
	{
		if (profile.Rc4Key.Length == 16)
		{
			byte[] array = (from value in Enumerable.Range(0, 256)
				select (byte)value).ToArray();
			int num = 0;
			for (int num2 = 0; num2 < array.Length; num2++)
			{
				num = (num + array[num2] + profile.Rc4Key[num2 % profile.Rc4Key.Length]) & 0xFF;
				ref byte reference = ref array[num2];
				ref byte reference2 = ref array[num];
				byte b = array[num];
				byte b2 = array[num2];
				reference = b;
				reference2 = b2;
			}
			return GenerateFromState(array, 0, 0, length);
		}
		if (profile.Rc4State.Length == 256)
		{
			return GenerateFromState(profile.Rc4State.ToArray(), profile.Rc4X, profile.Rc4Y, length);
		}
		if (length > profile.XorStream.Length)
		{
			throw new InvalidOperationException($"最强AI2.0 当前数据 {length} 字节，超过旧版编解码材料 {profile.XorStream.Length} 字节；请重新采集会话键。");
		}
		return profile.XorStream.AsSpan(0, length).ToArray();
	}

	private static byte[] GenerateFromState(byte[] state, int x, int y, int length)
	{
		byte[] array = new byte[length];
		for (int i = 0; i < array.Length; i++)
		{
			x = (x + 1) & 0xFF;
			y = (y + state[x]) & 0xFF;
			ref byte reference = ref state[x];
			ref byte reference2 = ref state[y];
			byte b = state[y];
			byte b2 = state[x];
			reference = b;
			reference2 = b2;
			array[i] = state[(state[x] + state[y]) & 0xFF];
		}
		return array;
	}
}
