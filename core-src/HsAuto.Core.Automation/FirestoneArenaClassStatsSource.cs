using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Configuration;

namespace HsAuto.Core.Automation;

public sealed class FirestoneArenaClassStatsSource : IFirestoneArenaClassStatsSource
{
	private static readonly HttpClient SharedHttp = new HttpClient(new SocketsHttpHandler
	{
		UseCookies = false,
		AutomaticDecompression = (DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli),
		ConnectTimeout = TimeSpan.FromSeconds(5.0),
		PooledConnectionLifetime = TimeSpan.FromMinutes(10.0)
	})
	{
		Timeout = TimeSpan.FromSeconds(8.0),
		MaxResponseContentBufferSize = 1048576L
	};

	private static readonly HashSet<string> ClassNames = new HashSet<string>(StringComparer.Ordinal)
	{
		"deathknight", "demonhunter", "druid", "hunter", "mage", "paladin", "priest", "rogue", "shaman", "warlock",
		"warrior"
	};

	private readonly HttpClient _http;

	private readonly TimeProvider _timeProvider;

	public FirestoneArenaClassStatsSource(HttpClient? http = null, TimeProvider? timeProvider = null)
	{
		_http = http ?? SharedHttp;
		_timeProvider = timeProvider ?? TimeProvider.System;
	}

	public async Task<FirestoneArenaClassStats> GetLatestAsync(ArenaVariant variant, CancellationToken cancellationToken)
	{
		try
		{
			return await ReadLatestOnceAsync(variant, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		}
		catch (Exception error) when (!cancellationToken.IsCancellationRequested && IsTransient(error))
		{
			return await ReadLatestOnceAsync(variant, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
		}
	}

	private static bool IsTransient(Exception error)
	{
		bool flag = error is OperationCanceledException;
		if (!flag)
		{
			HttpRequestException ex = error as HttpRequestException;
			bool flag2 = ex != null;
			if (flag2)
			{
				bool flag3;
				switch (ex.StatusCode)
				{
				case null:
				case HttpStatusCode.RequestTimeout:
				case HttpStatusCode.InternalServerError:
				case HttpStatusCode.BadGateway:
				case HttpStatusCode.ServiceUnavailable:
				case HttpStatusCode.GatewayTimeout:
					flag3 = true;
					break;
				default:
					flag3 = false;
					break;
				}
				flag2 = flag3;
			}
			flag = flag2;
		}
		return flag;
	}

	private async Task<FirestoneArenaClassStats> ReadLatestOnceAsync(ArenaVariant variant, CancellationToken cancellationToken)
	{
		string value = ((variant == ArenaVariant.Underground) ? "arena-underground" : "arena");
		string requestUri = $"https://static.zerotoheroes.com/api/arena/stats/classes/{value}/last-patch/overview.gz.json?v=4&fresh={Guid.NewGuid():N}";
		using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, requestUri);
		request.Headers.Add("Origin", "https://www.firestoneapp.com");
		request.Headers.CacheControl = new CacheControlHeaderValue
		{
			NoCache = true,
			NoStore = true
		};
		using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(TimeSpan.FromSeconds(8.0));
		using HttpResponseMessage response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(continueOnCapturedContext: false);
		response.EnsureSuccessStatusCode();
		return Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(continueOnCapturedContext: false), variant, _timeProvider.GetUtcNow());
	}

	internal static FirestoneArenaClassStats Parse(string json, ArenaVariant variant, DateTimeOffset now)
	{
		using JsonDocument jsonDocument = JsonDocument.Parse(json);
		JsonElement rootElement = jsonDocument.RootElement;
		if (rootElement.GetProperty("timePeriod").GetString() != "last-patch" || !rootElement.GetProperty("lastUpdated").TryGetDateTimeOffset(out var value) || value > now.AddMinutes(5.0) || value < now.AddHours(-12.0))
		{
			throw new InvalidDataException("火石数据时间或补丁范围无效，不能作为最新职业胜率。");
		}
		Dictionary<string, FirestoneArenaClassWinRate> dictionary = new Dictionary<string, FirestoneArenaClassWinRate>(StringComparer.Ordinal);
		foreach (JsonElement item in rootElement.GetProperty("stats").EnumerateArray())
		{
			string text = item.GetProperty("playerClass").GetString() ?? "";
			long @int = item.GetProperty("totalGames").GetInt64();
			long int2 = item.GetProperty("totalsWins").GetInt64();
			if (!ClassNames.Contains(text) || @int < 0 || int2 < 0 || int2 > @int)
			{
				throw new InvalidDataException("火石职业胜率计数无效。");
			}
			FirestoneArenaClassWinRate valueOrDefault = dictionary.GetValueOrDefault(text);
			dictionary[text] = checked(new FirestoneArenaClassWinRate(text, @int + (valueOrDefault?.TotalGames ?? 0), int2 + (valueOrDefault?.TotalWins ?? 0)));
		}
		if (dictionary.Count != ClassNames.Count || dictionary.Values.Any((FirestoneArenaClassWinRate c) => c.TotalGames <= 0) || dictionary.Values.Sum((FirestoneArenaClassWinRate c) => c.TotalGames) != rootElement.GetProperty("dataPoints").GetInt64())
		{
			throw new InvalidDataException("火石职业统计不完整或总场次不一致。");
		}
		return new FirestoneArenaClassStats(variant, value, dictionary);
	}
}
