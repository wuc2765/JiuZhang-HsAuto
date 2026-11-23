using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Automation;

public sealed class AnniversaryRewardCoordinator
{
	public static readonly TimeSpan TimeoutBudget = TimeSpan.FromSeconds(15.0);

	private readonly Func<Action<string>, CancellationToken, Task> _claim;

	private readonly Func<object, CancellationToken, Task<BridgeResponse>> _cleanup;

	private readonly TimeSpan _budget;

	private readonly TimeSpan _cleanupReserve;

	public AnniversaryRewardCoordinator(UnityBridgeClient client, Func<Action<string>, CancellationToken, Task> claim)
		: this(claim, (object args, CancellationToken ct) => client.SendAsync("anniversaryRewardCleanup", args, 3000, ct), TimeoutBudget, TimeSpan.FromSeconds(3.0))
	{
	}

	internal AnniversaryRewardCoordinator(Func<Action<string>, CancellationToken, Task> claim, Func<object, CancellationToken, Task<BridgeResponse>> cleanup, TimeSpan budget, TimeSpan cleanupReserve)
	{
		_claim = claim;
		_cleanup = cleanup;
		_budget = budget;
		_cleanupReserve = cleanupReserve;
	}

	public async Task<bool> CheckAsync(Action<string> log, CancellationToken ct)
	{
		ct.ThrowIfCancellationRequested();
		using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
		deadline.CancelAfter(_budget);
		DateTimeOffset end = DateTimeOffset.UtcNow.Add(_budget);
		bool expired = false;
		try
		{
			BridgeResponse bridgeResponse = await _cleanup(new
			{
				dismiss = false,
				deadlineUnixMs = end.ToUnixTimeMilliseconds()
			}, deadline.Token).WaitAsync(deadline.Token);
			if (Bool(bridgeResponse.Data, "unsafeToStart"))
			{
				return false;
			}
			if (!bridgeResponse.Ok || !Bool(bridgeResponse.Data, "ready"))
			{
				return true;
			}
			using CancellationTokenSource network = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
			network.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1.0, (end - DateTimeOffset.UtcNow - _cleanupReserve).TotalMilliseconds)));
			try
			{
				await _claim(log, network.Token).WaitAsync(network.Token);
			}
			catch (OperationCanceledException) when (ct.IsCancellationRequested)
			{
				throw;
			}
			catch (OperationCanceledException)
			{
				expired = true;
			}
			catch (Exception ex3)
			{
				log("周年活动检查失败，本次跳过（" + ex3.GetType().Name + "）");
			}
			DateTimeOffset quietSince = DateTimeOffset.UtcNow;
			while (true)
			{
				BridgeResponse bridgeResponse2 = await _cleanup(new
				{
					dismiss = true,
					deadlineUnixMs = end.ToUnixTimeMilliseconds()
				}, deadline.Token).WaitAsync(deadline.Token);
				if (Bool(bridgeResponse2.Data, "unsafeToStart"))
				{
					return false;
				}
				if (bridgeResponse2.Ok && !Bool(bridgeResponse2.Data, "expired"))
				{
					if (Bool(bridgeResponse2.Data, "dismissed"))
					{
						log("周年活动领取收尾：已关闭奖励弹层");
					}
					if (Bool(bridgeResponse2.Data, "pending"))
					{
						quietSince = DateTimeOffset.UtcNow;
					}
					else if (DateTimeOffset.UtcNow - quietSince >= TimeSpan.FromSeconds(1.0))
					{
						break;
					}
					await Task.Delay(300, deadline.Token);
					continue;
				}
				break;
			}
		}
		catch (OperationCanceledException) when (ct.IsCancellationRequested)
		{
			throw;
		}
		catch (OperationCanceledException)
		{
			expired = true;
		}
		catch (Exception ex6)
		{
			log("周年活动奖励收尾暂不可用（" + ex6.GetType().Name + "），交由原导航流程处理");
		}
		if (expired)
		{
			log("周年活动领取已超时（含收尾总时限15秒），跳过剩余领取并继续自动化流程");
		}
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
