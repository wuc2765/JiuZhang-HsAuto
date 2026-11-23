using System;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace HsAuto.Core.Ipc;

public sealed class SharedMemorySlot<T> : IDisposable
{
	private const int Magic = 1213415765;

	private const int SchemaVersion = 1;

	private const int HeaderSize = 32;

	private const int DefaultCapacity = 262144;

	private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

	private readonly int _capacity;

	private readonly MemoryMappedFile _memoryMappedFile;

	private readonly Mutex _mutex;

	private long _localSequence;

	public string SlotName { get; }

	public SharedMemorySlot(string slotName, int capacity = 262144)
	{
		if (string.IsNullOrWhiteSpace(slotName))
		{
			throw new ArgumentException("Slot name cannot be empty.", "slotName");
		}
		_capacity = Math.Max(capacity, 4128);
		SlotName = slotName;
		_memoryMappedFile = MemoryMappedFile.CreateOrOpen(slotName, _capacity);
		_mutex = new Mutex(initiallyOwned: false, ToMutexName(slotName));
	}

	public long Write(T payload, long? sequence = null)
	{
		string s = JsonSerializer.Serialize(payload, JsonOptions);
		byte[] bytes = Encoding.UTF8.GetBytes(s);
		if (bytes.Length > _capacity - 32)
		{
			throw new InvalidOperationException($"Shared memory payload is {bytes.Length} bytes, but slot '{SlotName}' only supports {_capacity - 32} bytes.");
		}
		long num = sequence ?? Interlocked.Increment(ref _localSequence);
		long value = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
		_mutex.WaitOne();
		try
		{
			using MemoryMappedViewAccessor memoryMappedViewAccessor = _memoryMappedFile.CreateViewAccessor(0L, _capacity, MemoryMappedFileAccess.Write);
			memoryMappedViewAccessor.Write(0L, 1213415765);
			memoryMappedViewAccessor.Write(4L, 1);
			memoryMappedViewAccessor.Write(8L, num);
			memoryMappedViewAccessor.Write(16L, value);
			memoryMappedViewAccessor.Write(24L, bytes.Length);
			memoryMappedViewAccessor.WriteArray(32L, bytes, 0, bytes.Length);
			return num;
		}
		finally
		{
			_mutex.ReleaseMutex();
		}
	}

	public SlotReadResult<T>? TryRead(long afterSequence = -1L)
	{
		_mutex.WaitOne();
		try
		{
			using MemoryMappedViewAccessor memoryMappedViewAccessor = _memoryMappedFile.CreateViewAccessor(0L, _capacity, MemoryMappedFileAccess.Read);
			if (memoryMappedViewAccessor.ReadInt32(0L) != 1213415765)
			{
				return null;
			}
			if (memoryMappedViewAccessor.ReadInt32(4L) != 1)
			{
				return null;
			}
			long num = memoryMappedViewAccessor.ReadInt64(8L);
			if (num <= afterSequence)
			{
				return null;
			}
			long milliseconds = memoryMappedViewAccessor.ReadInt64(16L);
			int num2 = memoryMappedViewAccessor.ReadInt32(24L);
			if (num2 <= 0 || num2 > _capacity - 32)
			{
				return null;
			}
			byte[] array = new byte[num2];
			memoryMappedViewAccessor.ReadArray(32L, array, 0, num2);
			string text = Encoding.UTF8.GetString(array);
			T val = JsonSerializer.Deserialize<T>(text, JsonOptions);
			if (val == null)
			{
				return null;
			}
			DateTimeOffset timestamp = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
			return new SlotReadResult<T>(num, timestamp, val, text);
		}
		finally
		{
			_mutex.ReleaseMutex();
		}
	}

	public void Dispose()
	{
		_mutex.Dispose();
		_memoryMappedFile.Dispose();
	}

	private static string ToMutexName(string slotName)
	{
		string text = slotName.Replace('\\', '.').Replace('/', '.');
		if (!OperatingSystem.IsWindows())
		{
			return text + ".Mutex";
		}
		return "Local\\" + text + ".Mutex";
	}

	private static JsonSerializerOptions CreateJsonOptions()
	{
		return new JsonSerializerOptions(JsonSerializerDefaults.Web)
		{
			WriteIndented = false,
			PropertyNameCaseInsensitive = true,
			Converters = { (JsonConverter)new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
		};
	}
}
