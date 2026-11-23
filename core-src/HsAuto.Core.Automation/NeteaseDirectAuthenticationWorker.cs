using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Automation;

public static class NeteaseDirectAuthenticationWorker
{
	internal sealed record Identity(int Pid, long Started, string Path, int Session)
	{
		internal static Identity Read(int pid, string name)
		{
			using Process process = Process.GetProcessById(pid);
			if (process.HasExited || !process.ProcessName.Equals(name, StringComparison.OrdinalIgnoreCase))
			{
				throw new InvalidOperationException("鉴权采集目标进程已退出或身份不符");
			}
			return new Identity(pid, process.StartTime.ToUniversalTime().Ticks, process.MainModule?.FileName ?? throw new InvalidOperationException("无法确认进程路径"), process.SessionId);
		}

		internal bool IsCurrent(string name)
		{
			try
			{
				return this == Read(Pid, name);
			}
			catch (Exception ex) when ((ex is ArgumentException || ex is InvalidOperationException || ex is Win32Exception) ? true : false)
			{
				return false;
			}
		}
	}

	internal sealed record Request(Identity Client, string RejectedFingerprint, bool ReportProgress = false);

	internal sealed record Reply(bool Success, string Message, bool Completed = true, int ReadyClientProcessId = 0);

	public const string Command = "--ai2-auth-worker";

	public const string MissingBoxProcessGuidance = "未检测到运行中的网易炉石盒子，已暂停匹配并尝试自动启动。确认盒子运行并绑定炉石后才会进入对局采集鉴权；其他账号等待共享采集完成。采集成功后退出脚本启动的盒子。若无法启动，请前往群文件“网易盒子”下载安装并登录。";

	private static readonly object CaptureGate = new object();

	private static Task<Reply>? _capture;

	private static DateTimeOffset _retryAt;

	private static Identity? _ownedBox;

	private static string _progress = "等待采集进程就绪";

	private static int _readyClientProcessId;

	private static string _rejectedProfileFingerprint = "";

	private static string Scope => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(WindowsIdentity.GetCurrent().User?.Value ?? throw new InvalidOperationException("无法识别当前 Windows 用户")))).Substring(0, 24);

	private static string PipeName => "HsAuto.Ai2.Auth.account-session." + Scope;

	public static int CaptureReadyClientProcessId => Volatile.Read(in _readyClientProcessId);

	private static string MutexName(string kind)
	{
		return "Global\\HsAuto.Ai2.Auth." + Scope + "." + kind;
	}

	public static bool HasReusableProfileForMatch()
	{
		NeteaseDirectRequestProfile neteaseDirectRequestProfile = TryLoad();
		if ((object)neteaseDirectRequestProfile != null)
		{
			return Fingerprint(neteaseDirectRequestProfile) != Volatile.Read(in _rejectedProfileFingerprint);
		}
		return false;
	}

	public static MatchStartPreflightResult CheckMatchReadiness(bool reusableProfile, bool boxRunning, int readyClientProcessId, int accountProcessId)
	{
		if (reusableProfile)
		{
			return MatchStartPreflightResult.AllowStart;
		}
		if (!boxRunning)
		{
			return MatchStartPreflightResult.WaitFor("等待盒子自动启动并确认运行，尚未发起匹配");
		}
		if (readyClientProcessId > 0 && readyClientProcessId == accountProcessId)
		{
			return MatchStartPreflightResult.AllowStart;
		}
		return MatchStartPreflightResult.WaitFor((readyClientProcessId > 0) ? "其他账号正在对局内采集鉴权，等待共享结果后匹配" : "盒子已运行，等待确认炉石绑定后匹配");
	}

	internal static string Fingerprint(NeteaseDirectRequestProfile profile)
	{
		return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { profile.Sid, profile.Cookie, profile.Rc4Key, profile.Rc4State, profile.Rc4X, profile.Rc4Y, profile.XorStream })));
	}

	internal static NeteaseDirectRequestProfile? TryLoad()
	{
		try
		{
			return NeteaseDirectRequestProfileStore.Load();
		}
		catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException || ex is CryptographicException || ex is JsonException) ? true : false)
		{
			return null;
		}
	}

	internal static Task<NeteaseDirectRequestProfile> RecoverAsync(int processId, string rejected, CancellationToken token, Action<string>? progress = null)
	{
		return Task.Run(async () =>
		{
			if (!string.IsNullOrEmpty(rejected))
			{
				Volatile.Write(ref _rejectedProfileFingerprint, rejected);
			}
			string text = Volatile.Read(in _rejectedProfileFingerprint);
			NeteaseDirectRequestProfile neteaseDirectRequestProfile = TryLoad();
			if ((object)neteaseDirectRequestProfile != null && Fingerprint(neteaseDirectRequestProfile) != rejected && Fingerprint(neteaseDirectRequestProfile) != text)
			{
				return neteaseDirectRequestProfile;
			}
			Request value = new Request(Identity.Read(processId, "Hearthstone"), string.IsNullOrEmpty(rejected) ? text : rejected, ReportProgress: true);
			using NamedPipeClientStream pipe = ConnectOrStart();
			using StreamWriter writer = new StreamWriter(pipe, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), -1, leaveOpen: true)
			{
				AutoFlush = true
			};
			using StreamReader reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, -1, leaveOpen: true);
			await writer.WriteLineAsync(JsonSerializer.Serialize(value).AsMemory(), token).ConfigureAwait(continueOnCapturedContext: false);
			using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
			deadline.CancelAfter(TimeSpan.FromMinutes(4.0));
			Reply reply;
			while (true)
			{
				string text2 = await reader.ReadLineAsync(deadline.Token).ConfigureAwait(continueOnCapturedContext: false);
				reply = ((text2 == null) ? null : JsonSerializer.Deserialize<Reply>(text2));
				if ((object)reply == null || reply.Completed)
				{
					break;
				}
				Volatile.Write(ref _readyClientProcessId, reply.ReadyClientProcessId);
				progress?.Invoke(reply.Message);
			}
			if ((object)reply == null || !reply.Success)
			{
				throw new InvalidOperationException(reply?.Message ?? "鉴权采集进程已退出，将自动重试");
			}
			progress?.Invoke(reply.Message);
			return TryLoad() ?? throw new InvalidOperationException("采集结果暂不可读，将自动重试");
		}, token);
	}

	private static NamedPipeClientStream ConnectOrStart()
	{
		using Mutex mutex = new Mutex(initiallyOwned: false, MutexName("Launch"));
		bool flag = false;
		try
		{
			try
			{
				flag = mutex.WaitOne(TimeSpan.FromSeconds(20.0));
			}
			catch (AbandonedMutexException)
			{
				flag = true;
			}
			if (!flag)
			{
				throw new TimeoutException("鉴权采集启动正在进行，将自动重试");
			}
			NamedPipeClientStream namedPipeClientStream = TryConnect(150);
			if (namedPipeClientStream != null)
			{
				return namedPipeClientStream;
			}
			using Mutex mutex2 = new Mutex(initiallyOwned: false, MutexName("Running"));
			bool flag2 = false;
			try
			{
				flag2 = mutex2.WaitOne(0);
			}
			catch (AbandonedMutexException)
			{
				flag2 = true;
			}
			if (!flag2)
			{
				throw new IOException("鉴权采集进程正在收尾，等待其退出后重试");
			}
			mutex2.ReleaseMutex();
			string text = Path.Combine(AppContext.BaseDirectory, "HsAuto.exe");
			if (!File.Exists(text) && !string.IsNullOrWhiteSpace(typeof(NeteaseDirectAuthenticationWorker).Assembly.Location))
			{
				text = Path.Combine(Path.GetDirectoryName(typeof(NeteaseDirectAuthenticationWorker).Assembly.Location), "HsAuto.exe");
			}
			if (!File.Exists(text))
			{
				throw new FileNotFoundException("未找到独立鉴权采集启动入口", text);
			}
			using Process process = Process.Start(new ProcessStartInfo(text)
			{
				UseShellExecute = false,
				CreateNoWindow = true,
				WindowStyle = ProcessWindowStyle.Hidden,
				ArgumentList = { "--ai2-auth-worker" }
			}) ?? throw new InvalidOperationException("无法启动鉴权采集进程");
			try
			{
				return TryConnect(15000) ?? throw new TimeoutException("鉴权采集进程未及时就绪");
			}
			catch
			{
				if (!process.HasExited)
				{
					process.Kill();
					process.WaitForExit();
				}
				throw;
			}
		}
		finally
		{
			if (flag)
			{
				mutex.ReleaseMutex();
			}
		}
	}

	private static NamedPipeClientStream? TryConnect(int timeout)
	{
		NamedPipeClientStream namedPipeClientStream = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
		try
		{
			namedPipeClientStream.Connect(timeout);
			return namedPipeClientStream;
		}
		catch (Exception ex) when ((ex is TimeoutException || ex is IOException) ? true : false)
		{
			namedPipeClientStream.Dispose();
			return null;
		}
	}

	public static int Run()
	{
		using Mutex mutex = new Mutex(initiallyOwned: false, MutexName("Running"));
		bool flag = false;
		try
		{
			try
			{
				flag = mutex.WaitOne(0);
			}
			catch (AbandonedMutexException)
			{
				flag = true;
			}
			if (!flag)
			{
				return 0;
			}
			ServeAsync().GetAwaiter().GetResult();
			return 0;
		}
		catch
		{
			return 1;
		}
		finally
		{
			if (flag)
			{
				mutex.ReleaseMutex();
			}
		}
	}

	private static async Task ServeAsync()
	{
		List<Task> subscribers = new List<Task>();
		while (true)
		{
			subscribers.RemoveAll((Task task) => task.IsCompleted);
			if (subscribers.Count >= 16)
			{
				await Task.WhenAny(subscribers).ConfigureAwait(continueOnCapturedContext: false);
			}
			NamedPipeServerStream pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 17, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
			using CancellationTokenSource idle = new CancellationTokenSource(TimeSpan.FromSeconds(60.0));
			_ = 1;
			try
			{
				await pipe.WaitForConnectionAsync(idle.Token).ConfigureAwait(continueOnCapturedContext: false);
			}
			catch (OperationCanceledException)
			{
				pipe.Dispose();
				if (subscribers.All((Task task) => task.IsCompleted) && (_capture == null || _capture.IsCompleted))
				{
					break;
				}
				goto end_IL_00ff;
			}
			subscribers.Add(ServeClientAsync(pipe));
			end_IL_00ff:;
		}
		await Task.WhenAll(subscribers).ConfigureAwait(continueOnCapturedContext: false);
		if (_capture != null)
		{
			await _capture.ConfigureAwait(continueOnCapturedContext: false);
		}
	}

	private static async Task ServeClientAsync(NamedPipeServerStream pipe)
	{
		using (pipe)
		{
			_ = 4;
			try
			{
				using CancellationTokenSource deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10.0));
				using StreamReader reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, -1, leaveOpen: true);
				using StreamWriter writer = new StreamWriter(pipe, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), -1, leaveOpen: true)
				{
					AutoFlush = true
				};
				string text = await reader.ReadLineAsync(deadline.Token).ConfigureAwait(continueOnCapturedContext: false);
				Request request = ((text != null && text.Length <= 4096) ? JsonSerializer.Deserialize<Request>(text) : null);
				if ((object)request == null || !request.Client.IsCurrent("Hearthstone") || request.Client.Session != Process.GetCurrentProcess().SessionId)
				{
					return;
				}
				Task<Reply> capture;
				lock (CaptureGate)
				{
					if (_capture == null || (_capture.IsCompleted && DateTimeOffset.UtcNow >= _retryAt))
					{
						Volatile.Write(ref _readyClientProcessId, 0);
						Volatile.Write(ref _progress, "正在启动盒子并连接采集器");
						_capture = CaptureAsync(request);
					}
					capture = _capture;
				}
				string lastProgress = null;
				int lastReadyClient = -1;
				while (request.ReportProgress && !capture.IsCompleted)
				{
					string progress = Volatile.Read(in _progress);
					int readyClient = CaptureReadyClientProcessId;
					if (progress != lastProgress || readyClient != lastReadyClient)
					{
						using CancellationTokenSource writeDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5.0));
						await writer.WriteLineAsync(JsonSerializer.Serialize(new Reply(Success: false, progress, Completed: false, readyClient)).AsMemory(), writeDeadline.Token).ConfigureAwait(continueOnCapturedContext: false);
						lastProgress = progress;
						lastReadyClient = readyClient;
					}
					await Task.WhenAny(capture, Task.Delay(1000)).ConfigureAwait(continueOnCapturedContext: false);
				}
				await writer.WriteLineAsync(JsonSerializer.Serialize(await capture.ConfigureAwait(continueOnCapturedContext: false))).ConfigureAwait(continueOnCapturedContext: false);
			}
			catch (Exception)
			{
			}
		}
	}

	private static async Task<Reply> CaptureAsync(Request request)
	{
		using (new Timer((object? _) =>
		{
			StopOwnedBox();
			Environment.Exit(2);
		}, null, TimeSpan.FromSeconds(210.0), Timeout.InfiniteTimeSpan))
		{
			_ = 4;
			try
			{
				NeteaseDirectRequestProfile neteaseDirectRequestProfile = TryLoad();
				if ((object)neteaseDirectRequestProfile != null && Fingerprint(neteaseDirectRequestProfile) != request.RejectedFingerprint)
				{
					return new Reply(Success: true, "已复用其他账号更新的鉴权");
				}
				CancellationToken token;
				List<Identity> clients;
				NeteaseDirectProfileBootstrapper bootstrapper;
				using (CancellationTokenSource deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3.0)))
				{
					token = deadline.Token;
					Volatile.Write(ref _progress, "正在使用本机盒子登录资料建立独立推荐会话");
					try
					{
						NeteaseDirectRequestProfile independent = await NeteaseAccountSession.OpenAsync(token).ConfigureAwait(continueOnCapturedContext: false);
						if ((object)independent != null)
						{
							await ValidateOnlineAsync(independent, token).ConfigureAwait(continueOnCapturedContext: false);
							NeteaseDirectRequestProfileStore.Save(independent.AuthenticationOnly());
							return new Reply(Success: true, "独立推荐会话已在线验证，全部账号可复用，本次无需启动盒子");
						}
					}
					catch (Exception) when (!token.IsCancellationRequested)
					{
					}
					Volatile.Write(ref _progress, "独立鉴权未成功，转为原盒子采集");
					string text = NeteaseBoxRecommendationSource.FindNeteaseBoxExecutable() ?? throw new InvalidOperationException("未找到已安装的炉石盒子，安装后将自动重试采集");
					List<Identity> list = Snapshot("HSAng");
					clients = Snapshot("Hearthstone");
					if (list.Count > 1)
					{
						throw new InvalidOperationException("存在多个盒子进程，无法唯一确认鉴权来源，稍后重试");
					}
					bootstrapper = new NeteaseDirectProfileBootstrapper();
					bootstrapper.Log += (string value) =>
					{
						Volatile.Write(ref _progress, value);
					};
					if (list.Count == 1)
					{
						Identity identity = list[0];
						if (!identity.Path.Equals(Path.GetFullPath(text), StringComparison.OrdinalIgnoreCase))
						{
							throw new InvalidOperationException("现有盒子路径与已安装路径不符，等待可确认的采集来源");
						}
						await CaptureBoundBoxAsync(identity).ConfigureAwait(continueOnCapturedContext: false);
					}
					else
					{
						if (clients.Count == 0)
						{
							throw new InvalidOperationException("等待炉石客户端就绪后采集鉴权");
						}
						Volatile.Write(ref _progress, "未检测到运行中的网易炉石盒子，已暂停匹配并尝试自动启动。确认盒子运行并绑定炉石后才会进入对局采集鉴权；其他账号等待共享采集完成。采集成功后退出脚本启动的盒子。若无法启动，请前往群文件“网易盒子”下载安装并登录。");
						ProcessStartInfo processStartInfo = new ProcessStartInfo(text)
						{
							UseShellExecute = false,
							WorkingDirectory = Path.GetDirectoryName(text),
							WindowStyle = ProcessWindowStyle.Hidden
						};
						processStartInfo.Environment.Remove("HTTP_PROXY");
						processStartInfo.Environment.Remove("HTTPS_PROXY");
						processStartInfo.Environment.Remove("ALL_PROXY");
						processStartInfo.Environment["NO_PROXY"] = "*";
						using Process process = Process.Start(processStartInfo) ?? throw new InvalidOperationException("无法启动盒子采集");
						Identity box = new Identity(process.Id, process.StartTime.ToUniversalTime().Ticks, Path.GetFullPath(text), process.SessionId);
						Volatile.Write(ref _ownedBox, box);
						try
						{
							await Task.Delay(1000, token).ConfigureAwait(continueOnCapturedContext: false);
							await CaptureBoundBoxAsync(box).ConfigureAwait(continueOnCapturedContext: false);
						}
						finally
						{
							StopOwnedBox();
						}
					}
					return new Reply(Success: true, "鉴权已更新，各账号可继续当前局面");
				}
				async Task CaptureBoundBoxAsync(Identity identity2)
				{
					Identity donor = null;
					await bootstrapper.CaptureAndSaveAsync(identity2.Pid, token, null, (NeteaseDirectRequestProfile profile) => ValidateBeforeSaveAsync(identity2, donor ?? throw new InvalidOperationException("炉石绑定尚未确认"), profile, token), async () =>
					{
						Volatile.Write(ref _progress, "采集器已连接，正在确认本次炉石绑定；首份请求同步收集中");
						donor = await VerifyBindingAsync(identity2, clients, token, includeNewClients: true).ConfigureAwait(continueOnCapturedContext: false);
						Volatile.Write(ref _readyClientProcessId, donor.Pid);
						Volatile.Write(ref _progress, "炉石绑定已确认，正在校验采集请求");
					}).ConfigureAwait(continueOnCapturedContext: false);
				}
			}
			catch (Exception ex2)
			{
				Volatile.Write(ref _readyClientProcessId, 0);
				_retryAt = DateTimeOffset.UtcNow.AddSeconds(15.0);
				bool flag = ((ex2 is OperationCanceledException || ex2 is TimeoutException) ? true : false);
				string message;
				if (flag)
				{
					message = "鉴权采集超时，阶段：" + Volatile.Read(in _progress) + "；将自动重试";
				}
				else
				{
					message = ((ex2 is InvalidOperationException) ? ex2.Message : $"鉴权采集暂未完成（{ex2.GetType().Name}/{ex2.HResult:X8}），将自动重试");
				}
				return new Reply(Success: false, message);
			}
		}
	}

	private static void StopOwnedBox()
	{
		Identity identity = Volatile.Read(in _ownedBox);
		if ((object)identity == null)
		{
			return;
		}
		try
		{
			if (!identity.IsCurrent("HSAng"))
			{
				return;
			}
			using Process process = Process.GetProcessById(identity.Pid);
			process.Kill(entireProcessTree: true);
			process.WaitForExit(5000);
		}
		catch (Exception)
		{
		}
		finally
		{
			Volatile.Write(ref _ownedBox, null);
		}
	}

	private static List<Identity> Snapshot(string name)
	{
		List<Identity> list = new List<Identity>();
		Process[] processesByName = Process.GetProcessesByName(name);
		foreach (Process process in processesByName)
		{
			using (process)
			{
				try
				{
					Identity identity = Identity.Read(process.Id, name);
					if (identity.Session == Process.GetCurrentProcess().SessionId)
					{
						list.Add(identity);
					}
				}
				catch (Exception ex) when ((ex is InvalidOperationException || ex is ArgumentException || ex is Win32Exception) ? true : false)
				{
				}
			}
		}
		return list;
	}

	private static async Task<Identity> VerifyBindingAsync(Identity box, List<Identity> clients, CancellationToken token, bool includeNewClients = false)
	{
		DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(55.0);
		string helper = Path.Combine(Path.GetDirectoryName(box.Path), "heart_helper.log");
		do
		{
			token.ThrowIfCancellationRequested();
			if (!box.IsCurrent("HSAng"))
			{
				throw new InvalidOperationException("盒子已退出，等待重新采集");
			}
			if (includeNewClients)
			{
				clients = Snapshot("Hearthstone");
			}
			foreach (Identity item in clients.OrderByDescending((Identity client) => client.Started))
			{
				if (item.Session == box.Session && item.IsCurrent("Hearthstone") && NeteaseBoxTargetBinding.TryReadRecentHelperTarget(helper, new DateTime(Math.Max(box.Started, item.Started), DateTimeKind.Utc).ToLocalTime().AddSeconds(-1.0), item.Pid) == item.Pid && NeteaseBoxTargetBinding.IsTargetOverlayLoaded(item.Pid) && item.IsCurrent("Hearthstone") && box.IsCurrent("HSAng"))
				{
					return item;
				}
			}
			await Task.Delay(500, token).ConfigureAwait(continueOnCapturedContext: false);
		}
		while (DateTimeOffset.UtcNow < deadline);
		throw new InvalidOperationException("未找到本次注入记录和实际加载模块均已确认的炉石，等待明确绑定后重试");
	}

	private static async Task ValidateBeforeSaveAsync(Identity box, Identity donor, NeteaseDirectRequestProfile profile, CancellationToken token)
	{
		if (!box.IsCurrent("HSAng") || !donor.IsCurrent("Hearthstone"))
		{
			throw new InvalidOperationException("采集期间盒子或炉石进程已替换，已丢弃该结果");
		}
		if (await VerifyBindingAsync(box, new List<Identity>(1) { donor }, token).ConfigureAwait(continueOnCapturedContext: false) != donor)
		{
			throw new InvalidOperationException("采集期间盒子绑定发生变化，已丢弃该结果");
		}
		await ValidateOnlineAsync(profile, token).ConfigureAwait(continueOnCapturedContext: false);
	}

	private static async Task ValidateOnlineAsync(NeteaseDirectRequestProfile profile, CancellationToken token)
	{
		using HttpClient http = new HttpClient(new SocketsHttpHandler
		{
			UseProxy = false,
			AllowAutoRedirect = false
		})
		{
			Timeout = TimeSpan.FromSeconds(8.0)
		};
		using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, "https://hs-api.lushi.163.com/hs/c/arena_hero_choice_info?sid=" + Uri.EscapeDataString(profile.Sid) + "&hero_card_list=HERO_08&game_type=GT_ARENA");
		request.Headers.TryAddWithoutValidation("Cookie", profile.Cookie);
		request.Headers.TryAddWithoutValidation("User-Agent", profile.UserAgent);
		using HttpResponseMessage response = await http.SendAsync(request, token).ConfigureAwait(continueOnCapturedContext: false);
		if (!response.IsSuccessStatusCode)
		{
			throw new InvalidOperationException("新采集鉴权尚未通过接口验证，将自动重试");
		}
		string text = (await response.Content.ReadAsStringAsync(token).ConfigureAwait(continueOnCapturedContext: false)).Trim().Replace('-', '+').Replace('_', '/');
		using JsonDocument jsonDocument = JsonDocument.Parse(NeteaseDirectCipher.Apply(Convert.FromBase64String(text.PadRight(text.Length + (4 - text.Length % 4) % 4, '=')), profile));
		if (!jsonDocument.RootElement.TryGetProperty("status", out var value) || value.ValueKind != JsonValueKind.True)
		{
			throw new InvalidOperationException("新采集鉴权尚未通过接口验证，将自动重试");
		}
	}
}
