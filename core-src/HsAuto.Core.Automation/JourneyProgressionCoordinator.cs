using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Monitoring;

namespace HsAuto.Core.Automation;

public sealed class JourneyProgressionCoordinator
{
	public static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(20.0);

	private readonly Func<object, CancellationToken, Task<BridgeResponse>> _send;

	private readonly TimeSpan _timeout;

	public JourneyProgressionCoordinator(UnityBridgeClient client)
		: this((object args, CancellationToken ct) => client.SendAsync("continueJourney", args, 20000, ct), CheckTimeout)
	{
	}

	internal JourneyProgressionCoordinator(Func<object, CancellationToken, Task<BridgeResponse>> send, TimeSpan timeout)
	{
		_send = send;
		_timeout = timeout;
	}

	public async Task<bool> CheckBeforeMatchAsync(bool enabled, Action<string> log, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		if (!enabled)
		{
			return true;
		}
		log("匹配前检查旅途任务：完成后自动继续，分支选择第一项");
		using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		deadline.CancelAfter(_timeout);
		var arguments = new
		{
			deadlineUnixMs = DateTimeOffset.UtcNow.Add(_timeout).ToUnixTimeMilliseconds()
		};
		int confirmed = 0;
		try
		{
			while (true)
			{
				BridgeResponse bridgeResponse = await _send(arguments, deadline.Token);
				if (!bridgeResponse.Ok)
				{
					log("旅途检查未完成，跳过本次检查：" + bridgeResponse.Error);
					return true;
				}
				if (Bool(bridgeResponse.Data, "unsafeToStart"))
				{
					return false;
				}
				if (!Bool(bridgeResponse.Data, "expired"))
				{
					if (bridgeResponse.Data.TryGetProperty("confirmedCount", out var value) && value.TryGetInt32(out var value2))
					{
						confirmed += value2;
					}
					if (Bool(bridgeResponse.Data, "ready") && Bool(bridgeResponse.Data, "done"))
					{
						Action<string> action = log;
						string obj;
						if (Bool(bridgeResponse.Data, "uncertain"))
						{
							obj = "旅途上次提交尚未确认，跳过且不重复提交";
						}
						else
						{
							obj = ((confirmed > 0) ? $"旅途检查完成：已静默继续并确认 {confirmed} 步" : "旅途检查完成：暂无需要继续的已完成任务");
						}
						action(obj);
						return true;
					}
					await Task.Delay(250, deadline.Token);
					continue;
				}
				break;
			}
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (OperationCanceledException) when (deadline.IsCancellationRequested)
		{
		}
		catch (Exception ex3) when (!MemoryFailure.Is(ex3))
		{
			log("旅途检查异常，跳过本次检查：" + ex3.Message);
			return true;
		}
		log("旅途检查超过20秒，跳过并继续自动化流程");
		return true;
	}

	private static bool Bool(JsonElement data, string name)
	{
		if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var value))
		{
			return value.ValueKind == JsonValueKind.True;
		}
		return false;
	}
}
