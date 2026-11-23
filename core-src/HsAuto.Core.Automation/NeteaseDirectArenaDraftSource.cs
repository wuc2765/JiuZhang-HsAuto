using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Automation;

public sealed class NeteaseDirectArenaDraftSource : INeteaseBoxArenaRecommendationSource, INeteaseBoxArenaScoreSource, IDisposable
{
	internal sealed record DraftHistoryCard(string CardId, int DraftRound, bool IsRedraft = false);

	private sealed record NativeDraftHistory(string ProcessIdentity, List<DraftHistoryCard> Cards);

	private sealed record RedraftHistory(List<string> Cards, int UnknownPrefix, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProcessIdentity = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<DraftHistoryCard>? NativeBase = null);

	private readonly HttpClient _http = new HttpClient(new SocketsHttpHandler
	{
		UseProxy = false,
		AllowAutoRedirect = false,
		AutomaticDecompression = (DecompressionMethods.GZip | DecompressionMethods.Deflate),
		ConnectTimeout = TimeSpan.FromSeconds(5.0),
		MaxConnectionsPerServer = 1
	})
	{
		Timeout = TimeSpan.FromSeconds(10.0)
	};

	private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

	private readonly ArenaDraftScoreCache _scoreCache = new ArenaDraftScoreCache();

	private ArenaDraftNavigationState _state = new ArenaDraftNavigationState();

	private string _uuid = $"{DateTime.Now:yyyyMMdd}_{Guid.NewGuid()}";

	private NeteaseDirectRequestProfile? _profile;

	private readonly NeteaseDirectAuthenticationSession _authentication = new NeteaseDirectAuthenticationSession();

	private DateTimeOffset _profileLoadedAt;

	private string _historyDeckId = "";

	private List<string> _history = new List<string>();

	private string[] _pendingPick = Array.Empty<string>();

	private readonly bool _boxNativeOrder;

	private readonly string _historyDirectory;

	private List<DraftHistoryCard> _nativeHistory = new List<DraftHistoryCard>();

	private DraftHistoryCard[] _pendingNativePick = Array.Empty<DraftHistoryCard>();

	private string _historyProcessIdentity = "";

	private string _redraftKey = "";

	private List<string> _redraftHistory = new List<string>();

	private int _redraftUnknownPrefix;

	private List<DraftHistoryCard> _nativeRedraftBaseHistory = new List<DraftHistoryCard>();

	private string[] _pendingRedraftPick = Array.Empty<string>();

	private DateTimeOffset _nextDiscardFailureLogAt;

	private readonly string? _diagnosticDirectory = Environment.GetEnvironmentVariable("HSAUTO_ARENA_COMPARE_DIR");

	public event Action<string>? Log;

	public NeteaseDirectArenaDraftSource()
		: this(boxNativeOrder: false)
	{
	}

	public NeteaseDirectArenaDraftSource(bool boxNativeOrder)
		: this(boxNativeOrder, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HsAuto", boxNativeOrder ? "Ai3" : "Ai2", "ArenaDrafts"))
	{
	}

	internal NeteaseDirectArenaDraftSource(bool boxNativeOrder, string historyDirectory)
	{
		_boxNativeOrder = boxNativeOrder;
		_historyDirectory = historyDirectory;
	}

	public void Dispose()
	{
		_http.Dispose();
		_gate.Dispose();
		_scoreCache.Dispose();
	}

	public async Task UpdateDraftStateAsync(ArenaDraftNavigationState state, CancellationToken token)
	{
		_state = state;
		if (!long.TryParse(state.DeckId, out var result) || result <= 0)
		{
			return;
		}
		if (state.IsRedrafting || state.ArenaState == "EDITING_DECK")
		{
			await UpdateRedraftHistoryAsync(state, token);
			return;
		}
		string path = Path.Combine(_historyDirectory, result.ToString(CultureInfo.InvariantCulture) + ".json");
		if (_historyDeckId != state.DeckId)
		{
			_historyDeckId = state.DeckId;
			_uuid = $"{DateTime.Now:yyyyMMdd}_{Guid.NewGuid()}";
			_history = new List<string>();
			_pendingPick = Array.Empty<string>();
			_nativeHistory = new List<DraftHistoryCard>();
			_pendingNativePick = Array.Empty<DraftHistoryCard>();
			try
			{
				if (File.Exists(path))
				{
					string json = await File.ReadAllTextAsync(path, token);
					if (_boxNativeOrder)
					{
						NativeDraftHistory nativeDraftHistory = JsonSerializer.Deserialize<NativeDraftHistory>(json);
						_nativeHistory = ((nativeDraftHistory?.ProcessIdentity == _historyProcessIdentity) ? nativeDraftHistory.Cards : new List<DraftHistoryCard>());
						_history = _nativeHistory.Select((DraftHistoryCard c) => c.CardId).ToList();
					}
					else
					{
						_history = JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>();
					}
				}
			}
			catch (Exception ex) when ((ex is IOException || ex is JsonException) ? true : false)
			{
				_history = new List<string>();
			}
			if (_boxNativeOrder && !MatchesDeck(state, _history))
			{
				_nativeHistory = (from c in SeedNativeHistory(state)
					select (!(state.ArenaState == "DRAFTING")) ? c with
					{
						DraftRound = -1
					} : c).ToList();
				_history = _nativeHistory.Select((DraftHistoryCard c) => c.CardId).ToList();
			}
		}
		if (_pendingPick.Length == 0)
		{
			return;
		}
		string[] array = _history.Concat(_pendingPick).ToArray();
		if (MatchesDeck(state, array))
		{
			_history = array.ToList();
			_pendingPick = Array.Empty<string>();
			if (_boxNativeOrder)
			{
				_nativeHistory.AddRange(_pendingNativePick);
				_pendingNativePick = Array.Empty<DraftHistoryCard>();
			}
			Directory.CreateDirectory(Path.GetDirectoryName(path));
			await File.WriteAllTextAsync(path + ".tmp", _boxNativeOrder ? JsonSerializer.Serialize(new NativeDraftHistory(_historyProcessIdentity, _nativeHistory)) : JsonSerializer.Serialize(_history), token);
			File.Move(path + ".tmp", path, overwrite: true);
		}
	}

	public void NotifyChoiceSelected(ArenaDraftChoice choice)
	{
		if (_state.IsRedrafting)
		{
			_pendingRedraftPick = new string[1] { choice.CardId }.Concat(choice.PackageCards).ToArray();
		}
		else if (!choice.CardId.StartsWith("HERO_", StringComparison.Ordinal))
		{
			_pendingPick = new string[1] { choice.CardId }.Concat(choice.PackageCards).ToArray();
			if (_boxNativeOrder)
			{
				_pendingNativePick = ExpandNativePick(choice, _history.Count);
			}
		}
	}

	internal static DraftHistoryCard[] SeedNativeHistory(ArenaDraftNavigationState state)
	{
		return state.DeckCards.OrderBy((ArenaDraftDeckCard c) => c.CardId, StringComparer.Ordinal).SelectMany((ArenaDraftDeckCard c) => Enumerable.Repeat(new DraftHistoryCard(c.CardId, state.DeckCardCount), c.Count)).ToArray();
	}

	internal static DraftHistoryCard[] ExpandNativePick(ArenaDraftChoice choice, int previousCount)
	{
		return new string[1] { choice.CardId }.Concat(choice.PackageCards.Order(StringComparer.Ordinal)).Select((string id, int index) => new DraftHistoryCard(id, previousCount + index + 1)).OrderBy((DraftHistoryCard c) => c.CardId, StringComparer.Ordinal)
			.ToArray();
	}

	private async Task UpdateRedraftHistoryAsync(ArenaDraftNavigationState state, CancellationToken token)
	{
		string text = state.DeckId + "-redraft-" + state.Losses.ToString(CultureInfo.InvariantCulture);
		string path = Path.Combine(_historyDirectory, text + ".json");
		if (_redraftKey != text)
		{
			_redraftKey = text;
			_redraftHistory = new List<string>();
			_pendingRedraftPick = Array.Empty<string>();
			_redraftUnknownPrefix = 0;
			_nativeRedraftBaseHistory = new List<DraftHistoryCard>();
			try
			{
				if (File.Exists(path))
				{
					RedraftHistory redraftHistory = JsonSerializer.Deserialize<RedraftHistory>(await File.ReadAllTextAsync(path, token));
					if (!_boxNativeOrder || redraftHistory?.ProcessIdentity == _historyProcessIdentity)
					{
						_redraftHistory = redraftHistory?.Cards ?? new List<string>();
						_redraftUnknownPrefix = redraftHistory?.UnknownPrefix ?? 0;
						if (_boxNativeOrder)
						{
							_nativeRedraftBaseHistory = redraftHistory?.NativeBase ?? new List<DraftHistoryCard>();
						}
					}
				}
			}
			catch (Exception ex) when ((ex is IOException || ex is JsonException) ? true : false)
			{
				_redraftHistory = new List<string>();
			}
		}
		if (_boxNativeOrder && _nativeRedraftBaseHistory.Count == 0)
		{
			Dictionary<string, int> baseDeck = GetRedraftBaseDeck(state, state.ArenaState == "EDITING_DECK", _redraftHistory);
			if (baseDeck.Values.Sum() != 30)
			{
				return;
			}
			List<DraftHistoryCard> initial = ((_historyDeckId == state.DeckId) ? _nativeHistory : new List<DraftHistoryCard>());
			if (initial.Count == 0)
			{
				string path2 = Path.Combine(Path.GetDirectoryName(path), state.DeckId + ".json");
				if (File.Exists(path2))
				{
					NativeDraftHistory nativeDraftHistory = JsonSerializer.Deserialize<NativeDraftHistory>(await File.ReadAllTextAsync(path2, token));
					if (nativeDraftHistory?.ProcessIdentity == _historyProcessIdentity)
					{
						initial = nativeDraftHistory.Cards;
					}
				}
			}
			RedraftHistory previous = null;
			string path3 = Path.Combine(Path.GetDirectoryName(path), state.DeckId + "-redraft-" + (state.Losses - 1).ToString(CultureInfo.InvariantCulture) + ".json");
			if (state.Losses > 1 && File.Exists(path3))
			{
				previous = JsonSerializer.Deserialize<RedraftHistory>(await File.ReadAllTextAsync(path3, token));
				if (previous?.ProcessIdentity != _historyProcessIdentity)
				{
					previous = null;
				}
			}
			List<DraftHistoryCard> list = previous?.NativeBase;
			DraftHistoryCard[] previousCombined = ((list != null && list.Count > 0) ? list.Concat(previous.Cards.Select((string id, int index) => new DraftHistoryCard(id, (index < previous.UnknownPrefix) ? (-1) : index, IsRedraft: true))).ToArray() : null);
			_nativeRedraftBaseHistory = BuildNativeRedraftBase(baseDeck, initial, previousCombined).ToList();
		}
		ArenaDraftNavigationState state2 = state with
		{
			DeckCards = state.RedraftCards,
			DeckCardCount = state.RedraftCards.Sum((ArenaDraftDeckCard c) => c.Count)
		};
		if (_pendingRedraftPick.Length == 0)
		{
			if (MatchesDeck(state2, _redraftHistory))
			{
				return;
			}
			_redraftHistory = state.RedraftCards.OrderBy((ArenaDraftDeckCard c) => c.CardId, StringComparer.Ordinal).SelectMany((ArenaDraftDeckCard c) => Enumerable.Repeat(c.CardId, c.Count)).ToList();
			_redraftUnknownPrefix = _redraftHistory.Count;
		}
		else
		{
			string[] array = _redraftHistory.Concat(_pendingRedraftPick).ToArray();
			if (!MatchesDeck(state2, array))
			{
				return;
			}
			_redraftHistory = array.ToList();
			_pendingRedraftPick = Array.Empty<string>();
		}
		Directory.CreateDirectory(Path.GetDirectoryName(path));
		await File.WriteAllTextAsync(path + ".tmp", JsonSerializer.Serialize(new RedraftHistory(_redraftHistory, _redraftUnknownPrefix, _boxNativeOrder ? _historyProcessIdentity : null, _boxNativeOrder ? _nativeRedraftBaseHistory : null)), token);
		File.Move(path + ".tmp", path, overwrite: true);
	}

	internal static DraftHistoryCard[] BuildNativeRedraftBase(IReadOnlyDictionary<string, int> deck, IReadOnlyList<DraftHistoryCard> initial, IReadOnlyList<DraftHistoryCard>? previousCombined)
	{
		if (previousCombined == null && SameCards(initial, deck))
		{
			return initial.ToArray();
		}
		List<DraftHistoryCard> list = new List<DraftHistoryCard>();
		foreach (KeyValuePair<string, int> item in deck.OrderBy((KeyValuePair<string, int> p) => p.Key, StringComparer.Ordinal))
		{
			var (id, num2) = item;
			DraftHistoryCard[] array = previousCombined?.Where((DraftHistoryCard c) => c.CardId == id).Take(num2).ToArray() ?? Array.Empty<DraftHistoryCard>();
			list.AddRange(array);
			list.AddRange(Enumerable.Repeat(new DraftHistoryCard(id, -1), num2 - array.Length));
		}
		return list.ToArray();
	}

	private static bool SameCards(IReadOnlyList<DraftHistoryCard> history, IReadOnlyDictionary<string, int> deck)
	{
		Dictionary<string, int> counts = history.GroupBy((DraftHistoryCard c) => c.CardId, StringComparer.Ordinal).ToDictionary((IGrouping<string, DraftHistoryCard> g) => g.Key, (IGrouping<string, DraftHistoryCard> g) => g.Count(), StringComparer.Ordinal);
		if (counts.Count == deck.Count)
		{
			return deck.All((KeyValuePair<string, int> p) => counts.GetValueOrDefault(p.Key) == p.Value);
		}
		return false;
	}

	internal static bool MatchesDeck(ArenaDraftNavigationState state, IReadOnlyCollection<string> cards)
	{
		if (cards.Count != state.DeckCardCount || state.DeckCards.Sum((ArenaDraftDeckCard c) => c.Count) != state.DeckCardCount)
		{
			return false;
		}
		Dictionary<string, int> dictionary = state.DeckCards.GroupBy((ArenaDraftDeckCard c) => c.CardId, StringComparer.Ordinal).ToDictionary((IGrouping<string, ArenaDraftDeckCard> group) => group.Key, (IGrouping<string, ArenaDraftDeckCard> group) => group.Sum((ArenaDraftDeckCard c) => c.Count), StringComparer.Ordinal);
		Dictionary<string, int> history = cards.GroupBy((string id) => id, StringComparer.Ordinal).ToDictionary((IGrouping<string, string> group) => group.Key, (IGrouping<string, string> group) => group.Count(), StringComparer.Ordinal);
		if (dictionary.Count == history.Count)
		{
			return dictionary.All((KeyValuePair<string, int> pair) => history.GetValueOrDefault(pair.Key) == pair.Value);
		}
		return false;
	}

	public async Task InitializeAsync(int hearthstoneProcessId, CancellationToken cancellationToken)
	{
		if (_boxNativeOrder)
		{
			using Process process = Process.GetProcessById(hearthstoneProcessId);
			string text = $"{hearthstoneProcessId}:{process.StartTime.ToUniversalTime().Ticks}";
			if (_historyProcessIdentity != text)
			{
				_historyProcessIdentity = text;
				_historyDeckId = "";
				_redraftKey = "";
			}
		}
		_authentication.Log += (string message) =>
		{
			Log?.Invoke("更强AI2.0 " + message);
		};
		if (await _authentication.InitializeAsync(hearthstoneProcessId, cancellationToken).ConfigureAwait(continueOnCapturedContext: false))
		{
			await LoadProfileAsync(cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			if (_boxNativeOrder)
			{
				await UpdateDraftStateAsync(_state, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
			}
		}
	}

	public Task<bool> RestartAndReconnectAsync(int hearthstoneProcessId, string reason, CancellationToken cancellationToken)
	{
		return Task.FromResult(result: false);
	}

	public Task<NeteaseBoxArenaRecommendation?> RefreshAsync(IReadOnlyCollection<string> ids, bool discard, CancellationToken token)
	{
		return ReadAsync(ids, discard, token);
	}

	private async Task LoadProfileAsync(CancellationToken token)
	{
		_profile = await Task.Run((Func<NeteaseDirectRequestProfile>)NeteaseDirectRequestProfileStore.Load, token).ConfigureAwait(continueOnCapturedContext: false);
		_profileLoadedAt = DateTimeOffset.UtcNow;
	}

	public async Task<NeteaseBoxArenaRecommendation?> ReadAsync(IReadOnlyCollection<string> ids, bool discard, CancellationToken token)
	{
		ArenaDraftNavigationState state = _state;
		if (!long.TryParse(state.DeckId, out var result) || result <= 0 || string.IsNullOrWhiteSpace(state.BattleTag))
		{
			return null;
		}
		bool flag = state.Choices.Count > 0 && state.Choices.All((ArenaDraftChoice c) => c.CardId.StartsWith("HERO_", StringComparison.Ordinal));
		bool flag2 = state.IsRedrafting | discard;
		if (!flag && !flag2 && !MatchesDeck(state, _history))
		{
			return null;
		}
		if (flag2 && !MatchesDeck(state with
		{
			DeckCards = state.RedraftCards,
			DeckCardCount = state.RedraftCards.Sum((ArenaDraftDeckCard c) => c.Count)
		}, _redraftHistory))
		{
			return null;
		}
		byte[] json = (flag2 ? BuildRedraftPayload(state, result, discard, _redraftHistory, _redraftUnknownPrefix, _boxNativeOrder ? _nativeRedraftBaseHistory : null) : BuildPayload(state, _uuid, result, flag, _history, _boxNativeOrder ? _nativeHistory : null));
		using JsonDocument result2 = await SendAsync("arena_draft", null, json, token).ConfigureAwait(continueOnCapturedContext: false);
		if (!string.IsNullOrWhiteSpace(_diagnosticDirectory))
		{
			if (!discard)
			{
				await ReadScoresAsync(ids, token).ConfigureAwait(continueOnCapturedContext: false);
			}
			await Task.Delay(TimeSpan.FromSeconds(2.0), token).ConfigureAwait(continueOnCapturedContext: false);
		}
		JsonElement rootElement = result2.RootElement;
		if (discard)
		{
			IReadOnlyList<string> readOnlyList = AlreadyDiscarded(state, _redraftHistory);
			NeteaseBoxArenaRecommendation neteaseBoxArenaRecommendation = ParseDiscardRecommendation(rootElement, ids.Concat(readOnlyList).ToArray());
			if ((object)neteaseBoxArenaRecommendation == null)
			{
				if (DateTimeOffset.UtcNow >= _nextDiscardFailureLogAt)
				{
					_nextDiscardFailureLogAt = DateTimeOffset.UtcNow.AddSeconds(15.0);
					Log?.Invoke(IsSuccess(rootElement) ? "更强AI2.0 弃牌响应没有可用推荐，稍后重试" : "更强AI2.0 弃牌请求被接口拒绝，稍后重试");
				}
				return null;
			}
			List<string> list = neteaseBoxArenaRecommendation.DiscardCardIds.ToList();
			foreach (string item in readOnlyList)
			{
				list.Remove(item);
			}
			Log?.Invoke("更强AI2.0 直连弃牌推荐：" + string.Join(",", list));
			return neteaseBoxArenaRecommendation with
			{
				DiscardCardIds = list
			};
		}
		if (!IsSuccess(rootElement) || !rootElement.GetProperty("result").TryGetProperty("rec", out var value) || !value.TryGetProperty("choose_recs", out var value2) || value2.ValueKind != JsonValueKind.Array || value2.GetArrayLength() == 0)
		{
			return null;
		}
		string[] array = (from c in value2[0].GetProperty("card_ids").EnumerateArray()
			select c.GetString() ?? "").ToArray();
		if (array.Length == 0 || !ids.Contains(array[0], StringComparer.OrdinalIgnoreCase))
		{
			return null;
		}
		Log?.Invoke("更强AI2.0 直连选牌推荐：" + array[0]);
		return new NeteaseBoxArenaRecommendation(array, Array.Empty<string>(), "", DateTimeOffset.UtcNow, 0, 0uL);
	}

	internal static NeteaseBoxArenaRecommendation? ParseDiscardRecommendation(JsonElement root, IReadOnlyCollection<string> ids)
	{
		if (!IsSuccess(root) || !root.GetProperty("result").TryGetProperty("rec", out var value) || !value.TryGetProperty("discard_recs", out var value2) || value2.ValueKind != JsonValueKind.Array)
		{
			return null;
		}
		foreach (JsonElement item in value2.EnumerateArray())
		{
			if (item.TryGetProperty("card_ids", out var value3) && value3.ValueKind == JsonValueKind.Array)
			{
				string[] array = (from c in value3.EnumerateArray()
					select c.GetString() ?? "").ToArray();
				if (array.Length != 0 && array.All((string id) => ids.Contains(id, StringComparer.OrdinalIgnoreCase)))
				{
					return new NeteaseBoxArenaRecommendation(Array.Empty<string>(), array, "", DateTimeOffset.UtcNow, 0, 0uL);
				}
			}
		}
		return null;
	}

	private static Dictionary<string, int> GetRedraftBaseDeck(ArenaDraftNavigationState state, bool discard, IReadOnlyList<string> added)
	{
		bool flag = discard && state.BaseDeckCards.Count > 0;
		Dictionary<string, int> dictionary = (flag ? state.BaseDeckCards : state.DeckCards).GroupBy((ArenaDraftDeckCard c) => c.CardId, StringComparer.Ordinal).ToDictionary((IGrouping<string, ArenaDraftDeckCard> g) => g.Key, (IGrouping<string, ArenaDraftDeckCard> g) => g.Sum((ArenaDraftDeckCard c) => c.Count), StringComparer.Ordinal);
		if (discard && !flag)
		{
			foreach (string item in added)
			{
				dictionary[item] = dictionary.GetValueOrDefault(item) - 1;
			}
		}
		if (dictionary.Any((KeyValuePair<string, int> p) => p.Value < 0))
		{
			throw new InvalidOperationException("地下竞技场补牌与当前牌组尚未同步");
		}
		return dictionary.Where((KeyValuePair<string, int> p) => p.Value > 0).ToDictionary((KeyValuePair<string, int> p) => p.Key, (KeyValuePair<string, int> p) => p.Value, StringComparer.Ordinal);
	}

	internal static byte[] BuildRedraftPayload(ArenaDraftNavigationState state, long deckId, bool discard, IReadOnlyList<string> added, int unknownPrefix = 0, IReadOnlyList<DraftHistoryCard>? nativeBase = null)
	{
		Dictionary<string, int> redraftBaseDeck = GetRedraftBaseDeck(state, discard, added);
		if (nativeBase != null && !SameCards(nativeBase, redraftBaseDeck))
		{
			throw new InvalidOperationException("更强AI3.0 补牌基础历史与当前牌组尚未同步");
		}
		List<object> list = ((nativeBase == null) ? redraftBaseDeck.OrderBy((KeyValuePair<string, int> p) => p.Key, StringComparer.Ordinal).SelectMany((KeyValuePair<string, int> p) => Enumerable.Range(0, p.Value).Select((Func<int, object>)((int _) => new
		{
			card_id = p.Key,
			draft_round = -1
		}))).ToList() : nativeBase.Select((DraftHistoryCard c) => (!c.IsRedraft) ? ((object)new
		{
			card_id = c.CardId,
			draft_round = c.DraftRound
		}) : ((object)new
		{
			card_id = c.CardId,
			draft_round = c.DraftRound,
			is_redraft = true
		})).ToList());
		list.AddRange(((IEnumerable<string>)added).Select((Func<string, int, object>)((string id, int index) => new
		{
			card_id = id,
			draft_round = ((index < unknownPrefix) ? (-1) : index),
			is_redraft = true
		})));
		Dictionary<string, object> dictionary = new Dictionary<string, object>
		{
			["action_type"] = (discard ? "discard" : "redraft"),
			["wins"] = state.Wins,
			["losses"] = state.Losses,
			["is_underground"] = state.IsUnderground,
			["hero"] = new
			{
				card_id = state.HeroCardId
			},
			["hero_power"] = new
			{
				card_id = state.HeroPowerCardId
			},
			["deck_cards"] = list,
			["choices"] = (discard ? Array.Empty<object>() : (object[])state.Choices.Select((ArenaDraftChoice c) => new
			{
				card_id = c.CardId
			}).ToArray())
		};
		if (discard)
		{
			dictionary["to_be_discarded"] = (from id in AlreadyDiscarded(state, added)
				select new
				{
					card_id = id
				}).ToArray();
		}
		return JsonSerializer.SerializeToUtf8Bytes(new
		{
			uuid = "default_uuid",
			btag = state.BattleTag,
			deck_id = deckId,
			data = dictionary
		});
	}

	private static IReadOnlyList<string> AlreadyDiscarded(ArenaDraftNavigationState state, IReadOnlyList<string> added)
	{
		if (state.BaseDeckCards.Count == 0)
		{
			return Array.Empty<string>();
		}
		Dictionary<string, int> dictionary = state.BaseDeckCards.SelectMany((ArenaDraftDeckCard c) => Enumerable.Repeat(c.CardId, c.Count)).Concat(added).GroupBy((string id) => id, StringComparer.Ordinal)
			.ToDictionary((IGrouping<string, string> g) => g.Key, (IGrouping<string, string> g) => g.Count(), StringComparer.Ordinal);
		foreach (ArenaDraftDeckCard deckCard in state.DeckCards)
		{
			dictionary[deckCard.CardId] = dictionary.GetValueOrDefault(deckCard.CardId) - deckCard.Count;
		}
		if (dictionary.Any((KeyValuePair<string, int> p) => p.Value < 0))
		{
			throw new InvalidOperationException("地下竞技场弃牌状态尚未同步");
		}
		return dictionary.OrderBy((KeyValuePair<string, int> p) => p.Key, StringComparer.Ordinal).SelectMany((KeyValuePair<string, int> p) => Enumerable.Repeat(p.Key, p.Value)).ToArray();
	}

	internal static byte[] BuildPayload(ArenaDraftNavigationState state, string uuid, long deckId, bool hero, IReadOnlyList<string> cards, IReadOnlyList<DraftHistoryCard>? nativeHistory = null)
	{
		return JsonSerializer.SerializeToUtf8Bytes(new
		{
			uuid = uuid,
			btag = state.BattleTag,
			deck_id = deckId,
			data = new
			{
				action_type = (hero ? "pick_hero" : "draft"),
				wins = state.Wins,
				losses = state.Losses,
				is_underground = state.IsUnderground,
				hero = (hero ? null : new
				{
					card_id = state.HeroCardId
				}),
				hero_power = (hero ? null : new
				{
					card_id = state.HeroPowerCardId
				}),
				deck_cards = (nativeHistory ?? cards.Select((string id, int index) => new DraftHistoryCard(id, index + 1)).ToArray()).Select((DraftHistoryCard c) => new
				{
					card_id = c.CardId,
					draft_round = c.DraftRound
				}),
				choices = state.Choices.Select((ArenaDraftChoice c) => new
				{
					card_id = c.CardId
				})
			}
		});
	}

	public async Task<IReadOnlyDictionary<string, int>> ReadScoresAsync(IReadOnlyCollection<string> ids, CancellationToken token)
	{
		bool hero = ids.All((string id) => id.StartsWith("HERO_", StringComparison.Ordinal));
		bool isUnderground = _state.IsUnderground;
		string endpoint = (hero ? "arena_hero_choice_info" : "arena_card_choice_info");
		string gameType = (isUnderground ? "GT_UNDERGROUND_ARENA" : "GT_ARENA");
		IReadOnlyDictionary<string, int> scores = await _scoreCache.ReadAsync(ids, isUnderground, hero, async (IReadOnlyCollection<string> missing, CancellationToken cancellation) =>
		{
			string query = (hero ? "hero_card_list=" : "card_list=") + Uri.EscapeDataString(string.Join(',', missing)) + "&game_type=" + gameType;
			using JsonDocument jsonDocument = await SendAsync(endpoint, query, null, cancellation).ConfigureAwait(continueOnCapturedContext: false);
			return ParseScores(jsonDocument.RootElement, missing, hero);
		}, token).ConfigureAwait(continueOnCapturedContext: false);
		if (!string.IsNullOrWhiteSpace(_diagnosticDirectory))
		{
			Directory.CreateDirectory(_diagnosticDirectory);
			await File.WriteAllTextAsync(Path.Combine(_diagnosticDirectory, $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fffffff}-arena-scores-resolved.json"), JsonSerializer.Serialize(new
			{
				at = DateTimeOffset.UtcNow,
				endpoint = endpoint,
				game_type = gameType,
				ids = ids,
				scores = scores
			}), token).ConfigureAwait(continueOnCapturedContext: false);
		}
		return scores;
	}

	internal static IReadOnlyDictionary<string, int> ParseScores(JsonElement root, IReadOnlyCollection<string> ids, bool hero)
	{
		Dictionary<string, int> dictionary = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
		if (!IsSuccess(root))
		{
			return dictionary;
		}
		foreach (string id in ids)
		{
			if (root.GetProperty("result").TryGetProperty(id, out var value) && value.TryGetProperty(hero ? "win_rate" : "score", out var value2) && int.TryParse(value2.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
			{
				dictionary[id] = (hero ? ((int)Math.Round((double)result / 100.0)) : result);
			}
		}
		return dictionary;
	}

	private async Task<JsonDocument> SendAsync(string endpoint, string? query, byte[]? json, CancellationToken token)
	{
		await _gate.WaitAsync(token).ConfigureAwait(continueOnCapturedContext: false);
		try
		{
			bool flag = !_authentication.Ready;
			if (flag)
			{
				flag = !(await _authentication.TryResumeAsync(LoadProfileAsync, token).ConfigureAwait(continueOnCapturedContext: false));
			}
			if (flag)
			{
				throw new NeteaseDirectAuthenticationException("更强AI2.0 正在自动采集鉴权，等待当前选牌恢复");
			}
			if ((object)_profile == null)
			{
				await LoadProfileAsync(token).ConfigureAwait(continueOnCapturedContext: false);
			}
			NeteaseDirectRequestProfile profile = _profile;
			string text = "https://hs-api.lushi.163.com/hs/" + ((json == null) ? "c/" : "predict/") + endpoint + "?sid=" + Uri.EscapeDataString(profile.Sid);
			using HttpRequestMessage request = new HttpRequestMessage(requestUri: (json != null) ? (text + "&compress=1&client_type=" + Uri.EscapeDataString(profile.ClientType) + "&version=" + Uri.EscapeDataString(profile.Version)) : (text + "&" + query), method: (json == null) ? HttpMethod.Get : HttpMethod.Post)
			{
				Version = HttpVersion.Version11,
				VersionPolicy = HttpVersionPolicy.RequestVersionExact
			};
			request.Headers.TryAddWithoutValidation("User-Agent", profile.UserAgent);
			request.Headers.TryAddWithoutValidation("Cookie", profile.Cookie);
			request.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,en,*");
			if (json != null)
			{
				request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["data"] = EncodeDraftRequest(NeteaseDirectCipher.Apply(NeteaseZlibCodec.Compress(json), profile)) });
			}
			using HttpResponseMessage response = await _http.SendAsync(request, token).ConfigureAwait(continueOnCapturedContext: false);
			if (NeteaseDirectRecommendationSource.IsAuthenticationFailure(response.StatusCode, null))
			{
				throw new NeteaseDirectAuthenticationException("更强AI2.0 选牌鉴权失效，正在自动采集");
			}
			if (!response.IsSuccessStatusCode)
			{
				throw new HttpRequestException($"竞技场直连接口返回 HTTP {(int)response.StatusCode}");
			}
			string text2 = (await response.Content.ReadAsStringAsync(token).ConfigureAwait(continueOnCapturedContext: false)).Trim();
			try
			{
				string text3 = text2.Replace('-', '+').Replace('_', '/');
				JsonDocument document = JsonDocument.Parse(NeteaseDirectCipher.Apply(Convert.FromBase64String(text3.PadRight(text3.Length + (4 - text3.Length % 4) % 4, '=')), profile));
				JsonElement rootElement = document.RootElement;
				if (NeteaseDirectRecommendationSource.IsAuthenticationFailure(response.StatusCode, rootElement.TryGetProperty("msg", out var value) ? value.ToString() : null, (rootElement.TryGetProperty("ret", out var value2) && value2.TryGetInt32(out var value3)) ? value3 : 0))
				{
					document.Dispose();
					throw new NeteaseDirectAuthenticationException("更强AI2.0 选牌接口拒绝当前鉴权，正在自动采集");
				}
				if (!string.IsNullOrWhiteSpace(_diagnosticDirectory))
				{
					Directory.CreateDirectory(_diagnosticDirectory);
					await File.WriteAllTextAsync(Path.Combine(_diagnosticDirectory, $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fffffff}-{endpoint}.json"), JsonSerializer.Serialize(new
					{
						at = DateTimeOffset.UtcNow,
						endpoint = endpoint,
						query = query,
						request = ((json == null) ? ((JsonElement?)null) : JsonSerializer.Deserialize<JsonElement?>(json)),
						response = document.RootElement.Clone()
					}), token).ConfigureAwait(continueOnCapturedContext: false);
				}
				return document;
			}
			catch (Exception ex) when ((ex is JsonException || ex is FormatException) ? true : false)
			{
				throw new NeteaseDirectAuthenticationException("更强AI2.0 共享鉴权响应无效，需要更新鉴权");
			}
		}
		catch (NeteaseDirectAuthenticationException)
		{
			if (_authentication.Ready)
			{
				_authentication.BeginRecovery();
			}
			throw;
		}
		finally
		{
			_gate.Release();
		}
	}

	internal static string EncodeDraftRequest(byte[] encrypted)
	{
		return Convert.ToBase64String(encrypted).Replace('+', '-').Replace('/', '_');
	}

	private static bool IsSuccess(JsonElement root)
	{
		if (root.TryGetProperty("status", out var value) && value.ValueKind == JsonValueKind.True && root.TryGetProperty("result", out var value2))
		{
			return value2.ValueKind == JsonValueKind.Object;
		}
		return false;
	}
}
