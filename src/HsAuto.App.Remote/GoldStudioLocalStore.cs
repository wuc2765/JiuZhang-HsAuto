using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace HsAuto.App.Remote;

internal static class GoldStudioLocalStore
{
	private static readonly byte[] Entropy = "HsAuto.GoldStudio.v1"u8.ToArray();

	private static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HsAuto", "gold-studio.bin");

	public static List<GoldStudioLocalItem> Load()
	{
		if (!File.Exists(FilePath))
		{
			return new List<GoldStudioLocalItem>();
		}
		return JsonSerializer.Deserialize<List<GoldStudioLocalItem>>(ProtectedData.Unprotect(File.ReadAllBytes(FilePath), Entropy, DataProtectionScope.CurrentUser)) ?? new List<GoldStudioLocalItem>();
	}

	public static void Save(IEnumerable<GoldStudioLocalItem> items)
	{
		byte[] bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(items), Entropy, DataProtectionScope.CurrentUser);
		Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
		File.WriteAllBytes(FilePath + ".tmp", bytes);
		File.Move(FilePath + ".tmp", FilePath, overwrite: true);
	}
}
