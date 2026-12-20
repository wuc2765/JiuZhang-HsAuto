using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Automation;

public sealed class ManualPackOpening
{
	private readonly Func<CancellationToken, Task<PackInventory>> _read;

	private readonly Func<PackStack, int, CancellationToken, Task> _submit;

	private readonly TimeSpan _receiptTimeout;

	private readonly TimeSpan _interval;

	public int ConfirmedCount { get; private set; }

	public ManualPackOpening(UnityBridgeClient client, string accountId, int processId)
		: this(async (CancellationToken ct) =>
		{
			BridgeResponse bridgeResponse = await client.SendAsync("openablePacks", new { accountId, processId }, 5000, ct);
			if (!bridgeResponse.Ok)
			{
				throw new InvalidOperationException(bridgeResponse.Error);
			}
			return bridgeResponse.Data.Deserialize<PackInventory>(new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? throw new InvalidDataException("未收到卡包库存。");
		}, async (PackStack stack, int total, CancellationToken ct) =>
		{
			BridgeResponse bridgeResponse = await client.SendAsync("openConfirmedPack", new
			{
				accountId = accountId,
				processId = processId,
				boosterId = stack.Id,
				expectedCount = stack.Count,
				expectedTotal = total,
				batchSize = stack.BatchSize
			}, 6000, ct);
			if (!bridgeResponse.Ok || !bridgeResponse.Data.GetProperty("submitted").GetBoolean() || bridgeResponse.Data.GetProperty("batchSize").GetInt32() != stack.BatchSize)
			{
				throw new InvalidOperationException(bridgeResponse.Error ?? "未确认开包请求，已停止。");
			}
		}, TimeSpan.FromSeconds(15.0), TimeSpan.FromMilliseconds(450.0))
	{
	}

	internal ManualPackOpening(Func<CancellationToken, Task<PackInventory>> read, Func<PackStack, int, CancellationToken, Task> submit, TimeSpan receiptTimeout, TimeSpan interval)
	{
		_read = read;
		_submit = submit;
		_receiptTimeout = receiptTimeout;
		_interval = interval;
	}

	public async Task<int> RunAsync(Func<int, bool> confirm, Action<string> log, CancellationToken ct)
	{
		ConfirmedCount = 0;
		PackInventory original = await _read(ct);
		if (original.Pending)
		{
			throw new InvalidOperationException("上一次开包结果尚未确认，请等待库存刷新。");
		}
		int total = original.Total;
		if (total == 0)
		{
			log("当前账号没有可开启的传统卡包。");
			return 0;
		}
		ct.ThrowIfCancellationRequested();
		if (!confirm(total))
		{
			log("已取消确认，未开启卡包。");
			return 0;
		}
		ct.ThrowIfCancellationRequested();
		PackInventory current = await _read(ct);
		if (current.Pending || !current.Matches(original.Stacks))
		{
			throw new InvalidOperationException("确认期间库存已变化，请重新核对数量。");
		}
		while (ConfirmedCount < total)
		{
			ct.ThrowIfCancellationRequested();
			PackStack stack = current.Stacks[0];
			int size = stack.BatchSize;
			if (size < 1 || size > 40 || size > stack.Count)
			{
				throw new InvalidDataException("开包批次数量无效，已停止。");
			}
			IEnumerable<PackStack> expected = current.Stacks.Skip(1);
			if (stack.Count > size)
			{
				expected = expected.Prepend(stack with
				{
					Count = stack.Count - size
				});
			}
			string value = (string.IsNullOrWhiteSpace(stack.Name) ? $"卡包 {stack.Id}" : stack.Name);
			log($"正在开启「{value}」{size} 包，已完成 {ConfirmedCount}/{total} 包。");
			ct.ThrowIfCancellationRequested();
			await _submit(stack, current.Total, CancellationToken.None);
			using CancellationTokenSource receipt = new CancellationTokenSource(_receiptTimeout);
			try
			{
				PackInventory packInventory;
				while (true)
				{
					await Task.Delay(_interval, receipt.Token);
					packInventory = await _read(receipt.Token);
					if (!packInventory.Pending && packInventory.Matches(expected))
					{
						break;
					}
					if (packInventory.Pending)
					{
						PackStack packStack = packInventory.Stacks.FirstOrDefault();
						if (packStack != null && packStack.Id == stack.Id && packStack.Count < stack.Count && packStack.Count > stack.Count - size && packInventory.Matches(current.Stacks.Skip(1).Prepend(packStack)))
						{
							continue;
						}
					}
					if (!packInventory.Matches(current.Stacks))
					{
						throw new InvalidOperationException("卡包库存发生其他变化，已停止。请重新核对库存。");
					}
				}
				current = packInventory;
				ConfirmedCount += size;
				log($"已确认 {ConfirmedCount}/{total} 包，剩余 {total - ConfirmedCount} 包。");
			}
			catch (OperationCanceledException) when (receipt.IsCancellationRequested)
			{
				throw new TimeoutException($"等待本批 {size} 包库存确认超时，已停止，不会重复提交。");
			}
		}
		log($"开包完成，共开启 {ConfirmedCount} 包。");
		return ConfirmedCount;
	}
}
