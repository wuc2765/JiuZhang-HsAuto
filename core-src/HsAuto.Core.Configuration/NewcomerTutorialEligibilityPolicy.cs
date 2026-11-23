using System.Globalization;
using System.Text.Json;

namespace HsAuto.Core.Configuration;

public static class NewcomerTutorialEligibilityPolicy
{
	public static NewcomerTutorialEligibility Evaluate(bool responseOk, JsonElement data)
	{
		if (!responseOk || data.ValueKind != JsonValueKind.Object)
		{
			return NewcomerTutorialEligibility.Pending("UnityBridge 尚未返回新手状态");
		}
		if (!ReadBool(data, "loggedIn"))
		{
			return NewcomerTutorialEligibility.Pending("等待账号登录状态");
		}
		if (!ReadBool(data, "rewardTracksReady"))
		{
			return NewcomerTutorialEligibility.Pending("等待通行证状态加载");
		}
		if (ReadInt(data, "apprenticeTrackCount") > 0 && (!ReadBool(data, "apprenticeComplete") || !ReadBool(data, "apprenticeRewardsClaimed")))
		{
			return NewcomerTutorialEligibility.Resolved(required: true, "学徒通行证尚未完成或奖励尚未领完");
		}
		if (!ReadBool(data, "supported"))
		{
			return NewcomerTutorialEligibility.Pending("等待新手任务组件加载");
		}
		if (!ReadBool(data, "questsReady"))
		{
			return NewcomerTutorialEligibility.Pending("等待任务状态加载");
		}
		if (!ReadBool(data, "normalPassUnlocked"))
		{
			return NewcomerTutorialEligibility.Pending("等待普通通行证和新手前置任务解锁");
		}
		int num = ReadFirstIncompletePrerequisiteQuestId(data);
		if (num <= 0)
		{
			return NewcomerTutorialEligibility.Resolved(required: false, "学徒通行证和新手前置任务均已完成");
		}
		return NewcomerTutorialEligibility.Resolved(required: true, $"新手前置任务 {num} 尚未完成");
	}

	private static int ReadFirstIncompletePrerequisiteQuestId(JsonElement data)
	{
		if (!data.TryGetProperty("prerequisiteQuests", out var value) || value.ValueKind != JsonValueKind.Array)
		{
			return 0;
		}
		foreach (JsonElement item in value.EnumerateArray())
		{
			int num = ReadInt(item, "QuestId");
			int num2 = ReadInt(item, "Progress");
			int num3 = ReadInt(item, "Quota");
			if (num > 0 && (num3 <= 0 || num2 < num3))
			{
				return num;
			}
		}
		return 0;
	}

	private static bool ReadBool(JsonElement data, string property)
	{
		if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty(property, out var value))
		{
			return value.ValueKind == JsonValueKind.True;
		}
		return false;
	}

	private static int ReadInt(JsonElement data, string property)
	{
		if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(property, out var value))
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
}
