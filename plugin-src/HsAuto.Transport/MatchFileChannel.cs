using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace HsAuto.Transport;

public static class MatchFileChannel
{
	public const FileShare Sharing = FileShare.ReadWrite | FileShare.Delete;

	public static string Digest(byte[] data)
	{
		using SHA256 sHA = SHA256.Create();
		return BitConverter.ToString(sHA.ComputeHash(data)).Replace("-", "");
	}

	public static string DirectoryPath(string pipe, int pid)
	{
		if (pid <= 0 || string.IsNullOrWhiteSpace(pipe))
		{
			throw new InvalidDataException("Invalid match session.");
		}
		return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HsAuto", "MatchIO", Digest(Encoding.UTF8.GetBytes(pipe)), pid.ToString(CultureInfo.InvariantCulture));
	}

	public static string RequestPath(string directory, string id)
	{
		if (!Guid.TryParseExact(id, "N", out var _))
		{
			throw new InvalidDataException("Invalid match request.");
		}
		return Path.Combine(directory, id + ".command.json");
	}

	public static bool IsState(string command)
	{
		if (!(command == "battlegroundsStateLite"))
		{
			return command == "choiceCards";
		}
		return true;
	}

	public static bool Supports(string command)
	{
		if (!IsState(command))
		{
			switch (command)
			{
			default:
				return command == "invokeMethod";
			case "constructedOptionAction":
			case "constructedTargetedAction":
			case "constructedCancelInput":
			case "constructedEndTurn":
			case "constructedConcede":
			case "selectFriendlyChoice":
			case "confirmFriendlyChoice":
			case "selectMulliganCard":
			case "confirmMulliganHero":
			case "cleanupFriendlyChoiceVisuals":
			case "networkResponse":
			case "clickObject":
				break;
			}
		}
		return true;
	}
}
