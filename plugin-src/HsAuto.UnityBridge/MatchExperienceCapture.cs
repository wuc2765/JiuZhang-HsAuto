using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Assets;
using BepInEx.Logging;
using HarmonyLib;
using Hearthstone.Progression;
using PegasusUtil;

namespace HsAuto.UnityBridge;

internal static class MatchExperienceCapture
{
	internal sealed class Receipt
	{
		public long Sequence { get; set; }

		public long CapturedAtUnixMs { get; set; }

		public long ExperienceGained { get; set; }
	}

	private static Harmony _harmony;

	private static ManualLogSource _logger;

	private static Receipt _latest;

	private static string _lastKey = "";

	private static object _latestGame;

	private static readonly FieldInfo XpChangesField = AccessTools.Field(typeof(RewardXpNotificationManager), "m_xpChanges");

	private static long _sequence;

	private static readonly AutoResetEvent ReceiptAvailable = new AutoResetEvent(initialState: false);

	public static Receipt Latest => Volatile.Read(ref _latest);

	public static void Initialize(ManualLogSource logger)
	{
		_logger = logger;
		try
		{
			_harmony = new Harmony("local.hsauto.match-experience");
			_harmony.Patch(AccessTools.Method(typeof(QuestXpRewardHandler), "Initialize"), new HarmonyMethod(typeof(MatchExperienceCapture), "Capture"));
			_harmony.Patch(AccessTools.Method(typeof(RewardXpNotificationManager), "OnRewardTrackXpNotification"), new HarmonyMethod(typeof(MatchExperienceCapture), "BeforeNotification"), new HarmonyMethod(typeof(MatchExperienceCapture), "AfterNotification"));
			_harmony.Patch(AccessTools.Method(typeof(EndGameScreen), "ShowJournalGameOnlyXpGains"), new HarmonyMethod(typeof(MatchExperienceCapture), "CaptureSettledRewards"));
		}
		catch (Exception ex)
		{
			logger.LogWarning("Match XP observer unavailable: " + ex.Message);
		}
	}

	public static void Shutdown()
	{
		_harmony?.UnpatchSelf();
	}

	private static void BeforeNotification(List<RewardTrackXpChange> ___m_xpChanges, out int __state)
	{
		__state = ___m_xpChanges?.Count ?? 0;
	}

	private static void AfterNotification(List<RewardTrackXpChange> ___m_xpChanges, int __state)
	{
		Capture(___m_xpChanges?.Skip(__state).ToList());
	}

	private static void CaptureSettledRewards()
	{
		try
		{
			GameEntity gameEntity = GameState.Get()?.GetGameEntity();
			RewardXpNotificationManager rewardXpNotificationManager = RewardXpNotificationManager.Get();
			if (gameEntity != null && rewardXpNotificationManager != null && gameEntity != _latestGame && XpChangesField?.GetValue(rewardXpNotificationManager) is List<RewardTrackXpChange> list)
			{
				if (list.Any(IsGameExperience))
				{
					Capture(list);
				}
				else
				{
					Publish(gameEntity, 0L);
				}
			}
		}
		catch (Exception ex)
		{
			_logger?.LogWarning("Settled match XP read failed: " + ex.Message);
		}
	}

	private static bool IsGameExperience(RewardTrackXpChange x)
	{
		if (x != null && (x.RewardSourceType == 5 || x.RewardSourceType == 10))
		{
			if (x.RewardTrackType != 1)
			{
				return x.RewardTrackType == 8;
			}
			return true;
		}
		return false;
	}

	public static Receipt ReadAfter(long since)
	{
		DateTimeOffset dateTimeOffset = DateTimeOffset.UtcNow.AddSeconds(12.0);
		while (true)
		{
			Receipt latest = Latest;
			if (latest != null && latest.CapturedAtUnixMs >= since)
			{
				return latest;
			}
			TimeSpan timeSpan = dateTimeOffset - DateTimeOffset.UtcNow;
			if (timeSpan <= TimeSpan.Zero)
			{
				break;
			}
			ReceiptAvailable.WaitOne(timeSpan);
		}
		return null;
	}

	private static void Capture(List<RewardTrackXpChange> xpChanges)
	{
		try
		{
			if (xpChanges == null)
			{
				return;
			}
			RewardTrackXpChange[] array = xpChanges.Where(IsGameExperience).ToArray();
			if (array.Any((RewardTrackXpChange x) => x.RewardTrackType == 1))
			{
				array = array.Where((RewardTrackXpChange x) => x.RewardTrackType == 1).ToArray();
			}
			if (array.Length == 0)
			{
				return;
			}
			string text = string.Join("|", array.Select((RewardTrackXpChange x) => $"{x.RewardTrackType}:{x.RewardSourceType}:{x.PrevLevel}:{x.PrevXp}:{x.CurrLevel}:{x.CurrXp}"));
			GameEntity gameEntity = GameState.Get()?.GetGameEntity();
			if (_lastKey == text && gameEntity == _latestGame)
			{
				return;
			}
			long num = 0L;
			RewardTrackXpChange[] array2 = array;
			foreach (RewardTrackXpChange rewardTrackXpChange in array2)
			{
				if (rewardTrackXpChange.CurrLevel < rewardTrackXpChange.PrevLevel || rewardTrackXpChange.CurrLevel - rewardTrackXpChange.PrevLevel > 500)
				{
					return;
				}
				long num3 = (long)rewardTrackXpChange.CurrXp - (long)rewardTrackXpChange.PrevXp;
				Hearthstone.Progression.RewardTrack rewardTrack = RewardTrackManager.Get()?.GetRewardTrack((Global.RewardTrackType)rewardTrackXpChange.RewardTrackType);
				for (int num4 = rewardTrackXpChange.PrevLevel; num4 < rewardTrackXpChange.CurrLevel; num4++)
				{
					RewardTrackLevelDbfRecord rewardTrackLevelDbfRecord = rewardTrack?.GetRewardTrackLevelRecord(num4);
					if (rewardTrackLevelDbfRecord == null)
					{
						return;
					}
					num3 += rewardTrackLevelDbfRecord.XpNeeded;
				}
				if (num3 < 0)
				{
					return;
				}
				num += num3;
			}
			_lastKey = text;
			Publish(gameEntity, num);
		}
		catch (Exception ex)
		{
			_logger?.LogWarning("Match XP read failed: " + ex.Message);
		}
	}

	private static void Publish(object game, long total)
	{
		_latestGame = game;
		Volatile.Write(ref _latest, new Receipt
		{
			Sequence = ++_sequence,
			CapturedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
			ExperienceGained = total
		});
		ReceiptAvailable.Set();
		_logger?.LogInfo($"本局结算经验：+{total}（普通通行证／学徒，仅对局经验，{DateTimeOffset.Now:O}）");
	}
}
