using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Strategy;

namespace HsAuto.Core.Automation;

public sealed class NeteaseBoxBattlegroundsRecommendationSource : INeteaseBoxBattlegroundsRecommendationSource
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

	private struct SidAndAttributes
	{
		public nint Sid;

		public uint Attributes;
	}

	private struct TokenMandatoryLabel
	{
		public SidAndAttributes Label;
	}

	private sealed record ProcessIntegrityInfo(bool IsKnown, uint Rid, int Band, string Label, int Win32Error)
	{
		public string DisplayText
		{
			get
			{
				if (IsKnown)
				{
					return $"{Label}(RID=0x{Rid:X})";
				}
				return $"未知(Win32={Win32Error})";
			}
		}

		public static ProcessIntegrityInfo Unknown(int win32Error)
		{
			return new ProcessIntegrityInfo(IsKnown: false, 0u, -1, "未知", win32Error);
		}

		public static ProcessIntegrityInfo FromRid(uint rid)
		{
			if (rid < 16384)
			{
				if (rid < 8192)
				{
					if (rid < 4096)
					{
						return new ProcessIntegrityInfo(IsKnown: true, rid, 0, "不受信任", 0);
					}
					return new ProcessIntegrityInfo(IsKnown: true, rid, 1, "低", 0);
				}
				if (rid < 12288)
				{
					return new ProcessIntegrityInfo(IsKnown: true, rid, 2, "中等", 0);
				}
				return new ProcessIntegrityInfo(IsKnown: true, rid, 3, "高", 0);
			}
			if (rid < 20480)
			{
				return new ProcessIntegrityInfo(IsKnown: true, rid, 4, "系统", 0);
			}
			return new ProcessIntegrityInfo(IsKnown: true, rid, 5, "受保护", 0);
		}
	}

	private sealed record ScanResult(IReadOnlyList<NeteaseBoxRecommendationObservation> Actions, IReadOnlyList<NeteaseBoxBattlegroundsRearrangeObservation> Rearrangements, IReadOnlySet<ulong> PayloadRegions, int EligibleRegionCount, int ReadRegionCount, long ElapsedMilliseconds);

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

	private const uint ProcessQueryLimitedInformation = 4096u;

	private const uint ProcessVmRead = 16u;

	private const uint TokenQuery = 8u;

	private const uint MemCommit = 4096u;

	private const uint MemPrivate = 131072u;

	private const uint PageGuard = 256u;

	private const uint PageNoAccess = 1u;

	private const int TokenIntegrityLevel = 25;

	private const int MinRegionBytes = 1024;

	private const int MaxRegionBytes = 8388608;

	private static readonly TimeSpan FullScanInterval = TimeSpan.FromMilliseconds(750.0);

	private static readonly TimeSpan AcceleratedPreferredScanDelay = TimeSpan.FromMilliseconds(25.0);

	private static readonly TimeSpan AcceleratedFullScanDelay = TimeSpan.FromMilliseconds(175.0);

	private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(3.0);

	private static readonly TimeSpan GracefulExitTimeout = TimeSpan.FromSeconds(2.0);

	private static readonly TimeSpan ForcedExitTimeout = TimeSpan.FromSeconds(5.0);

	private static readonly TimeSpan ProcessStartTimeout = TimeSpan.FromSeconds(20.0);

	private readonly SemaphoreSlim _scanGate = new SemaphoreSlim(1, 1);

	private readonly object _cacheLock = new object();

	private readonly object _backgroundScanLock = new object();

	private readonly HashSet<ulong> _preferredRegions = new HashSet<ulong>();

	private readonly Dictionary<string, NeteaseBoxRecommendationObservation> _actions = new Dictionary<string, NeteaseBoxRecommendationObservation>();

	private readonly Dictionary<string, NeteaseBoxBattlegroundsRearrangeObservation> _rearrangements = new Dictionary<string, NeteaseBoxBattlegroundsRearrangeObservation>();

	private readonly bool _enableDiagnostics;

	private int _processId;

	private string _boxExecutablePath = "";

	private DateTimeOffset _lastFullScanAt = DateTimeOffset.MinValue;

	private Task? _backgroundFullScanTask;

	private Task? _backgroundAcceleratedScanTask;

	private int _preferredRegionCount;

	private long _nextFullScanAtUtcTicks;

	private long _acceleratedScanRequestVersion;

	private long _cacheRevision;

	private int _hearthstoneProcessId;

	private readonly TimeSpan? _targetOverlayTimeout;

	public event Action<string>? Log;

	public NeteaseBoxBattlegroundsRecommendationSource(bool enableDiagnostics = false, TimeSpan? targetOverlayTimeout = null)
	{
		_enableDiagnostics = enableDiagnostics;
		_targetOverlayTimeout = targetOverlayTimeout;
	}

	public void RequestAcceleratedScan()
	{
		Interlocked.Increment(ref _acceleratedScanRequestVersion);
		Interlocked.Exchange(ref _nextFullScanAtUtcTicks, DateTimeOffset.UtcNow.Add(AcceleratedFullScanDelay).UtcTicks);
		lock (_backgroundScanLock)
		{
			Task backgroundAcceleratedScanTask = _backgroundAcceleratedScanTask;
			if (backgroundAcceleratedScanTask == null || backgroundAcceleratedScanTask.IsCompleted)
			{
				_backgroundAcceleratedScanTask = RunAcceleratedScanAsync();
			}
		}
	}

	public async Task InitializeAsync(int hearthstoneProcessId, CancellationToken cancellationToken)
	{
		if (!OperatingSystem.IsWindows())
		{
			throw new InvalidOperationException("超强AI 仅支持 Windows。");
		}
		NeteaseBoxTargetBinding.ValidateTargetClient(hearthstoneProcessId, "超强AI");
		_hearthstoneProcessId = hearthstoneProcessId;
		using ProcessCollection hearthstoneProcesses = new ProcessCollection(Process.GetProcessesByName("Hearthstone"));
		if (hearthstoneProcesses.Processes.Where((Process process3) => !SafeHasExited(process3)).ToArray().FirstOrDefault((Process process3) => process3.Id == hearthstoneProcessId) == null)
		{
			throw new InvalidOperationException($"超强AI 找不到目标炉石 PID={hearthstoneProcessId}。");
		}
		using ProcessCollection boxProcesses = new ProcessCollection(Process.GetProcessesByName("HSAng"));
		Process[] array = boxProcesses.Processes.Where((Process process3) => !SafeHasExited(process3)).ToArray();
		if (array.Length > 1)
		{
			throw new InvalidOperationException($"超强AI 要求只运行一个网易炉石盒子；当前检测到 {array.Length} 个 HSAng.exe。");
		}
		Process process = null;
		Process process2 = array.FirstOrDefault();
		if (process2 == null)
		{
			string executable = NeteaseBoxRecommendationSource.FindNeteaseBoxExecutable();
			if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
			{
				throw new FileNotFoundException("未找到 超强AI 所需的网易炉石盒子客户端。请先下载安装网易炉石盒子后重试。");
			}
			Log?.Invoke("超强AI 未检测到盒子进程，正在自动启动：" + executable);
			process = Process.GetProcessById(await RestartBoxProcessAsync(null, executable, cancellationToken));
			process2 = process;
			_boxExecutablePath = executable;
		}
		using (process)
		{
			LogAndValidateProcessPermissions(process2);
			_boxExecutablePath = ResolveBoxExecutablePath(_boxExecutablePath, TryGetProcessPath(process2));
			if (string.IsNullOrWhiteSpace(_boxExecutablePath))
			{
				throw new InvalidOperationException("超强AI 已检测到网易盒子，但无法读取 HSAng.exe 路径，不能安全自动恢复。");
			}
			if (!NeteaseBoxTargetBinding.IsTargetOverlayLoaded(hearthstoneProcessId))
			{
				NeteaseBoxTargetBinding.ValidateTargetClient(hearthstoneProcessId, "超强AI");
				if (process == null)
				{
					Log?.Invoke($"超强AI 确认盒子 PID={process2.Id} 尚未绑定目标炉石 PID={hearthstoneProcessId}，" + "执行一次重新连接。");
					_processId = await RestartBoxProcessAsync(process2, _boxExecutablePath, cancellationToken);
				}
				else
				{
					_processId = process2.Id;
				}
			}
			else
			{
				_processId = process2.Id;
			}
			await WaitForTargetOverlayAsync(hearthstoneProcessId, cancellationToken);
			await ValidateHelperTargetAsync(_processId, hearthstoneProcessId, cancellationToken);
		}
		ResetScanState();
		Log?.Invoke($"超强AI 已连接网易盒子进程 PID={_processId}，已绑定目标炉石 PID={hearthstoneProcessId}；" + "其他炉石客户端不占用盒子策略。");
		await ScanAsync(forceFullScan: true, cancellationToken);
		Log?.Invoke((_preferredRegions.Count > 0) ? $"超强AI 已定位 {_preferredRegions.Count} 个战棋推荐内存区。" : "超强AI 已连接；等待盒子在战棋对局中产生第一条推荐。");
	}

	public async Task<bool> RestartAndReconnectAsync(int hearthstoneProcessId, string reason, CancellationToken cancellationToken)
	{
		await _scanGate.WaitAsync(cancellationToken);
		try
		{
			if (!NeteaseBoxTargetBinding.CanRestartBoxWithoutClientRestart(NeteaseBoxTargetBinding.Inspect(hearthstoneProcessId)))
			{
				Log?.Invoke($"超强AI 取消盒子自动恢复：目标炉石 PID={hearthstoneProcessId} 既未保留盒子覆盖层、" + "也不是可安全首次绑定的最近启动客户端，保持当前绑定，不会改绑其他账号。");
				return false;
			}
			using ProcessCollection boxProcesses = new ProcessCollection(Process.GetProcessesByName("HSAng"));
			Process[] array = boxProcesses.Processes.Where((Process process) => !SafeHasExited(process)).ToArray();
			if (array.Length > 1)
			{
				Log?.Invoke($"超强AI 取消盒子自动恢复：检测到 {array.Length} 个 HSAng.exe。");
				return false;
			}
			string executablePath = ((array.Length == 1) ? (TryGetProcessPath(array[0]) ?? _boxExecutablePath) : _boxExecutablePath);
			if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
			{
				Log?.Invoke("超强AI 取消盒子自动恢复：无法确认 HSAng.exe 路径。");
				return false;
			}
			Log?.Invoke("超强AI 触发盒子自动恢复：" + reason);
			_processId = await RestartBoxProcessAsync(array.FirstOrDefault(), executablePath, cancellationToken);
			_boxExecutablePath = executablePath;
			ResetScanState();
			await WaitForTargetOverlayAsync(hearthstoneProcessId, cancellationToken);
			await ValidateHelperTargetAsync(_processId, hearthstoneProcessId, cancellationToken);
			Log?.Invoke($"超强AI 盒子已重启并重新连接 PID={_processId}，已绑定目标炉石 PID={hearthstoneProcessId}，" + "等待当前对局推荐。");
			return true;
		}
		catch (Exception ex) when (!(ex is OperationCanceledException))
		{
			Log?.Invoke("超强AI 盒子自动恢复失败：" + ex.Message);
			return false;
		}
		finally
		{
			_scanGate.Release();
		}
	}

	public async Task<NeteaseBoxBattlegroundsReadResult> ReadAsync(int expectedTurn, CancellationToken cancellationToken)
	{
		if (_processId <= 0)
		{
			throw new InvalidOperationException("超强AI 尚未初始化。");
		}
		if (Volatile.Read(in _preferredRegionCount) == 0)
		{
			await ScanAsync(forceFullScan: true, cancellationToken);
		}
		else if (!IsBackgroundScanRunning())
		{
			await ScanAsync(forceFullScan: false, cancellationToken);
		}
		StartBackgroundFullScanIfDue();
		lock (_cacheLock)
		{
			NeteaseBoxRecommendationObservation[] actions = (from item in _actions.Values
				where item.Payload.TurnNum == expectedTurn || item.Payload.TurnNum == -1
				orderby item.Payload.OptionId, item.Payload.ChoiceId, item.CapturedAt
				select item).ToArray();
			NeteaseBoxBattlegroundsRearrangeObservation[] rearrangements = (from item in _rearrangements.Values
				where item.TurnNum == expectedTurn
				orderby item.OptionId, item.CapturedAt
				select item).ToArray();
			return new NeteaseBoxBattlegroundsReadResult(actions, rearrangements, Volatile.Read(in _cacheRevision));
		}
	}

	public async Task<NeteaseBoxBattlegroundsReadResult> ReadAllAsync(CancellationToken cancellationToken)
	{
		if (_processId <= 0)
		{
			throw new InvalidOperationException("超强AI 尚未初始化。");
		}
		await ScanAsync(forceFullScan: true, cancellationToken);
		lock (_cacheLock)
		{
			return new NeteaseBoxBattlegroundsReadResult((from item in _actions.Values
				orderby item.Payload.TurnNum, item.Payload.OptionId, item.Payload.ChoiceId
				select item).ToArray(), (from item in _rearrangements.Values
				orderby item.TurnNum, item.OptionId
				select item).ToArray(), Volatile.Read(in _cacheRevision));
		}
	}

	private async Task ScanAsync(bool forceFullScan, CancellationToken cancellationToken)
	{
		await _scanGate.WaitAsync(cancellationToken);
		try
		{
			bool flag = await TryRebindLiveBoxProcessAsync(cancellationToken);
			DateTimeOffset now = DateTimeOffset.UtcNow;
			bool doFullScan = forceFullScan | flag;
			ScanResult scanResult = await Task.Run(() => ScanProcess(doFullScan, cancellationToken), cancellationToken);
			if (doFullScan)
			{
				_lastFullScanAt = now;
				Interlocked.Exchange(ref _nextFullScanAtUtcTicks, now.Add(FullScanInterval).UtcTicks);
			}
			foreach (ulong payloadRegion in scanResult.PayloadRegions)
			{
				_preferredRegions.Add(payloadRegion);
			}
			Volatile.Write(ref _preferredRegionCount, _preferredRegions.Count);
			Cache(scanResult.Actions, scanResult.Rearrangements, now);
			if (_enableDiagnostics & doFullScan)
			{
				Log?.Invoke($"超强AI 盒子扫描 {scanResult.ElapsedMilliseconds}ms：候选区 {scanResult.EligibleRegionCount}，读取 {scanResult.ReadRegionCount}，操作 {scanResult.Actions.Count}，站位 {scanResult.Rearrangements.Count}。");
			}
		}
		finally
		{
			_scanGate.Release();
		}
	}

	private async Task<bool> TryRebindLiveBoxProcessAsync(CancellationToken cancellationToken)
	{
		using ProcessCollection boxProcesses = new ProcessCollection(Process.GetProcessesByName("HSAng"));
		Process[] array = boxProcesses.Processes.Where((Process process) => !SafeHasExited(process)).ToArray();
		if (array.Length != 1 || array[0].Id == _processId)
		{
			return false;
		}
		int previousProcessId = _processId;
		Process replacementProcess = array[0];
		string replacementExecutablePath = TryGetProcessPath(replacementProcess) ?? _boxExecutablePath;
		int? num = await NeteaseBoxTargetBinding.WaitForRecentHelperTargetAsync(replacementExecutablePath, TryGetStartTime(replacementProcess), cancellationToken);
		if (!num.HasValue && HasHelperLog(replacementExecutablePath))
		{
			throw new InvalidOperationException($"超强AI盒子重启后无法从盒子助手日志确认当前账号炉石 PID={_hearthstoneProcessId}；" + "为避免误读其他账号推荐，已停止读取并执行账号级完整重绑。");
		}
		if (num.HasValue && num.Value != _hearthstoneProcessId)
		{
			throw new InvalidOperationException($"超强AI盒子重启后未绑定当前账号炉石 PID={_hearthstoneProcessId}；盒子助手实际绑定 PID={num.Value}。" + "将执行账号级完整重绑，不读取其他账号推荐。");
		}
		_processId = replacementProcess.Id;
		_boxExecutablePath = replacementExecutablePath;
		ResetScanState();
		Log?.Invoke($"超强AI 检测到网易盒子进程已切换 PID={previousProcessId} -> {_processId}，" + (num.HasValue ? $"盒子助手已确认绑定目标炉石 PID={_hearthstoneProcessId}；" : $"目标炉石 PID={_hearthstoneProcessId} 保留覆盖层，盒子助手日志暂不可用；") + "已清空旧内存缓存并重新定位当前推荐。");
		return true;
	}

	private Task WaitForTargetOverlayAsync(int hearthstoneProcessId, CancellationToken cancellationToken)
	{
		if (!_targetOverlayTimeout.HasValue)
		{
			return NeteaseBoxTargetBinding.WaitForTargetOverlayAsync(hearthstoneProcessId, "超强AI", cancellationToken);
		}
		return NeteaseBoxTargetBinding.WaitForTargetOverlayAsync(hearthstoneProcessId, "超强AI", _targetOverlayTimeout.Value, cancellationToken);
	}

	private static bool HasHelperLog(string boxExecutablePath)
	{
		try
		{
			string directoryName = Path.GetDirectoryName(boxExecutablePath);
			return !string.IsNullOrWhiteSpace(directoryName) && File.Exists(Path.Combine(directoryName, "heart_helper.log"));
		}
		catch
		{
			return false;
		}
	}

	private static DateTime TryGetStartTime(Process process)
	{
		try
		{
			return process.StartTime;
		}
		catch
		{
			return DateTime.Now;
		}
	}

	private async Task ValidateHelperTargetAsync(int boxProcessId, int hearthstoneProcessId, CancellationToken cancellationToken)
	{
		try
		{
			using Process boxProcess = Process.GetProcessById(boxProcessId);
			int? num = await NeteaseBoxTargetBinding.WaitForRecentHelperTargetAsync(TryGetProcessPath(boxProcess) ?? _boxExecutablePath, TryGetStartTime(boxProcess), cancellationToken);
			if (num.HasValue && num.Value != hearthstoneProcessId)
			{
				throw new InvalidOperationException($"超强AI盒子未绑定当前账号炉石 PID={hearthstoneProcessId}；盒子助手实际绑定 PID={num.Value}。" + "将执行账号级完整重绑，不读取其他账号推荐。");
			}
		}
		catch (ArgumentException)
		{
		}
	}

	private void ResetScanState()
	{
		_preferredRegions.Clear();
		Volatile.Write(ref _preferredRegionCount, 0);
		lock (_cacheLock)
		{
			_actions.Clear();
			_rearrangements.Clear();
			Volatile.Write(ref _cacheRevision, 0L);
		}
		_lastFullScanAt = DateTimeOffset.MinValue;
		Interlocked.Exchange(ref _nextFullScanAtUtcTicks, 0L);
	}

	private bool IsBackgroundScanRunning()
	{
		lock (_backgroundScanLock)
		{
			Task backgroundFullScanTask = _backgroundFullScanTask;
			int result;
			if (backgroundFullScanTask == null || backgroundFullScanTask.IsCompleted)
			{
				backgroundFullScanTask = _backgroundAcceleratedScanTask;
				result = ((backgroundFullScanTask != null && !backgroundFullScanTask.IsCompleted) ? 1 : 0);
			}
			else
			{
				result = 1;
			}
			return (byte)result != 0;
		}
	}

	private void StartBackgroundFullScanIfDue()
	{
		if (Interlocked.Read(in _nextFullScanAtUtcTicks) > DateTimeOffset.UtcNow.UtcTicks)
		{
			return;
		}
		lock (_backgroundScanLock)
		{
			Task backgroundFullScanTask = _backgroundFullScanTask;
			if (backgroundFullScanTask == null || backgroundFullScanTask.IsCompleted)
			{
				backgroundFullScanTask = _backgroundAcceleratedScanTask;
				if (backgroundFullScanTask == null || backgroundFullScanTask.IsCompleted)
				{
					_backgroundFullScanTask = RunBackgroundFullScanAsync();
				}
			}
		}
	}

	private async Task RunBackgroundFullScanAsync()
	{
		try
		{
			await ScanAsync(forceFullScan: true, CancellationToken.None);
		}
		catch (Exception ex)
		{
			Log?.Invoke("超强AI 盒子后台全量扫描失败：" + ex.Message);
			Interlocked.Exchange(ref _nextFullScanAtUtcTicks, DateTimeOffset.UtcNow.Add(FullScanInterval).UtcTicks);
		}
	}

	private async Task RunAcceleratedScanAsync()
	{
		_ = 3;
		try
		{
			while (true)
			{
				long requestVersion = Interlocked.Read(in _acceleratedScanRequestVersion);
				Stopwatch stopwatch = Stopwatch.StartNew();
				await Task.Delay(AcceleratedPreferredScanDelay);
				await ScanAsync(forceFullScan: false, CancellationToken.None);
				TimeSpan timeSpan = AcceleratedFullScanDelay - AcceleratedPreferredScanDelay;
				if (timeSpan > TimeSpan.Zero)
				{
					await Task.Delay(timeSpan);
				}
				await ScanAsync(forceFullScan: true, CancellationToken.None);
				stopwatch.Stop();
				if (_enableDiagnostics)
				{
					Log?.Invoke($"超强AI 动作后加速扫描完成：{stopwatch.ElapsedMilliseconds}ms。");
				}
				lock (_backgroundScanLock)
				{
					if (requestVersion == Interlocked.Read(in _acceleratedScanRequestVersion))
					{
						_backgroundAcceleratedScanTask = null;
						break;
					}
				}
			}
		}
		catch (Exception ex)
		{
			Log?.Invoke("超强AI 动作后加速扫描失败：" + ex.Message);
			Interlocked.Exchange(ref _nextFullScanAtUtcTicks, DateTimeOffset.UtcNow.Add(FullScanInterval).UtcTicks);
			lock (_backgroundScanLock)
			{
				_backgroundAcceleratedScanTask = null;
			}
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
						await current.WaitForExitAsync(cancellationToken).WaitAsync(GracefulExitTimeout, cancellationToken);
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
				await current.WaitForExitAsync(cancellationToken).WaitAsync(ForcedExitTimeout, cancellationToken);
			}
		}
		Process.Start(new ProcessStartInfo
		{
			FileName = executablePath,
			WorkingDirectory = (Path.GetDirectoryName(executablePath) ?? ""),
			UseShellExecute = true
		});
		DateTimeOffset deadline = DateTimeOffset.UtcNow + ProcessStartTimeout;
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
				throw new InvalidOperationException("重启盒子后检测到多个 HSAng.exe，已停止自动恢复。");
			}
		}
		throw new TimeoutException("重启后 20 秒内未检测到 HSAng.exe。");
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

	private static DateTimeOffset? TryGetStartTimeUtc(Process process)
	{
		try
		{
			return new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
		}
		catch
		{
			return null;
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

	private void LogAndValidateProcessPermissions(Process boxProcess)
	{
		ProcessIntegrityInfo processIntegrityInfo = ReadProcessIntegrity(Environment.ProcessId);
		ProcessIntegrityInfo processIntegrityInfo2 = ReadProcessIntegrity(boxProcess.Id);
		if (_enableDiagnostics)
		{
			Log?.Invoke($"超强AI 权限诊断：HsAuto PID={Environment.ProcessId}、权限={processIntegrityInfo.DisplayText}；HSAng PID={boxProcess.Id}、权限={processIntegrityInfo2.DisplayText}。");
		}
		if (!processIntegrityInfo.IsKnown || !processIntegrityInfo2.IsKnown || processIntegrityInfo.Band == processIntegrityInfo2.Band)
		{
			return;
		}
		string text = BuildPermissionMismatchMessage(processIntegrityInfo.Label, processIntegrityInfo2.Label);
		Log?.Invoke(text);
		throw new InvalidOperationException(text);
	}

	private static string BuildPermissionMismatchMessage(string hsAutoIntegrityLabel, string boxIntegrityLabel)
	{
		return $"超强AI 检测到 HsAuto 与网易炉石盒子权限等级不一致（HsAuto={hsAutoIntegrityLabel}，盒子={boxIntegrityLabel}）。请使用相同权限启动两者；若盒子为管理员权限，" + "请关闭当前 HsAuto，并右键选择“以管理员身份运行”后重新启动 超强AI。";
	}

	private static ProcessIntegrityInfo ReadProcessIntegrity(int processId)
	{
		nint num = OpenProcess(4096u, inheritHandle: false, processId);
		if (num == IntPtr.Zero)
		{
			return ProcessIntegrityInfo.Unknown(Marshal.GetLastWin32Error());
		}
		try
		{
			if (!OpenProcessToken(num, 8u, out var tokenHandle))
			{
				return ProcessIntegrityInfo.Unknown(Marshal.GetLastWin32Error());
			}
			try
			{
				GetTokenInformation(tokenHandle, 25, IntPtr.Zero, 0, out var returnLength);
				if (returnLength <= 0)
				{
					return ProcessIntegrityInfo.Unknown(Marshal.GetLastWin32Error());
				}
				nint num2 = Marshal.AllocHGlobal(returnLength);
				try
				{
					if (!GetTokenInformation(tokenHandle, 25, num2, returnLength, out var _))
					{
						return ProcessIntegrityInfo.Unknown(Marshal.GetLastWin32Error());
					}
					TokenMandatoryLabel tokenMandatoryLabel = Marshal.PtrToStructure<TokenMandatoryLabel>(num2);
					if (tokenMandatoryLabel.Label.Sid == IntPtr.Zero)
					{
						return ProcessIntegrityInfo.Unknown(0);
					}
					nint sidSubAuthorityCount = GetSidSubAuthorityCount(tokenMandatoryLabel.Label.Sid);
					if (sidSubAuthorityCount == IntPtr.Zero)
					{
						return ProcessIntegrityInfo.Unknown(Marshal.GetLastWin32Error());
					}
					byte b = Marshal.ReadByte(sidSubAuthorityCount);
					if (b == 0)
					{
						return ProcessIntegrityInfo.Unknown(0);
					}
					nint sidSubAuthority = GetSidSubAuthority(tokenMandatoryLabel.Label.Sid, (uint)(b - 1));
					if (sidSubAuthority == IntPtr.Zero)
					{
						return ProcessIntegrityInfo.Unknown(Marshal.GetLastWin32Error());
					}
					return ProcessIntegrityInfo.FromRid((uint)Marshal.ReadInt32(sidSubAuthority));
				}
				finally
				{
					Marshal.FreeHGlobal(num2);
				}
			}
			finally
			{
				CloseHandle(tokenHandle);
			}
		}
		finally
		{
			CloseHandle(num);
		}
	}

	private ScanResult ScanProcess(bool fullScan, CancellationToken cancellationToken)
	{
		Stopwatch stopwatch = Stopwatch.StartNew();
		List<NeteaseBoxRecommendationObservation> actions = new List<NeteaseBoxRecommendationObservation>();
		List<NeteaseBoxBattlegroundsRearrangeObservation> rearrangements = new List<NeteaseBoxBattlegroundsRearrangeObservation>();
		HashSet<ulong> payloadRegions = new HashSet<ulong>();
		int num = 0;
		int readRegionCount = 0;
		nint num2 = OpenProcess(1040u, inheritHandle: false, _processId);
		if (num2 == IntPtr.Zero)
		{
			throw new InvalidOperationException($"无法读取网易盒子战棋推荐内存，Win32={Marshal.GetLastWin32Error()}。");
		}
		try
		{
			if (fullScan)
			{
				ulong num3 = 0uL;
				MemoryBasicInformation buffer;
				while (VirtualQueryEx(num2, new IntPtr((long)num3), out buffer, (nuint)Marshal.SizeOf<MemoryBasicInformation>()) != 0)
				{
					cancellationToken.ThrowIfCancellationRequested();
					ulong num4 = (ulong)((IntPtr)buffer.BaseAddress).ToInt64();
					ulong num5 = ((UIntPtr)buffer.RegionSize).ToUInt64();
					if (IsEligible(buffer, num5))
					{
						num++;
						ScanRegion(num2, num4, (int)num5, actions, rearrangements, payloadRegions, ref readRegionCount);
					}
					ulong num6 = num4 + Math.Max(num5, 4096uL);
					if (num6 > num3)
					{
						num3 = num6;
						continue;
					}
					break;
				}
			}
			else
			{
				ulong[] array = _preferredRegions.ToArray();
				foreach (ulong num7 in array)
				{
					cancellationToken.ThrowIfCancellationRequested();
					if (VirtualQueryEx(num2, new IntPtr((long)num7), out var buffer2, (nuint)Marshal.SizeOf<MemoryBasicInformation>()) != 0)
					{
						ulong num8 = ((UIntPtr)buffer2.RegionSize).ToUInt64();
						if (IsEligible(buffer2, num8))
						{
							num++;
							ScanRegion(num2, num7, (int)num8, actions, rearrangements, payloadRegions, ref readRegionCount);
						}
					}
				}
			}
		}
		finally
		{
			CloseHandle(num2);
		}
		stopwatch.Stop();
		return new ScanResult(actions, rearrangements, payloadRegions, num, readRegionCount, stopwatch.ElapsedMilliseconds);
	}

	private static bool IsEligible(MemoryBasicInformation info, ulong regionSize)
	{
		bool flag = info.State == 4096 && info.Type == 131072 && regionSize >= 1024 && regionSize <= 8388608 && (info.Protect & 0x100) == 0 && (info.Protect & 1) == 0;
		if (flag)
		{
			bool flag2;
			switch (info.Protect & 0xFF)
			{
			case 4u:
			case 8u:
			case 64u:
			case 128u:
				flag2 = true;
				break;
			default:
				flag2 = false;
				break;
			}
			flag = flag2;
		}
		return flag;
	}

	private static string ResolveBoxExecutablePath(string? cachedPath, string? detectedPath)
	{
		string? text;
		if (string.IsNullOrWhiteSpace(cachedPath))
		{
			text = detectedPath;
			if (text == null)
			{
				return "";
			}
		}
		else
		{
			text = cachedPath;
		}
		return text;
	}

	private void ScanRegion(nint handle, ulong baseAddress, int regionSize, ICollection<NeteaseBoxRecommendationObservation> actions, ICollection<NeteaseBoxBattlegroundsRearrangeObservation> rearrangements, ISet<ulong> payloadRegions, ref int readRegionCount)
	{
		byte[] array = new byte[regionSize];
		if (!ReadProcessMemory(handle, new IntPtr((long)baseAddress), array, (nuint)array.Length, out var bytesRead) || bytesRead == 0)
		{
			return;
		}
		readRegionCount++;
		if ((ulong)bytesRead < (ulong)array.Length)
		{
			Array.Resize(ref array, checked((int)bytesRead));
		}
		NeteaseBoxRecommendationObservation[] array2 = (from neteaseBoxRecommendationObservation in NeteaseBoxMemoryPayloadExtractor.Extract(array, _processId, baseAddress)
			where neteaseBoxRecommendationObservation.Payload.TurnNum >= -1
			select neteaseBoxRecommendationObservation).ToArray();
		IReadOnlyList<NeteaseBoxBattlegroundsRearrangeObservation> readOnlyList = NeteaseBoxBattlegroundsMemoryExtractor.ExtractRearrangements(array, _processId, baseAddress);
		if (array2.Length == 0 && readOnlyList.Count == 0)
		{
			return;
		}
		payloadRegions.Add(baseAddress);
		NeteaseBoxRecommendationObservation[] array3 = array2;
		foreach (NeteaseBoxRecommendationObservation item in array3)
		{
			actions.Add(item);
		}
		foreach (NeteaseBoxBattlegroundsRearrangeObservation item2 in readOnlyList)
		{
			rearrangements.Add(item2);
		}
	}

	private void Cache(IEnumerable<NeteaseBoxRecommendationObservation> actions, IEnumerable<NeteaseBoxBattlegroundsRearrangeObservation> rearrangements, DateTimeOffset capturedAt)
	{
		lock (_cacheLock)
		{
			bool flag = false;
			foreach (NeteaseBoxRecommendationObservation action in actions)
			{
				string key = BuildActionKey(action.Payload);
				if (!_actions.ContainsKey(key))
				{
					flag = true;
					_actions[key] = action with
					{
						CapturedAt = ((action.CapturedAt == DateTimeOffset.MinValue) ? capturedAt : action.CapturedAt)
					};
				}
			}
			foreach (NeteaseBoxBattlegroundsRearrangeObservation rearrangement in rearrangements)
			{
				string key2 = $"{rearrangement.TurnNum}|{rearrangement.OptionId}|{string.Join(',', rearrangement.EntityOrder)}";
				if (!_rearrangements.ContainsKey(key2))
				{
					flag = true;
					_rearrangements[key2] = rearrangement with
					{
						CapturedAt = ((rearrangement.CapturedAt == DateTimeOffset.MinValue) ? capturedAt : rearrangement.CapturedAt)
					};
				}
			}
			DateTimeOffset cutoff = capturedAt - CacheLifetime;
			string[] array = (from item in _actions
				where item.Value.CapturedAt < cutoff
				select item.Key).ToArray();
			foreach (string key3 in array)
			{
				flag = true;
				_actions.Remove(key3);
			}
			array = (from item in _rearrangements
				where item.Value.CapturedAt < cutoff
				select item.Key).ToArray();
			foreach (string key4 in array)
			{
				flag = true;
				_rearrangements.Remove(key4);
			}
			if (flag)
			{
				Interlocked.Increment(ref _cacheRevision);
			}
		}
	}

	private static string BuildActionKey(NeteaseBoxRecommendation payload)
	{
		string value = string.Join(';', payload.Data.Select((NeteaseBoxRecommendedAction action) => $"{action.ActionName}|{SafeRawText(action.Card)}|{SafeRawText(action.Target)}|{SafeRawText(action.SubOption)}|{action.Position}"));
		IFormatProvider invariantCulture = CultureInfo.InvariantCulture;
		DefaultInterpolatedStringHandler handler = new DefaultInterpolatedStringHandler(3, 4, invariantCulture);
		handler.AppendFormatted(payload.TurnNum);
		handler.AppendLiteral("|");
		handler.AppendFormatted(payload.OptionId);
		handler.AppendLiteral("|");
		handler.AppendFormatted(payload.ChoiceId);
		handler.AppendLiteral("|");
		handler.AppendFormatted(value);
		return string.Create(invariantCulture, ref handler);
	}

	private static string SafeRawText(JsonElement element)
	{
		if (element.ValueKind != JsonValueKind.Undefined)
		{
			return JsonSerializer.Serialize(element);
		}
		return "";
	}

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern nint OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

	[DllImport("advapi32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

	[DllImport("advapi32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool GetTokenInformation(nint tokenHandle, int tokenInformationClass, nint tokenInformation, int tokenInformationLength, out int returnLength);

	[DllImport("advapi32.dll")]
	private static extern nint GetSidSubAuthorityCount(nint sid);

	[DllImport("advapi32.dll")]
	private static extern nint GetSidSubAuthority(nint sid, uint subAuthority);

	[DllImport("kernel32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool ReadProcessMemory(nint process, nint baseAddress, [Out] byte[] buffer, nuint size, out nuint bytesRead);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern nuint VirtualQueryEx(nint process, nint address, out MemoryBasicInformation buffer, nuint length);

	[DllImport("kernel32.dll")]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool CloseHandle(nint handle);
}
