using System.Collections.Generic;
using HsAuto.Core.Models;

namespace HsAuto.Core.Automation;

public static class MatchStartDataReadiness
{
	public static string? GetBlockingReason(HearthstoneAccountDetailsSnapshot snapshot, ConstructedFormat? format, bool requireRank, bool requireGold)
	{
		if (snapshot.InGame)
		{
			return "等待当前对局结束后读取匹配前数据";
		}
		if (!snapshot.LoggedIn)
		{
			return "等待登录状态或账号数据读取恢复";
		}
		List<string> list = new List<string>();
		if (requireRank && !GetRank(snapshot, format).Available)
		{
			list.Add(((format == ConstructedFormat.Standard) ? "标准" : "狂野") + "段位数据");
		}
		if (requireGold && !snapshot.GoldAvailable)
		{
			list.Add("金币余额");
		}
		if (list.Count != 0)
		{
			return "等待" + string.Join("、", list) + "就绪";
		}
		return null;
	}

	public static HearthstoneConstructedRankSnapshot GetRank(HearthstoneAccountDetailsSnapshot snapshot, ConstructedFormat? format)
	{
		return format switch
		{
			ConstructedFormat.Standard => snapshot.StandardRank, 
			ConstructedFormat.Wild => snapshot.WildRank, 
			_ => HearthstoneConstructedRankSnapshot.Unavailable(""), 
		};
	}

	public static string Describe(HearthstoneAccountDetailsSnapshot snapshot, ConstructedFormat? format)
	{
		HearthstoneConstructedRankSnapshot rank = GetRank(snapshot, format);
		return $"loggedIn={snapshot.LoggedIn}, ready={snapshot.Ready}, rankAvailable={rank.Available}, goldAvailable={snapshot.GoldAvailable}, rewardTracksReady={snapshot.RewardTracksReady}; 账号原因={Compact(snapshot.Error)}; 段位原因={Compact(rank.Error)}; 金币原因={Compact(snapshot.GoldError)}";
	}

	public static string Compact(string? value)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			return "无";
		}
		string text = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
		if (text.Length > 400)
		{
			return text.Substring(0, 400);
		}
		return text;
	}
}
