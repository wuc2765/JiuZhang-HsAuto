using System;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace HsAuto.Core.Maintenance;

public sealed record HearthstoneUpdateState(string InstallDirectory, string LocalVersion, string TargetVersion, bool DownloadComplete, bool PatchApplied, bool Playable, double Progress)
{
	public bool NeedsUpdate => CompareBuilds(LocalVersion, TargetVersion) < 0;

	public bool IsReady
	{
		get
		{
			if (CompareBuilds(LocalVersion, TargetVersion) >= 0 && DownloadComplete && PatchApplied)
			{
				return Playable;
			}
			return false;
		}
	}

	public static int CompareBuilds(string local, string target)
	{
		int[] array = ParseBuild(local);
		int[] array2 = ParseBuild(target);
		for (int i = 0; i < array.Length; i++)
		{
			int num = array[i].CompareTo(array2[i]);
			if (num != 0)
			{
				return num;
			}
		}
		return 0;
	}

	private static int[] ParseBuild(string version)
	{
		string[] array = version.Split('.');
		int num = array.Length;
		bool flag = ((num < 4 || num > 5) ? true : false);
		if (flag || array.Any((string p) => !int.TryParse(p, out var result) || result < 0))
		{
			throw new InvalidDataException("暴雪返回了无法识别的炉石版本，暂不执行更新。");
		}
		return array.Select(int.Parse).Concat(Enumerable.Repeat(0, 5 - array.Length)).ToArray();
	}

	public static HearthstoneUpdateState Parse(JsonElement game, string root, string region)
	{
		string text = game.GetProperty("install_dir").GetString() ?? "";
		bool flag = !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(text)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), StringComparison.OrdinalIgnoreCase) || !game.GetProperty("installed").GetBoolean();
		string text2;
		if (!flag)
		{
			text2 = game.GetProperty("product").GetString();
			bool flag2 = ((text2 == "hsb" || text2 == "hs") ? true : false);
			flag = !flag2;
		}
		if (flag)
		{
			throw new InvalidDataException("暴雪登记的炉石安装路径或产品不匹配，已停止更新。");
		}
		JsonElement property = game.GetProperty("regional_version_info");
		string text3 = region.ToLowerInvariant();
		text2 = ((!(text3 == "asia") && !(text3 == "ap")) ? text3 : "kr");
		string propertyName = text2;
		if (!property.TryGetProperty(propertyName, out var value))
		{
			throw new InvalidDataException("暴雪未返回当前账号地区的炉石目标版本。");
		}
		HearthstoneUpdateState hearthstoneUpdateState = new HearthstoneUpdateState(text, game.GetProperty("local_version").GetString() ?? "", value.GetProperty("display_version").GetString() ?? "", game.GetProperty("download_complete").GetBoolean(), game.GetProperty("patch_application_complete").GetBoolean(), value.GetProperty("playable").GetBoolean(), game.TryGetProperty("update_progress", out var value2) ? value2.GetDouble() : 0.0);
		CompareBuilds(hearthstoneUpdateState.LocalVersion, hearthstoneUpdateState.TargetVersion);
		return hearthstoneUpdateState;
	}
}
