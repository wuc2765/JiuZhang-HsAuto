using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Models;

namespace HsAuto.Core.Automation;

public sealed class BattlegroundsTutorialStartupCoordinator(UnityBridgeClient client)
{
	private int _exitedTutorialId;

	private DateTimeOffset _nextAttempt;

	public async ValueTask<bool> TryHandleAsync(BattlegroundsGameState state, Action<string> log, CancellationToken cancellationToken)
	{
		if (state.Phase == BattlegroundsPhase.GameOver || !state.Tags.TryGetValue("unity.battlegroundsTutorialGameId", out string value) || !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) || id <= 0)
		{
			return false;
		}
		if (DateTimeOffset.UtcNow < _nextAttempt)
		{
			return true;
		}
		_nextAttempt = DateTimeOffset.UtcNow.AddSeconds(1.0);
		BridgeResponse bridgeResponse;
		try
		{
			bridgeResponse = await client.SendAsync("exitBattlegroundsTutorial", new
			{
				expectedTutorialGameId = id
			}, 3000, cancellationToken);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception ex2)
		{
			log("酒馆教程退出暂未完成：" + ex2.Message);
			return true;
		}
		if (bridgeResponse.Ok && bridgeResponse.Data.TryGetProperty("exited", out var value2) && value2.GetBoolean() && _exitedTutorialId != id)
		{
			_exitedTutorialId = id;
			log("已精确确认首次酒馆战棋教程，已提交原生退出请求，等待教程提示结束并返回大厅。");
		}
		else if (!bridgeResponse.Ok)
		{
			log("酒馆教程退出暂未完成：" + bridgeResponse.Error);
		}
		return true;
	}
}
