using System;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Updating;

namespace HsAuto.Core.Updating;

/// <summary>
/// 自动更新在开源清理版中已移除。保留类型仅为兼容 UI 调用；
/// CheckAsync 永远返回 Disabled，不读取任何更新源、不验签、不联网。
/// </summary>
public sealed class HsAutoUpdateChecker
{
	public const string LocalVersion = "0.9.75-clean.1";

	private sealed record SemanticVersion(int Major, int Minor, int Patch, string PreRelease) : IComparable<SemanticVersion>
	{
		public static SemanticVersion Parse(string value)
		{
			string text = (value ?? "").Trim();
			if (text.StartsWith('v') || text.StartsWith('V'))
			{
				string text2 = text;
				text = text2.Substring(1, text2.Length - 1);
			}
			int num = text.IndexOf('+', StringComparison.Ordinal);
			if (num >= 0)
			{
				text = text.Substring(0, num);
			}
			string preRelease = "";
			int num2 = text.IndexOf('-', StringComparison.Ordinal);
			if (num2 >= 0)
			{
				string text2 = text;
				int num3 = num2 + 1;
				preRelease = text2.Substring(num3, text2.Length - num3);
				text = text.Substring(0, num2);
			}
			string[] parts = text.Split('.', StringSplitOptions.RemoveEmptyEntries);
			return new SemanticVersion(ParsePart(parts, 0), ParsePart(parts, 1), ParsePart(parts, 2), preRelease);
		}

		public int CompareTo(SemanticVersion? other)
		{
			if (other == null)
			{
				return 1;
			}
			int num = Major.CompareTo(other.Major);
			if (num != 0)
			{
				return num;
			}
			int num2 = Minor.CompareTo(other.Minor);
			if (num2 != 0)
			{
				return num2;
			}
			int num3 = Patch.CompareTo(other.Patch);
			if (num3 != 0)
			{
				return num3;
			}
			if (string.IsNullOrWhiteSpace(PreRelease) && !string.IsNullOrWhiteSpace(other.PreRelease))
			{
				return 1;
			}
			if (!string.IsNullOrWhiteSpace(PreRelease) && string.IsNullOrWhiteSpace(other.PreRelease))
			{
				return -1;
			}
			return string.Compare(PreRelease, other.PreRelease, CultureInfo.InvariantCulture, CompareOptions.Ordinal);
		}

		private static int ParsePart(string[] parts, int index)
		{
			if (index >= parts.Length || !int.TryParse(parts[index], out var result))
			{
				return 0;
			}
			return result;
		}
	}

	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
	{
		PropertyNameCaseInsensitive = true,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		WriteIndented = true
	};

	public HsAutoUpdateChecker(HttpClient httpClient, string appBaseDirectory, string localDataDirectory)
	{
		_ = httpClient;
		_ = appBaseDirectory;
		_ = localDataDirectory;
	}

	public static PackageInfo ReadPackageInfo(string appBaseDirectory)
	{
		_ = appBaseDirectory;
		return new PackageInfo
		{
			Version = LocalVersion,
			Runtime = "win-x64"
		};
	}

	public static UpdateSourceOptions ReadSourceOptions(string appBaseDirectory, string localDataDirectory)
	{
		_ = appBaseDirectory;
		_ = localDataDirectory;
		return new UpdateSourceOptions
		{
			Enabled = false,
			ManifestUrls = Array.Empty<string>()
		};
	}

	public Task<UpdateCheckResult> CheckAsync(string runtimeIdentifier, CancellationToken cancellationToken = default(CancellationToken), bool required = false)
	{
		_ = runtimeIdentifier;
		_ = cancellationToken;
		_ = required;
		return Task.FromResult(UpdateCheckResult.Disabled("自动更新已移除。", LocalVersion));
	}

	public static int CompareVersions(string left, string right)
	{
		SemanticVersion semanticVersion = SemanticVersion.Parse(left);
		SemanticVersion other = SemanticVersion.Parse(right);
		return semanticVersion.CompareTo(other);
	}

	public static string GetLocalDataDirectory()
	{
		return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HsAuto");
	}

	public static JsonSerializerOptions CreateJsonOptions()
	{
		return new JsonSerializerOptions(JsonOptions);
	}
}
