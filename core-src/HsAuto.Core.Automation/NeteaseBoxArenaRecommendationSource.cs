using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Cards;

namespace HsAuto.Core.Automation;

public sealed class NeteaseBoxArenaRecommendationSource : INeteaseBoxArenaRecommendationSource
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

	private readonly SemaphoreSlim _scanGate = new SemaphoreSlim(1, 1);

	private readonly Dictionary<string, NeteaseBoxArenaRecommendation> _observations = new Dictionary<string, NeteaseBoxArenaRecommendation>(StringComparer.Ordinal);

	private readonly Dictionary<(int ProcessId, ulong BaseAddress), int> _responseRegions = new Dictionary<(int, ulong), int>();

	private readonly bool _enableDiagnostics;

	private readonly HearthstoneCardDatabase _cardDatabase;

	private int _processId;

	private string _boxExecutablePath = "";

	private string _lastReportedSignature = "";

	private string _lastQuerySignature = "";

	private DateTimeOffset _lastQueryAt = DateTimeOffset.MinValue;

	private NeteaseBoxArenaRecommendation? _lastQueryResult;

	public event Action<string>? Log;

	public NeteaseBoxArenaRecommendationSource(bool enableDiagnostics = false, HearthstoneCardDatabase? cardDatabase = null)
	{
		_enableDiagnostics = enableDiagnostics;
		_cardDatabase = cardDatabase ?? HearthstoneCardDatabase.Default;
	}

	public async Task InitializeAsync(int hearthstoneProcessId, CancellationToken cancellationToken)
	{
		if (!OperatingSystem.IsWindows())
		{
			throw new InvalidOperationException("竞技场更强AI仅支持 Windows。");
		}
		NeteaseBoxTargetBinding.ValidateTargetClient(hearthstoneProcessId, "竞技场更强AI");
		await NeteaseBoxTargetBinding.WaitForTargetOverlayAsync(hearthstoneProcessId, "竞技场更强AI", cancellationToken);
		using ProcessCollection processes = new ProcessCollection(Process.GetProcessesByName("HSAng"));
		Process[] array = processes.Processes.Where((Process process) => !SafeHasExited(process)).ToArray();
		if (array.Length != 1)
		{
			throw new InvalidOperationException($"竞技场更强AI要求只运行一个网易炉石盒子；当前检测到 {array.Length} 个 HSAng.exe。");
		}
		_processId = array[0].Id;
		_boxExecutablePath = TryGetProcessPath(array[0]) ?? "";
		_observations.Clear();
		_responseRegions.Clear();
		_lastReportedSignature = "";
		_lastQuerySignature = "";
		_lastQueryAt = DateTimeOffset.MinValue;
		_lastQueryResult = null;
		await ScanAsync(cancellationToken, cachedOnly: false, null);
		Log?.Invoke($"竞技场更强AI已连接盒子 PID={_processId}；已缓存 {_responseRegions.Count} 个推荐响应区域。");
	}

	public async Task<bool> RestartAndReconnectAsync(int hearthstoneProcessId, string reason, CancellationToken cancellationToken)
	{
		await _scanGate.WaitAsync(cancellationToken);
		try
		{
			if (!NeteaseBoxTargetBinding.CanRestartBoxWithoutClientRestart(NeteaseBoxTargetBinding.Inspect(hearthstoneProcessId)))
			{
				Log?.Invoke("竞技场取消盒子自动恢复：未确认盒子仍绑定当前炉石客户端，保持当前盒子进程。");
				return false;
			}
			using ProcessCollection processes = new ProcessCollection(Process.GetProcessesByName("HSAng"));
			Process[] array = processes.Processes.Where((Process process) => !SafeHasExited(process)).ToArray();
			if (array.Length > 1)
			{
				Log?.Invoke($"竞技场取消盒子自动恢复：检测到 {array.Length} 个 HSAng.exe。");
				return false;
			}
			string executablePath = ((array.Length == 1) ? (TryGetProcessPath(array[0]) ?? _boxExecutablePath) : _boxExecutablePath);
			if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
			{
				Log?.Invoke("竞技场取消盒子自动恢复：无法确认 HSAng.exe 路径。");
				return false;
			}
			Log?.Invoke("竞技场触发盒子自动恢复：" + reason);
			_processId = await RestartBoxProcessAsync(array.FirstOrDefault(), executablePath, cancellationToken);
			_boxExecutablePath = executablePath;
			_observations.Clear();
			_responseRegions.Clear();
			_lastReportedSignature = "";
			_lastQuerySignature = "";
			_lastQueryAt = DateTimeOffset.MinValue;
			_lastQueryResult = null;
			await NeteaseBoxTargetBinding.WaitForTargetOverlayAsync(hearthstoneProcessId, "竞技场更强AI", cancellationToken);
			await ScanCoreAsync(cancellationToken, cachedOnly: false, null, expectDiscard: false);
			Log?.Invoke($"竞技场盒子已重启并重新连接 PID={_processId}，等待当前组选牌推荐。");
			return true;
		}
		catch (Exception ex) when (!(ex is OperationCanceledException))
		{
			Log?.Invoke("竞技场盒子自动恢复失败：" + ex.Message);
			return false;
		}
		finally
		{
			_scanGate.Release();
		}
	}

	public async Task<NeteaseBoxArenaRecommendation?> ReadAsync(IReadOnlyCollection<string> currentCardIds, bool expectDiscard, CancellationToken cancellationToken)
	{
		if (_processId <= 0 || currentCardIds.Count == 0)
		{
			return null;
		}
		await _scanGate.WaitAsync(cancellationToken);
		try
		{
			HashSet<string> current = currentCardIds.Where((string cardId) => !string.IsNullOrWhiteSpace(cardId)).ToHashSet(StringComparer.OrdinalIgnoreCase);
			string querySignature = (expectDiscard ? "discard:" : "choose:") + string.Join(',', current.OrderBy((string cardId) => cardId, StringComparer.OrdinalIgnoreCase));
			if (string.Equals(querySignature, _lastQuerySignature, StringComparison.Ordinal) && DateTimeOffset.UtcNow - _lastQueryAt < TimeSpan.FromSeconds(2.0))
			{
				return _lastQueryResult;
			}
			bool flag = expectDiscard && !string.Equals(querySignature, _lastQuerySignature, StringComparison.Ordinal);
			if (flag)
			{
				_observations.Clear();
				_lastQueryResult = null;
			}
			bool cachedOnly = !flag && _responseRegions.Count > 0;
			await ScanCoreAsync(cancellationToken, cachedOnly, current, expectDiscard);
			NeteaseBoxArenaRecommendation neteaseBoxArenaRecommendation = FindMatch(current, expectDiscard);
			if ((neteaseBoxArenaRecommendation == null) & cachedOnly)
			{
				await ScanCoreAsync(cancellationToken, cachedOnly: false, current, expectDiscard);
				neteaseBoxArenaRecommendation = FindMatch(current, expectDiscard);
			}
			if (neteaseBoxArenaRecommendation == null)
			{
				_lastQuerySignature = querySignature;
				_lastQueryAt = DateTimeOffset.UtcNow;
				_lastQueryResult = null;
				return null;
			}
			string text = (expectDiscard ? ("discard:" + string.Join(',', neteaseBoxArenaRecommendation.DiscardCardIds)) : ("choose:" + string.Join(',', neteaseBoxArenaRecommendation.ChooseCardIds)));
			if (!string.Equals(text, _lastReportedSignature, StringComparison.Ordinal))
			{
				_lastReportedSignature = text;
				Log?.Invoke(expectDiscard ? ("盒子竞技场弃牌推荐：" + string.Join("、", neteaseBoxArenaRecommendation.DiscardCardIds)) : ("盒子竞技场选牌推荐：" + string.Join("、", neteaseBoxArenaRecommendation.ChooseCardIds)));
			}
			_lastQuerySignature = querySignature;
			_lastQueryAt = DateTimeOffset.UtcNow;
			_lastQueryResult = neteaseBoxArenaRecommendation;
			return neteaseBoxArenaRecommendation;
		}
		finally
		{
			_scanGate.Release();
		}
	}

	public async Task<NeteaseBoxArenaRecommendation?> RefreshAsync(IReadOnlyCollection<string> currentCardIds, bool expectDiscard, CancellationToken cancellationToken)
	{
		if (_processId <= 0 || currentCardIds.Count == 0)
		{
			return null;
		}
		await _scanGate.WaitAsync(cancellationToken);
		try
		{
			HashSet<string> current = currentCardIds.Where((string cardId) => !string.IsNullOrWhiteSpace(cardId)).ToHashSet(StringComparer.OrdinalIgnoreCase);
			_observations.Clear();
			_responseRegions.Clear();
			_lastQuerySignature = "";
			_lastQueryAt = DateTimeOffset.MinValue;
			_lastQueryResult = null;
			await ScanCoreAsync(cancellationToken, cachedOnly: false, current, expectDiscard);
			NeteaseBoxArenaRecommendation neteaseBoxArenaRecommendation = FindMatch(current, expectDiscard);
			if (neteaseBoxArenaRecommendation != null)
			{
				string text = (expectDiscard ? ("discard:" + string.Join(',', neteaseBoxArenaRecommendation.DiscardCardIds)) : ("choose:" + string.Join(',', neteaseBoxArenaRecommendation.ChooseCardIds)));
				if (!string.Equals(text, _lastReportedSignature, StringComparison.Ordinal))
				{
					_lastReportedSignature = text;
					Log?.Invoke(expectDiscard ? ("盒子竞技场弃牌推荐：" + string.Join("、", neteaseBoxArenaRecommendation.DiscardCardIds)) : ("盒子竞技场选牌推荐：" + string.Join("、", neteaseBoxArenaRecommendation.ChooseCardIds)));
				}
			}
			return neteaseBoxArenaRecommendation;
		}
		finally
		{
			_scanGate.Release();
		}
	}

	private NeteaseBoxArenaRecommendation? FindMatch(IReadOnlySet<string> current, bool expectDiscard)
	{
		return (from observation in _observations.Values.Where((NeteaseBoxArenaRecommendation observation) =>
			{
				if (!expectDiscard)
				{
					return observation.ChooseCardIds.Any(current.Contains);
				}
				return observation.DiscardCardIds.Count > 0 && observation.DiscardCardIds.All(current.Contains);
			})
			orderby observation.CapturedAt descending, observation.Address descending
			select observation).FirstOrDefault();
	}

	private async Task ScanAsync(CancellationToken cancellationToken, bool cachedOnly, IReadOnlyCollection<string>? currentCardIds)
	{
		await _scanGate.WaitAsync(cancellationToken);
		try
		{
			await ScanCoreAsync(cancellationToken, cachedOnly, currentCardIds, expectDiscard: false);
		}
		finally
		{
			_scanGate.Release();
		}
	}

	private Task ScanCoreAsync(CancellationToken cancellationToken, bool cachedOnly, IReadOnlyCollection<string>? currentCardIds, bool expectDiscard)
	{
		HashSet<string> current = currentCardIds?.Where((string cardId) => !string.IsNullOrWhiteSpace(cardId)).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		IReadOnlyDictionary<string, string> currentCardNames = ResolveCurrentCardNames(currentCardIds);
		return Task.Run(() =>
		{
			List<NeteaseBoxArenaRecommendation> list = new List<NeteaseBoxArenaRecommendation>();
			Dictionary<int, NeteaseBoxArenaCefPanelEvidence> cefPanelEvidence = new Dictionary<int, NeteaseBoxArenaCefPanelEvidence>();
			cancellationToken.ThrowIfCancellationRequested();
			if (cachedOnly)
			{
				foreach (IGrouping<int, KeyValuePair<(int, ulong), int>> item in from item in _responseRegions.ToArray()
					group item by item.Key.ProcessId into @group
					orderby (@group.Key != _processId) ? 1 : 0
					select @group)
				{
					cancellationToken.ThrowIfCancellationRequested();
					nint num = OpenProcess(1040u, inheritHandle: false, item.Key);
					if (num != IntPtr.Zero)
					{
						try
						{
							foreach (KeyValuePair<(int, ulong), int> item2 in item)
							{
								cancellationToken.ThrowIfCancellationRequested();
								ReadAndCacheRegion(num, item.Key, item2.Key.Item2, item2.Value, currentCardNames, current, expectDiscard, list, cefPanelEvidence);
							}
						}
						finally
						{
							CloseHandle(num);
						}
						if (expectDiscard && FindMatch(current, expectDiscard: true) != null)
						{
							break;
						}
					}
				}
				CacheUniqueDetachedVisibleCardImage(list, cefPanelEvidence);
			}
			else
			{
				foreach (int item3 in DiscoverBoxProcessIds())
				{
					cancellationToken.ThrowIfCancellationRequested();
					nint num2 = OpenProcess(1040u, inheritHandle: false, item3);
					if (num2 != IntPtr.Zero)
					{
						try
						{
							ulong num3 = 0uL;
							MemoryBasicInformation buffer;
							while (VirtualQueryEx(num2, new IntPtr((long)num3), out buffer, (nuint)Marshal.SizeOf<MemoryBasicInformation>()) != 0)
							{
								cancellationToken.ThrowIfCancellationRequested();
								ulong num4 = (ulong)((IntPtr)buffer.BaseAddress).ToInt64();
								ulong num5 = ((UIntPtr)buffer.RegionSize).ToUInt64();
								if (IsReadableRegion(buffer, num5))
								{
									ReadAndCacheRegion(num2, item3, num4, (int)num5, currentCardNames, current, expectDiscard, list, cefPanelEvidence);
								}
								ulong num6 = num4 + Math.Max(num5, 4096uL);
								if (num6 <= num3)
								{
									break;
								}
								num3 = num6;
							}
						}
						finally
						{
							CloseHandle(num2);
						}
						if (expectDiscard && FindMatch(current, expectDiscard: true) != null)
						{
							break;
						}
					}
				}
				CacheUniqueDetachedVisibleCardImage(list, cefPanelEvidence);
				if (_enableDiagnostics)
				{
					Log?.Invoke($"竞技场盒子推荐扫描缓存 {_observations.Count} 条响应。");
				}
			}
		}, cancellationToken);
	}

	private void ReadAndCacheRegion(nint handle, int processId, ulong baseAddress, int regionSize, IReadOnlyDictionary<string, string> currentCardNames, IReadOnlySet<string> currentCardIds, bool expectDiscard, ICollection<NeteaseBoxArenaRecommendation> detachedVisibleCardImages, IDictionary<int, NeteaseBoxArenaCefPanelEvidence> cefPanelEvidence)
	{
		byte[] array = new byte[regionSize];
		if (!ReadProcessMemory(handle, new IntPtr((long)baseAddress), array, (nuint)array.Length, out var bytesRead) || bytesRead == 0)
		{
			return;
		}
		if ((ulong)bytesRead < (ulong)array.Length)
		{
			Array.Resize(ref array, (int)bytesRead);
		}
		bool flag = false;
		foreach (NeteaseBoxArenaRecommendation item in NeteaseBoxArenaMemoryExtractor.Extract(array, processId, baseAddress, DateTimeOffset.UtcNow))
		{
			flag = true;
			string key = BuildObservationKey(item);
			if (!_observations.ContainsKey(key))
			{
				_observations[key] = item;
			}
		}
		if (processId != _processId)
		{
			NeteaseBoxArenaCefPanelEvidence neteaseBoxArenaCefPanelEvidence = NeteaseBoxArenaCefPanelLocator.Inspect(array);
			cefPanelEvidence.TryGetValue(processId, out NeteaseBoxArenaCefPanelEvidence value);
			cefPanelEvidence[processId] = new NeteaseBoxArenaCefPanelEvidence(((object)value != null && value.HasRecommendationTitle) || neteaseBoxArenaCefPanelEvidence.HasRecommendationTitle, ((object)value != null && value.HasChoiceSection) || neteaseBoxArenaCefPanelEvidence.HasChoiceSection);
			foreach (NeteaseBoxArenaRecommendation item2 in NeteaseBoxArenaVisibleRecommendationExtractor.Extract(array, processId, baseAddress, DateTimeOffset.UtcNow))
			{
				flag = true;
				string key2 = BuildObservationKey(item2);
				if (!_observations.ContainsKey(key2))
				{
					_observations[key2] = item2;
				}
			}
			foreach (NeteaseBoxArenaRecommendation item3 in NeteaseBoxArenaSidebarRecommendationExtractor.Extract(array, currentCardNames, expectDiscard, processId, baseAddress, DateTimeOffset.UtcNow))
			{
				flag = true;
				string key3 = BuildObservationKey(item3);
				if (!_observations.ContainsKey(key3))
				{
					_observations[key3] = item3;
				}
			}
			foreach (NeteaseBoxArenaRecommendation item4 in NeteaseBoxArenaDetachedCardImageExtractor.Extract(array, currentCardIds, processId, baseAddress, DateTimeOffset.UtcNow))
			{
				flag = true;
				detachedVisibleCardImages.Add(item4);
			}
		}
		if (flag)
		{
			_responseRegions[(processId, baseAddress)] = array.Length;
		}
	}

	private void CacheUniqueDetachedVisibleCardImage(IReadOnlyCollection<NeteaseBoxArenaRecommendation> candidates, IReadOnlyDictionary<int, NeteaseBoxArenaCefPanelEvidence> cefPanelEvidence)
	{
		HashSet<int> activePanelProcessIds = (from item in cefPanelEvidence
			where item.Value.HasRecommendationTitle && item.Value.HasChoiceSection
			select item.Key).ToHashSet();
		IGrouping<string, NeteaseBoxArenaRecommendation>[] array = (from item in candidates
			where activePanelProcessIds.Contains(item.ProcessId)
			where item.ChooseCardIds.Count == 1
			select item).GroupBy((NeteaseBoxArenaRecommendation item) => item.ChooseCardIds[0], StringComparer.OrdinalIgnoreCase).ToArray();
		if (array.Length == 1)
		{
			NeteaseBoxArenaRecommendation value = (from item in array[0]
				orderby item.CapturedAt descending, item.Address descending
				select item).First();
			string key = BuildObservationKey(value);
			_observations[key] = value;
		}
	}

	private IReadOnlyDictionary<string, string> ResolveCurrentCardNames(IReadOnlyCollection<string>? currentCardIds)
	{
		if (currentCardIds == null || currentCardIds.Count == 0)
		{
			return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		}
		Dictionary<string, string> dictionary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (string currentCardId in currentCardIds)
		{
			if (_cardDatabase.TryGetByCardId(currentCardId, out HearthstoneCardMetadata metadata) && !string.IsNullOrWhiteSpace(metadata.Name))
			{
				dictionary[currentCardId] = metadata.Name.Trim();
			}
		}
		return dictionary;
	}

	private IReadOnlyList<int> DiscoverBoxProcessIds()
	{
		List<int> list = new List<int>();
		string boxDirectory = Path.GetDirectoryName(_boxExecutablePath) ?? "";
		if (_processId > 0)
		{
			list.Add(_processId);
		}
		using (ProcessCollection processCollection = new ProcessCollection(Process.GetProcessesByName("browser")))
		{
			list.AddRange(from process in processCollection.Processes.Where((Process process) => !SafeHasExited(process)).Where((Process process) =>
				{
					try
					{
						string text = process.MainModule?.FileName ?? "";
						return !string.IsNullOrWhiteSpace(boxDirectory) && text.StartsWith(boxDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
					}
					catch
					{
						return false;
					}
				}).OrderByDescending(SafeWorkingSet)
					.ThenByDescending(SafeStartTime)
				select process.Id);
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

	private static string BuildObservationKey(NeteaseBoxArenaRecommendation value)
	{
		return string.Join(',', value.ChooseCardIds) + "|" + string.Join(',', value.DiscardCardIds) + "|" + value.DiscardType;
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

	private static string? TryGetProcessPath(Process process)
	{
		try
		{
			return process.MainModule?.FileName;
		}
		catch
		{
			return null;
		}
	}

	private static async Task<int> RestartBoxProcessAsync(Process? current, string executablePath, CancellationToken cancellationToken)
	{
		if (current != null && !SafeHasExited(current))
		{
			try
			{
				if (current.CloseMainWindow())
				{
					try
					{
						await current.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(3.0), cancellationToken);
					}
					catch (TimeoutException)
					{
					}
				}
			}
			catch (InvalidOperationException)
			{
			}
			if (!SafeHasExited(current))
			{
				current.Kill(entireProcessTree: true);
				await current.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(5.0), cancellationToken);
			}
		}
		Process.Start(new ProcessStartInfo
		{
			FileName = executablePath,
			WorkingDirectory = (Path.GetDirectoryName(executablePath) ?? ""),
			UseShellExecute = true
		});
		DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(20.0);
		while (DateTimeOffset.UtcNow < deadline)
		{
			cancellationToken.ThrowIfCancellationRequested();
			await Task.Delay(250, cancellationToken);
			using ProcessCollection processCollection = new ProcessCollection(Process.GetProcessesByName("HSAng"));
			Process[] array = processCollection.Processes.Where((Process process) => !SafeHasExited(process)).ToArray();
			if (array.Length == 1)
			{
				return array[0].Id;
			}
			if (array.Length > 1)
			{
				throw new InvalidOperationException("重启竞技场盒子后检测到多个 HSAng.exe，已停止自动恢复。");
			}
		}
		throw new TimeoutException("重启竞技场盒子后 20 秒内未检测到 HSAng.exe。");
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
