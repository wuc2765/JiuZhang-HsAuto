using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Automation;

public sealed class NeteaseBoxArenaScoreSource : INeteaseBoxArenaScoreSource
{
	private struct MemoryBasicInformation
	{
		public nint BaseAddress;

		public nint AllocationBase;

		public uint AllocationProtect;

		public ushort PartitionId;

		public nuint RegionSize;

		public uint State;

		public uint Protect;

		public uint Type;
	}

	private sealed class ProcessCollection : IDisposable
	{
		public Process[] Processes { get; }

		public ProcessCollection(Process[] processes)
		{
			Processes = processes;
		}

		public void Dispose()
		{
			Process[] processes = Processes;
			for (int i = 0; i < processes.Length; i++)
			{
				processes[i].Dispose();
			}
		}
	}

	private const uint ProcessQueryInformation = 1024u;

	private const uint ProcessVmRead = 16u;

	private const uint MemCommit = 4096u;

	private const uint MemPrivate = 131072u;

	private const uint MemMapped = 262144u;

	private const uint PageGuard = 256u;

	private const int MinRegionBytes = 1024;

	private const int MaxRegionBytes = 16777216;

	private readonly SemaphoreSlim _readGate = new SemaphoreSlim(1, 1);

	private int _processId;

	private ulong _cachedRegionBase;

	private int _cachedRegionSize;

	private int _cachedRendererProcessId;

	private ulong _cachedRendererScoreRegionBase;

	private int _cachedRendererScoreRegionSize;

	private ulong _cachedRendererMarkerRegionBase;

	private int _cachedRendererMarkerRegionSize;

	private string _lastReportedSignature = "";

	private string _lastQuerySignature = "";

	private DateTimeOffset _lastQueryAt = DateTimeOffset.MinValue;

	private IReadOnlyDictionary<string, int> _lastQueryScores = EmptyScores();

	public event Action<string>? Log;

	public async Task<IReadOnlyDictionary<string, int>> ReadScoresAsync(IReadOnlyCollection<string> cardIds, CancellationToken cancellationToken)
	{
		string[] orderedCardIds = cardIds.Where((string cardId) => !string.IsNullOrWhiteSpace(cardId)).ToArray();
		if (orderedCardIds.Length == 0 || !OperatingSystem.IsWindows())
		{
			return EmptyScores();
		}
		await _readGate.WaitAsync(cancellationToken);
		try
		{
			EnsureProcess();
			if (_processId <= 0)
			{
				return EmptyScores();
			}
			string querySignature = string.Join(',', orderedCardIds.Select((string cardId) => cardId.ToUpperInvariant()));
			if (string.Equals(querySignature, _lastQuerySignature, StringComparison.Ordinal) && DateTimeOffset.UtcNow - _lastQueryAt < TimeSpan.FromSeconds(2.0))
			{
				return _lastQueryScores;
			}
			IReadOnlyDictionary<string, int> scores = await Task.Run(() => ReadCurrentScores(orderedCardIds, cancellationToken), cancellationToken);
			_lastQuerySignature = querySignature;
			_lastQueryAt = DateTimeOffset.UtcNow;
			_lastQueryScores = scores;
			int num = orderedCardIds.Distinct(StringComparer.OrdinalIgnoreCase).Count();
			if (scores.Count == num)
			{
				string text = string.Join(',', from cardId in orderedCardIds.Distinct(StringComparer.OrdinalIgnoreCase)
					select $"{cardId}:{scores[cardId]}");
				if (!string.Equals(text, _lastReportedSignature, StringComparison.Ordinal))
				{
					_lastReportedSignature = text;
					Log?.Invoke("已读取盒子当前三选一评分：" + string.Join("、", from cardId in orderedCardIds.Distinct(StringComparer.OrdinalIgnoreCase)
						select $"{cardId}={scores[cardId]}"));
				}
			}
			return scores;
		}
		finally
		{
			_readGate.Release();
		}
	}

	private IReadOnlyDictionary<string, int> ReadCurrentScores(IReadOnlyList<string> cardIds, CancellationToken cancellationToken)
	{
		foreach (int item in DiscoverBoxProcessIds())
		{
			IReadOnlyDictionary<string, int> readOnlyDictionary = ReadCurrentScoresFromProcess(item, cardIds, cancellationToken);
			if (readOnlyDictionary.Count == cardIds.Distinct(StringComparer.OrdinalIgnoreCase).Count())
			{
				return readOnlyDictionary;
			}
		}
		return EmptyScores();
	}

	private IReadOnlyDictionary<string, int> ReadCurrentScoresFromProcess(int processId, IReadOnlyList<string> cardIds, CancellationToken cancellationToken)
	{
		nint num = OpenProcess(1040u, inheritHandle: false, processId);
		if (num == IntPtr.Zero)
		{
			return EmptyScores();
		}
		try
		{
			if (processId == _processId && _cachedRegionBase != 0 && TryReadRegion(num, _cachedRegionBase, _cachedRegionSize, out byte[] bytes) && NeteaseBoxArenaCurrentScoreExtractor.TryExtract(bytes, cardIds, out IReadOnlyDictionary<string, int> scores))
			{
				return scores;
			}
			if (cardIds.All(IsHeroCardId) && processId == _processId && _cachedRegionBase != 0 && TryReadRegion(num, _cachedRegionBase, _cachedRegionSize, out byte[] bytes2) && NeteaseBoxArenaCurrentScoreExtractor.TryExtractVisibleHeroAverageWins(bytes2, cardIds.Count, out int[] scores2))
			{
				return MapScores(cardIds, scores2);
			}
			if (processId == _cachedRendererProcessId && _cachedRendererScoreRegionBase != 0 && TryReadRegion(num, _cachedRendererScoreRegionBase, _cachedRendererScoreRegionSize, out byte[] bytes3) && NeteaseBoxArenaCurrentScoreExtractor.TryExtractVisibleScores(bytes3, cardIds.Count, out int[] scores3) && _cachedRendererMarkerRegionBase != 0 && TryReadRegion(num, _cachedRendererMarkerRegionBase, _cachedRendererMarkerRegionSize, out byte[] bytes4) && ContainsCurrentChoiceSet(bytes4, cardIds))
			{
				return MapScores(cardIds, scores3);
			}
			bool flag = false;
			int[] array = Array.Empty<int>();
			ulong cachedRendererScoreRegionBase = 0uL;
			int cachedRendererScoreRegionSize = 0;
			ulong cachedRendererMarkerRegionBase = 0uL;
			int cachedRendererMarkerRegionSize = 0;
			ulong num2 = 0uL;
			MemoryBasicInformation buffer;
			while (VirtualQueryEx(num, new IntPtr((long)num2), out buffer, (nuint)Marshal.SizeOf<MemoryBasicInformation>()) != 0)
			{
				cancellationToken.ThrowIfCancellationRequested();
				ulong num3 = (ulong)((IntPtr)buffer.BaseAddress).ToInt64();
				ulong num4 = ((UIntPtr)buffer.RegionSize).ToUInt64();
				if (IsReadableRegion(buffer, num4) && TryReadRegion(num, num3, (int)num4, out byte[] bytes5))
				{
					if (processId == _processId && NeteaseBoxArenaCurrentScoreExtractor.TryExtract(bytes5, cardIds, out IReadOnlyDictionary<string, int> scores4))
					{
						if (processId == _processId)
						{
							_cachedRegionBase = num3;
							_cachedRegionSize = bytes5.Length;
						}
						return scores4;
					}
					if (cardIds.All(IsHeroCardId) && NeteaseBoxArenaCurrentScoreExtractor.TryExtractVisibleHeroAverageWins(bytes5, cardIds.Count, out int[] scores5) && ContainsCurrentChoiceSet(bytes5, cardIds))
					{
						if (processId == _processId)
						{
							_cachedRegionBase = num3;
							_cachedRegionSize = bytes5.Length;
						}
						return MapScores(cardIds, scores5);
					}
					if (ContainsCurrentChoiceSet(bytes5, cardIds))
					{
						flag = true;
						cachedRendererMarkerRegionBase = num3;
						cachedRendererMarkerRegionSize = bytes5.Length;
					}
					if (NeteaseBoxArenaCurrentScoreExtractor.TryExtractVisibleScores(bytes5, cardIds.Count, out int[] scores6))
					{
						array = scores6;
						cachedRendererScoreRegionBase = num3;
						cachedRendererScoreRegionSize = bytes5.Length;
					}
					if (flag && array.Length == cardIds.Count)
					{
						_cachedRendererProcessId = processId;
						_cachedRendererScoreRegionBase = cachedRendererScoreRegionBase;
						_cachedRendererScoreRegionSize = cachedRendererScoreRegionSize;
						_cachedRendererMarkerRegionBase = cachedRendererMarkerRegionBase;
						_cachedRendererMarkerRegionSize = cachedRendererMarkerRegionSize;
						return MapScores(cardIds, array);
					}
				}
				ulong num5 = num3 + Math.Max(num4, 4096uL);
				if (num5 <= num2)
				{
					break;
				}
				num2 = num5;
			}
			return EmptyScores();
		}
		finally
		{
			CloseHandle(num);
		}
	}

	private void EnsureProcess()
	{
		if (_processId > 0)
		{
			try
			{
				using Process process = Process.GetProcessById(_processId);
				if (!process.HasExited)
				{
					return;
				}
			}
			catch
			{
			}
		}
		using ProcessCollection processCollection = new ProcessCollection(Process.GetProcessesByName("HSAng"));
		Process[] array = processCollection.Processes.Where((Process process2) => !SafeHasExited(process2)).ToArray();
		_processId = ((array.Length == 1) ? array[0].Id : 0);
		_cachedRegionBase = 0uL;
		_cachedRegionSize = 0;
		_cachedRendererProcessId = 0;
		_cachedRendererScoreRegionBase = 0uL;
		_cachedRendererScoreRegionSize = 0;
		_cachedRendererMarkerRegionBase = 0uL;
		_cachedRendererMarkerRegionSize = 0;
	}

	private IReadOnlyList<int> DiscoverBoxProcessIds()
	{
		List<int> list = new List<int>();
		if (_cachedRendererProcessId > 0)
		{
			list.Add(_cachedRendererProcessId);
		}
		using (ProcessCollection processCollection = new ProcessCollection(Process.GetProcessesByName("browser")))
		{
			list.AddRange(from process in processCollection.Processes.Where((Process process) => !SafeHasExited(process)).Where((Process process) =>
				{
					try
					{
						return (process.MainModule?.FileName ?? "").Contains("炉石传说盒子", StringComparison.OrdinalIgnoreCase);
					}
					catch
					{
						return false;
					}
				}).OrderByDescending(SafeWorkingSet)
					.ThenByDescending(SafeStartTime)
				select process.Id);
		}
		if (_processId > 0)
		{
			list.Add(_processId);
		}
		return list.Distinct().ToArray();
	}

	private static long SafeWorkingSet(Process process)
	{
		try
		{
			return process.WorkingSet64;
		}
		catch
		{
			return 0L;
		}
	}

	private static bool IsHeroCardId(string cardId)
	{
		return cardId.StartsWith("HERO_", StringComparison.OrdinalIgnoreCase);
	}

	private static DateTime SafeStartTime(Process process)
	{
		try
		{
			return process.StartTime;
		}
		catch
		{
			return DateTime.MinValue;
		}
	}

	private static IReadOnlyDictionary<string, int> MapScores(IReadOnlyList<string> cardIds, IReadOnlyList<int> scores)
	{
		Dictionary<string, int> dictionary = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
		for (int i = 0; i < cardIds.Count && i < scores.Count; i++)
		{
			if (!dictionary.TryGetValue(cardIds[i], out var value) || scores[i] > value)
			{
				dictionary[cardIds[i]] = scores[i];
			}
		}
		return dictionary;
	}

	private static bool ContainsCurrentChoiceSet(byte[] bytes, IReadOnlyList<string> cardIds)
	{
		string s = string.Join(',', cardIds);
		if (FindOffsets(bytes, Encoding.UTF8.GetBytes(s)).Count <= 0)
		{
			return FindOffsets(bytes, Encoding.Unicode.GetBytes(s)).Count > 0;
		}
		return true;
	}

	private static IReadOnlyList<int> FindOffsets(byte[] bytes, byte[] needle)
	{
		List<int> list = new List<int>();
		int num = 0;
		while (num <= bytes.Length - needle.Length)
		{
			int num2 = bytes.AsSpan(num).IndexOf(needle);
			if (num2 < 0)
			{
				break;
			}
			int num3 = num + num2;
			list.Add(num3);
			num = num3 + needle.Length;
		}
		return list;
	}

	private static bool TryReadRegion(nint handle, ulong baseAddress, int regionSize, out byte[] bytes)
	{
		bytes = new byte[regionSize];
		if (!ReadProcessMemory(handle, new IntPtr((long)baseAddress), bytes, (nuint)bytes.Length, out var bytesRead) || bytesRead == 0)
		{
			bytes = Array.Empty<byte>();
			return false;
		}
		if ((ulong)bytesRead < (ulong)bytes.Length)
		{
			Array.Resize(ref bytes, (int)bytesRead);
		}
		return true;
	}

	private static bool IsReadableRegion(MemoryBasicInformation info, ulong regionSize)
	{
		bool flag = info.State == 4096;
		if (flag)
		{
			uint type = info.Type;
			bool flag2 = ((type == 131072 || type == 262144) ? true : false);
			flag = flag2;
		}
		bool flag3 = flag && regionSize >= 1024 && regionSize <= 16777216 && (info.Protect & 0x100) == 0;
		if (flag3)
		{
			bool flag2;
			switch (info.Protect & 0xFF)
			{
			case 2u:
			case 4u:
			case 8u:
			case 32u:
			case 64u:
			case 128u:
				flag2 = true;
				break;
			default:
				flag2 = false;
				break;
			}
			flag3 = flag2;
		}
		return flag3;
	}

	private static bool SafeHasExited(Process process)
	{
		try
		{
			return process.HasExited;
		}
		catch
		{
			return true;
		}
	}

	private static IReadOnlyDictionary<string, int> EmptyScores()
	{
		return new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
	}

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern nint OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool ReadProcessMemory(nint process, nint baseAddress, [Out] byte[] buffer, nuint size, out nuint bytesRead);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern nuint VirtualQueryEx(nint process, nint address, out MemoryBasicInformation buffer, nuint length);

	[DllImport("kernel32.dll")]
	private static extern bool CloseHandle(nint handle);
}
