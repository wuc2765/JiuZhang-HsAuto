using System;
using System.IO;
using System.Text.Json;
using HsAuto.Core.Configuration;
using HsAuto.Core.Maintenance;

namespace HsAuto.App;

internal static class ClientUiPreference
{
	private sealed record Preference(bool UseLegacyUi);

	private static string FilePath => ApplicationStoragePaths.GetPackageDataPath("client-ui.json");

	public static bool UseLegacyUi { get; private set; } = Load();

	private static bool Load()
	{
		try
		{
			return File.Exists(FilePath) && (JsonSerializer.Deserialize<Preference>(File.ReadAllText(FilePath))?.UseLegacyUi ?? false);
		}
		catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException || ex is JsonException) ? true : false)
		{
			return false;
		}
	}

	public static void Save(bool useLegacyUi)
	{
		UseLegacyUi = useLegacyUi;
		AtomicSettingsFile.Write(FilePath, JsonSerializer.Serialize(new Preference(useLegacyUi)));
	}
}
