using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using HsAuto.Remote;

namespace HsAuto.App.Remote;

internal static class EmailLoginReceiptStore
{
	private static readonly string DirectoryPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HsAuto", "email-login-receipts");

	public static void Save(string licenseHash, EmailLoginOutcome receipt)
	{
		Directory.CreateDirectory(DirectoryPath);
		byte[] bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(receipt), null, DataProtectionScope.CurrentUser);
		string text = Path.Combine(DirectoryPath, licenseHash + ".bin");
		File.WriteAllBytes(text + ".tmp", bytes);
		File.Move(text + ".tmp", text, overwrite: true);
	}

	public static EmailLoginOutcome? Load(string licenseHash)
	{
		string path = Path.Combine(DirectoryPath, licenseHash + ".bin");
		if (File.Exists(path))
		{
			return JsonSerializer.Deserialize<EmailLoginOutcome>(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser));
		}
		return null;
	}

	public static void Clear(string licenseHash)
	{
		File.Delete(Path.Combine(DirectoryPath, licenseHash + ".bin"));
	}
}
