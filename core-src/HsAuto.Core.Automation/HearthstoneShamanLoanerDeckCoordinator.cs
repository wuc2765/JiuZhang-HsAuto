using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Automation;

public sealed class HearthstoneShamanLoanerDeckCoordinator
{
	private readonly UnityBridgeClient _client;

	private readonly TimeSpan _pollInterval;

	private readonly TimeSpan _confirmationTimeout;

	public event Action<string>? Log;

	public HearthstoneShamanLoanerDeckCoordinator(UnityBridgeClient client, TimeSpan? pollInterval = null, TimeSpan? confirmationTimeout = null)
	{
		_client = client;
		_pollInterval = pollInterval ?? TimeSpan.FromSeconds(2.0);
		_confirmationTimeout = confirmationTimeout ?? TimeSpan.FromSeconds(60.0);
	}

	public async Task<ShamanLoanerDeckPreparation> EnsureClaimedAsync(CancellationToken cancellationToken, string? preferredDeckName = null)
	{
		BridgeResponse statusResponse;
		try
		{
			statusResponse = await ReadStatusAsync(cancellationToken);
		}
		catch (Exception ex) when (!(ex is OperationCanceledException) && !(ex is DuplicateClientLoginException))
		{
			return ShamanLoanerDeckPreparation.Blocked("备阵套牌状态读取失败：" + ex.Message);
		}
		if (!statusResponse.Ok)
		{
			return ShamanLoanerDeckPreparation.Blocked(statusResponse.Error ?? "备阵套牌状态不可用");
		}
		if (!ReadBool(statusResponse.Data, "supported") || !ReadBool(statusResponse.Data, "ready"))
		{
			int num = ReadInt(statusResponse.Data, "statusValue");
			bool flag = ((num == 1 || num == 4) ? true : false);
			return flag ? ShamanLoanerDeckPreparation.Blocked("等待可领取的备阵套牌列表加载") : ShamanLoanerDeckPreparation.NotDetected(ReadString(statusResponse.Data, "reason"));
		}
		bool flag2 = ReadBool(statusResponse.Data, "alreadyClaimed");
		int num2 = ReadInt(statusResponse.Data, "claimedTemplateId");
		if (flag2)
		{
			return (num2 <= 0) ? ShamanLoanerDeckPreparation.NotDetected("账号已领取备阵套牌，当前收藏中未找到该套牌") : (await BuildConfirmedResultAsync(statusResponse.Data, claimSubmitted: false, accountReconfigurationRequired: false, "", cancellationToken));
		}
		bool flag3 = ReadBool(statusResponse.Data, "canClaimNow");
		bool claimPending = ReadBool(statusResponse.Data, "claimPending");
		if (!flag3 && !claimPending)
		{
			return ShamanLoanerDeckPreparation.NotDetected(ReadString(statusResponse.Data, "reason"));
		}
		JsonElement data = ((TryGetProperty(statusResponse.Data, "candidates", out var value) && value.ValueKind == JsonValueKind.Array) ? value.EnumerateArray().ToArray() : Array.Empty<JsonElement>()).FirstOrDefault((JsonElement deck) =>
		{
			bool result = ((!claimPending || ReadInt(statusResponse.Data, "pendingTemplateId") <= 0) ? ((!string.IsNullOrWhiteSpace(preferredDeckName)) ? string.Equals(ReadString(deck, "name"), preferredDeckName.Trim(), StringComparison.Ordinal) : (ReadInt(deck, "classId") == 8)) : (ReadInt(deck, "templateId") == ReadInt(statusResponse.Data, "pendingTemplateId")));
			return result;
		});
		int templateId = (claimPending ? ReadInt(statusResponse.Data, "pendingTemplateId") : ReadInt(data, "templateId"));
		string offeredDeckName = ReadString(data, "name");
		if (templateId <= 0 && string.IsNullOrWhiteSpace(preferredDeckName))
		{
			templateId = ReadInt(statusResponse.Data, "shamanTemplateId");
			offeredDeckName = ReadString(statusResponse.Data, "shamanDeckName");
		}
		if (templateId <= 0)
		{
			return ShamanLoanerDeckPreparation.Blocked("当前可领取列表没有" + (preferredDeckName ?? "备阵萨满祭司") + "，请在运行设置选择可领取套牌");
		}
		bool claimSubmitted = false;
		if (flag3 && !claimPending)
		{
			BridgeResponse bridgeResponse = await _client.SendAsync("claimLoanerDeck", new { templateId }, 15000, cancellationToken);
			if (!bridgeResponse.Ok)
			{
				return ShamanLoanerDeckPreparation.Blocked(bridgeResponse.Error ?? "备阵套牌领取请求未被接受");
			}
			claimSubmitted = ReadBool(bridgeResponse.Data, "requestSubmitted");
			Log?.Invoke(claimSubmitted ? ("已通过炉石内部接口选择系统赠送的" + offeredDeckName + "，等待服务器确认。") : "备阵套牌领取请求已在处理中，等待服务器确认。");
		}
		DateTimeOffset deadline = DateTimeOffset.Now + _confirmationTimeout;
		while (DateTimeOffset.Now < deadline)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (_pollInterval > TimeSpan.Zero)
			{
				await Task.Delay(_pollInterval, cancellationToken);
			}
			statusResponse = await ReadStatusAsync(cancellationToken);
			if (statusResponse.Ok && ReadBool(statusResponse.Data, "alreadyClaimed") && ReadInt(statusResponse.Data, "claimedTemplateId") == templateId)
			{
				return await BuildConfirmedResultAsync(statusResponse.Data, claimSubmitted, accountReconfigurationRequired: true, offeredDeckName, cancellationToken);
			}
		}
		return ShamanLoanerDeckPreparation.Blocked("服务器尚未确认所选备阵套牌及收藏数据，暂不开始匹配");
	}

	private Task<BridgeResponse> ReadStatusAsync(CancellationToken cancellationToken)
	{
		return _client.SendAsync("newcomerLoanerDeckStatus", new { }, 10000, cancellationToken);
	}

	private async Task<ShamanLoanerDeckPreparation> BuildConfirmedResultAsync(JsonElement status, bool claimSubmitted, bool accountReconfigurationRequired, string offeredDeckName, CancellationToken cancellationToken)
	{
		if (!(await DrainRewardPopupsAsync(cancellationToken)))
		{
			return ShamanLoanerDeckPreparation.Blocked("备阵套牌已领取，等待奖励弹窗关闭");
		}
		if (ReadLong(status, "claimedDeckId") <= 0)
		{
			BridgeResponse bridgeResponse = await ReadStatusAsync(cancellationToken);
			if (!bridgeResponse.Ok)
			{
				return ShamanLoanerDeckPreparation.Blocked(bridgeResponse.Error ?? "等待领取后收藏数据刷新");
			}
			status = bridgeResponse.Data;
			if (ReadLong(status, "claimedDeckId") <= 0)
			{
				if (!accountReconfigurationRequired || string.IsNullOrWhiteSpace(offeredDeckName))
				{
					return ShamanLoanerDeckPreparation.NotDetected("已领取的备阵套牌当前不在收藏中");
				}
				Log?.Invoke("服务器已确认领取" + offeredDeckName + "，已保留该套牌选择；继续关闭主界面奖励并等待收藏刷新。");
			}
		}
		string deckName = ReadString(status, "claimedDeckName");
		if (string.IsNullOrWhiteSpace(deckName) && !string.IsNullOrWhiteSpace(offeredDeckName))
		{
			deckName = offeredDeckName;
		}
		if (string.IsNullOrWhiteSpace(deckName))
		{
			return ShamanLoanerDeckPreparation.Blocked("备阵套牌已领取，但套牌名称尚未进入收藏数据");
		}
		if (claimSubmitted)
		{
			BridgeResponse bridgeResponse2 = await _client.SendAsync("returnNewcomerToMainMenu", new { }, 10000, cancellationToken);
			if (!bridgeResponse2.Ok)
			{
				return ShamanLoanerDeckPreparation.Blocked(bridgeResponse2.Error ?? "领取成功，等待刷新卡组列表");
			}
			if (ReadBool(bridgeResponse2.Data, "returned"))
			{
				Log?.Invoke("备阵套牌已领取，已返回主界面；进入传统模式时将重新加载正式卡组列表。");
			}
		}
		return new ShamanLoanerDeckPreparation(OfferDetected: true, Ready: true, Claimed: true, claimSubmitted, accountReconfigurationRequired, deckName.Trim(), "");
	}

	private async Task<bool> DrainRewardPopupsAsync(CancellationToken cancellationToken)
	{
		int stableEmptyChecks = 0;
		for (int attempt = 0; attempt < 24; attempt++)
		{
			if (stableEmptyChecks >= 3)
			{
				break;
			}
			BridgeResponse bridgeResponse = await _client.SendAsync("dismissRewardPopup", new
			{
				includeEndOfGameXp = false
			}, 8000, cancellationToken);
			if (!bridgeResponse.Ok)
			{
				return false;
			}
			if (ReadBool(bridgeResponse.Data, "visible") || ReadBool(bridgeResponse.Data, "dismissed"))
			{
				stableEmptyChecks = 0;
				Log?.Invoke("已关闭备阵套牌奖励弹窗：" + ReadString(bridgeResponse.Data, "kind"));
			}
			else
			{
				stableEmptyChecks++;
			}
			if (stableEmptyChecks < 3 && _pollInterval > TimeSpan.Zero)
			{
				await Task.Delay(TimeSpan.FromSeconds(1.0), cancellationToken);
			}
		}
		return stableEmptyChecks >= 3;
	}

	private static long ReadLong(JsonElement data, string property)
	{
		if (!TryGetProperty(data, property, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var value2))
		{
			return 0L;
		}
		return value2;
	}

	private static bool TryGetProperty(JsonElement data, string property, out JsonElement value)
	{
		if (data.ValueKind == JsonValueKind.Object)
		{
			if (data.TryGetProperty(property, out value))
			{
				return true;
			}
			foreach (JsonProperty item in data.EnumerateObject())
			{
				if (string.Equals(item.Name, property, StringComparison.OrdinalIgnoreCase))
				{
					value = item.Value;
					return true;
				}
			}
		}
		value = default;
		return false;
	}

	private static bool ReadBool(JsonElement data, string property)
	{
		if (TryGetProperty(data, property, out var value))
		{
			return value.ValueKind == JsonValueKind.True;
		}
		return false;
	}

	private static int ReadInt(JsonElement data, string property)
	{
		if (!TryGetProperty(data, property, out var value))
		{
			return 0;
		}
		switch (value.ValueKind)
		{
		case JsonValueKind.Number:
		{
			if (value.TryGetInt32(out var value2))
			{
				return value2;
			}
			break;
		}
		case JsonValueKind.String:
		{
			if (int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
			{
				return result;
			}
			break;
		}
		}
		return 0;
	}

	private static string ReadString(JsonElement data, string property)
	{
		if (!TryGetProperty(data, property, out var value))
		{
			return "";
		}
		if (value.ValueKind != JsonValueKind.String)
		{
			return value.ToString();
		}
		return value.GetString() ?? "";
	}
}
