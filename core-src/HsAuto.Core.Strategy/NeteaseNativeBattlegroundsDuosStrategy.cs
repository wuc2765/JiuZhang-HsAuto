using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Automation;
using HsAuto.Core.Configuration;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public sealed class NeteaseNativeBattlegroundsDuosStrategy : IBattlegroundsStrategy, IInitializableBattlegroundsStrategy, IExclusiveBattlegroundsStrategy, IDirectBattlegroundsStrategy, IDirectBattlegroundsStateRefreshAdvisor, ILatestStateBattlegroundsRefreshAdvisor, IBattlegroundsActionExecutionObserver, IBattlegroundsActionExecutionFailureObserver, IAsyncDisposable, INeteaseSharedAuthenticationPreparation
{
	private readonly NeteaseNativeBattlegroundsStrategy _inner;

	private readonly BattlegroundsDuosCollaboration _collaboration = new BattlegroundsDuosCollaboration();

	private string _lastDuosFingerprint = "";

	private BattlegroundsGameState? _collaborationState;

	private (BattlegroundsGameState State, BotAction Action, DateTimeOffset ExpiresAt)? _pendingPass;

	public string Name => "NeteaseNativeBattlegroundsDuos";

	public event Action<string>? Log;

	public NeteaseNativeBattlegroundsDuosStrategy(string? acceptanceDirectory = null)
	{
		_inner = new NeteaseNativeBattlegroundsStrategy(acceptanceDirectory, duos: true);
		_inner.Log += (string message) =>
		{
			Log?.Invoke(message.Replace("超强AI3.0", "AI3.0 双人"));
		};
	}

	public Task InitializeAsync(BattlegroundsStrategyRuntimeContext context, CancellationToken token)
	{
		return _inner.InitializeAsync(context, token);
	}

	public Task RefreshSharedAuthenticationBeforeMatchAsync(CancellationToken token)
	{
		return _inner.RefreshSharedAuthenticationBeforeMatchAsync(token);
	}

	public Task PauseActionSubmissionAsync(CancellationToken token)
	{
		return _inner.PauseActionSubmissionAsync(token);
	}

	public async Task<DirectBattlegroundsStateRefreshProbe> ProbeStateRefreshAsync(BattlegroundsGameState state, CancellationToken token)
	{
		(BattlegroundsGameState, BotAction, DateTimeOffset)? pendingPass = _pendingPass;
		if (pendingPass.HasValue)
		{
			return new DirectBattlegroundsStateRefreshProbe(RecommendationChanged: true, "duos-pending-pass");
		}
		DirectBattlegroundsStateRefreshProbe directBattlegroundsStateRefreshProbe = await _inner.ProbeStateRefreshAsync(state, token).ConfigureAwait(continueOnCapturedContext: false);
		try
		{
			BattlegroundsGameState battlegroundsGameState = _inner.ReadNativeCollaborationState();
			BattlegroundsDuosState duos = battlegroundsGameState.Duos;
			string text = (((object)duos == null) ? "" : ($"{battlegroundsGameState.MatchId}:{battlegroundsGameState.Turn}:{duos.OptionsPacketId}:{duos.TeammateHandCount}:" + string.Join(',', from c in duos.Board.Concat(duos.Hand)
				select c.EntityId + c.CardId)));
			bool flag = text != _lastDuosFingerprint;
			_lastDuosFingerprint = text;
			return new DirectBattlegroundsStateRefreshProbe(directBattlegroundsStateRefreshProbe.RecommendationChanged | flag, directBattlegroundsStateRefreshProbe.Fingerprint + ":" + text);
		}
		catch (NeteaseSnapshotRefreshRequiredException)
		{
			return directBattlegroundsStateRefreshProbe;
		}
	}

	public async Task<IReadOnlyList<BotAction>> DecideAsync(BattlegroundsGameState state, BotSettings settings, CancellationToken token)
	{
		(BattlegroundsGameState, BotAction, DateTimeOffset)? pendingPass = _pendingPass;
		if (pendingPass.HasValue)
		{
			(BattlegroundsGameState, BotAction, DateTimeOffset) valueOrDefault = pendingPass.GetValueOrDefault();
			bool flag = DateTimeOffset.UtcNow < valueOrDefault.Item3 && state.Turn == valueOrDefault.Item1.Turn;
			if (flag)
			{
				BattlegroundsPhase phase = state.Phase;
				bool flag2 = ((phase == BattlegroundsPhase.Combat || phase == BattlegroundsPhase.GameOver) ? true : false);
				flag = !flag2;
			}
			bool flag3 = flag;
			try
			{
				(BattlegroundsGameState, NeteaseBattlegroundsPowerSnapshot) tuple = (flag3 ? _inner.ReadNativeCollaborationSnapshot() : default((BattlegroundsGameState, NeteaseBattlegroundsPowerSnapshot)));
				if (flag3 && BattlegroundsDuosPassConfirmation.IsConfirmed(valueOrDefault.Item1, valueOrDefault.Item2, tuple.Item1, tuple.Item2))
				{
					_pendingPass = null;
					_collaboration.Succeeded(valueOrDefault.Item2);
					_inner.RecordCollaboration("bg-collaboration-executed", valueOrDefault.Item1, valueOrDefault.Item2, "传牌已由后续原生手牌与 Power.log 确认");
					_inner.InvalidateAfterCollaboration(valueOrDefault.Item1, valueOrDefault.Item2, succeeded: true);
					Log?.Invoke("双人传牌迟到确认成功：entityId=" + valueOrDefault.Item2.SourceEntityId);
					return new _003C_003Ez__ReadOnlySingleElementList<BotAction>(new BotAction
					{
						Type = BotActionType.Wait,
						Reason = "传牌已确认，重新读取局面"
					});
				}
			}
			catch (NeteaseSnapshotRefreshRequiredException)
			{
			}
			if (flag3)
			{
				return new _003C_003Ez__ReadOnlySingleElementList<BotAction>(new BotAction
				{
					Type = BotActionType.Wait,
					Reason = "等待已提交传牌的原生确认"
				});
			}
			_pendingPass = null;
			_collaboration.Failed(valueOrDefault.Item2);
			_inner.RecordCollaboration("bg-collaboration-failed", valueOrDefault.Item1, valueOrDefault.Item2, "传牌迟到确认超时或回合已变化");
		}
		if (state.Phase == BattlegroundsPhase.Recruit)
		{
			try
			{
				BattlegroundsGameState battlegroundsGameState = _inner.ReadNativeCollaborationState();
				if (battlegroundsGameState.Turn == state.Turn)
				{
					BotAction botAction = _collaboration.Decide(battlegroundsGameState, settings);
					if ((object)botAction != null)
					{
						_collaborationState = battlegroundsGameState;
						_inner.RecordCollaboration("bg-collaboration-decided", battlegroundsGameState, botAction);
						return new _003C_003Ez__ReadOnlySingleElementList<BotAction>(botAction);
					}
				}
			}
			catch (NeteaseSnapshotRefreshRequiredException)
			{
			}
		}
		return await _inner.DecideAsync(state, settings, token).ConfigureAwait(continueOnCapturedContext: false);
	}

	public void OnActionExecutionSucceeded(BattlegroundsGameState state, BotAction action)
	{
		_collaboration.Succeeded(action);
		if (action.Parameters.ContainsKey("hsauto.duosCollaboration"))
		{
			_inner.RecordCollaboration("bg-collaboration-executed", _collaborationState ?? state, action);
			_inner.InvalidateAfterCollaboration(_collaborationState, action, succeeded: true);
			_collaborationState = null;
		}
		else
		{
			_inner.OnActionExecutionSucceeded(state, action);
		}
	}

	public void OnActionExecutionFailed(BattlegroundsGameState state, BotAction action, string reason)
	{
		if (action.Type == BotActionType.PassToTeammate && action.Parameters.ContainsKey("hsauto.duosCollaboration"))
		{
			BattlegroundsGameState collaborationState = _collaborationState;
			if ((object)collaborationState != null && reason == "传牌提交后未确认手牌离开，等待新局面")
			{
				_pendingPass = (collaborationState, action, DateTimeOffset.UtcNow.AddSeconds(5.0));
				_inner.RecordCollaboration("bg-collaboration-confirmation-pending", collaborationState, action, reason);
				_inner.InvalidateAfterCollaboration(collaborationState, action, succeeded: false);
				_collaborationState = null;
				return;
			}
		}
		_collaboration.Failed(action);
		if (action.Parameters.ContainsKey("hsauto.duosCollaboration"))
		{
			_inner.RecordCollaboration("bg-collaboration-failed", _collaborationState ?? state, action, reason);
			_inner.InvalidateAfterCollaboration(_collaborationState, action, succeeded: false);
			_collaborationState = null;
		}
		else
		{
			_inner.OnActionExecutionFailed(state, action, reason);
		}
	}

	public ValueTask DisposeAsync()
	{
		return _inner.DisposeAsync();
	}
}
