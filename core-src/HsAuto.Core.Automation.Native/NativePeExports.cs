using System;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Text;

namespace HsAuto.Core.Automation.Native;

internal sealed class NativePeExports
{
	private readonly byte[] _bytes;

	private readonly ImmutableArray<SectionHeader> _sections;

	private readonly int _exportDirectory;

	public NativePeExports(byte[] bytes)
	{
		_bytes = bytes;
		using PEReader pEReader = new PEReader(new MemoryStream(bytes, writable: false));
		_sections = pEReader.PEHeaders.SectionHeaders;
		_exportDirectory = pEReader.PEHeaders.PEHeader.ExportTableDirectory.RelativeVirtualAddress;
	}

	public ReadOnlySpan<byte> AtRva(int rva, int size)
	{
		foreach (SectionHeader section in _sections)
		{
			if (rva >= section.VirtualAddress && rva - section.VirtualAddress + size <= section.SizeOfRawData)
			{
				return _bytes.AsSpan(section.PointerToRawData + rva - section.VirtualAddress, size);
			}
		}
		throw new InvalidDataException("PE RVA outside file sections.");
	}

	public int GetExport(string name)
	{
		ReadOnlySpan<byte> readOnlySpan = AtRva(_exportDirectory, 40);
		int num = BinaryPrimitives.ReadInt32LittleEndian(readOnlySpan.Slice(24, readOnlySpan.Length - 24));
		int num2 = BinaryPrimitives.ReadInt32LittleEndian(readOnlySpan.Slice(28, readOnlySpan.Length - 28));
		int num3 = BinaryPrimitives.ReadInt32LittleEndian(readOnlySpan.Slice(32, readOnlySpan.Length - 32));
		int num4 = BinaryPrimitives.ReadInt32LittleEndian(readOnlySpan.Slice(36, readOnlySpan.Length - 36));
		if ((num < 0 || num > 100000) ? true : false)
		{
			throw new InvalidDataException("Invalid PE exports.");
		}
		for (int i = 0; i < num; i++)
		{
			ReadOnlySpan<byte> span = AtRva(BinaryPrimitives.ReadInt32LittleEndian(AtRva(num3 + i * 4, 4)), 128);
			int num5 = span.IndexOf((byte)0);
			if (num5 >= 0 && Encoding.ASCII.GetString(span.Slice(0, num5)) == name)
			{
				ushort num6 = BinaryPrimitives.ReadUInt16LittleEndian(AtRva(num4 + i * 2, 2));
				return BinaryPrimitives.ReadInt32LittleEndian(AtRva(num2 + num6 * 4, 4));
			}
		}
		throw new MissingMethodException(name);
	}
}
