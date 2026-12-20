using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HsAuto.Core.Automation.Native;

internal sealed class RemoteMonoRuntime : IDisposable
{
	internal sealed record NativeField(int Offset, bool IsStatic, ulong Type);

	internal const string InvalidReadBounds = "Invalid remote address or read bound.";

	internal const string ObjectUnavailable = "Remote object changed or became unavailable.";

	internal const string SupportedRuntimeSha256 = "86A5A4DE6BCD74A637D63C96D822DC989D4FFAED6EF1C15C0E6E1F528AE6708F";

	internal const string Unity6000RuntimeSha256 = "D5F7DD6AA2F367A220A6C61A6E85AFADE4DB7730139779BCD869BCDF69FA1D79";

	private readonly SafeProcessHandle _handle;

	private readonly Process _process;

	private readonly ulong _base;

	private readonly ulong _assemblyListAddress;

	private readonly int _domainId;

	private readonly bool _battlegrounds;

	private readonly Dictionary<ulong, string> _names = new Dictionary<ulong, string>();

	private readonly Dictionary<ulong, ulong> _snapshotTypes = new Dictionary<ulong, ulong>();

	private readonly Dictionary<ulong, IReadOnlyDictionary<string, NativeField>> _fields = new Dictionary<ulong, IReadOnlyDictionary<string, NativeField>>();

	private readonly Dictionary<string, ulong> _classes = new Dictionary<string, ulong>(StringComparer.Ordinal);

	public long BytesRead { get; private set; }

	public long ReadCalls { get; private set; }

	public int ProcessId => _process.Id;

	public DateTime ProcessStartTimeUtc { get; }

	public IReadOnlyDictionary<string, ulong> Classes => _classes;

	internal static bool IsSupportedRuntime(string sha256)
	{
		if (sha256 == "86A5A4DE6BCD74A637D63C96D822DC989D4FFAED6EF1C15C0E6E1F528AE6708F" || sha256 == "D5F7DD6AA2F367A220A6C61A6E85AFADE4DB7730139779BCD869BCDF69FA1D79")
		{
			return true;
		}
		return false;
	}

	public RemoteMonoRuntime(int processId, bool battlegrounds = false)
	{
		_battlegrounds = battlegrounds;
		if (!Environment.Is64BitProcess || !OperatingSystem.IsWindows())
		{
			throw new PlatformNotSupportedException("最强AI3.0 需要 Windows x64 读取器。");
		}
		_process = Process.GetProcessById(processId);
		try
		{
			if (!string.Equals(_process.ProcessName, "Hearthstone", StringComparison.OrdinalIgnoreCase))
			{
				throw new InvalidOperationException("目标必须是已绑定账号的 Hearthstone 进程。");
			}
			ProcessStartTimeUtc = _process.StartTime.ToUniversalTime();
			ProcessModule processModule = ((IEnumerable)_process.Modules).Cast<ProcessModule>().Single((ProcessModule m) => m.ModuleName.Equals("mono-2.0-bdwgc.dll", StringComparison.OrdinalIgnoreCase));
			_base = (ulong)((IntPtr)processModule.BaseAddress).ToInt64();
			byte[] array = File.ReadAllBytes(processModule.FileName);
			if (!IsSupportedRuntime(Convert.ToHexString(SHA256.HashData(array))))
			{
				throw new NotSupportedException("AI3.0 暂不支持当前炉石运行库，请更新脚本客户端后重试。已停止读取，禁止猜测内存布局。");
			}
			_handle = OpenProcess(1040u, inherit: false, processId);
			if (_handle.IsInvalid)
			{
				throw new Win32Exception(Marshal.GetLastWin32Error());
			}
			NativePeExports nativePeExports = new NativePeExports(array);
			int export = nativePeExports.GetExport("mono_get_root_domain");
			_domainId = Int32(Pointer(RipAddress(nativePeExports, export, new byte[3] { 72, 139, 5 })) + 148);
			int domainId = _domainId;
			if ((domainId < 0 || domainId > 32) ? true : false)
			{
				throw new InvalidDataException("Invalid Mono domain.");
			}
			int export2 = nativePeExports.GetExport("mono_assembly_foreach");
			int num = nativePeExports.AtRva(export2, 192).IndexOf(new byte[3] { 72, 139, 13 });
			if (num < 0)
			{
				throw new InvalidDataException("Unsupported assembly list accessor.");
			}
			_assemblyListAddress = RipAddress(nativePeExports, export2 + num, new byte[3] { 72, 139, 13 });
			RefreshClasses();
		}
		catch
		{
			_handle?.Dispose();
			_process.Dispose();
			throw;
		}
	}

	public byte[] Read(ulong address, int length)
	{
		if (address < 65536 || address > 140737488355327L || length < 0 || length > 16777216 || (ulong)((long)address + (long)length) > 140737488355328uL)
		{
			throw new InvalidDataException("Invalid remote address or read bound.");
		}
		byte[] array = new byte[length];
		if (length == 0)
		{
			return array;
		}
		if (!ReadProcessMemory(_handle, (nuint)address, array, (nuint)length, out var read) || read != (nuint)length)
		{
			throw new IOException("Remote object changed or became unavailable.", new Win32Exception(Marshal.GetLastWin32Error()));
		}
		BytesRead += length;
		ReadCalls++;
		return array;
	}

	public ulong Pointer(ulong address)
	{
		return BinaryPrimitives.ReadUInt64LittleEndian(Read(address, 8));
	}

	public int Int32(ulong address)
	{
		return BinaryPrimitives.ReadInt32LittleEndian(Read(address, 4));
	}

	public byte Byte(ulong address)
	{
		return Read(address, 1)[0];
	}

	public string Utf8(ulong address)
	{
		if (address == 0L)
		{
			return "";
		}
		byte[] array = Read(address, 256);
		int num = Array.IndexOf(array, (byte)0);
		if (num < 0)
		{
			throw new InvalidDataException("Unterminated metadata name.");
		}
		return Encoding.UTF8.GetString(array, 0, num);
	}

	public string String(ulong address)
	{
		if (address == 0L)
		{
			return "";
		}
		int num = Int32(address + 16);
		if ((num < 0 || num > 8192) ? true : false)
		{
			throw new InvalidDataException("Invalid Mono string length.");
		}
		return Encoding.Unicode.GetString(Read(address + 20, num * 2));
	}

	public void BeginSnapshot()
	{
		if (_process.HasExited)
		{
			throw new InvalidOperationException("目标炉石已退出。");
		}
		_snapshotTypes.Clear();
	}

	public ulong ObjectClass(ulong address)
	{
		if (!_snapshotTypes.TryGetValue(address, out var value))
		{
			value = (_snapshotTypes[address] = Pointer(Pointer(address)));
		}
		return value;
	}

	public string ClassName(ulong klass)
	{
		if (!_names.TryGetValue(klass, out string value))
		{
			value = Utf8(Pointer(klass + 80)) + "." + Utf8(Pointer(klass + 72));
			_names.Add(klass, value);
		}
		return value;
	}

	public ulong FindClass(string name)
	{
		if (!_classes.TryGetValue(name, out var value))
		{
			throw new InvalidOperationException("Mono type is not initialized: " + name);
		}
		return value;
	}

	public void RefreshClasses()
	{
		HashSet<ulong> hashSet = new HashSet<ulong>();
		for (ulong num = Pointer(_assemblyListAddress); num != 0L; num = Pointer(num + 8))
		{
			if (hashSet.Count >= 512 || !hashSet.Add(num))
			{
				throw new InvalidDataException("Invalid assembly list.");
			}
			ulong num2 = Pointer(Pointer(num) + 96);
			string text = Utf8(Pointer(num2 + 48));
			bool flag;
			switch (text)
			{
			case "Assembly-CSharp":
			case "mscorlib":
			case "Blizzard.T5.Core":
			case "Blizzard.T5.Logging":
			case "BattleNet":
			case "Pegasus":
				flag = true;
				break;
			default:
				flag = false;
				break;
			}
			bool flag2 = !flag;
			if (flag2)
			{
				bool flag3 = _battlegrounds;
				if (flag3)
				{
					bool flag4 = ((text == "Blizzard.T5.ServiceLocator" || text == "blizzard.bgsclient") ? true : false);
					flag3 = flag4;
				}
				flag2 = !flag3;
			}
			if (!flag2)
			{
				ulong num3 = num2 + 1232;
				int num4 = Int32(num3 + 24);
				if ((num4 <= 0 || num4 > 100000) ? true : false)
				{
					throw new InvalidDataException("Invalid Mono type cache.");
				}
				byte[] array = Read(Pointer(num3 + 32), checked(num4 * 8));
				HashSet<ulong> hashSet2 = new HashSet<ulong>();
				for (int i = 0; i < num4; i++)
				{
					for (ulong num5 = BinaryPrimitives.ReadUInt64LittleEndian(array.AsSpan(i * 8, 8)); num5 != 0L; num5 = Pointer(num5 + 264))
					{
						if (hashSet2.Count >= 100000 || !hashSet2.Add(num5))
						{
							throw new InvalidDataException("Invalid Mono cache chain.");
						}
						_classes.TryAdd(ClassName(num5), num5);
					}
				}
			}
		}
	}

	public IReadOnlyDictionary<string, NativeField> Fields(ulong klass)
	{
		if (_fields.TryGetValue(klass, out IReadOnlyDictionary<string, NativeField> value))
		{
			return value;
		}
		Dictionary<string, NativeField> dictionary = new Dictionary<string, NativeField>(StringComparer.Ordinal);
		ulong num = Pointer(klass + 48);
		if (num != 0L)
		{
			foreach (KeyValuePair<string, NativeField> item in Fields(num))
			{
				dictionary.Add(item.Key, item.Value);
			}
		}
		ulong num2 = ((Byte(klass + 27) == 3) ? Pointer(Pointer(klass + 240)) : klass);
		int num3 = Int32(num2 + 256);
		if ((num3 < 0 || num3 > 20000) ? true : false)
		{
			throw new InvalidDataException("Invalid Mono field count.");
		}
		ulong num4 = Pointer(klass + 152);
		if (num3 != 0 && num4 == 0L)
		{
			throw new InvalidOperationException("Mono fields are not initialized: " + ClassName(klass));
		}
		byte[] array = ((num3 == 0) ? Array.Empty<byte>() : Read(num4, num3 * 32));
		for (int i = 0; i < num3; i++)
		{
			Span<byte> span = array.AsSpan(i * 32, 32);
			string key = Utf8(BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(8, span.Length - 8)));
			int offset = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(24, span.Length - 24));
			ulong num5 = BinaryPrimitives.ReadUInt64LittleEndian(span);
			ushort num6 = BinaryPrimitives.ReadUInt16LittleEndian(Read(num5 + 8, 2));
			dictionary[key] = new NativeField(offset, (num6 & 0x10) != 0, num5);
		}
		_fields.Add(klass, dictionary);
		return dictionary;
	}

	public ulong FieldAddress(ulong obj, string name)
	{
		NativeField nativeField = Fields(ObjectClass(obj))[name];
		if (nativeField.IsStatic || nativeField.Offset < 16)
		{
			throw new InvalidDataException("Expected instance field: " + name);
		}
		return obj + (uint)nativeField.Offset;
	}

	public ulong FieldPointer(ulong obj, string name)
	{
		return Pointer(FieldAddress(obj, name));
	}

	public int FieldInt32(ulong obj, string name)
	{
		return Int32(FieldAddress(obj, name));
	}

	public ulong Singleton(string type, string fieldName = "s_instance")
	{
		ulong num = FindClass(type);
		NativeField nativeField = Fields(num)[fieldName];
		if (!nativeField.IsStatic || nativeField.Offset < 0)
		{
			throw new InvalidDataException("Expected static field.");
		}
		ulong num2 = Pointer(num + 208);
		if (num2 == 0L)
		{
			return 0uL;
		}
		ulong num3 = Pointer(num2 + 8 + (ulong)((long)_domainId * 8L));
		if (num3 == 0L)
		{
			return 0uL;
		}
		if (Pointer(num3) != num)
		{
			throw new InvalidDataException("Mono vtable type mismatch.");
		}
		int num4 = Int32(num + 92);
		if ((num4 < 0 || num4 > 10000) ? true : false)
		{
			throw new InvalidDataException("Invalid Mono vtable size.");
		}
		ulong num5 = Pointer(num3 + 72 + (ulong)((long)num4 * 8L));
		if (num5 != 0L)
		{
			return Pointer(num5 + (uint)nativeField.Offset);
		}
		return 0uL;
	}

	public ulong[] ReferenceList(ulong list, int limit = 20000)
	{
		if (list == 0L)
		{
			return Array.Empty<ulong>();
		}
		ulong address = FieldAddress(list, "_size");
		int num = Int32(address);
		ulong address2 = FieldAddress(list, "_items");
		ulong num2 = Pointer(address2);
		if (num < 0 || num > limit)
		{
			throw new InvalidDataException("Invalid list size.");
		}
		if (num == 0)
		{
			return Array.Empty<ulong>();
		}
		if (Pointer(num2 + 24) < (ulong)num)
		{
			throw new InvalidDataException("List exceeds array.");
		}
		byte[] array = Read(num2 + 32, num * 8);
		if (num != Int32(address) || num2 != Pointer(address2))
		{
			throw new IOException("Remote list mutated.");
		}
		ulong[] array2 = new ulong[num];
		for (int i = 0; i < num; i++)
		{
			array2[i] = BinaryPrimitives.ReadUInt64LittleEndian(array.AsSpan(i * 8, 8));
		}
		return array2;
	}

	public int[] IntList(ulong list, int limit = 20000)
	{
		if (list == 0L)
		{
			return Array.Empty<int>();
		}
		int num = FieldInt32(list, "_size");
		if (num < 0 || num > limit)
		{
			throw new InvalidDataException("Invalid integer list size.");
		}
		if (num == 0)
		{
			return Array.Empty<int>();
		}
		ulong num2 = FieldPointer(list, "_items");
		if (Pointer(num2 + 24) < (ulong)num)
		{
			throw new InvalidDataException("Invalid integer array size.");
		}
		byte[] array = Read(num2 + 32, num * 4);
		if (num != FieldInt32(list, "_size") || num2 != FieldPointer(list, "_items"))
		{
			throw new IOException("Remote list mutated.");
		}
		int[] array2 = new int[num];
		for (int i = 0; i < num; i++)
		{
			array2[i] = BinaryPrimitives.ReadInt32LittleEndian(array.AsSpan(i * 4, 4));
		}
		return array2;
	}

	public IReadOnlyList<(int Key, ulong Value)> IntKeyDictionary(ulong dictionary, bool referenceValues, int limit = 20000)
	{
		if (dictionary == 0L)
		{
			return Array.Empty<(int, ulong)>();
		}
		IReadOnlyDictionary<string, NativeField> readOnlyDictionary = Fields(ObjectClass(dictionary));
		if (readOnlyDictionary.ContainsKey("m_values"))
		{
			dictionary = FieldPointer(dictionary, "m_values");
		}
		if (dictionary == 0L)
		{
			return Array.Empty<(int, ulong)>();
		}
		readOnlyDictionary = Fields(ObjectClass(dictionary));
		if (readOnlyDictionary.ContainsKey("keySlots"))
		{
			return IntKeyMap(dictionary, referenceValues, limit);
		}
		if (!readOnlyDictionary.ContainsKey("_entries"))
		{
			throw new InvalidDataException("Unsupported dictionary: " + ClassName(ObjectClass(dictionary)));
		}
		int num = FieldInt32(dictionary, "_version");
		int num2 = FieldInt32(dictionary, "_count");
		ulong num3 = FieldPointer(dictionary, "_entries");
		if (num2 < 0 || num2 > limit)
		{
			throw new InvalidDataException("Invalid dictionary size.");
		}
		if (num2 == 0)
		{
			return Array.Empty<(int, ulong)>();
		}
		if (Pointer(num3 + 24) < (ulong)num2)
		{
			throw new InvalidDataException("Dictionary exceeds array.");
		}
		int num4 = (referenceValues ? 24 : 16);
		byte[] array = Read(num3 + 32, num2 * num4);
		if (num != FieldInt32(dictionary, "_version") || num3 != FieldPointer(dictionary, "_entries"))
		{
			throw new IOException("Remote dictionary mutated.");
		}
		List<(int, ulong)> list = new List<(int, ulong)>(num2);
		for (int i = 0; i < num2; i++)
		{
			Span<byte> span = array.AsSpan(i * num4, num4);
			if (BinaryPrimitives.ReadInt32LittleEndian(span) >= 0)
			{
				int item = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(8, span.Length - 8));
				long item2;
				if (!referenceValues)
				{
					item2 = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(12, span.Length - 12));
				}
				else
				{
					item2 = (long)BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(16, span.Length - 16));
				}
				list.Add((item, (ulong)item2));
			}
		}
		return list;
	}

	private IReadOnlyList<(int Key, ulong Value)> IntKeyMap(ulong map, bool references, int limit)
	{
		int num = FieldInt32(map, "generation");
		int num2 = FieldInt32(map, "touchedSlots");
		if (num2 < 0 || num2 > limit)
		{
			throw new InvalidDataException("Invalid Map size.");
		}
		if (num2 == 0)
		{
			return Array.Empty<(int, ulong)>();
		}
		byte[] array = Read(FieldPointer(map, "linkSlots") + 32, num2 * 8);
		byte[] array2 = Read(FieldPointer(map, "keySlots") + 32, num2 * 4);
		byte[] array3 = Read(FieldPointer(map, "valueSlots") + 32, num2 * (references ? 8 : 4));
		if (num != FieldInt32(map, "generation"))
		{
			throw new IOException("Remote Map mutated.");
		}
		List<(int, ulong)> list = new List<(int, ulong)>();
		for (int i = 0; i < num2; i++)
		{
			if ((BinaryPrimitives.ReadInt32LittleEndian(array.AsSpan(i * 8, 4)) & int.MinValue) != 0)
			{
				list.Add((BinaryPrimitives.ReadInt32LittleEndian(array2.AsSpan(i * 4, 4)), references ? BinaryPrimitives.ReadUInt64LittleEndian(array3.AsSpan(i * 8, 8)) : ((ulong)BinaryPrimitives.ReadInt32LittleEndian(array3.AsSpan(i * 4, 4)))));
			}
		}
		return list;
	}

	public ulong StringKeyMapValue(ulong map, string key)
	{
		bool flag = map == 0;
		if (!flag)
		{
			int length = key.Length;
			bool flag2 = ((length > 128 || length == 0) ? true : false);
			flag = flag2;
		}
		if (flag || key.Contains('\0'))
		{
			return 0uL;
		}
		ulong num = FieldPointer(map, "hcp");
		if (num == 0L || ClassName(ObjectClass(num)) != "System.Collections.Generic.GenericEqualityComparer`1")
		{
			throw new InvalidDataException("Unsupported native string comparer.");
		}
		int num2 = FieldInt32(map, "generation");
		ulong num3 = FieldPointer(map, "table");
		ulong num4 = FieldPointer(map, "linkSlots");
		ulong num5 = FieldPointer(map, "keySlots");
		ulong num6 = FieldPointer(map, "valueSlots");
		ulong num7 = Pointer(num3 + 24);
		flag = ((num7 > 200000 || num7 == 0L) ? true : false);
		if (flag || Pointer(num4 + 24) != num7 || Pointer(num5 + 24) != num7 || Pointer(num6 + 24) != num7 || ClassName(ObjectClass(num5)) != "System.String[]")
		{
			throw new InvalidDataException("Invalid native string Map layout.");
		}
		int num8 = MonoLegacyStringHash(key) | int.MinValue;
		int num9 = Int32(num3 + 32 + (ulong)((long)(num8 & 0x7FFFFFFF) % (long)num7 * 4)) - 1;
		ulong result = 0uL;
		int num10 = 0;
		while (num9 != -1)
		{
			if (num10 >= 32 || num9 < 0 || (ulong)num9 >= num7)
			{
				throw new InvalidDataException("Invalid native string Map chain.");
			}
			ulong num11 = num4 + 32 + (ulong)((long)num9 * 8L);
			if (Int32(num11) == num8 && String(Pointer(num5 + 32 + (ulong)((long)num9 * 8L))) == key)
			{
				result = Pointer(num6 + 32 + (ulong)((long)num9 * 8L));
				break;
			}
			num9 = Int32(num11 + 4);
			num10++;
		}
		if (num2 != FieldInt32(map, "generation") || num3 != FieldPointer(map, "table") || num4 != FieldPointer(map, "linkSlots") || num5 != FieldPointer(map, "keySlots") || num6 != FieldPointer(map, "valueSlots"))
		{
			throw new IOException("Remote string Map mutated.");
		}
		return result;
	}

	internal static int MonoLegacyStringHash(string value)
	{
		int num = 5381;
		int num2 = 5381;
		for (int i = 0; i < value.Length && value[i] != '\0'; i += 2)
		{
			num = ((num << 5) + num) ^ value[i];
			if (i + 1 >= value.Length || value[i + 1] == '\0')
			{
				break;
			}
			num2 = ((num2 << 5) + num2) ^ value[i + 1];
		}
		return num + num2 * 1566083941;
	}

	public ulong[] ReferenceDictionaryValues(ulong dictionary, int limit = 4096)
	{
		if (dictionary == 0L)
		{
			return Array.Empty<ulong>();
		}
		if (Fields(ObjectClass(dictionary)).ContainsKey("m_values"))
		{
			dictionary = FieldPointer(dictionary, "m_values");
		}
		if (dictionary == 0L)
		{
			return Array.Empty<ulong>();
		}
		bool flag = Fields(ObjectClass(dictionary)).ContainsKey("keySlots");
		string name = (flag ? "generation" : "_version");
		int num = FieldInt32(dictionary, name);
		int num2 = FieldInt32(dictionary, flag ? "touchedSlots" : "_count");
		if (num2 < 0 || num2 > limit)
		{
			throw new InvalidDataException("Invalid reference map size.");
		}
		if (num2 == 0)
		{
			return Array.Empty<ulong>();
		}
		ulong num3 = FieldPointer(dictionary, flag ? "valueSlots" : "_entries");
		if (Pointer(num3 + 24) < (ulong)num2)
		{
			throw new InvalidDataException("Reference map exceeds array.");
		}
		byte[] array = Read(num3 + 32, num2 * (flag ? 8 : 24));
		byte[] array2 = (flag ? Read(FieldPointer(dictionary, "linkSlots") + 32, num2 * 8) : array);
		if (num != FieldInt32(dictionary, name) || num3 != FieldPointer(dictionary, flag ? "valueSlots" : "_entries"))
		{
			throw new IOException("Remote reference map mutated.");
		}
		List<ulong> list = new List<ulong>();
		for (int i = 0; i < num2; i++)
		{
			int num4 = BinaryPrimitives.ReadInt32LittleEndian(array2.AsSpan(i * (flag ? 8 : 24), 4));
			if (!(flag ? ((num4 & int.MinValue) == 0) : (num4 < 0)))
			{
				list.Add(BinaryPrimitives.ReadUInt64LittleEndian(array.AsSpan(i * (flag ? 8 : 24) + ((!flag) ? 16 : 0), 8)));
			}
		}
		return list.ToArray();
	}

	public IReadOnlyDictionary<string, int>[] IntFieldsFromValueList(ulong list, string type, params string[] names)
	{
		if (list == 0L)
		{
			return Array.Empty<IReadOnlyDictionary<string, int>>();
		}
		ulong klass = FindClass(type);
		int stride = Int32(klass + 28) - 16;
		if ((stride < 4 || stride > 1024) ? true : false)
		{
			throw new InvalidDataException("Invalid native value stride.");
		}
		Dictionary<string, int> offsets = names.ToDictionary((string n) => n, (string n) => Fields(klass)[n].Offset - 16);
		if (offsets.Values.Any((int o) => o < 0 || o + 4 > stride))
		{
			throw new InvalidDataException("Invalid native value field.");
		}
		int num = FieldInt32(list, "_version");
		int num2 = FieldInt32(list, "_size");
		if ((num2 < 0 || num2 > 512) ? true : false)
		{
			throw new InvalidDataException("Invalid native value list size.");
		}
		if (num2 == 0)
		{
			return Array.Empty<IReadOnlyDictionary<string, int>>();
		}
		ulong num3 = FieldPointer(list, "_items");
		if (Pointer(num3 + 24) < (ulong)num2)
		{
			throw new InvalidDataException("Value list exceeds array.");
		}
		byte[] bytes = Read(num3 + 32, num2 * stride);
		if (num != FieldInt32(list, "_version") || num3 != FieldPointer(list, "_items"))
		{
			throw new IOException("Remote value list mutated.");
		}
		return Enumerable.Range(0, num2).Select((Func<int, IReadOnlyDictionary<string, int>>)((int i) => offsets.ToDictionary((KeyValuePair<string, int> p) => p.Key, (KeyValuePair<string, int> p) => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(i * stride + p.Value, 4))))).ToArray();
	}

	public void Dispose()
	{
		_handle.Dispose();
		_process.Dispose();
	}

	private ulong RipAddress(NativePeExports pe, int rva, byte[] expected)
	{
		ReadOnlySpan<byte> readOnlySpan = pe.AtRva(rva, 7);
		if (!readOnlySpan.Slice(0, 3).SequenceEqual(expected))
		{
			throw new InvalidDataException("Unsupported Mono accessor.");
		}
		checked
		{
			return (ulong)((long)_base + rva + 7 + BinaryPrimitives.ReadInt32LittleEndian(readOnlySpan.Slice(3, unchecked(readOnlySpan.Length - 3))));
		}
	}

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int processId);

	[DllImport("kernel32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool ReadProcessMemory(SafeProcessHandle handle, nuint address, [Out] byte[] buffer, nuint size, out nuint read);
}
