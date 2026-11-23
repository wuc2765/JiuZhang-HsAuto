using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using HsAuto.Core.Automation;
using HsAuto.Login;

namespace HsAuto.App;

internal static class GoldStudioDeckSetupStore
{
	internal static string PathFor(LoginCredential account)
	{
		string tokenOwnerKey = LoginCredentialStore.GetTokenOwnerKey(account.Token);
		if (string.IsNullOrEmpty(tokenOwnerKey))
		{
			throw new InvalidOperationException("无法确认卡组初始化的账号归属。");
		}
		string text = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account.Region + ":" + tokenOwnerKey)));
		return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HsAuto", "studio", "deck-setup", text + ".json");
	}

	internal static GoldStudioDeckSetupState Load(string path)
	{
		return (!File.Exists(path)) ? new GoldStudioDeckSetupState() : (JsonSerializer.Deserialize<GoldStudioDeckSetupState>(File.ReadAllText(path)) ?? throw new InvalidOperationException("卡组初始化记录无法读取，已停止操作。"));
	}

	internal static void Save(string path, GoldStudioDeckSetupState state)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(path));
		string text = path + ".tmp";
		using (FileStream fileStream = new FileStream(text, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
		{
			JsonSerializer.Serialize(fileStream, state);
			fileStream.Flush(flushToDisk: true);
		}
		int num = 0;
		bool flag = default;
		bool flag2 = default;
		int num2 = default;
		while (true)
		{
			try
			{
				File.Move(text, path, overwrite: true);
				break;
			}
			catch (Exception ex) when (((Func<bool>)delegate
			{
				// Could not convert BlockContainer to single expression
				flag = num < 4;
				if (flag)
				{
					flag = ((ex is IOException || ex is UnauthorizedAccessException) ? true : false);
				}
				flag2 = flag;
				if (flag2)
				{
					num2 = ex.HResult & 0xFFFF;
					flag2 = ((num2 == 5 || (uint)(num2 - 32) <= 1u) ? true : false);
				}
				return flag2;
			}).Invoke())
			{
				Thread.Sleep(50 << num);
			}
			num++;
		}
	}
}
