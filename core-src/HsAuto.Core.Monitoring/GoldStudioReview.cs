using System;
using System.Collections.Generic;
using System.Text.Json;
using HsAuto.Core.Automation;

namespace HsAuto.Core.Monitoring;

public sealed class GoldStudioReview
{
	private DateTimeOffset? _idleHubSince;

	private DateTimeOffset? _unresponsiveSince;

	private int _timeouts;

	private HearthstoneAccountDetailsSnapshot? _previous;

	private int _consistent;

	public bool ReadOnlyFallback { get; private set; }

	public string Reason { get; set; } = "等待主界面";

	public string MenuState { get; private set; } = "";

	public bool SawIdleHub { get; private set; }

	private static bool Flag(JsonElement data, string key)
	{
		if (data.TryGetProperty(key, out var value))
		{
			return value.ValueKind == JsonValueKind.True;
		}
		return false;
	}

	public static bool AtReviewHub(JsonElement data)
	{
		if (Flag(data, "reviewHub") && data.TryGetProperty("scene", out var value) && value.GetString() == "HUB" && data.TryGetProperty("activeGameplay", out var value2) && value2.ValueKind == JsonValueKind.False && !Flag(data, "startupPending") && !Flag(data, "startScreen") && !Flag(data, "returningStartupPending"))
		{
			return !Flag(data, "setRotationStartupPending");
		}
		return false;
	}

	public bool ObserveMenu(JsonElement data, DateTimeOffset now)
	{
		_unresponsiveSince = null;
		_timeouts = 0;
		string text = (data.TryGetProperty("reviewWait", out var value) ? value.GetString() : null);
		if (!string.IsNullOrEmpty(text))
		{
			Reason = text;
		}
		else if (Flag(data, "returningStartupPending") || Flag(data, "setRotationStartupPending"))
		{
			Reason = "等待回归或毕业引导结束";
		}
		else if (Flag(data, "rewardPending"))
		{
			Reason = "等待奖励队列结束";
		}
		MenuState = $"场景={data.GetProperty("scene")}，界面状态={data.GetProperty("boxState")}，大厅稳定={AtReviewHub(data)}，界面就绪={Flag(data, "ready")}，奖励排队={Flag(data, "rewardPending")}";
		if (!AtReviewHub(data))
		{
			InterruptMenu();
			return false;
		}
		SawIdleHub = true;
		DateTimeOffset valueOrDefault = _idleHubSince.GetValueOrDefault();
		if (!_idleHubSince.HasValue)
		{
			valueOrDefault = now;
			_idleHubSince = valueOrDefault;
		}
		return ReadOnlyFallback = now - _idleHubSince.Value >= TimeSpan.FromSeconds(25.0);
	}

	public void InterruptMenu()
	{
		_idleHubSince = null;
		ReadOnlyFallback = false;
	}

	public void MenuUnavailable(string? error, DateTimeOffset now)
	{
		InterruptMenu();
		if (error != null && error.Contains("timed out", StringComparison.OrdinalIgnoreCase))
		{
			DateTimeOffset valueOrDefault = _unresponsiveSince.GetValueOrDefault();
			if (!_unresponsiveSince.HasValue)
			{
				valueOrDefault = now;
				_unresponsiveSince = valueOrDefault;
			}
			Reason = $"主界面读取连续超时 {++_timeouts} 次";
		}
		else
		{
			_unresponsiveSince = null;
			_timeouts = 0;
			Reason = "主界面状态读取失败";
		}
	}

	public bool SustainedTimeout(DateTimeOffset now)
	{
		if (_timeouts >= 4)
		{
			DateTimeOffset? unresponsiveSince = _unresponsiveSince;
			if (unresponsiveSince.HasValue)
			{
				DateTimeOffset valueOrDefault = unresponsiveSince.GetValueOrDefault();
				return now - valueOrDefault >= TimeSpan.FromSeconds(90.0);
			}
		}
		return false;
	}

	public void InterruptData()
	{
		_previous = null;
		_consistent = 0;
	}

	public bool ObserveData(HearthstoneAccountDetailsSnapshot current)
	{
		Reason = Explain(_previous, current);
		_consistent = (GoldStudioCompletionPolicy.IsStable(_previous, current) ? (_consistent + 1) : (GoldStudioCompletionPolicy.IsComplete(current) ? 1 : 0));
		_previous = current;
		return _consistent >= (ReadOnlyFallback ? 3 : 2);
	}

	public static string Explain(HearthstoneAccountDetailsSnapshot? previous, HearthstoneAccountDetailsSnapshot current)
	{
		if (current.InGame)
		{
			return "仍在对局中";
		}
		if (current.Error.Contains("timed out", StringComparison.OrdinalIgnoreCase))
		{
			return "读取账号数据超时";
		}
		if (!current.LoggedIn)
		{
			return "客户端尚未登录";
		}
		List<string> list = new List<string>();
		if (!current.RewardTracksReady || current.CurrentLevel <= 0)
		{
			list.Add("通行证等级");
		}
		if (!current.GoldAvailable || current.Gold < 0)
		{
			list.Add("金币");
		}
		if (!current.DustAvailable || current.TotalDust < 0)
		{
			list.Add("粉尘");
		}
		if (!current.ArenaTicketsAvailable || current.ArenaTickets < 0)
		{
			list.Add("竞技场门票");
		}
		long? cardPackCount = current.CardPackCount;
		if (!cardPackCount.HasValue || cardPackCount.GetValueOrDefault() < 0)
		{
			list.Add("卡包库存");
		}
		if (!current.UndergroundArenaUnlocked.HasValue)
		{
			list.Add("地下竞技场资格");
		}
		if (!current.StandardRank.Available)
		{
			list.Add("标准段位");
		}
		if (!current.WildRank.Available)
		{
			list.Add("狂野段位");
		}
		if (!current.BattlegroundsRatingAvailable || current.BattlegroundsRating < 0)
		{
			list.Add("战棋积分");
		}
		if (list.Count > 0)
		{
			return "等待" + string.Join("、", list);
		}
		if (!current.Ready)
		{
			return "账号进度尚未就绪";
		}
		if (previous == null || !GoldStudioCompletionPolicy.IsComplete(previous))
		{
			return "已取得完整数据，等待再次确认";
		}
		List<string> list2 = new List<string>();
		if (previous.Gold != current.Gold)
		{
			list2.Add("金币");
		}
		if (previous.TotalDust != current.TotalDust)
		{
			list2.Add("粉尘");
		}
		if (previous.ArenaTickets != current.ArenaTickets)
		{
			list2.Add("竞技场门票");
		}
		if (previous.CardPackCount != current.CardPackCount)
		{
			list2.Add("卡包库存");
		}
		if (previous.UndergroundArenaUnlocked != current.UndergroundArenaUnlocked)
		{
			list2.Add("地下竞技场资格");
		}
		if (previous.CurrentLevel != current.CurrentLevel || previous.TotalExperience != current.TotalExperience)
		{
			list2.Add("通行证进度");
		}
		if (previous.StandardRank != current.StandardRank)
		{
			list2.Add("标准段位");
		}
		if (previous.WildRank != current.WildRank)
		{
			list2.Add("狂野段位");
		}
		if (previous.BattlegroundsRating != current.BattlegroundsRating)
		{
			list2.Add("战棋积分");
		}
		if (list2.Count != 0)
		{
			return string.Join("、", list2) + "仍在变化";
		}
		return "数据一致";
	}
}
