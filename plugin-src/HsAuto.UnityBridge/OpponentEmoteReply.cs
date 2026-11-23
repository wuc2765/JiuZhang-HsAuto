using System;
using BepInEx.Logging;
using HarmonyLib;
using HsAuto.Runtime;
using UnityEngine;

namespace HsAuto.UnityBridge;

internal static class OpponentEmoteReply
{
	private static Harmony _harmony;

	private static bool _enabled;

	private static float _lastAuthorizedAt;

	private static readonly OpponentEmoteReplyBudget Budget = new OpponentEmoteReplyBudget();

	private static object _pendingMatch;

	private static float _dueAt = -1f;

	private static EmoteType _replyType = EmoteType.THANKS;

	private static float _minimumSeconds = 1.1f;

	private static float _maximumSeconds = 2.6f;

	internal static void Initialize(ManualLogSource logger)
	{
		try
		{
			_harmony = new Harmony("local.hsauto.unitybridge.emote-reply");
			_harmony.Patch(AccessTools.Method(typeof(Network), "GetUserUI"), null, new HarmonyMethod(typeof(OpponentEmoteReply), "Received"));
		}
		catch (Exception ex)
		{
			logger.LogWarning("自动回复表情初始化失败：" + ex.GetType().Name);
		}
	}

	internal static void Configure(bool enabled, string replyType = "THANKS", double minimumSeconds = 1.1, double maximumSeconds = 2.6)
	{
		if (!Enum.TryParse<EmoteType>(OpponentEmoteReplyPolicy.NormalizeType(replyType), out var result))
		{
			result = EmoteType.THANKS;
		}
		float num = (float)OpponentEmoteReplyPolicy.NormalizeSeconds(minimumSeconds, 1.1);
		float num2 = (float)OpponentEmoteReplyPolicy.NormalizeMaximum(minimumSeconds, maximumSeconds);
		if (!enabled || _enabled != enabled || result != _replyType || num != _minimumSeconds || num2 != _maximumSeconds)
		{
			_dueAt = -1f;
			_pendingMatch = null;
		}
		_enabled = enabled;
		_replyType = result;
		_minimumSeconds = num;
		_maximumSeconds = num2;
	}

	internal static void AuthorizedActivity()
	{
		_lastAuthorizedAt = Time.realtimeSinceStartup;
	}

	internal static object Status()
	{
		return new
		{
			enabled = _enabled,
			replyType = _replyType.ToString(),
			minimumSeconds = _minimumSeconds,
			maximumSeconds = _maximumSeconds,
			limit = Budget.Limit,
			sent = Budget.Sent,
			pending = (_dueAt >= 0f)
		};
	}

	private static void Received(Network.UserUI __result)
	{
		if (!_enabled || __result?.emoteInfo == null || __result.fromTeammate || Time.realtimeSinceStartup - _lastAuthorizedAt > 20f)
		{
			return;
		}
		try
		{
			GameState gameState = GameState.Get();
			GameMgr gameMgr = GameMgr.Get();
			if (gameState == null || gameMgr == null || gameState.IsGameOver() || gameMgr.IsSpectator() || gameState.GetOpposingSidePlayer()?.GetPlayerId() != __result.playerId || gameState.GetFriendlySidePlayer()?.GetHeroCard()?.GetEmoteEntry(_replyType) == null || EmoteHandler.Get() == null)
			{
				return;
			}
			GameEntity gameEntity = gameState.GetGameEntity();
			if (gameEntity != null)
			{
				if (Budget.ResetForMatch(gameEntity, UnityEngine.Random.Range(2, 6)))
				{
					_dueAt = -1f;
				}
				if (Budget.Sent < Budget.Limit && _dueAt < 0f)
				{
					_pendingMatch = gameEntity;
					_dueAt = Time.realtimeSinceStartup + UnityEngine.Random.Range(_minimumSeconds, _maximumSeconds);
				}
			}
		}
		catch
		{
		}
	}

	internal static void Tick()
	{
		if (_dueAt < 0f || Time.realtimeSinceStartup < _dueAt)
		{
			return;
		}
		_dueAt = -1f;
		if (!_enabled || Budget.Sent >= Budget.Limit || Time.realtimeSinceStartup - _lastAuthorizedAt > 20f)
		{
			return;
		}
		try
		{
			GameState gameState = GameState.Get();
			EmoteHandler emoteHandler = EmoteHandler.Get();
			if (gameState == null || _pendingMatch != gameState.GetGameEntity() || gameState.IsGameOver())
			{
				return;
			}
			GameMgr gameMgr = GameMgr.Get();
			if (gameMgr != null && !gameMgr.IsSpectator() && !(emoteHandler == null) && !emoteHandler.EmoteSpamBlocked())
			{
				Card card = gameState.GetFriendlySidePlayer()?.GetHeroCard();
				if (card?.GetEmoteEntry(_replyType) != null && Network.Get() != null && Budget.TryConsume(gameState.GetGameEntity()))
				{
					emoteHandler.ResetTimeSinceLastEmote();
					Network.Get().SendEmote(_replyType);
					card.PlayEmote(_replyType, gameState.GetGameEntity().GetEmoteDirectionOverride(_replyType));
				}
			}
		}
		catch
		{
		}
	}

	internal static void Shutdown()
	{
		Configure(enabled: false);
		_harmony?.UnpatchSelf();
	}
}
