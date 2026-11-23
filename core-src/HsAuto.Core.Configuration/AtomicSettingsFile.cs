using System;
using System.IO;
using System.Text;

namespace HsAuto.Core.Configuration;

public static class AtomicSettingsFile
{
	private static readonly object WriteGate = new object();

	public static string Read(string path)
	{
		lock (WriteGate)
		{
			return ReadCore(path);
		}
	}

	private static string ReadCore(string path)
	{
		using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
		using StreamReader streamReader = new StreamReader(stream, Encoding.UTF8);
		return streamReader.ReadToEnd();
	}

	public static void Write(string path, string json)
	{
		lock (WriteGate)
		{
			WriteCore(path, json);
		}
	}

	private static void WriteCore(string path, string json)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
		string text = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
		try
		{
			File.WriteAllText(text, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
			if (File.Exists(path))
			{
				File.Replace(text, path, null);
			}
			else
			{
				File.Move(text, path);
			}
		}
		finally
		{
			if (File.Exists(text))
			{
				File.Delete(text);
			}
		}
	}
}
