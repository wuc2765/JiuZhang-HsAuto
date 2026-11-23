using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Automation;

public sealed class AnniversaryRewardClient : IDisposable
{
	internal const string Page = "https://hs.blizzard.cn/h5/20261021/znq/";

	internal const string Api = "https://webapi.blizzard.cn";

	internal const string Event = "/hs-znq-261021";

	internal const string Beer = "/hs-harth-stonebrew-shop-server";

	internal const string Pay = "/hs-team-pay-202509";

	private readonly HttpClient _http;

	private readonly TimeProvider _time;

	public AnniversaryRewardClient()
		: this(new HttpClient(new HttpClientHandler
		{
			AllowAutoRedirect = false,
			UseProxy = false,
			CookieContainer = new CookieContainer(),
			AutomaticDecompression = DecompressionMethods.All
		})
		{
			Timeout = Timeout.InfiniteTimeSpan,
			MaxResponseContentBufferSize = 1048576L
		}, TimeProvider.System)
	{
	}

	internal AnniversaryRewardClient(HttpClient http, TimeProvider time)
	{
		_http = http;
		_time = time;
		_http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/131.0.0.0 Safari/537.36 client/Hearthstone");
	}

	public void Dispose()
	{
		_http.Dispose();
	}

	public Task ClaimForGameAsync(UnityBridgeClient bridge, string accountId, Action<string> log, CancellationToken ct)
	{
		return ClaimForGameAsync((object args, CancellationToken cancellation) => bridge.SendAsync("anniversaryWebCredentials", args, 3000, cancellation), accountId, log, ct);
	}

	internal async Task ClaimForGameAsync(Func<object, CancellationToken, Task<BridgeResponse>> authorize, string accountId, Action<string> log, CancellationToken ct)
	{
		ct.ThrowIfCancellationRequested();
		if (IsEventActive())
		{
			BridgeResponse bridgeResponse = await authorize(new
			{
				accountId = accountId,
				dismiss = false,
				deadlineUnixMs = _time.GetUtcNow().AddSeconds(3.0).ToUnixTimeMilliseconds()
			}, ct);
			if (!bridgeResponse.Ok || !Bool(bridgeResponse.Data, "ready") || !bridgeResponse.Data.TryGetProperty("webCredential", out var value) || value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
			{
				log("周年活动网页登录授权暂不可用，本次跳过");
			}
			else
			{
				await ClaimAsync(value.GetString(), log, ct);
			}
		}
	}

	private bool IsEventActive()
	{
		if (_time.GetUtcNow() >= new DateTimeOffset(2026, 10, 21, 2, 0, 0, TimeSpan.Zero))
		{
			return _time.GetUtcNow() < new DateTimeOffset(2026, 12, 1, 16, 0, 0, TimeSpan.Zero);
		}
		return false;
	}

	public async Task ClaimAsync(string token, Action<string> log, CancellationToken ct)
	{
		ct.ThrowIfCancellationRequested();
		if (!IsEventActive() || string.IsNullOrWhiteSpace(token))
		{
			return;
		}
		await AuthenticateAsync(token, ct);
		await Stage("签到礼", SignAsync);
		await Stage("宝库任务", () => BatchAsync("/hs-znq-261021/purify/task-list", "tasks", "id", "status", 1, 2, "/hs-znq-261021/purify/task-claim", (JsonElement r) =>
		{
			if (Bool(r, "is_unlocked"))
			{
				int num = Int(r, "task_id");
				if (num >= 10001)
				{
					return num <= 10039;
				}
				return false;
			}
			return false;
		}));
		await Stage("个人宝箱", () => BatchAsync("/hs-znq-261021/chest/list", "chests", "chest_no", "status", 2, 3, "/hs-znq-261021/chest/open", (JsonElement r) =>
		{
			int num = Int(r, "chest_no");
			return num >= 1 && num <= 8;
		}));
		await Stage("全服奖励", () => BatchAsync("/hs-znq-261021/raid/info", "bosses", "boss_no", "status", 2, 4, "/hs-znq-261021/raid/claim", (JsonElement r) =>
		{
			int num = Int(r, "boss_no");
			return num >= 1 && num <= 4;
		}));
		await Stage("狂欢乐园卡背", CardbackAsync);
		await Stage("赏金招募", RecruitAsync);
		await Stage("累充赠礼", PayAsync);
		await Stage("石酒任务", BeerAsync);
		log("周年活动检查完成");
		async Task BatchAsync(string read, string rows, string id, string status, int eligibleStatus, int claimedStatus, string claim, Func<JsonElement, bool> known)
		{
			JsonElement[] source = Rows(await Get(read), rows);
			JsonElement[] eligible = source.Where((JsonElement r) => Int(r, status) == eligibleStatus).ToArray();
			if (eligible.Length != 0)
			{
				if (eligible.Any((JsonElement r) => Int(r, id) <= 0 || !known(r)))
				{
					throw new InvalidDataException();
				}
				await Post(claim, new { });
				JsonElement[] after = Rows(await Get(read), rows);
				string label;
				if (rows == "tasks")
				{
					label = "宝库任务";
				}
				else
				{
					label = ((!(rows == "chests")) ? "全服奖励" : "个人宝箱");
				}
				Confirm(label, eligible.Count((JsonElement r) => after.Any((JsonElement a) => Int(a, id) == Int(r, id) && Int(a, status) == claimedStatus)), eligible.Length);
			}
		}
		async Task BeerAsync()
		{
			JsonElement[] source = Rows(await Get("/hs-harth-stonebrew-shop-server/ccc-task/list"), "task_list");
			foreach (JsonElement item in source.Where((JsonElement r) =>
			{
				if (Int(r, "task_status") == 1)
				{
					int num = Int(r, "task_id");
					if (num >= 1)
					{
						return num <= 3;
					}
					return false;
				}
				return false;
			}))
			{
				int id = Int(item, "task_id");
				await Post("/hs-harth-stonebrew-shop-server/ccc-task/complete", new
				{
					task_id = id
				});
				JsonElement[] source2 = Rows(await Get("/hs-harth-stonebrew-shop-server/ccc-task/list"), "task_list");
				Confirm("石酒任务", source2.Any((JsonElement r) => Int(r, "task_id") == id && Int(r, "task_status") == 2) ? 1 : 0, 1);
			}
		}
		async Task CardbackAsync()
		{
			JsonElement data = await Get("/hs-znq-261021/cardback/status");
			if (False(data, "owned") && Bool(data, "qualify"))
			{
				await Post("/hs-znq-261021/cardback/claim", new { });
				Confirm("狂欢乐园卡背", Bool(await Get("/hs-znq-261021/cardback/status"), "owned") ? 1 : 0, 1);
			}
		}
		void Confirm(string label, int confirmed, int submitted)
		{
			if (confirmed > 0)
			{
				log($"周年活动·{label}已静默领取 {confirmed} 项（服务器已确认）");
			}
			if (confirmed < submitted)
			{
				log($"周年活动·{label}有 {submitted - confirmed} 项尚未确认，停止本次重试");
			}
		}
		Task<JsonElement> Get(string path)
		{
			return JsonAsync(HttpMethod.Get, path, null, ct);
		}
		async Task PayAsync()
		{
			if (!HasPayTeam(await Get("/hs-team-pay-202509/team/info")))
			{
				log("周年活动·累充赠礼未确认已组队，跳过个人及团队领奖");
			}
			else
			{
				JsonElement info = await Get("/hs-team-pay-202509/team/pay/info");
				string[] array = new string[2] { "user_pay_info", "team_pay_info" };
				foreach (string group in array)
				{
					if (info.TryGetProperty(group, out var value) && value.ValueKind == JsonValueKind.Object)
					{
						JsonElement[] array2 = Rows(value, "reward_info");
						foreach (JsonElement data in array2)
						{
							int type = Int(data, "reward_type");
							int target = Int(data, "team_target");
							bool flag3;
							if (group == "user_pay_info")
							{
								bool flag = type == 2;
								if (flag)
								{
									int num = target;
									bool flag2 = ((num == 128 || num == 328 || num == 488) ? true : false);
									flag = flag2;
								}
								flag3 = flag;
							}
							else
							{
								bool flag = type == 1;
								if (flag)
								{
									bool flag2;
									switch (target)
									{
									case 128:
									case 488:
									case 888:
									case 1888:
										flag2 = true;
										break;
									default:
										flag2 = false;
										break;
									}
									flag = flag2;
								}
								flag3 = flag;
							}
							if (flag3 && Int(data, "reward_status") == 1 && Int(data, "team_progress") >= target)
							{
								if (!HasPayTeam(await Get("/hs-team-pay-202509/team/info")))
								{
									log("周年活动·累充赠礼队伍状态已变化，停止领奖");
									return;
								}
								await Post("/hs-team-pay-202509/team/pay/reward", new
								{
									reward_target = target,
									reward_type = type,
									channel = "inner"
								});
								JsonElement[] source = Rows((await Get("/hs-team-pay-202509/team/pay/info")).GetProperty(group), "reward_info");
								Confirm("累充赠礼", source.Any((JsonElement r) => Int(r, "reward_type") == type && Int(r, "team_target") == target && Int(r, "reward_status") == 2) ? 1 : 0, 1);
							}
						}
					}
				}
			}
		}
		Task<JsonElement> Post(string path, object body)
		{
			return JsonAsync(HttpMethod.Post, path, body, ct);
		}
		async Task RecruitAsync()
		{
			JsonElement info = await Get("/hs-znq-261021/recruit/info");
			if (Bool(info, "reward_tier_unlocked"))
			{
				foreach (JsonElement item2 in Rows(info, "reward_tiers").Where((JsonElement r) =>
				{
					if (Int(r, "status") == 2)
					{
						int num = Int(r, "reward_tier");
						if (num >= 1)
						{
							return num <= 5;
						}
						return false;
					}
					return false;
				}))
				{
					int tier = Int(item2, "reward_tier");
					await Post("/hs-znq-261021/recruit/reward-claim", new
					{
						reward_tier = tier
					});
					JsonElement[] source = Rows(await Get("/hs-znq-261021/recruit/info"), "reward_tiers");
					Confirm("招募奖励", source.Any((JsonElement r) => Int(r, "reward_tier") == tier && Int(r, "status") == 3) ? 1 : 0, 1);
				}
			}
			if (Bool(info, "task_line_unlocked"))
			{
				JsonElement[] source2 = Rows(await Get("/hs-znq-261021/recruit/task-line"), "grids");
				foreach (JsonElement item3 in source2.Where((JsonElement r) =>
				{
					if (Int(r, "task_status") == 2)
					{
						int num = Int(r, "grid_no");
						if (num >= 1)
						{
							return num <= 64;
						}
						return false;
					}
					return false;
				}))
				{
					int number = Int(item3, "grid_no");
					await Post("/hs-znq-261021/recruit/task-claim", new
					{
						grid_no = number
					});
					JsonElement[] source3 = Rows(await Get("/hs-znq-261021/recruit/task-line"), "grids");
					Confirm("赏金任务", source3.Any((JsonElement r) => Int(r, "grid_no") == number && Int(r, "task_status") == 3) ? 1 : 0, 1);
				}
			}
		}
		async Task SignAsync()
		{
			JsonElement data = await Get("/hs-znq-261021/sign/info");
			if (Int(data, "end_remain_seconds") > 0)
			{
				JsonElement[] array = Rows(data, "sign_days");
				if (array.Length > 21 || !array.Any((JsonElement d) => Int(d, "day_no") == 1) || array.Any((JsonElement d) =>
				{
					int num = Int(d, "day_no");
					bool flag = ((num < 1 || num > 21) ? true : false);
					bool flag2 = flag;
					if (!flag2)
					{
						int num2 = Int(d, "signed");
						bool flag3 = ((num2 < 1 || num2 > 5) ? true : false);
						flag2 = flag3;
					}
					return flag2;
				}) || array.Select((JsonElement d) => Int(d, "day_no")).Distinct().Count() != array.Length)
				{
					throw new InvalidDataException();
				}
				if (array.Any((JsonElement d) => Int(d, "day_no") == 1 && Int(d, "signed") == 2) && !Bool(data, "all_skins_owned"))
				{
					log("周年活动·签到礼需手动选择六选一皮肤，跳过签到领取；其他活动继续检查");
				}
				else if (!array.Any((JsonElement d) => Int(d, "signed") == 3))
				{
					int[] eligible = (from d in array
						where Int(d, "signed") == 2
						select Int(d, "day_no")).ToArray();
					if (eligible.Length != 0)
					{
						await Post("/hs-znq-261021/sign/do", new { });
						JsonElement[] after = Rows(await Get("/hs-znq-261021/sign/info"), "sign_days");
						Confirm("签到礼", eligible.Count((int id) => after.Any((JsonElement d) => Int(d, "day_no") == id && Int(d, "signed") == 1)), eligible.Length);
					}
				}
			}
		}
		async Task Stage(string label, Func<Task> action)
		{
			ct.ThrowIfCancellationRequested();
			try
			{
				await action();
			}
			catch (OperationCanceledException) when (ct.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex2)
			{
				log($"周年活动·{label}暂不可用，本次跳过（{ex2.GetType().Name}）");
			}
		}
	}

	private static bool HasPayTeam(JsonElement info)
	{
		if (info.ValueKind == JsonValueKind.Object && info.TryGetProperty("team_members", out var value) && value.ValueKind == JsonValueKind.Array)
		{
			int arrayLength = value.GetArrayLength();
			if (arrayLength > 0 && arrayLength <= 10 && value.EnumerateArray().Any((JsonElement member) => Bool(member, "is_self") || Int(member, "is_self") == 1) && info.TryGetProperty("team_info", out var value2))
			{
				arrayLength = Int(value2, "team_member_num");
				if (arrayLength > 0)
				{
					return arrayLength <= 10;
				}
				return false;
			}
		}
		return false;
	}

	private async Task AuthenticateAsync(string token, CancellationToken ct)
	{
		Uri uri = new Uri("https://account.battlenet.com.cn/login/sso?token=" + Uri.EscapeDataString(token) + "&ref=" + Uri.EscapeDataString("https://hs.blizzard.cn/h5/20261021/znq/"));
		if ((await RedirectAsync(uri, oauth: false, ct)).Host != "hs.blizzard.cn")
		{
			throw new InvalidDataException();
		}
		Uri uri2 = await RedirectAsync(new Uri("https://webapi.blizzard.cn/bna/api/oauth/authorize?product=hs&biz_url=" + Uri.EscapeDataString("https://hs.blizzard.cn/h5/20261021/znq/") + "&scope=social.friends+account.full+commerce.entitlements&activity=hs_znq_261021"), oauth: true, ct);
		Dictionary<string, string> dictionary = Query(uri2);
		if (uri2.Host != "hs.blizzard.cn" || uri2.AbsolutePath != "/battle/auth/" || !dictionary.TryGetValue("code", out var value) || string.IsNullOrEmpty(value) || !dictionary.TryGetValue("biz_url", out var value2) || value2 != "https://hs.blizzard.cn/h5/20261021/znq/")
		{
			throw new InvalidDataException();
		}
		Dictionary<string, string> dictionary2 = new Dictionary<string, string>
		{
			["product"] = "hs",
			["code"] = value,
			["biz_url"] = value2
		};
		if (dictionary.TryGetValue("state", out var value3))
		{
			dictionary2["state"] = value3;
		}
		await JsonAsync(HttpMethod.Post, "/bna/api/oauth/token?activity=hs_znq_261021", dictionary2, ct);
	}

	private async Task<Uri> RedirectAsync(Uri uri, bool oauth, CancellationToken ct)
	{
		for (int n = 0; n < 10; n++)
		{
			bool flag = uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0;
			if (!flag)
			{
				bool flag2;
				switch (uri.Host)
				{
				case "account.battlenet.com.cn":
				case "oauth.battlenet.com.cn":
				case "hs.blizzard.cn":
				case "webapi.blizzard.cn":
					flag2 = true;
					break;
				default:
					flag2 = false;
					break;
				}
				flag = !flag2;
			}
			if (flag)
			{
				throw new InvalidDataException();
			}
			if (oauth && uri.Host == "hs.blizzard.cn" && uri.AbsolutePath == "/battle/auth/" && Query(uri).ContainsKey("code"))
			{
				return uri;
			}
			using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
			timeout.CancelAfter(TimeSpan.FromSeconds(4.0));
			using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, uri);
			using HttpResponseMessage httpResponseMessage = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
			int statusCode = (int)httpResponseMessage.StatusCode;
			if (statusCode < 300 || statusCode >= 400)
			{
				goto IL_0215;
			}
			Uri location = httpResponseMessage.Headers.Location;
			if ((object)location == null)
			{
				goto IL_0215;
			}
			uri = new Uri(uri, location);
			goto end_IL_01d5;
			IL_0215:
			httpResponseMessage.EnsureSuccessStatusCode();
			return uri;
			end_IL_01d5:;
		}
		throw new InvalidDataException();
	}

	private async Task<JsonElement> JsonAsync(HttpMethod method, string path, object? body, CancellationToken ct)
	{
		ct.ThrowIfCancellationRequested();
		using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
		timeout.CancelAfter(TimeSpan.FromSeconds(4.0));
		using HttpRequestMessage request = new HttpRequestMessage(method, "https://webapi.blizzard.cn" + path);
		request.Headers.Referrer = new Uri("https://hs.blizzard.cn/h5/20261021/znq/");
		request.Headers.Add("Origin", "https://hs.blizzard.cn");
		if (body != null)
		{
			request.Content = JsonContent.Create(body);
		}
		using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token);
		response.EnsureSuccessStatusCode();
		using JsonDocument jsonDocument = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
		if (Int(jsonDocument.RootElement, "code") != 0 || !jsonDocument.RootElement.TryGetProperty("data", out var value))
		{
			throw new InvalidDataException();
		}
		return value.Clone();
	}

	private static Dictionary<string, string> Query(Uri uri)
	{
		return (from part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
			select part.Split('=', 2) into parts
			group parts by WebUtility.UrlDecode(parts[0])).ToDictionary((IGrouping<string, string[]> group) => group.Key, (IGrouping<string, string[]> group) => WebUtility.UrlDecode(group.First().ElementAtOrDefault(1) ?? ""));
	}

	private static JsonElement[] Rows(JsonElement data, string name)
	{
		if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 64)
		{
			throw new InvalidDataException();
		}
		return value.EnumerateArray().ToArray();
	}

	private static int Int(JsonElement data, string key)
	{
		if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var value2))
		{
			return -1;
		}
		return value2;
	}

	private static bool Bool(JsonElement data, string key)
	{
		if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value))
		{
			return value.ValueKind == JsonValueKind.True;
		}
		return false;
	}

	private static bool False(JsonElement data, string key)
	{
		if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value))
		{
			return value.ValueKind == JsonValueKind.False;
		}
		return false;
	}
}
