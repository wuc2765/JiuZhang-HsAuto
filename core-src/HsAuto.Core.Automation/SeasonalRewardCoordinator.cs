using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Automation;

public sealed class SeasonalRewardCoordinator
{
	public static readonly TimeSpan RewardTimeout = TimeSpan.FromSeconds(20.0);

	private readonly Func<string, object, CancellationToken, Task<BridgeResponse>> _send;

	private readonly TimeSpan _timeout;

	private readonly Func<Action<string>, CancellationToken, Task<bool>>? _anniversary;

	public SeasonalRewardCoordinator(UnityBridgeClient client, Func<Action<string>, CancellationToken, Task>? anniversaryClaim = null)
		: this((string command, object args, CancellationToken ct) => client.SendAsync(command, args, 20000, ct), RewardTimeout, (anniversaryClaim == null) ? null : new Func<Action<string>, CancellationToken, Task<bool>>(new AnniversaryRewardCoordinator(client, anniversaryClaim).CheckAsync))
	{
	}

	internal SeasonalRewardCoordinator(Func<string, object, CancellationToken, Task<BridgeResponse>> send, TimeSpan timeout, Func<Action<string>, CancellationToken, Task<bool>>? anniversary = null)
	{
		_send = send;
		_timeout = timeout;
		_anniversary = anniversary;
	}

	public async Task<bool> ClaimBeforeMatchAsync(bool enabled, Action<string> log, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		if (!enabled)
		{
			return true;
		}
		if (!(await ClaimAsync("claimDarkmoonRewards", "暗月宝藏免费抽奖", log, cancellationToken)))
		{
			return false;
		}
		if (!(await ClaimAsync("claimEventRewards", "活动奖励", log, cancellationToken)))
		{
			return false;
		}
		bool flag = _anniversary == null;
		if (!flag)
		{
			flag = await _anniversary(log, cancellationToken);
		}
		return flag;
	}

	private async Task<bool> ClaimAsync(string command, string label, Action<string> log, CancellationToken cancellationToken)
	{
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
				BridgeResponse bridgeResponse = await _send(command, arguments, deadline.Token);
				if (!bridgeResponse.Ok)
				{
					log(label + "检查未完成，跳过本次领取：" + bridgeResponse.Error);
					return true;
				}
				if (Bool(bridgeResponse.Data, "unsafeToStart"))
				{
					return false;
				}
				if (!Bool(bridgeResponse.Data, "expired"))
				{
					confirmed += Int(bridgeResponse.Data, "confirmedCount");
					if (Bool(bridgeResponse.Data, "ready") && Bool(bridgeResponse.Data, "done"))
					{
						log((confirmed > 0) ? $"{label}检查完成：静默领取 {confirmed} 项" : (label + "检查完成：暂无可领取奖励"));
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
		catch (Exception ex3)
		{
			log(label + "检查异常，跳过本次领取：" + ex3.Message);
			return true;
		}
		log(label + "超过20秒，放弃本次领取并继续自动化流程");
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

	private static int Int(JsonElement data, string name)
	{
		if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(name, out var value) || !value.TryGetInt32(out var value2))
		{
			return 0;
		}
		return value2;
	}
}
