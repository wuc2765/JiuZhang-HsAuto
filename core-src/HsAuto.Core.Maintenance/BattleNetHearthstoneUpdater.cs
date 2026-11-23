using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Maintenance;

public sealed class BattleNetHearthstoneUpdater : IDisposable
{
	private readonly HttpClient _http;

	private const string Uid = "hs_beta";

	private BattleNetHearthstoneUpdater(int port)
	{
		_http = new HttpClient(new HttpClientHandler
		{
			UseProxy = false,
			AllowAutoRedirect = false
		})
		{
			BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
			Timeout = TimeSpan.FromSeconds(15.0)
		};
		_http.DefaultRequestHeaders.Add("User-Agent", "phoenix-agent/1.0");
	}

	public static async Task<BattleNetHearthstoneUpdater> ConnectAsync(CancellationToken token)
	{
		string agentRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Battle.net", "Agent");
		string text = Path.Combine(agentRoot, "Agent.exe");
		if (!File.Exists(text))
		{
			throw new FileNotFoundException("未找到暴雪更新服务，请先安装并登录一次战网。");
		}
		int productPrivatePart = FileVersionInfo.GetVersionInfo(text).ProductPrivatePart;
		string executable = Path.Combine(agentRoot, $"Agent.{productPrivatePart}", "Agent.exe");
		if (!File.Exists(executable))
		{
			throw new FileNotFoundException("暴雪更新服务不完整，请先启动战网修复服务。");
		}
		bool started = false;
		DateTime deadline = DateTime.UtcNow.AddSeconds(30.0);
		while (DateTime.UtcNow < deadline)
		{
			token.ThrowIfCancellationRequested();
			Process[] processesByName = Process.GetProcessesByName("Agent");
			foreach (Process process in processesByName)
			{
				using (process)
				{
					string text2;
					try
					{
						text2 = process.MainModule?.FileName;
					}
					catch
					{
						goto end_IL_010b;
					}
					if (text2 == null || !Path.GetFullPath(text2).StartsWith(agentRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
					{
						continue;
					}
					int listeningPort = GetListeningPort(process.Id);
					if (listeningPort == 0)
					{
						continue;
					}
					BattleNetHearthstoneUpdater client = new BattleNetHearthstoneUpdater(listeningPort);
					try
					{
						string value = (await client.SendAsync(HttpMethod.Get, "agent", null, token)).GetProperty("authorization").GetString();
						if (string.IsNullOrEmpty(value))
						{
							throw new InvalidDataException("暴雪更新服务未能建立本地会话。");
						}
						client._http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", value);
						return client;
					}
					catch
					{
						client.Dispose();
						throw;
					}
					end_IL_010b:;
				}
			}
			if (!started)
			{
				using (Process.Start(new ProcessStartInfo(executable)
				{
					Arguments = "--internalclienttools",
					WorkingDirectory = Path.GetDirectoryName(executable),
					UseShellExecute = false,
					CreateNoWindow = true,
					WindowStyle = ProcessWindowStyle.Hidden
				}))
				{
					started = true;
				}
			}
			await Task.Delay(300, token);
		}
		throw new TimeoutException("暴雪更新服务启动超时，请检查战网安装。");
	}

	public async Task<HearthstoneUpdateState> CheckAsync(string root, string region, CancellationToken token)
	{
		await SendAsync(HttpMethod.Post, "version", new
		{
			uid = "hs_beta"
		}, token);
		DateTime deadline = DateTime.UtcNow.AddSeconds(30.0);
		while (true)
		{
			JsonElement value;
			bool flag;
			switch ((await SendAsync(HttpMethod.Get, "version/hs_beta", null, token)).TryGetProperty("state", out value) ? value.ToString() : "")
			{
			case "1007":
			case "checking":
			case "initializing":
			case "pending":
				flag = true;
				break;
			default:
				flag = false;
				break;
			}
			if (!flag)
			{
				break;
			}
			if (DateTime.UtcNow >= deadline)
			{
				throw new TimeoutException("检查炉石版本超时。");
			}
			await Task.Delay(1000, token);
		}
		return await ReadStateAsync(root, region, token);
	}

	private async Task<HearthstoneUpdateState> ReadStateAsync(string root, string region, CancellationToken token)
	{
		return HearthstoneUpdateState.Parse(await SendAsync(HttpMethod.Get, "game/hs_beta", null, token), root, region);
	}

	public async Task<HearthstoneUpdateState> UpdateAsync(string root, string region, Action<HearthstoneUpdateState>? progress, CancellationToken token)
	{
		HearthstoneUpdateState before = await CheckAsync(root, region, token);
		EnsureNoClients(root);
		if (before.IsReady)
		{
			HearthstoneUpdateState hearthstoneUpdateState = before;
			for (int i = 0; i < 3; i++)
			{
				await Task.Delay(1000, token);
				EnsureNoClients(root);
				hearthstoneUpdateState = await ReadStateAsync(root, region, token);
				if (!hearthstoneUpdateState.IsReady)
				{
					break;
				}
			}
			if (hearthstoneUpdateState.IsReady)
			{
				return hearthstoneUpdateState;
			}
		}
		string responseUri = (await SendAsync(HttpMethod.Post, "update", new
		{
			uid = "hs_beta",
			priority = new
			{
				value = 699,
				insert_at_head = true
			}
		}, token)).GetProperty("response_uri").GetString();
		if (responseUri != "/update/hs_beta" && responseUri != "/install/hs_beta")
		{
			throw new InvalidDataException("暴雪返回了不匹配的炉石更新任务。");
		}
		int stableCount = 0;
		DateTime deadline = DateTime.UtcNow.AddHours(2.0);
		while (DateTime.UtcNow < deadline)
		{
			token.ThrowIfCancellationRequested();
			EnsureNoClients(root);
			await SendAsync(HttpMethod.Get, responseUri.TrimStart('/'), null, token);
			HearthstoneUpdateState hearthstoneUpdateState2 = await ReadStateAsync(root, region, token);
			progress?.Invoke(hearthstoneUpdateState2);
			if (hearthstoneUpdateState2.IsReady && HearthstoneUpdateState.CompareBuilds(hearthstoneUpdateState2.LocalVersion, before.TargetVersion) >= 0)
			{
				int num = stableCount + 1;
				stableCount = num;
				if (num >= 3)
				{
					return hearthstoneUpdateState2;
				}
			}
			else
			{
				stableCount = 0;
			}
			await Task.Delay(2000, token);
		}
		throw new TimeoutException("炉石更新超时，账号保持暂停；稍后将重试更新。");
	}

	public static void EnsureNoClients(string root)
	{
		Process[] processesByName = Process.GetProcessesByName("Hearthstone");
		foreach (Process process in processesByName)
		{
			using (process)
			{
				if (!process.HasExited)
				{
					string text = process.MainModule?.FileName;
					if (text == null || string.Equals(Path.GetDirectoryName(Path.GetFullPath(text)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), StringComparison.OrdinalIgnoreCase))
					{
						throw new InvalidOperationException("炉石客户端尚未全部退出，暂不更新游戏文件。");
					}
				}
			}
		}
	}

	private async Task<JsonElement> SendAsync(HttpMethod method, string route, object? payload, CancellationToken token)
	{
		using HttpRequestMessage request = new HttpRequestMessage(method, route);
		if (payload != null)
		{
			request.Content = JsonContent.Create(payload);
		}
		using HttpResponseMessage response = await _http.SendAsync(request, token);
		if (!response.IsSuccessStatusCode)
		{
			throw new IOException($"暴雪更新接口 {route} 返回 HTTP {(int)response.StatusCode}。");
		}
		using JsonDocument jsonDocument = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
		JsonElement rootElement = jsonDocument.RootElement;
		if (rootElement.TryGetProperty("error", out var value) && value.TryGetInt32(out var value2) && value2 != 0)
		{
			throw new IOException($"暴雪更新服务错误 {value2}。");
		}
		return rootElement.Clone();
	}

	[DllImport("iphlpapi.dll")]
	private static extern int GetTcpTable2(nint table, ref int size, bool order);

	private static int GetListeningPort(int processId)
	{
		int size = 0;
		GetTcpTable2(IntPtr.Zero, ref size, order: false);
		if (size < 4)
		{
			return 0;
		}
		nint num = Marshal.AllocHGlobal(size);
		try
		{
			if (GetTcpTable2(num, ref size, order: false) != 0)
			{
				return 0;
			}
			int num2 = Marshal.ReadInt32(num);
			for (int i = 0; i < num2 && 4 + (i + 1) * 28 <= size; i++)
			{
				nint ptr = IntPtr.Add(num, 4 + i * 28);
				if (Marshal.ReadInt32(ptr) == 2 && Marshal.ReadInt32(ptr, 20) == processId && Marshal.ReadInt32(ptr, 4) == 16777343)
				{
					return BinaryPrimitives.ReverseEndianness((ushort)Marshal.ReadInt32(ptr, 8));
				}
			}
		}
		finally
		{
			Marshal.FreeHGlobal(num);
		}
		return 0;
	}

	public void Dispose()
	{
		_http.Dispose();
	}
}
