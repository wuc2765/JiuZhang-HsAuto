using System;
using System.IO;
using System.Text;
using System.Text.Json;

namespace HsAuto.Updating;

public static class AutomaticUpdateRetryStateStore
{
	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
	{
		WriteIndented = true
	};

	public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HsAuto", "Updater", "automatic-update-retry.json");

	public static AutomaticUpdateRetryState? TryRead(string? path = null)
	{
		try
		{
			string path2 = ResolvePath(path);
			if (!File.Exists(path2))
			{
				return null;
			}
			AutomaticUpdateRetryState automaticUpdateRetryState = JsonSerializer.Deserialize<AutomaticUpdateRetryState>(File.ReadAllText(path2, Encoding.UTF8), JsonOptions);
			return ((object)automaticUpdateRetryState != null && automaticUpdateRetryState.Attempt >= 1 && (automaticUpdateRetryState.Required || automaticUpdateRetryState.Attempt <= 3) && !string.IsNullOrWhiteSpace(automaticUpdateRetryState.ManifestJson)) ? automaticUpdateRetryState : null;
		}
		catch
		{
			return null;
		}
	}

	public static void Save(AutomaticUpdateRetryState state, string? path = null)
	{
		ArgumentNullException.ThrowIfNull(state, "state");
		string text = ResolvePath(path);
		Directory.CreateDirectory(Path.GetDirectoryName(text));
		string text2 = text + ".tmp";
		File.WriteAllText(text2, JsonSerializer.Serialize(state, JsonOptions), Encoding.UTF8);
		File.Move(text2, text, overwrite: true);
	}

	public static void Clear(string? path = null)
	{
		try
		{
			string path2 = ResolvePath(path);
			if (File.Exists(path2))
			{
				File.Delete(path2);
			}
		}
		catch
		{
		}
	}

	private static string ResolvePath(string? path)
	{
		if (!string.IsNullOrWhiteSpace(path))
		{
			return Path.GetFullPath(path);
		}
		return DefaultPath;
	}
}
