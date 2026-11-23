using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Automation;

public sealed class ApprenticeGraduationCoordinator
{
	public const string RestartStatus = "学徒跳过完成请求重启";

	private readonly Func<CancellationToken, Task<BridgeResponse>> _send;

	private bool _submitted;

	public ApprenticeGraduationCoordinator(UnityBridgeClient client)
		: this((CancellationToken ct) => client.SendAsync("skipCompletedApprentice", new { }, 12000, ct))
	{
	}

	internal ApprenticeGraduationCoordinator(Func<CancellationToken, Task<BridgeResponse>> send)
	{
		_send = send;
	}

	public async Task<ApprenticeGraduationResult> CheckAsync(Action<string> log, CancellationToken ct)
	{
		BridgeResponse bridgeResponse = await _send(ct);
		JsonElement data = bridgeResponse.Data;
		if (!bridgeResponse.Ok || data.ValueKind != JsonValueKind.Object)
		{
			return Pending("等待学徒完成状态读取恢复");
		}
		string text = (data.TryGetProperty("reason", out var value) ? (value.GetString() ?? "") : "等待学徒状态");
		if (Bool(data, "ready") && Bool(data, "restartRequired") && Bool(data, "skipServerConfirmed"))
		{
			if (_submitted)
			{
				log("服务器已确认跳过学徒及前置任务，立即重启本账号，重新进入登录奖励和回归流程。");
			}
			_submitted = false;
			return ApprenticeGraduationResult.Pending("学徒跳过完成请求重启：" + text) with
			{
				RestartRequired = true
			};
		}
		if (Bool(data, "ready") && Bool(data, "activeGameplay"))
		{
			return new ApprenticeGraduationResult(Completed: false, Bool(data, "initialTutorial"), text)
			{
				ActiveGameplay = true
			};
		}
		if (!Bool(data, "ready") || Bool(data, "unsafeToStart"))
		{
			return Pending(text) with
			{
				WaitingForGameExit = Bool(data, "waitingForGameExit")
			};
		}
		if (Bool(data, "submitted"))
		{
			_submitted = true;
			log("已通过内部方法跳过学徒阶段：RankMgr.RequestSkipApprentice，等待服务器确认。");
		}
		if (Bool(data, "waiting"))
		{
			return Pending(text);
		}
		if (Bool(data, "completed"))
		{
			if (!Bool(data, "normalModeReady"))
			{
				return Pending(text);
			}
			if (_submitted)
			{
				log("服务器已确认跳过学徒阶段，继续账号原脚本模式。");
			}
			_submitted = false;
			return new ApprenticeGraduationResult(Completed: true, ContinueTutorial: false, text);
		}
		if (!Bool(data, "trackReady") || Bool(data, "eligible"))
		{
			return Pending(text);
		}
		if (data.TryGetProperty("level", out var value2) && value2.TryGetInt32(out var value3) && value3 >= 25 && Bool(data, "rewardsClaimed"))
		{
			return Pending(text);
		}
		return new ApprenticeGraduationResult(Completed: false, ContinueTutorial: true, text);
		ApprenticeGraduationResult Pending(string reason)
		{
			return ApprenticeGraduationResult.Pending(reason) with
			{
				SkipRequestPending = _submitted
			};
		}
	}

	private static bool Bool(JsonElement data, string name)
	{
		if (data.TryGetProperty(name, out var value))
		{
			return value.ValueKind == JsonValueKind.True;
		}
		return false;
	}
}
