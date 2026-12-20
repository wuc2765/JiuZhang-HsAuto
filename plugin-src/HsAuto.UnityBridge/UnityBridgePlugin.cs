using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Assets;
using BepInEx;
using BepInEx.Logging;
using Blizzard.GameService.SDK.Client.Integration;
using Blizzard.T5.Core;
using Blizzard.T5.Game.Spells;
using Blizzard.T5.Logging;
using HarmonyLib;
using Hearthstone.Progression;
using HsAuto.Runtime;
using HsAuto.Security;
using HsAuto.Transport;
using PegasusGame;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace HsAuto.UnityBridge;

[BepInPlugin("local.hsauto.unitybridge", "HsAuto Unity Bridge", "0.9.75")]
public sealed class UnityBridgePlugin : BaseUnityPlugin
{
	private sealed class ConstructedDeckAvailability
	{
		public bool? IsPlayable { get; set; }

		public int? CardCount { get; set; }

		public int? MinimumCardCount { get; set; }

		public int? MaximumCardCount { get; set; }

		public int? UsableCardCount { get; set; }

		public bool CanAutoComplete { get; set; }

		public string Reason { get; set; } = "卡组数据尚未就绪";
	}

	private sealed class DeckCompletion
	{
		public object Deck;

		public object Tray;

		public DateTime StartedAt;

		public bool CallbackFinished;

		public string Error = "";
	}

	internal sealed class JourneySubmission
	{
		public int MissionId { get; set; }

		public string State { get; set; }

		public int NextMissionId { get; set; }

		public long Deadline { get; set; }
	}

	private sealed class MainMenuReadiness
	{
		public bool activeGameplay { get; set; }

		public bool atMainMenu { get; set; }

		public bool startScreen { get; set; }

		public bool startupPending { get; set; }

		public int startupPopupId { get; set; }

		public string startupPopupKind { get; set; } = "";

		public bool ready { get; set; }

		public bool reviewHub { get; set; }

		public string reviewWait { get; set; } = "";

		public bool rewardPending { get; set; }

		public string scene { get; set; } = "";

		public string boxState { get; set; } = "";

		public bool isReturningPlayer { get; set; }

		public string returningPlayerStatus { get; set; } = "";

		public bool returningStartupPending { get; set; }

		public bool setRotationStartupPending { get; set; }

		public int returningWelcomeBannerId { get; set; }

		public string returningStage { get; set; } = "";
	}

	private sealed class DarkmoonClaim
	{
		public object Manager;

		public int BoxId;

		public int PullIndex;

		public long LicenseId;

		public bool PurchaseFinished;

		public bool PullSubmitted;

		public bool AckSubmitted;

		public bool Acknowledged;

		public int RewardId;

		public string Error;

		public Delegate PurchaseListener;

		public Delegate RewardListener;

		public Delegate AckListener;

		public void Purchased(bool ok)
		{
			PurchaseFinished = ok;
			if (!ok)
			{
				Error = "Free pull license was not granted.";
			}
		}

		public void Rewarded(bool ok, int boxId, int rewardId, object rewards)
		{
			if (!ok || boxId != BoxId || rewardId <= 0)
			{
				Error = "Free pull reward was not confirmed.";
			}
			else
			{
				RewardId = rewardId;
			}
		}

		public void Acked(bool ok, int boxId, int rewardId)
		{
			if (!ok || boxId != BoxId || rewardId != RewardId)
			{
				Error = "Free pull acknowledgement failed.";
			}
			else
			{
				Acknowledged = true;
			}
		}

		public void Attach()
		{
			PurchaseListener = Listen("RegisterOnPullPurchaseFinishedListeners", "Purchased");
			RewardListener = Listen("RegisterOnPullRewardedListeners", "Rewarded");
			AckListener = Listen("RegisterOnRewardAcknowledgedListener", "Acked");
		}

		private Delegate Listen(string register, string callback)
		{
			MethodInfo? method = Manager.GetType().GetMethod(register, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			if (method == null)
			{
				throw new MissingMethodException(register);
			}
			Delegate obj = Delegate.CreateDelegate(method.GetParameters()[0].ParameterType, this, GetType().GetMethod(callback));
			method.Invoke(Manager, new object[1] { obj });
			return obj;
		}

		public void Detach()
		{
			Remove("RemoveOnPullPurchaseFinishedListeners", PurchaseListener);
			Remove("RemoveOnPullRewardedListeners", RewardListener);
			Remove("RemoveOnRewardAcknowledgedListener", AckListener);
		}

		private void Remove(string method, Delegate listener)
		{
			if ((object)listener != null)
			{
				Manager.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(Manager, new object[1] { listener });
			}
		}
	}

	private static class SilentEventRewardPresentation
	{
		private static readonly Dictionary<string, object> Claims = new Dictionary<string, object>();

		[ThreadStatic]
		private static int _grantDepth;

		private static bool _installed;

		private static string Key(int id, int level, int paid)
		{
			return $"{id}:{level}:{paid}";
		}

		public static void Track(object track, int id, int level, int paid)
		{
			if (Claims.Count >= 32)
			{
				throw new InvalidOperationException("Too many unconfirmed event rewards.");
			}
			Claims[Key(id, level, paid)] = track;
		}

		public static void Forget(object track, int id, int level, int paid)
		{
			string key = Key(id, level, paid);
			if (Claims.TryGetValue(key, out var value) && value == track)
			{
				Claims.Remove(key);
			}
		}

		public static void EnsureInstalled()
		{
			if (_installed)
			{
				return;
			}
			MethodInfo methodInfo = FindLoadedType("Hearthstone.Progression.RewardTrack")?.GetMethod("HandleRewardGranted", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			MethodInfo methodInfo2 = FindLoadedType("Hearthstone.Progression.RewardPresenter")?.GetMethod("EnqueueReward", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			if (methodInfo == null || methodInfo2 == null)
			{
				throw new MissingMethodException("Silent event reward presentation is unavailable.");
			}
			Harmony harmony = new Harmony("local.hsauto.seasonal-reward-presentation");
			try
			{
				harmony.Patch(methodInfo, new HarmonyMethod(typeof(SilentEventRewardPresentation), "BeginGrant"), null, null, new HarmonyMethod(typeof(SilentEventRewardPresentation), "EndGrant"), null);
				harmony.Patch(methodInfo2, new HarmonyMethod(typeof(SilentEventRewardPresentation), "AllowPresentation"));
				_installed = true;
			}
			catch
			{
				harmony.UnpatchSelf();
				throw;
			}
		}

		private static void BeginGrant(object __instance, int rewardTrackId, int level, object paidType, out int __state)
		{
			__state = _grantDepth;
			if (Claims.TryGetValue(Key(rewardTrackId, level, Convert.ToInt32(paidType)), out var value) && value == __instance)
			{
				_grantDepth++;
			}
		}

		private static void EndGrant(int __state)
		{
			_grantDepth = __state;
		}

		private static bool AllowPresentation()
		{
			return _grantDepth == 0;
		}
	}

	private sealed class StudioDeckNotReadyException : InvalidOperationException
	{
		public bool RequiresMainMenu { get; }

		public StudioDeckNotReadyException(string message, bool requiresMainMenu = false)
			: base(message)
		{
			RequiresMainMenu = requiresMainMenu;
		}

		public BridgeResponse ToResponse()
		{
			return BridgeResponse.Success(new
			{
				ready = false,
				requiresMainMenu = RequiresMainMenu,
				reason = Message
			});
		}
	}

	private sealed class VisualStateCacheEntry
	{
		public DateTimeOffset ExpiresAt { get; }

		public string[] States { get; }

		public VisualStateCacheEntry(DateTimeOffset expiresAt, string[] states)
		{
			ExpiresAt = expiresAt;
			States = states ?? Array.Empty<string>();
		}
	}

	private sealed class CachedMethod
	{
		public MethodInfo Method { get; }

		public CachedMethod(MethodInfo method)
		{
			Method = method;
		}
	}

	private sealed class CachedProperty
	{
		public static readonly CachedProperty Missing = new CachedProperty(null);

		public PropertyInfo Property { get; }

		public CachedProperty(PropertyInfo property)
		{
			Property = property;
		}
	}

	private sealed class CachedField
	{
		public FieldInfo Field { get; }

		public CachedField(FieldInfo field)
		{
			Field = field;
		}
	}

	private sealed class DiagnosticObjectMatch
	{
		public GameObject GameObject { get; }

		public HashSet<string> Reasons { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		public DiagnosticObjectMatch(GameObject gameObject)
		{
			GameObject = gameObject;
		}
	}

	private sealed class QuestStatusItem
	{
		public int QuestId { get; set; }

		public int PoolId { get; set; }

		public string PoolType { get; set; } = "";

		public string Name { get; set; } = "";

		public string Description { get; set; } = "";

		public int Progress { get; set; }

		public int Quota { get; set; }

		public int RerollCount { get; set; }

		public int RewardTrackXp { get; set; }

		public string Status { get; set; } = "";

		public bool IsChainQuest { get; set; }

		public string TimeUntilExpiration { get; set; } = "";
	}

	private sealed class QuestPoolStatusItem
	{
		public int PoolId { get; set; }

		public string PoolType { get; set; } = "";

		public int RerollAvailableCount { get; set; }

		public int SecondsUntilNextGrant { get; set; }

		public int BankedQuestCount { get; set; }
	}

	private sealed class NewcomerPrerequisiteSnapshot
	{
		public bool Supported { get; set; }

		public bool Ready { get; set; }

		public bool LoggedIn { get; set; }

		public bool InGame { get; set; }

		public bool RewardTracksReady { get; set; }

		public bool QuestsReady { get; set; }

		public bool NormalPassUnlocked { get; set; }

		public int ApprenticeTrackCount { get; set; }

		public bool ApprenticeComplete { get; set; }

		public bool ApprenticeRewardsClaimed { get; set; }

		public bool GateReady { get; set; }

		public int NormalRewardUnclaimedCount { get; set; }

		public int NormalRewardClaimableCount { get; set; }

		public bool HasDailyQuest { get; set; }

		public bool HasWeeklyQuest { get; set; }

		public bool GoldAvailable { get; set; }

		public long Gold { get; set; }

		public bool StoreOpen { get; set; }

		public bool GoldPurchasesEnabled { get; set; }

		public bool StoreTransactionInProgress { get; set; }

		public bool BoosterStateReady { get; set; }

		public int TotalTraditionalPacks { get; set; }

		public bool DeckStateReady { get; set; }

		public int ConstructedDeckCount { get; set; }

		public string Reason { get; set; } = "";

		public QuestStatusItem[] Tasks { get; set; } = Array.Empty<QuestStatusItem>();

		public QuestStatusItem[] PrerequisiteTasks { get; set; } = Array.Empty<QuestStatusItem>();

		public NewcomerBoosterStack[] BoosterStacks { get; set; } = Array.Empty<NewcomerBoosterStack>();

		public NewcomerGoldBoosterOffer[] GoldBoosterOffers { get; set; } = Array.Empty<NewcomerGoldBoosterOffer>();
	}

	private sealed class NewcomerBoosterStack
	{
		public int BoosterId { get; set; }

		public int Count { get; set; }

		public int EverGrantedCount { get; set; }

		public string Name { get; set; } = "";

		public int Premium { get; set; }

		public bool IsCatchupPack { get; set; }

		public int LatestExpansionOrder { get; set; }
	}

	private sealed class NewcomerGoldBoosterOffer
	{
		public int BoosterId { get; set; }

		public long PmtProductId { get; set; }

		public string Name { get; set; } = "";

		public long Cost { get; set; }

		public bool CostReady { get; set; }

		public bool CanBuy { get; set; }

		public int Premium { get; set; }

		public bool IsCatchupPack { get; set; }

		public int LatestExpansionOrder { get; set; }
	}

	private sealed class NewcomerLoanerDeckStatus
	{
		public bool Supported { get; set; }

		public bool Ready { get; set; }

		public int StatusValue { get; set; }

		public string Status { get; set; } = "UNKNOWN";

		public bool AlreadyClaimed { get; set; }

		public int ClaimedTemplateId { get; set; } = -1;

		public bool CanClaimNow { get; set; }

		public bool ClaimPending { get; set; }

		public int PendingTemplateId { get; set; }

		public int ShamanTemplateId { get; set; }

		public string ShamanDeckName { get; set; } = "";

		public bool ShamanHasLightningStorm { get; set; }

		public long ClaimedDeckId { get; set; }

		public string ClaimedDeckName { get; set; } = "";

		public bool ClaimedDeckHasLightningStorm { get; set; }

		public string Reason { get; set; } = "";

		public NewcomerLoanerDeckCandidate[] Candidates { get; set; } = Array.Empty<NewcomerLoanerDeckCandidate>();

		public static NewcomerLoanerDeckStatus Unavailable(string reason)
		{
			return new NewcomerLoanerDeckStatus
			{
				Reason = (reason ?? "")
			};
		}
	}

	private sealed class NewcomerLoanerDeckCandidate
	{
		public int TemplateId { get; set; }

		public string Name { get; set; } = "";

		public int ClassId { get; set; }

		public bool HasLightningStorm { get; set; }

		public string[] CardIds { get; set; } = Array.Empty<string>();
	}

	private sealed class NewcomerOwnedDeck
	{
		public long DeckId { get; set; }

		public string Name { get; set; } = "";

		public int ClassId { get; set; }

		public bool HasLightningStorm { get; set; }
	}

	private sealed class NewcomerBoosterMetadata
	{
		public static NewcomerBoosterMetadata Empty { get; } = new NewcomerBoosterMetadata();

		public string Name { get; set; } = "";

		public int Premium { get; set; }

		public bool IsCatchupPack { get; set; }

		public int LatestExpansionOrder { get; set; }
	}

	private sealed class NewcomerCraftingCandidate
	{
		public string CardId { get; set; } = "";

		public string Name { get; set; } = "";

		public object Premium { get; set; }

		public int OwnedCount { get; set; }

		public int BuyValue { get; set; }

		public int SellValue { get; set; }

		public bool OverrideActive { get; set; }

		public int NetDustCost => Math.Max(0, BuyValue - SellValue);
	}

	private sealed class Selector
	{
		public int? InstanceId;

		public string Path;

		public string PathContains;

		public string Name;

		public string NameContains;

		public string Tag;

		public string Component;

		public string TextContains;

		public bool HasExactIdentitySelector
		{
			get
			{
				if (!InstanceId.HasValue)
				{
					return !string.IsNullOrWhiteSpace(Path);
				}
				return true;
			}
		}

		public bool HasComponentSelector => !string.IsNullOrWhiteSpace(Component);

		public static Selector From(string json)
		{
			if (json == null)
			{
				json = "";
			}
			return new Selector
			{
				InstanceId = GetNullableInt(json, "instanceId"),
				Path = GetString(json, "path"),
				PathContains = GetString(json, "pathContains"),
				Name = GetString(json, "name"),
				NameContains = GetString(json, "nameContains"),
				Tag = GetString(json, "tag"),
				Component = GetString(json, "component"),
				TextContains = GetString(json, "textContains")
			};
		}

		public bool Matches(GameObject gameObject, bool componentAlreadyMatched = false)
		{
			if (InstanceId.HasValue && gameObject.GetInstanceID() != InstanceId.Value)
			{
				return false;
			}
			if (!string.IsNullOrWhiteSpace(Path) && !string.Equals(GetPath(gameObject), Path, StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}
			if (!string.IsNullOrWhiteSpace(PathContains) && GetPath(gameObject).IndexOf(PathContains, StringComparison.OrdinalIgnoreCase) < 0)
			{
				return false;
			}
			if (!string.IsNullOrWhiteSpace(Name) && !string.Equals(gameObject.name, Name, StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}
			if (!string.IsNullOrWhiteSpace(NameContains) && gameObject.name.IndexOf(NameContains, StringComparison.OrdinalIgnoreCase) < 0)
			{
				return false;
			}
			if (!string.IsNullOrWhiteSpace(Tag) && !string.Equals(SafeGetTag(gameObject), Tag, StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}
			if (!componentAlreadyMatched && !string.IsNullOrWhiteSpace(Component) && !gameObject.GetComponents<Component>().Any((Component component) => component != null && ComponentTypeMatches(component, Component)))
			{
				return false;
			}
			if (!string.IsNullOrWhiteSpace(TextContains) && GetObjectText(gameObject).IndexOf(TextContains, StringComparison.OrdinalIgnoreCase) < 0)
			{
				return false;
			}
			return true;
		}
	}

	private sealed class MainThreadCall
	{
		private readonly ManualResetEventSlim _finished = new ManualResetEventSlim(initialState: false);

		private readonly long _created = Stopwatch.GetTimestamp();

		private BridgeResponse _response;

		public BridgeRequest Request { get; }

		public bool IsExpired => Stopwatch.GetTimestamp() - _created > Stopwatch.Frequency * 9;

		public MainThreadCall(BridgeRequest request)
		{
			Request = request;
		}

		public void Complete(BridgeResponse response)
		{
			_response = response;
			_finished.Set();
		}

		public void Fail(Exception ex)
		{
			_response = BridgeResponse.Failure(ex.ToString());
			_finished.Set();
		}

		public BridgeResponse Wait()
		{
			if (!_finished.Wait(TimeSpan.FromSeconds(10.0)))
			{
				return BridgeResponse.Failure("Timed out waiting for Unity main thread.");
			}
			return _response;
		}
	}

	private sealed class BridgeRequest
	{
		public string Command { get; set; }

		public string ArgumentsJson { get; set; } = "{}";

		public BridgeRequestAuthentication Authentication { get; set; }

		public static BridgeRequest Parse(string json)
		{
			string text = ExtractObject(json, "authentication");
			return new BridgeRequest
			{
				Command = GetString(json, "command"),
				ArgumentsJson = (ExtractObject(json, "arguments") ?? "{}"),
				Authentication = (string.IsNullOrWhiteSpace(text) ? null : new BridgeRequestAuthentication
				{
					CapabilityToken = GetString(text, "capabilityToken"),
					TimestampUnixMilliseconds = GetLong(text, "timestampUnixMilliseconds", 0L),
					Nonce = GetString(text, "nonce")
				})
			};
		}
	}

	private sealed class RewardTrackReadResult
	{
		public bool Supported;

		public bool LoggedIn;

		public bool RewardTracksReady;

		public string Reason;

		public int TrackCount;

		public int DataModelUnclaimedCount;

		public List<RewardTrackClaimCandidate> Candidates { get; } = new List<RewardTrackClaimCandidate>();

		public List<object> TrackSummaries { get; } = new List<object>();
	}

	private sealed class ConstructedRankReadResult
	{
		public bool Available { get; }

		public string Format { get; }

		public bool IsNewPlayer { get; }

		public bool IsLegend { get; }

		public int LegendRank { get; }

		public int StarLevel { get; }

		public int Stars { get; }

		public int LeagueId { get; }

		public string RankName { get; }

		public string MedalText { get; }

		public string CheatName { get; }

		public string DisplayName { get; }

		public string Reason { get; }

		public ConstructedRankReadResult(bool available, string format, bool isNewPlayer, bool isLegend, int legendRank, int starLevel, int stars, int leagueId, string rankName, string medalText, string cheatName, string displayName, string reason)
		{
			Available = available;
			Format = format;
			IsNewPlayer = isNewPlayer;
			IsLegend = isLegend;
			LegendRank = legendRank;
			StarLevel = starLevel;
			Stars = stars;
			LeagueId = leagueId;
			RankName = rankName;
			MedalText = medalText;
			CheatName = cheatName;
			DisplayName = displayName;
			Reason = reason;
		}

		public static ConstructedRankReadResult Unavailable(string format, string reason)
		{
			return new ConstructedRankReadResult(available: false, format, isNewPlayer: false, isLegend: false, 0, 0, 0, 0, "", "", "", "", reason);
		}
	}

	private sealed class RewardTrackClaimCandidate
	{
		public object Track { get; set; }

		public int TrackId { get; set; }

		public string TrackName { get; set; }

		public string TrackType { get; set; }

		public int CurrentLevel { get; set; }

		public int DataModelUnclaimed { get; set; }

		public int Level { get; set; }

		public int PaidType { get; set; }

		public string PaidTypeName { get; set; }

		public int RewardListId { get; set; }

		public int RewardItemCount { get; set; }

		public int FirstRewardItemAssetId { get; set; }

		public bool ChooseOne { get; set; }

		public bool Random { get; set; }

		public bool Locked { get; set; }

		public bool Owned { get; set; }

		public int StatusValue { get; set; }

		public string Status { get; set; }

		public bool IsClaimable { get; set; }
	}

	private sealed class RewardPopupDismissResult
	{
		public string Kind { get; set; }

		public bool Visible { get; set; }

		public bool Dismissed { get; set; }

		public object Target { get; set; }

		public string Method { get; set; }

		public string Error { get; set; }
	}

	private sealed class SetRotationTransitionResult
	{
		public bool Visible { get; set; }

		public bool Dismissed { get; set; }

		public bool Returned { get; set; }

		public bool Pending { get; set; }

		public bool Failed { get; set; }

		public string Stage { get; set; } = "";

		public string BoxState { get; set; } = "";

		public string TutorialState { get; set; } = "";

		public object Target { get; set; }

		public string Method { get; set; } = "";

		public string Error { get; set; } = "";
	}

	private sealed class MatchmakingUiState
	{
		public GameObject Popup { get; set; }

		public GameObject CancelButton { get; set; }

		public GameObject[] CancelCandidates { get; set; } = Array.Empty<GameObject>();
	}

	private sealed class ConstructedDeckCandidate
	{
		public GameObject GameObject { get; set; }

		public Component Visual { get; set; }

		public int Index { get; set; }

		public int GlobalIndex { get; set; }

		public int PageIndex { get; set; }

		public int PageOrdinal { get; set; }

		public string Name { get; set; }

		public string NormalizedName { get; set; }

		public string Path { get; set; }

		public int InstanceId { get; set; }

		public bool Active { get; set; }

		public bool Selected { get; set; }
	}

	private sealed class ConstructedDeckScanResult
	{
		public bool LeftClaimedLoanerPage { get; set; }

		public List<ConstructedDeckCandidate> Decks { get; } = new List<ConstructedDeckCandidate>();

		public List<int> VisitedPageIndexes { get; } = new List<int>();

		public ConstructedDeckCandidate Target { get; set; }

		public int OriginalPageIndex { get; set; } = -1;

		public int FinalPageIndex { get; set; } = -1;

		public bool ReachedLastPage { get; set; }

		public bool UsedInternalPaging { get; set; }

		public bool RestoredOriginalPage { get; set; }
	}

	private sealed class OwnedConstructedDeckCandidate
	{
		public long Id { get; set; }

		public object Deck { get; set; }

		public object OriginalFormat { get; set; }

		public string Name { get; set; } = "";

		public string FormatType { get; set; } = "";

		public string FormatSource { get; set; } = "";

		public bool IsStandard { get; set; }

		public bool IsWild { get; set; }

		public ConstructedDeckAvailability Availability { get; set; }
	}

	private sealed class BattlegroundsOptionCandidate
	{
		public int Index { get; set; }

		public object Main { get; set; }

		public int OptionType { get; set; }

		public int MainEntityId { get; set; }

		public string MainCardId { get; set; }

		public int ZonePosition { get; set; }

		public string Zone { get; set; }

		public int PlayerId { get; set; }

		public bool IsMagnetic { get; set; }

		public bool IsInteractableObject { get; set; }

		public bool IsValid { get; set; }

		public object PlayError { get; set; }

		public List<BattlegroundsSubOptionCandidate> SubOptions { get; set; }
	}

	private sealed class ConstructedSubOptionCandidate
	{
		public int Index { get; set; }

		public object Part { get; set; }

		public int EntityId { get; set; }

		public string CardId { get; set; }

		public int ZonePosition { get; set; }

		public bool IsValid { get; set; }
	}

	private sealed class BattlegroundsSubOptionCandidate
	{
		public int Index { get; set; }

		public object Part { get; set; }

		public int EntityId { get; set; }

		public string CardId { get; set; }

		public int ZonePosition { get; set; }

		public bool IsValid { get; set; }

		public object PlayError { get; set; }
	}

	private sealed class ResolvedBattlegroundsOptionCandidate
	{
		public BattlegroundsOptionCandidate Source { get; set; }

		public BattlegroundsSubOptionCandidate SubOption { get; set; }

		public int SubOptionIndex { get; set; } = -1;

		public int TargetEntityId { get; set; }

		public string TargetResolution { get; set; }

		public int BoardPosition { get; set; }
	}

	private sealed class BridgeResponse
	{
		public object Experience { get; set; }

		public bool Ok { get; set; }

		public string Error { get; set; }

		public object Data { get; set; }

		public static BridgeResponse Success(object data)
		{
			return new BridgeResponse
			{
				Ok = true,
				Data = data
			};
		}

		public static BridgeResponse Failure(string error)
		{
			return new BridgeResponse
			{
				Ok = false,
				Error = error
			};
		}

		public static BridgeResponse Failure(string error, object data)
		{
			return new BridgeResponse
			{
				Ok = false,
				Error = error,
				Data = data
			};
		}

		public string ToJson()
		{
			Dictionary<string, object> dictionary = new Dictionary<string, object>
			{
				["Ok"] = Ok,
				["Error"] = Error,
				["Data"] = Data
			};
			if (Experience != null)
			{
				dictionary["Experience"] = Experience;
			}
			return LiteJson.Serialize(dictionary);
		}
	}

	private static class LiteJson
	{
		public static string Serialize(object value)
		{
			StringBuilder stringBuilder = new StringBuilder();
			Write(stringBuilder, value);
			return stringBuilder.ToString();
		}

		private static void Write(StringBuilder builder, object value)
		{
			if (value == null)
			{
				builder.Append("null");
				return;
			}
			if (value is string value2)
			{
				WriteString(builder, value2);
				return;
			}
			if (value is bool flag)
			{
				builder.Append(flag ? "true" : "false");
				return;
			}
			if ((value is int || value is long || value is float || value is double || value is decimal) ? true : false)
			{
				builder.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
				return;
			}
			if (value is IDictionary dictionary)
			{
				builder.Append('{');
				bool flag2 = true;
				foreach (DictionaryEntry item in dictionary)
				{
					if (!flag2)
					{
						builder.Append(',');
					}
					flag2 = false;
					WriteString(builder, Convert.ToString(item.Key, CultureInfo.InvariantCulture));
					builder.Append(':');
					Write(builder, item.Value);
				}
				builder.Append('}');
				return;
			}
			if (value is IEnumerable enumerable)
			{
				builder.Append('[');
				bool flag3 = true;
				foreach (object item2 in enumerable)
				{
					if (!flag3)
					{
						builder.Append(',');
					}
					flag3 = false;
					Write(builder, item2);
				}
				builder.Append(']');
				return;
			}
			builder.Append('{');
			PropertyInfo[] array = (from property in value.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public)
				where property.GetIndexParameters().Length == 0
				select property).ToArray();
			for (int num = 0; num < array.Length; num++)
			{
				if (num > 0)
				{
					builder.Append(',');
				}
				WriteString(builder, array[num].Name);
				builder.Append(':');
				Write(builder, array[num].GetValue(value, null));
			}
			builder.Append('}');
		}

		private static void WriteString(StringBuilder builder, string value)
		{
			builder.Append('"');
			string text = value ?? "";
			foreach (char c in text)
			{
				switch (c)
				{
				case '\\':
					builder.Append("\\\\");
					break;
				case '"':
					builder.Append("\\\"");
					break;
				case '\n':
					builder.Append("\\n");
					break;
				case '\r':
					builder.Append("\\r");
					break;
				case '\t':
					builder.Append("\\t");
					break;
				default:
					builder.Append(c);
					break;
				}
			}
			builder.Append('"');
		}
	}

	private sealed class ImportMissingCard
	{
		public string CardId { get; set; }

		public string Name { get; set; }

		public int Count { get; set; }

		public int Owned { get; set; }

		public NewcomerCraftingCandidate Candidate { get; set; }
	}

	private object _lastAcceptedCardReplacement;

	private DateTime _lastApprenticeSkipRequestUtc;

	private DateTime _lastApprenticeGuideClaimUtc;

	private DateTime _lastPostApprenticeQuestRefreshUtc;

	private static readonly FieldInfo DuosMinionViewerField = typeof(TeammateBoardViewer).GetField("m_teammateMinionViewer", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo DuosInitializedField = typeof(TeammateBoardViewer).GetField("m_initialized", BindingFlags.Instance | BindingFlags.NonPublic);

	private readonly BattlegroundsTutorialIdentity _battlegroundsTutorialIdentity = new BattlegroundsTutorialIdentity();

	private int _continuedBattlegroundsTutorialPopupId;

	private readonly Dictionary<long, DeckCompletion> _deckCompletions = new Dictionary<long, DeckCompletion>();

	private readonly Dictionary<int, JourneySubmission> _journeySubmissions = new Dictionary<int, JourneySubmission>();

	private string _pendingMainMenuRewardKey;

	private int _openingBooster;

	private string _openingSessionAccountId;

	private int _openingRemaining;

	private DateTime _nextQuestNoticeProbe;

	private Component _preMatchQuestNotice;

	private Component _dismissedQuestNotice;

	private int _closedReturningWelcomeBannerId;

	private DarkmoonClaim _darkmoonClaim;

	private bool _darkmoonRefreshRequested;

	private Component _closingRotatedBoostersPopup;

	private bool _studioImportPending;

	private string _studioImportError = "";

	private string _studioImportSignature = "";

	private float _studioNextContentsRequest;

	private const string DefaultPipeName = "HsAuto.UnityBridge";

	private const string PluginVersion = "0.9.75";

	private ProcessHumanizedVisuals _humanizedVisuals;

	private MainThreadCall _visualPendingCall;

	private GameObject[] _lastDarkGiftUnselectedObjects = Array.Empty<GameObject>();

	private int[] _lastDarkGiftUnselectedIds = Array.Empty<int>();

	private int _lastDarkGiftChoiceId;

	private int _lastDarkGiftSelectedId;

	private int _lastDarkGiftReadyCount;

	private string _lastDarkGiftSourceCardId = "";

	private const int NewcomerDeckEditQuestId = 666;

	private const int NewcomerOpenPacksQuestId = 663;

	private const int NewcomerPurchasePackQuestId = 662;

	private const int NewcomerControlBoardQuestId = 660;

	private const int NewcomerDisenchantQuestId = 664;

	private const int NewcomerCraftQuestId = 665;

	private const int ShamanClassId = 8;

	private const int MercenariesBoosterId = 629;

	private const string BattlegroundsLobbyRootPath = "/Bacon(Clone)/BaconDisplay/BaconDisplay/Root/PlatformController/BaconLobby_PC/BaconLobby_PC";

	private const string BattlegroundsDuosToggleButtonPath = "/Bacon(Clone)/BaconDisplay/BaconDisplay/Root/BaconDuosToggleButton/BaconDuosToggleButton/ButtonFramed";

	private const int ConstructedDecksPerPage = 9;

	private const int MaxConstructedDeckPages = 64;

	private const BindingFlags InstanceMemberFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

	private const BindingFlags StaticMemberFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

	private static readonly ConcurrentDictionary<string, Type> LoadedTypeCache = new ConcurrentDictionary<string, Type>();

	private static readonly ConcurrentDictionary<string, CachedMethod> ZeroArgMethodCache = new ConcurrentDictionary<string, CachedMethod>();

	private static readonly ConcurrentDictionary<string, CachedMethod> EntityTagMethodCache = new ConcurrentDictionary<string, CachedMethod>();

	private static readonly ConcurrentDictionary<string, int> GameTagValueCache = new ConcurrentDictionary<string, int>();

	private static readonly ConcurrentDictionary<string, string> BattlegroundsCardTextCache = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

	private static readonly ConcurrentDictionary<string, CachedProperty> InstancePropertyCache = new ConcurrentDictionary<string, CachedProperty>();

	private static readonly ConcurrentDictionary<string, CachedField> InstanceFieldCache = new ConcurrentDictionary<string, CachedField>();

	private static readonly ConcurrentDictionary<long, long> RewardTrackMaximumExperienceCache = new ConcurrentDictionary<long, long>();

	private static readonly MethodInfo FindObjectFromInstanceIdMethod = typeof(UnityEngine.Object).GetMethod("FindObjectFromInstanceID", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new Type[1] { typeof(int) }, null);

	private static readonly object GameTagTypeLock = new object();

	private static readonly Dictionary<string, Component> ArenaComponentCache = new Dictionary<string, Component>(StringComparer.Ordinal);

	private static readonly Dictionary<string, VisualStateCacheEntry> ArenaVisualStateCache = new Dictionary<string, VisualStateCacheEntry>(StringComparer.Ordinal);


	private const float BattlegroundsEndGameProbeIntervalSeconds = 2f;

	private static bool _gameTagTypeResolved;

	private static Type _gameTagType;

	private readonly ConcurrentQueue<MainThreadCall> _mainThreadCalls = new ConcurrentQueue<MainThreadCall>();

	private Thread _serverThread;

	private HsAutoProcessLogListener _processLogListener;

	private volatile bool _running;

	private string _pipeName;

	private long _matchFileSnapshots;

	private long _matchFileActions;

	private string _matchFileDirectory;

	private readonly int _gameProcessId = Process.GetCurrentProcess().Id;

	private readonly ConcurrentDictionary<string, long> _acceptedRequestNonces = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);

	private int _matchmakingPopupInstanceId;

	private DateTimeOffset _matchmakingObservedSinceUtc = DateTimeOffset.MinValue;

	private static int _arenaRewardDisabledPackageDisplayId;

	private static DateTimeOffset _arenaRewardPackagesDisabledSinceUtc = DateTimeOffset.MinValue;

	private Component _cachedVisibleBattlegroundsEndGameScreen;

	private float _nextBattlegroundsEndGameProbeAt;

	private bool _runtimeAccelerationTouched;

	private bool _newcomerDeckEditInFlight;

	private int _newcomerPendingPurchaseBoosterId;

	private int _newcomerPendingPurchaseQuestProgress;

	private long _newcomerPendingPurchaseGoldBefore;

	private int _newcomerPendingPurchasePacksBefore;

	private DateTimeOffset _newcomerPendingPurchaseAt = DateTimeOffset.MinValue;

	private int _newcomerPendingOpenBoosterId;

	private int _newcomerPendingOpenQuestProgress;

	private int _newcomerPendingOpenPacksBefore;

	private DateTimeOffset _newcomerPendingOpenAt = DateTimeOffset.MinValue;

	private int _newcomerPendingLoanerTemplateId;

	private DateTimeOffset _newcomerPendingLoanerClaimAt = DateTimeOffset.MinValue;

	private bool _newcomerRewardDrainInFlight;

	private bool _setRotationReturnInFlight;

	private BoxMenuButton _blockedRotationButton;

	private float _blockedRotationSince;

	private DateTimeOffset _newcomerPendingCraftingAt = DateTimeOffset.MinValue;

	private bool _newcomerCraftingInFlight;

	private int _rankedRewardDismissedInstanceId;

	private static readonly CurrencyBalanceReader AccountCurrencyReader = new CurrencyBalanceReader();

	private readonly HashSet<string> _userDeckCraftSubmissions = new HashSet<string>(StringComparer.Ordinal);

	private BridgeResponse ReturnAccountDetailsToMainMenu()
	{
		if (!IsNetworkLoggedIn() || IsActiveGameInProgress())
		{
			return BridgeResponse.Failure("Final account data requires an authenticated client outside gameplay.");
		}
		object obj = InvokeStaticNoArg("SceneMgr", "Get");
		string text = InvokeNoArg(obj, "GetMode")?.ToString() ?? "";
		if (!(text == "HUB") && !(text == "LOGIN"))
		{
			object obj2 = InvokeNoArg(obj, "IsSceneLoaded");
			if (obj2 is bool && (bool)obj2)
			{
				obj2 = InvokeNoArg(obj, "IsTransitionNowOrPending");
				if (obj2 is bool && !(bool)obj2)
				{
					MethodInfo methodInfo = obj?.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).SingleOrDefault((MethodInfo m) => m.Name == "SetNextMode" && m.GetParameters().Length == 5 && m.GetParameters()[0].ParameterType.IsEnum && m.GetParameters()[1].ParameterType.IsEnum && m.GetParameters()[4].ParameterType == typeof(bool));
					if (methodInfo == null)
					{
						return BridgeResponse.Failure("Native main-menu transition is unavailable.");
					}
					ParameterInfo[] parameters = methodInfo.GetParameters();
					methodInfo.Invoke(obj, new object[5]
					{
						Enum.Parse(parameters[0].ParameterType, "HUB"),
						Enum.Parse(parameters[1].ParameterType, "SCENEMGR"),
						null,
						null,
						false
					});
					return BridgeResponse.Success(new
					{
						pending = true,
						returned = true,
						scene = text
					});
				}
			}
		}
		return BridgeResponse.Success(new
		{
			pending = true,
			scene = text
		});
	}

	private static long? ReadArenaTicketInventory()
	{
		if (IsNetworkLoggedIn())
		{
			return AccountInventoryReader.ArenaTickets(InvokeStaticNoArg("NetCache", "Get"), FindLoadedType("NetCache+NetPlayerArenaTickets"));
		}
		return null;
	}

	private static bool? ReadUndergroundArenaUnlockFlag()
	{
		if (IsNetworkLoggedIn())
		{
			return AccountInventoryReader.UndergroundUnlocked(InvokeStaticNoArg("GameSaveDataManager", "Get"));
		}
		return null;
	}

	private static long? ReadCardPackCount()
	{
		if (!IsNetworkLoggedIn())
		{
			return null;
		}
		try
		{
			object obj = InvokeStaticNoArg("NetCache", "Get");
			Type type = FindLoadedType("NetCache+NetCacheBoosters");
			MethodInfo methodInfo = obj?.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo method) => method.Name == "GetNetObject" && method.IsGenericMethodDefinition && method.GetGenericArguments().Length == 1 && method.GetParameters().Length == 0);
			return (InvokeNoArg((type == null) ? null : methodInfo?.MakeGenericMethod(type).Invoke(obj, null), "GetTotalNumBoosters") is int num && num >= 0) ? new long?(num) : ((long?)null);
		}
		catch
		{
			return null;
		}
	}

	private static object GetCardReplacementManager()
	{
		return ReadMember(InvokeStaticNoArg("PopupDisplayManager", "Get"), "m_redundantNDERerollPopups");
	}

	private static Component FindCardReplacementPopup()
	{
		Component component = ReadMember(GetCardReplacementManager(), "m_currentPopupComponent") as Component;
		if (!(component != null) || !(component.gameObject != null) || !component.gameObject.activeInHierarchy || !(component.GetType().Name == "RedundantNDEPopup"))
		{
			return null;
		}
		return component;
	}

	private RewardPopupDismissResult TryAcceptCardReplacementPopup()
	{
		RewardPopupDismissResult rewardPopupDismissResult = new RewardPopupDismissResult
		{
			Kind = "RedundantNDEPopup"
		};
		if (IsActiveGameInProgress())
		{
			return rewardPopupDismissResult;
		}
		Component component = FindCardReplacementPopup();
		if (component == null)
		{
			return rewardPopupDismissResult;
		}
		rewardPopupDismissResult.Visible = true;
		if (_lastAcceptedCardReplacement == component)
		{
			return rewardPopupDismissResult;
		}
		if (!(ReadMember(component, "RerollSelected") is Delegate))
		{
			return rewardPopupDismissResult;
		}
		MethodInfo methodInfo = component.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).SingleOrDefault((MethodInfo method) => method.Name == "OnRerollSelected" && method.GetParameters().Length == 1 && method.GetParameters()[0].ParameterType.Name == "UIEvent");
		if (methodInfo == null)
		{
			return rewardPopupDismissResult;
		}
		try
		{
			methodInfo.Invoke(component, new object[1]);
			_lastAcceptedCardReplacement = component;
			rewardPopupDismissResult.Dismissed = true;
			rewardPopupDismissResult.Method = "RedundantNDEPopup.OnRerollSelected(UIEvent)";
			rewardPopupDismissResult.Target = Describe(component.gameObject, includeComponents: false);
			Logger.LogInfo("Selected card replacement via RedundantNDEPopup.OnRerollSelected.");
		}
		catch (Exception ex)
		{
			rewardPopupDismissResult.Error = ex.InnerException?.Message ?? ex.Message;
		}
		return rewardPopupDismissResult;
	}

	private BridgeResponse ClaimAchievements(BridgeRequest request)
	{
		Stopwatch stopwatch = Stopwatch.StartNew();
		try
		{
			object instance = InvokeStaticNoArg("SceneMgr", "Get");
			string text = InvokeNoArg(instance, "GetMode")?.ToString() ?? "";
			if (IsActiveGameInProgress() || TryInvokeBool(InvokeStaticNoArg("GameMgr", "Get"), "IsFindingGame") || TryInvokeBool(instance, "IsInGame") || TryInvokeBool(instance, "IsDoingSceneDrivenTransition"))
			{
				return BridgeResponse.Success(new
				{
					unsafeToStart = true,
					scene = text
				});
			}
			if (text != "TOURNAMENT" && text != "BACON" && text != "DRAFT")
			{
				return BridgeResponse.Success(new
				{
					unsafeToStart = true,
					scene = text
				});
			}
			if (!IsNetworkLoggedIn())
			{
				return BridgeResponse.Failure("Achievement state requires a logged-in account.");
			}
			object manager = InvokeStaticNoArg("Hearthstone.Progression.AchievementManager", "Get");
			IEnumerable enumerable = ReadMember(manager, "m_playerState") as IEnumerable;
			IDictionary claiming = ReadMember(manager, "m_claimingAchievements") as IDictionary;
			if (enumerable == null || claiming == null)
			{
				return BridgeResponse.Failure("Achievement state is not ready.");
			}
			object[] source = (from object item in enumerable
				where item != null && ReadIntMember(item, "get_Status", 0) == 2
				select item).ToArray();
			int num = source.Count((object item) => claiming.Contains(ReadIntMember(item, "get_AchievementId", 0)));
			object obj = InvokeNoArg(manager, "GetRewardPresenter");
			object obj2 = InvokeNoArg(InvokeStaticNoArg("Hearthstone.Progression.RewardTrackManager", "Get"), "GetRewardPresenter");
			bool flag = TryInvokeBool(obj2, "HasReward") || TryInvokeBool(obj2, "IsShowingReward");
			object cardReplacementManager = GetCardReplacementManager();
			bool flag2 = GetBool(request.ArgumentsJson, "dryRun", defaultValue: false);
			RewardPopupDismissResult rewardPopupDismissResult = DismissPreMatchQuestNotice(flag2);
			RewardPopupDismissResult rewardPopupDismissResult2 = ((flag2 || rewardPopupDismissResult.Visible) ? new RewardPopupDismissResult() : TryAcceptCardReplacementPopup());
			RewardPopupDismissResult rewardPopupDismissResult3 = ((flag2 || rewardPopupDismissResult.Visible || rewardPopupDismissResult2.Visible) ? new RewardPopupDismissResult() : DismissRewardScrollPopupCore(requireInitialized: true));
			object instance2 = ReadMember(cardReplacementManager, "m_rewardPresenter");
			int num2;
			if (!(ReadMember(cardReplacementManager, "m_currentPopup") is UnityEngine.Object obj3) || !(obj3 != null))
			{
				object obj4 = ReadMember(cardReplacementManager, "m_isResultDisplaying");
				num2 = ((obj4 is bool && (bool)obj4) ? 1 : 0);
			}
			else
			{
				num2 = 1;
			}
			bool flag3 = (byte)num2 != 0;
			int num3;
			if (!(TryInvokeBool(cardReplacementManager, "IsWaitingToShow") | flag3))
			{
				ICollection obj5 = ReadMember(cardReplacementManager, "m_rerollResults") as ICollection;
				if ((obj5 == null || obj5.Count <= 0) && !rewardPopupDismissResult2.Visible && !TryInvokeBool(instance2, "IsShowingReward"))
				{
					num3 = (TryInvokeBool(instance2, "HasReward") ? 1 : 0);
					goto IL_02e6;
				}
			}
			num3 = 1;
			goto IL_02e6;
			IL_02e6:
			bool flag4 = (byte)num3 != 0;
			int num4 = Math.Min(Math.Max(0, 8 - num), Math.Max(0, GetInt(request.ArgumentsJson, "maxClaims", 8)));
			if ((rewardPopupDismissResult.Visible | flag4 | flag) || rewardPopupDismissResult3.Visible || TryInvokeBool(obj, "HasReward") || TryInvokeBool(obj, "IsShowingReward"))
			{
				num4 = 0;
			}
			object[] array = (from item in source
				select InvokeIntArgObject(manager, "GetAchievementDataModel", ReadIntMember(item, "get_AchievementId", 0)) into item
				where item != null
				select item).ToArray();
			List<object> list = new List<object>();
			List<object> list2 = new List<object>();
			List<int> skipped = new List<int>();
			MethodInfo method = manager.GetType().GetMethod("ClaimAchievementReward", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new Type[2]
			{
				typeof(int),
				typeof(int)
			}, null);
			MethodInfo methodInfo = manager.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo methodInfo2) => methodInfo2.Name == "LoadReward" && methodInfo2.GetParameters().Length == 1);
			if (method == null || methodInfo == null || obj == null)
			{
				return BridgeResponse.Failure("Achievement reward methods are unavailable.");
			}
			object[] array2 = array;
			bool flag6 = default;
			foreach (object obj6 in array2)
			{
				int num6 = ReadIntMember(obj6, "get_ID", 0);
				if (num6 <= 0 || ReadBoolFromGetter(obj6, "get_IsLocked"))
				{
					skipped.Add(num6);
				}
				else
				{
					if (claiming.Contains(num6))
					{
						continue;
					}
					if (!flag2 && list.Count >= num4)
					{
						break;
					}
					methodInfo.Invoke(manager, new object[1] { obj6 });
					object instance3 = InvokeNoArg(obj6, "get_RewardList");
					bool flag5 = ReadBoolFromGetter(instance3, "get_ChooseOne");
					int num7 = 0;
					if (flag5)
					{
						IEnumerable obj7 = InvokeNoArg(instance3, "get_Items") as IEnumerable;
						IEnumerable<object> obj8 = ((obj7 != null) ? obj7.Cast<object>() : null);
						num7 = ReadIntMember((obj8 != null) ? obj8.FirstOrDefault((object item) => item != null && !ReadBoolFromGetter(item, "get_IsClaimed") && ReadIntMember(item, "get_AssetId", 0) > 0 && IsAchievementRewardItemSelectable(item)) : null, "get_AssetId", 0);
						list2.Add(new
						{
							achievementId = num6,
							choiceId = num7
						});
						if (num7 <= 0)
						{
							skipped.Add(num6);
							continue;
						}
					}
					int num8;
					if (!flag2)
					{
						object obj4 = method.Invoke(manager, new object[2] { num6, num7 });
						if (obj4 is bool)
						{
							flag6 = (bool)obj4;
							num8 = 1;
						}
						else
						{
							num8 = 0;
						}
					}
					else
					{
						num8 = 0;
					}
					if (((uint)num8 & (flag6 ? 1u : 0u)) != 0)
					{
						list.Add(new
						{
							achievementId = num6,
							choiceId = num7
						});
					}
				}
			}
			bool flag7 = rewardPopupDismissResult.Dismissed || rewardPopupDismissResult2.Dismissed || rewardPopupDismissResult3.Dismissed;
			if (!flag2 && !rewardPopupDismissResult.Visible && !flag3 && !TryInvokeBool(instance2, "IsShowingReward") && !rewardPopupDismissResult3.Visible && !TryInvokeBool(obj, "IsShowingReward") && !TryInvokeBool(obj2, "IsShowingReward"))
			{
				object obj9;
				if (TryInvokeBool(obj2, "HasReward"))
				{
					obj9 = obj2;
				}
				else
				{
					obj9 = (TryInvokeBool(obj, "HasReward") ? obj : null);
				}
				obj9?.GetType().GetMethod("ShowNextReward", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new Type[1] { typeof(Action) }, null)?.Invoke(obj9, new object[1]);
			}
			bool flag8 = TryInvokeBool(obj, "HasReward");
			bool flag9 = TryInvokeBool(obj, "IsShowingReward");
			bool flag10 = ((rewardPopupDismissResult.Visible | flag4 | flag) || rewardPopupDismissResult3.Visible) | flag8 | flag9;
			bool cleanupPending = flag10 || num + list.Count > 0;
			string awaitingOnly = null;
			if (!flag2 && !flag10 && !flag7 && list.Count == 0 && num > 0 && array.Length - skipped.Count == num && !GameUtils.IsAnyTransitionActive())
			{
				PopupDisplayManager popupDisplay = PopupDisplayManager.Get();
				if (popupDisplay != null && !popupDisplay.IsShowing)
				{
					DialogManager dialogManager = DialogManager.Get();
					if (dialogManager != null && !dialogManager.ShowingDialog())
					{
						object loadingDialog = ReadMember(dialogManager, "m_loadingDialog");
						if (loadingDialog is bool loading && !loading)
						{
							int[] awaitingIds = (from id in (from item in array
									select ReadIntMember(item, "get_ID", 0) into id
									where id > 0 && !skipped.Contains(id) && claiming.Contains(id)
									select id).Distinct()
								orderby id
								select id).ToArray();
							if (awaitingIds.Length == num)
							{
								awaitingOnly = text + ":" + string.Join(",", awaitingIds);
							}
						}
					}
				}
			}
			return BridgeResponse.Success(new
			{
				scene = text,
				dryRun = flag2,
				pendingCount = array.Length - skipped.Count,
				claimedCount = list.Count,
				claimed = list.ToArray(),
				choices = list2.ToArray(),
				pending = (flag2 ? array.Select((object item) => new
				{
					id = ReadIntMember(item, "get_ID", 0),
					locked = ReadBoolFromGetter(item, "get_IsLocked"),
					points = ReadIntMember(item, "get_Points", 0)
				}).ToArray() : null),
				rewardQueue = flag8,
				showingReward = flag9,
				awaitingOnly = awaitingOnly,
				replacementPending = flag4,
				replacementAccepted = rewardPopupDismissResult2.Dismissed,
				replacementError = rewardPopupDismissResult2.Error,
				questNoticeVisible = rewardPopupDismissResult.Visible,
				questNoticeDismissed = rewardPopupDismissResult.Dismissed,
				questNoticeError = rewardPopupDismissResult.Error,
				rewardScrollVisible = rewardPopupDismissResult3.Visible,
				levelRewardPending = flag,
				rewardScrollError = rewardPopupDismissResult3.Error,
				skipped = skipped.ToArray(),
				inFlightCount = num + list.Count,
				nativeClaimingCount = claiming.Count,
				cleanupPending = cleanupPending,
				popupDismissed = flag7,
				elapsedMs = stopwatch.ElapsedMilliseconds
			});
		}
		catch (Exception ex)
		{
			return BridgeResponse.Failure((ex is TargetInvocationException && ex.InnerException != null) ? ex.InnerException.Message : ex.Message);
		}
	}

	private static bool IsAchievementRewardItemSelectable(object item)
	{
		int value = ReadIntMember(item, "get_AssetId", 0);
		Type type = FindLoadedType("GameDbf");
		object obj = InvokeIntArgObject(type?.GetField("RewardItem", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null) ?? type?.GetProperty("RewardItem", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null, null), "GetRecord", value);
		if (obj != null)
		{
			return !IsRewardItemAlreadyOwned(obj);
		}
		return false;
	}

	private BridgeResponse AnniversaryRewardCleanup(BridgeRequest request)
	{
		object instance = InvokeStaticNoArg("SceneMgr", "Get");
		string text = InvokeNoArg(instance, "GetMode")?.ToString() ?? "";
		if ((text != "HUB" && text != "TOURNAMENT" && text != "BACON" && text != "DRAFT") || IsActiveGameInProgress() || TryInvokeBool(InvokeStaticNoArg("GameMgr", "Get"), "IsFindingGame") || TryInvokeBool(instance, "IsInGame") || TryInvokeBool(instance, "IsDoingSceneDrivenTransition"))
		{
			return BridgeResponse.Success(new
			{
				unsafeToStart = true
			});
		}
		if (SeasonalRequestExpired(request))
		{
			return BridgeResponse.Success(new
			{
				expired = true
			});
		}
		if (!IsNetworkLoggedIn())
		{
			return BridgeResponse.Success(new
			{
				ready = false
			});
		}
		if (!GetBool(request.ArgumentsJson, "dismiss", defaultValue: false))
		{
			return BridgeResponse.Success(new
			{
				ready = true
			});
		}
		RewardPopupDismissResult rewardPopupDismissResult = DismissRewardScrollPopupCore(requireInitialized: true);
		if (!rewardPopupDismissResult.Visible)
		{
			rewardPopupDismissResult = DismissCardBackRewardPopupCore();
		}
		if (!rewardPopupDismissResult.Visible)
		{
			rewardPopupDismissResult = DismissBoosterPackRewardPopupCore();
		}
		if (!rewardPopupDismissResult.Visible)
		{
			rewardPopupDismissResult = DismissForgotRewardsPopupCore();
		}
		if (!rewardPopupDismissResult.Visible)
		{
			rewardPopupDismissResult = DismissGenericRewardPopupCore();
		}
		return BridgeResponse.Success(new
		{
			ready = true,
			pending = (rewardPopupDismissResult.Visible || rewardPopupDismissResult.Dismissed),
			dismissed = rewardPopupDismissResult.Dismissed,
			kind = (rewardPopupDismissResult.Kind ?? "")
		});
	}

	private BridgeResponse SkipCompletedApprentice(BridgeRequest request)
	{
		object instance = InvokeStaticNoArg("SceneMgr", "Get");
		string text = InvokeNoArg(instance, "GetMode")?.ToString() ?? "";
		object obj = InvokeStaticNoArg("RankMgr", "Get");
		object obj2;
		if (_lastApprenticeSkipRequestUtc != default(DateTime) && IsNetworkLoggedIn())
		{
			obj2 = ReadMember(obj, "m_receivedSkipApprenticeResponse");
			if (obj2 is bool && (bool)obj2)
			{
				return BridgeResponse.Success(new
				{
					ready = true,
					restartRequired = true,
					skipServerConfirmed = true,
					scene = text,
					reason = "服务器已确认跳过学徒及前置任务，重启本账号完成登录交接"
				});
			}
		}
		if (IsActiveGameInProgress())
		{
			GameObject gameObject = GameObject.Find("/BaseUI(Clone)/BnetBar/SkipTutButton/SkipTutButton");
			object instance2 = InvokeStaticNoArg("GameMgr", "Get");
			string text2 = InvokeNoArg(instance2, "GetGameType")?.ToString() ?? "";
			bool flag = (gameObject != null && gameObject.activeInHierarchy) || (text2 == "GT_TUTORIAL" && TryInvokeBool(instance2, "IsTraditionalTutorial"));
			return BridgeResponse.Success(new
			{
				ready = (flag || (text2.Length > 0 && text2 != "GT_UNKNOWN")),
				unsafeToStart = true,
				activeGameplay = true,
				initialTutorial = flag,
				scene = text,
				gameType = text2,
				reason = (flag ? "原生初始教学已确认，优先接管新手教程" : "保留当前对局，赛后复核学徒状态")
			});
		}
		bool flag2 = IsNetworkLoggedIn();
		object rewardTrackManager;
		object obj4;
		bool flag3;
		bool flag4;
		int num;
		bool flag5;
		bool flag6;
		bool flag7;
		bool flag8;
		object questManager;
		int num2;
		if (flag2 && (!(text != "HUB") || !(text != "TOURNAMENT") || !(text != "BACON") || !(text != "DRAFT")))
		{
			obj2 = InvokeNoArg(instance, "IsSceneLoaded");
			if (obj2 is bool && (bool)obj2)
			{
				obj2 = InvokeNoArg(instance, "IsTransitionNowOrPending");
				if (obj2 is bool && !(bool)obj2)
				{
					obj2 = InvokeNoArg(InvokeStaticNoArg("GameMgr", "Get"), "IsFindingGame");
					if (obj2 is bool && !(bool)obj2)
					{
						object obj3 = InvokeStaticNoArg("GameSaveDataManager", "Get");
						Type type = FindLoadedType("GameSaveKeyId");
						rewardTrackManager = GetRewardTrackManager();
						obj4 = InvokeStaticNoArg("Hearthstone.Progression.TavernGuideManager", "Get");
						if (obj3 != null && !(type == null) && rewardTrackManager != null && obj != null && obj4 != null)
						{
							obj2 = StudioCall(obj3, "IsDataReady", Enum.ToObject(type, 671));
							if (obj2 is bool && (bool)obj2)
							{
								obj2 = InvokeNoArg(rewardTrackManager, "get_HasReceivedRewardTracksFromServer");
								if (obj2 is bool && (bool)obj2)
								{
									obj2 = InvokeStaticNoArg("GameUtils", "HasCompletedApprentice");
									flag3 = obj2 is bool && (bool)obj2;
									obj2 = InvokeNoArg(obj, "get_IsWaitingForApprenticeComplete");
									flag4 = obj2 is bool && (bool)obj2;
									num = ReadIntValue(InvokeNoArg(rewardTrackManager, "GetApprenticeTrackLevel"), 0);
									obj2 = InvokeNoArg(rewardTrackManager, "IsApprenticeTrackReady");
									flag5 = obj2 is bool && (bool)obj2;
									obj2 = InvokeNoArg(rewardTrackManager, "HasAnyUnclaimedApprenticeRewards");
									flag6 = obj2 is bool && !(bool)obj2;
									obj2 = InvokeNoArg(obj4, "HasUnclaimedSetReward");
									flag7 = obj2 is bool && !(bool)obj2;
									obj2 = InvokeStaticNoArg("GameUtils", "CanSkipApprentice");
									flag8 = obj2 is bool && (bool)obj2;
									questManager = GetQuestManager();
									if (ReadMemberAsBool(questManager, "HasReceivedQuestStatesFromServer", defaultValue: false))
									{
										obj2 = ReadMember(obj4, "m_hasReceivedInitialQuestUpdate");
										if (obj2 is bool && (bool)obj2)
										{
											obj2 = ReadMember(obj4, "m_hasReceivedInitialClientState");
											num2 = ((obj2 is bool && (bool)obj2) ? 1 : 0);
											goto IL_0421;
										}
									}
									num2 = 0;
									goto IL_0421;
								}
							}
						}
						return BridgeResponse.Success(new
						{
							ready = false,
							reason = "等待学徒通行证和毕业标记加载"
						});
					}
				}
			}
		}
		return BridgeResponse.Success(new
		{
			ready = false,
			unsafeToStart = true,
			scene = text,
			waitingForGameExit = (flag2 && text == "GAMEPLAY"),
			reason = "等待对局外界面稳定"
		});
		IL_0421:
		bool flag9 = (byte)num2 != 0;
		if (!flag9)
		{
			return BridgeResponse.Success(new
			{
				ready = false,
				reason = "等待前置任务及整组奖励状态加载"
			});
		}
		QuestStatusItem[] source = ReadActiveQuestDataModels(questManager);
		bool flag10 = source.Any((QuestStatusItem task) => task.PoolType == "DAILY");
		bool flag11 = source.Any((QuestStatusItem task) => task.PoolType == "WEEKLY");
		obj2 = InvokeNoArg(obj4, "IsTavernGuideActive");
		bool flag12 = obj2 is bool && (bool)obj2;
		int[] array = (from task in source
			where IsNewcomerPrerequisiteQuest(task.QuestId)
			select task.QuestId).ToArray();
		bool flag13 = EnumerateRewardTracks(rewardTrackManager).Any((object track) =>
		{
			object instance4 = InvokeNoArg(track, "get_TrackDataModel");
			return ReadIntMember(instance4, "get_RewardTrackType", 0) == 1 && ReadIntMember(track, "get_RewardTrackId", 0) > 0 && ReadMemberAsInt(instance4, "Level", 0) > 0;
		});
		bool flag14 = (flag3 & flag13 & flag9 & flag7) && !flag12;
		bool flag15 = flag3 & flag13 & flag12;
		bool flag16 = ApprenticeSkipPolicy.CanRequest(flag3, flag13, flag12, flag5, num, flag6, flag7, flag8);
		bool flag17 = false;
		bool flag18 = false;
		bool flag19 = false;
		string text3 = null;
		if ((flag3 || ((flag5 && num >= 25) & flag6)) && !flag7 && !flag4 && !GetBool(request.ArgumentsJson, "dryRun", defaultValue: false) && DateTime.UtcNow - _lastApprenticeGuideClaimUtc >= TimeSpan.FromSeconds(10.0))
		{
			BridgeResponse bridgeResponse = ClaimNewcomerTavernGuideRewards(new BridgeRequest
			{
				Command = "claimNewcomerTavernGuideRewards",
				ArgumentsJson = "{\"maxClaims\":1}"
			});
			int num3;
			if (bridgeResponse.Ok)
			{
				obj2 = ReadMember(bridgeResponse.Data, "requestSubmitted");
				num3 = ((obj2 is bool && (bool)obj2) ? 1 : 0);
			}
			else
			{
				num3 = 0;
			}
			flag18 = (byte)num3 != 0;
			if (!bridgeResponse.Ok)
			{
				text3 = bridgeResponse.Error;
			}
			_lastApprenticeGuideClaimUtc = DateTime.UtcNow;
		}
		if ((flag3 & flag13) && !flag12 && (!flag10 || !flag11) && !flag4 && !GetBool(request.ArgumentsJson, "dryRun", defaultValue: false) && DateTime.UtcNow - _lastPostApprenticeQuestRefreshUtc >= TimeSpan.FromSeconds(20.0))
		{
			object instance3 = InvokeStaticNoArg("Network", "Get");
			flag19 = TryInvokeZeroArgMethod(instance3, "CheckForNewQuests", out var methodName, out var error);
			TryInvokeZeroArgMethod(instance3, "CheckForExpiredQuests", out error, out methodName);
			_lastPostApprenticeQuestRefreshUtc = DateTime.UtcNow;
		}
		if (flag16 && !flag4 && !GetBool(request.ArgumentsJson, "dryRun", defaultValue: false) && DateTime.UtcNow - _lastApprenticeSkipRequestUtc >= TimeSpan.FromSeconds(15.0))
		{
			StudioCall(obj, "RequestSkipApprentice");
			_lastApprenticeSkipRequestUtc = DateTime.UtcNow;
			obj2 = InvokeNoArg(obj, "get_IsWaitingForApprenticeComplete");
			flag17 = obj2 is bool && (bool)obj2;
			flag4 |= flag17;
		}
		bool completed = flag3;
		bool waiting = flag4;
		int level = num;
		bool trackReady = flag5;
		bool rewardsClaimed = flag6;
		bool guideRewardsClaimed = flag7;
		bool canSkip = flag8;
		bool eligible = flag16;
		bool submitted = flag17;
		bool guideClaimSubmitted = flag18;
		string guideClaimError = text3;
		bool normalQuestRefreshSubmitted = flag19;
		bool normalPassUnlocked = flag13;
		bool questsReady = flag9;
		bool hasDailyQuest = flag10;
		bool hasWeeklyQuest = flag11;
		bool guideActive = flag12;
		int[] prerequisiteQuestIds = array;
		bool normalModeReady = flag14;
		bool needsGuideSkip = flag15;
		string method = (flag17 ? "RankMgr.RequestSkipApprentice" : "");
		string reason;
		if (flag4)
		{
			reason = "等待服务器确认跳过学徒阶段";
		}
		else if (flag14)
		{
			reason = "服务器已确认学徒、前置奖励和普通通行证交接完成";
		}
		else if (flag3)
		{
			reason = "普通通行证已开启，领取已有前置奖励后跳过酒馆指南";
		}
		else if (!flag5 || num < 25)
		{
			reason = "学徒通行证尚未达到25级";
		}
		else
		{
			reason = ((!flag6 || !flag7) ? "学徒奖励尚未全部领取" : "等待跳过学徒阶段");
		}
		return BridgeResponse.Success(new
		{
			ready = true,
			completed = completed,
			waiting = waiting,
			level = level,
			trackReady = trackReady,
			rewardsClaimed = rewardsClaimed,
			guideRewardsClaimed = guideRewardsClaimed,
			canSkip = canSkip,
			eligible = eligible,
			submitted = submitted,
			guideClaimSubmitted = guideClaimSubmitted,
			guideClaimError = guideClaimError,
			normalQuestRefreshSubmitted = normalQuestRefreshSubmitted,
			normalPassUnlocked = normalPassUnlocked,
			questsReady = questsReady,
			hasDailyQuest = hasDailyQuest,
			hasWeeklyQuest = hasWeeklyQuest,
			guideActive = guideActive,
			prerequisiteQuestIds = prerequisiteQuestIds,
			normalModeReady = normalModeReady,
			needsGuideSkip = needsGuideSkip,
			method = method,
			reason = reason
		});
	}

	private static bool? ReadUndergroundArenaUnlocked()
	{
		if (!IsNetworkLoggedIn())
		{
			return null;
		}
		object obj = InvokeStaticNoArg("GameSaveDataManager", "Get");
		MethodInfo methodInfo = obj?.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo m) => m.Name == "IsDataReady" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.IsEnum);
		if (methodInfo == null)
		{
			return null;
		}
		try
		{
			object obj2 = methodInfo.Invoke(obj, new object[1] { Enum.Parse(methodInfo.GetParameters()[0].ParameterType, "PLAYER_FLAGS") });
			if (!(obj2 is bool) || !(bool)obj2)
			{
				return null;
			}
		}
		catch
		{
			return null;
		}
		MethodInfo methodInfo2 = FindLoadedType("GameModeUtils")?.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo m) => m.Name == "HasUnlockedMode" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.IsEnum);
		if (methodInfo2 == null)
		{
			return null;
		}
		try
		{
			return methodInfo2.Invoke(null, new object[1] { Enum.Parse(methodInfo2.GetParameters()[0].ParameterType, "UNDERGROUND_ARENA") }) as bool?;
		}
		catch
		{
			return null;
		}
	}

	private static BridgeResponse ArenaDeckCardGroup(BridgeRequest request)
	{
		object instance = InvokeMethodWithSingleBool(InvokeStaticNoArg("DraftManager", "Get"), "GetDraftDeck", GetBool(request.ArgumentsJson, "underground", defaultValue: false));
		IEnumerable obj = InvokeNoArg(instance, "GetSlots") as IEnumerable;
		KeyValuePair<string, int>[] source = ((obj != null) ? (from object slot in obj
			where slot != null
			select new KeyValuePair<string, int>(ReadMember(slot, "CardID")?.ToString() ?? "", ReadIntValue(ReadMember(slot, "Count"), 0)) into slot
			where slot.Key.Length > 0 && slot.Value > 0
			select slot).OrderBy((KeyValuePair<string, int> slot) => slot.Key, StringComparer.Ordinal).ToArray() : null) ?? Array.Empty<KeyValuePair<string, int>>();
		int num = source.Sum((KeyValuePair<string, int> s) => s.Value);
		if (num != 30)
		{
			return BridgeResponse.Failure("Arena deck is not complete.");
		}
		List<string> list = new List<string>();
		if (InvokeNoArg(instance, "GetAllSideboards") is IDictionary dictionary)
		{
			foreach (DictionaryEntry item in dictionary)
			{
				if (!(InvokeNoArg(item.Value, "GetSlots") is IEnumerable enumerable))
				{
					continue;
				}
				foreach (object item2 in enumerable)
				{
					string text = ReadMember(item2, "CardID")?.ToString() ?? "";
					int num2 = ReadIntValue(ReadMember(item2, "Count"), 0);
					if (text.Length > 0 && num2 > 0)
					{
						list.Add($"{item.Key}+{text}:{num2}");
					}
				}
			}
		}
		string text2 = string.Join(",", source.Select((KeyValuePair<string, int> s) => $"{s.Key}:{s.Value}"));
		if (list.Count > 0)
		{
			text2 = text2 + "|" + string.Join(",", list.OrderBy((string s) => s, StringComparer.Ordinal));
		}
		return BridgeResponse.Success(new
		{
			deckSize = num,
			cardGroup = text2
		});
	}

	private static bool IsArenaSceneReady(Component manager)
	{
		string reason;
		return IsArenaSceneReady(manager, out reason);
	}

	private static bool IsArenaSceneReady(Component manager, out string reason)
	{
		object instance = InvokeStaticNoArg("SceneMgr", "Get");
		string text;
		if (IsComponentActive(manager))
		{
			object obj = TryInvokeNoArgValue(manager, "IsLoadingComplete");
			if (obj is bool && (bool)obj)
			{
				if (!(TryInvokeNoArgValue(instance, "GetMode")?.ToString() != "DRAFT"))
				{
					obj = TryInvokeNoArgValue(instance, "IsSceneLoaded");
					if (obj is bool && (bool)obj)
					{
						obj = TryInvokeNoArgValue(instance, "IsTransitionNowOrPending");
						if (obj is bool && !(bool)obj)
						{
							obj = InvokeStaticNoArg("GameUtils", "IsAnyTransitionActive");
							text = ((!(obj is bool) || (bool)obj) ? "entrance-transition" : "ready");
						}
						else
						{
							text = "scene-transition";
						}
					}
					else
					{
						text = "scene-loading";
					}
				}
				else
				{
					text = "scene-not-draft";
				}
			}
			else
			{
				text = "landing-loading";
			}
		}
		else
		{
			text = "landing-inactive";
		}
		reason = text;
		return reason == "ready";
	}

	private static bool IsArenaPlayButtonEnabled(GameObject button)
	{
		if (button == null || !button.activeInHierarchy)
		{
			return false;
		}
		return button.GetComponentsInChildren<Component>(includeInactive: false).Any((Component component) =>
		{
			if (component != null && component.GetType().Name == "Clickable" && !(component is Behaviour { isActiveAndEnabled: false }))
			{
				object obj = ReadMember(component, "Active");
				if (obj is bool)
				{
					return (bool)obj;
				}
				return false;
			}
			return false;
		});
	}

	private object BuildBattlegroundsDuosSnapshot()
	{
		GameState gameState = GameState.Get();
		Player player;
		TeammateBoardViewer teammateBoardViewer;
		Network.Options optionsPacket;
		int num;
		if (gameState != null)
		{
			GameMgr gameMgr = GameMgr.Get();
			if (gameMgr != null && gameMgr.IsBattlegroundDuoGame())
			{
				player = gameState.GetFriendlySidePlayer();
				teammateBoardViewer = TeammateBoardViewer.Get();
				optionsPacket = gameState.GetOptionsPacket();
				if (player != null && teammateBoardViewer != null)
				{
					object obj = DuosInitializedField?.GetValue(teammateBoardViewer);
					if (obj is bool && (bool)obj)
					{
						num = (TryInvokeBool(gameState.GetGameEntity(), "IsInBattlegroundsShopPhase") ? 1 : 0);
						goto IL_008a;
					}
				}
				num = 0;
				goto IL_008a;
			}
		}
		return null;
		IL_008a:
		bool flag = (byte)num != 0;
		TeammateMinionViewer part = (flag ? (DuosMinionViewerField?.GetValue(teammateBoardViewer) as TeammateMinionViewer) : null);
		List<object> list = new List<object>();
		if (flag && optionsPacket?.List != null)
		{
			foreach (Network.Options.Option item in optionsPacket.List)
			{
				Network.Options.Option.SubOption main = item.Main;
				if (main != null && main.PowerKeyword == GAME_TAG.BACON_DUO_PASSABLE && IsPlayErrorInfoValid(main.PlayErrorInfo))
				{
					Entity entity = gameState.GetEntity(main.ID);
					if (entity != null && entity.GetZone() == TAG_ZONE.HAND && entity.GetControllerId() == player.GetPlayerId())
					{
						list.Add(new
						{
							entityId = main.ID,
							cardId = entity.GetCardId(),
							cost = entity.GetRealTimeDeckActionCost()
						});
					}
				}
			}
		}
		return new
		{
			ready = flag,
			teammatePlayerId = (player?.GetTag(GAME_TAG.BACON_DUO_TEAMMATE_PLAYER_ID) ?? 0),
			teamId = (player?.GetTag(GAME_TAG.BACON_DUO_TEAM_ID) ?? 0),
			optionsPacketId = (optionsPacket?.ID ?? 0),
			teammateHandCount = (flag ? teammateBoardViewer.GetCardsInHand() : 0),
			board = Cards(part, 1),
			hand = Cards(flag ? teammateBoardViewer.GetTeammateHandViewer() : null, 2),
			passOptions = list
		};
		object[] Cards(TeammateViewer teammateViewer, int zone)
		{
			if (!(teammateViewer == null))
			{
				return (from pair in teammateViewer.GetEntityActors().Take(32)
					select new
					{
						Key = pair.Key,
						Entity = pair.Value?.GetEntity()
					} into item
					where item.Entity != null && item.Entity.GetControllerId() == player.GetPlayerId()
					select (object)new
					{
						entityId = item.Key.ToString(CultureInfo.InvariantCulture),
						cardId = item.Entity.GetCardId(),
						zone = zone,
						attack = item.Entity.GetTag(GAME_TAG.ATK),
						health = item.Entity.GetTag(GAME_TAG.HEALTH) - item.Entity.GetTag(GAME_TAG.DAMAGE),
						tavernTier = item.Entity.GetTag(GAME_TAG.TECH_LEVEL),
						isGolden = (item.Entity.GetTag(GAME_TAG.PREMIUM) != 0),
						isSpell = !item.Entity.IsMinion(),
						tags = new Dictionary<string, string> { ["duos.race"] = item.Entity.GetTag(GAME_TAG.CARDRACE).ToString(CultureInfo.InvariantCulture) }
					}).ToArray();
			}
			return Array.Empty<object>();
		}
	}

	private BridgeResponse PassBattlegroundsCard(BridgeRequest request)
	{
		GameState gameState = GameState.Get();
		if (gameState != null)
		{
			GameMgr gameMgr = GameMgr.Get();
			if (gameMgr != null && gameMgr.IsBattlegroundDuoGame() && TryInvokeBool(gameState.GetGameEntity(), "IsInBattlegroundsShopPhase"))
			{
				Player friendlySidePlayer = gameState.GetFriendlySidePlayer();
				Network.Options optionsPacket = gameState.GetOptionsPacket();
				TeammateBoardViewer teammateBoardViewer = TeammateBoardViewer.Get();
				int entityId = GetInt(request.ArgumentsJson, "entityId", 0);
				Entity entity = gameState.GetEntity(entityId);
				if (friendlySidePlayer != null && !(teammateBoardViewer == null))
				{
					object obj = DuosInitializedField?.GetValue(teammateBoardViewer);
					if (obj is bool && (bool)obj && optionsPacket != null && optionsPacket.ID == GetInt(request.ArgumentsJson, "optionsPacketId", -1) && gameState.GetGameEntity().GetTag(GAME_TAG.TURN) == GetInt(request.ArgumentsJson, "turn", -1) && friendlySidePlayer.GetPlayerId() == GetInt(request.ArgumentsJson, "playerId", -1) && entity != null && entity.GetZone() == TAG_ZONE.HAND && entity.GetControllerId() == friendlySidePlayer.GetPlayerId() && !(entity.GetCardId() != GetString(request.ArgumentsJson, "cardId")) && teammateBoardViewer.GetCardsInHand() < 10 && entity.GetRealTimeDeckActionCost() >= 0 && friendlySidePlayer.GetNumAvailableResources() >= entity.GetRealTimeDeckActionCost())
					{
						if (optionsPacket.List?.FirstOrDefault((Network.Options.Option o) =>
						{
							Network.Options.Option.SubOption main = o.Main;
							return main != null && main.ID == entityId && o.Main.PowerKeyword == GAME_TAG.BACON_DUO_PASSABLE && IsPlayErrorInfoValid(o.Main.PlayErrorInfo);
						}) == null || InputManager.Get() == null)
						{
							return BridgeResponse.Failure("当前原生选项不允许传递此牌。");
						}
						return BridgeResponse.Success(new
						{
							accepted = InputManager.Get().DoNetworkResponse(entity, checkValidInput: true, GAME_TAG.BACON_DUO_PASSABLE),
							entityId = entityId,
							cardId = entity.GetCardId(),
							optionsPacketId = optionsPacket.ID
						});
					}
				}
				return BridgeResponse.Failure("传牌局面、手牌或费用已变化，等待重新决策。");
			}
		}
		return BridgeResponse.Failure("传牌仅支持双人战棋招募阶段。");
	}

	private static object BuildBattlegroundsPartyState()
	{
		PartyManager party = PartyManager.Get();
		BnetGameAccountId bnetGameAccountId = BnetPresenceMgr.Get()?.GetMyGameAccountId();
		BnetParty.PartyMember[] array = party?.GetMembers() ?? Array.Empty<BnetParty.PartyMember>();
		return new
		{
			ownHigh = bnetGameAccountId?.High.ToString(CultureInfo.InvariantCulture),
			ownLow = bnetGameAccountId?.Low.ToString(CultureInfo.InvariantCulture),
			inParty = (party?.IsInBattlegroundsParty() ?? false),
			leader = (party?.IsPartyLeader() ?? false),
			mode = party?.GetSelectedBattlegroundsGameMode(),
			ready = (party != null && party.GetReadyPartyMemberCount() == array.Length && array.Length == 2),
			members = array.Select((BnetParty.PartyMember m) => new
			{
				high = m.GameAccountId.High.ToString(CultureInfo.InvariantCulture),
				low = m.GameAccountId.Low.ToString(CultureInfo.InvariantCulture),
				slot = party.GetPlayerDuosSlot(m.GameAccountId)
			}).ToArray()
		};
	}

	private BridgeResponse ConfigureBattlegroundsParty(BridgeRequest request)
	{
		if (IsActiveGameInProgress())
		{
			return BridgeResponse.Failure("Party changes require an idle lobby.");
		}
		if (!ulong.TryParse(GetString(request.ArgumentsJson, "peerHigh"), out var result) || !ulong.TryParse(GetString(request.ArgumentsJson, "peerLow"), out var result2) || result2 == 0L)
		{
			return BridgeResponse.Failure("An exact peer game-account identity is required.");
		}
		BnetGameAccountId peer = new BnetGameAccountId(result, result2);
		PartyManager partyManager = PartyManager.Get();
		BnetGameAccountId mine = BnetPresenceMgr.Get()?.GetMyGameAccountId();
		if (partyManager == null || mine == null || mine == peer)
		{
			return BridgeResponse.Failure("Party identity is not ready.");
		}
		BnetParty.PartyMember[] members = partyManager.GetMembers();
		if (members.Any((BnetParty.PartyMember m) => m.GameAccountId != mine && m.GameAccountId != peer) || (partyManager.IsInParty() && !partyManager.IsInBattlegroundsParty()))
		{
			return BridgeResponse.Failure("An unrelated party is present; it will not be changed.");
		}
		string text = GetString(request.ArgumentsJson, "operation");
		PartyType partyType = PartyType.BATTLEGROUNDS_PARTY;
		switch (text)
		{
		case "invite":
			if (!partyManager.IsPlayerInCurrentPartyOrPending(peer))
			{
				if (!partyManager.CanInvite(partyType, peer))
				{
					return BridgeResponse.Failure("The specified teammate is not available for a party invite.");
				}
				partyManager.SendInvite(partyType, peer);
			}
			break;
		case "accept":
			if (!partyManager.IsPlayerInCurrentParty(peer))
			{
				PartyInvite receivedInviteFrom = BnetParty.GetReceivedInviteFrom(peer, partyType);
				PartyManager.PartyData partyData = typeof(PartyManager).GetField("m_partyData", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(partyManager) as PartyManager.PartyData;
				if (receivedInviteFrom == null || partyData == null || partyData.m_inviteId != receivedInviteFrom.InviteId || partyData.m_type != partyType)
				{
					return BridgeResponse.Failure("No current native invitation from the specified teammate.");
				}
				DialogBase dialogBase = typeof(PartyManager).GetField("m_inviteDialog", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(partyManager) as DialogBase;
				typeof(PartyManager).GetMethod("OnInviteReceivedDialogResponse", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(partyManager, new object[1] { true });
				dialogBase?.Hide();
			}
			break;
		case "team":
		{
			if (!partyManager.IsInBattlegroundsParty() || !partyManager.IsPartyLeader() || members.Length != 2 || !partyManager.IsPlayerInCurrentParty(peer))
			{
				return BridgeResponse.Failure("Only the exact two-member party leader can assign the Duos team.");
			}
			BaconLobbyMgr baconLobbyMgr = BaconLobbyMgr.Get();
			if (baconLobbyMgr == null || !baconLobbyMgr.IsInDuosMode())
			{
				return BridgeResponse.Failure("The Duos lobby is not ready.");
			}
			partyManager.SetSelectedBattlegroundsGameMode("duos");
			partyManager.SetSelectedBattlegroundsDuosTeamSlotId(1L, mine);
			partyManager.SetSelectedBattlegroundsDuosTeamSlotId(2L, peer);
			break;
		}
		default:
			return BridgeResponse.Failure("Unknown party operation.");
		}
		return BridgeResponse.Success(BuildBattlegroundsPartyState());
	}

	private static IEnumerator ConcealTimewarpRemainders(GameState game, ChoiceCardMgr manager, ChoiceCardMgr.ChoiceState offer, int selectedId)
	{
		BattlegroundsShopChoice shop = manager.GetBattlegroundsShopChoice();
		GameEntity gameEntity = game.GetGameEntity();
		int turn = game.GetTurn();
		List<(Card Card, Entity Entity, Actor Actor)> pending = new List<(Card, Entity, Actor)>(offer.m_cards.Count);
		foreach (Card card in offer.m_cards)
		{
			if (card == null)
			{
				continue;
			}
			Entity entity = card.GetEntity();
			if (entity == null || entity.GetEntityId() == selectedId)
			{
				continue;
			}
			Actor actor = card.GetActor();
			if (actor != null && card.GetZone() is ZonePlay zone && (int)zone.m_Side == 5)
			{
				pending.Add((card, entity, actor));
			}
		}
		float deadline = Time.realtimeSinceStartup + 4f;
		while (pending.Count != 0)
		{
			yield return null;
			if (Time.realtimeSinceStartup >= deadline || game == null || game != GameState.Get() || game.IsGameOver() || game.GetGameEntity() != gameEntity || game.GetTurn() != turn || manager == null || manager != ChoiceCardMgr.Get() || manager.GetBattlegroundsShopChoice() != shop)
			{
				break;
			}
			ChoiceCardMgr.ChoiceState friendlyChoiceState = manager.GetFriendlyChoiceState();
			if (friendlyChoiceState != null && friendlyChoiceState.m_isShopChoice && friendlyChoiceState != offer)
			{
				break;
			}
			if (shop.IsShopChoiceActive() || friendlyChoiceState == offer)
			{
				continue;
			}
			for (int num = pending.Count - 1; num >= 0; num--)
			{
				(Card val, Entity val2, Actor val3) = pending[num];
				if (val != null && val2 != null && val3 != null && val.GetEntity() == val2 && val2.GetCard() == val && val.GetActor() == val3 && val3.GetCard() == val)
				{
					Zone zone = val.GetZone();
					if (zone is ZonePlay && (int)zone.m_Side == 5 && (int)val2.GetZone() == 6 && (friendlyChoiceState == null || !friendlyChoiceState.m_cards.Contains(val)))
					{
						ISpell customSpawnSpellOverride = val.GetCustomSpawnSpellOverride();
						if (customSpawnSpellOverride != null && customSpawnSpellOverride.IsActive())
						{
							continue;
						}
						if (!val.IsShown() && val3.IsShown())
						{
							val3.Hide();
						}
					}
				}
				pending.RemoveAt(num);
			}
		}
	}

	private static bool IsNativeBattlegroundsTutorial()
	{
		object instance = InvokeStaticNoArg("GameMgr", "Get");
		if (TryInvokeBool(instance, "IsBattlegroundsTutorial") && InvokeNoArg(instance, "GetGameType")?.ToString() == "GT_VS_AI")
		{
			return ReadIntMember(instance, "GetMissionId", 0) == 3539;
		}
		return false;
	}

	private int ReadBattlegroundsTutorialId(object gameEntity, int friendlyPlayerId)
	{
		return _battlegroundsTutorialIdentity.Observe((friendlyPlayerId > 0) ? gameEntity : null, IsNativeBattlegroundsTutorial);
	}

	private BridgeResponse ExitBattlegroundsTutorial(BridgeRequest request)
	{
		object gameState = GetGameState();
		object obj = InvokeNoArg(gameState, "GetGameEntity");
		int num = GetInt(request.ArgumentsJson, "expectedTutorialGameId", 0);
		string text = InvokeNoArg(InvokeStaticNoArg("SceneMgr", "Get"), "GetMode")?.ToString();
		if (!_battlegroundsTutorialIdentity.Matches(num, obj) || text != "GAMEPLAY" || !IsNativeBattlegroundsTutorial() || !IsActiveGameInProgress())
		{
			return BridgeResponse.Success(new
			{
				tutorial = false,
				exited = false,
				deferred = true
			});
		}
		if (obj?.GetType().FullName == "TB_BaconShop_Tutorial" && ReadMember(obj, "m_popupTutorialNotification") is Component component && component != null && component.GetType().FullName == "TutorialNotification" && component.name == "BaconTutorialPopup(Clone)" && component.gameObject.activeInHierarchy && component.GetInstanceID() != _continuedBattlegroundsTutorialPopupId && ReadMember(component, "m_ButtonStart") is Component component2 && component2 != null && component2.gameObject.activeInHierarchy)
		{
			if ((TryInvokePegUiClick(component2.gameObject) ?? TryInvokePegUiPressRelease(component2.gameObject)) == null)
			{
				return BridgeResponse.Failure("The exact BG tutorial dialog callback is not ready.");
			}
			_continuedBattlegroundsTutorialPopupId = component.GetInstanceID();
			Logger.LogInfo("First Battlegrounds tutorial: released native tutorial dialog callback.");
		}
		if (TryInvokeBool(gameState, "WasConcedeRequested"))
		{
			return BridgeResponse.Success(new
			{
				tutorial = true,
				exited = true,
				alreadyRequested = true
			});
		}
		if (!TryInvokeBool(gameState, "IsFriendlySidePlayerTurn"))
		{
			return BridgeResponse.Success(new
			{
				tutorial = true,
				exited = false,
				deferred = true
			});
		}
		if (!TryInvokeZeroArgMethod(gameState, "Concede", out var methodName, out var error))
		{
			return BridgeResponse.Failure(error);
		}
		bool flag = TryInvokeBool(gameState, "WasConcedeRequested");
		if (flag)
		{
			Logger.LogInfo("First Battlegrounds tutorial: native GameState.Concede requested.");
		}
		return BridgeResponse.Success(new
		{
			tutorial = true,
			exited = flag,
			method = methodName,
			tutorialGameId = num
		});
	}

	private static CardBackReward FindVisibleCardBackReward()
	{
		if (IsActiveGameInProgress())
		{
			return null;
		}
		CardBackReward[] array = UnityEngine.Object.FindObjectsOfType<CardBackReward>();
		foreach (CardBackReward cardBackReward in array)
		{
			if (cardBackReward != null && cardBackReward.IsShown && cardBackReward.gameObject.activeInHierarchy && cardBackReward.m_root != null && cardBackReward.m_root.activeInHierarchy && cardBackReward.Data is CardBackRewardData)
			{
				return cardBackReward;
			}
		}
		return null;
	}

	private RewardPopupDismissResult DismissCardBackRewardPopupCore()
	{
		return DismissCardBackReward(FindVisibleCardBackReward());
	}

	private static RewardPopupDismissResult DismissCardBackReward(CardBackReward reward)
	{
		RewardPopupDismissResult rewardPopupDismissResult = new RewardPopupDismissResult
		{
			Kind = "CardBackReward",
			Method = "",
			Error = ""
		};
		if (IsActiveGameInProgress() || reward == null || !reward.IsShown || reward.m_root == null || !reward.m_root.activeInHierarchy)
		{
			return rewardPopupDismissResult;
		}
		rewardPopupDismissResult.Visible = true;
		rewardPopupDismissResult.Target = Describe(reward.gameObject, includeComponents: false);
		PegUIElement clickCatcher = reward.m_clickCatcher;
		if (clickCatcher == null || !clickCatcher.isActiveAndEnabled)
		{
			rewardPopupDismissResult.Error = "The card-back reward is still waiting for its native click catcher.";
			return rewardPopupDismissResult;
		}
		try
		{
			rewardPopupDismissResult.Method = TryInvokePegUiPressRelease(clickCatcher.gameObject) ?? "";
			rewardPopupDismissResult.Dismissed = rewardPopupDismissResult.Method.Length != 0;
		}
		catch (Exception ex)
		{
			rewardPopupDismissResult.Error = ex.GetBaseException().Message;
		}
		return rewardPopupDismissResult;
	}

	private static bool HasClaimedLoanerDeck()
	{
		object instance = InvokeStaticNoArg("FreeDeckMgr", "Get");
		if (ReadIntValue(InvokeNoArg(instance, "get_Status"), 0) != 2)
		{
			return ReadIntValue(InvokeNoArg(instance, "get_ClaimedDeckTemplateId"), 0) > 0;
		}
		return true;
	}

	private static string CurrentConstructedDeckPageType(object tray)
	{
		return InvokeNoArg(InvokeNoArg(tray, "GetCurrentCustomPage"), "get_DeckPageType")?.ToString() ?? "";
	}

	private static int FindConstructedDeckPage(object tray, string pageType)
	{
		if (!(ReadMember(tray, "m_customPages") is IEnumerable enumerable))
		{
			return -1;
		}
		int num = 0;
		foreach (object item in enumerable)
		{
			if (string.Equals(InvokeNoArg(item, "get_DeckPageType")?.ToString(), pageType, StringComparison.Ordinal))
			{
				return num;
			}
			num++;
		}
		return -1;
	}

	private static bool LeaveClaimedLoanerDeckPage(object tray)
	{
		if (tray == null || !HasClaimedLoanerDeck())
		{
			return false;
		}
		object instance = InvokeNoArg(InvokeStaticNoArg("LoanerDeckDisplay", "Get"), "get_LoanerDeckInfoDataModel");
		if (CurrentConstructedDeckPageType(tray) != "LOANER_DECK_DISPLAY")
		{
			object obj = InvokeNoArg(instance, "get_IsCurrentPageLoaner");
			if (!(obj is bool) || !(bool)obj)
			{
				return false;
			}
		}
		if (!TryInvokeZeroArgMethod(tray, "BackOutToHub", out var _, out var error))
		{
			throw new InvalidOperationException(error);
		}
		return true;
	}

	private static ConstructedDeckAvailability ReadConstructedDeckAvailability(object deck, object originalFormat = null)
	{
		ConstructedDeckAvailability constructedDeckAvailability = new ConstructedDeckAvailability();
		try
		{
			if (deck == null)
			{
				goto IL_0028;
			}
			object obj = InvokeNoArg(deck, "NetworkContentsLoaded");
			if (!(obj is bool) || !(bool)obj)
			{
				goto IL_0028;
			}
			obj = InvokeNoArg(deck, "IsSavingChanges");
			if (obj is bool && (bool)obj)
			{
				constructedDeckAvailability.Reason = "等待游戏确认卡组保存";
				return constructedDeckAvailability;
			}
			object obj2 = originalFormat ?? InvokeNoArg(deck, "get_FormatType");
			object obj3 = deck.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo m) => m.Name == "CountCardsByStatus" && m.GetParameters().Length == 2 && m.GetParameters()[1].ParameterType == typeof(bool))?.Invoke(deck, new object[2] { obj2, false });
			if (obj3 == null || !(InvokeNoArg(deck, "get_IsValidForRuleset") is bool flag))
			{
				constructedDeckAvailability.Reason = "尚未读取到游戏卡组规则";
				return constructedDeckAvailability;
			}
			int num = ReadMemberAsInt(obj3, "Total", -1);
			int num2 = ReadMemberAsInt(obj3, "Min", -1);
			int num3 = ReadMemberAsInt(obj3, "Max", -1);
			if (num < 0 || num2 <= 0 || num3 < num2)
			{
				return constructedDeckAvailability;
			}
			constructedDeckAvailability.CardCount = num;
			constructedDeckAvailability.MinimumCardCount = num2;
			constructedDeckAvailability.MaximumCardCount = num3;
			int num4 = ReadMemberAsInt(obj3, "Invalid", -1);
			int num5 = ReadMemberAsInt(obj3, "Missing", -1);
			object obj4 = InvokeNoArg(deck, "GetMissingSideboardCardCount");
			object obj5 = deck.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo m) => m.Name == "GetInvalidSideboardCardCount" && m.GetParameters().Length == 1)?.Invoke(deck, new object[1] { obj2 });
			if (num4 < 0 || num5 < 0 || !(obj4 is int num6) || !(obj5 is int num7))
			{
				return constructedDeckAvailability;
			}
			constructedDeckAvailability.UsableCardCount = Math.Max(0, num - num4 - num5);
			constructedDeckAvailability.CanAutoComplete = num <= num3 && (num < num2 || num4 > 0 || num5 > 0 || num6 > 0 || num7 > 0);
			constructedDeckAvailability.IsPlayable = flag && num >= num2 && num <= num3 && num4 == 0 && num5 == 0 && num6 == 0 && num7 == 0;
			ConstructedDeckAvailability constructedDeckAvailability2 = constructedDeckAvailability;
			string reason;
			if (num < num2)
			{
				reason = $"张数不足（{num}/{num2}）";
			}
			else if (num > num3)
			{
				reason = $"张数超出限制（{num}/{num3}）";
			}
			else if (num4 > 0 || num5 > 0)
			{
				reason = "含缺失或当前格式不可用的卡牌";
			}
			else if (num6 > 0 || num7 > 0)
			{
				reason = "备牌不完整或不可用";
			}
			else
			{
				reason = ((!flag) ? "不符合游戏卡组规则" : "");
			}
			constructedDeckAvailability2.Reason = reason;
			goto end_IL_0006;
			IL_0028:
			return constructedDeckAvailability;
			end_IL_0006:;
		}
		catch (Exception ex)
		{
			constructedDeckAvailability.Reason = "卡组规则读取失败：" + ex.GetBaseException().Message;
		}
		return constructedDeckAvailability;
	}

	private BridgeResponse CompleteConstructedDeck(BridgeRequest request)
	{
		if (!IsPreMatchRewardSceneSafe())
		{
			return BridgeResponse.Failure("Deck completion requires an idle out-of-match lobby.");
		}
		if (!long.TryParse(GetString(request.ArgumentsJson, "deckId"), out var deckId) || deckId <= 0)
		{
			return BridgeResponse.Failure("An owned deck ID is required.");
		}
		try
		{
			OwnedConstructedDeckCandidate ownedConstructedDeckCandidate = ReadOwnedConstructedDeckCatalog().FirstOrDefault((OwnedConstructedDeckCandidate d) => d.Id == deckId);
			if (ownedConstructedDeckCandidate == null || (!ownedConstructedDeckCandidate.IsStandard && !ownedConstructedDeckCandidate.IsWild))
			{
				return BridgeResponse.Failure("Owned constructed deck is unavailable.");
			}
			object deck = ownedConstructedDeckCandidate.Deck;
			object obj = InvokeStaticNoArg("CollectionManager", "Get");
			object deckPickerTrayDisplay = GetDeckPickerTrayDisplay();
			object obj2 = InvokeNoArg(deck, "IsSavingChanges");
			bool flag = obj2 is bool && (bool)obj2;
			obj2 = InvokeInt64Arg(obj, "HasPendingSmartDeckRequest", deckId);
			bool flag2 = obj2 is bool && (bool)obj2;
			if (_deckCompletions.TryGetValue(deckId, out var value))
			{
				if (string.IsNullOrEmpty(value.Error) && DateTime.UtcNow - value.StartedAt > TimeSpan.FromSeconds(20.0) && (!value.CallbackFinished | flag | flag2))
				{
					value.Error = "等待游戏补全或保存卡组超时";
				}
				bool flag3 = string.IsNullOrEmpty(value.Error) && (!value.CallbackFinished | flag | flag2);
				return BridgeResponse.Success(new
				{
					deckId = deckId,
					name = ownedConstructedDeckCandidate.Name,
					pending = flag3,
					completed = (!flag3 && string.IsNullOrEmpty(value.Error) && ownedConstructedDeckCandidate.Availability.IsPlayable == true),
					reason = (string.IsNullOrEmpty(value.Error) ? ownedConstructedDeckCandidate.Availability.Reason : value.Error)
				});
			}
			if (ownedConstructedDeckCandidate.Availability.IsPlayable == true || !ownedConstructedDeckCandidate.Availability.CanAutoComplete)
			{
				return BridgeResponse.Success(new
				{
					deckId = deckId,
					name = ownedConstructedDeckCandidate.Name,
					pending = false,
					completed = (ownedConstructedDeckCandidate.Availability.IsPlayable == true),
					reason = ownedConstructedDeckCandidate.Availability.Reason
				});
			}
			if (DismissPreMatchQuestNotice().Visible)
			{
				return BridgeResponse.Success(new
				{
					deckId = deckId,
					name = ownedConstructedDeckCandidate.Name,
					pending = true,
					completed = false,
					reason = "处理选卡界面的任务提示"
				});
			}
			bool flag4 = deckPickerTrayDisplay != null && TryInvokeBool(deckPickerTrayDisplay, "CustomPagesReady");
			bool flag5 = deckPickerTrayDisplay != null && TryInvokeBool(deckPickerTrayDisplay, "CanSwitchFormats");
			string text = CurrentConstructedDeckPageType(deckPickerTrayDisplay);
			if ((flag4 & flag5) && text == "LOANER_DECK_DISPLAY" && !flag && !flag2)
			{
				int num = FindConstructedDeckPage(deckPickerTrayDisplay, "CUSTOM_DECK_DISPLAY");
				if (num >= 0 && TryInvokeIntBoolArgs(deckPickerTrayDisplay, "ShowPage", num, boolValue: true))
				{
					return BridgeResponse.Success(new
					{
						deckId = deckId,
						name = ownedConstructedDeckCandidate.Name,
						pending = true,
						completed = false,
						reason = "已从备阵页切换至自有卡组页"
					});
				}
			}
			if ((!flag4 || !flag5 || text == "LOANER_DECK_DISPLAY") | flag | flag2)
			{
				return BridgeResponse.Success(new
				{
					deckId = deckId,
					name = ownedConstructedDeckCandidate.Name,
					pending = true,
					completed = false,
					reason = $"等待选卡界面就绪（页面={text}，已加载={flag4}，可切换={flag5}，保存中={flag}，补全请求={flag2}）"
				});
			}
			if (_deckCompletions.Count >= 100)
			{
				return BridgeResponse.Failure("Deck completion session limit reached.");
			}
			MethodInfo methodInfo = deck.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Single((MethodInfo m) => m.Name == "RemoveInvalidCards" && m.GetParameters().Length == 1);
			MethodInfo methodInfo2 = obj.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Single((MethodInfo m) => m.Name == "AutoFillDeck" && m.GetParameters().Length == 3);
			MethodInfo methodInfo3 = deckPickerTrayDisplay.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Single((MethodInfo m) => m.Name == "OnClickToFixAutoFillCallback" && m.GetParameters().Length == 2);
			Delegate obj3 = Delegate.CreateDelegate(methodInfo2.GetParameters()[2].ParameterType, this, GetType().GetMethod("OnConstructedDeckAutoFilled", BindingFlags.Instance | BindingFlags.NonPublic));
			MethodInfo method = deck.GetType().GetMethod("set_FormatType", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			if (ownedConstructedDeckCandidate.OriginalFormat == null || method == null || methodInfo3 == null)
			{
				return BridgeResponse.Failure("Native deck completion methods are unavailable.");
			}
			value = new DeckCompletion
			{
				Deck = deck,
				Tray = deckPickerTrayDisplay,
				StartedAt = DateTime.UtcNow
			};
			_deckCompletions.Add(deckId, value);
			method.Invoke(deck, new object[1] { ownedConstructedDeckCandidate.OriginalFormat });
			methodInfo.Invoke(deck, new object[1] { ownedConstructedDeckCandidate.OriginalFormat });
			methodInfo2.Invoke(obj, new object[3] { deck, true, obj3 });
			return BridgeResponse.Success(new
			{
				deckId = deckId,
				name = ownedConstructedDeckCandidate.Name,
				pending = true,
				completed = false,
				reason = "已请求游戏自动补全并保存"
			});
		}
		catch (Exception ex)
		{
			string error = FlattenInvocationException(ex);
			if (_deckCompletions.TryGetValue(deckId, out var value2))
			{
				value2.Error = error;
			}
			return BridgeResponse.Failure(error);
		}
	}

	private void OnConstructedDeckAutoFilled(object deck, object fills)
	{
		long key = ReadMemberAsLong(deck, "ID", 0L);
		if (!_deckCompletions.TryGetValue(key, out var value) || value.CallbackFinished || !string.IsNullOrEmpty(value.Error))
		{
			return;
		}
		if (IsActiveGameInProgress() || value.Deck != deck || value.Tray != GetDeckPickerTrayDisplay() || DateTime.UtcNow - value.StartedAt > TimeSpan.FromSeconds(20.0))
		{
			value.Error = "游戏状态已变化，取消本次卡组补全";
			return;
		}
		try
		{
			value.Tray.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Single((MethodInfo m) => m.Name == "OnClickToFixAutoFillCallback" && m.GetParameters().Length == 2)
				.Invoke(value.Tray, new object[2] { deck, fills });
			value.CallbackFinished = true;
		}
		catch (Exception ex)
		{
			value.Error = FlattenInvocationException(ex);
		}
	}

	private BridgeResponse ContinueJourney(BridgeRequest request)
	{
		bool dryRun = GetBool(request.ArgumentsJson, "dryRun", defaultValue: false);
		if (!dryRun && SeasonalRequestExpired(request))
		{
			return BridgeResponse.Success(new { expired = true });
		}
		if (!IsPreMatchRewardSceneSafe())
		{
			return BridgeResponse.Success(new { unsafeToStart = true });
		}
		if (!IsNetworkLoggedIn())
		{
			return BridgeResponse.Failure("Journey account is not logged in.");
		}

		try
		{
			SpjManager manager = SpjManager.Get();
			var storiesById = manager?.GetNetCacheSpjState()?.Stories;
			if (storiesById == null)
			{
				return BridgeResponse.Success(new { ready = false });
			}

			var stories = storiesById.Values.OrderBy(story => story.StoryId).ToArray();
			if (dryRun)
			{
				return BridgeResponse.Success(new
				{
					ready = true,
					scene = InvokeNoArg(InvokeStaticNoArg("SceneMgr", "Get"), "GetMode")?.ToString(),
					expectingUpdate = manager.IsExpectingStateUpdate(),
					stories = stories.Select(story =>
					{
						DbfLocValue name = GameDbf.SpjMission.GetRecord(story.MissionId)?.Name;
						return new
						{
							storyId = story.StoryId,
							missionId = story.MissionId,
							state = story.MissionState.ToString(),
							active = SpjUtils.IsStoryEventActive(story.StoryId),
							name = name == null ? "" : (string)name,
							stats = story.Stats?.Select(progress => new
							{
								statId = progress.StatId,
								value = progress.Value
							}).ToArray(),
							nextMissionIds = SpjUtils.TryGetNextMission(story, out var nextMissions)
								? nextMissions.Select(mission => mission.ID).ToArray()
								: Array.Empty<int>(),
							pendingRewards = story.PendingRewards?.Count ?? 0
						};
					}).ToArray()
				});
			}

			long deadline = GetLong(request.ArgumentsJson, "deadlineUnixMs", 0L);
			int confirmedCount = 0;
			bool waitingForCurrentDeadline = false;
			bool waitingForEarlierDeadline = false;
			foreach (NetCache.SpjStoryState story in stories)
			{
				if (!_journeySubmissions.TryGetValue(story.StoryId, out var submission))
				{
					continue;
				}

				string state = story.MissionState.ToString();
				if (story.MissionId == submission.MissionId && state == submission.State)
				{
					waitingForCurrentDeadline |= submission.Deadline == deadline;
					waitingForEarlierDeadline |= submission.Deadline != deadline;
					continue;
				}

				bool acknowledged = submission.NextMissionId == 0
					? story.MissionId == submission.MissionId && state is "SELECTION_AVAILABLE" or "COMPLETED" or "FINALIZED"
					: story.MissionId == submission.NextMissionId && state is not ("INVALID" or "SELECTION_AVAILABLE");
				if (acknowledged)
				{
					confirmedCount++;
				}
				_journeySubmissions.Remove(story.StoryId);
			}

			foreach (NetCache.SpjStoryState story in stories)
			{
				if (_journeySubmissions.ContainsKey(story.StoryId) || story.MissionId <= 0 || !SpjUtils.IsStoryEventActive(story.StoryId))
				{
					continue;
				}

				string state = story.MissionState.ToString();
				bool completeMission = state == "COMPLETION_AVAILABLE_SUCCESS" && SpjUtils.IsMissionEventActive(story.MissionId);
				int nextMissionId = 0;
				if (state == "SELECTION_AVAILABLE" && SpjUtils.TryGetNextMission(story, out var nextMissions)
					&& nextMissions.Count > 0 && nextMissions[0] != null && SpjUtils.IsMissionEventActive(nextMissions[0].ID))
				{
					nextMissionId = nextMissions[0].ID;
				}
				if (!completeMission && nextMissionId == 0)
				{
					continue;
				}
				if (manager.IsExpectingStateUpdate())
				{
					return BridgeResponse.Success(new { ready = true, done = false, confirmedCount });
				}
				if (_journeySubmissions.Count >= 32)
				{
					return BridgeResponse.Failure("Too many unconfirmed journey requests; skipping.");
				}
				if (SeasonalRequestExpired(request))
				{
					return BridgeResponse.Success(new { expired = true, confirmedCount });
				}
				if (!IsPreMatchRewardSceneSafe())
				{
					return BridgeResponse.Success(new { unsafeToStart = true });
				}

				// An exception from the send can leave its outcome unknown. Wait for a state change before retrying.
				_journeySubmissions[story.StoryId] = new JourneySubmission
				{
					MissionId = story.MissionId,
					State = state,
					NextMissionId = nextMissionId,
					Deadline = deadline
				};
				if (completeMission)
				{
					manager.SendMissionCompleteRequest(story.MissionId);
				}
				else
				{
					manager.SendConfirmMissionSelectRequest(story.StoryId, nextMissionId);
				}

				return BridgeResponse.Success(new
				{
					ready = true,
					done = false,
					confirmedCount,
					submitted = completeMission ? "complete" : "select-first",
					storyId = story.StoryId,
					missionId = story.MissionId,
					nextMissionId
				});
			}

			RewardPresenter rewardPresenter = manager.GetRewardPresenter();
			if (rewardPresenter != null && (rewardPresenter.HasReward() || rewardPresenter.IsShowingReward()))
			{
				if (SeasonalRequestExpired(request))
				{
					return BridgeResponse.Success(new { expired = true, confirmedCount });
				}
				if (!IsPreMatchRewardSceneSafe())
				{
					return BridgeResponse.Success(new { unsafeToStart = true });
				}
				if (!DismissRewardScrollPopupCore(requireInitialized: true).Visible && !rewardPresenter.IsShowingReward())
				{
					rewardPresenter.ShowNextReward(null);
				}
				return BridgeResponse.Success(new { ready = true, done = false, confirmedCount, cleanupPending = true });
			}

			return BridgeResponse.Success(new
			{
				ready = true,
				done = !waitingForCurrentDeadline,
				confirmedCount,
				uncertain = waitingForEarlierDeadline
			});
		}
		catch (Exception ex)
		{
			return BridgeResponse.Failure(ex.GetBaseException().Message);
		}
	}

	private BridgeResponse ClaimLoanerDeck(int templateId)
	{
		if (IsActiveGameInProgress() || !IsNetworkLoggedIn() || !ReadMainMenuReadiness().ready)
		{
			return BridgeResponse.Failure("等待主界面稳定后领取备阵套牌。");
		}
		NewcomerLoanerDeckStatus newcomerLoanerDeckStatus = ReadNewcomerLoanerDeckStatus();
		if (newcomerLoanerDeckStatus.AlreadyClaimed)
		{
			return BridgeResponse.Success(new
			{
				requestSubmitted = false,
				alreadyClaimed = true,
				claimedTemplateId = newcomerLoanerDeckStatus.ClaimedTemplateId
			});
		}
		if (newcomerLoanerDeckStatus.ClaimPending)
		{
			return BridgeResponse.Success(new
			{
				requestSubmitted = false,
				pending = true,
				templateId = newcomerLoanerDeckStatus.PendingTemplateId
			});
		}
		NewcomerLoanerDeckCandidate newcomerLoanerDeckCandidate = newcomerLoanerDeckStatus.Candidates.SingleOrDefault((NewcomerLoanerDeckCandidate deck) => deck.TemplateId == templateId);
		if (!newcomerLoanerDeckStatus.Ready || !newcomerLoanerDeckStatus.CanClaimNow || newcomerLoanerDeckCandidate == null || templateId <= 0)
		{
			return BridgeResponse.Failure("所选备阵套牌不在当前账号可领取列表中。");
		}
		Network.Get().SendFreeDeckChoice(templateId, newcomerLoanerDeckStatus.StatusValue == 4);
		_newcomerPendingLoanerTemplateId = templateId;
		_newcomerPendingLoanerClaimAt = DateTimeOffset.Now;
		return BridgeResponse.Success(new
		{
			requestSubmitted = true,
			templateId = templateId,
			deckName = newcomerLoanerDeckCandidate.Name
		});
	}

	private static NewcomerOwnedDeck ReadOwnedClaimedLoanerDeck(int templateId)
	{
		if (templateId <= 0)
		{
			return null;
		}
		DeckTemplateDbfRecord record = GameDbf.DeckTemplate.GetRecord(templateId);
		if (record == null)
		{
			return null;
		}
		CollectionDeck template = CollectionDeck.Create(record, DeckTemplate.SourceType.LOANER);
		string[] expected = (from id in template.GetCardsWithCardID()
			orderby id
			select id).ToArray();
		CollectionDeck collectionDeck = (from deck in EnumerateNewcomerConstructedDecks(InvokeStaticNoArg("CollectionManager", "Get")).OfType<CollectionDeck>()
			where deck.ID > 0 && !deck.IsDeckTemplate && deck.GetClass() == template.GetClass()
			where deck.Name == template.Name || (expected.Length != 0 && (from id in deck.GetCardsWithCardID()
				orderby id
				select id).SequenceEqual(expected))
			orderby deck.Name == template.Name descending, deck.ID descending
			select deck).ToArray().FirstOrDefault();
		if (collectionDeck != null)
		{
			return new NewcomerOwnedDeck
			{
				DeckId = collectionDeck.ID,
				Name = collectionDeck.Name,
				ClassId = (int)collectionDeck.GetClass(),
				HasLightningStorm = collectionDeck.GetCardsWithCardID().Any(IsLightningStormCardId)
			};
		}
		return null;
	}

	private MainMenuReadiness ReadMainMenuReadiness(bool finalReview = false)
	{
		MainMenuReadiness mainMenuReadiness = new MainMenuReadiness
		{
			activeGameplay = IsActiveGameInProgress()
		};
		if (mainMenuReadiness.activeGameplay)
		{
			return mainMenuReadiness;
		}
		object instance = InvokeStaticNoArg("SceneMgr", "Get");
		mainMenuReadiness.scene = TryInvokeNoArgValue(instance, "GetMode")?.ToString() ?? "";
		Component component = InvokeStaticNoArg("Box", "Get") as Component;
		mainMenuReadiness.boxState = ReadComponentState(component);
		if (string.IsNullOrWhiteSpace(mainMenuReadiness.boxState))
		{
			mainMenuReadiness.boxState = ReadBoxState(GameObject.Find("/TheBox(Clone)"));
		}
		mainMenuReadiness.atMainMenu = mainMenuReadiness.scene == "HUB" || mainMenuReadiness.boxState.StartsWith("HUB", StringComparison.Ordinal);
		int ready;
		if (mainMenuReadiness.atMainMenu && mainMenuReadiness.boxState == "HUB_WITH_DRAWER" && IsNetworkLoggedIn())
		{
			object obj = TryInvokeNoArgValue(instance, "IsSceneLoaded");
			if (obj is bool && (bool)obj)
			{
				obj = TryInvokeNoArgValue(instance, "IsTransitionNowOrPending");
				if (obj is bool && !(bool)obj)
				{
					obj = InvokeStaticNoArg("GameUtils", "IsAnyTransitionActive");
					ready = ((obj is bool && !(bool)obj) ? 1 : 0);
					goto IL_0141;
				}
			}
		}
		ready = 0;
		goto IL_0141;
		IL_0141:
		mainMenuReadiness.ready = (byte)ready != 0;
		CardListPopup cardNotice = CurrentCardNotice();
		if (cardNotice != null)
		{
			mainMenuReadiness.ready = false;
			mainMenuReadiness.startupPending = true;
			mainMenuReadiness.startupPopupKind = "CardListPopup";
			mainMenuReadiness.startupPopupId = cardNotice.GetInstanceID();
		}
		else if (!mainMenuReadiness.ready && (IsStartScreenBoxState(mainMenuReadiness.boxState) || mainMenuReadiness.scene == "LOGIN"))
		{
			Component component2 = FindStartupBlockingPopup();
			mainMenuReadiness.startupPopupId = ((!(component2 == null)) ? component2.GetInstanceID() : 0);
			mainMenuReadiness.startupPopupKind = ((component2 == null) ? "" : component2.GetType().Name);
			mainMenuReadiness.startScreen = component2 == null && (mainMenuReadiness.boxState == "PRESS_START" || FindChinaStartClickTarget() != null);
			mainMenuReadiness.startupPending = !mainMenuReadiness.startScreen;
		}
		if (finalReview)
		{
			string reviewWait;
			if (mainMenuReadiness.scene != "HUB")
			{
				reviewWait = "尚未返回大厅";
			}
			else if (!IsNetworkLoggedIn())
			{
				reviewWait = "尚未确认登录";
			}
			else if (!(TryInvokeNoArgValue(instance, "IsSceneLoaded") is bool loaded && loaded))
			{
				reviewWait = "场景尚未加载完成";
			}
			else if (!(TryInvokeNoArgValue(instance, "IsTransitionNowOrPending") is bool pending) || pending)
			{
				reviewWait = "场景正在切换或状态未知";
			}
			else
			{
				reviewWait = "";
			}
			mainMenuReadiness.reviewWait = reviewWait;
			mainMenuReadiness.reviewHub = mainMenuReadiness.reviewWait.Length == 0;
			if (mainMenuReadiness.reviewHub && !mainMenuReadiness.ready)
			{
				mainMenuReadiness.reviewWait = ((mainMenuReadiness.boxState != "HUB_WITH_DRAWER") ? "大厅抽屉未就绪" : "界面过渡尚未结束");
			}
		}
		if (mainMenuReadiness.ready || mainMenuReadiness.reviewHub)
		{
			object instance2 = InvokeNoArg(GetRewardTrackManager(), "GetRewardPresenter");
			mainMenuReadiness.rewardPending = TryInvokeBool(instance2, "HasReward") || TryInvokeBool(instance2, "IsShowingReward");
		}
		ReadReturningStartupReadiness(mainMenuReadiness);
		return mainMenuReadiness;
	}

	private static Component FindStartupBlockingPopup()
	{
		SetRotationNewPlayerPopup notice = FindSetRotationNewPlayerNotice();
		if (notice != null)
		{
			return notice;
		}
		Component component2 = FindCardReplacementPopup();
		if (component2 != null)
		{
			return component2;
		}
		CardBackReward cardBackReward = FindVisibleCardBackReward();
		if (cardBackReward != null)
		{
			return cardBackReward;
		}
		string[] array = new string[4] { "Hearthstone.Progression.QuestNotificationPopup", "Hearthstone.InGameMessage.UI.MessageModal", "EventEndedPopup", "Hearthstone.Progression.RewardScroll" };
		foreach (string name in array)
		{
			Type type = FindLoadedComponentType(name);
			if (!(type == null))
			{
				Component component3 = UnityEngine.Object.FindObjectsOfType(type).OfType<Component>().FirstOrDefault((Component c) => c != null && IsVisiblePopupComponent(c.gameObject, name));
				if (component3 != null)
				{
					return component3;
				}
			}
		}
		return null;
	}

	private static GameObject FindChinaStartClickTarget()
	{
		GameObject gameObject = GameObject.Find("/OverlayUI(Clone)/UICanvasHeightScale/Center");
		if (gameObject == null)
		{
			return null;
		}
		foreach (Transform item in gameObject.transform)
		{
			if (item.name.StartsWith("China_Ratings_SplashScreen.prefab:", StringComparison.Ordinal))
			{
				GameObject gameObject2 = item.Find("China_Ratings_SplashScreen/FullscreenClickCatcher")?.gameObject;
				if (gameObject2 != null && gameObject2.activeInHierarchy)
				{
					return gameObject2;
				}
			}
		}
		return null;
	}

	private BridgeResponse DismissStartupPopup(BridgeRequest request)
	{
		MainMenuReadiness mainMenuReadiness = ReadMainMenuReadiness();
		if (mainMenuReadiness.activeGameplay || !mainMenuReadiness.startupPending || mainMenuReadiness.startScreen || mainMenuReadiness.startupPopupId != GetInt(request.ArgumentsJson, "expectedPopupId", 0))
		{
			return BridgeResponse.Success(new
			{
				deferred = true
			});
		}
		if (mainMenuReadiness.startupPopupId == 0)
		{
			BridgeResponse bridgeResponse = DismissInGameMessageModal();
			if (bridgeResponse.Ok)
			{
				object obj = ReadMember(bridgeResponse.Data, "visible");
				if (!(obj is bool) || !(bool)obj)
				{
					BridgeResponse bridgeResponse2 = DismissNavigationPopup(request);
					if (bridgeResponse2.Ok)
					{
						obj = ReadMember(bridgeResponse2.Data, "visible");
						if (!(obj is bool) || !(bool)obj)
						{
							return DismissRewardPopup(new BridgeRequest
							{
								Command = "dismissRewardPopup",
								ArgumentsJson = "{\"requireMainMenuReady\":true,\"includeEndOfGameXp\":false}"
							});
						}
					}
					return bridgeResponse2;
				}
			}
			return bridgeResponse;
		}
		if (mainMenuReadiness.startupPopupKind == "CardListPopup")
		{
			return AcknowledgeCardNotice(mainMenuReadiness.startupPopupId);
		}
		Component component = FindStartupBlockingPopup();
		if (component == null || component.GetInstanceID() != mainMenuReadiness.startupPopupId)
		{
			return BridgeResponse.Success(new
			{
				deferred = true
			});
		}
		return DismissKnownStartupPopup(component);
	}

	private BridgeResponse DismissKnownStartupPopup(Component popup)
	{
		string name = popup.GetType().Name;
		if (popup is SetRotationNewPlayerPopup notice)
		{
			return BridgeResponse.Success(ToRewardPopupDismissPayload(DismissSetRotationNewPlayerNotice(notice)));
		}
		if (name == "RedundantNDEPopup")
		{
			return BridgeResponse.Success(ToRewardPopupDismissPayload(TryAcceptCardReplacementPopup()));
		}
		if (popup is CardBackReward reward)
		{
			return BridgeResponse.Success(ToRewardPopupDismissPayload(DismissCardBackReward(reward)));
		}
		if (name == "RewardScroll")
		{
			return BridgeResponse.Success(ToRewardPopupDismissPayload(DismissRewardScrollPopupCore(requireInitialized: true)));
		}
		string methodName = null;
		string error = null;
		GameObject gameObject = popup.transform.Find("OkayButton")?.gameObject;
		if (gameObject != null && gameObject.activeInHierarchy)
		{
			methodName = TryInvokePegUiPressRelease(gameObject) ?? TryInvokePegUiClick(gameObject);
		}
		if (methodName == null)
		{
			string text = ((name == "MessageModal") ? "OnClosePressed" : "Hide");
			if (!TryInvokeZeroArgMethod(popup, text, out methodName, out error))
			{
				methodName = null;
			}
		}
		return BridgeResponse.Success(new
		{
			visible = true,
			dismissed = (methodName != null),
			kind = name,
			method = (methodName ?? ""),
			error = (error ?? "")
		});
	}

	private static CardListPopup CurrentCardNotice()
	{
		try
		{
			object dialogManager = InvokeStaticNoArg("DialogManager", "Get");
			if (dialogManager == null)
			{
				return null;
			}
			CardListPopup popup = ReadMember(dialogManager, "m_currentDialog") as CardListPopup;
			if (popup == null || popup.gameObject == null || !popup.gameObject.activeInHierarchy)
			{
				return null;
			}
			return popup;
		}
		catch
		{
			return null;
		}
	}

	private BridgeResponse AcknowledgeCardNotice(int expectedId)
	{
		CardListPopup popup = CurrentCardNotice();
		if (popup == null || popup.GetInstanceID() != expectedId || IsActiveGameInProgress())
		{
			return BridgeResponse.Success(new
			{
				deferred = true
			});
		}
		UIBButton okayButton = popup.m_okayButton;
		if (!((DialogBase)popup).IsShown() || okayButton == null || !okayButton.isActiveAndEnabled || !okayButton.transform.IsChildOf(popup.transform) || !((PegUIElement)okayButton).IsEnabled() || !((PegUIElement)okayButton).IsEnabled((UIEventType)0) || !((PegUIElement)okayButton).IsEnabled((UIEventType)2))
		{
			return BridgeResponse.Success(new
			{
				visible = true,
				dismissed = false,
				pending = true,
				kind = "CardListPopup"
			});
		}
		((PegUIElement)okayButton).TriggerPress();
		if (CurrentCardNotice() == popup && ((DialogBase)popup).IsShown() && okayButton != null)
		{
			((PegUIElement)okayButton).TriggerRelease();
		}
		bool dismissed = popup == null || !((DialogBase)popup).IsShown();
		return BridgeResponse.Success(new
		{
			visible = true,
			dismissed = dismissed,
			pending = !dismissed,
			kind = "CardListPopup",
			method = "CardListPopup.m_okayButton.TriggerPress+TriggerRelease"
		});
	}

	private bool CollectionSessionMatches(BridgeRequest request, bool requireHub)
	{
		SceneMgr scene = SceneMgr.Get();
		if (scene == null || scene.IsTransitionNowOrPending() || !scene.IsSceneLoaded() || !IsNetworkLoggedIn() || IsActiveGameInProgress() || GetInt(request.ArgumentsJson, "processId", 0) != _gameProcessId || string.IsNullOrEmpty(NativeLoginStatus.SessionAccountId) || GetString(request.ArgumentsJson, "accountId") != NativeLoginStatus.SessionAccountId)
		{
			return false;
		}
		SceneMgr.Mode mode = scene.GetMode();
		if ((int)mode != 3)
		{
			if (!requireHub)
			{
				if ((int)mode != 7 && (int)mode != 15)
				{
					return (int)mode == 10;
				}
				return true;
			}
			return false;
		}
		return true;
	}

	private BridgeResponse HandleManualPacks(BridgeRequest request)
	{
		if (!CollectionSessionMatches(request, requireHub: true))
		{
			return BridgeResponse.Failure("账号或主界面已变化，开包已停止。");
		}
		NetCache netCache = NetCache.Get();
		NetCache.NetCacheBoosters boosters = netCache == null ? null : netCache.GetNetObject<NetCache.NetCacheBoosters>();
		EventTimingManager clock = EventTimingManager.Get();
		if (boosters == null || boosters.BoosterStacks == null || clock == null)
		{
			return BridgeResponse.Failure("卡包库存尚未就绪。");
		}
		if (NativeLoginStatus.SessionAccountId != _openingSessionAccountId)
		{
			_openingBooster = 0;
		}
		if (_openingBooster > 0)
		{
			NetCache.BoosterStack boosterStack = boosters.GetBoosterStack(_openingBooster);
			if (boosterStack == null || boosterStack.Count <= _openingRemaining)
			{
				_openingBooster = 0;
			}
		}
		NetCache.NetCacheFeatures features = netCache.GetNetObject<NetCache.NetCacheFeatures>();
		PackBatchLimits limits = new PackBatchLimits(features != null && features.MassPackOpeningEnabled, features != null ? features.MassPackOpeningPackLimit : 0, features != null ? features.MassPackOpeningGoldenPackLimit : 0, features != null && features.MassCatchupPackOpeningEnabled, features != null ? features.MassCatchupPackOpeningPackLimit : 0, features != null ? features.MassPackOpeningHooverChunkSize : 0);
		var array = (from p in (from s in boosters.BoosterStacks
				where s.Id > 0 && s.Id != 629 && s.Count > 0
				select new
				{
					stack = s,
					record = GameDbf.Booster.GetRecord(s.Id)
				}).Where(p => p.record != null && !p.record.IsUpcoming && clock.IsEventActive(p.record.OpenPackEvent))
			orderby p.stack.Id
			select new
			{
				id = p.stack.Id,
				count = p.stack.Count,
				name = BoosterPackUtils.GetBoosterPackName(p.record),
				isCatchup = p.record.IsCatchupPack,
				batchSize = limits.Next(p.stack.Count, p.record.Premium == 1, p.record.IsCatchupPack)
			}).ToArray();
		if (string.Equals(request.Command, "openablePacks", StringComparison.OrdinalIgnoreCase))
		{
			return BridgeResponse.Success(new
			{
				stacks = array,
				pending = (_openingBooster != 0),
				limits = limits
			});
		}
		int id = GetInt(request.ArgumentsJson, "boosterId", 0);
		var anon = array.FirstOrDefault(s => s.id == id);
		if (_openingBooster != 0 || anon == null || anon.count != GetInt(request.ArgumentsJson, "expectedCount", -1) || anon.batchSize != GetInt(request.ArgumentsJson, "batchSize", -1) || (!anon.isCatchup && array.Any(s => s.isCatchup)) || array.Sum(s => s.count) != GetInt(request.ArgumentsJson, "expectedTotal", -1) || !ReadMainMenuReadiness().ready)
		{
			return BridgeResponse.Failure("库存或主界面已变化，或上次开包尚未确认。请核对后重试。");
		}
		try
		{
			_openingBooster = id;
			_openingRemaining = anon.count - anon.batchSize;
			_openingSessionAccountId = NativeLoginStatus.SessionAccountId;
			BoosterPackUtils.OpenBooster(id, anon.batchSize);
		}
		catch
		{
			_openingBooster = 0;
			throw;
		}
		return BridgeResponse.Success(new
		{
			submitted = true,
			batchSize = anon.batchSize
		});
	}

	private BridgeResponse ReadExpansionCollection(BridgeRequest request)
	{
		if (!CollectionSessionMatches(request, GetBool(request.ArgumentsJson, "requireHub", defaultValue: true)))
		{
			return BridgeResponse.Failure("请在炉石主界面稳定后刷新收藏。");
		}
		CollectionManager manager = CollectionManager.Get();
		EventTimingManager clock = EventTimingManager.Get();
		if (manager == null || !manager.IsFullyLoaded() || clock == null)
		{
			return BridgeResponse.Failure("卡牌收藏尚未就绪。");
		}
		BoosterDbfRecord boosterRecord = (from b in GameDbf.Booster.GetRecords().Where((BoosterDbfRecord b) => b.LatestExpansionOrder > 0 && b.CardSetId > 0 && !b.IsUpcoming && !b.IsCatchupPack && b.Premium <= 0 && clock.IsEventActive(b.OpenPackEvent))
			orderby b.LatestExpansionOrder descending
			select b).FirstOrDefault((BoosterDbfRecord b) =>
		{
			CardSetDbfRecord record = GameDbf.CardSet.GetRecord(b.CardSetId);
			return record != null && record.IsCollectible && !record.IsCoreCardSet && clock.IsEventActive(record.ContentLaunchEvent);
		});
		if (boosterRecord == null)
		{
			return BridgeResponse.Failure("暂时无法确定已上线的扩展包。");
		}
		List<object> list = new List<object>();
		foreach (CollectibleCard allCard in manager.GetAllCards())
		{
			if (allCard != null && (int)allCard.Set == boosterRecord.CardSetId && !allCard.IsHeroSkin && !allCard.IsMercenaryAbility && GameUtils.IsCardGameplayEventActive(allCard.CardId))
			{
				list.Add(new
				{
					name = allCard.Name,
					rarity = (int)allCard.Rarity,
					owned = (allCard.OwnedCount > 0)
				});
			}
		}
		return BridgeResponse.Success(new
		{
			setId = boosterRecord.CardSetId,
			name = BoosterPackUtils.GetBoosterPackName(boosterRecord),
			cards = list
		});
	}

	private RewardPopupDismissResult DismissPreMatchQuestNotice(bool dryRun = false)
	{
		RewardPopupDismissResult rewardPopupDismissResult = new RewardPopupDismissResult
		{
			Kind = "QuestNotificationPopup"
		};
		if (!IsPreMatchRewardSceneSafe())
		{
			return rewardPopupDismissResult;
		}
		if (_preMatchQuestNotice == null && DateTime.UtcNow >= _nextQuestNoticeProbe)
		{
			_nextQuestNoticeProbe = DateTime.UtcNow.AddSeconds(1.0);
			Type type = FindLoadedComponentType("Hearthstone.Progression.QuestNotificationPopup");
			if (type != null)
			{
				_preMatchQuestNotice = UnityEngine.Object.FindObjectsOfType(type).OfType<Component>().FirstOrDefault((Component c) => c != null && IsVisiblePopupComponent(c.gameObject, "Hearthstone.Progression.QuestNotificationPopup"));
			}
		}
		Component preMatchQuestNotice = _preMatchQuestNotice;
		if (preMatchQuestNotice == null || preMatchQuestNotice.gameObject == null || !preMatchQuestNotice.gameObject.activeInHierarchy)
		{
			_preMatchQuestNotice = null;
			return rewardPopupDismissResult;
		}
		rewardPopupDismissResult.Visible = true;
		if (dryRun || (object)preMatchQuestNotice == _dismissedQuestNotice)
		{
			return rewardPopupDismissResult;
		}
		rewardPopupDismissResult.Dismissed = TryInvokeZeroArgMethod(preMatchQuestNotice, "Hide", out var methodName, out var error);
		rewardPopupDismissResult.Method = methodName ?? "";
		rewardPopupDismissResult.Error = error ?? "";
		if (rewardPopupDismissResult.Dismissed)
		{
			_dismissedQuestNotice = preMatchQuestNotice;
			Logger.LogInfo("Dismissed pre-match QuestNotificationPopup through native Hide.");
		}
		return rewardPopupDismissResult;
	}

	private bool IsPreMatchRewardSceneSafe()
	{
		object instance = InvokeStaticNoArg("SceneMgr", "Get");
		switch (InvokeNoArg(instance, "GetMode")?.ToString() ?? "")
		{
		case "TOURNAMENT":
		case "BACON":
		case "DRAFT":
			if (!IsActiveGameInProgress() && !TryInvokeBool(InvokeStaticNoArg("GameMgr", "Get"), "IsFindingGame") && !TryInvokeBool(instance, "IsInGame"))
			{
				return !TryInvokeBool(instance, "IsDoingSceneDrivenTransition");
			}
			break;
		}
		return false;
	}

	private BridgeResponse DrainPreMatchRewards()
	{
		if (!IsPreMatchRewardSceneSafe())
		{
			return BridgeResponse.Success(new
			{
				unsafeToStart = true
			});
		}
		if (!IsNetworkLoggedIn())
		{
			return BridgeResponse.Failure("Reward account is not logged in.");
		}
		object obj = InvokeNoArg(InvokeStaticNoArg("Hearthstone.Progression.RewardTrackManager", "Get"), "GetRewardPresenter");
		object obj2 = InvokeNoArg(InvokeStaticNoArg("Hearthstone.Progression.AchievementManager", "Get"), "GetRewardPresenter");
		object cardReplacementManager = GetCardReplacementManager();
		RewardPopupDismissResult rewardPopupDismissResult = DismissPreMatchQuestNotice();
		RewardPopupDismissResult rewardPopupDismissResult2 = (rewardPopupDismissResult.Visible ? new RewardPopupDismissResult() : TryAcceptCardReplacementPopup());
		RewardPopupDismissResult rewardPopupDismissResult3 = ((rewardPopupDismissResult.Visible || rewardPopupDismissResult2.Visible) ? new RewardPopupDismissResult() : DismissRewardScrollPopupCore(requireInitialized: true));
		object instance = ReadMember(cardReplacementManager, "m_rewardPresenter");
		int num;
		if (!TryInvokeBool(cardReplacementManager, "IsWaitingToShow") && (!(ReadMember(cardReplacementManager, "m_currentPopup") is UnityEngine.Object obj3) || !(obj3 != null)))
		{
			object obj4 = ReadMember(cardReplacementManager, "m_isResultDisplaying");
			if (!(obj4 is bool) || !(bool)obj4)
			{
				ICollection obj5 = ReadMember(cardReplacementManager, "m_rerollResults") as ICollection;
				if ((obj5 == null || obj5.Count <= 0) && !rewardPopupDismissResult2.Visible && !TryInvokeBool(instance, "HasReward"))
				{
					num = (TryInvokeBool(instance, "IsShowingReward") ? 1 : 0);
					goto IL_0143;
				}
			}
		}
		num = 1;
		goto IL_0143;
		IL_0143:
		bool flag = (byte)num != 0;
		bool flag2 = TryInvokeBool(obj, "HasReward") || TryInvokeBool(obj, "IsShowingReward");
		bool flag3 = TryInvokeBool(obj2, "HasReward") || TryInvokeBool(obj2, "IsShowingReward");
		if (!rewardPopupDismissResult.Visible && !flag && !rewardPopupDismissResult3.Visible && !TryInvokeBool(obj, "IsShowingReward") && !TryInvokeBool(obj2, "IsShowingReward"))
		{
			object obj6;
			if (TryInvokeBool(obj, "HasReward"))
			{
				obj6 = obj;
			}
			else
			{
				obj6 = (TryInvokeBool(obj2, "HasReward") ? obj2 : null);
			}
			obj6?.GetType().GetMethod("ShowNextReward", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new Type[1] { typeof(Action) }, null)?.Invoke(obj6, new object[1]);
		}
		return BridgeResponse.Success(new
		{
			cleanupPending = (((rewardPopupDismissResult.Visible | flag) || rewardPopupDismissResult3.Visible) | flag2 | flag3),
			popupDismissed = (rewardPopupDismissResult.Dismissed || rewardPopupDismissResult2.Dismissed || rewardPopupDismissResult3.Dismissed),
			questNoticeVisible = rewardPopupDismissResult.Visible,
			questNoticeDismissed = rewardPopupDismissResult.Dismissed,
			questNoticeError = rewardPopupDismissResult.Error
		});
	}

	private static Component FindReturningWelcomeBanner()
	{
		GameObject root = GameObject.Find("/OverlayUI(Clone)/UICanvasHeightScale/Center/WoodenSign_Paint_Welcome_Back(Clone)");
		if (root == null || !root.activeInHierarchy)
		{
			return null;
		}
		return root.GetComponents<Component>().FirstOrDefault((Component c) =>
		{
			if (c != null && ReturningWelcomeBannerPolicy.IsCandidate(c.GetType().FullName, GetPath(root)))
			{
				object obj = ReadMember(c, "m_onCloseCallbackCalled");
				if (obj is bool)
				{
					return !(bool)obj;
				}
				return false;
			}
			return false;
		});
	}

	private static Component FindReturningDeckPicker()
	{
		GameObject gameObject = GameObject.Find("/Tournament(Clone)/DeckPickerTray(Clone)");
		if (!(gameObject == null))
		{
			return gameObject.GetComponents<Component>().FirstOrDefault((Component c) => c != null && c.GetType().Name == "DeckPickerTrayDisplay");
		}
		return null;
	}

	private void ReadReturningStartupReadiness(MainMenuReadiness state)
	{
		if (state.scene != "HUB" || state.boxState != "SET_ROTATION" || state.startupPending)
		{
			_blockedRotationButton = null;
		}
		object instance = InvokeStaticNoArg("ReturningPlayerMgr", "Get");
		state.returningPlayerStatus = ReadMember(instance, "m_returningPlayerStatus")?.ToString() ?? "";
		object obj = ReadMember(instance, "IsInReturningPlayerMode");
		state.isReturningPlayer = obj is bool && (bool)obj;
		Component component = (state.isReturningPlayer ? FindReturningWelcomeBanner() : null);
		state.returningWelcomeBannerId = ((!(component == null)) ? component.GetInstanceID() : 0);
		if (state.returningWelcomeBannerId != 0)
		{
			state.ready = false;
		}
		string text = ((!(state.scene == "TOURNAMENT")) ? "" : (ReadMember(FindReturningDeckPicker(), "m_setRotationTutorialState")?.ToString() ?? ""));
		state.setRotationStartupPending = !state.startScreen && (state.boxState.StartsWith("SET_ROTATION", StringComparison.Ordinal) || text == "READY" || _setRotationReturnInFlight);
		if (state.setRotationStartupPending)
		{
			state.ready = false;
		}
		state.returningStartupPending = state.isReturningPlayer && !state.startScreen && (state.returningWelcomeBannerId != 0 || state.startupPending || state.boxState.StartsWith("SET_ROTATION", StringComparison.Ordinal) || text == "READY" || _setRotationReturnInFlight || (state.atMainMenu && !state.ready));
		state.returningStage = $"{state.boxState}:{text}:{state.startupPopupId}:{_setRotationReturnInFlight}:welcome={state.returningWelcomeBannerId}:scene={state.scene}";
	}

	private object ReadReturningPlayerState()
	{
		return ReadMainMenuReadiness();
	}

	private BridgeResponse AdvanceReturningPlayerStartup(BridgeRequest request)
	{
		MainMenuReadiness mainMenuReadiness = ReadMainMenuReadiness();
		if (mainMenuReadiness.activeGameplay || (!mainMenuReadiness.isReturningPlayer && !mainMenuReadiness.setRotationStartupPending) || mainMenuReadiness.startScreen || mainMenuReadiness.ready || mainMenuReadiness.returningStage != GetString(request.ArgumentsJson, "expectedStage"))
		{
			return BridgeResponse.Success(new
			{
				deferred = true,
				isReturningPlayer = mainMenuReadiness.isReturningPlayer
			});
		}
		if (mainMenuReadiness.startupPopupKind == "CardListPopup")
		{
			return AcknowledgeCardNotice(mainMenuReadiness.startupPopupId);
		}
		if (mainMenuReadiness.returningWelcomeBannerId != 0)
		{
			Component component = FindReturningWelcomeBanner();
			if (!(component == null) && component.GetInstanceID() == mainMenuReadiness.returningWelcomeBannerId && _closedReturningWelcomeBannerId != mainMenuReadiness.returningWelcomeBannerId)
			{
				object obj = ReadMember(component, "m_showSpellComplete");
				if (obj is bool && (bool)obj && ReadMember(component, "m_onCloseBannerPopup") is Delegate)
				{
					if (!TryInvokeZeroArgMethod(component, "Close", out var methodName, out var error))
					{
						return BridgeResponse.Failure(error);
					}
					_closedReturningWelcomeBannerId = mainMenuReadiness.returningWelcomeBannerId;
					return BridgeResponse.Success(new
					{
						visible = true,
						dismissed = true,
						kind = "ReturningWelcomeBanner",
						method = methodName
					});
				}
			}
			return BridgeResponse.Success(new
			{
				visible = true,
				pending = true,
				dismissed = false,
				kind = "ReturningWelcomeBanner"
			});
		}
		string boxState = mainMenuReadiness.boxState;
		if (boxState == "SET_ROTATION" || boxState == "SET_ROTATION_LOADING")
		{
			PopupDisplayManager popupDisplay = PopupDisplayManager.Get();
			if (popupDisplay != null && popupDisplay.IsShowing)
			{
				object currentDialog = ReadMember(DialogManager.Get(), "m_currentDialog");
				LuckyDrawEventDialog luckyDraw = currentDialog as LuckyDrawEventDialog;
				if (luckyDraw != null && ((DialogBase)luckyDraw).IsShown())
				{
					_blockedRotationButton = null;
					((DialogBase)luckyDraw).Hide();
					return BridgeResponse.Success(new
					{
						visible = true,
						dismissed = !((DialogBase)luckyDraw).IsShown(),
						kind = "LuckyDrawEventDialog"
					});
				}
				DialogManager dialogManager = DialogManager.Get();
				if (dialogManager != null && !dialogManager.ShowingDialog())
				{
					Component startupPopup = FindStartupBlockingPopup();
					if (startupPopup != null)
					{
						_blockedRotationButton = null;
						return DismissKnownStartupPopup(startupPopup);
					}
				}
			}
		}
		SetRotationTransitionResult setRotationTransitionResult = TryHandleSetRotationTransitionCore();
		if (setRotationTransitionResult.Failed)
		{
			return BridgeResponse.Failure(setRotationTransitionResult.Error);
		}
		if (setRotationTransitionResult.Visible)
		{
			return BridgeResponse.Success(new
			{
				visible = true,
				dismissed = setRotationTransitionResult.Dismissed,
				pending = setRotationTransitionResult.Pending,
				kind = "SetRotationTransition",
				stage = setRotationTransitionResult.Stage,
				method = setRotationTransitionResult.Method,
				error = setRotationTransitionResult.Error
			});
		}
		BridgeResponse bridgeResponse = DismissInGameMessageModal();
		if (bridgeResponse.Ok)
		{
			object obj = ReadMember(bridgeResponse.Data, "visible");
			if (!(obj is bool) || !(bool)obj)
			{
				BridgeResponse bridgeResponse2 = DismissNavigationPopup(request);
				if (bridgeResponse2.Ok)
				{
					obj = ReadMember(bridgeResponse2.Data, "visible");
					if (!(obj is bool) || !(bool)obj)
					{
						return DismissRewardPopup(new BridgeRequest
						{
							Command = "dismissRewardPopup",
							ArgumentsJson = "{\"requireMainMenuReady\":true,\"includeEndOfGameXp\":false}"
						});
					}
				}
				return bridgeResponse2;
			}
		}
		return bridgeResponse;
	}

	private static bool SeasonalRequestExpired(BridgeRequest request)
	{
		long num = GetLong(request.ArgumentsJson, "deadlineUnixMs", 0L) - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
		if (num > 0)
		{
			return num > 21000;
		}
		return true;
	}

	private BridgeResponse ClaimDarkmoonRewards(BridgeRequest request)
	{
		if (!IsPreMatchRewardSceneSafe())
		{
			return BridgeResponse.Success(new
			{
				unsafeToStart = true
			});
		}
		if (!IsNetworkLoggedIn())
		{
			return BridgeResponse.Failure("Darkmoon account is not logged in.");
		}
		bool flag = GetBool(request.ArgumentsJson, "dryRun", defaultValue: false);
		if (!flag && SeasonalRequestExpired(request))
		{
			return BridgeResponse.Success(new
			{
				expired = true
			});
		}
		try
		{
			object manager = InvokeStaticNoArg("LuckyDrawManager", "Get");
			if (manager == null)
			{
				return BridgeResponse.Success(new
				{
					ready = false
				});
			}
			IDictionary states = ReadMember(manager, "ActiveBoxStates") as IDictionary;
			string text = manager.GetType().GetField("Status", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null)?.ToString();
			bool flag2 = text == "Ready" && states != null && TryInvokeBool(manager, "BoxUpdateStateTaskDone");
			object[] boxes = ((states == null) ? Array.Empty<object>() : states.Keys.Cast<object>().Select((Func<object, object>)((object key) =>
			{
				object obj5 = states[key];
				object instance3 = ReadMember(obj5, "DataModel");
				object instance4 = ReadMember(obj5, "NextPullLicense");
				int boxId = Convert.ToInt32(key);
				bool free = IsVerifiedFreeDarkmoonPull(manager, obj5);
				int owned = ReadMemberAsInt(instance3, "OwnedRewardCount", 0);
				int acknowledged = ReadMemberAsInt(instance3, "OwnedAckedRewardCount", 0);
				bool closed = ReadMemberAsBool(instance3, "IsClosed", defaultValue: true);
				int pullIndex = ReadMemberAsInt(instance4, "PullIndex", -1);
				IEnumerable obj6 = ReadMember(ReadMember(instance4, "LicenseProduct"), "Prices") as IEnumerable;
				return new
				{
					boxId = boxId,
					free = free,
					owned = owned,
					acknowledged = acknowledged,
					closed = closed,
					pullIndex = pullIndex,
					price = ReadMember((obj6 != null) ? obj6.Cast<object>().FirstOrDefault() : null, "Amount")
				};
			})).ToArray());
			if (flag)
			{
				return BridgeResponse.Success(new
				{
					ready = flag2,
					status = text,
					boxes = boxes,
					phase = DarkmoonPhase()
				});
			}
			if (_darkmoonClaim != null)
			{
				DarkmoonClaim darkmoonClaim = _darkmoonClaim;
				if (manager != darkmoonClaim.Manager)
				{
					return BridgeResponse.Failure("Darkmoon manager changed; retry next match.");
				}
				if (darkmoonClaim.Error != null)
				{
					darkmoonClaim.Detach();
					_darkmoonClaim = null;
					return BridgeResponse.Failure(darkmoonClaim.Error);
				}
				if (darkmoonClaim.Acknowledged)
				{
					darkmoonClaim.Detach();
					_darkmoonClaim = null;
					RefreshDarkmoonState(manager);
					return BridgeResponse.Success(new
					{
						ready = true,
						done = false,
						confirmedCount = 1,
						phase = "refresh",
						boxId = darkmoonClaim.BoxId,
						rewardId = darkmoonClaim.RewardId
					});
				}
				if (darkmoonClaim.RewardId > 0 && !darkmoonClaim.AckSubmitted)
				{
					darkmoonClaim.AckSubmitted = true;
					RequireNativeMethod(manager, "OnAcknowledgeLuckyDrawRewardScroll", 3).Invoke(manager, new object[3] { darkmoonClaim.BoxId, darkmoonClaim.RewardId, false });
				}
				else if (darkmoonClaim.PurchaseFinished && !darkmoonClaim.PullSubmitted)
				{
					IDictionary dictionary = states;
					object obj = ((dictionary != null && dictionary.Contains(darkmoonClaim.BoxId)) ? states[darkmoonClaim.BoxId] : null);
					object instance = ReadMember(obj, "NextPullLicense");
					if (!flag2 || !IsVerifiedFreeDarkmoonPull(manager, obj) || ReadMemberAsInt(instance, "PullIndex", -1) != darkmoonClaim.PullIndex || Convert.ToInt64(ReadMember(instance, "AccountLicenseId") ?? ((object)0L)) != darkmoonClaim.LicenseId)
					{
						return BridgeResponse.Failure("Free pull identity changed; no draw submitted.");
					}
					if (!OwnsDarkmoonLicense(manager, darkmoonClaim.LicenseId))
					{
						return BridgeResponse.Success(new
						{
							ready = flag2,
							done = false,
							phase = "license"
						});
					}
					darkmoonClaim.PullSubmitted = true;
					RequireNativeMethod(manager, "UseLuckyDrawPull", 1).Invoke(manager, new object[1] { darkmoonClaim.BoxId });
				}
				return BridgeResponse.Success(new
				{
					ready = true,
					done = false,
					phase = DarkmoonPhase()
				});
			}
			if (!flag2)
			{
				if (!_darkmoonRefreshRequested && TryInvokeBool(manager, "BoxUpdateStateTaskDone"))
				{
					RefreshDarkmoonState(manager);
				}
				return BridgeResponse.Success(new
				{
					ready = false,
					done = false,
					phase = "state"
				});
			}
			_darkmoonRefreshRequested = false;
			if (Convert.ToInt64(ReadMember(manager, "m_currentPMTProductBeingPurchased") ?? ((object)(-1L))) <= 0)
			{
				object obj2 = ReadMember(manager, "IsPurchasingPrerequisite");
				if (!(obj2 is bool) || !(bool)obj2)
				{
					foreach (object item in states.Keys.Cast<object>().OrderBy(Convert.ToInt32))
					{
						object obj3 = states[item];
						if (!IsVerifiedFreeDarkmoonPull(manager, obj3))
						{
							continue;
						}
						object instance2 = ReadMember(obj3, "NextPullLicense");
						DarkmoonClaim darkmoonClaim2 = new DarkmoonClaim
						{
							Manager = manager,
							BoxId = Convert.ToInt32(item),
							PullIndex = ReadMemberAsInt(instance2, "PullIndex", -1),
							LicenseId = Convert.ToInt64(ReadMember(instance2, "AccountLicenseId") ?? ((object)0L))
						};
						if (darkmoonClaim2.LicenseId > 0 && darkmoonClaim2.PullIndex >= 0)
						{
							RequireNativeMethod(manager, "UseLuckyDrawPull", 1);
							RequireNativeMethod(manager, "OnAcknowledgeLuckyDrawRewardScroll", 3);
							MethodInfo methodInfo = RequireNativeMethod(manager, "StartLuckyDrawPullPurchase", 1);
							if (DarkmoonHasPrerequisitePurchase(obj3))
							{
								return BridgeResponse.Failure("Free draw requires another purchase; skipped.");
							}
							try
							{
								darkmoonClaim2.Attach();
							}
							catch
							{
								darkmoonClaim2.Detach();
								throw;
							}
							_darkmoonClaim = darkmoonClaim2;
							darkmoonClaim2.PurchaseFinished = OwnsDarkmoonLicense(manager, darkmoonClaim2.LicenseId);
							if (!darkmoonClaim2.PurchaseFinished)
							{
								methodInfo.Invoke(manager, new object[1] { darkmoonClaim2.BoxId });
							}
							return BridgeResponse.Success(new
							{
								ready = true,
								done = false,
								submittedCount = 1,
								phase = DarkmoonPhase(),
								boxId = darkmoonClaim2.BoxId,
								pullIndex = darkmoonClaim2.PullIndex
							});
						}
					}
					return BridgeResponse.Success(new
					{
						ready = true,
						done = true,
						boxes = boxes
					});
				}
			}
			return BridgeResponse.Success(new
			{
				ready = false,
				done = false,
				phase = "busy"
			});
		}
		catch (Exception ex)
		{
			return BridgeResponse.Failure(ex.GetBaseException().Message);
		}
	}

	private string DarkmoonPhase()
	{
		if (_darkmoonClaim != null)
		{
			if (!_darkmoonClaim.Acknowledged)
			{
				if (!_darkmoonClaim.AckSubmitted)
				{
					if (!_darkmoonClaim.PullSubmitted)
					{
						return "license";
					}
					return "draw";
				}
				return "acknowledgement";
			}
			return "confirmed";
		}
		return "idle";
	}

	private void RefreshDarkmoonState(object manager)
	{
		_darkmoonRefreshRequested = true;
		RequireNativeMethod(manager, "UpdateLuckyDrawBoxState", 2).Invoke(manager, new object[2] { null, false });
	}

	private static MethodInfo RequireNativeMethod(object target, string name, int parameterCount)
	{
		return target?.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).SingleOrDefault((MethodInfo m) => m.Name == name && m.GetParameters().Length == parameterCount) ?? throw new MissingMethodException(name);
	}

	private static bool OwnsDarkmoonLicense(object manager, long id)
	{
		object obj = RequireNativeMethod(manager, "AccountOwnsLicenseForPull", 1).Invoke(manager, new object[1] { id });
		if (obj is bool)
		{
			return (bool)obj;
		}
		return false;
	}

	private static bool DarkmoonHasPrerequisitePurchase(object state)
	{
		object obj = (FindLoadedType("Blizzard.T5.Services.ServiceManager")?.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Single((MethodInfo m) => m.Name == "Get" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0))?.MakeGenericMethod(FindLoadedType("PurchaseManager")).Invoke(null, null) ?? throw new InvalidOperationException("Purchase service is not ready.");
		MethodInfo methodInfo = RequireNativeMethod(obj, "HasPrerequisitePurchase", 5);
		object obj2 = ReadMember(ReadMember(state, "NextPullLicense"), "LicenseProduct");
		IEnumerable obj3 = ReadMember(obj2, "Prices") as IEnumerable;
		object obj4 = ((obj3 != null) ? obj3.Cast<object>().FirstOrDefault() : null);
		object obj5 = Activator.CreateInstance(methodInfo.GetParameters()[2].ParameterType);
		object obj6 = methodInfo.Invoke(obj, new object[5] { obj2, obj4, obj5, 1, null });
		return !(obj6 is bool) || (bool)obj6;
	}

	private static bool IsVerifiedFreeDarkmoonPull(object manager, object state)
	{
		if (state == null)
		{
			return false;
		}
		object obj = ReadMember(state, "DataModel");
		if (obj != null)
		{
			object obj2 = ReadMember(obj, "IsClosed");
			if (obj2 is bool && !(bool)obj2)
			{
				obj2 = ReadMember(obj, "IsInGracePeriod");
				if (obj2 is bool && !(bool)obj2)
				{
					int num = ReadIntMember(ReadMember(state, "DbfRecord"), "get_ID", 0);
					if (num > 0)
					{
						obj2 = RequireNativeMethod(manager, "IsBoxEventActive", 1).Invoke(manager, new object[1] { num });
						if (obj2 is bool && (bool)obj2)
						{
							IEnumerable obj3 = ReadMember(ReadMember(ReadMember(state, "NextPullLicense"), "LicenseProduct"), "Prices") as IEnumerable;
							object obj4 = ((obj3 != null) ? obj3.Cast<object>().FirstOrDefault() : null);
							if (obj4 != null && ReadMember(obj4, "Amount") is float num2 && num2 == 0f)
							{
								obj2 = RequireNativeMethod(manager, "IsFreePullAvailableForBox", 1).Invoke(manager, new object[1] { state });
								if (obj2 is bool)
								{
									return (bool)obj2;
								}
								return false;
							}
							return false;
						}
					}
					return false;
				}
			}
		}
		return false;
	}

	private BridgeResponse ClaimEventRewards(BridgeRequest request)
	{
		if (!IsPreMatchRewardSceneSafe())
		{
			return BridgeResponse.Success(new
			{
				unsafeToStart = true
			});
		}
		if (!IsNetworkLoggedIn())
		{
			return BridgeResponse.Failure("Event account is not logged in.");
		}
		bool flag = GetBool(request.ArgumentsJson, "dryRun", defaultValue: false);
		if (!flag && SeasonalRequestExpired(request))
		{
			return BridgeResponse.Success(new
			{
				expired = true
			});
		}
		try
		{
			RewardTrackReadResult rewardTrackReadResult = ReadRewardTrackClaimCandidates(includeEventTracks: true, includeApprenticeTracks: false, includePetTracks: false, 7);
			if (flag)
			{
				return BridgeResponse.Success(new
				{
					ready = rewardTrackReadResult.RewardTracksReady,
					state = ToRewardTrackPayload(rewardTrackReadResult, 40)
				});
			}
			if (!rewardTrackReadResult.Supported || !rewardTrackReadResult.RewardTracksReady)
			{
				return BridgeResponse.Success(new
				{
					ready = false
				});
			}
			SilentEventRewardPresentation.EnsureInstalled();
			int num = 0;
			foreach (RewardTrackClaimCandidate item in rewardTrackReadResult.Candidates.Where((RewardTrackClaimCandidate r) => r.StatusValue == 1))
			{
				MethodInfo methodInfo = RequireNativeMethod(item.Track, "AckReward", 3);
				object obj = Enum.ToObject(methodInfo.GetParameters()[2].ParameterType, item.PaidType);
				object obj2 = methodInfo.Invoke(item.Track, new object[3] { item.TrackId, item.Level, obj });
				if (obj2 is bool && (bool)obj2)
				{
					SilentEventRewardPresentation.Forget(item.Track, item.TrackId, item.Level, item.PaidType);
					num++;
				}
			}
			if (rewardTrackReadResult.Candidates.Any((RewardTrackClaimCandidate r) =>
			{
				object obj3 = ReadMember(r.Track, "IsRewardClaimPending");
				return obj3 is bool && (bool)obj3;
			}))
			{
				return BridgeResponse.Success(new
				{
					ready = true,
					done = false,
					confirmedCount = num,
					phase = "server"
				});
			}
			RewardTrackClaimCandidate rewardTrackClaimCandidate = rewardTrackReadResult.Candidates.FirstOrDefault((RewardTrackClaimCandidate r) => r.IsClaimable && (r.StatusValue == 0 || r.StatusValue == 3) && (!r.ChooseOne || r.FirstRewardItemAssetId > 0));
			if (rewardTrackClaimCandidate == null)
			{
				return BridgeResponse.Success(new
				{
					ready = true,
					done = true,
					confirmedCount = num
				});
			}
			SilentEventRewardPresentation.Track(rewardTrackClaimCandidate.Track, rewardTrackClaimCandidate.TrackId, rewardTrackClaimCandidate.Level, rewardTrackClaimCandidate.PaidType);
			if (!TryClaimRewardTrackReward(rewardTrackClaimCandidate, rewardTrackClaimCandidate.ChooseOne ? rewardTrackClaimCandidate.FirstRewardItemAssetId : 0, out var methodName, out var error))
			{
				SilentEventRewardPresentation.Forget(rewardTrackClaimCandidate.Track, rewardTrackClaimCandidate.TrackId, rewardTrackClaimCandidate.Level, rewardTrackClaimCandidate.PaidType);
				return BridgeResponse.Failure(error ?? "Event claim was rejected.");
			}
			return BridgeResponse.Success(new
			{
				ready = true,
				done = false,
				submittedCount = 1,
				confirmedCount = num,
				method = methodName,
				trackId = rewardTrackClaimCandidate.TrackId,
				level = rewardTrackClaimCandidate.Level,
				phase = "server"
			});
		}
		catch (Exception ex)
		{
			return BridgeResponse.Failure(ex.GetBaseException().Message);
		}
	}

	private static SetRotationNewPlayerPopup FindSetRotationNewPlayerNotice()
	{
		GameObject gameObject = GameObject.Find("/OverlayUI(Clone)/UICanvasHeightScale/Center/SetRotationNewPlayerPopup(Clone)");
		if (gameObject == null || !gameObject.activeInHierarchy)
		{
			return null;
		}

		SetRotationNewPlayerPopup notice = gameObject.GetComponent<SetRotationNewPlayerPopup>();
		return notice != null && notice.IsShown() ? notice : null;
	}

	private RewardPopupDismissResult DismissSetRotationNewPlayerNotice(SetRotationNewPlayerPopup notice)
	{
		var result = new RewardPopupDismissResult { Kind = "SetRotationNewPlayerPopup" };
		if (IsActiveGameInProgress() || notice == null)
		{
			return result;
		}

		result.Visible = true;
		notice.Hide();
		result.Dismissed = true;
		result.Method = "SetRotationNewPlayerPopup.Hide";
		result.Target = Describe(notice.gameObject, includeComponents: false);
		return result;
	}

	private RewardPopupDismissResult DismissRotatedBoostersPopup()
	{
		RewardPopupDismissResult rewardPopupDismissResult = new RewardPopupDismissResult
		{
			Kind = "SetRotationRotatedBoostersPopup"
		};
		if (IsActiveGameInProgress())
		{
			return rewardPopupDismissResult;
		}
		GameObject gameObject = GameObject.Find("/OverlayUI(Clone)/UICanvasHeightScale/Center/SetRotationRotatedBoostersPopup Popup Bone/SetRotationRotatedBoostersPopup");
		Component component = ((gameObject == null) ? null : gameObject.GetComponents<Component>().FirstOrDefault((Component c) => c != null && c.GetType().Name == "SetRotationRotatedBoostersPopup"));
		if (component == null || !IsVisiblePopupComponent(gameObject, rewardPopupDismissResult.Kind))
		{
			_closingRotatedBoostersPopup = null;
			return rewardPopupDismissResult;
		}
		rewardPopupDismissResult.Visible = true;
		if ((object)_closingRotatedBoostersPopup == component)
		{
			return rewardPopupDismissResult;
		}
		if (TryInvokeZeroArgMethod(component, "Hide", out var methodName, out var error))
		{
			_closingRotatedBoostersPopup = component;
			rewardPopupDismissResult.Dismissed = true;
			rewardPopupDismissResult.Method = methodName;
			rewardPopupDismissResult.Target = Describe(gameObject, includeComponents: false);
		}
		else
		{
			rewardPopupDismissResult.Error = error;
		}
		return rewardPopupDismissResult;
	}

	private static string StudioString(string json, string name)
	{
		return Regex.Replace(GetString(json, name) ?? "", "\\\\u([0-9a-fA-F]{4})", (Match m) => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
	}

	private static object StudioCall(object target, string method, params object[] args)
	{
		if (target == null)
		{
			throw new InvalidOperationException(method + ": native target unavailable.");
		}
		Type type = (target as Type) ?? target.GetType();
		BindingFlags bindingAttr = ((target is Type) ? (BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) : (BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
		MethodInfo? methodInfo = type.GetMethods(bindingAttr).SingleOrDefault((MethodInfo m) => m.Name == method && m.GetParameters().Length == args.Length && m.GetParameters().Select((ParameterInfo p, int i) => args[i] == null || p.ParameterType.IsInstanceOfType(args[i])).All((bool v) => v));
		if (methodInfo == null)
		{
			throw new MissingMethodException(type.FullName, method);
		}
		return methodInfo.Invoke((target is Type) ? null : target, args);
	}

	private object StudioDeckManager()
	{
		if (IsActiveGameInProgress() || !IsNetworkLoggedIn())
		{
			throw new InvalidOperationException("Deck management requires an authenticated client outside gameplay.");
		}
		object instance = InvokeStaticNoArg("SceneMgr", "Get");
		string text = InvokeNoArg(instance, "GetMode")?.ToString();
		if (!(text != "HUB"))
		{
			object obj = InvokeNoArg(instance, "IsSceneLoaded");
			if (obj is bool && (bool)obj)
			{
				obj = InvokeNoArg(instance, "IsTransitionNowOrPending");
				if (obj is bool && !(bool)obj)
				{
					object obj2 = InvokeStaticNoArg("CollectionManager", "Get");
					obj = StudioCall(obj2, "IsFullyLoaded");
					if (!(obj is bool) || !(bool)obj)
					{
						throw new StudioDeckNotReadyException("Collection is not fully loaded.");
					}
					obj = StudioCall(obj2, "AreAllDeckContentsReady");
					if (!(obj is bool) || !(bool)obj)
					{
						if (Time.realtimeSinceStartup >= _studioNextContentsRequest)
						{
							_studioNextContentsRequest = Time.realtimeSinceStartup + 2f;
							StudioCall(obj2, "RequestDeckContentsForDecksWithoutContentsLoaded", new object[1]);
						}
						throw new StudioDeckNotReadyException("Waiting for the server to load missing deck contents.");
					}
					return obj2;
				}
			}
		}
		throw new StudioDeckNotReadyException("Deck management requires the stable main menu (scene=" + text + ").", text != "HUB");
	}

	private static object[] StudioDeckObjects(object manager)
	{
		return (from object e in (IEnumerable)StudioCall(manager, "GetDecks")
			select (!(e is DictionaryEntry dictionaryEntry)) ? ReadMember(e, "Value") : dictionaryEntry.Value).Where((object d) =>
		{
			if (d != null)
			{
				object obj = InvokeNoArg(d, "get_IsConstructedDeck");
				if (obj is bool && (bool)obj)
				{
					return ReadMemberAsLong(d, "ID", 0L) > 0;
				}
			}
			return false;
		}).ToArray();
	}

	private static string StudioDeckSignature(object shareable)
	{
		object contents = StudioCall(shareable, "get_DeckContents");
		return Convert.ToInt32(StudioCall(shareable, "get_FormatType")) + "|" + Cards("get_Cards", sideboard: false) + "|" + Cards("get_SideboardCards", sideboard: true);
		string Cards(string getter, bool sideboard)
		{
			return string.Join(",", from g in (from object c in (IEnumerable)StudioCall(contents, getter)
					group c by (sideboard ? (StudioCall(c, "get_LinkedCardDbId")?.ToString() + ":") : "") + StudioCall(StudioCall(c, "get_Def"), "get_Asset")).OrderBy((IGrouping<string, object> g) => g.Key, StringComparer.Ordinal)
				select g.Key + "x" + g.Sum((object c) => Convert.ToInt32(StudioCall(c, "get_Qty"))));
		}
	}

	private static object StudioParseDeck(string code)
	{
		if (string.IsNullOrWhiteSpace(code) || code.Length > 4096)
		{
			throw new ArgumentException("Invalid deck code.");
		}
		return StudioCall(FindLoadedType("ShareableDeck"), "Deserialize", code) ?? throw new ArgumentException("The game rejected the deck code.");
	}

	private BridgeResponse StudioDecks()
	{
		try
		{
			object manager = StudioDeckManager();
			return BridgeResponse.Success(new
			{
				ready = true,
				importPending = _studioImportPending,
				importError = _studioImportError,
				importSignature = _studioImportSignature,
				decks = StudioDeckObjects(manager).Select((object d) =>
				{
					object obj = StudioCall(d, "GetShareableDeck");
					ConstructedDeckAvailability constructedDeckAvailability = ReadConstructedDeckAvailability(d, InvokeNoArg(d, "get_FormatType"));
					return new
					{
						deckId = ReadMemberAsLong(d, "ID", 0L),
						name = StudioCall(d, "get_Name"),
						code = StudioCall(obj, "Serialize", false),
						signature = StudioDeckSignature(obj),
						isPlayable = constructedDeckAvailability.IsPlayable,
						cardCount = constructedDeckAvailability.CardCount,
						saving = StudioCall(d, "IsSavingChanges"),
						unavailableReason = constructedDeckAvailability.Reason
					};
				}).ToArray()
			});
		}
		catch (StudioDeckNotReadyException ex)
		{
			return ex.ToResponse();
		}
		catch (Exception ex2)
		{
			return BridgeResponse.Failure(FlattenInvocationException(ex2));
		}
	}

	private BridgeResponse ValidateStudioDeckCode(BridgeRequest request)
	{
		try
		{
			StudioDeckCreationCompatibility.Resolve(StudioDeckManager().GetType());
			return BridgeResponse.Success(new
			{
				signature = StudioDeckSignature(StudioParseDeck(StudioString(request.ArgumentsJson, "code")))
			});
		}
		catch (StudioDeckNotReadyException ex)
		{
			return ex.ToResponse();
		}
		catch (Exception ex2)
		{
			return BridgeResponse.Failure(FlattenInvocationException(ex2));
		}
	}

	private BridgeResponse DeleteStudioDeck(BridgeRequest request)
	{
		try
		{
			object obj = StudioDeckManager();
			if (!_studioImportPending)
			{
				object obj2 = StudioCall(obj, "IsInEditMode");
				if (!(obj2 is bool) || !(bool)obj2)
				{
					long id = GetLong(request.ArgumentsJson, "deckId", 0L);
					object obj3 = StudioDeckObjects(obj).SingleOrDefault((object d) => ReadMemberAsLong(d, "ID", 0L) == id);
					if (obj3 == null)
					{
						return BridgeResponse.Success(new
						{
							deleted = true,
							deckId = id
						});
					}
					if (StudioDeckSignature(StudioCall(obj3, "GetShareableDeck")) != StudioString(request.ArgumentsJson, "expectedSignature") || (string)StudioCall(obj3, "get_Name") != StudioString(request.ArgumentsJson, "expectedName"))
					{
						throw new InvalidOperationException("Deck changed since the deletion plan was saved.");
					}
					StudioCall(InvokeStaticNoArg("Network", "Get"), "DeleteDeck", id, StudioCall(obj3, "get_Type"));
					return BridgeResponse.Success(new
					{
						requestSubmitted = true,
						deckId = id,
						method = "Network.DeleteDeck"
					});
				}
			}
			throw new InvalidOperationException("A deck edit is already in progress.");
		}
		catch (StudioDeckNotReadyException ex)
		{
			return ex.ToResponse();
		}
		catch (Exception ex2)
		{
			return BridgeResponse.Failure(FlattenInvocationException(ex2));
		}
	}

	private BridgeResponse ImportStudioDeck(BridgeRequest request)
	{
		try
		{
			object obj = StudioDeckManager();
			string code = StudioString(request.ArgumentsJson, "code");
			object obj2 = StudioParseDeck(code);
			string signature = StudioDeckSignature(obj2);
			object[] array = StudioDeckObjects(obj);
			object obj3 = array.FirstOrDefault((object d) => StudioDeckSignature(StudioCall(d, "GetShareableDeck")) == signature);
			bool flag = GetBool(request.ArgumentsJson, "forceNew", defaultValue: false);
			if (obj3 != null && !flag)
			{
				return BridgeResponse.Success(new
				{
					existing = true,
					deckId = ReadMemberAsLong(obj3, "ID", 0L)
				});
			}
			if (!_studioImportPending)
			{
				object manager = StudioCall(obj, "IsInEditMode");
				if (!(manager is bool) || !(bool)manager)
				{
					string name = StudioString(request.ArgumentsJson, "name");
					if (string.IsNullOrWhiteSpace(name) || name.Length > 24)
					{
						throw new ArgumentException("Invalid deck name.");
					}
					if (flag)
					{
						if (PrepareUserDeckImport(code, out manager, out var _, out var _).Length != 0)
						{
							throw new InvalidOperationException("卡牌尚未补齐，未创建卡组。");
						}
						if (array.Any((object d) => string.Equals((string)StudioCall(d, "get_Name"), name, StringComparison.OrdinalIgnoreCase)))
						{
							throw new InvalidOperationException("卡组名称已存在，请重试生成唯一名称。");
						}
						object obj4 = Activator.CreateInstance(FindLoadedType("CollectionDeck"));
						StudioCall(obj4, "FillFromShareableDeck", obj2);
						ReconcileUserDeckImportOwnership(obj4, obj2);
					}
					long resumeId = GetLong(request.ArgumentsJson, "resumeDeckId", 0L);
					if (resumeId > 0 && !array.Any((object d) => ReadMemberAsLong(d, "ID", 0L) == resumeId && (string)StudioCall(d, "get_Name") == name))
					{
						throw new InvalidOperationException("The interrupted import deck no longer matches.");
					}
					if (resumeId == 0L && array.Length >= 27)
					{
						throw new InvalidOperationException("No free constructed deck slot.");
					}
					_studioImportPending = true;
					_studioImportError = "";
					_studioImportSignature = signature;
					try
					{
						if (resumeId == 0L)
						{
							object hero = StudioCall(FindLoadedType("GameUtils"), "TranslateDbIdToCardId", StudioCall(obj2, "get_HeroCardDbId"), false);
							Type type = obj.GetType().Assembly.GetType("Options", throwOnError: true);
							object obj5 = StudioCall(type, "GetFormatType");
							try
							{
								StudioCall(type, "SetFormatType", StudioCall(obj2, "get_FormatType"));
								MethodInfo methodInfo = StudioDeckCreationCompatibility.Resolve(obj.GetType());
								methodInfo.Invoke(obj, StudioDeckCreationCompatibility.Arguments(methodInfo, name, hero, code));
							}
							finally
							{
								StudioCall(type, "SetFormatType", obj5);
							}
						}
						StartCoroutine(FinishStudioDeckImport(name, obj2, array.Select((object d) => ReadMemberAsLong(d, "ID", 0L)).ToArray(), resumeId, flag));
					}
					catch
					{
						_studioImportPending = false;
						throw;
					}
					return BridgeResponse.Success(new
					{
						requestSubmitted = true,
						method = "CollectionManager.SendCreateDeck + CollectionDeck.FillFromShareableDeck/SendChanges"
					});
				}
			}
			throw new InvalidOperationException("A deck import or edit is already in progress.");
		}
		catch (StudioDeckNotReadyException ex)
		{
			return ex.ToResponse();
		}
		catch (Exception ex2)
		{
			return BridgeResponse.Failure(FlattenInvocationException(ex2));
		}
	}

	private IEnumerator FinishStudioDeckImport(string name, object shareable, long[] previousIds, long resumeId, bool reconcileOwnership)
	{
		float deadline = Time.realtimeSinceStartup + 45f;
		bool submitted = false;
		long id = resumeId;
		try
		{
			while (Time.realtimeSinceStartup < deadline)
			{
				try
				{
					object obj = StudioDeckManager();
					object obj2 = StudioDeckObjects(obj).SingleOrDefault((object d) => (id <= 0) ? (!Enumerable.Contains(previousIds, ReadMemberAsLong(d, "ID", 0L)) && (string)StudioCall(d, "get_Name") == name) : (ReadMemberAsLong(d, "ID", 0L) == id));
					if (obj2 != null)
					{
						id = ReadMemberAsLong(obj2, "ID", 0L);
						if (!submitted)
						{
							object obj3 = StudioCall(obj, "IsInEditMode");
							if (obj3 is bool && (bool)obj3)
							{
								throw new InvalidOperationException("Another editor opened during import.");
							}
							object obj4 = CreateNewcomerEditableDeckClone(obj, obj2);
							try
							{
								StudioCall(obj4, "FillFromShareableDeck", shareable);
								if (reconcileOwnership)
								{
									ReconcileUserDeckImportOwnership(obj4, shareable);
								}
								if (StudioDeckSignature(StudioCall(obj4, "GetShareableDeck")) != _studioImportSignature)
								{
									throw new InvalidOperationException("The native import could not reproduce the requested card list.");
								}
								StudioCall(obj4, "SetShareableDeckCreatedFrom", shareable);
								StudioCall(obj, "RegisterDecksToRequestContentsAfterDeckSetDataResponse", new List<long> { id });
								if (!TrySendNewcomerDeckChanges(obj4, out var _, out var error))
								{
									throw new InvalidOperationException(error);
								}
								submitted = true;
							}
							finally
							{
								StudioCall(obj, "DoneEditing");
							}
						}
						else
						{
							object obj3 = StudioCall(obj2, "IsSavingChanges");
							if (obj3 is bool && !(bool)obj3 && StudioDeckSignature(StudioCall(obj2, "GetShareableDeck")) == _studioImportSignature)
							{
								yield break;
							}
						}
					}
				}
				catch (StudioDeckNotReadyException)
				{
				}
				catch (Exception ex2)
				{
					_studioImportError = FlattenInvocationException(ex2);
					yield break;
				}
				yield return new WaitForSecondsRealtime(0.5f);
			}
			_studioImportError = $"Timed out waiting for the server to confirm the imported deck (id={id}, submitted={submitted}).";
		}
		finally
		{
			_studioImportPending = false;
		}
	}

	private RewardPopupDismissResult DismissTavernBrawlRewardChestCore()
	{
		RewardPopupDismissResult rewardPopupDismissResult = new RewardPopupDismissResult
		{
			Kind = "TavernBrawlRewardChest"
		};
		if (IsActiveGameInProgress())
		{
			return rewardPopupDismissResult;
		}
		GameObject gameObject = GameObject.Find("/PopupDisplayManagerBones(Clone)/RewardChestBone_Box");
		ChestRewardDisplay chestRewardDisplay = ((gameObject == null) ? null : gameObject.GetComponentsInChildren<ChestRewardDisplay>().FirstOrDefault((ChestRewardDisplay candidate) =>
		{
			if (IsComponentActive(candidate))
			{
				GameObject gameObject2 = ReadGameObjectMember(candidate, "m_bannerObject");
				if ((object)gameObject2 != null && gameObject2.activeInHierarchy)
				{
					return string.Equals(gameObject2.name, "RewardBanner_HeroicBrawl", StringComparison.Ordinal);
				}
			}
			return false;
		}));
		if (chestRewardDisplay == null)
		{
			return rewardPopupDismissResult;
		}
		rewardPopupDismissResult.Visible = true;
		rewardPopupDismissResult.Target = Describe(chestRewardDisplay.gameObject, includeComponents: false);
		PegUIElement pegUIElement = ReadMember(chestRewardDisplay, "m_rewardChest") as PegUIElement;
		if (!IsComponentActive(pegUIElement) || !pegUIElement.IsEnabled() || !pegUIElement.HasEventListener(UIEventType.RELEASE))
		{
			rewardPopupDismissResult.Error = "Waiting for the brawl reward chest animation or reward packages.";
			return rewardPopupDismissResult;
		}
		pegUIElement.TriggerPress();
		pegUIElement.TriggerRelease();
		rewardPopupDismissResult.Dismissed = true;
		rewardPopupDismissResult.Method = "PegUIElement.TriggerPress+TriggerRelease()";
		return rewardPopupDismissResult;
	}

	private void Awake()
	{
		if (ProcessDiagnosticLoggingPolicy.IsEnabledFromEnvironment())
		{
			_processLogListener = HsAutoProcessLogListener.TryCreate(Logger);
			if (_processLogListener != null)
			{
				BepInEx.Logging.Logger.Listeners.Add(_processLogListener);
				_processLogListener.WriteStartup("HsAuto Unity Bridge 0.9.75 process diagnostics initialized. path=" + _processLogListener.Path);
			}
		}
		string accountId = (Environment.GetEnvironmentVariable("HSAUTO_ACCOUNT_ID") ?? "").Trim();
		_pipeName = (Environment.GetEnvironmentVariable("HSAUTO_PIPE_NAME") ?? "").Trim();
		if (string.IsNullOrWhiteSpace(_pipeName))
		{
			_pipeName = "HsAuto.UnityBridge";
		}
		MonoAssemblyNameCompatibility.Initialize(Logger);
		HearthstoneTrafficCapture.Initialize(Logger, accountId);
		OpponentEmoteReply.Initialize(Logger);
		MatchExperienceCapture.Initialize(Logger);
		ProcessScopedUserUiExecution.InitializeFromEnvironment(Logger);
		try
		{
			_humanizedVisuals = new ProcessHumanizedVisuals();
			_humanizedVisuals.Configure(!ProcessScopedUserUiExecution.Enabled, automation: false);
		}
		catch (Exception ex)
		{
			Logger.LogWarning("Native visual preview unavailable: " + ex.GetBaseException().Message);
		}
		AttackInputMethodCorrection.InitializeFromEnvironment(Logger);
		try
		{
			HearthstoneWindowResizePatchInstaller.InitializeFromEnvironment(Logger);
		}
		catch (Exception arg)
		{
			Logger.LogWarning($"Optional window patch initialization failed; continuing bridge startup: {arg}");
		}
		try
		{
			NativeLoginStatus.Observe(Logger, accountId);
			InstallLoginLegalChallengeHook();
		}
		catch (Exception arg2)
		{
			Logger.LogError($"Native login status observation failed: {arg2}");
		}
		_running = true;
		_serverThread = new Thread(ServerLoop)
		{
			IsBackground = true,
			Name = "HsAuto.UnityBridge.PipeServer"
		};
		_serverThread.Start();
		_processLogListener?.WriteStartup("UnityBridge pipe server started. pipe=" + _pipeName);
		Logger.LogInfo("HsAuto Unity Bridge started. Pipe=" + _pipeName);
	}

	private void Start()
	{
		if (_running)
		{
			HearthstoneWindowResizePatchInstaller.TryApplyMinimumResolution();
		}
	}

	private void OnDestroy()
	{
		_running = false;
		_humanizedVisuals?.Dispose();
		_visualPendingCall?.Complete(BridgeResponse.Failure("Bridge stopped during visual preview."));
		HearthstoneTrafficCapture.Shutdown();
		OpponentEmoteReply.Shutdown();
		MatchExperienceCapture.Shutdown();
		AttackInputMethodCorrection.Shutdown();
		if (_runtimeAccelerationTouched)
		{
			try
			{
				DisableRuntimeAccelerationPatches();
			}
			catch (Exception arg)
			{
				Logger.LogWarning($"Unable to remove optional Battlegrounds acceleration patches: {arg}");
			}
		}
		try
		{
			HearthstoneWindowResizePatchInstaller.Unpatch();
		}
		catch (Exception arg2)
		{
			Logger.LogWarning($"Minimum Hearthstone window unpatch failed: {arg2}");
		}
		if (_processLogListener == null)
		{
			return;
		}
		try
		{
			_processLogListener.WriteStartup("UnityBridge shutdown completed.");
			BepInEx.Logging.Logger.Listeners.Remove(_processLogListener);
			_processLogListener.Dispose();
		}
		catch
		{
		}
		finally
		{
			_processLogListener = null;
		}
	}

	private static readonly LoginLegalChallengeGate LoginLegalGate = new LoginLegalChallengeGate();
	private static Component _loginLegalPopup;
	private static MethodInfo _continueLogin;

	private void InstallLoginLegalChallengeHook()
	{
		Type type = AccessTools.TypeByName("LegalChallengeUIController");
		MethodInfo show = type == null ? null : AccessTools.Method(type, "ShowLegalChallengePopup");
		_continueLogin = type == null ? null : AccessTools.DeclaredMethod(type, "OnUserPressedContinueButton", Type.EmptyTypes);
		if (show == null || _continueLogin == null)
		{
			Logger.LogWarning("Login legal challenge unavailable. Please continue manually.");
			return;
		}
		new Harmony("local.hsauto.loginlegalchallenge").Patch(show, postfix: new HarmonyMethod(typeof(UnityBridgePlugin), nameof(LoginLegalChallengeShown)));
	}

	private static void LoginLegalChallengeShown(object __instance)
	{
		if (__instance is Component popup && popup.GetType().FullName == "LegalChallengeUIController" && !string.IsNullOrWhiteSpace(NativeLoginStatus.SessionAccountId))
		{
			_loginLegalPopup = popup;
			LoginLegalGate.Observe(popup.GetInstanceID());
		}
	}

	private BridgeResponse ContinueLoginLegalChallenge(BridgeRequest request)
	{
		int id = GetInt(request.ArgumentsJson, "expectedPopupId", 0);
		Component popup = _loginLegalPopup;
		bool ready = popup != null && popup.GetInstanceID() == id && popup.gameObject.activeInHierarchy
			&& !NativeLoginStatus.GameUpdateRequired && !NativeLoginStatus.DuplicateLoginDetected
			&& ReadMember(popup, "m_shown") is true && ReadMember(popup, "m_showAnimState")?.ToString() == "FINISHED"
			&& ReadMember(popup, "m_onUserAccept") is Delegate
			&& ReadMember(popup, "m_customButton") is Component button && button != null
			&& button.gameObject.activeInHierarchy && button.name == "ContinueButton";
		if (!LoginLegalGate.TryContinue(id, GetString(request.ArgumentsJson, "expectedAccountId"), NativeLoginStatus.SessionAccountId,
			GetInt(request.ArgumentsJson, "expectedProcessId", 0), _gameProcessId, NativeLoginStatus.State,
			SceneMgr.Get()?.GetMode().ToString(), IsActiveGameInProgress(), ready))
			return BridgeResponse.Success(new { continued = false, deferred = true });
		_continueLogin.Invoke(popup, null);
		return BridgeResponse.Success(new { continued = true, popupId = id });
	}

	private void Update()
	{
		if (!_running)
		{
			return;
		}
		if (NativeLoginOwnsScreen())
		{
			if (_humanizedVisuals?.ActionActive == true)
			{
				_humanizedVisuals.Cancel();
			}
			_visualPendingCall?.Complete(BridgeResponse.Failure("Waiting for native game login."));
			_visualPendingCall = null;
			while (_mainThreadCalls.TryDequeue(out MainThreadCall pending))
			{
				if (!pending.IsExpired && string.Equals(pending.Request.Command, "continueLoginLegalChallenge", StringComparison.OrdinalIgnoreCase))
					CompleteMainThreadCall(pending);
				else
					pending.Complete(BridgeResponse.Failure("Waiting for native game login."));
			}
			return;
		}
		OpponentEmoteReply.Tick();
		_humanizedVisuals?.Tick();
		if (_visualPendingCall != null)
		{
			if (_visualPendingCall.IsExpired)
			{
				_humanizedVisuals?.Cancel();
			}
			ProcessHumanizedVisuals humanizedVisuals = _humanizedVisuals;
			if (humanizedVisuals != null && humanizedVisuals.ActionActive)
			{
				return;
			}
			MainThreadCall visualPendingCall = _visualPendingCall;
			_visualPendingCall = null;
			if (!visualPendingCall.IsExpired)
			{
				ProcessHumanizedVisuals humanizedVisuals2 = _humanizedVisuals;
				if (humanizedVisuals2 != null && humanizedVisuals2.ActionContextValid)
				{
					CompleteMainThreadCall(visualPendingCall, finishVisual: true);
					goto IL_00b7;
				}
			}
			visualPendingCall.Complete(BridgeResponse.Failure("Visual preview cancelled (" + _humanizedVisuals?.CancellationReason + "); read fresh state."));
		}
		goto IL_00b7;
		IL_00b7:
		MainThreadCall result;
		while (_mainThreadCalls.TryDequeue(out result))
		{
			try
			{
				if (NativeLoginOwnsScreen())
				{
					result.Complete(BridgeResponse.Failure("Waiting for native game login."));
					continue;
				}
				if (TryDeferVisualCall(result))
				{
					_visualPendingCall = result;
					break;
				}
				CompleteMainThreadCall(result);
			}
			catch (Exception ex)
			{
				_humanizedVisuals?.Cancel();
				result.Fail(ex);
			}
		}
	}

	private void LateUpdate()
	{
		if (_running)
		{
			_humanizedVisuals?.LateTick();
		}
	}

	private void OnGUI()
	{
		if (_running && !NativeLoginOwnsScreen())
		{
			_humanizedVisuals?.DrawCursor();
		}
	}

	private static bool NativeLoginOwnsScreen()
	{
		SceneMgr scene = SceneMgr.Get();
		return scene == null || scene.GetMode() is SceneMgr.Mode.INVALID or SceneMgr.Mode.LOGIN || !Network.IsLoggedIn();
	}

	private void CompleteMainThreadCall(MainThreadCall call, bool finishVisual = false)
	{
		if (finishVisual && NativeLoginOwnsScreen())
		{
			_humanizedVisuals?.Cancel();
			call.Complete(BridgeResponse.Failure("Waiting for native game login."));
			return;
		}
		bool flag = !finishVisual;
		if (flag)
		{
			bool flag2 = IsUserActivityCommand(call.Request.Command);
			if (!flag2)
			{
				string text = call.Request.Command?.ToLowerInvariant();
				bool flag3 = ((text == "constructedoptionaction" || text == "constructedtargetedaction") ? true : false);
				flag2 = flag3;
			}
			flag = flag2;
		}
		if (flag)
		{
			_humanizedVisuals?.ResetActionSequences();
		}
		try
		{
			BridgeResponse bridgeResponse = HandleOnMainThread(call.Request);
			if (finishVisual)
			{
				_humanizedVisuals?.AfterSubmission(bridgeResponse.Ok && ReadMemberAsBool(bridgeResponse.Data, "accepted", defaultValue: true));
			}
			if (bridgeResponse.Ok && IsUserActivityCommand(call.Request.Command))
			{
				MarkAutomatedUserActivity();
			}
			call.Complete(bridgeResponse);
		}
		catch (Exception ex)
		{
			if (finishVisual)
			{
				_humanizedVisuals?.Cancel();
			}
			call.Fail(ex);
		}
	}

	private bool TryDeferVisualCall(MainThreadCall call)
	{
		if (_humanizedVisuals == null || !_humanizedVisuals.Enabled || call.IsExpired)
		{
			return false;
		}
		BridgeRequest request = call.Request;
		string text = request.Command?.ToLowerInvariant();
		bool flag;
		switch (text)
		{
		case "constructedoptionaction":
		case "constructedtargetedaction":
		case "selectfriendlychoice":
		case "networkresponse":
			flag = true;
			break;
		default:
			flag = false;
			break;
		}
		if (!flag)
		{
			return false;
		}
		GameState gameState = GameState.Get();
		if (gameState == null)
		{
			return false;
		}
		if (text == "selectfriendlychoice")
		{
			return _humanizedVisuals.TryPreview(null, null, 0, discover: true, attack: false, GetInt(request.ArgumentsJson, "optionIndex", -1));
		}
		int num = GetInt(request.ArgumentsJson, "sourceEntityId", 0);
		if (text == "networkresponse")
		{
			num = GetInt(ExtractObject(request.ArgumentsJson, "selector"), "entityId", 0);
		}
		if (text == "constructedoptionaction")
		{
			List<Network.Options.Option> list = gameState.GetOptionsPacket()?.List;
			int num2 = GetInt(request.ArgumentsJson, "optionIndex", -1);
			if (list == null || num2 < 0 || num2 >= list.Count)
			{
				return false;
			}
			Network.Options.Option.SubOption subOption = list[num2]?.Main;
			if (subOption == null || subOption.ID != num)
			{
				return false;
			}
			if (HumanizedVisualActionPolicy.RequiresDirectHandSubmission(subOption.PowerKeyword.ToString()))
			{
				_humanizedVisuals.SkipDirectHandPower();
				return false;
			}
		}
		int num3 = GetInt(request.ArgumentsJson, "targetEntityId", 0);
		Card source = ((num <= 0) ? null : gameState.GetEntity(num)?.GetCard());
		Card card = ((num3 <= 0) ? null : gameState.GetEntity(num3)?.GetCard());
		if (num3 > 0 && card == null)
		{
			return false;
		}
		bool attack = string.Equals(GetString(request.ArgumentsJson, "semanticAction"), "Attack", StringComparison.OrdinalIgnoreCase);
		return _humanizedVisuals.TryPreview(source, card, GetInt(request.ArgumentsJson, "boardPosition", 0), discover: false, attack);
	}

	private void ServerLoop()
	{
		while (_running)
		{
			try
			{
				using NamedPipeServerStream namedPipeServerStream = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.None);
				namedPipeServerStream.WaitForConnection();
				using StreamReader streamReader = new StreamReader(namedPipeServerStream);
				using StreamWriter streamWriter = new StreamWriter(namedPipeServerStream)
				{
					AutoFlush = true
				};
				string text = streamReader.ReadLine();
				if (string.IsNullOrWhiteSpace(text))
				{
					continue;
				}
				BridgeResponse bridgeResponse;
				try
				{
					BridgeRequest bridgeRequest = BridgeRequest.Parse(text);
					if (ValidateBridgeRequest(bridgeRequest, out var error))
					{
						if (bridgeRequest.Command == "matchExperience")
						{
							bridgeResponse = ReadMatchExperience(bridgeRequest);
						}
						else
						{
							bridgeResponse = ((bridgeRequest.Command == "matchFile") ? ProcessMatchFile(bridgeRequest) : Dispatch(bridgeRequest));
						}
					}
					else
					{
						bridgeResponse = BridgeResponse.Failure("Bridge request authorization failed (" + error + ").");
					}
					bool flag = bridgeResponse.Ok;
					if (flag)
					{
						bool flag2;
						switch (bridgeRequest.Command)
						{
						case "dismissRewardPopup":
						case "dismissNavigationPopup":
						case "mainMenuState":
						case "constructedDecks":
						case "constructedVisibleDeckCatalog":
						case "arenaAdvanceRewards":
						case "battlegroundsEndGameState":
							flag2 = true;
							break;
						default:
							flag2 = false;
							break;
						}
						flag = flag2;
					}
					if (flag)
					{
						bridgeResponse.Experience = MatchExperienceCapture.Latest;
					}
				}
				catch (Exception ex)
				{
					bridgeResponse = BridgeResponse.Failure(ex.ToString());
				}
				try
				{
					streamWriter.WriteLine(bridgeResponse.ToJson());
				}
				catch (IOException)
				{
				}
			}
			catch (ThreadAbortException)
			{
				if (_running)
				{
					Thread.ResetAbort();
					Thread.Sleep(500);
				}
			}
			catch (Exception arg)
			{
				Logger.LogWarning($"Pipe server error: {arg}");
				Thread.Sleep(500);
			}
		}
	}

	private static BridgeResponse ReadMatchExperience(BridgeRequest request)
	{
		BridgeResponse bridgeResponse = BridgeResponse.Success(new { });
		bridgeResponse.Experience = MatchExperienceCapture.ReadAfter(GetLong(request.ArgumentsJson, "since", long.MaxValue));
		return bridgeResponse;
	}

	private BridgeResponse ProcessMatchFile(BridgeRequest outer)
	{
		long num = GetLong(outer.ArgumentsJson, "expires", 0L);
		if (GetLong(outer.ArgumentsJson, "pid", 0L) != _gameProcessId || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= num)
		{
			return BridgeResponse.Failure("Expired or replaced game session.");
		}
		if (_matchFileDirectory == null)
		{
			_matchFileDirectory = MatchFileChannel.DirectoryPath(_pipeName, _gameProcessId);
		}
		string text = MatchFileChannel.RequestPath(_matchFileDirectory, GetString(outer.ArgumentsJson, "id"));
		FileShare share = FileShare.ReadWrite | FileShare.Delete;
		using FileStream fileStream = new FileStream(text, FileMode.Open, FileAccess.Read, share);
		if (fileStream.Length > 1048576)
		{
			return BridgeResponse.Failure("Match request too large.");
		}
		using BinaryReader binaryReader = new BinaryReader(fileStream);
		byte[] array = binaryReader.ReadBytes((int)fileStream.Length);
		if (MatchFileChannel.Digest(array) != GetString(outer.ArgumentsJson, "hash"))
		{
			return BridgeResponse.Failure("Match request digest mismatch.");
		}
		BridgeRequest bridgeRequest = BridgeRequest.Parse(Encoding.UTF8.GetString(array));
		if (!MatchFileChannel.Supports(bridgeRequest.Command))
		{
			return BridgeResponse.Failure("Unsupported match command.");
		}
		using FileStream fileStream2 = new FileStream(text + ".result", FileMode.Open, FileAccess.Write, share);
		if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= num)
		{
			return BridgeResponse.Failure("Match request expired before dispatch.");
		}
		BridgeResponse bridgeResponse = Dispatch(bridgeRequest);
		byte[] bytes = Encoding.UTF8.GetBytes(bridgeResponse.ToJson());
		fileStream2.Write(bytes, 0, bytes.Length);
		if (bridgeResponse.Ok)
		{
			if (MatchFileChannel.IsState(bridgeRequest.Command))
			{
				Interlocked.Increment(ref _matchFileSnapshots);
			}
			else
			{
				Interlocked.Increment(ref _matchFileActions);
			}
		}
		return BridgeResponse.Success(new
		{
			hash = MatchFileChannel.Digest(bytes)
		});
	}

	private BridgeResponse Dispatch(BridgeRequest request)
	{
		if (string.Equals(request.Command, "ping", StringComparison.OrdinalIgnoreCase))
		{
			return BridgeResponse.Success(new
			{
				plugin = "HsAuto.UnityBridge",
				version = "0.9.75",
				matchFileSnapshots = Interlocked.Read(ref _matchFileSnapshots),
				matchFileActions = Interlocked.Read(ref _matchFileActions),
				tokenCaptureState = "disabled",
				nativeLoginState = NativeLoginStatus.State,
				loginLegalPopupId = LoginLegalGate.PendingId,
				gameUpdateRequired = NativeLoginStatus.GameUpdateRequired,
				duplicateLoginDetected = NativeLoginStatus.DuplicateLoginDetected,
				gameAccountRestrictionErrorCode = NativeLoginStatus.GameAccountRestrictionErrorCode,
				gameAccountRestrictionErrorName = NativeLoginStatus.GameAccountRestrictionErrorName,
				gameAccountRestrictionContext = NativeLoginStatus.GameAccountRestrictionContext,
				pipeName = _pipeName,
				processId = _gameProcessId,
				monoAssemblyNameCompatibility = MonoAssemblyNameCompatibility.Enabled,
				minimumWindowEnabled = HearthstoneWindowResizePatchInstaller.Enabled,
				minimumWindowPatched = HearthstoneWindowResizePatchInstaller.IsPatched,
				minimumWindowResolutionRequested = HearthstoneWindowResizePatchInstaller.ResolutionRequested,
				minimumWindowTargetWidth = 144,
				minimumWindowTargetHeight = 108,
				minimumWindowError = HearthstoneWindowResizePatchInstaller.LastError,
				trafficCapture = HearthstoneTrafficCapture.BuildStatus(),
				emoteReply = OpponentEmoteReply.Status(),
				userUiExecution = ProcessScopedUserUiExecution.BuildStatus(),
				humanizedVisuals = _humanizedVisuals?.BuildStatus(),
				attackInputCorrection = AttackInputMethodCorrection.BuildStatus(),
				time = DateTimeOffset.Now.ToString("O")
			});
		}
		if (NativeLoginStatus.DuplicateLoginDetected)
		{
			if (!string.Equals(request.Command, "reconnectState", StringComparison.OrdinalIgnoreCase))
			{
				return BridgeResponse.Failure("HSAUTO_DUPLICATE_LOGIN");
			}
			return BridgeResponse.Success(BuildReconnectState());
		}
		MainThreadCall mainThreadCall = new MainThreadCall(request);
		_mainThreadCalls.Enqueue(mainThreadCall);
		BridgeResponse result = mainThreadCall.Wait();
		if (!NativeLoginStatus.DuplicateLoginDetected)
		{
			return result;
		}
		return BridgeResponse.Failure("HSAUTO_DUPLICATE_LOGIN");
	}

	private bool ValidateBridgeRequest(BridgeRequest request, out string error)
	{
		error = "";
		BridgeRequestAuthentication authentication = request.Authentication;
		if (authentication == null)
		{
			error = "missing";
			return false;
		}
		long num = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
		if (authentication.TimestampUnixMilliseconds <= 0 || authentication.TimestampUnixMilliseconds < num - (long)TimeSpan.FromSeconds(30.0).TotalMilliseconds || authentication.TimestampUnixMilliseconds > num + (long)TimeSpan.FromSeconds(30.0).TotalMilliseconds)
		{
			error = "timestamp";
			return false;
		}
		if (string.IsNullOrWhiteSpace(authentication.Nonce))
		{
			error = "nonce";
			return false;
		}
		if (authentication.Nonce.Length > 128 || !_acceptedRequestNonces.TryAdd(authentication.Nonce, authentication.TimestampUnixMilliseconds))
		{
			error = "replay";
			return false;
		}
		if (_acceptedRequestNonces.Count > 2048)
		{
			long num2 = num - (long)TimeSpan.FromMinutes(2.0).TotalMilliseconds;
			foreach (KeyValuePair<string, long> acceptedRequestNonce in _acceptedRequestNonces)
			{
				if (acceptedRequestNonce.Value < num2)
				{
					_acceptedRequestNonces.TryRemove(acceptedRequestNonce.Key, out var _);
				}
			}
		}
		return true;
	}

	private BridgeResponse HandleOnMainThread(BridgeRequest request)
	{
		OpponentEmoteReply.AuthorizedActivity();
		if (string.Equals(request.Command, "trafficCaptureConfigure", StringComparison.OrdinalIgnoreCase))
		{
			bool flag3 = GetBool(request.ArgumentsJson, "enabled", defaultValue: false);
			string pipeName = GetString(request.ArgumentsJson, "pipeName") ?? "";
			bool automationActive = GetBool(request.ArgumentsJson, "automationActive", defaultValue: false);
			string automationSessionId = GetString(request.ArgumentsJson, "automationSessionId") ?? "";
			bool flag4 = GetBool(request.ArgumentsJson, "humanizedVisualsEnabled", _humanizedVisuals?.Enabled ?? false);
			bool flag5 = GetBool(request.ArgumentsJson, "userUiExecutionEnabled", ProcessScopedUserUiExecution.Enabled);
			ProcessScopedUserUiExecution.Configure(enabled: false);
			AttackInputMethodCorrection.Configure(GetBool(request.ArgumentsJson, "attackInputCorrectionAutomationActive", AttackInputMethodCorrection.AutomationActive));
			OpponentEmoteReply.Configure(GetBool(request.ArgumentsJson, "attackInputCorrectionAutomationActive", defaultValue: false) && GetBool(request.ArgumentsJson, "opponentEmoteReplyEnabled", defaultValue: true), GetString(request.ArgumentsJson, "opponentEmoteReplyType") ?? "THANKS", GetFloat(request.ArgumentsJson, "opponentEmoteReplyMinSeconds", 1.1f), GetFloat(request.ArgumentsJson, "opponentEmoteReplyMaxSeconds", 2.6f));
			_humanizedVisuals?.Configure(flag4, GetBool(request.ArgumentsJson, "attackInputCorrectionAutomationActive", defaultValue: false));
			ProcessScopedUserUiExecution.Configure(!flag4 & flag5);
			if (!HearthstoneTrafficCapture.Configure(flag3, pipeName, automationActive, automationSessionId, out var error))
			{
				return BridgeResponse.Failure(error, HearthstoneTrafficCapture.BuildStatus());
			}
			return BridgeResponse.Success(HearthstoneTrafficCapture.BuildStatus());
		}
		switch ((request.Command ?? "").Trim().ToLowerInvariant())
		{
		case "matchlogsession":
			return BridgeResponse.Success(new
			{
				processId = _gameProcessId,
				directory = LogSystem.Get()?.Configuration?.SessionConfig?.LogSessionDirectory
			});
		case "snapshot":
			return BridgeResponse.Success(BuildSnapshot(request));
		case "regiondiagnostics":
			return BridgeResponse.Success(BuildRegionDiagnostics());
		case "returningplayerstate":
			return BridgeResponse.Success(ReadReturningPlayerState());
		case "advancereturningplayerstartup":
			return AdvanceReturningPlayerStartup(request);
		case "find":
			return BridgeResponse.Success(FindObjects(request));
		case "arenastate":
			return BridgeResponse.Success(BuildArenaState(request));
		case "arenaopen":
			return ArenaOpen(request);
		case "arenaswitchmode":
			return ArenaSwitchMode(request);
		case "arenadismissrewardlistpopup":
			return ArenaDismissRewardListPopup();
		case "arenaclickplay":
			return ArenaClickPlay(request);
		case "arenaretire":
			return ArenaRetire(request);
		case "arenareturntolanding":
			return ArenaReturnToLanding();
		case "arenapurchasetickets":
			return ArenaPurchaseTickets(request);
		case "arenadraftstate":
			return BridgeResponse.Success(BuildArenaDraftState());
		case "arenadeckcardgroup":
			return ArenaDeckCardGroup(request);
		case "arenadraftpick":
			return ArenaDraftPick(request);
		case "arenarecoverdraftstart":
			return ArenaRecoverDraftStart(request);
		case "arenarecoverdraftchoices":
			return ArenaRecoverDraftChoices();
		case "arenastartredraft":
			return ArenaStartRedraft();
		case "arenaredraftremove":
			return ArenaRedraftRemove(request);
		case "arenaredraftfinish":
			return ArenaRedraftFinish();
		case "arenaadvancerewards":
			return ArenaAdvanceRewards();
		case "matchmakingstate":
			return BridgeResponse.Success(BuildMatchmakingState());
		case "poweroperationstate":
			return BridgeResponse.Success(BuildPowerOperationState());
		case "reconnectstate":
			return BridgeResponse.Success(BuildReconnectState());
		case "attemptreconnect":
			return AttemptReconnect();
		case "cancelmatchmaking":
			return CancelMatchmaking(request);
		case "battlegroundsstatelite":
			return BridgeResponse.Success(BuildBattlegroundsStateLite(request));
		case "battlegroundspulse":
			return BridgeResponse.Success(BuildBattlegroundsStateLite(new BridgeRequest
			{
				Command = "battlegroundsStateLite",
				ArgumentsJson = "{\"maxCards\":0,\"mode\":\"Battlegrounds\",\"minimal\":true,\"pulse\":true}"
			}));
		case "battlegroundsrating":
			return BridgeResponse.Success(BuildBattlegroundsRating());
		case "battlegroundslobbymode":
			return BridgeResponse.Success(BuildBattlegroundsLobbyMode());
		case "battlegroundspartystate":
			return BridgeResponse.Success(BuildBattlegroundsPartyState());
		case "configurebattlegroundsparty":
			return ConfigureBattlegroundsParty(request);
		case "ensuresolobattlegroundslobby":
			return EnsureSoloBattlegroundsLobby();
		case "ensureduosbattlegroundslobby":
			return EnsureBattlegroundsLobbyMode(duos: true);
		case "passbattlegroundscard":
			return PassBattlegroundsCard(request);
		case "battlegroundsentitystate":
			return BridgeResponse.Success(BuildBattlegroundsEntityState(request));
		case "battlegroundsentitystates":
			return BridgeResponse.Success(BuildBattlegroundsEntityStates(request));
		case "configurebattlegroundsacceleration":
			return ConfigureBattlegroundsAcceleration(request);
		case "battlegroundsendgamestate":
			return BridgeResponse.Success(BuildBattlegroundsEndGameState());
		case "continuebattlegroundsendgame":
			return ContinueBattlegroundsEndGame(request);
		case "continueconstructedendgame":
			return ContinueConstructedEndGame();
		case "herochoicestate":
			return BridgeResponse.Success(BuildHeroChoiceState());
		case "pagediagnostics":
			return BridgeResponse.Success(BuildPageDiagnostics(request));
		case "constructedlobbystate":
			return BridgeResponse.Success(BuildConstructedLobbyState());
		case "rewardtrackstatus":
			return BridgeResponse.Success(BuildRewardTrackStatus(request));
		case "newcomertutorialstate":
			return BridgeResponse.Success(BuildNewcomerTutorialState());
		case "newcomerprerequisitestatus":
			return BridgeResponse.Success(BuildNewcomerPrerequisiteStatus());
		case "skipcompletedapprentice":
			return SkipCompletedApprentice(request);
		case "newcomerprerequisiteaction":
			return ExecuteNewcomerPrerequisiteAction(request);
		case "newcomerloanerdeckstatus":
			return BridgeResponse.Success(ToNewcomerLoanerDeckStatusPayload(ReadNewcomerLoanerDeckStatus()));
		case "newcomertavernguiderewardstatus":
			return BridgeResponse.Success(ReadNewcomerTavernGuideRewardStatus());
		case "claimnewcomertavernguiderewards":
			return ClaimNewcomerTavernGuideRewards(request);
		case "claimnewcomershamanloanerdeck":
			return ClaimNewcomerShamanLoanerDeck();
		case "claimloanerdeck":
			return ClaimLoanerDeck(GetInt(request.ArgumentsJson, "templateId", 0));
		case "refreshnewcomerquests":
			return RefreshNewcomerQuests();
		case "accountdetails":
			return BridgeResponse.Success(BuildAccountDetails(request));
		case "expansioncollection":
			return ReadExpansionCollection(request);
		case "openconfirmedpack":
		case "openablepacks":
			return HandleManualPacks(request);
		case "queststatus":
			return BridgeResponse.Success(BuildQuestStatus(includeTasks: true));
		case "questavailability":
			return BridgeResponse.Success(BuildQuestStatus(includeTasks: false));
		case "rerollquest":
			return RerollQuest(request);
		case "mainmenustate":
			return BridgeResponse.Success(ReadMainMenuReadiness(GetBool(request.ArgumentsJson, "finalReview", defaultValue: false)));
		case "dismissstartuppopup":
			return DismissStartupPopup(request);
		case "claimrewardtrackrewards":
			return ClaimRewardTrackRewards(request);
		case "drainprematchrewards":
			return DrainPreMatchRewards();
		case "claimachievements":
			return ClaimAchievements(request);
		case "claimdarkmoonrewards":
			return ClaimDarkmoonRewards(request);
		case "claimeventrewards":
			return ClaimEventRewards(request);
		case "continuejourney":
			return ContinueJourney(request);
		case "continueloginlegalchallenge":
			return ContinueLoginLegalChallenge(request);
		case "anniversaryrewardcleanup":
			return AnniversaryRewardCleanup(request);
		case "dismissnewcomertutorial":
			return DismissNewcomerTutorial();
		case "dismissnewcomerpopup":
			return DismissNewcomerPopup();
		case "returnnewcomertomainmenu":
			return ReturnNewcomerToMainMenu();
		case "returnaccountdetailstomainmenu":
			return ReturnAccountDetailsToMainMenu();
		case "dismissrewardpopup":
			if (GetBool(request.ArgumentsJson, "requireMainMenuReady", defaultValue: false) && !ReadMainMenuReadiness().ready)
			{
				return BridgeResponse.Success(new
				{
					deferred = true
				});
			}
			return DismissRewardPopup(request);
		case "dismissrewardscrollpopup":
			return DismissRewardScrollPopup();
		case "dismissnavigationpopup":
			if (GetBool(request.ArgumentsJson, "requireMainMenuReady", defaultValue: false) && !ReadMainMenuReadiness().ready)
			{
				return BridgeResponse.Success(new
				{
					deferred = true
				});
			}
			return DismissNavigationPopup(request);
		case "exitbattlegroundstutorial":
			return ExitBattlegroundsTutorial(request);
		case "dismissingamemessagemodal":
			if (GetBool(request.ArgumentsJson, "requireMainMenuReady", defaultValue: false) && !ReadMainMenuReadiness().ready)
			{
				return BridgeResponse.Success(new
				{
					deferred = true
				});
			}
			return DismissInGameMessageModal();
		case "clickobject":
			return ClickObject(request);
		case "projectobject":
			return ProjectObject(request);
		case "constructedopenformatpicker":
			return ConstructedOpenFormatPicker();
		case "constructedswitchformat":
			return ConstructedSwitchFormat(request);
		case "constructeddecks":
			return ConstructedDecks(request);
		case "constructedvisibledeckcatalog":
			return ConstructedDeckCatalog();
		case "studiodecks":
			return StudioDecks();
		case "userdeckimportplan":
			return UserDeckImportPlan(request);
		case "craftuserdeckimportcard":
			return CraftUserDeckImportCard(request);
		case "userdeckimportcardstate":
			return UserDeckImportCardState(request);
		case "validatestudiodeckcode":
			return ValidateStudioDeckCode(request);
		case "deletestudiodeck":
			return DeleteStudioDeck(request);
		case "importstudiodeck":
			return ImportStudioDeck(request);
		case "completeconstructeddeck":
			return CompleteConstructedDeck(request);
		case "constructeddeckcardgroup":
			return ConstructedDeckCardGroup(request);
		case "constructedselectdeck":
			return ConstructedSelectDeck(request);
		case "constructedendturn":
			return ConstructedEndTurn();
		case "constructedtargetedaction":
			return ConstructedTargetedAction(request);
		case "constructedoptionaction":
			return ConstructedOptionAction(request);
		case "constructedcancelinput":
			return ConstructedCancelInput();
		case "constructedconcede":
			return ConstructedConcede(request);
		case "choicecards":
			return ReadFriendlyChoiceCards();
		case "darkgiftchoicestatus":
			return ReadDarkGiftChoiceStatus();
		case "selectfriendlychoice":
			return SelectFriendlyChoice(request);
		case "cleanupfriendlychoicevisuals":
			return CleanupFriendlyChoiceVisuals();
		case "inspect":
			return InspectObject(request);
		case "invokemethod":
			return InvokeMethodOnObject(request);
		case "networkresponse":
			return InvokeNetworkResponse(request);
		case "selectmulligancard":
			return SelectMulliganCard(request);
		case "selectmulliganhero":
			return SelectMulliganHero(request);
		case "confirmmulliganhero":
			return ConfirmMulliganHero(request);
		case "confirmfriendlychoice":
			return ConfirmFriendlyChoice(requireMagicItemDiscover: false);
		case "confirmtrinketchoice":
			return ConfirmFriendlyChoice(requireMagicItemDiscover: true);
		case "droponhovertarget":
			return DropCardOnHoverTarget(request);
		case "buybattlegroundsminion":
			return BuyBattlegroundsMinion(request);
		case "sellbattlegroundsminion":
			return SellBattlegroundsMinion(request);
		case "playbattlegroundscardwithtarget":
			return PlayBattlegroundsCardWithTarget(request);
		case "battlegroundsoptionaction":
			return BattlegroundsOptionAction(request);
		case "battlegroundsreorder":
			return ReorderBattlegroundsBoard(request);
		case "battlegroundsendturn":
			return ConstructedEndTurn();
		case "battlegroundsconcede":
			return ConstructedConcede(request);
		case "dismissstartscreen":
			return DismissStartScreen(request);
		case "endturn":
			return BridgeResponse.Success(new
			{
				ignored = true,
				reason = "Battlegrounds ends turns automatically; wait for the next turn."
			});
		case "mana":
			return BridgeResponse.Success(ReadManaCrystals());
		default:
			return BridgeResponse.Failure("Unknown command: " + request.Command);
		}
	}

	private object BuildSnapshot(BridgeRequest request)
	{
		int val = GetInt(request.ArgumentsJson, "maxObjects", 800);
		bool includeComponents = GetBool(request.ArgumentsJson, "includeComponents", defaultValue: false);
		object[] array = (from gameObject in EnumerateObjects().Take(Math.Max(1, val))
			select Describe(gameObject, includeComponents)).ToArray();
		return new
		{
			scene = SceneManager.GetActiveScene().name,
			frame = Time.frameCount,
			objectCount = array.Length,
			objects = array
		};
	}

	private object FindObjects(BridgeRequest request)
	{
		Selector selector = Selector.From(ExtractObject(request.ArgumentsJson, "selector"));
		int val = GetInt(request.ArgumentsJson, "maxObjects", 100);
		bool includeComponents = GetBool(request.ArgumentsJson, "includeComponents", defaultValue: true);
		object[] array = (from gameObject in FindMatchingObjects(selector).Take(Math.Max(1, val))
			select Describe(gameObject, includeComponents)).ToArray();
		return new
		{
			count = array.Length,
			objects = array
		};
	}

	private object BuildBattlegroundsStateLite(BridgeRequest request)
	{
		Stopwatch stopwatch = Stopwatch.StartNew();
		int num = GetInt(request.ArgumentsJson, "maxCards", 2200);
		string a = GetString(request.ArgumentsJson, "mode");
		bool flag = string.Equals(a, "Battlegrounds", StringComparison.OrdinalIgnoreCase);
		bool flag2 = flag || string.Equals(a, "Constructed", StringComparison.OrdinalIgnoreCase);
		bool includeConstructedState = string.Equals(a, "Constructed", StringComparison.OrdinalIgnoreCase);
		_humanizedVisuals?.ObserveSnapshot(includeConstructedState);
		bool flag3 = includeConstructedState && GetBool(request.ArgumentsJson, "ai3Diagnostics", defaultValue: false);
		bool nativeTradeTags = includeConstructedState && GetBool(request.ArgumentsJson, "nativeTradeTags", defaultValue: false);
		bool flag4 = includeConstructedState && GetBool(request.ArgumentsJson, "currentConstructedEntitiesOnly", defaultValue: false);
		Dictionary<string, long> phaseTimes = (flag3 ? new Dictionary<string, long>() : null);
		long phaseStartedMs = 0L;
		bool flag5 = flag && GetBool(request.ArgumentsJson, "activeBattlegroundsOnly", defaultValue: false);
		List<object> list = new List<object>();
		List<string> list2 = new List<string>();
		HashSet<string> hashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		Component component = null;
		Component component2 = null;
		Component component3 = null;
		Component component4 = null;
		Component component5 = null;
		int num2 = 0;
		int num3 = 0;
		int num4 = 0;
		int num5 = 0;
		int num6 = 0;
		int num7 = 0;
		bool flag6 = false;
		bool flag7 = false;
		bool flag8 = false;
		bool mulliganIntroStateAvailable = false;
		bool mulliganIntroComplete = false;
		bool mulliganIntroRunning = false;
		bool mulliganCardsTransitioning = false;
		bool flag9 = false;
		bool flag10 = false;
		bool flag11 = false;
		bool flag12 = false;
		bool flag13 = false;
		GameObject gameObject = null;
		GameObject gameObject2 = null;
		GameObject gameObject3 = null;
		object gameState = GetGameState();
		object obj = InvokeNoArg(gameState, "GetGameEntity");
		object obj2 = InvokeNoArg(gameState, "GetFriendlySidePlayer") ?? InvokeNoArg(gameState, "GetLocalSidePlayer");
		object entity = InvokeNoArg(gameState, "GetOpposingSidePlayer") ?? InvokeNoArg(gameState, "GetOpponentSidePlayer");
		object instance = InvokeNoArg(gameState, "GetCurrentPlayer");
		int? num8 = TryReadAvailableResources(gameState);
		int? num9 = ReadEntityTagInt(obj2, "RESOURCES");
		int battlegroundsTavernTier = ((!flag) ? 1 : Math.Max(1, ReadEntityTagInt(obj2, "PLAYER_TECH_LEVEL") ?? 1));
		int num10 = ReadIntMember(gameState, "GetTurn", 0);
		bool flag14 = TryInvokeBool(obj, "IsInBattlegroundsCombatPhase");
		bool flag15 = TryInvokeBool(obj, "IsInBattlegroundsShopPhase");
		int valueOrDefault = ReadEntityTagInt(obj2, "PLAYSTATE").GetValueOrDefault();
		int valueOrDefault2 = ReadEntityTagInt(entity, "PLAYSTATE").GetValueOrDefault();
		int friendlyPlayerId = ReadIntMember(gameState, "GetFriendlyPlayerId", 0);
		int battlegroundsTutorialGameId = (flag ? ReadBattlegroundsTutorialId(obj, friendlyPlayerId) : 0);
		int battlegroundsRating = (flag ? ReadBattlegroundsRating() : (-1));
		bool flag16 = GetBool(request.ArgumentsJson, "minimal", defaultValue: false);
		bool flag17 = GetBool(request.ArgumentsJson, "includeNeteasePredictorMetadata", defaultValue: false);
		int[] battlegroundsAvailableRaces = (((flag && !flag16) & flag17) ? ReadBattlegroundsAvailableRaces(gameState) : Array.Empty<int>());
		bool flag18 = flag16 && GetBool(request.ArgumentsJson, "pulse", defaultValue: false);
		bool flag19 = flag;
		if (flag19)
		{
			bool flag20 = (((uint)(valueOrDefault - 4) <= 2u || valueOrDefault == 8) ? true : false);
			flag19 = flag20 || TryInvokeBool(gameState, "IsGameOver");
		}
		bool flag21 = flag19;
		BattlegroundsRatingChange battlegroundsRatingChange = ((flag21 && obj is TB_BaconShop tB_BaconShop) ? tB_BaconShop.RatingChangeData : null);
		int battlegroundsRatingAfter = battlegroundsRatingChange?.NewRating ?? (-1);
		int battlegroundsRatingBefore = ((battlegroundsRatingChange == null) ? (-1) : (battlegroundsRatingChange.NewRating - battlegroundsRatingChange.RatingChange));
		Component component6 = null;
		if (flag)
		{
			component6 = ProbeVisibleBattlegroundsEndGameScreen(force: false);
			flag12 = flag21 || component6 != null;
		}
		int battlegroundsPlacement = 0;
		int num11 = ((((flag && !flag16) & flag15) && GetBool(request.ArgumentsJson, "includeTopFourStatus", defaultValue: false)) ? ReadBattlegroundsLivingPlayerCount(gameState) : (-1));
		int battlegroundsFriendlyHeroEntityId = ((num11 > 0) ? ReadEntityTagInt(obj2, "HERO_ENTITY").GetValueOrDefault() : 0);
		string friendlyHeroCardId = "";
		string friendlyHeroName = "";
		bool battlegroundsHeroesReady = false;
		if (flag && !flag16)
		{
			int num12 = ReadEntityTagInt(obj2, "HERO_ENTITY") ?? ReadIntMember(gameState, "GetFriendlySideHeroEntityId", 0);
			int num13 = ReadEntityTagInt(entity, "HERO_ENTITY") ?? ReadIntMember(gameState, "GetOpposingSideHeroEntityId", 0);
			battlegroundsHeroesReady = num12 > 0 && num13 > 0;
			object instance2 = ((num12 > 0) ? (InvokeIntArgObject(gameState, "GetEntity", num12) ?? InvokeIntArgObject(gameState, "GetEntityByID", num12)) : null);
			friendlyHeroCardId = InvokeNoArg(instance2, "GetCardId")?.ToString() ?? "";
			friendlyHeroName = InvokeNoArg(instance2, "GetName")?.ToString() ?? "";
		}
		if (flag21)
		{
			battlegroundsPlacement = ReadBattlegroundsPlacement(obj2, component6, TryInvokeBool(gameState, "WasConcedeRequested"));
		}
		if (component6 != null && TryGetGameObject(component6, out var gameObject4))
		{
			gameObject = gameObject4;
		}
		flag19 = includeConstructedState;
		if (flag19)
		{
			bool flag20 = TryInvokeBool(gameState, "IsGameOver");
			if (!flag20)
			{
				bool flag22 = (((uint)(valueOrDefault - 4) <= 2u || valueOrDefault == 8) ? true : false);
				flag20 = flag22;
			}
			flag19 = flag20;
		}
		flag13 = flag19;
		if (flag16 || (flag14 && !flag21))
		{
			int num14 = Math.Max(0, num9.GetValueOrDefault());
			int num15 = Math.Max(0, num8.GetValueOrDefault());
			Component component7 = ((flag18 && !flag14) ? (InvokeStaticNoArg("ChoiceCardMgr", "Get") as Component) : null);
			bool flag23 = component7 != null && (IsFriendlyChoicesShown(component7) || TryInvokeBool(component7, "HasFriendlyChoices"));
			int num16 = (flag23 ? ReadChoiceCardObjects(component7).Count() : 0);
			bool flag24 = flag23 && TryInvokeBool(component7, "IsFriendlyMagicItemDiscover");
			Component component8 = (flag18 ? (InvokeStaticNoArg("MulliganManager", "Get") as Component) : null);
			bool flag25 = component8 != null && ReadMemberAsBool(component8, "m_waitingForUserInput", defaultValue: false);
			bool flag26 = false;
			if (component8 != null)
			{
				object obj3 = InvokeNoArg(component8, "GetMulliganButton");
				GameObject gameObject6;
				if (obj3 is GameObject gameObject5)
				{
					flag26 = gameObject5.activeInHierarchy;
				}
				else if (obj3 is Component component9 && TryGetGameObject(component9, out gameObject6))
				{
					flag26 = gameObject6.activeInHierarchy;
				}
			}
			bool flag27 = flag18 && (flag25 | flag26);
			bool flag28 = flag23 && num16 > 0 && !flag24;
			bool hasChoicePrompt = flag27 | flag28 | flag24;
			object instance3 = (flag18 ? InvokeNoArg(gameState, "GetOptionsPacket") : null);
			IEnumerable enumerable = InvokeNoArg(instance3, "get_List") as IEnumerable;
			bool optionsPacketAvailable = enumerable != null;
			int num17 = ((enumerable != null) ? enumerable.Cast<object>().Count() : 0);
			int num18 = (flag18 ? ReadIntMember(instance3, "get_ID", 0) : 0);
			object obj4 = (flag18 ? InvokeStaticNoArg("TurnTimer", "Get") : null);
			float num19 = ReadTurnTimerRemainingSeconds(obj4);
			bool flag29 = obj4 != null && TryInvokeBool(obj4, "IsRopeActive");
			string stateRevision = string.Join("|", num10, flag14 ? 1 : 0, flag15 ? 1 : 0, num15, num14, num18, num17, num16, flag27 ? 1 : 0, (num19 >= 0f && num19 <= 10f) ? 1 : 0, flag29 ? 1 : 0, flag12 ? 1 : 0, valueOrDefault, valueOrDefault2);
			stopwatch.Stop();
			return new
			{
				scene = SceneManager.GetActiveScene().name,
				frame = Time.frameCount,
				gameTurn = num10,
				battlegroundsTavernTier = battlegroundsTavernTier,
				battlegroundsRating = battlegroundsRating,
				battlegroundsRatingBefore = battlegroundsRatingBefore,
				battlegroundsRatingAfter = battlegroundsRatingAfter,
				battlegroundsAvailableRaces = battlegroundsAvailableRaces,
				battlegroundsPlacement = battlegroundsPlacement,
				battlegroundsLivingPlayerCount = num11,
				battlegroundsFriendlyHeroEntityId = battlegroundsFriendlyHeroEntityId,
				friendlyHeroCardId = friendlyHeroCardId,
				friendlyHeroName = friendlyHeroName,
				battlegroundsHeroesReady = battlegroundsHeroesReady,
				battlegroundsTutorialGameId = battlegroundsTutorialGameId,
				elapsedMs = stopwatch.ElapsedMilliseconds,
				objectCount = 0,
				componentScanCount = 0,
				textScanCount = 0,
				cardCount = 0,
				choiceCardCount = num16,
				minimalState = true,
				pulseState = flag18,
				stateRevision = stateRevision,
				mana = new
				{
					total = num14,
					ready = num15,
					visualReady = num15,
					used = Math.Max(0, num14 - num15),
					proposed = 0,
					source = (num8.HasValue ? "Player.GetNumAvailableResources" : "Player.RESOURCES")
				},
				turnOwner = new
				{
					friendlyPlayerId = ReadIntMember(gameState, "GetFriendlyPlayerId", 0),
					opposingPlayerId = ReadIntMember(gameState, "GetOpposingPlayerId", 0),
					currentPlayerId = ReadIntMember(instance, "GetPlayerId", 0),
					isFriendlySidePlayerTurn = TryInvokeBool(gameState, "IsFriendlySidePlayerTurn"),
					isLocalSidePlayerTurn = TryInvokeBool(gameState, "IsLocalSidePlayerTurn")
				},
				turnStart = (object)null,
				turnTimer = ((obj4 == null) ? null : new
				{
					state = (ReadMemberAsString(obj4, "m_state") ?? ""),
					countdownTimeoutSec = ReadMemberAsInt(obj4, "m_countdownTimeoutSec", 0),
					remainingSec = num19,
					friendlySidePlayer = ReadMemberAsBool(obj4, "m_currentTimerBelongsToFriendlySidePlayer", defaultValue: false),
					waitingForTurnStartManager = ReadMemberAsBool(obj4, "m_waitingForTurnStartManagerFinish", defaultValue: false),
					ropeActive = flag29
				}),
				endTurnButton = (object)null,
				hasRecruitText = false,
				isBattlegroundsCombatPhase = flag14,
				isBattlegroundsShopPhase = flag15,
				hasChoicePrompt = hasChoicePrompt,
				friendlyChoicesPending = flag23,
				hasHeroChoicePrompt = flag27,
				hasMulliganConfirmButton = flag26,
				hasMatchingPopup = false,
				isMulliganWaitingForUserInput = flag25,
				hasStandardChoicePrompt = flag28,
				hasTrinketShopPrompt = false,
				hasTrinketChoicePrompt = flag24,
				optionsPacketAvailable = optionsPacketAvailable,
				optionsPacketCount = num17,
				optionsPacketId = num18,
				hasBattlegroundsEndGameScreen = flag12,
				hasConstructedEndGameScreen = false,
				friendlyPlayState = valueOrDefault,
				opposingPlayState = valueOrDefault2,
				constructedResult = ResolveConstructedResult(valueOrDefault, valueOrDefault2, null),
				endGameScreen = (object)null,
				constructedEndGameScreen = (object)null,
				trinketConfirmButton = (object)null,
				lockOverlayPaths = Array.Empty<string>(),
				lockedHeroEntityIds = Array.Empty<string>(),
				objects = Array.Empty<object>(),
				choiceCards = Array.Empty<object>(),
				constructedOptionsPacketId = num18,
				constructedOptions = Array.Empty<object>()
			};
		}
		HashSet<int> hashSet2 = new HashSet<int>();
		MeasurePhase("header");
		HashSet<int> hashSet3 = (flag4 ? new HashSet<int>() : null);
		int constructedOptionsPacketId = (flag4 ? ReadConstructedOptionsPacketId() : 0);
		object[] constructedOptions = (flag4 ? ReadConstructedOptions(hashSet3) : Array.Empty<object>());
		if (hashSet3 != null)
		{
			object instance4 = InvokeNoArg(gameState, "GetFriendlyEntityChoices");
			foreach (int item in ReadChoiceEntityIds(InvokeNoArg(instance4, "get_Entities") as IEnumerable))
			{
				hashSet3.Add(item);
			}
			foreach (int item2 in ReadChoiceEntityIds(InvokeNoArg(instance4, "get_UnchoosableEntities") as IEnumerable))
			{
				hashSet3.Add(item2);
			}
			int num20 = ReadIntMember(instance4, "get_Source", 0);
			if (num20 > 0)
			{
				hashSet3.Add(num20);
			}
			MeasurePhase("options");
		}
		int entityMapCount = 0;
		Component[] components = Array.Empty<Component>();
		string scanSource = "";
		bool useDirectEntityScan = flag2 && TryFindDirectGameplayStateComponents(gameState, flag5 ? int.MaxValue : num, out components, out entityMapCount, out scanSource, hashSet3);
		int unfilteredDirectCardCount = (useDirectEntityScan ? components.Count((Component component12) => component12 != null && string.Equals(component12.GetType().Name, "Card", StringComparison.Ordinal)) : 0);
		if (useDirectEntityScan & flag5)
		{
			components = FilterCurrentBattlegroundsStateComponents(components, friendlyPlayerId);
			components = LimitDirectCardComponents(components, num);
		}
		bool flag30 = useDirectEntityScan | flag15;
		Component[] array;
		if (useDirectEntityScan)
		{
			array = components;
		}
		else
		{
			array = (flag30 ? FindBattlegroundsStateComponents() : UnityEngine.Object.FindObjectsOfType<Component>());
		}
		int componentScanCount = array.Length;
		MeasurePhase("components");
		bool flag31 = flag && (GameMgr.Get()?.IsBattlegroundDuoGame() ?? false);
		Component[] array2 = array;
		Zone zone = default;
		foreach (Component component10 in array2)
		{
			int num22;
			if (flag31 && component10 is Card card)
			{
				zone = card.GetZone();
				num22 = (((object)zone != null) ? 1 : 0);
			}
			else
			{
				num22 = 0;
			}
			flag19 = (byte)num22 != 0;
			if (flag19)
			{
				int side = (int)zone.m_Side;
				bool flag20 = ((zone is ZoneTeammateHand || zone is ZoneTeammatePlay) ? true : false);
				flag19 = BattlegroundsDuosDisplayPolicy.Exclude(duos: true, side, flag20);
			}
			if (flag19 || !TryGetGameObject(component10, out var gameObject7) || !IsBridgeVisibleObject(gameObject7))
			{
				continue;
			}
			if (hashSet2.Add(gameObject7.GetInstanceID()))
			{
				num2++;
				string text = gameObject7.name ?? "";
				if (text.IndexOf("TrinketShop", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("BaconTrinket", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					flag11 = true;
				}
				if (gameObject7.activeInHierarchy && (text.IndexOf("BaconTwoScoop", StringComparison.OrdinalIgnoreCase) >= 0 || IsBattlegroundsEndGamePlacementObject(gameObject7)))
				{
					flag12 = true;
					if ((object)gameObject == null)
					{
						gameObject = gameObject7;
					}
				}
				if (gameObject7.activeInHierarchy && IsConstructedEndGameObject(gameObject7))
				{
					flag13 = true;
					if ((object)gameObject2 == null)
					{
						gameObject2 = gameObject7;
					}
				}
				if (gameObject3 == null && gameObject7.activeInHierarchy && ContainsAny(text, "BGTrinketConfirmChoiceButton", "TrinketConfirm", "ConfirmChoiceButton"))
				{
					gameObject3 = gameObject7;
				}
				flag9 |= ContainsAny(text, "MatchingPopup", "Matchmaking");
				if (gameObject7.activeInHierarchy && (IsLockOverlayName(text) || string.Equals(text, "Locked hero bg new", StringComparison.Ordinal)))
				{
					string path = GetPath(gameObject7);
					list2.Add(path);
					if (string.Equals(text, "Locked hero bg new", StringComparison.Ordinal))
					{
						string text2 = TryReadEntityIdFromPath(path);
						if (!string.IsNullOrWhiteSpace(text2))
						{
							hashSet.Add(text2);
						}
					}
				}
				if (gameObject7.activeInHierarchy && (string.Equals(text, "ConfirmButton", StringComparison.Ordinal) || string.Equals(text, "BlueButtonContainer", StringComparison.Ordinal)))
				{
					string path2 = GetPath(gameObject7);
					flag8 |= path2.IndexOf("/Gameplay/MulliganManager(Clone)/ConfirmButton", StringComparison.OrdinalIgnoreCase) >= 0;
				}
			}
			string a2 = component10.GetType().Name;
			if (gameObject7.activeInHierarchy && string.Equals(a2, "BaconEndGameScreen", StringComparison.Ordinal))
			{
				flag12 = true;
				if ((object)gameObject == null)
				{
					gameObject = gameObject7;
				}
			}
			if (string.Equals(a2, "Card", StringComparison.Ordinal))
			{
				if (list.Count < num)
				{
					list.Add(useDirectEntityScan ? DescribeLiteCardFast(gameObject7, component10, gameState, friendlyPlayerId, includeConstructedState, nativeTradeTags) : DescribeLiteCard(gameObject7, component10));
				}
				if (flag)
				{
					AppendActiveHandLockOverlayPaths(gameObject7, component10, friendlyPlayerId, list2);
				}
				continue;
			}
			if (component == null && string.Equals(a2, "ChoiceCardMgr", StringComparison.Ordinal) && string.Equals(gameObject7.name, "ChoiceCardMgr(Clone)", StringComparison.Ordinal))
			{
				component = component10;
				continue;
			}
			if (component2 == null && string.Equals(a2, "MulliganManager", StringComparison.Ordinal) && string.Equals(gameObject7.name, "MulliganManager(Clone)", StringComparison.Ordinal))
			{
				component2 = component10;
			}
			if (component3 == null && string.Equals(a2, "TurnStartManager", StringComparison.Ordinal) && string.Equals(gameObject7.name, "TurnStartManager(Clone)", StringComparison.Ordinal))
			{
				component3 = component10;
			}
			if (component4 == null && string.Equals(a2, "TurnTimer", StringComparison.Ordinal) && string.Equals(gameObject7.name, "TurnTimer(Clone)", StringComparison.Ordinal))
			{
				component4 = component10;
			}
			if (component5 == null && string.Equals(a2, "EndTurnButton", StringComparison.Ordinal))
			{
				component5 = component10;
			}
			if (string.Equals(a2, "ManaCrystal", StringComparison.Ordinal) && gameObject7.name.IndexOf("Resource_Coin", StringComparison.OrdinalIgnoreCase) >= 0)
			{
				num4++;
				string text3 = ReadMemberAsString(component10, "state") ?? ReadMemberAsString(component10, "m_state") ?? "";
				string text4 = ReadMemberAsString(component10, "m_visibleState") ?? "";
				if (string.Equals(text3, "READY", StringComparison.OrdinalIgnoreCase) || string.Equals(text4, "READY", StringComparison.OrdinalIgnoreCase))
				{
					num5++;
				}
				else if (string.Equals(text3, "USED", StringComparison.OrdinalIgnoreCase) || string.Equals(text4, "USED", StringComparison.OrdinalIgnoreCase))
				{
					num6++;
				}
				else if (text3.IndexOf("PROPOSED", StringComparison.OrdinalIgnoreCase) >= 0 || text4.IndexOf("PROPOSED", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					num7++;
				}
			}
			else
			{
				if (!gameObject7.activeInHierarchy || flag30)
				{
					continue;
				}
				string text5 = ReadLikelyText(component10);
				if (!string.IsNullOrWhiteSpace(text5))
				{
					num3++;
					flag6 |= text5.IndexOf("招揽随从", StringComparison.OrdinalIgnoreCase) >= 0;
					flag7 |= ContainsAny(text5, "选择你的英雄", "选择一位英雄", "选择一个英雄");
					flag9 |= ContainsAny(text5, "正在寻找对手", "正在匹配", "寻找对手", "匹配中");
					flag10 |= ContainsAny(text5, "进行选择", "选择一个", "选择一项", "发现");
					flag11 |= ContainsAny(text5, "饰品商店", "选择一项并购买");
					if (ContainsAny(text5, "锁", "不能"))
					{
						list2.Add(GetPath(gameObject7));
					}
				}
			}
		}
		MeasurePhase("cards");
		bool result = default;
		bool flag32 = (component2 != null && bool.TryParse(ReadMemberAsString(component2, "m_waitingForUserInput"), out result)) & result;
		if (component2 != null)
		{
			object obj5 = ReadMember(component2, "introComplete") ?? ReadMember(component2, "m_introComplete");
			mulliganIntroStateAvailable = obj5 != null;
			bool result2 = default;
			mulliganIntroComplete = (obj5 != null && bool.TryParse(obj5.ToString(), out result2)) & result2;
			mulliganIntroRunning = TryInvokeBool(component2, "IsMulliganIntroRunning") || ReadMemberAsBool(component2, "m_introRunning", defaultValue: false);
			mulliganCardsTransitioning = (MaterializeMulliganCards(InvokeNoArg(component2, "GetStartingCards")) ?? MaterializeMulliganCards(ReadMember(component2, "m_startingCards")))?.Any((object obj8) => obj8 != null && ReadMemberAsBool(obj8, "m_transitioningZones", defaultValue: false)) ?? false;
		}
		if (useDirectEntityScan && component2 != null)
		{
			if (InvokeNoArg(component2, "GetMulliganButton") is GameObject gameObject8)
			{
				flag8 = gameObject8.activeInHierarchy;
			}
			if (component != null && ReadMember(component, "m_confirmChoiceButton") is Component component11 && TryGetGameObject(component11, out var gameObject9) && gameObject9.activeInHierarchy)
			{
				gameObject3 = gameObject9;
			}
		}
		if (flag30 && !includeConstructedState && (flag8 | flag32))
		{
			flag7 = true;
		}
		flag7 &= flag8 | flag32;
		int num23 = ReadMemberAsInt(component3, "m_manaCrystalsFilled", 0);
		int num24 = ReadMemberAsInt(component3, "m_manaCrystalsGained", 0);
		bool flag33 = component != null && IsFriendlyChoicesShown(component);
		int num25;
		object[] array3;
		if (component != null)
		{
			if (!flag33)
			{
				num25 = (TryInvokeBool(component, "HasFriendlyChoices") ? 1 : 0);
				if (num25 == 0)
				{
					goto IL_135b;
				}
			}
			else
			{
				num25 = 1;
			}
			array3 = (from gameObject10 in ReadChoiceCardObjects(component)
				select (!useDirectEntityScan) ? TryDescribeLiteChoiceCard(gameObject10) : TryDescribeLiteChoiceCardFast(gameObject10, gameState, friendlyPlayerId, includeConstructedState) into item
				where item != null
				select item).ToArray();
			goto IL_13a3;
		}
		num25 = 0;
		goto IL_135b;
		IL_13a3:
		object[] array4 = array3;
		int choiceId = 0;
		int countMin = 0;
		int countMax = 0;
		int[] array5 = ReadFriendlyKerriganChoiceEntityIds(gameState, out choiceId, out countMin, out countMax);
		if (array4.Length == 0 && array5.Length != 0)
		{
			array4 = (from item in array5.Select((int entityId, int index) => TryDescribeLiteLogicalChoiceCard(gameState, entityId, index))
				where item != null
				select item).ToArray();
		}
		int choiceId2 = 0;
		int countMin2 = 0;
		int countMax2 = 0;
		int[] array6 = (includeConstructedState ? ReadFriendlyTargetChoiceEntityIds(gameState, out choiceId2, out countMin2, out countMax2) : Array.Empty<int>());
		bool flag34 = array6.Length != 0;
		bool flag35 = array5.Length != 0;
		bool friendlyChoicesPending = (byte)((uint)num25 | (flag34 ? 1u : 0u) | (flag35 ? 1u : 0u)) != 0;
		bool flag36 = flag33 && TryInvokeBool(component, "IsFriendlyMagicItemDiscover");
		bool flag37 = (flag34 | flag35) || (flag33 && !flag36 && (flag10 || array4.Length != 0));
		bool hasChoicePrompt2 = flag7 | flag37 | flag36;
		if (useDirectEntityScan & flag7)
		{
			foreach (Component item3 in array.Where((Component component12) => component12 != null && string.Equals(component12.GetType().Name, "Card", StringComparison.Ordinal)))
			{
				object obj6 = InvokeNoArg(item3, "GetEntity");
				string cardId = InvokeNoArg(obj6, "GetCardId")?.ToString() ?? "";
				if (obj6 != null && IsBattlegroundsHeroCardId(cardId))
				{
					int num26 = ReadIntMember(obj6, "GetEntityId", 0);
					if (num26 > 0 && TryGetGameObject(item3, out var root) && HasActiveDescendantNamed(root, "Locked hero bg new"))
					{
						hashSet.Add(num26.ToString(CultureInfo.InvariantCulture));
					}
				}
			}
		}
		MeasurePhase("choices");
		if (!flag4)
		{
			constructedOptionsPacketId = (includeConstructedState ? ReadConstructedOptionsPacketId() : 0);
			constructedOptions = (includeConstructedState ? ReadConstructedOptions() : Array.Empty<object>());
			MeasurePhase("options");
		}
		object instance5 = InvokeNoArg(gameState, "GetOptionsPacket");
		IEnumerable enumerable2 = InvokeNoArg(instance5, "get_List") as IEnumerable;
		bool optionsPacketAvailable2 = enumerable2 != null;
		int optionsPacketId = ReadIntMember(instance5, "get_ID", 0);
		object[] array7 = ((enumerable2 == null) ? Array.Empty<object>() : (from object option in enumerable2
			where option != null
			select option).ToArray());
		int optionsPacketCount = array7.Length;
		if (flag)
		{
			object obj7 = ReadBattlegroundsDarkGiftOptionCard(array7, gameState, friendlyPlayerId);
			if (obj7 != null)
			{
				list.Add(obj7);
			}
		}
		object[] battlegroundsOptionTargets = (flag ? ReadBattlegroundsOptionTargets(array7, gameState, friendlyPlayerId) : Array.Empty<object>());
		int[] battlegroundsBuyTargetEntityIds = (flag ? ReadBattlegroundsBuyTargetEntityIds(array7, gameState) : Array.Empty<int>());
		int[] battlegroundsBuyMinionTargetEntityIds = (flag ? ReadBattlegroundsBuyTargetEntityIds(array7, gameState, "TB_BaconShop_DragBuy") : Array.Empty<int>());
		int[] battlegroundsBuySpecialTargetEntityIds = (flag ? ReadBattlegroundsBuyTargetEntityIds(array7, gameState, "TB_BaconShop_DragBuy_Spell") : Array.Empty<int>());
		object[] battlegroundsPlayerRatings = ((flag17 & flag7) ? ReadBattlegroundsPlayerRatings(gameState) : Array.Empty<object>());
		object[] battlegroundsPlayerRaceCounts = (((flag17 & flag) && !flag16) ? ReadBattlegroundsPlayerRaceCounts() : Array.Empty<object>());
		string constructedResult = ResolveConstructedResult(valueOrDefault, valueOrDefault2, gameObject2);
		string gameStep = ((includeConstructedState && num10 <= 1 && obj is GameEntity gameEntity) ? ((TAG_STEP)gameEntity.GetTag(GAME_TAG.STEP)/*cast due to constrained. prefix*/).ToString() : null);
		stopwatch.Stop();
		return new
		{
			scene = SceneManager.GetActiveScene().name,
			frame = Time.frameCount,
			gameTurn = num10,
			gameStep = gameStep,
			battlegroundsTavernTier = battlegroundsTavernTier,
			battlegroundsRating = battlegroundsRating,
			battlegroundsRatingBefore = battlegroundsRatingBefore,
			battlegroundsRatingAfter = battlegroundsRatingAfter,
			battlegroundsAvailableRaces = battlegroundsAvailableRaces,
			battlegroundsPlacement = battlegroundsPlacement,
			battlegroundsLivingPlayerCount = num11,
			battlegroundsFriendlyHeroEntityId = battlegroundsFriendlyHeroEntityId,
			friendlyHeroCardId = friendlyHeroCardId,
			friendlyHeroName = friendlyHeroName,
			battlegroundsHeroesReady = battlegroundsHeroesReady,
			battlegroundsTutorialGameId = battlegroundsTutorialGameId,
			battlegroundsDuos = ((flag && GetBool(request.ArgumentsJson, "includeDuos", defaultValue: false)) ? BuildBattlegroundsDuosSnapshot() : null),
			elapsedMs = stopwatch.ElapsedMilliseconds,
			objectCount = num2,
			componentScanCount = componentScanCount,
			entityMapCount = entityMapCount,
			ai3PhaseTimes = phaseTimes,
			unfilteredDirectCardCount = unfilteredDirectCardCount,
			directEntityScan = useDirectEntityScan,
			activeBattlegroundsOnly = flag5,
			scanSource = (useDirectEntityScan ? scanSource : "Unity scene components"),
			textScanCount = num3,
			cardCount = list.Count,
			choiceCardCount = array4.Length,
			friendlyTargetChoiceCount = array6.Length,
			mana = new
			{
				total = Math.Max(num4, num9.GetValueOrDefault()),
				ready = (num8 ?? num5),
				visualReady = num5,
				used = num6,
				proposed = num7,
				source = (num8.HasValue ? "Player.GetNumAvailableResources" : "ManaCrystal")
			},
			turnOwner = new
			{
				friendlyPlayerId = ReadIntMember(gameState, "GetFriendlyPlayerId", 0),
				opposingPlayerId = ReadIntMember(gameState, "GetOpposingPlayerId", 0),
				currentPlayerId = ReadIntMember(instance, "GetPlayerId", 0),
				isFriendlySidePlayerTurn = TryInvokeBool(gameState, "IsFriendlySidePlayerTurn"),
				isLocalSidePlayerTurn = TryInvokeBool(gameState, "IsLocalSidePlayerTurn")
			},
			turnStart = ((component3 == null) ? null : new
			{
				manaCrystalsFilled = num23,
				manaCrystalsGained = num24,
				maxResources = num23 + num24,
				blockingInput = (ReadMemberAsBool(component3, "m_blockingInput", defaultValue: false) || TryInvokeBool(component3, "IsBlockingInput")),
				listeningForTurnEvents = (ReadMemberAsBool(component3, "m_listeningForTurnEvents", defaultValue: false) || TryInvokeBool(component3, "IsListeningForTurnEvents")),
				indicatorShowing = TryInvokeBool(component3, "IsTurnStartIndicatorShowing")
			}),
			turnTimer = ((component4 == null) ? null : new
			{
				state = (ReadMemberAsString(component4, "m_state") ?? ""),
				countdownTimeoutSec = ReadMemberAsInt(component4, "m_countdownTimeoutSec", 0),
				remainingSec = ReadTurnTimerRemainingSeconds(component4),
				friendlySidePlayer = ReadMemberAsBool(component4, "m_currentTimerBelongsToFriendlySidePlayer", defaultValue: false),
				waitingForTurnStartManager = ReadMemberAsBool(component4, "m_waitingForTurnStartManagerFinish", defaultValue: false),
				ropeActive = TryInvokeBool(component4, "IsRopeActive")
			}),
			endTurnButton = DescribeConstructedEndTurnButton(component5),
			hasRecruitText = flag6,
			isBattlegroundsCombatPhase = flag14,
			isBattlegroundsShopPhase = flag15,
			hasChoicePrompt = hasChoicePrompt2,
			friendlyChoicesPending = friendlyChoicesPending,
			friendlyTargetChoicePending = flag34,
			friendlyTargetChoiceId = choiceId2,
			friendlyTargetChoiceCountMin = countMin2,
			friendlyTargetChoiceCountMax = countMax2,
			friendlyKerriganChoicePending = flag35,
			friendlyKerriganChoiceId = choiceId,
			friendlyKerriganChoiceCountMin = countMin,
			friendlyKerriganChoiceCountMax = countMax,
			hasHeroChoicePrompt = flag7,
			hasMulliganConfirmButton = flag8,
			mulliganIntroStateAvailable = mulliganIntroStateAvailable,
			mulliganIntroComplete = mulliganIntroComplete,
			mulliganIntroRunning = mulliganIntroRunning,
			mulliganCardsTransitioning = mulliganCardsTransitioning,
			hasMatchingPopup = flag9,
			isMulliganWaitingForUserInput = flag32,
			hasStandardChoicePrompt = flag37,
			hasTrinketShopPrompt = flag11,
			hasTrinketChoicePrompt = flag36,
			optionsPacketAvailable = optionsPacketAvailable2,
			optionsPacketCount = optionsPacketCount,
			optionsPacketId = optionsPacketId,
			battlegroundsOptionTargets = battlegroundsOptionTargets,
			battlegroundsBuyTargetEntityIds = battlegroundsBuyTargetEntityIds,
			battlegroundsBuyMinionTargetEntityIds = battlegroundsBuyMinionTargetEntityIds,
			battlegroundsBuySpecialTargetEntityIds = battlegroundsBuySpecialTargetEntityIds,
			battlegroundsPlayerRatings = battlegroundsPlayerRatings,
			battlegroundsPlayerRaceCounts = battlegroundsPlayerRaceCounts,
			hasBattlegroundsEndGameScreen = flag12,
			hasConstructedEndGameScreen = flag13,
			friendlyPlayState = valueOrDefault,
			opposingPlayState = valueOrDefault2,
			constructedResult = constructedResult,
			endGameScreen = ((gameObject == null) ? null : new
			{
				instanceId = gameObject.GetInstanceID(),
				name = gameObject.name,
				path = GetPath(gameObject)
			}),
			constructedEndGameScreen = ((gameObject2 == null) ? null : new
			{
				instanceId = gameObject2.GetInstanceID(),
				name = gameObject2.name,
				path = GetPath(gameObject2)
			}),
			trinketConfirmButton = ((gameObject3 == null) ? null : new
			{
				instanceId = gameObject3.GetInstanceID(),
				name = gameObject3.name,
				path = GetPath(gameObject3)
			}),
			lockOverlayPaths = list2.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
			lockedHeroEntityIds = hashSet.ToArray(),
			objects = list.ToArray(),
			choiceCards = array4,
			friendlyTargetChoiceEntityIds = array6,
			friendlyKerriganChoiceEntityIds = array5,
			constructedOptionsPacketId = constructedOptionsPacketId,
			constructedOptions = constructedOptions
		};
		IL_135b:
		array3 = Array.Empty<object>();
		goto IL_13a3;
		void MeasurePhase(string name)
		{
			if (phaseTimes != null)
			{
				long elapsedMilliseconds = stopwatch.ElapsedMilliseconds;
				phaseTimes[name] = elapsedMilliseconds - phaseStartedMs;
				phaseStartedMs = elapsedMilliseconds;
			}
		}
	}

	private static int[] ReadBattlegroundsAvailableRaces(object gameState)
	{
		try
		{
			if (!(InvokeNoArg(gameState, "GetAvailableRacesInBattlegroundsExcludingAmalgam") is IEnumerable source))
			{
				return Array.Empty<int>();
			}
			return (from race in (from object race in source
					where race != null
					select race).Select((object race) =>
				{
					try
					{
						return Convert.ToInt32(race, CultureInfo.InvariantCulture);
					}
					catch
					{
						return 0;
					}
				})
				where race > 0
				select race).Distinct().ToArray();
		}
		catch
		{
			return Array.Empty<int>();
		}
	}

	private static object[] ReadBattlegroundsOptionTargets(IEnumerable<object> options, object gameState, int friendlyPlayerId)
	{
		List<object> list = new List<object>();
		foreach (object option in options)
		{
			object obj = InvokeNoArg(option, "get_Main");
			int num = ReadIntMember(obj, "get_ID", 0);
			if (obj == null || num <= 0 || !IsPlayErrorInfoValid(InvokeNoArg(obj, "get_PlayErrorInfo")))
			{
				continue;
			}
			object obj2 = ResolveOptionMainEntity(gameState, obj, num);
			string text = ResolveOptionMainCardId(obj, obj2);
			string text2 = InvokeNoArg(obj2, "GetZone")?.ToString() ?? "";
			bool flag = TryInvokeBool(obj2, "IsHeroPower") || string.Equals(InvokeNoArg(obj2, "GetCardType")?.ToString(), "HERO_POWER", StringComparison.OrdinalIgnoreCase);
			bool flag2 = TryInvokeBool(obj, "IsInteractableObject");
			bool flag3 = IsBattlegroundsNativeControlCardId(text);
			bool num2 = ((obj2 == null) ? flag3 : (friendlyPlayerId <= 0 || ReadIntMember(obj2, "GetControllerId", 0) == friendlyPlayerId));
			bool flag4 = (flag3 | flag) || (string.Equals(text2, "HAND", StringComparison.OrdinalIgnoreCase) && (TryInvokeBool(obj2, "IsSpell") || TryInvokeBool(obj2, "IsMinion"))) || ((string.Equals(text2, "PLAY", StringComparison.OrdinalIgnoreCase) & flag2) && (TryInvokeBool(obj2, "IsSpell") || TryInvokeBool(obj2, "IsMinion")));
			if (!num2 || !flag4)
			{
				continue;
			}
			object obj3 = obj;
			int subOptionIndex = -1;
			int num3 = 0;
			string subOptionCardId = "";
			int subOptionPosition = 0;
			if (InvokeNoArg(option, "get_Subs") is IEnumerable enumerable)
			{
				int num4 = 0;
				foreach (object item in enumerable)
				{
					int num5 = num4++;
					if (item != null && IsPlayErrorInfoValid(InvokeNoArg(item, "get_PlayErrorInfo")))
					{
						subOptionIndex = num5;
						num3 = ReadIntMember(item, "get_ID", 0);
						object obj4 = ResolveOptionMainEntity(gameState, item, num3);
						subOptionCardId = ResolveOptionMainCardId(item, obj4);
						subOptionPosition = ReadIntMember(obj4, "GetZonePosition", 0);
						obj3 = item;
						break;
					}
				}
			}
			int[] array = ReadValidOptionTargetEntityIds(obj3);
			bool requiresTarget = array.Length != 0 || TryInvokeBool(obj3, "HasValidTarget");
			list.Add(new
			{
				sourceEntityId = num,
				sourceCardId = text,
				sourceZone = text2,
				isHeroPower = flag,
				isInteractableObject = flag2,
				requiresTarget = requiresTarget,
				validTargetEntityIds = array,
				subOptionIndex = subOptionIndex,
				subOptionEntityId = num3,
				subOptionCardId = subOptionCardId,
				subOptionPosition = subOptionPosition
			});
		}
		return list.ToArray();
	}

	private static bool IsBattlegroundsNativeControlCardId(string cardId)
	{
		if (!cardId.Equals("TB_BaconShop_8p_Reroll_Button", StringComparison.OrdinalIgnoreCase) && !cardId.Equals("TB_BaconShopLockAll_Button", StringComparison.OrdinalIgnoreCase) && !cardId.StartsWith("TB_BaconShopTechUp", StringComparison.OrdinalIgnoreCase) && !cardId.Equals("TB_BaconShop_DragSell", StringComparison.OrdinalIgnoreCase) && !cardId.StartsWith("TB_BaconShop_DragBuy", StringComparison.OrdinalIgnoreCase))
		{
			return cardId.Equals("BG36_Button_DarkGift", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private static int[] ReadBattlegroundsBuyTargetEntityIds(IEnumerable<object> options, object gameState, string exactMainCardId = null)
	{
		HashSet<int> hashSet = new HashSet<int>();
		foreach (object option in options)
		{
			object obj = InvokeNoArg(option, "get_Main");
			if (obj == null)
			{
				continue;
			}
			int mainEntityId = ReadIntMember(obj, "get_ID", 0);
			string text = ResolveOptionMainCardId(gameState, obj, mainEntityId);
			if (!((exactMainCardId == null) ? (!text.StartsWith("TB_BaconShop_DragBuy", StringComparison.OrdinalIgnoreCase)) : (!text.Equals(exactMainCardId, StringComparison.OrdinalIgnoreCase))))
			{
				int[] array = ReadValidOptionTargetEntityIds(obj);
				foreach (int item in array)
				{
					hashSet.Add(item);
				}
			}
		}
		return hashSet.OrderBy((int entityId) => entityId).ToArray();
	}

	private static object ReadBattlegroundsDarkGiftOptionCard(IEnumerable<object> options, object gameState, int friendlyPlayerId)
	{
		foreach (object option in options)
		{
			object obj = InvokeNoArg(option, "get_Main");
			int num = ReadIntMember(obj, "get_ID", 0);
			if (obj == null || num <= 0)
			{
				continue;
			}
			object obj2 = ResolveOptionMainEntity(gameState, obj, num);
			string text = ResolveOptionMainCardId(obj, obj2);
			if (obj2 == null || !string.Equals(text, "BG36_Button_DarkGift", StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}
			int num2 = ReadIntMember(obj2, "GetControllerId", friendlyPlayerId);
			if (friendlyPlayerId <= 0 || num2 <= 0 || num2 == friendlyPlayerId)
			{
				string text2 = InvokeNoArg(obj2, "GetName")?.ToString() ?? "黑暗之赐";
				object obj3 = InvokeNoArg(obj2, "GetZone");
				string text3 = obj3?.ToString() ?? "PLAY";
				int num3 = ReadIntMember(obj2, "GetZonePosition", 0);
				bool? hasResponse = TryInvokeEntityNullableBoolArgsBool(gameState, "HasResponse", obj2, false, null);
				bool? isValidOption = TryInvokeEntityNullableBoolArgsBool(gameState, "IsValidOption", obj2, false, null);
				int num4 = ReadIntMember(obj2, "GetRealTimeCost", 0);
				if (num4 <= 0)
				{
					num4 = ReadEntityTagInt(obj2, "COST") ?? ReadEntityTagInt(obj2, "LAST_KNOWN_COST_IN_HAND").GetValueOrDefault();
				}
				string text4 = $"{text2} [id={num} cardId={text} zone={text3} zonePos={num3} player={num2}]";
				return new
				{
					instanceId = 0,
					name = text4,
					path = "",
					activeInHierarchy = true,
					entity = new
					{
						type = obj2.GetType().FullName,
						id = num,
						cardId = text,
						name = text2,
						zone = obj3,
						zonePosition = num3,
						playerId = num2,
						realTimeCost = num4,
						isSpell = false,
						isBaconSpell = false,
						isMinion = false,
						hasResponse = hasResponse,
						isValidOption = isValidOption,
						playError = InvokeEntityArg(gameState, "GetErrorType", obj2)?.ToString(),
						playErrorParam = InvokeEntityArg(gameState, "GetErrorParam", obj2)?.ToString()
					}
				};
			}
		}
		return null;
	}

	private static int[] ReadValidOptionTargetEntityIds(object optionPart)
	{
		if (!(InvokeNoArg(optionPart, "get_Targets") is IEnumerable source))
		{
			return Array.Empty<int>();
		}
		return (from object target in source
			where target != null
			where IsPlayErrorInfoValid(InvokeNoArg(target, "get_PlayErrorInfo"))
			select ReadIntMember(target, "get_ID", 0) into entityId
			where entityId > 0
			where TryInvokeIntArgBool(optionPart, "IsValidTarget", entityId)
			select entityId).Distinct().ToArray();
	}

	private static object BuildBattlegroundsRating()
	{
		int num = ReadBattlegroundsRating();
		return new
		{
			rating = num,
			available = (num >= 0),
			source = "BaconLobbyMgr.GetBattlegroundsActiveGameModeRating"
		};
	}

	private object BuildArenaState(BridgeRequest request)
	{
		bool flag = GetBool(request.ArgumentsJson, "includeDiagnostics", defaultValue: false);
		string text = TryInvokeNoArgValue(InvokeStaticNoArg("SceneMgr", "Get"), "GetMode")?.ToString();
		bool flag2 = text == "DRAFT";
		Component component = FindArenaSingletonComponent("ArenaLandingPageManager");
		object obj = TryInvokeNoArgValue(component, "GetArenaSessionDataModel");
		Component component2 = ReadMember(component, "m_normalLandingPage") as Component;
		Component component3 = ReadMember(component, "m_undergroundLandingPage") as Component;
		string[] array = ReadOwnVisualControllerStates(component);
		string[] array2 = ReadVisualControllerStates(component2);
		string[] array3 = ReadVisualControllerStates(component3);
		string sessionState = ReadFirstText(obj, "GetArenaState", "get_ArenaState", "ArenaState", "m_arenaState", "m_state");
		bool flag3 = ReadFirstBool(obj, false, "is_session_active", "m_is_session_active");
		bool flag4 = ReadFirstBool(obj, false, "IsUndergroundArena", "get_IsUndergroundArena", "IsUnderground", "get_IsUnderground", "is_underground", "m_isUnderground");
		bool flag5 = IsUndergroundArenaSelected(component);
		Component component4 = (flag5 ? component3 : component2);
		string[] array4 = (flag5 ? array3 : array2);
		GameObject gameObject = ReadGameObjectMember(component4, "m_playButtonActiveRun");
		GameObject gameObject2 = ReadGameObjectMember(component4, "m_playButtonNoActiveRun");
		bool flag6 = gameObject != null && gameObject.activeInHierarchy;
		bool flag7 = gameObject2 != null && gameObject2.activeInHierarchy;
		bool flag8 = array4.Any((string state) => state.StartsWith("ACTIVE_RUN", StringComparison.OrdinalIgnoreCase));
		bool flag9 = array4.Any((string state) => state.StartsWith("NO_ACTIVE_RUN", StringComparison.OrdinalIgnoreCase));
		bool hasActiveRun = !flag7 && ((flag3 && flag4 == flag5) | flag8 | flag6);
		object obj2 = ReadFirstObject(obj, "m_arenaNormalLandingPageDataModel", "m_normalArenaLandingPageDataModel", "m_normalLandingPageDataModel", "NormalArenaLandingPageDataModel");
		object obj3 = ReadFirstObject(obj, "m_arenaUndergroundLandingPageDataModel", "m_undergroundArenaLandingPageDataModel", "m_undergroundLandingPageDataModel", "UndergroundArenaLandingPageDataModel");
		object obj4 = (flag5 ? obj3 : obj2);
		object[] instances = new object[5]
		{
			obj4,
			obj,
			TryInvokeNoArgValue(component, "GetArenaSessionResponse"),
			FindArenaSingletonComponent("TavernTicketDisplay"),
			FindArenaSingletonComponent("ArenaStore")
		};
		int num = ReadArenaTicketCount(component4);
		if (num < 0)
		{
			num = ReadFirstIntAcross(instances, -1, "GetNumTicketsOwned", "get_NumTicketsOwned", "GetArenaTicketBalance", "get_PlayerDraftTickets", "get_TavernTicketBalance", "get_TavernTicketCurrencyBalance", "m_ticketCount", "m_TavernTicketBalance", "m_TavernTicketCurrencyBalance", "m_playerDraftTickets", "playerDraftTickets", "ticketBalance");
		}
		int val = ReadFirstIntAcross(new object[3] { obj4, obj, component4 }, (!flag5) ? 1 : 2, "get_ticketCost", "get_TicketCost", "ticketCost", "m_ticketCost", "ticketsRequired", flag5 ? "undergroundTicketCost" : "normalTicketCost");
		int wins = ReadFirstIntAcross(new object[2] { obj4, obj }, -1, "GetArenaWins", "get_ArenaWins", "ArenaWins", "wins", "m_arenaWins", "m_wins");
		int losses = ReadFirstIntAcross(new object[2] { obj4, obj }, -1, "GetArenaLosses", "get_ArenaLosses", "ArenaLosses", "losses", "m_arenaLoss", "m_arenaLosses", "m_losses");
		bool flag10 = ReadFirstBoolAcross(new object[2] { obj4, obj }, false, "get_shouldBeDrafting", "shouldBeDrafting", "m_shouldBeDrafting");
		bool hasDraftedCards = ReadFirstBoolAcross(new object[2] { obj4, obj }, false, flag5 ? "get_hasDraftedUndergroundCards" : "get_hasDraftedCards", flag5 ? "hasDraftedUndergroundCards" : "hasDraftedCards", flag5 ? "m_hasDraftedUndergroundCards" : "m_hasDraftedCards");
		TryReadGoldBalance(out var gold, out var available, out var reason);
		Component component5 = FindArenaSingletonComponent("ArenaDraftScreen");
		Component instance = FindArenaSingletonComponent("DraftDisplay");
		string text2 = InvokeNoArg(instance, "GetDraftMode")?.ToString() ?? ReadMember(instance, "m_currentMode")?.ToString() ?? "";
		object obj5 = InvokeStaticNoArg("DraftManager", "Get");
		bool flag11 = default;
		int num2;
		object obj6;
		if (obj5 != null)
		{
			obj6 = InvokeNoArg(obj5, "IsRedrafting");
			if (obj6 is bool)
			{
				flag11 = (bool)obj6;
				num2 = 1;
			}
			else
			{
				num2 = 0;
			}
		}
		else
		{
			num2 = 0;
		}
		int num3 = num2 & (flag11 ? 1 : 0);
		string text3 = InvokeMethodWithSingleBool(obj5, "GetArenaState", flag5)?.ToString() ?? "";
		obj6 = ReadMember(instance, "m_areDraftCardsBeingShown");
		bool flag12 = default;
		int num4;
		if (obj6 is bool)
		{
			flag12 = (bool)obj6;
			num4 = 1;
		}
		else
		{
			num4 = 0;
		}
		bool flag13 = (byte)((uint)num4 & (flag12 ? 1u : 0u)) != 0;
		obj6 = ReadMember(instance, "m_isHandlingChoiceDisplay");
		bool flag14 = default;
		int num5;
		if (obj6 is bool)
		{
			flag14 = (bool)obj6;
			num5 = 1;
		}
		else
		{
			num5 = 0;
		}
		bool flag15 = (byte)((uint)num5 & (flag14 ? 1u : 0u)) != 0;
		bool redrafting = num3 != 0 || text2.IndexOf("REDRAFT", StringComparison.OrdinalIgnoreCase) >= 0;
		bool flag16 = (!text2.Equals("NO_ACTIVE_DRAFT", StringComparison.OrdinalIgnoreCase) && !text3.Equals("NO_RUN", StringComparison.OrdinalIgnoreCase) && (flag13 | flag15)) || text3.Equals("EDITING_DECK", StringComparison.OrdinalIgnoreCase);
		Component component6 = FindArenaSingletonComponent("ArenaRewardsClaimPopup");
		bool flag17 = flag2 && (IsComponentActive(component6) || text3.Equals("REWARDS", StringComparison.OrdinalIgnoreCase) || text2.IndexOf("REWARDS", StringComparison.OrdinalIgnoreCase) >= 0);
		GameObject gameObject3 = ResolveObject(Selector.From(flag5 ? "{\"path\":\"/ArenaLandingPage_ControllerWidget(Clone)/ArenaRewardListPopup_Underground/ArenaRewardListPopup\"}" : "{\"path\":\"/ArenaLandingPage_ControllerWidget(Clone)/ArenaRewardListPopup_Normal/ArenaRewardListPopup\"}"));
		string[] source = ((gameObject3 == null) ? Array.Empty<string>() : ReadOwnVisualControllerStates(gameObject3.transform));
		bool flag18 = gameObject3 != null && gameObject3.activeInHierarchy && !source.Any((string state) => state.Equals("HIDE", StringComparison.OrdinalIgnoreCase));
		bool flag19 = array.Any((string state) => state.Equals("MOVETO_LANDING", StringComparison.OrdinalIgnoreCase));
		bool flag20 = array.Any((string state) => state.Equals("MOVETO_DRAFTING", StringComparison.OrdinalIgnoreCase));
		bool flag21 = array.Any((string state) => state.Equals("DRAFTING", StringComparison.OrdinalIgnoreCase));
		bool flag22 = IsComponentActive(component) && !flag17 && !flag18 && (flag6 | flag7) && ((flag7 & flag9) || ((flag6 & flag8) && (flag19 || (!flag20 && !flag21))));
		bool draftingVisible = !flag22 && ((flag16 | flag10) || array4.Any((string state) => state.IndexOf("DRAFT", StringComparison.OrdinalIgnoreCase) >= 0 && state.IndexOf("BIND", StringComparison.OrdinalIgnoreCase) < 0));
		bool matchmakingVisible = ReadMatchmakingUiState().Popup != null;
		bool sceneReady = IsArenaSceneReady(component, out var reason2);
		return new
		{
			ready = (flag2 && (component != null || component5 != null || component6 != null)),
			battlegroundsLobbyVisible = (text == "BACON" && GameObject.Find("/Bacon(Clone)/BaconDisplay/BaconDisplay/Root/PlatformController/BaconLobby_PC/BaconLobby_PC") != null),
			arenaLandingVisible = (flag2 & flag22),
			selectedMode = (flag5 ? "Underground" : "Normal"),
			hasActiveRun = hasActiveRun,
			activeRunButtonVisible = flag6,
			noActiveRunButtonVisible = flag7,
			sceneReady = sceneReady,
			sceneReadinessReason = reason2,
			undergroundUnlocked = ReadUndergroundArenaUnlocked(),
			landingInstanceId = ((!(component == null)) ? component.GetInstanceID() : 0),
			playButtonEnabled = (flag22 && IsArenaPlayButtonEnabled(flag6 ? gameObject : gameObject2)),
			ticketsOwned = num,
			ticketsRequired = Math.Max(1, val),
			ticketGoldCost = 150,
			gold = gold,
			goldAvailable = available,
			goldReason = reason,
			wins = wins,
			losses = losses,
			sessionState = sessionState,
			shouldBeDrafting = flag10,
			hasDraftedCards = hasDraftedCards,
			draftingVisible = draftingVisible,
			redrafting = redrafting,
			draftMode = text2,
			draftArenaState = text3,
			cardsBeingShown = flag13,
			rewardsVisible = flag17,
			rewardListPopupVisible = flag18,
			matchmakingVisible = matchmakingVisible,
			managerStates = array,
			selectedLandingStates = array4,
			frame = Time.frameCount,
			diagnostics = (flag ? new
			{
				managerType = (component?.GetType().FullName ?? ""),
				sessionType = (obj?.GetType().FullName ?? ""),
				normalModeModelType = (obj2?.GetType().FullName ?? ""),
				undergroundModeModelType = (obj3?.GetType().FullName ?? ""),
				selectedLandingType = (component4?.GetType().FullName ?? ""),
			} : null)
		};
	}

	private static object TryInvokeNoArgValue(object instance, string methodName)
	{
		try
		{
			return InvokeNoArg(instance, methodName);
		}
		catch
		{
			return null;
		}
	}

	private static object ReadFirstObject(object instance, params string[] memberNames)
	{
		foreach (string methodName in memberNames)
		{
			object obj = TryInvokeNoArgValue(instance, methodName) ?? ReadMember(instance, methodName);
			if (obj != null)
			{
				return obj;
			}
		}
		return null;
	}

	private static string ReadFirstText(object instance, params string[] memberNames)
	{
		return ReadFirstObject(instance, memberNames)?.ToString() ?? "";
	}

	private static bool ReadFirstBool(object instance, bool defaultValue, params string[] memberNames)
	{
		object obj = ReadFirstObject(instance, memberNames);
		if (obj is bool)
		{
			return (bool)obj;
		}
		if (!bool.TryParse(obj?.ToString(), out var result))
		{
			return defaultValue;
		}
		return result;
	}

	private static int ReadFirstIntAcross(IEnumerable<object> instances, int defaultValue, params string[] memberNames)
	{
		foreach (object item in instances.Where((object item) => item != null))
		{
			foreach (string methodName in memberNames)
			{
				object obj = TryInvokeNoArgValue(item, methodName) ?? ReadMember(item, methodName);
				if (obj != null && int.TryParse(obj.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
				{
					return result;
				}
			}
		}
		return defaultValue;
	}

	private static bool ReadFirstBoolAcross(IEnumerable<object> instances, bool defaultValue, params string[] memberNames)
	{
		foreach (object item in instances.Where((object item) => item != null))
		{
			object obj = ReadFirstObject(item, memberNames);
			if (obj is bool result)
			{
				return result;
			}
			if (bool.TryParse(obj?.ToString(), out var result2))
			{
				return result2;
			}
		}
		return defaultValue;
	}

	private static bool IsComponentActive(Component component)
	{
		if (component != null && TryGetGameObject(component, out var gameObject))
		{
			return gameObject.activeInHierarchy;
		}
		return false;
	}

	private static GameObject ReadGameObjectMember(object instance, string name)
	{
		object obj = ReadMember(instance, name);
		if (!(obj is GameObject result))
		{
			if (!(obj is Component { gameObject: var result2 }))
			{
				return null;
			}
			return result2;
		}
		return result;
	}

	private static string[] ReadVisualControllerStates(Component root)
	{
		return ReadCachedVisualControllerStates(root, includeChildren: true);
	}

	private static string[] ReadOwnVisualControllerStates(Component root)
	{
		return ReadCachedVisualControllerStates(root, includeChildren: false);
	}

	private static string[] ReadCachedVisualControllerStates(Component root, bool includeChildren)
	{
		if (root == null || !TryGetGameObject(root, out var gameObject))
		{
			return Array.Empty<string>();
		}
		string key = string.Format("{0}:{1}", gameObject.GetInstanceID(), includeChildren ? "children" : "self");
		DateTimeOffset utcNow = DateTimeOffset.UtcNow;
		if (ArenaVisualStateCache.TryGetValue(key, out var value) && value.ExpiresAt > utcNow)
		{
			return value.States;
		}
		try
		{
			string[] array = (from component in includeChildren ? gameObject.GetComponentsInChildren<Component>(includeInactive: true) : gameObject.GetComponents<Component>()
				where component != null && string.Equals(component.GetType().FullName, "Hearthstone.UI.VisualController", StringComparison.Ordinal)
				select ReadMemberAsString(component, "State") ?? ReadMemberAsString(component, "RequestedState") ?? "" into state
				where !string.IsNullOrWhiteSpace(state)
				select state).Distinct(StringComparer.OrdinalIgnoreCase).Take(includeChildren ? 32 : 16).ToArray();
			ArenaVisualStateCache[key] = new VisualStateCacheEntry(utcNow.AddSeconds(2.0), array);
			return array;
		}
		catch
		{
			return Array.Empty<string>();
		}
	}

	private static Component FindArenaSingletonComponent(string typeName)
	{
		if (ArenaComponentCache.TryGetValue(typeName, out var value) && value != null)
		{
			return value;
		}
		Component component = FindSingletonComponent(typeName);
		if (component != null)
		{
			ArenaComponentCache[typeName] = component;
		}
		else
		{
			ArenaComponentCache.Remove(typeName);
		}
		return component;
	}

	private static int ReadArenaTicketCount(Component landingPage)
	{
		if (landingPage == null || !TryGetGameObject(landingPage, out var gameObject))
		{
			return -1;
		}
		try
		{
			Transform transform = gameObject.transform.Find("mainLandingPage/GetMoreTickets/ticketCount");
			Component component = ((transform == null) ? null : FindComponentByName(transform.gameObject, "UberText"));
			Match match = Regex.Match(((component == null) ? "" : ReadLikelyText(component)) ?? "", "\\d+");
			int result;
			return (match.Success && int.TryParse(match.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out result)) ? result : (-1);
		}
		catch
		{
			return -1;
		}
	}

	private static BridgeResponse ArenaOpen(BridgeRequest request)
	{
		string text = TryInvokeNoArgValue(InvokeStaticNoArg("SceneMgr", "Get"), "GetMode")?.ToString();
		if (text == "DRAFT" && IsComponentActive(FindArenaSingletonComponent("ArenaLandingPageManager")))
		{
			return BridgeResponse.Success(new
			{
				opened = true,
				changed = false,
				method = "ArenaLandingPageManager already visible"
			});
		}
		if (text != "HUB")
		{
			return BridgeResponse.Failure("Arena entry requires the main menu.");
		}
		GameObject gameObject = GameObject.Find("/TheBox(Clone)/RootObject/TheBox_Outer/TheBox_CoverRight_mesh/TheBox_CenterDisk/TheBox_CenterDisk_mesh/ThirdButton");
		if (gameObject == null || !gameObject.activeInHierarchy)
		{
			return BridgeResponse.Failure("Arena main-menu button is not available.");
		}
		if (GetBool(request.ArgumentsJson, "dryRun", defaultValue: false))
		{
			return BridgeResponse.Success(new
			{
				opened = false,
				changed = false,
				dryRun = true,
				target = Describe(gameObject, includeComponents: true)
			});
		}
		string text2 = TryInvokeArenaButtonDirectly(gameObject, out var error) ?? TryInvokePegUiClick(gameObject) ?? TryInvokeCommonClickMethod(gameObject);
		if (string.IsNullOrWhiteSpace(text2))
		{
			SendCommonClickMessages(gameObject);
			text2 = "SendMessage click sequence";
		}
		return BridgeResponse.Success(new
		{
			opened = true,
			changed = true,
			method = text2,
			directError = error,
			target = Describe(gameObject, includeComponents: false)
		});
	}

	private static string TryInvokeArenaButtonDirectly(GameObject button, out string error)
	{
		error = "";
		try
		{
			GameObject gameObject = GameObject.Find("/TheBox(Clone)");
			Component component = ((gameObject == null) ? null : FindComponentByName(gameObject, "Box"));
			if (component == null)
			{
				error = "Box component is unavailable.";
				return null;
			}
			object arenaButton = ReadMember(component, "m_ArenaButton") ?? FindComponentByName(button, "BoxScrollButton");
			if (arenaButton == null)
			{
				error = "Box.m_ArenaButton is unavailable.";
				return null;
			}
			MethodInfo methodInfo = component.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo candidate) => string.Equals(candidate.Name, "OnArenaButtonPressed", StringComparison.Ordinal) && candidate.GetParameters().Length == 1);
			if (methodInfo == null)
			{
				error = "Box.OnArenaButtonPressed(UIEvent) is unavailable.";
				return null;
			}
			Type parameterType = methodInfo.GetParameters()[0].ParameterType;
			object obj;
			if (parameterType.IsInstanceOfType(arenaButton))
			{
				obj = arenaButton;
			}
			else
			{
				Type eventType = parameterType.Assembly.GetType("UIEventType", throwOnError: false);
				ConstructorInfo constructorInfo = parameterType.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((ConstructorInfo candidate) =>
				{
					ParameterInfo[] parameters = candidate.GetParameters();
					return parameters.Length == 2 && parameters[0].ParameterType == eventType && parameters[1].ParameterType.IsInstanceOfType(arenaButton);
				});
				if (eventType == null || constructorInfo == null)
				{
					error = "Cannot construct " + parameterType.FullName + " for the arena button.";
					return null;
				}
				object obj2 = Enum.Parse(eventType, "PRESS", ignoreCase: true);
				obj = constructorInfo.Invoke(new object[2] { obj2, arenaButton });
			}
			methodInfo.Invoke(component, new object[1] { obj });
			return component.GetType().FullName + "." + methodInfo.Name + "(" + parameterType.Name + ":PRESS)";
		}
		catch (Exception ex)
		{
			error = FlattenInvocationException(ex);
			return null;
		}
	}

	private static BridgeResponse ArenaSwitchMode(BridgeRequest request)
	{
		string a = GetString(request.ArgumentsJson, "mode");
		bool flag = string.Equals(a, "Underground", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "ArenaUnderground", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "地下竞技场", StringComparison.OrdinalIgnoreCase);
		bool flag2 = string.Equals(a, "Normal", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "ArenaNormal", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "地上竞技场", StringComparison.OrdinalIgnoreCase);
		if (!flag && !flag2)
		{
			return BridgeResponse.Failure("mode must be Normal or Underground.");
		}
		Component component = FindArenaSingletonComponent("ArenaLandingPageManager");
		if (!IsComponentActive(component))
		{
			return BridgeResponse.Failure("Arena landing page is not visible.");
		}
		bool flag3 = IsUndergroundArenaSelected(component);
		if (flag3 == flag)
		{
			return BridgeResponse.Success(new
			{
				switched = false,
				mode = (flag3 ? "Underground" : "Normal"),
				method = "already selected"
			});
		}
		if (!IsArenaSceneReady(component))
		{
			return BridgeResponse.Failure("Arena mode switch requires a loaded scene.");
		}
		if (flag && ((!ReadUndergroundArenaUnlocked()) ?? true))
		{
			return BridgeResponse.Failure("Underground Arena is locked or unlock state is unavailable.");
		}
		if (TryInvokeZeroArgMethod(component, "ToggleUndergroundState", out var methodName, out var error))
		{
			bool flag4 = IsUndergroundArenaSelected(component);
			if (flag4 != flag)
			{
				return BridgeResponse.Failure("Arena mode switch was not confirmed by the game.");
			}
			return BridgeResponse.Success(new
			{
				switched = true,
				mode = (flag4 ? "Underground" : "Normal"),
				method = methodName
			});
		}
		return BridgeResponse.Failure(error);
	}

	private static BridgeResponse ArenaClickPlay(BridgeRequest request)
	{
		if (GetBool(request.ArgumentsJson, "stopAfterUndergroundUnlocked", defaultValue: false) && (ReadUndergroundArenaUnlocked() ?? true))
		{
			return BridgeResponse.Failure("Arena entry paused until the unlock stop condition is checked.");
		}
		if (GetBool(request.ArgumentsJson, "spendAllGold", defaultValue: false) && (!TryReadGoldBalance(out var gold, out var available, out var _) || !available || gold >= 150))
		{
			return BridgeResponse.Failure("Arena entry paused until all affordable tickets are purchased.");
		}
		Component component = FindArenaSingletonComponent("ArenaLandingPageManager");
		if (!IsComponentActive(component))
		{
			return BridgeResponse.Failure("Arena landing page is not visible.");
		}
		bool flag = IsUndergroundArenaSelected(component);
		Component component2 = ReadMember(component, flag ? "m_undergroundLandingPage" : "m_normalLandingPage") as Component;
		if (!IsComponentActive(component2))
		{
			return BridgeResponse.Failure("Selected Arena landing page is unavailable.");
		}
		if (!IsArenaSceneReady(component))
		{
			return BridgeResponse.Failure("Arena scene is still loading or transitioning.");
		}
		GameObject gameObject = ReadGameObjectMember(component2, "m_playButtonActiveRun");
		GameObject gameObject2 = ReadGameObjectMember(component2, "m_playButtonNoActiveRun");
		GameObject gameObject3;
		if (gameObject != null && gameObject.activeInHierarchy)
		{
			gameObject3 = gameObject;
		}
		else
		{
			gameObject3 = ((gameObject2 != null && gameObject2.activeInHierarchy) ? gameObject2 : null);
		}
		if (!IsArenaPlayButtonEnabled(gameObject3))
		{
			return BridgeResponse.Failure("Arena play button is not actionable.");
		}
		bool flag2 = (object)gameObject3 == gameObject;
		string text = InvokeMethodWithSingleBool(InvokeStaticNoArg("DraftManager", "Get"), "GetArenaState", flag)?.ToString() ?? "";
		if (GetBool(request.ArgumentsJson, "dryRun", defaultValue: false))
		{
			return BridgeResponse.Success(new
			{
				clicked = false,
				dryRun = true,
				hasActiveRun = flag2,
				mode = (flag ? "Underground" : "Normal"),
				arenaState = text,
				target = Describe(gameObject3, includeComponents: true)
			});
		}
		if (flag2 && text.Equals("DRAFTING", StringComparison.OrdinalIgnoreCase))
		{
			Component component3 = FindArenaSingletonComponent("DraftDisplay");
			string error = "";
			string methodName = "";
			string methodName2 = "";
			string methodName3 = "";
			bool flag3 = TryInvokeSingleArgMethod(component, "HandleArenaLandingPageEvent", "MOVETO_DRAFTING", out methodName, out error);
			bool flag4 = IsComponentActive(component3) && TryInvokeSingleArgMethod(component3, "BroadcastArenaLandingPageManagerEvent", "START_DRAFTINGPAGE", out methodName2, out error);
			bool flag5 = IsComponentActive(component3) && TryInvokeZeroArgMethod(component3, "OnMoveFromLanding", out methodName3, out error);
			if (flag3 & flag4 & flag5)
			{
				return BridgeResponse.Success(new
				{
					clicked = true,
					hasActiveRun = flag2,
					mode = (flag ? "Underground" : "Normal"),
					arenaState = text,
					semanticEvent = "MOVETO_DRAFTING",
					method = methodName + "+" + methodName2 + "+" + methodName3
				});
			}
		}
		string text2;
		if (flag2)
		{
			if (text.Equals("DRAFTING", StringComparison.OrdinalIgnoreCase))
			{
				text2 = "MOVETO_DRAFTING";
			}
			else
			{
				text2 = (text.Equals("MIDRUN", StringComparison.OrdinalIgnoreCase) ? "CODE_FIND_GAME" : "");
			}
		}
		else
		{
			text2 = "SPEND_TICKET";
		}
		string error2 = "";
		if (!string.IsNullOrWhiteSpace(text2) && TryInvokeSingleArgMethod(component, "HandleArenaLandingPageEvent", text2, out var methodName4, out error2))
		{
			return BridgeResponse.Success(new
			{
				clicked = true,
				hasActiveRun = flag2,
				mode = (flag ? "Underground" : "Normal"),
				arenaState = text,
				semanticEvent = text2,
				method = methodName4
			});
		}
		GameObject gameObject4 = (from item in gameObject3.GetComponentsInChildren<Transform>(includeInactive: true)
			where item != null && item.gameObject.activeInHierarchy && item.gameObject.name.Equals("Clickable", StringComparison.Ordinal)
			select item.gameObject).FirstOrDefault((GameObject item) => FindComponentByName(item, "PegUIElement") != null);
		GameObject gameObject5;
		string text3;
		if (gameObject4 != null)
		{
			gameObject5 = gameObject4;
			text3 = TryInvokePegUiClick(gameObject5) ?? TryInvokeCommonClickMethod(gameObject5);
			if (string.IsNullOrWhiteSpace(text3))
			{
				SendCommonClickMessages(gameObject5);
				text3 = "SendMessage click sequence";
			}
		}
		else
		{
			Component component4 = FindComponentByName(gameObject3, "PegUIElement") ?? FindComponentByName(gameObject3, "Clickable");
			gameObject5 = ((component4 == null) ? gameObject3 : component4.gameObject);
			text3 = TryInvokePegUiClick(gameObject5) ?? TryInvokeCommonClickMethod(gameObject5);
			if (string.IsNullOrWhiteSpace(text3))
			{
				SendCommonClickMessages(gameObject5);
				text3 = "SendMessage click sequence";
			}
		}
		return BridgeResponse.Success(new
		{
			clicked = true,
			hasActiveRun = flag2,
			mode = (flag ? "Underground" : "Normal"),
			arenaState = text,
			semanticError = (string.IsNullOrWhiteSpace(text2) ? "" : error2),
			method = text3,
			target = Describe(gameObject5, includeComponents: false)
		});
	}

	private static BridgeResponse ArenaDismissRewardListPopup()
	{
		Component component = FindArenaSingletonComponent("ArenaLandingPageManager");
		if (!IsComponentActive(component))
		{
			return BridgeResponse.Failure("Arena landing page is not visible.");
		}
		bool flag = IsUndergroundArenaSelected(component);
		string text = (flag ? "/ArenaLandingPage_ControllerWidget(Clone)/ArenaRewardListPopup_Underground/ArenaRewardListPopup" : "/ArenaLandingPage_ControllerWidget(Clone)/ArenaRewardListPopup_Normal/ArenaRewardListPopup");
		GameObject gameObject = ResolveObject(Selector.From("{\"path\":\"" + text + "\"}"));
		string[] source = ((gameObject == null) ? Array.Empty<string>() : ReadOwnVisualControllerStates(gameObject.transform));
		if (gameObject == null || !gameObject.activeInHierarchy || source.Any((string state) => state.Equals("HIDE", StringComparison.OrdinalIgnoreCase)))
		{
			return BridgeResponse.Success(new
			{
				dismissed = false,
				mode = (flag ? "Underground" : "Normal"),
				reason = "reward list popup is not visible"
			});
		}
		string text2 = (flag ? "/ArenaRewardListPopup_Underground/ArenaRewardListPopup/TrayController/MaskedArea/Frame/Frame_mesh/Frame_bottom/OKButton/Button_Framed/Button_Framed/ButtonFramed" : "/ArenaRewardListPopup_Normal/ArenaRewardListPopup/TrayController/MaskedArea/Frame/Frame_mesh/Frame_bottom/OKButton/Button_Framed/Button_Framed/ButtonFramed");
		GameObject gameObject2 = ResolveObject(Selector.From("{\"name\":\"ButtonFramed\",\"pathContains\":\"" + text2 + "\"}"));
		if (gameObject2 == null || !gameObject2.activeInHierarchy)
		{
			return BridgeResponse.Failure("Arena reward list OK button is unavailable.");
		}
		string text3 = TryInvokePegUiPressRelease(gameObject2);
		if (string.IsNullOrWhiteSpace(text3))
		{
			return BridgeResponse.Failure("Arena reward list OK button internal callback is unavailable.");
		}
		return BridgeResponse.Success(new
		{
			dismissed = true,
			mode = (flag ? "Underground" : "Normal"),
			method = text3,
			target = Describe(gameObject2, includeComponents: false)
		});
	}

	private static BridgeResponse ArenaRetire(BridgeRequest request)
	{
		object obj = InvokeStaticNoArg("DraftManager", "Get");
		Component component = FindArenaSingletonComponent("DraftDisplay");
		if (obj == null || !IsComponentActive(component))
		{
			return BridgeResponse.Failure("Arena retire is unavailable.");
		}
		object obj2 = InvokeNoArg(obj, "IsUnderground");
		bool flag = default;
		int num;
		if (obj2 is bool)
		{
			flag = (bool)obj2;
			num = 1;
		}
		else
		{
			num = 0;
		}
		bool flag2 = (byte)((uint)num & (flag ? 1u : 0u)) != 0;
		obj2 = InvokeMethodWithSingleBool(obj, "HasCurrentlyActiveRun", flag2);
		bool flag3 = default;
		int num2;
		if (obj2 is bool)
		{
			flag3 = (bool)obj2;
			num2 = 1;
		}
		else
		{
			num2 = 0;
		}
		int num3 = num2 & (flag3 ? 1 : 0);
		string arenaState = InvokeMethodWithSingleBool(obj, "GetArenaState", flag2)?.ToString() ?? "";
		if (num3 == 0)
		{
			return BridgeResponse.Failure("There is no active Arena run to retire.");
		}
		if (GetBool(request.ArgumentsJson, "dryRun", defaultValue: false))
		{
			return BridgeResponse.Success(new
			{
				retired = false,
				dryRun = true,
				mode = (flag2 ? "Underground" : "Normal"),
				arenaState = arenaState
			});
		}
		MethodInfo methodInfo = component.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
		{
			if (!string.Equals(item.Name, "OnRetirePopupResponse", StringComparison.Ordinal))
			{
				return false;
			}
			ParameterInfo[] parameters = item.GetParameters();
			return parameters.Length == 2 && parameters[0].ParameterType.IsEnum && parameters[1].ParameterType == typeof(object);
		});
		if (methodInfo == null)
		{
			return BridgeResponse.Failure("DraftDisplay.OnRetirePopupResponse(confirm, object) is unavailable.");
		}
		try
		{
			object obj3 = Enum.ToObject(methodInfo.GetParameters()[0].ParameterType, 1);
			methodInfo.Invoke(component, new object[2] { obj3, null });
			return BridgeResponse.Success(new
			{
				retired = true,
				mode = (flag2 ? "Underground" : "Normal"),
				arenaState = arenaState,
				method = component.GetType().Name + "." + methodInfo.Name + "(AlertPopup.Response.CONFIRM,null)"
			});
		}
		catch (Exception exception)
		{
			return BridgeResponse.Failure("Arena retire failed: " + UnwrapReflectionException(exception).Message);
		}
	}

	private static BridgeResponse ArenaReturnToLanding()
	{
		Component component = FindArenaSingletonComponent("DraftDisplay");
		if (!IsComponentActive(component))
		{
			return BridgeResponse.Failure("Arena draft screen is unavailable.");
		}
		MethodInfo methodInfo = component.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo method) => method.GetParameters().Length == 0 && (string.Equals(method.Name, "BackButtonPress", StringComparison.Ordinal) || string.Equals(method.Name, "OnNavigateBack", StringComparison.Ordinal)));
		if (methodInfo == null)
		{
			return BridgeResponse.Failure("DraftDisplay.BackButtonPress/OnNavigateBack is unavailable.");
		}
		try
		{
			methodInfo.Invoke(component, null);
			return BridgeResponse.Success(new
			{
				returned = true,
				method = component.GetType().Name + "." + methodInfo.Name + "()"
			});
		}
		catch (Exception exception)
		{
			return BridgeResponse.Failure("Arena return to landing failed: " + UnwrapReflectionException(exception).Message);
		}
	}

	private static BridgeResponse ArenaPurchaseTickets(BridgeRequest request)
	{
		Component component = FindArenaSingletonComponent("ArenaLandingPageManager");
		if (!IsComponentActive(component) || !IsArenaSceneReady(component))
		{
			return BridgeResponse.Failure("Arena landing page is not visible.");
		}
		bool flag = IsUndergroundArenaSelected(component);
		int num = ReadArenaTicketCount(ReadMember(component, flag ? "m_undergroundLandingPage" : "m_normalLandingPage") as Component);
		if (num < 0)
		{
			return BridgeResponse.Failure("Arena ticket balance is unavailable.");
		}
		int num2 = ((!flag) ? 1 : 2);
		int num3 = Math.Max(0, num2 - num);
		bool flag2 = GetBool(request.ArgumentsJson, "spendAllGold", defaultValue: false);
		if (!flag2 && num3 == 0)
		{
			return BridgeResponse.Success(new
			{
				purchased = false,
				changed = false,
				reason = "enough tickets",
				ticketsOwned = num,
				ticketsRequired = num2
			});
		}
		int num4 = GetInt(request.ArgumentsJson, "quantity", num3);
		if (num4 < 1 || num4 > (flag2 ? 1 : num3))
		{
			return BridgeResponse.Failure($"Arena ticket purchase quantity must be between 1 and the deficit ({num3}).");
		}
		if (!TryReadGoldBalance(out var gold, out var available, out var reason) || !available)
		{
			return BridgeResponse.Failure("Gold balance is unavailable: " + reason);
		}
		int num5 = num4 * 150;
		if (num5 > GetInt(request.ArgumentsJson, "maximumGold", int.MaxValue))
		{
			return BridgeResponse.Failure("Arena ticket cost exceeds the reserved gold budget.");
		}
		if (gold < num5)
		{
			return BridgeResponse.Failure($"Not enough gold for Arena tickets: need {num5}, have {gold}.");
		}
		int num6 = num4;
		object obj = InvokeStaticNoArg("StoreManager", "Get");
		Type type = FindLoadedType("BuyPmtProductEventArgs") ?? FindLoadedType("BuyProductEventArgs");
		if (obj == null || type == null)
		{
			return BridgeResponse.Failure("Arena ticket store services are unavailable.");
		}
		try
		{
			ConstructorInfo constructorInfo = type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((ConstructorInfo item) =>
			{
				ParameterInfo[] parameters = item.GetParameters();
				return parameters.Length == 4 && parameters[0].ParameterType == typeof(long) && parameters[1].ParameterType.IsEnum && parameters[2].ParameterType == typeof(int) && parameters[3].ParameterType == typeof(bool);
			});
			if (constructorInfo == null)
			{
				return BridgeResponse.Failure(type.Name + "(long, CurrencyType, int, bool) is unavailable.");
			}
			object obj2 = Enum.Parse(constructorInfo.GetParameters()[1].ParameterType, "GOLD", ignoreCase: true);
			object buyArgs = constructorInfo.Invoke(new object[4] { 327L, obj2, num6, false });
			MethodInfo methodInfo = obj.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
			{
				if (!string.Equals(item.Name, "StartStoreBuy", StringComparison.Ordinal))
				{
					return false;
				}
				ParameterInfo[] parameters = item.GetParameters();
				return parameters.Length == 1 && parameters[0].ParameterType.IsInstanceOfType(buyArgs);
			});
			if (methodInfo == null)
			{
				return BridgeResponse.Failure("StoreManager.StartStoreBuy is unavailable.");
			}
			methodInfo.Invoke(obj, new object[1] { buyArgs });
			return BridgeResponse.Success(new
			{
				purchased = true,
				quantity = num6,
				ticketsOwned = num,
				ticketsRequired = num2,
				gold = gold,
				goldRequired = num5,
				productId = 327,
				currency = "GOLD",
				showPurchaseAuth = false,
				method = obj.GetType().Name + "." + methodInfo.Name + "(" + type.Name + ")"
			});
		}
		catch (Exception exception)
		{
			return BridgeResponse.Failure("Arena ticket purchase request failed: " + UnwrapReflectionException(exception).Message);
		}
	}

	private static object BuildArenaDraftState()
	{
		Component component = FindArenaSingletonComponent("DraftDisplay");
		object obj = InvokeStaticNoArg("DraftManager", "Get");
		List<object> list = new List<object>();
		int num = 0;
		if (ReadMember(component, "m_choices") is IEnumerable enumerable)
		{
			int num2 = 0;
			foreach (object item in enumerable)
			{
				num2++;
				if (num2 == 1)
				{
					num = RuntimeHelpers.GetHashCode(item);
				}
				string[] packageCards = ReadStringItems(ReadMember(item, "m_packageCardIds"));
				string[] sideboardCards = ReadStringItems(ReadMember(item, "m_sideboardCardIds"));
				Component component2 = ReadMember(item, "m_actor") as Component;
				list.Add(new
				{
					index = num2,
					cardId = (ReadMember(item, "m_cardID")?.ToString() ?? ""),
					premium = (ReadMember(item, "m_premium")?.ToString() ?? ""),
					packageCards = packageCards,
					sideboardCards = sideboardCards,
					actorReady = (component2 != null),
					valid = (component != null && TryInvokeIntArgBool(component, "IsChoiceValid", num2))
				});
			}
		}
		object instance = InvokeNoArg(obj, "GetDraftDeck");
		List<object> list2 = new List<object>();
		List<object> list3 = new List<object>();
		if (InvokeNoArg(InvokeNoArg(obj, "GetBaseDraftDeck"), "GetSlots") is IEnumerable enumerable2)
		{
			foreach (object item2 in enumerable2)
			{
				if (item2 != null)
				{
					list3.Add(new
					{
						cardId = ReadFirstText(item2, "get_CardID", "CardID", "m_cardId"),
						count = ReadIntValue(ReadMember(item2, "Count"), 0),
						isNew = false
					});
				}
			}
		}
		List<object> list4 = new List<object>();
		if (InvokeNoArg(InvokeNoArg(obj, "GetRedraftDeck"), "GetSlots") is IEnumerable enumerable3)
		{
			foreach (object item3 in enumerable3)
			{
				if (item3 != null)
				{
					list4.Add(new
					{
						cardId = ReadFirstText(item3, "get_CardID", "CardID", "m_cardId"),
						count = ReadIntValue(ReadMember(item3, "Count"), 0),
						isNew = true
					});
				}
			}
		}
		object obj3;
		if (InvokeNoArg(instance, "GetSlots") is IEnumerable enumerable4)
		{
			bool flag = default;
			foreach (object item4 in enumerable4)
			{
				if (item4 != null)
				{
					int[] premiumCounts = ReadArenaPremiumCounts(item4);
					string cardId = ReadFirstText(item4, "get_CardID", "CardID", "m_cardId");
					object instance2 = InvokeNoArg(item4, "GetEntityDef");
					int index = ReadIntValue(ReadMember(item4, "Index"), -1);
					string? obj2 = InvokeNoArg(instance2, "GetName")?.ToString() ?? "";
					int count = ReadIntValue(ReadMember(item4, "Count"), 0);
					obj3 = ReadMember(item4, "IsNew");
					int num3;
					if (obj3 is bool)
					{
						flag = (bool)obj3;
						num3 = 1;
					}
					else
					{
						num3 = 0;
					}
					list2.Add(new
					{
						index = index,
						cardId = cardId,
						name = obj2,
						count = count,
						isNew = ((byte)((uint)num3 & (flag ? 1u : 0u)) != 0),
						premiumCounts = premiumCounts
					});
				}
			}
		}
		obj3 = InvokeNoArg(component, "DraftAnimationIsComplete");
		bool flag2 = default;
		int num4;
		if (obj3 is bool)
		{
			flag2 = (bool)obj3;
			num4 = 1;
		}
		else
		{
			num4 = 0;
		}
		bool flag3 = (byte)((uint)num4 & (flag2 ? 1u : 0u)) != 0;
		obj3 = ReadMember(component, "m_isHandlingChoiceDisplay");
		bool flag4 = default;
		int num5;
		if (obj3 is bool)
		{
			flag4 = (bool)obj3;
			num5 = 1;
		}
		else
		{
			num5 = 0;
		}
		bool flag5 = (byte)((uint)num5 & (flag4 ? 1u : 0u)) != 0;
		obj3 = ReadMember(component, "m_areDraftCardsBeingShown");
		bool flag6 = default;
		int num6;
		if (obj3 is bool)
		{
			flag6 = (bool)obj3;
			num6 = 1;
		}
		else
		{
			num6 = 0;
		}
		bool flag7 = (byte)((uint)num6 & (flag6 ? 1u : 0u)) != 0;
		string slotType = InvokeNoArg(obj, "GetSlotType")?.ToString() ?? "";
		obj3 = InvokeNoArg(obj, "IsUnderground");
		bool flag8 = default;
		int num7;
		if (obj3 is bool)
		{
			flag8 = (bool)obj3;
			num7 = 1;
		}
		else
		{
			num7 = 0;
		}
		string arenaState = InvokeMethodWithSingleBool(obj, "GetArenaState", (byte)((uint)num7 & (flag8 ? 1u : 0u)) != 0)?.ToString() ?? "";
		bool ready = IsComponentActive(component) && obj != null;
		int choiceSetId = num;
		bool managerReady = obj != null;
		bool draftVisible = IsComponentActive(component);
		string? mode = InvokeNoArg(component, "GetDraftMode")?.ToString() ?? "";
		obj3 = InvokeNoArg(obj, "IsRedrafting");
		bool flag9 = default;
		int num8;
		if (obj3 is bool)
		{
			flag9 = (bool)obj3;
			num8 = 1;
		}
		else
		{
			num8 = 0;
		}
		int slot = ReadIntValue((((uint)num8 & (flag9 ? 1u : 0u)) != 0) ? InvokeNoArg(obj, "GetRedraftSlot") : InvokeNoArg(obj, "GetSlot"), -1);
		obj3 = InvokeNoArg(obj, "IsUnderground");
		bool flag10 = default;
		int num9;
		if (obj3 is bool)
		{
			flag10 = (bool)obj3;
			num9 = 1;
		}
		else
		{
			num9 = 0;
		}
		int isUnderground = num9 & (flag10 ? 1 : 0);
		obj3 = InvokeNoArg(obj, "IsRedrafting");
		bool flag11 = default;
		int num10;
		if (obj3 is bool)
		{
			flag11 = (bool)obj3;
			num10 = 1;
		}
		else
		{
			num10 = 0;
		}
		int isRedrafting = num10 & (flag11 ? 1 : 0);
		bool animationComplete = flag3;
		bool handlingChoiceDisplay = flag5;
		bool cardsBeingShown = flag7;
		bool readyToPick = (((list.Count > 0) & flag3) && !flag5) & flag7;
		int deckCardCount = ReadIntValue(InvokeNoArg(instance, "GetTotalCardCount"), -1);
		int deckMaxCardCount = ReadIntValue(InvokeNoArg(instance, "GetMaxCardCount"), -1);
		string? deckId = ReadMember(instance, "ID")?.ToString() ?? "";
		string? heroCardId = ReadMember(instance, "HeroCardID")?.ToString() ?? "";
		string? heroPowerCardId = ReadMember(instance, "HeroPowerCardID")?.ToString() ?? "";
		string? battleTag = InvokeNoArg(InvokeNoArg(InvokeStaticNoArg("BnetPresenceMgr", "Get"), "GetMyPlayer"), "GetBattleTag")?.ToString() ?? "";
		obj3 = InvokeNoArg(obj, "IsUnderground");
		int wins = ReadIntValue(InvokeMethodWithSingleBool(obj, "GetCurrentWins", obj3 is bool && (bool)obj3), 0);
		obj3 = InvokeNoArg(obj, "IsUnderground");
		return new
		{
			ready = ready,
			choiceSetId = choiceSetId,
			managerReady = managerReady,
			draftVisible = draftVisible,
			mode = mode,
			slotType = slotType,
			slot = slot,
			arenaState = arenaState,
			isUnderground = ((byte)isUnderground != 0),
			isRedrafting = ((byte)isRedrafting != 0),
			animationComplete = animationComplete,
			handlingChoiceDisplay = handlingChoiceDisplay,
			cardsBeingShown = cardsBeingShown,
			readyToPick = readyToPick,
			deckCardCount = deckCardCount,
			deckMaxCardCount = deckMaxCardCount,
			deckId = deckId,
			heroCardId = heroCardId,
			heroPowerCardId = heroPowerCardId,
			battleTag = battleTag,
			wins = wins,
			losses = ReadIntValue(InvokeMethodWithSingleBool(obj, "GetCurrentLosses", obj3 is bool && (bool)obj3), 0),
			deckCards = list2,
			redraftCards = list4,
			baseDeckCards = list3,
			choices = list
		};
	}

	private BridgeResponse ArenaDraftPick(BridgeRequest request)
	{
		int num = GetInt(request.ArgumentsJson, "index", 0);
		Component component = FindArenaSingletonComponent("DraftDisplay");
		object obj = InvokeStaticNoArg("DraftManager", "Get");
		if (!IsComponentActive(component) || obj == null)
		{
			return BridgeResponse.Failure("Arena draft screen is unavailable.");
		}
		if (num <= 0 || !(ReadMember(component, "m_choices") is IEnumerable source))
		{
			return BridgeResponse.Failure("A positive Arena draft choice index is required.");
		}
		object[] array = source.Cast<object>().ToArray();
		int num2 = GetInt(request.ArgumentsJson, "expectedChoiceSetId", 0);
		if (num2 != 0 && (array.Length == 0 || RuntimeHelpers.GetHashCode(array[0]) != num2))
		{
			return BridgeResponse.Failure("Arena choices changed; discard the old recommendation.");
		}
		if (num > array.Length || !TryInvokeIntArgBool(component, "IsChoiceValid", num))
		{
			return BridgeResponse.Failure("The requested Arena draft choice is not valid.");
		}
		object obj2 = InvokeNoArg(component, "DraftAnimationIsComplete");
		if (obj2 is bool && (bool)obj2)
		{
			obj2 = ReadMember(component, "m_isHandlingChoiceDisplay");
			bool flag = default;
			int num3;
			if (obj2 is bool)
			{
				flag = (bool)obj2;
				num3 = 1;
			}
			else
			{
				num3 = 0;
			}
			if (((uint)num3 & (flag ? 1u : 0u)) == 0)
			{
				object obj3 = array[num - 1];
				string text = GetString(request.ArgumentsJson, "expectedCardId");
				if (!string.IsNullOrEmpty(text) && !string.Equals(text, ReadMember(obj3, "m_cardID")?.ToString(), StringComparison.Ordinal))
				{
					return BridgeResponse.Failure("Arena candidate changed; request a fresh recommendation.");
				}
				object selectedPremium = ReadMember(obj3, "m_premium");
				if (selectedPremium == null)
				{
					return BridgeResponse.Failure("The requested Arena draft premium is unavailable.");
				}
				try
				{
					MethodInfo methodInfo = obj.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
					{
						if (!string.Equals(item.Name, "MakeChoice", StringComparison.Ordinal))
						{
							return false;
						}
						ParameterInfo[] parameters = item.GetParameters();
						return parameters.Length == 4 && parameters[0].ParameterType == typeof(int) && parameters[1].ParameterType.IsInstanceOfType(selectedPremium);
					});
					if (methodInfo == null)
					{
						return BridgeResponse.Failure("DraftManager.MakeChoice is unavailable.");
					}
					List<int> list = new List<int>();
					if (ReadMember(obj3, "m_packageCardPremiums") is IEnumerable enumerable)
					{
						foreach (object item in enumerable)
						{
							list.Add(ReadIntValue(item, 0));
						}
					}
					string text2 = InvokeNoArg(obj, "GetSlotType")?.ToString() ?? "";
					if (list.Count > 0 || TryInvokeIntArgBool(component, "DoesChoiceHavePackageCards", num))
					{
						methodInfo.Invoke(obj, new object[4] { num, selectedPremium, list, true });
						return BridgeResponse.Success(new
						{
							picked = true,
							index = num,
							cardId = (ReadMember(obj3, "m_cardID")?.ToString() ?? ""),
							premium = selectedPremium.ToString(),
							packagePremiums = list,
							slotType = text2,
							method = obj.GetType().Name + "." + methodInfo.Name + "(int,TAG_PREMIUM,List<int>,true)"
						});
					}
					bool flag2 = text2.Equals("DRAFT_SLOT_HERO", StringComparison.OrdinalIgnoreCase) || text2.Equals("DRAFT_SLOT_HERO_POWER", StringComparison.OrdinalIgnoreCase);
					Component component2 = ResolveArenaDraftCardVisual(obj3);
					if (!IsComponentActive(component2))
					{
						if (flag2)
						{
							return BridgeResponse.Failure("The requested Arena hero visual is unavailable.");
						}
						methodInfo.Invoke(obj, new object[4] { num, selectedPremium, list, false });
						return BridgeResponse.Success(new
						{
							picked = true,
							index = num,
							cardId = (ReadMember(obj3, "m_cardID")?.ToString() ?? ""),
							premium = selectedPremium.ToString(),
							packagePremiums = list,
							slotType = text2,
							method = obj.GetType().Name + "." + methodInfo.Name + "(int,TAG_PREMIUM,List<int>,false)"
						});
					}
					InvokeNoArg(component2, "ChooseThisCard");
					if (flag2)
					{
						StartCoroutine(ConfirmArenaHeroChoice(component, component2));
					}
					else
					{
						obj2 = ReadMember(component2, "m_chosen");
						if (!(obj2 is bool) || !(bool)obj2)
						{
							return BridgeResponse.Failure("The Arena draft card did not accept the native selection callback.");
						}
					}
					return BridgeResponse.Success(new
					{
						picked = true,
						index = num,
						cardId = (ReadMember(obj3, "m_cardID")?.ToString() ?? ""),
						premium = selectedPremium.ToString(),
						packagePremiums = list,
						slotType = text2,
						confirmationPending = flag2,
						method = (flag2 ? (component2.GetType().Name + ".ChooseThisCard()+DraftDisplay.ClickConfirmButton()") : (component2.GetType().Name + ".ChooseThisCard()"))
					});
				}
				catch (Exception exception)
				{
					return BridgeResponse.Failure("Arena draft choice failed: " + UnwrapReflectionException(exception).Message);
				}
			}
		}
		return BridgeResponse.Failure("Arena draft choices are still animating.");
	}

	private static Component ResolveArenaDraftCardVisual(object choice)
	{
		Component component = ReadMember(choice, "m_actor") as Component;
		Type type = FindLoadedType("DraftCardVisual");
		if (!IsComponentActive(component) || type == null)
		{
			return null;
		}
		Component component2 = (InvokeNoArg(component, "GetCollider") as Component)?.gameObject?.GetComponent(type) ?? component.gameObject?.GetComponent(type);
		if (component2 != null)
		{
			return component2;
		}
		return component.GetComponentsInChildren(type, includeInactive: true).OfType<Component>().FirstOrDefault(IsComponentActive) ?? component.GetComponentsInParent(type, includeInactive: true).OfType<Component>().FirstOrDefault(IsComponentActive);
	}

	private static IEnumerator ConfirmArenaHeroChoice(Component display, Component draftCardVisual)
	{
		bool chosen = default;
		for (int attempt = 0; attempt < 50; attempt++)
		{
			yield return new WaitForSecondsRealtime(0.1f);
			if (!IsComponentActive(display) || !IsComponentActive(draftCardVisual))
			{
				break;
			}
			object obj = ReadMember(draftCardVisual, "m_chosen");
			int num;
			if (obj is bool)
			{
				chosen = (bool)obj;
				num = 1;
			}
			else
			{
				num = 0;
			}
			if (((uint)num & (chosen ? 1u : 0u)) != 0)
			{
				break;
			}
			if (ReadMember(display, "m_zoomedHero") != null)
			{
				InvokeNoArg(display, "ClickConfirmButton");
			}
		}
	}

	private static BridgeResponse ArenaRecoverDraftStart(BridgeRequest request)
	{
		object obj = InvokeStaticNoArg("DraftManager", "Get");
		if (obj == null)
		{
			return BridgeResponse.Failure("Arena draft manager is unavailable.");
		}
		object obj2 = InvokeNoArg(obj, "IsUnderground");
		bool flag = default;
		int num;
		if (obj2 is bool)
		{
			flag = (bool)obj2;
			num = 1;
		}
		else
		{
			num = 0;
		}
		bool flag2 = (byte)((uint)num & (flag ? 1u : 0u)) != 0;
		string text = InvokeMethodWithSingleBool(obj, "GetArenaState", flag2)?.ToString() ?? "";
		if (!text.Equals("DRAFTING", StringComparison.OrdinalIgnoreCase) && !text.Equals("REDRAFTING", StringComparison.OrdinalIgnoreCase))
		{
			return BridgeResponse.Failure("Arena draft choices cannot be reloaded in state " + text + ".");
		}
		IEnumerable obj3 = ReadMember(FindArenaSingletonComponent("DraftDisplay"), "m_choices") as IEnumerable;
		object[] array = ((obj3 != null) ? obj3.Cast<object>().ToArray() : null) ?? Array.Empty<object>();
		bool flag3 = GetBool(request.ArgumentsJson, "force", defaultValue: false);
		if (array.Length != 0 && !flag3)
		{
			return BridgeResponse.Success(new
			{
				requested = false,
				choiceCount = array.Length,
				arenaState = text,
				method = "choices-already-present"
			});
		}
		object obj4 = InvokeStaticNoArg("Network", "Get");
		MethodInfo methodInfo = obj4?.GetType().GetMethod("RequestDraftChoicesAndContents", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new Type[1] { typeof(bool) }, null);
		if (obj4 == null || methodInfo == null)
		{
			return BridgeResponse.Failure("Network.RequestDraftChoicesAndContents(bool) is unavailable.");
		}
		try
		{
			methodInfo.Invoke(obj4, new object[1] { flag2 });
			return BridgeResponse.Success(new
			{
				requested = true,
				force = flag3,
				arenaState = text,
				isUnderground = flag2,
				method = $"{obj4.GetType().Name}.{methodInfo.Name}({flag2})"
			});
		}
		catch (Exception exception)
		{
			return BridgeResponse.Failure("Arena draft choice reload failed: " + UnwrapReflectionException(exception).Message);
		}
	}

	private static BridgeResponse ArenaRecoverDraftChoices()
	{
		Component component = FindArenaSingletonComponent("DraftDisplay");
		object obj = InvokeStaticNoArg("DraftManager", "Get");
		if (!IsComponentActive(component) || obj == null)
		{
			return BridgeResponse.Failure("Arena draft screen is unavailable.");
		}
		object rawChoices = ReadMember(component, "m_choices");
		IEnumerable obj2 = rawChoices as IEnumerable;
		object[] array = ((obj2 != null) ? obj2.Cast<object>().ToArray() : null) ?? Array.Empty<object>();
		if (rawChoices == null || array.Length == 0)
		{
			return BridgeResponse.Failure("Arena draft choices are unavailable.");
		}
		FieldInfo field = component.GetType().GetField("m_isHandlingChoiceDisplay", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		MethodInfo method = component.GetType().GetMethod("StartDisplayChoicesCoroutine", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
		if (field == null || method == null)
		{
			return BridgeResponse.Failure("Arena draft choice display recovery members are unavailable.");
		}
		try
		{
			object value = field.GetValue(component);
			bool flag = default;
			int num;
			if (value is bool)
			{
				flag = (bool)value;
				num = 1;
			}
			else
			{
				num = 0;
			}
			bool wasHandling = (byte)((uint)num & (flag ? 1u : 0u)) != 0;
			bool flag2 = array.All((object choice) => IsComponentActive(ReadMember(choice, "m_actor") as Component));
			value = InvokeNoArg(component, "DraftAnimationIsComplete");
			bool flag3 = default;
			int num2;
			if (value is bool)
			{
				flag3 = (bool)value;
				num2 = 1;
			}
			else
			{
				num2 = 0;
			}
			bool flag4 = (byte)((uint)num2 & (flag3 ? 1u : 0u)) != 0;
			value = ReadMember(component, "m_areDraftCardsBeingShown");
			bool flag5 = default;
			int num3;
			if (value is bool)
			{
				flag5 = (bool)value;
				num3 = 1;
			}
			else
			{
				num3 = 0;
			}
			bool flag6 = (byte)((uint)num3 & (flag5 ? 1u : 0u)) != 0;
			field.SetValue(component, false);
			if (flag2 & flag4 & flag6)
			{
				return BridgeResponse.Success(new
				{
					recovered = true,
					wasHandling = wasHandling,
					choiceCount = array.Length,
					actorsReady = flag2,
					animationComplete = flag4,
					cardsBeingShown = flag6,
					method = component.GetType().Name + ".m_isHandlingChoiceDisplay=false"
				});
			}
			InvokeNoArg(component, "UpdateArenaDraftScreenDataModel");
			MethodInfo methodInfo = component.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo methodInfo2) => string.Equals(methodInfo2.Name, "AcceptNewChoices", StringComparison.Ordinal) && methodInfo2.GetParameters().Length == 1 && methodInfo2.GetParameters()[0].ParameterType.IsInstanceOfType(rawChoices));
			List<string> list = new List<string>();
			if (methodInfo != null)
			{
				methodInfo.Invoke(component, new object[1] { rawChoices });
				list.Add(methodInfo.Name + "(m_choices)");
			}
			method.Invoke(component, null);
			list.Add(method.Name + "()");
			return BridgeResponse.Success(new
			{
				recovered = true,
				wasHandling = wasHandling,
				choiceCount = array.Length,
				actorsReady = flag2,
				method = component.GetType().Name + ".UpdateArenaDraftScreenDataModel()+m_isHandlingChoiceDisplay=false+" + string.Join("+", list)
			});
		}
		catch (Exception exception)
		{
			return BridgeResponse.Failure("Arena draft choice display recovery failed: " + UnwrapReflectionException(exception).Message);
		}
	}

	private static BridgeResponse ArenaStartRedraft()
	{
		Component component = FindArenaSingletonComponent("DraftDisplay");
		object obj = InvokeStaticNoArg("DraftManager", "Get");
		if (!IsComponentActive(component) || obj == null)
		{
			return BridgeResponse.Failure("Arena redraft start is unavailable.");
		}
		object obj2 = InvokeNoArg(obj, "IsUnderground");
		bool flag = default;
		int num;
		if (obj2 is bool)
		{
			flag = (bool)obj2;
			num = 1;
		}
		else
		{
			num = 0;
		}
		bool flag2 = (byte)((uint)num & (flag ? 1u : 0u)) != 0;
		obj2 = InvokeNoArg(obj, "IsRedrafting");
		bool flag3 = default;
		int num2;
		if (obj2 is bool)
		{
			flag3 = (bool)obj2;
			num2 = 1;
		}
		else
		{
			num2 = 0;
		}
		bool flag4 = (byte)((uint)num2 & (flag3 ? 1u : 0u)) != 0;
		string text = InvokeMethodWithSingleBool(obj, "GetArenaState", flag2)?.ToString() ?? "";
		if (!flag2 || !flag4 || !text.Equals("MIDRUN_REDRAFT_PENDING", StringComparison.OrdinalIgnoreCase))
		{
			return BridgeResponse.Failure("Arena redraft cannot start in state " + text + ".");
		}
		obj2 = InvokeStaticNoArg("GameUtils", "IsAnyTransitionActive");
		bool flag5 = default;
		int num3;
		if (obj2 is bool)
		{
			flag5 = (bool)obj2;
			num3 = 1;
		}
		else
		{
			num3 = 0;
		}
		if (((uint)num3 & (flag5 ? 1u : 0u)) != 0)
		{
			return BridgeResponse.Failure("Arena redraft page transition is still active.");
		}
		MethodInfo method = component.GetType().GetMethod("TriggerRedraft", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new Type[1] { typeof(bool) }, null);
		if (method == null)
		{
			return BridgeResponse.Failure("Arena TriggerRedraft(bool) is unavailable.");
		}
		try
		{
			method.Invoke(component, new object[1] { false });
			return BridgeResponse.Success(new
			{
				advanced = true,
				arenaStateBefore = text,
				method = component.GetType().Name + "." + method.Name + "(false)"
			});
		}
		catch (Exception exception)
		{
			return BridgeResponse.Failure("Arena redraft start failed: " + UnwrapReflectionException(exception).Message);
		}
	}

	private static int[] ReadArenaPremiumCounts(object slot)
	{
		CollectionDeckSlot? deckSlot = slot as CollectionDeckSlot;
		if (deckSlot == null)
		{
			return Array.Empty<int>();
		}
		Type[] types = new Type[1] { typeof(TAG_PREMIUM) };
		MethodInfo? methodInfo = typeof(CollectionDeckSlot).GetMethod("GetCountAllVariants", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, types, null) ?? typeof(CollectionDeckSlot).GetMethod("GetCount", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, types, null);
		if (methodInfo == null || methodInfo.ReturnType != typeof(int))
		{
			return Array.Empty<int>();
		}
		int[] counts = new int[4];
		for (int i = 0; i < counts.Length; i++)
		{
			counts[i] = (int)methodInfo.Invoke(deckSlot, new object[1] { (TAG_PREMIUM)i });
		}
		return counts;
	}

	private static BridgeResponse ArenaRedraftRemove(BridgeRequest request)
	{
		string cardId = GetString(request.ArgumentsJson, "cardId");
		int num = GetInt(request.ArgumentsJson, "premium", -1);
		Component component = FindArenaSingletonComponent("DraftDisplay");
		object obj = InvokeStaticNoArg("DraftManager", "Get");
		if (!IsComponentActive(component) || obj == null || string.IsNullOrWhiteSpace(cardId))
		{
			return BridgeResponse.Failure("Arena redraft card removal is unavailable.");
		}
		object obj2 = InvokeNoArg(obj, "IsUnderground");
		bool flag = default;
		int num2;
		if (obj2 is bool)
		{
			flag = (bool)obj2;
			num2 = 1;
		}
		else
		{
			num2 = 0;
		}
		bool value = (byte)((uint)num2 & (flag ? 1u : 0u)) != 0;
		if (!string.Equals(InvokeMethodWithSingleBool(obj, "GetArenaState", value)?.ToString() ?? "", "EDITING_DECK", StringComparison.OrdinalIgnoreCase))
		{
			return BridgeResponse.Failure("Arena is not in the redraft deck-editing stage.");
		}
		IEnumerable obj3 = InvokeNoArg(InvokeNoArg(obj, "GetDraftDeck"), "GetSlots") as IEnumerable;
		object obj4 = ((obj3 != null) ? obj3.Cast<object>().FirstOrDefault((object slot) => string.Equals(ReadFirstText(slot, "get_CardID", "CardID", "m_cardId"), cardId, StringComparison.OrdinalIgnoreCase)) : null);
		if (obj4 == null)
		{
			return BridgeResponse.Failure("Arena redraft card " + cardId + " is not in the deck.");
		}
		int[] array = ReadArenaPremiumCounts(obj4);
		int num3 = ((num >= 0) ? num : Array.FindIndex(array, (int count) => count > 0));
		if (num3 < 0 || num3 >= array.Length || array[num3] <= 0)
		{
			return BridgeResponse.Failure("Arena redraft card " + cardId + " does not have the requested premium.");
		}
		MethodInfo methodInfo = component.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
		{
			if (!string.Equals(item.Name, "RemoveCardFromArenaDeck", StringComparison.Ordinal))
			{
				return false;
			}
			ParameterInfo[] parameters = item.GetParameters();
			return parameters.Length == 2 && parameters[0].ParameterType == typeof(string) && parameters[1].ParameterType.IsEnum;
		});
		if (methodInfo == null)
		{
			return BridgeResponse.Failure("DraftDisplay.RemoveCardFromArenaDeck is unavailable.");
		}
		try
		{
			object obj5 = Enum.ToObject(methodInfo.GetParameters()[1].ParameterType, num3);
			obj2 = methodInfo.Invoke(component, new object[2] { cardId, obj5 });
			bool flag2 = default;
			int num4;
			if (obj2 is bool)
			{
				flag2 = (bool)obj2;
				num4 = 1;
			}
			else
			{
				num4 = 0;
			}
			if (((uint)num4 & (flag2 ? 1u : 0u)) == 0)
			{
				return BridgeResponse.Failure("Arena redraft card " + cardId + " was not removed.");
			}
			return BridgeResponse.Success(new
			{
				removed = true,
				cardId = cardId,
				premium = obj5.ToString(),
				premiumIndex = num3,
				method = component.GetType().Name + "." + methodInfo.Name + "(string, premium)"
			});
		}
		catch (Exception exception)
		{
			return BridgeResponse.Failure("Arena redraft card removal failed: " + UnwrapReflectionException(exception).Message);
		}
	}

	private static BridgeResponse ArenaRedraftFinish()
	{
		Component component = FindArenaSingletonComponent("DraftDisplay");
		object obj = InvokeStaticNoArg("DraftManager", "Get");
		if (!IsComponentActive(component) || obj == null)
		{
			return BridgeResponse.Failure("Arena redraft completion is unavailable.");
		}
		object obj2 = InvokeNoArg(obj, "IsUnderground");
		bool flag = default;
		int num;
		if (obj2 is bool)
		{
			flag = (bool)obj2;
			num = 1;
		}
		else
		{
			num = 0;
		}
		bool value = (byte)((uint)num & (flag ? 1u : 0u)) != 0;
		string text = InvokeMethodWithSingleBool(obj, "GetArenaState", value)?.ToString() ?? "";
		object instance = InvokeNoArg(obj, "GetDraftDeck");
		int num2 = ReadIntValue(InvokeNoArg(instance, "GetTotalCardCount"), -1);
		int num3 = ReadIntValue(InvokeNoArg(instance, "GetMaxCardCount"), -1);
		if (!string.Equals(text, "EDITING_DECK", StringComparison.OrdinalIgnoreCase) || num2 < 0 || num2 != num3)
		{
			return BridgeResponse.Failure($"Arena redraft cannot finish in state {text} with deck {num2}/{num3}.");
		}
		try
		{
			MethodInfo method = component.GetType().GetMethod("OnEditDeckButtonReleased", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			if (method == null || method.GetParameters().Length != 0)
			{
				return BridgeResponse.Failure("DraftDisplay.OnEditDeckButtonReleased is unavailable.");
			}
			method.Invoke(component, null);
			return BridgeResponse.Success(new
			{
				finished = true,
				arenaState = text,
				deckCount = num2,
				maxCount = num3,
				method = component.GetType().Name + "." + method.Name + "()"
			});
		}
		catch (Exception exception)
		{
			return BridgeResponse.Failure("Arena redraft completion failed: " + UnwrapReflectionException(exception).Message);
		}
	}

	private static BridgeResponse ArenaAdvanceRewards()
	{
		Component component = FindArenaSingletonComponent("DraftDisplay");
		if (component == null)
		{
			return BridgeResponse.Failure("DraftDisplay is unavailable.");
		}
		Component component2 = (ReadMember(component, "m_rewardBoxesDisplay") as Component) ?? FindArenaSingletonComponent("RewardBoxesDisplay");
		if (component2 == null)
		{
			return BridgeResponse.Success(new
			{
				advanced = false,
				stage = "WaitingForRewardBoxes"
			});
		}
		Component component3 = ReadMember(component2, "m_DoneButton") as Component;
		Component component4 = ReadMember(component2, "m_BonusLootNextButton") as Component;
		bool flag = IsComponentActive(component3) || IsComponentActive(component4);
		bool flag2 = ReadMemberAsBool(component2, "m_doneButtonFinishedShown", defaultValue: false);
		try
		{
			if (component is DraftDisplay draftDisplay && ReadMember(draftDisplay, "m_rewardBoxesDisplay") == component2 && ReadMember(component2, "m_RewardObjects") == null && ReadMember(component2, "m_rewards") is IList { Count: >0 })
			{
				draftDisplay.HandleArenaDraftScreenEvent("REWARDCHEST_CLAIMED");
				return BridgeResponse.Success(new
				{
					advanced = true,
					stage = "OpenRewardChestNative",
					method = "DraftDisplay.HandleArenaDraftScreenEvent(REWARDCHEST_CLAIMED)"
				});
			}
			if (flag & flag2)
			{
				MethodInfo methodInfo = component2.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) => string.Equals(item.Name, "OnDoneButtonPressed", StringComparison.Ordinal) && item.GetParameters().Length == 1);
				if (methodInfo == null)
				{
					return BridgeResponse.Failure("RewardBoxesDisplay.OnDoneButtonPressed is unavailable.");
				}
				methodInfo.Invoke(component2, new object[1]);
				return BridgeResponse.Success(new
				{
					advanced = true,
					stage = "DoneOrNext",
					method = "RewardBoxesDisplay.OnDoneButtonPressed(null)"
				});
			}
			GameObject[] array = (((ReadMember(component2, "m_rewardPackageInstances") ?? ReadMember(component2, "m_RewardObjects")) is IEnumerable source) ? (from item in source.Cast<object>().Select((object item) =>
				{
					if (item is GameObject result)
					{
						return result;
					}
					return (!(item is Component { gameObject: var gameObject2 })) ? null : gameObject2;
				})
				where item != null
				select item).Distinct().ToArray() : Array.Empty<GameObject>());
			if (array.Length != 0)
			{
				var anon = (from gameObject2 in array
					select new
					{
						GameObject = gameObject2,
						Package = FindComponentByName(gameObject2, "RewardPackage")
					} into item
					where item.Package != null && IsComponentActive(item.Package) && TryInvokeBool(item.Package, "IsEnabled")
					orderby ReadMemberAsInt(item.Package, "m_RewardIndex", int.MaxValue)
					select item).FirstOrDefault();
				if (anon != null)
				{
					_arenaRewardDisabledPackageDisplayId = 0;
					_arenaRewardPackagesDisabledSinceUtc = DateTimeOffset.MinValue;
					string text = TryInvokePegUiPressRelease(anon.GameObject);
					if (string.IsNullOrWhiteSpace(text))
					{
						return BridgeResponse.Failure("RewardPackage internal press/release callback is unavailable.");
					}
					return BridgeResponse.Success(new
					{
						advanced = true,
						stage = "OpenRewardPackage",
						rewardIndex = ReadMemberAsInt(anon.Package, "m_RewardIndex", -1),
						method = text
					});
				}
				int instanceID = component2.GetInstanceID();
				if (_arenaRewardDisabledPackageDisplayId != instanceID)
				{
					_arenaRewardDisabledPackageDisplayId = instanceID;
					_arenaRewardPackagesDisabledSinceUtc = DateTimeOffset.UtcNow;
				}
				if (DateTimeOffset.UtcNow - _arenaRewardPackagesDisabledSinceUtc < TimeSpan.FromSeconds(2.0))
				{
					return BridgeResponse.Success(new
					{
						advanced = false,
						stage = "WaitingForRewardAnimation",
						rewardCount = array.Length,
						doneButtonFinishedShown = flag2
					});
				}
				MethodInfo methodInfo2 = component2.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) => string.Equals(item.Name, "ShowAlreadyOpenedRewards", StringComparison.Ordinal) && item.GetParameters().Length == 0);
				if (methodInfo2 != null)
				{
					methodInfo2.Invoke(component2, null);
					return BridgeResponse.Success(new
					{
						advanced = true,
						stage = "RecoverOpenedRewards",
						rewardCount = array.Length,
						method = "RewardBoxesDisplay.ShowAlreadyOpenedRewards()"
					});
				}
				return BridgeResponse.Success(new
				{
					advanced = false,
					stage = "WaitingForRewardAnimation",
					rewardCount = array.Length,
					doneButtonFinishedShown = flag2
				});
			}
			GameObject gameObject = ResolveObject(Selector.From("{\"name\":\"Clickable\",\"pathContains\":\"/ArenaRewardsClaimPopup(Clone)/ArenaRewardChestsClaimable/ArenaRewardChestsClaimable/Clickable\"}"));
			if (gameObject != null && gameObject.activeInHierarchy)
			{
				string text2 = TryInvokePegUiPressRelease(gameObject);
				if (!string.IsNullOrWhiteSpace(text2))
				{
					return BridgeResponse.Success(new
					{
						advanced = true,
						stage = "OpenRewardChest",
						method = text2
					});
				}
			}
			MethodInfo methodInfo3 = component2.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) => string.Equals(item.Name, "ShowAlreadyOpenedRewards", StringComparison.Ordinal) && item.GetParameters().Length == 0);
			if (methodInfo3 == null)
			{
				return BridgeResponse.Failure("RewardBoxesDisplay.ShowAlreadyOpenedRewards is unavailable.");
			}
			methodInfo3.Invoke(component2, null);
			return BridgeResponse.Success(new
			{
				advanced = true,
				stage = "RevealAll",
				method = "RewardBoxesDisplay.ShowAlreadyOpenedRewards()"
			});
		}
		catch (Exception exception)
		{
			return BridgeResponse.Failure("Arena reward advance failed: " + UnwrapReflectionException(exception).Message);
		}
	}

	private static string[] ReadStringItems(object value)
	{
		if (!(value is IEnumerable source))
		{
			return Array.Empty<string>();
		}
		return (from object item in source
			where item != null
			select item.ToString() ?? "" into item
			where item.Length > 0
			select item).ToArray();
	}

	private static object InvokeMethodWithSingleBool(object instance, string methodName, bool value)
	{
		if (instance == null)
		{
			return null;
		}
		try
		{
			return instance.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) => string.Equals(item.Name, methodName, StringComparison.Ordinal) && item.GetParameters().Length == 1 && item.GetParameters()[0].ParameterType == typeof(bool))?.Invoke(instance, new object[1] { value });
		}
		catch
		{
			return null;
		}
	}

	private static int ReadIntValue(object value, int fallback)
	{
		if (value == null || !int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
		{
			return fallback;
		}
		return result;
	}

	private static int ReadNumericIntValue(object value, int fallback)
	{
		if (value == null)
		{
			return fallback;
		}
		try
		{
			return Convert.ToInt32(value, CultureInfo.InvariantCulture);
		}
		catch
		{
			return ReadIntValue(value, fallback);
		}
	}

	private static Exception UnwrapReflectionException(Exception exception)
	{
		if (!(exception is TargetInvocationException ex) || exception.InnerException == null)
		{
			return exception;
		}
		return ex.InnerException;
	}

	private static bool IsUndergroundArenaSelected(Component manager)
	{
		object obj = ReadMember(manager, "m_draftManager");
		if (obj != null)
		{
			object obj2 = InvokeNoArg(obj, "IsUnderground");
			if (obj2 is bool)
			{
				return (bool)obj2;
			}
		}
		string[] source = ReadOwnVisualControllerStates(manager);
		if (source.Any((string state) => state.IndexOf("MOVETO_UNDERGROUND", StringComparison.OrdinalIgnoreCase) >= 0))
		{
			return true;
		}
		if (source.Any((string state) => state.IndexOf("MOVETO_NORMAL", StringComparison.OrdinalIgnoreCase) >= 0))
		{
			return false;
		}
		return source.Any((string state) => state.IndexOf("START_UNDERGROUND_ARENA", StringComparison.OrdinalIgnoreCase) >= 0);
	}

	private static object BuildBattlegroundsLobbyMode()
	{
		GameObject gameObject = GameObject.Find("/Bacon(Clone)/BaconDisplay/BaconDisplay/Root/PlatformController/BaconLobby_PC/BaconLobby_PC");
		if (gameObject == null || !gameObject.activeInHierarchy)
		{
			return new
			{
				visible = false,
				mode = "",
				lobbyInstanceId = 0,
				source = "exact BaconLobby_PC path"
			};
		}
		PartyManager partyManager = PartyManager.Get();
		bool flag = partyManager?.IsInBattlegroundsParty() ?? false;
		return new
		{
			visible = true,
			mode = ReadBattlegroundsLobbyVisualMode(gameObject),
			inParty = flag,
			isPartyLeader = (!flag || partyManager.IsPartyLeader()),
			partyReady = (!flag || (partyManager.GetReadyPartyMemberCount() == partyManager.GetCurrentPartySize() && partyManager.IsPartySizeValidForCurrentGameMode())),
			lobbyInstanceId = gameObject.GetInstanceID(),
			source = "BaconLobby_PC VisualController.State"
		};
	}

	private static BridgeResponse EnsureSoloBattlegroundsLobby()
	{
		return EnsureBattlegroundsLobbyMode(duos: false);
	}

	private static BridgeResponse EnsureBattlegroundsLobbyMode(bool duos)
	{
		string text = (duos ? "DUOS" : "REGULAR");
		GameObject gameObject = GameObject.Find("/Bacon(Clone)/BaconDisplay/BaconDisplay/Root/PlatformController/BaconLobby_PC/BaconLobby_PC");
		if (gameObject == null || !gameObject.activeInHierarchy)
		{
			return BridgeResponse.Failure("The exact Battlegrounds lobby is not visible.");
		}
		string text2 = ReadBattlegroundsLobbyVisualMode(gameObject);
		if (string.Equals(text2, text, StringComparison.OrdinalIgnoreCase))
		{
			return BridgeResponse.Success(new
			{
				accepted = true,
				switched = false,
				modeBefore = text2,
				method = "already " + text
			});
		}
		if ((!(text2 == "DUOS") && !(text2 == "REGULAR")) || 1 == 0)
		{
			return BridgeResponse.Failure("The Battlegrounds lobby mode is '" + text2 + "', not a stable REGULAR or DUOS state.");
		}
		GameObject gameObject2 = GameObject.Find("/Bacon(Clone)/BaconDisplay/BaconDisplay/Root/BaconDuosToggleButton/BaconDuosToggleButton/ButtonFramed");
		if (gameObject2 == null || !gameObject2.activeInHierarchy)
		{
			return BridgeResponse.Failure("The exact Battlegrounds Duos toggle button is not visible.");
		}
		string text3 = TryInvokePegUiPressRelease(gameObject2);
		if (string.IsNullOrWhiteSpace(text3))
		{
			return BridgeResponse.Failure("The exact Battlegrounds Duos toggle button exposes no safe press/release action.");
		}
		return BridgeResponse.Success(new
		{
			accepted = true,
			switched = true,
			modeBefore = text2,
			toggleButtonInstanceId = gameObject2.GetInstanceID(),
			method = text3
		});
	}

	private static string ReadBattlegroundsLobbyVisualMode(GameObject lobbyRoot)
	{
		return (from component in lobbyRoot.GetComponents<Component>()
			where component != null && string.Equals(component.GetType().FullName, "Hearthstone.UI.VisualController", StringComparison.Ordinal)
			select ReadMemberAsString(component, "State") ?? ReadMemberAsString(component, "state") ?? "").FirstOrDefault((string state) => string.Equals(state, "REGULAR", StringComparison.OrdinalIgnoreCase) || string.Equals(state, "DUOS", StringComparison.OrdinalIgnoreCase)) ?? "";
	}

	private static int ReadBattlegroundsRating()
	{
		try
		{
			return ReadIntMember(InvokeStaticNoArg("BaconLobbyMgr", "Get"), "GetBattlegroundsActiveGameModeRating", -1);
		}
		catch
		{
			return -1;
		}
	}

	private BridgeResponse ConfigureBattlegroundsAcceleration(BridgeRequest request)
	{
		bool flag = GetBool(request.ArgumentsJson, "quickCombatEnabled", defaultValue: false);
		bool flag2 = GetBool(request.ArgumentsJson, "timeGearEnabled", defaultValue: false);
		float multiplier = GetFloat(request.ArgumentsJson, "multiplier", 2f);
		if (!flag && !flag2 && !_runtimeAccelerationTouched)
		{
			return BridgeResponse.Success(new
			{
				initialized = false,
				quickCombatEnabled = false,
				quickCombatPatchCount = 0,
				quickCombatInterceptCount = 0L,
				fastActorTriggersPatched = false,
				timeGearEnabled = false,
				timeGearPatched = false,
				multiplier = multiplier,
				currentTimeScale = 1f,
				battlegrounds = false
			});
		}
		try
		{
			object data = ConfigureRuntimeAccelerationPatches(flag, flag2, multiplier);
			_runtimeAccelerationTouched = true;
			return BridgeResponse.Success(data);
		}
		catch (Exception arg)
		{
			Logger.LogWarning($"Optional Battlegrounds acceleration is unavailable; UnityBridge remains active at normal speed: {arg}");
			return BridgeResponse.Failure("当前系统无法加载可选战棋加速补丁，已保持 UnityBridge 和正常速度运行。", new
			{
				initialized = false,
				quickCombatEnabled = false,
				timeGearEnabled = false,
				multiplier = 1f
			});
		}
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private object ConfigureRuntimeAccelerationPatches(bool quickCombatEnabled, bool timeGearEnabled, float multiplier)
	{
		if (quickCombatEnabled | timeGearEnabled)
		{
			RuntimeAccelerationPatches.Install(Logger);
		}
		return RuntimeAccelerationPatches.Configure(quickCombatEnabled, timeGearEnabled, multiplier);
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static void DisableRuntimeAccelerationPatches()
	{
		RuntimeAccelerationPatches.DisableAndUnpatch();
	}

	private object BuildBattlegroundsEntityState(BridgeRequest request)
	{
		int num = GetInt(request.ArgumentsJson, "entityId", 0);
		if (num <= 0)
		{
			return new
			{
				entityId = num,
				exists = false,
				zone = "",
				zonePosition = 0,
				playerId = 0,
				cardId = ""
			};
		}
		object gameState = GetGameState();
		object obj = InvokeIntArgObject(gameState, "GetEntity", num) ?? InvokeIntArgObject(gameState, "GetEntityByID", num);
		if (obj == null)
		{
			return new
			{
				entityId = num,
				exists = false,
				zone = "",
				zonePosition = 0,
				playerId = 0,
				cardId = ""
			};
		}
		object instance = InvokeNoArg(gameState, "GetOptionsPacket");
		IEnumerable enumerable = InvokeNoArg(instance, "get_List") as IEnumerable;
		return new
		{
			entityId = num,
			exists = true,
			zone = (InvokeNoArg(obj, "GetZone")?.ToString() ?? ""),
			zonePosition = ReadIntMember(obj, "GetZonePosition", 0),
			playerId = ReadIntMember(obj, "GetControllerId", 0),
			cardId = (InvokeNoArg(obj, "GetCardId")?.ToString() ?? ""),
			realTimeCost = ReadIntMember(obj, "GetRealTimeCost", 0),
			interactableObject = ReadEntityTagBool(obj, "INTERACTABLE_OBJECT"),
			exhausted = ReadEntityTagBool(obj, "EXHAUSTED"),
			heroPowerActivationsThisTurn = ReadEntityTagInt(obj, "HEROPOWER_ACTIVATIONS_THIS_TURN"),
			hasResponse = TryInvokeEntityNullableBoolArgsBool(gameState, "HasResponse", obj, false, null),
			isValidOption = TryInvokeEntityNullableBoolArgsBool(gameState, "IsValidOption", obj, false, null),
			playError = (InvokeEntityArg(gameState, "GetErrorType", obj)?.ToString() ?? ""),
			manaReady = TryReadAvailableResources(gameState),
			responseMode = (InvokeNoArg(gameState, "GetResponseMode")?.ToString() ?? ""),
			optionsPacketAvailable = (enumerable != null),
			optionsPacketCount = ((enumerable != null) ? enumerable.Cast<object>().Count() : 0),
			optionsPacketId = ReadIntMember(instance, "get_ID", 0)
		};
	}

	private object BuildBattlegroundsEntityStates(BridgeRequest request)
	{
		List<int> list = GetIntArray(request.ArgumentsJson, "entityIds") ?? new List<int>();
		object gameState = GetGameState();
		var entities = list.Select((int entityId) =>
		{
			object obj = InvokeIntArgObject(gameState, "GetEntity", entityId) ?? InvokeIntArgObject(gameState, "GetEntityByID", entityId);
			return (obj != null) ? new
			{
				entityId = entityId,
				exists = true,
				zone = (InvokeNoArg(obj, "GetZone")?.ToString() ?? ""),
				zonePosition = ReadIntMember(obj, "GetZonePosition", 0),
				playerId = ReadIntMember(obj, "GetControllerId", 0),
				cardId = (InvokeNoArg(obj, "GetCardId")?.ToString() ?? "")
			} : new
			{
				entityId = entityId,
				exists = false,
				zone = "",
				zonePosition = 0,
				playerId = 0,
				cardId = ""
			};
		}).ToArray();
		return new
		{
			requestedCount = list.Count,
			entities = entities
		};
	}

	private object BuildHeroChoiceState()
	{
		Component component = FindMulliganManager();
		if (component == null || !TryGetGameObject(component, out var gameObject))
		{
			return new
			{
				managerFound = false,
				pageOpen = false,
				readyForSelection = false,
				confirmVisible = false,
				confirmEnabled = false,
				signature = "",
				heroes = Array.Empty<object>()
			};
		}
		object gameState = GetGameState();
		int num = ReadIntMember(gameState, "GetFriendlyPlayerId", 0);
		List<(Component, GameObject, object, int, string, string, string, int, int, bool, bool)> list = new List<(Component, GameObject, object, int, string, string, string, int, int, bool, bool)>();
		HashSet<int> hashSet = new HashSet<int>();
		if (InvokeNoArg(InvokeNoArg(gameState, "GetEntityMap"), "get_Values") is IEnumerable enumerable)
		{
			foreach (object item in enumerable)
			{
				if (item != null)
				{
					string text = InvokeNoArg(item, "GetCardId")?.ToString() ?? "";
					string text2 = InvokeNoArg(item, "GetZone")?.ToString() ?? "";
					int num2 = ReadIntMember(item, "GetControllerId", 0);
					if (IsBattlegroundsHeroCardId(text) && ContainsAny(text2, "HAND", "CHOICE") && (num <= 0 || num2 == num) && InvokeNoArg(item, "GetCard") is Component component2 && !(component2 == null) && hashSet.Add(component2.GetInstanceID()) && TryGetGameObject(component2, out var gameObject2))
					{
						list.Add((component2, gameObject2, item, ReadIntMember(item, "GetEntityId", 0), text, InvokeNoArg(item, "GetName")?.ToString() ?? gameObject2.name ?? "", text2, ReadIntMember(item, "GetZonePosition", 0), num2, HasActiveDescendantNamed(gameObject2, "Locked hero bg new"), ReadMemberAsBool(component2, "m_transitioningZones", defaultValue: false)));
					}
				}
			}
		}
		(Component, GameObject, object, int, string, string, string, int, int, bool, bool)[] array = list.Where(((Component Card, GameObject GameObject, object Entity, int EntityId, string CardId, string Name, string Zone, int ZonePosition, int PlayerId, bool Locked, bool Transitioning) item) => item.EntityId > 0).OrderBy(((Component Card, GameObject GameObject, object Entity, int EntityId, string CardId, string Name, string Zone, int ZonePosition, int PlayerId, bool Locked, bool Transitioning) item) => item.ZonePosition).ThenBy(((Component Card, GameObject GameObject, object Entity, int EntityId, string CardId, string Name, string Zone, int ZonePosition, int PlayerId, bool Locked, bool Transitioning) item) => item.EntityId)
			.ToArray();
		var heroes = array.Select(((Component Card, GameObject GameObject, object Entity, int EntityId, string CardId, string Name, string Zone, int ZonePosition, int PlayerId, bool Locked, bool Transitioning) item) =>
		{
			Vector3 position = item.GameObject.transform.position;
			Vector3 localPosition = item.GameObject.transform.localPosition;
			return new
			{
				entityId = item.EntityId,
				cardId = item.CardId,
				name = item.Name,
				zone = item.Zone,
				zonePosition = item.ZonePosition,
				playerId = item.PlayerId,
				instanceId = item.GameObject.GetInstanceID(),
				path = GetPath(item.GameObject),
				activeInHierarchy = item.GameObject.activeInHierarchy,
				locked = item.Locked,
				shown = ReadMemberAsBool(item.Card, "m_shown", item.GameObject.activeInHierarchy),
				transitioningZones = item.Transitioning,
				position = new
				{
					x = Math.Round(position.x, 2),
					y = Math.Round(position.y, 2),
					z = Math.Round(position.z, 2)
				},
				localPosition = new
				{
					x = Math.Round(localPosition.x, 2),
					y = Math.Round(localPosition.y, 2),
					z = Math.Round(localPosition.z, 2)
				}
			};
		}).ToArray();
		bool flag = TryInvokeBool(component, "IsMulliganActive") || ReadMemberAsBool(component, "mulliganActive", defaultValue: false);
		bool flag2 = ReadMemberAsBool(component, "introComplete", defaultValue: false);
		bool flag3 = TryInvokeBool(component, "IsMulliganIntroRunning") || ReadMemberAsBool(component, "m_introRunning", defaultValue: false);
		bool flag4 = ReadMemberAsBool(component, "m_waitingForUserInput", defaultValue: false);
		int num3 = ReadMemberAsInt(component, "pendingHeroCount", 0);
		int num4 = ReadMemberAsInt(component, "pendingFakeHeroCount", 0);
		bool flag5 = ReadMemberAsBool(component, "m_isLoadingMyCustomSocketIn", defaultValue: false);
		bool flag6 = ReadMemberAsBool(component, "m_isLoadingHisCustomSocketIn", defaultValue: false);
		bool flag7 = ReadMemberAsBool(component, "waitingForVersusText", defaultValue: false) || ReadMemberAsBool(component, "m_waitingForVersusText", defaultValue: false);
		bool flag8 = ReadMemberAsBool(component, "waitingForVersusVo", defaultValue: false) || ReadMemberAsBool(component, "m_waitingForVersusVo", defaultValue: false);
		bool flag9 = ReadMemberAsBool(component, "m_resuming", defaultValue: false);
		GameObject gameObject3 = FindDescendantByName(gameObject, "BlueButtonContainer");
		Component component3 = ((gameObject3 == null) ? null : FindComponentByName(gameObject3, "PegUIElement"));
		bool confirmVisible = gameObject3 != null && gameObject3.activeInHierarchy;
		bool confirmEnabled = component3 != null && ReadMemberAsBool(component3, "m_enabled", defaultValue: false);
		bool flag10 = gameObject.activeInHierarchy && ((flag | flag4) || array.Length != 0);
		bool readyForSelection = (((flag10 & flag & flag2) && !flag3) & flag4) && num3 == 0 && num4 == 0 && !flag5 && !flag6 && !flag7 && !flag8 && !flag9 && array.Length >= 4 && array.All(((Component Card, GameObject GameObject, object Entity, int EntityId, string CardId, string Name, string Zone, int ZonePosition, int PlayerId, bool Locked, bool Transitioning) item) => item.GameObject.activeInHierarchy && !item.Transitioning) && array.Any(((Component Card, GameObject GameObject, object Entity, int EntityId, string CardId, string Name, string Zone, int ZonePosition, int PlayerId, bool Locked, bool Transitioning) item) => !item.Locked);
		string signature = string.Join("|", array.Select(((Component Card, GameObject GameObject, object Entity, int EntityId, string CardId, string Name, string Zone, int ZonePosition, int PlayerId, bool Locked, bool Transitioning) item) =>
		{
			Vector3 position = item.GameObject.transform.position;
			Vector3 localPosition = item.GameObject.transform.localPosition;
			return string.Format(CultureInfo.InvariantCulture, "{0}:{1}:{2}:{3:F2},{4:F2},{5:F2}:{6:F2},{7:F2},{8:F2}", item.EntityId, item.ZonePosition, item.Locked ? 1 : 0, position.x, position.y, position.z, localPosition.x, localPosition.y, localPosition.z);
		}));
		return new
		{
			managerFound = true,
			pageOpen = flag10,
			readyForSelection = readyForSelection,
			mulliganActive = flag,
			introComplete = flag2,
			introRunning = flag3,
			waitingForUserInput = flag4,
			pendingHeroCount = num3,
			pendingFakeHeroCount = num4,
			loadingMyCustomSocket = flag5,
			loadingHisCustomSocket = flag6,
			waitingForVersusText = flag7,
			waitingForVersusVo = flag8,
			resuming = flag9,
			confirmVisible = confirmVisible,
			confirmEnabled = confirmEnabled,
			signature = signature,
			heroes = heroes
		};
	}

	private object BuildBattlegroundsEndGameState()
	{
		Stopwatch stopwatch = Stopwatch.StartNew();
		Component component = ProbeVisibleBattlegroundsEndGameScreen(force: true);
		stopwatch.Stop();
		object gameState = GetGameState();
		int placement = ReadBattlegroundsPlacement(InvokeNoArg(gameState, "GetFriendlySidePlayer") ?? InvokeNoArg(gameState, "GetLocalSidePlayer"), component, TryInvokeBool(gameState, "WasConcedeRequested"));
		if (component == null || !TryGetGameObject(component, out var gameObject))
		{
			return new
			{
				visible = false,
				placement = placement,
				elapsedMs = stopwatch.ElapsedMilliseconds,
				frame = Time.frameCount,
				instanceId = 0,
				name = "",
				path = ""
			};
		}
		return new
		{
			visible = true,
			placement = placement,
			elapsedMs = stopwatch.ElapsedMilliseconds,
			frame = Time.frameCount,
			instanceId = gameObject.GetInstanceID(),
			name = (gameObject.name ?? ""),
			path = GetPath(gameObject)
		};
	}

	private BridgeResponse ContinueBattlegroundsEndGame(BridgeRequest request)
	{
		Component component = ProbeVisibleBattlegroundsEndGameScreen(force: true);
		if (component == null || !TryGetGameObject(component, out var gameObject))
		{
			return BridgeResponse.Success(new
			{
				visible = false,
				invoked = false,
				method = ""
			});
		}
		if (TryContinueEndGameHitbox(component, out var response))
		{
			return response;
		}
		if (TryInvokeZeroArgMethodWithResult(component, "ContinueEvents", out var result, out var methodName, out var error))
		{
			bool flag = GetBool(request.ArgumentsJson, "forceModeReturn", defaultValue: false);
			bool flag2 = default;
			int num;
			if (result is bool)
			{
				flag2 = (bool)result;
				num = 1;
			}
			else
			{
				num = 0;
			}
			bool flag3 = (byte)((uint)num & (flag2 ? 1u : 0u)) != 0;
			bool forcedModeReturn = false;
			List<string> list = new List<string>();
			List<string> list2 = new List<string>();
			if ((flag & flag3) && TryGetGameObject(component, out var gameObject2) && gameObject2.activeInHierarchy)
			{
				if (TryInvokeZeroArgMethod(component, "ContinueButtonPress_Common", out var methodName2, out var error2))
				{
					list.Add(methodName2);
				}
				else if (!string.IsNullOrWhiteSpace(error2))
				{
					list2.Add(error2);
				}
				if (TryInvokeZeroArgMethod(component, "ReturnToPreviousMode", out var methodName3, out var error3))
				{
					list.Add(methodName3);
					forcedModeReturn = true;
				}
				else if (!string.IsNullOrWhiteSpace(error3))
				{
					list2.Add(error3);
				}
			}
			return BridgeResponse.Success(new
			{
				visible = true,
				invoked = true,
				target = Describe(gameObject, includeComponents: false),
				method = methodName,
				error = "",
				continueHandled = flag3,
				forcedModeReturn = forcedModeReturn,
				forcedMethods = list.ToArray(),
				forceError = string.Join(" | ", list2.ToArray())
			});
		}
		string text = TryInvokeCommonClickMethod(gameObject);
		SendCommonClickMessages(gameObject);
		return BridgeResponse.Success(new
		{
			visible = true,
			invoked = !string.IsNullOrWhiteSpace(text),
			target = Describe(gameObject, includeComponents: false),
			method = (text ?? "SendMessage click sequence"),
			error = (error ?? "")
		});
	}

	private static BridgeResponse ContinueConstructedEndGame()
	{
		Component component = InvokeStaticNoArg("EndGameScreen", "Get") as Component;
		if (!IsComponentActive(component) || ComponentTypeMatches(component, "BaconEndGameScreen"))
		{
			return BridgeResponse.Success(new
			{
				visible = false,
				invoked = false
			});
		}
		object gameState = GetGameState();
		int valueOrDefault = ReadEntityTagInt(InvokeNoArg(gameState, "GetFriendlySidePlayer") ?? InvokeNoArg(gameState, "GetLocalSidePlayer"), "PLAYSTATE").GetValueOrDefault();
		bool flag = !TryInvokeBool(gameState, "IsGameOver");
		if (flag)
		{
			bool flag2 = (((uint)(valueOrDefault - 4) <= 2u || valueOrDefault == 8) ? true : false);
			flag = !flag2;
		}
		if (flag)
		{
			return BridgeResponse.Success(new
			{
				visible = false,
				invoked = false
			});
		}
		if (!TryContinueEndGameHitbox(component, out var response))
		{
			return BridgeResponse.Failure("The current end-game screen has no native continue hitbox.");
		}
		return response;
	}

	private static bool TryContinueEndGameHitbox(Component screen, out BridgeResponse response)
	{
		Component component = FindVisibleRewardScrollComponent();
		if (component != null)
		{
			RewardPopupDismissResult rewardPopupDismissResult = DismissRewardScrollComponent(component, requireInitialized: true);
			response = BridgeResponse.Success(new
			{
				visible = true,
				invoked = rewardPopupDismissResult.Dismissed,
				rewardPopupVisible = true,
				kind = rewardPopupDismissResult.Kind,
				method = rewardPopupDismissResult.Method,
				error = rewardPopupDismissResult.Error
			});
			return true;
		}
		response = null;
		Component component2 = ReadMember(screen, "m_hitbox") as Component;
		if (component2 == null)
		{
			return false;
		}
		Type type = FindLoadedType("EndGameScreen");
		int num;
		if (type != null)
		{
			object obj = GetCachedInstanceField(type, "m_shown")?.GetValue(screen);
			num = ((obj is bool && (bool)obj) ? 1 : 0);
		}
		else
		{
			num = 0;
		}
		int num2;
		if (type != null)
		{
			object obj = GetCachedInstanceField(type, "m_hasAlreadySetMode")?.GetValue(screen);
			num2 = ((obj is bool && (bool)obj) ? 1 : 0);
		}
		else
		{
			num2 = 0;
		}
		bool flag = (byte)num2 != 0;
		bool inputBlocked = type != null && GetCachedInstanceField(type, "m_inputBlocker")?.GetValue(screen) is int num3 && num3 > 0;
		if (((num == 0) | flag) || !IsComponentActive(component2))
		{
			response = BridgeResponse.Success(new
			{
				visible = true,
				invoked = false,
				inputBlocked = inputBlocked,
				reason = (flag ? "Returning to previous mode" : "Waiting for native continue hitbox")
			});
			return true;
		}
		bool flag2 = TryInvokeZeroArgMethod(component2, "TriggerRelease", out var methodName, out var error);
		response = (flag2 ? BridgeResponse.Success(new
		{
			visible = true,
			invoked = true,
			inputBlocked = inputBlocked,
			method = "EndGameScreen.m_hitbox." + methodName,
			target = Describe(component2.gameObject, includeComponents: false)
		}) : BridgeResponse.Failure(error));
		return true;
	}

	private object BuildMatchmakingState()
	{
		MatchmakingUiState matchmakingUiState = ReadMatchmakingUiState();
		if (matchmakingUiState.Popup == null)
		{
			_matchmakingPopupInstanceId = 0;
			_matchmakingObservedSinceUtc = DateTimeOffset.MinValue;
			return new
			{
				isMatching = false,
				elapsedSeconds = 0.0,
				popupInstanceId = 0,
				cancelButtonInstanceId = 0,
				canCancel = false,
				source = "No active MatchingPopup3D"
			};
		}
		int instanceID = matchmakingUiState.Popup.GetInstanceID();
		DateTimeOffset utcNow = DateTimeOffset.UtcNow;
		if (_matchmakingPopupInstanceId != instanceID || _matchmakingObservedSinceUtc == DateTimeOffset.MinValue)
		{
			_matchmakingPopupInstanceId = instanceID;
			_matchmakingObservedSinceUtc = utcNow;
		}
		return new
		{
			isMatching = true,
			elapsedSeconds = Math.Max(0.0, (utcNow - _matchmakingObservedSinceUtc).TotalSeconds),
			matchingObservedSinceUtc = _matchmakingObservedSinceUtc.ToString("O"),
			popupInstanceId = instanceID,
			cancelButtonInstanceId = ((!(matchmakingUiState.CancelButton == null)) ? matchmakingUiState.CancelButton.GetInstanceID() : 0),
			canCancel = (matchmakingUiState.CancelButton != null),
			source = "Visible MatchingPopup3D",
			popup = Describe(matchmakingUiState.Popup, includeComponents: true),
			cancelButton = ((matchmakingUiState.CancelButton == null) ? null : Describe(matchmakingUiState.CancelButton, includeComponents: true)),
			cancelCandidates = matchmakingUiState.CancelCandidates.Select((GameObject item) => Describe(item, includeComponents: true)).ToArray()
		};
	}

	private static object BuildReconnectState()
	{
		if (NativeLoginStatus.DuplicateLoginDetected)
		{
			return new
			{
				visible = true,
				instanceId = 0,
				state = "RESTART_REQUIRED",
				networkLoggedIn = false,
				scanSource = "Network.OnFatalBnetError.ERROR_SESSION_DUPLICATE"
			};
		}
		Component component = InvokeStaticNoArg("Box", "Get") as Component;
		if (component == null)
		{
			try
			{
				component = (GameObject.Find("TheBox(Clone)") ?? GameObject.Find("/TheBox(Clone)"))?.GetComponents<Component>().Where((Component component3) => component3 != null).FirstOrDefault((Component component3) => string.Equals(component3.GetType().Name, "Box", StringComparison.Ordinal));
			}
			catch
			{
			}
		}
		string text = ReadComponentState(component);
		object obj2 = InvokeStaticNoArg("Network", "IsLoggedIn");
		if (component != null && !IsStartScreenBoxState(text) && obj2 is bool flag && !flag)
		{
			TryGetGameObject(component, out var gameObject);
			return new
			{
				visible = true,
				instanceId = ((!(gameObject == null)) ? gameObject.GetInstanceID() : 0),
				state = text,
				networkLoggedIn = flag,
				scanSource = "Network.IsLoggedIn()"
			};
		}
		if (component != null && ContainsAny(text, "ERROR"))
		{
			TryGetGameObject(component, out var gameObject2);
			return new
			{
				visible = true,
				instanceId = ((!(gameObject2 == null)) ? gameObject2.GetInstanceID() : 0),
				state = text,
				networkLoggedIn = ((obj2 is bool value) ? new bool?(value) : ((bool?)null)),
				scanSource = "Box.Get().GetState()"
			};
		}
		Type type = FindLoadedComponentType("ReconnectHelperDialog");
		Component component2 = ((type == null) ? null : UnityEngine.Object.FindObjectsOfType(type).OfType<Component>().FirstOrDefault((Component component3) => TryGetGameObject(component3, out var gameObject4) && gameObject4.activeInHierarchy));
		if (component2 == null || !TryGetGameObject(component2, out var gameObject3))
		{
			return new
			{
				visible = false,
				instanceId = 0,
				state = "",
				networkLoggedIn = ((obj2 is bool value2) ? new bool?(value2) : ((bool?)null)),
				scanSource = "typed ReconnectHelperDialog"
			};
		}
		return new
		{
			visible = true,
			instanceId = gameObject3.GetInstanceID(),
			state = (ReadMemberAsString(component2, "m_state") ?? ""),
			scanSource = "typed ReconnectHelperDialog"
		};
	}

	private static BridgeResponse AttemptReconnect()
	{
		Type type = FindLoadedComponentType("ReconnectHelperDialog");
		Component component = ((type == null) ? null : UnityEngine.Object.FindObjectsOfType(type).OfType<Component>().FirstOrDefault((Component component2) => TryGetGameObject(component2, out var gameObject2) && gameObject2.activeInHierarchy));
		if (component == null || !TryGetGameObject(component, out var gameObject))
		{
			return BridgeResponse.Success(new
			{
				visible = false,
				attempted = false,
				state = "",
				method = ""
			});
		}
		string state = ReadMemberAsString(component, "m_state") ?? "";
		MethodInfo method = component.GetType().GetMethod("OnReconnectButtonPressed", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
		if (method == null)
		{
			return BridgeResponse.Success(new
			{
				visible = true,
				attempted = false,
				state = state,
				target = Describe(gameObject, includeComponents: false),
				method = "",
				error = "ReconnectHelperDialog.OnReconnectButtonPressed was not available."
			});
		}
		try
		{
			method.Invoke(component, null);
			return BridgeResponse.Success(new
			{
				visible = true,
				attempted = true,
				state = state,
				target = Describe(gameObject, includeComponents: false),
				method = "ReconnectHelperDialog.OnReconnectButtonPressed",
				error = ""
			});
		}
		catch (Exception ex)
		{
			return BridgeResponse.Failure("ReconnectHelperDialog.OnReconnectButtonPressed failed: " + ex.GetBaseException().Message);
		}
	}

	private BridgeResponse CancelMatchmaking(BridgeRequest request)
	{
		MatchmakingUiState matchmakingUiState = ReadMatchmakingUiState();
		if (matchmakingUiState.Popup == null)
		{
			return BridgeResponse.Failure("No active MatchingPopup3D is visible; cancellation was not attempted.");
		}
		int num = GetInt(request.ArgumentsJson, "expectedPopupInstanceId", 0);
		if (num != 0 && matchmakingUiState.Popup.GetInstanceID() != num)
		{
			return BridgeResponse.Failure("The active MatchingPopup3D changed before cancellation; cancellation was not attempted.");
		}
		if (matchmakingUiState.CancelButton == null)
		{
			return BridgeResponse.Failure("The active MatchingPopup3D has no verified cancel button.");
		}
		int num2 = GetInt(request.ArgumentsJson, "expectedCancelButtonInstanceId", 0);
		if (num2 != 0 && matchmakingUiState.CancelButton.GetInstanceID() != num2)
		{
			return BridgeResponse.Failure("The active matchmaking cancel button changed before cancellation; cancellation was not attempted.");
		}
		Button component = matchmakingUiState.CancelButton.GetComponent<Button>();
		string text;
		if (component != null)
		{
			component.onClick.Invoke();
			text = "UnityEngine.UI.Button.onClick";
		}
		else
		{
			text = TryInvokePegUiPressRelease(matchmakingUiState.CancelButton) ?? TryInvokePegUiClick(matchmakingUiState.CancelButton) ?? TryInvokeCommonClickMethod(matchmakingUiState.CancelButton);
		}
		if (string.IsNullOrWhiteSpace(text))
		{
			return BridgeResponse.Failure("The verified matchmaking cancel button exposes no safe internal click method.");
		}
		return BridgeResponse.Success(new
		{
			accepted = true,
			popupInstanceId = matchmakingUiState.Popup.GetInstanceID(),
			cancelButtonInstanceId = matchmakingUiState.CancelButton.GetInstanceID(),
			popup = Describe(matchmakingUiState.Popup, includeComponents: false),
			cancelButton = Describe(matchmakingUiState.CancelButton, includeComponents: true),
			method = text
		});
	}

	private static MatchmakingUiState ReadMatchmakingUiState()
	{
		GameObject gameObject = (from item in (from item in EnumerateObjects()
				where item.activeInHierarchy
				select item).ToArray().Where(IsAuthoritativeMatchmakingPopup)
			orderby GetPath(item).Length
			select item).ThenBy(GetPath, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
		if (gameObject == null)
		{
			return new MatchmakingUiState();
		}
		GameObject[] array = (from item in (from item in gameObject.GetComponentsInChildren<Transform>(includeInactive: true)
				where item != null && item.gameObject != null && item.gameObject.activeInHierarchy
				select item.gameObject).Where(IsVerifiedMatchmakingCancelButton)
			group item by item.GetInstanceID() into @group
			select @group.First()).OrderBy(MatchmakingCancelButtonPriority).ThenBy((GameObject item) => GetPath(item).Length).ToArray();
		return new MatchmakingUiState
		{
			Popup = gameObject,
			CancelButton = array.FirstOrDefault(),
			CancelCandidates = array
		};
	}

	private static bool IsAuthoritativeMatchmakingPopup(GameObject gameObject)
	{
		if ((gameObject.name + " " + GetPath(gameObject)).IndexOf("MatchingPopup3D", StringComparison.OrdinalIgnoreCase) < 0)
		{
			return false;
		}
		if (gameObject.name.IndexOf("MatchingPopup3D", StringComparison.OrdinalIgnoreCase) < 0)
		{
			return (from item in gameObject.GetComponents<Component>()
				where item != null
				select item).Any((Component item) => item.GetType().Name.IndexOf("MatchingPopup", StringComparison.OrdinalIgnoreCase) >= 0);
		}
		return true;
	}

	private static bool IsVerifiedMatchmakingCancelButton(GameObject gameObject)
	{
		if (!ContainsAny(gameObject.name + " " + GetPath(gameObject), "CancelButton", "Button_Cancel", "ButtonCancel", "/Cancel") && !HasDescendantText(gameObject, "GLOBAL_CANCEL", "取消匹配", "取消"))
		{
			return false;
		}
		if (gameObject.GetComponent<Button>() != null)
		{
			return true;
		}
		return (from item in gameObject.GetComponents<Component>()
			where item != null
			select item).Any((Component item) => ContainsAny(item.GetType().Name, "PegUIElement", "UIBButton", "NormalButton", "Clickable", "Button"));
	}

	private static int MatchmakingCancelButtonPriority(GameObject gameObject)
	{
		string a = gameObject.name ?? "";
		if (string.Equals(a, "CancelButton", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "Button_Cancel", StringComparison.OrdinalIgnoreCase))
		{
			return 0;
		}
		if (!HasDescendantText(gameObject, "GLOBAL_CANCEL", "取消匹配", "取消"))
		{
			return 2;
		}
		return 1;
	}

	private static object[] ReadConstructedOptions(HashSet<int> currentInputEntities = null)
	{
		object gameState = GetGameState();
		if (!(InvokeNoArg(InvokeNoArg(gameState, "GetOptionsPacket"), "get_List") is IEnumerable enumerable))
		{
			return Array.Empty<object>();
		}
		Dictionary<int, (string CardId, int ZonePosition, int Controller)> entityDetails = new Dictionary<int, (string, int, int)>();
		object obj = InvokeNoArg(gameState, "GetEntityMap");
		IDictionary directMap = ((currentInputEntities != null) ? (obj as IDictionary) : null);
		if (directMap == null && InvokeNoArg(obj, "get_Values") is IEnumerable enumerable2)
		{
			foreach (object item in enumerable2)
			{
				int num = ReadIntMember(item, "GetEntityId", 0);
				if (num > 0)
				{
					entityDetails[num] = (InvokeNoArg(item, "GetCardId")?.ToString() ?? "", ReadIntMember(item, "GetZonePosition", 0), ReadIntMember(item, "GetControllerId", 0));
				}
			}
		}
		List<object> list = new List<object>();
		int num2 = 0;
		foreach (object item2 in enumerable)
		{
			object instance = InvokeNoArg(item2, "get_Main");
			int num3 = ReadIntMember(instance, "get_ID", -1);
			if (num3 > 0)
			{
				currentInputEntities?.Add(num3);
			}
			List<object> list2 = new List<object>();
			if (InvokeNoArg(instance, "get_Targets") is IEnumerable enumerable3)
			{
				foreach (object item3 in enumerable3)
				{
					int num4 = ReadIntMember(item3, "get_ID", -1);
					if (num4 > 0)
					{
						object playErrorInfo = InvokeNoArg(item3, "get_PlayErrorInfo");
						currentInputEntities?.Add(num4);
						list2.Add(new
						{
							entityId = num4,
							valid = IsPlayErrorInfoValid(playErrorInfo),
							playError = DescribePlayErrorInfo(playErrorInfo)
						});
					}
				}
			}
			List<object> list3 = new List<object>();
			int num5 = 0;
			if (InvokeNoArg(item2, "get_Subs") is IEnumerable enumerable4)
			{
				foreach (object item4 in enumerable4)
				{
					int num6 = ReadIntMember(item4, "get_ID", -1);
					if (num6 > 0)
					{
						currentInputEntities?.Add(num6);
					}
					List<object> list4 = new List<object>();
					if (InvokeNoArg(item4, "get_Targets") is IEnumerable enumerable5)
					{
						foreach (object item5 in enumerable5)
						{
							int num7 = ReadIntMember(item5, "get_ID", -1);
							if (num7 > 0)
							{
								object playErrorInfo2 = InvokeNoArg(item5, "get_PlayErrorInfo");
								currentInputEntities?.Add(num7);
								list4.Add(new
								{
									entityId = num7,
									valid = IsPlayErrorInfoValid(playErrorInfo2),
									playError = DescribePlayErrorInfo(playErrorInfo2)
								});
							}
						}
					}
					(string, int, int) tuple = ReadDetails(num6);
					list3.Add(new
					{
						index = num5++,
						entityId = num6,
						cardId = tuple.Item1,
						zonePosition = tuple.Item2,
						powerKeyword = (InvokeNoArg(item4, "get_PowerKeyword")?.ToString() ?? ""),
						playError = DescribePlayErrorInfo(InvokeNoArg(item4, "get_PlayErrorInfo")),
						targets = list4.ToArray()
					});
				}
			}
			list.Add(new
			{
				index = num2,
				type = ReadIntMember(item2, "get_Type", int.MinValue),
				typeName = (InvokeNoArg(item2, "get_Type")?.ToString() ?? ""),
				mainEntityId = num3,
				mainPlayerId = ReadDetails(num3).Controller,
				isTrade = (TryInvokeBool(item2, "IsTrade") || TryInvokeBool(item2, "get_IsTrade") || TryInvokeBool(instance, "IsTrade") || TryInvokeBool(instance, "get_IsTrade")),
				powerKeyword = (InvokeNoArg(instance, "get_PowerKeyword")?.ToString() ?? ""),
				hasValidTarget = TryInvokeBool(instance, "HasValidTarget"),
				playError = DescribePlayErrorInfo(InvokeNoArg(instance, "get_PlayErrorInfo")),
				targets = list2.ToArray(),
				subOptions = list3.ToArray()
			});
			num2++;
		}
		return list.ToArray();
		(string CardId, int ZonePosition, int Controller) ReadDetails(int id)
		{
			if (entityDetails.TryGetValue(id, out (string, int, int) value))
			{
				return value;
			}
			if (directMap == null || id <= 0 || !directMap.Contains(id))
			{
				return default;
			}
			object instance2 = directMap[id];
			value = (InvokeNoArg(instance2, "GetCardId")?.ToString() ?? "", ReadIntMember(instance2, "GetZonePosition", 0), ReadIntMember(instance2, "GetControllerId", 0));
			entityDetails[id] = value;
			return value;
		}
	}

	private static int ReadConstructedOptionsPacketId()
	{
		return ReadIntMember(InvokeNoArg(GetGameState(), "GetOptionsPacket"), "get_ID", 0);
	}

	private object BuildPageDiagnostics(BridgeRequest request)
	{
		int maxObjects = Math.Max(1, GetInt(request.ArgumentsJson, "maxObjects", 48));
		bool includeComponents = GetBool(request.ArgumentsJson, "includeComponents", defaultValue: false);
		int num = 0;
		int num2 = 0;
		bool hasReconnectHelperDialog = false;
		bool hasBattlegroundsEndGameScreen = false;
		bool hasConstructedEndGameScreen = false;
		bool hasQuestNotificationPopup = false;
		bool hasQuestPanel = false;
		bool hasRewardPopup = false;
		bool hasGenericPopup = false;
		bool flag = false;
		bool flag2 = false;
		bool flag3 = false;
		bool flag4 = false;
		bool hasReturnButton = false;
		bool flag5 = false;
		bool flag6 = false;
		bool flag7 = false;
		bool flag8 = false;
		Component component = null;
		Dictionary<int, DiagnosticObjectMatch> matches = new Dictionary<int, DiagnosticObjectMatch>();
		HashSet<int> hashSet = new HashSet<int>();
		object gameState = GetGameState();
		object instance = InvokeNoArg(gameState, "GetGameEntity");
		int gameTurn = ReadIntMember(gameState, "GetTurn", 0);
		bool isBattlegroundsCombatPhase = TryInvokeBool(instance, "IsInBattlegroundsCombatPhase");
		bool isBattlegroundsShopPhase = TryInvokeBool(instance, "IsInBattlegroundsShopPhase");
		string boxState = ReadBoxState(FindTheBoxObject());
		bool flag9 = IsStartScreenBoxState(boxState);
		Component[] array = UnityEngine.Object.FindObjectsOfType<Component>();
		foreach (Component component2 in array)
		{
			if (!TryGetGameObject(component2, out var gameObject) || !IsBridgeVisibleObject(gameObject) || !TryGetInstanceId(gameObject, out var instanceId))
			{
				continue;
			}
			string text = gameObject.name ?? "";
			string path = GetPath(gameObject);
			string text2 = component2.GetType().FullName ?? component2.GetType().Name;
			bool activeInHierarchy = gameObject.activeInHierarchy;
			bool flag10 = IsHiddenBoosterPackRewardObject(gameObject);
			if (hashSet.Add(instanceId))
			{
				num++;
				flag4 |= path.IndexOf("/Gameplay/", StringComparison.OrdinalIgnoreCase) >= 0;
				flag2 |= !flag9 && (string.Equals(path, "/TheBox(Clone)/RootObject/TheBox_Outer/TheBox_CoverRight_mesh/TheBox_CenterDisk/TheBox_CenterDisk_mesh/SecondButton", StringComparison.OrdinalIgnoreCase) || string.Equals(text, "SecondButton", StringComparison.OrdinalIgnoreCase));
				flag3 |= path.IndexOf("/Bacon(Clone)/BaconDisplay/BaconDisplay/Root/PlatformController/BaconLobby_PC", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("BaconLobby", StringComparison.OrdinalIgnoreCase) >= 0;
				flag |= ContainsAny(text, "MatchingPopup", "Matchmaking");
				if (activeInHierarchy && (text.IndexOf("BaconTwoScoop", StringComparison.OrdinalIgnoreCase) >= 0 || IsBattlegroundsEndGamePlacementObject(gameObject)))
				{
					hasBattlegroundsEndGameScreen = true;
					AddMatch(gameObject, "GameOver");
				}
				if (activeInHierarchy && IsConstructedEndGameObject(gameObject))
				{
					hasConstructedEndGameScreen = true;
					AddMatch(gameObject, "ConstructedGameOver");
				}
				if (!flag10 && IsLikelyPagePopupObject(text, path, activeInHierarchy))
				{
					hasGenericPopup = true;
					AddMatch(gameObject, "Popup");
				}
				if (ContainsAny(text, "MatchingPopup", "Matchmaking") || ContainsAny(path, "MatchingPopup", "Matchmaking"))
				{
					flag = true;
					AddMatch(gameObject, "Matching");
				}
				if (IsLikelyQuestNotificationPopupObject(text, path))
				{
					hasQuestNotificationPopup = true;
					AddMatch(gameObject, "QuestNotification");
				}
				if (ContainsAny(text, "QuestLogPanel", "QuestLogScreen", "QuestLogDialog") || ContainsAny(path, "QuestLogPanel", "QuestLogScreen", "QuestLogDialog"))
				{
					hasQuestPanel = true;
					AddMatch(gameObject, "QuestPanel");
				}
				if (!flag10 && (ContainsAny(text, "Reward", "RewardTrack", "RewardChest", "RewardToast", "LootToast", "Prize") || ContainsAny(path, "Reward", "RewardTrack", "RewardChest", "RewardToast", "LootToast", "Prize")) && IsLikelyBlockingRewardObject(text, path, activeInHierarchy))
				{
					hasRewardPopup = true;
					AddMatch(gameObject, "Reward");
				}
				if (ContainsAny(text, "DoneButton", "ReturnButton", "BackButton", "Button_Back", "CancelButton"))
				{
					hasReturnButton = true;
					AddMatch(gameObject, "ReturnButton");
				}
			}
			if (ComponentTypeMatches(component2, "ReconnectHelperDialog"))
			{
				hasReconnectHelperDialog = true;
				AddMatch(gameObject, "ReconnectHelperDialog");
			}
			if (activeInHierarchy && ComponentTypeMatches(component2, "BaconEndGameScreen"))
			{
				hasBattlegroundsEndGameScreen = true;
				AddMatch(gameObject, "GameOver");
			}
			if (ComponentTypeMatches(component2, "QuestNotificationPopup") || ContainsAny(text2, "QuestNotificationPopup"))
			{
				hasQuestNotificationPopup = true;
				AddMatch(gameObject, "QuestNotification");
			}
			if (ContainsAny(text2, "QuestLogPanel", "QuestLogScreen", "QuestLogDialog"))
			{
				hasQuestPanel = true;
				AddMatch(gameObject, "QuestPanel");
			}
			if (!flag10 && ContainsAny(text2, "Reward", "RewardTrack", "RewardChest", "RewardToast", "LootToast", "Prize") && IsLikelyBlockingRewardObject(text, path, activeInHierarchy))
			{
				hasRewardPopup = true;
				AddMatch(gameObject, "Reward");
			}
			if (component == null && string.Equals(component2.GetType().Name, "ChoiceCardMgr", StringComparison.Ordinal) && string.Equals(text, "ChoiceCardMgr(Clone)", StringComparison.Ordinal))
			{
				component = component2;
			}
			if (!activeInHierarchy)
			{
				continue;
			}
			string text3 = ReadLikelyText(component2);
			if (!string.IsNullOrWhiteSpace(text3))
			{
				num2++;
				flag5 |= text3.IndexOf("招揽随从", StringComparison.OrdinalIgnoreCase) >= 0;
				flag6 |= ContainsAny(text3, "选择你的英雄", "选择一位英雄", "选择一个英雄");
				flag7 |= ContainsAny(text3, "进行选择", "选择一个", "选择一项", "发现");
				flag8 |= ContainsAny(text3, "饰品商店", "选择一项并购买");
				flag3 |= text3.IndexOf("欢迎来到酒馆战棋", StringComparison.OrdinalIgnoreCase) >= 0;
				flag |= ContainsAny(text3, "正在寻找对手", "正在匹配", "寻找对手", "匹配中");
				if (ContainsAny(text3, "你的任务", "任务列表", "每日任务"))
				{
					hasQuestPanel = true;
					AddMatch(gameObject, "QuestText");
				}
				if (!flag10 && ContainsAny(text3, "奖励", "已获得", "获得奖励", "奖励路线", "领取"))
				{
					hasRewardPopup = true;
					AddMatch(gameObject, "RewardText");
				}
				if (ContainsAny(text3, "GLOBAL_BACK", "返回"))
				{
					hasReturnButton = true;
					AddMatch(gameObject, "ReturnText");
				}
			}
		}
		bool flag11 = component != null && IsFriendlyChoicesShown(component);
		bool flag12 = flag11 && TryInvokeBool(component, "IsFriendlyMagicItemDiscover");
		flag7 |= flag11 && !flag12;
		bool hasChoicePrompt = flag6 | flag7 | flag12;
		return new
		{
			scene = SceneManager.GetActiveScene().name,
			frame = Time.frameCount,
			boxState = boxState,
			isStartScreenBoxState = flag9,
			gameTurn = gameTurn,
			objectCount = num,
			textScanCount = num2,
			hasReconnectHelperDialog = hasReconnectHelperDialog,
			hasBattlegroundsEndGameScreen = hasBattlegroundsEndGameScreen,
			hasConstructedEndGameScreen = hasConstructedEndGameScreen,
			hasQuestNotificationPopup = hasQuestNotificationPopup,
			hasQuestPanel = hasQuestPanel,
			hasRewardPopup = hasRewardPopup,
			hasGenericPopup = hasGenericPopup,
			hasMatchingPopup = flag,
			hasMainMenuBattlegroundsButton = flag2,
			hasBattlegroundsLobby = flag3,
			hasGameplayPath = flag4,
			hasReturnButton = hasReturnButton,
			hasRecruitText = flag5,
			isBattlegroundsCombatPhase = isBattlegroundsCombatPhase,
			isBattlegroundsShopPhase = isBattlegroundsShopPhase,
			hasChoicePrompt = hasChoicePrompt,
			hasHeroChoicePrompt = flag6,
			hasStandardChoicePrompt = flag7,
			hasTrinketShopPrompt = flag8,
			hasTrinketChoicePrompt = flag12,
			objects = matches.Values.Select((DiagnosticObjectMatch match) => DescribeDiagnosticObject(match, includeComponents)).ToArray()
		};
		void AddMatch(GameObject gameObject2, string reason)
		{
			if (TryGetInstanceId(gameObject2, out var instanceId2))
			{
				if (!matches.TryGetValue(instanceId2, out var value))
				{
					if (matches.Count >= maxObjects)
					{
						return;
					}
					value = new DiagnosticObjectMatch(gameObject2);
					matches[instanceId2] = value;
				}
				value.Reasons.Add(reason);
			}
		}
	}

	private object BuildRewardTrackStatus(BridgeRequest request)
	{
		int maxRewards = Math.Max(1, GetInt(request.ArgumentsJson, "maxRewards", 80));
		return ToRewardTrackPayload(ReadRewardTrackClaimCandidates(GetBool(request.ArgumentsJson, "includeEventTracks", defaultValue: false), GetBool(request.ArgumentsJson, "includeApprenticeTracks", defaultValue: false), GetBool(request.ArgumentsJson, "includePetTracks", defaultValue: false), GetInt(request.ArgumentsJson, "onlyTrackType", 0)), maxRewards);
	}

	private object BuildNewcomerTutorialState()
	{
		bool flag = IsActiveGameInProgress();
		string text = ReadComponentState(InvokeStaticNoArg("Box", "Get") as Component);
		if (string.IsNullOrWhiteSpace(text))
		{
			text = ReadBoxState(GameObject.Find("TheBox(Clone)") ?? GameObject.Find("/TheBox(Clone)"));
		}
		GameObject gameObject = ResolveObject(Selector.From("{\"path\":\"/BaseUI(Clone)/BnetBar/SkipTutButton/SkipTutButton\"}"));
		GameObject gameObject2 = ResolveObject(Selector.From("{\"name\":\"Clickable\",\"pathContains\":\"/RewardScroll Popup Bone/RewardScroll/Clickable\"}"));
		bool hasRewardScroll = FindVisibleRewardScrollComponent() != null || (gameObject2 != null && gameObject2.activeInHierarchy);
		if (flag)
		{
			return new
			{
				activeGameplay = true,
				hasMainMenu = false,
				hasConstructedLobby = false,
				hasPlayButton = false,
				hasTutorialSkip = (gameObject != null && gameObject.activeInHierarchy),
				hasRewardScroll = hasRewardScroll,
				boxState = text
			};
		}
		GameObject gameObject3 = ResolveObject(Selector.From("{\"path\":\"/TheBox(Clone)/RootObject/TheBox_Outer/TheBox_CoverRight_mesh/TheBox_CenterDisk/TheBox_CenterDisk_mesh/FirstButton\"}"));
		GameObject gameObject4 = ResolveObject(Selector.From("{\"path\":\"/Tournament(Clone)/DeckPickerTray(Clone)/Hierarchy_Details/Button_Play/Button_Play/InteractionController\"}"));
		GameObject gameObject5 = ResolveObject(Selector.From("{\"path\":\"/Tournament(Clone)/DeckPickerTray(Clone)\"}"));
		return new
		{
			activeGameplay = false,
			hasMainMenu = (gameObject3 != null && gameObject3.activeInHierarchy),
			hasConstructedLobby = (gameObject5 != null && gameObject5.activeInHierarchy),
			hasPlayButton = (gameObject4 != null && gameObject4.activeInHierarchy),
			hasTutorialSkip = (gameObject != null && gameObject.activeInHierarchy),
			hasRewardScroll = hasRewardScroll,
			boxState = text
		};
	}

	private object BuildPowerOperationState()
	{
		SceneMgr sceneMgr = SceneMgr.Get();
		SceneMgr.Mode mode = sceneMgr?.GetMode() ?? SceneMgr.Mode.INVALID;
		bool flag = sceneMgr?.IsSceneLoaded() ?? false;
		bool flag2 = sceneMgr?.IsTransitionNowOrPending() ?? true;
		return new
		{
			processId = _gameProcessId,
			accountId = NativeLoginStatus.SessionAccountId,
			mode = mode.ToString(),
			loaded = flag,
			transition = flag2,
			safeAtLobby = (((mode == SceneMgr.Mode.HUB || mode == SceneMgr.Mode.TOURNAMENT || mode == SceneMgr.Mode.BACON || mode == SceneMgr.Mode.DRAFT) & flag) && !flag2)
		};
	}

	private static object BuildConstructedLobbyState()
	{
		object instance = InvokeStaticNoArg("SceneMgr", "Get");
		GameObject gameObject = GameObject.Find("/Tournament(Clone)/DeckPickerTray(Clone)") ?? GameObject.Find("Tournament(Clone)/DeckPickerTray(Clone)");
		int visible;
		if (gameObject != null && gameObject.activeInHierarchy && InvokeNoArg(instance, "GetMode")?.ToString() == "TOURNAMENT")
		{
			object obj = InvokeNoArg(instance, "IsSceneLoaded");
			if (obj is bool && (bool)obj)
			{
				obj = InvokeNoArg(instance, "IsTransitionNowOrPending");
				visible = ((obj is bool && !(bool)obj) ? 1 : 0);
				goto IL_009c;
			}
		}
		visible = 0;
		goto IL_009c;
		IL_009c:
		return new
		{
			visible = ((byte)visible != 0)
		};
	}

	private object BuildNewcomerPrerequisiteStatus()
	{
		NewcomerPrerequisiteSnapshot newcomerPrerequisiteSnapshot = ReadNewcomerPrerequisiteSnapshot();
		return new
		{
			supported = newcomerPrerequisiteSnapshot.Supported,
			ready = newcomerPrerequisiteSnapshot.Ready,
			loggedIn = newcomerPrerequisiteSnapshot.LoggedIn,
			inGame = newcomerPrerequisiteSnapshot.InGame,
			rewardTracksReady = newcomerPrerequisiteSnapshot.RewardTracksReady,
			questsReady = newcomerPrerequisiteSnapshot.QuestsReady,
			normalPassUnlocked = newcomerPrerequisiteSnapshot.NormalPassUnlocked,
			apprenticeTrackCount = newcomerPrerequisiteSnapshot.ApprenticeTrackCount,
			apprenticeComplete = newcomerPrerequisiteSnapshot.ApprenticeComplete,
			apprenticeRewardsClaimed = newcomerPrerequisiteSnapshot.ApprenticeRewardsClaimed,
			gateReady = newcomerPrerequisiteSnapshot.GateReady,
			normalRewardUnclaimedCount = newcomerPrerequisiteSnapshot.NormalRewardUnclaimedCount,
			normalRewardClaimableCount = newcomerPrerequisiteSnapshot.NormalRewardClaimableCount,
			hasDailyQuest = newcomerPrerequisiteSnapshot.HasDailyQuest,
			hasWeeklyQuest = newcomerPrerequisiteSnapshot.HasWeeklyQuest,
			goldAvailable = newcomerPrerequisiteSnapshot.GoldAvailable,
			gold = newcomerPrerequisiteSnapshot.Gold,
			storeOpen = newcomerPrerequisiteSnapshot.StoreOpen,
			goldPurchasesEnabled = newcomerPrerequisiteSnapshot.GoldPurchasesEnabled,
			storeTransactionInProgress = newcomerPrerequisiteSnapshot.StoreTransactionInProgress,
			boosterStateReady = newcomerPrerequisiteSnapshot.BoosterStateReady,
			totalTraditionalPacks = newcomerPrerequisiteSnapshot.TotalTraditionalPacks,
			deckStateReady = newcomerPrerequisiteSnapshot.DeckStateReady,
			constructedDeckCount = newcomerPrerequisiteSnapshot.ConstructedDeckCount,
			purchasePending = IsNewcomerPurchasePending(newcomerPrerequisiteSnapshot),
			openPending = IsNewcomerPackOpenPending(newcomerPrerequisiteSnapshot),
			deckEditPending = _newcomerDeckEditInFlight,
			reason = (newcomerPrerequisiteSnapshot.Reason ?? ""),
			prerequisiteQuests = newcomerPrerequisiteSnapshot.PrerequisiteTasks,
			tasks = newcomerPrerequisiteSnapshot.Tasks,
			boosterStacks = newcomerPrerequisiteSnapshot.BoosterStacks,
			goldBoosterOffers = newcomerPrerequisiteSnapshot.GoldBoosterOffers
		};
	}

	private NewcomerPrerequisiteSnapshot ReadNewcomerPrerequisiteSnapshot()
	{
		bool flag = IsActiveGameInProgress();
		object questManager = GetQuestManager();
		bool flag2 = questManager != null && ReadMemberAsBool(questManager, "HasReceivedQuestStatesFromServer", defaultValue: false);
		QuestStatusItem[] array = (flag2 ? ReadActiveQuestDataModels(questManager) : Array.Empty<QuestStatusItem>());
		QuestStatusItem[] prerequisiteTasks = (from task in array
			where IsNewcomerPrerequisiteQuest(task.QuestId)
			orderby task.QuestId
			select task).ToArray();
		RewardTrackReadResult rewardTrackReadResult = ReadRewardTrackClaimCandidates(includeEventTracks: false, includeApprenticeTracks: true, includePetTracks: false, 8);
		RewardTrackReadResult rewardTrackReadResult2 = ReadRewardTrackClaimCandidates(includeEventTracks: false, includeApprenticeTracks: false, includePetTracks: false, 1);
		bool flag3 = rewardTrackReadResult.RewardTracksReady && rewardTrackReadResult2.RewardTracksReady;
		bool flag4 = rewardTrackReadResult.TrackCount == 0 || (rewardTrackReadResult.TrackSummaries.Count > 0 && rewardTrackReadResult.TrackSummaries.All((object summary) => ReadMemberAsBool(summary, "isComplete", defaultValue: false) || ReadMemberAsBool(summary, "expired", defaultValue: false)));
		bool flag5 = rewardTrackReadResult.TrackCount == 0 || (rewardTrackReadResult.DataModelUnclaimedCount == 0 && rewardTrackReadResult.Candidates.All((RewardTrackClaimCandidate candidate) => !candidate.IsClaimable));
		bool flag6 = rewardTrackReadResult2.TrackCount > 0;
		bool flag7 = rewardTrackReadResult.LoggedIn || rewardTrackReadResult2.LoggedIn || IsNetworkLoggedIn();
		bool flag8 = flag7 & flag3 & flag6 & flag4 & flag5;
		NewcomerBoosterStack[] array2 = ReadNewcomerBoosterStacks(out var ready, out var reason);
		ReadNewcomerStoreAvailability(out var storeOpen, out var goldPurchasesEnabled, out var transactionInProgress, out var reason2);
		NewcomerGoldBoosterOffer[] goldBoosterOffers = ReadNewcomerGoldBoosterOffers(out var reason3);
		TryReadGoldBalance(out var gold, out var available, out var reason4);
		int constructedDeckCount = ReadNewcomerConstructedDeckCount(out var ready2, out var reason5);
		int val = Enumerable.Count(rewardTrackReadResult2.Candidates, (RewardTrackClaimCandidate candidate) => candidate.IsClaimable);
		bool flag9 = !flag & flag2 & flag8;
		string reason6;
		if (flag9)
		{
			reason6 = "";
		}
		else if (flag)
		{
			reason6 = "Newcomer prerequisite actions are deferred during active gameplay.";
		}
		else if (flag7)
		{
			if (flag3)
			{
				if (flag6)
				{
					if (!flag4 || !flag5)
					{
						reason6 = "The apprentice reward track is not complete and fully claimed yet.";
					}
					else
					{
						reason6 = ((!flag2) ? "Quest states have not been received from the server yet." : FirstNonEmpty(reason, reason2, reason3, reason4, reason5));
					}
				}
				else
				{
					reason6 = "The normal GLOBAL reward track is not unlocked yet.";
				}
			}
			else
			{
				reason6 = "Reward track state has not been received from the server yet.";
			}
		}
		else
		{
			reason6 = "Network.IsLoggedIn() returned false.";
		}
		return new NewcomerPrerequisiteSnapshot
		{
			Supported = (questManager != null && rewardTrackReadResult.Supported && rewardTrackReadResult2.Supported),
			Ready = flag9,
			LoggedIn = flag7,
			InGame = flag,
			RewardTracksReady = flag3,
			QuestsReady = flag2,
			NormalPassUnlocked = flag6,
			ApprenticeTrackCount = rewardTrackReadResult.TrackCount,
			ApprenticeComplete = flag4,
			ApprenticeRewardsClaimed = flag5,
			GateReady = flag8,
			NormalRewardUnclaimedCount = Math.Max(0, rewardTrackReadResult2.DataModelUnclaimedCount),
			NormalRewardClaimableCount = Math.Max(0, val),
			HasDailyQuest = array.Any((QuestStatusItem task) => string.Equals(task.PoolType, "DAILY", StringComparison.OrdinalIgnoreCase)),
			HasWeeklyQuest = array.Any((QuestStatusItem task) => string.Equals(task.PoolType, "WEEKLY", StringComparison.OrdinalIgnoreCase)),
			GoldAvailable = available,
			Gold = Math.Max(0L, gold),
			StoreOpen = storeOpen,
			GoldPurchasesEnabled = goldPurchasesEnabled,
			StoreTransactionInProgress = transactionInProgress,
			BoosterStateReady = ready,
			TotalTraditionalPacks = array2.Sum((NewcomerBoosterStack stack) => Math.Max(0, stack.Count)),
			DeckStateReady = ready2,
			ConstructedDeckCount = constructedDeckCount,
			Reason = reason6,
			Tasks = array,
			PrerequisiteTasks = prerequisiteTasks,
			BoosterStacks = array2,
			GoldBoosterOffers = goldBoosterOffers
		};
	}

	private NewcomerLoanerDeckStatus ReadNewcomerLoanerDeckStatus()
	{
		try
		{
			object obj = InvokeStaticNoArg("FreeDeckMgr", "Get");
			if (obj == null)
			{
				return NewcomerLoanerDeckStatus.Unavailable("FreeDeckMgr.Get() returned null.");
			}
			object obj2 = InvokeNoArg(obj, "get_Status");
			int num = ((obj2 != null) ? Convert.ToInt32(obj2, CultureInfo.InvariantCulture) : 0);
			string status = obj2?.ToString() ?? "UNKNOWN";
			int num2 = ReadIntValue(InvokeNoArg(obj, "get_ClaimedDeckTemplateId"), -1);
			List<NewcomerLoanerDeckCandidate> list = new List<NewcomerLoanerDeckCandidate>();
			if (ReadIntValue(InvokeNoArg(obj, "GetLoanerDecksCount"), 0) == 0 && num != 0)
			{
				InvokeNoArg(obj, "InitializeLoanerDeckData");
			}
			if (InvokeNoArg(obj, "GetLoanerDecksAsMap") is IEnumerable enumerable)
			{
				foreach (object item in enumerable)
				{
					int num3 = ReadIntValue(ReadMember(item, "Key"), 0);
					object obj3 = ReadMember(item, "Value");
					if (num3 > 0 && obj3 != null)
					{
						string[] array = ((InvokeNoArg(obj3, "GetCardsWithCardID") is IEnumerable source) ? (from object card in source
							select card?.ToString() ?? "" into cardId
							where !string.IsNullOrWhiteSpace(cardId)
							select cardId).ToArray() : Array.Empty<string>());
						int classId = ReadNumericIntValue(InvokeNoArg(obj3, "GetClass"), 0);
						list.Add(new NewcomerLoanerDeckCandidate
						{
							TemplateId = num3,
							Name = (InvokeNoArg(obj3, "get_Name")?.ToString() ?? ""),
							ClassId = classId,
							HasLightningStorm = array.Any(IsLightningStormCardId),
							CardIds = array
						});
					}
				}
			}
			NewcomerLoanerDeckCandidate newcomerLoanerDeckCandidate = (from candidate in list
				where candidate.ClassId == 8
				orderby candidate.TemplateId
				select candidate).FirstOrDefault() ?? (from candidate in list
				where candidate.HasLightningStorm
				orderby candidate.TemplateId
				select candidate).FirstOrDefault();
			NewcomerOwnedDeck newcomerOwnedDeck = ReadOwnedClaimedLoanerDeck(num2);
			if (num == 2 || num2 > 0)
			{
				_newcomerPendingLoanerClaimAt = DateTimeOffset.MinValue;
			}
			bool flag = num == 2 || num2 > 0;
			NewcomerLoanerDeckStatus newcomerLoanerDeckStatus = new NewcomerLoanerDeckStatus();
			newcomerLoanerDeckStatus.Supported = true;
			newcomerLoanerDeckStatus.Ready = num != 0 && (flag || list.Count > 0);
			newcomerLoanerDeckStatus.StatusValue = num;
			newcomerLoanerDeckStatus.Status = status;
			newcomerLoanerDeckStatus.AlreadyClaimed = flag;
			newcomerLoanerDeckStatus.ClaimedTemplateId = num2;
			NewcomerLoanerDeckStatus newcomerLoanerDeckStatus2 = newcomerLoanerDeckStatus;
			bool flag2 = ((num == 1 || num == 4) ? true : false);
			newcomerLoanerDeckStatus2.CanClaimNow = flag2 && num2 <= 0;
			newcomerLoanerDeckStatus.ClaimPending = _newcomerPendingLoanerClaimAt != DateTimeOffset.MinValue && DateTimeOffset.Now - _newcomerPendingLoanerClaimAt < TimeSpan.FromSeconds(60.0);
			newcomerLoanerDeckStatus.PendingTemplateId = _newcomerPendingLoanerTemplateId;
			newcomerLoanerDeckStatus.ShamanTemplateId = (flag ? Math.Max(0, num2) : (newcomerLoanerDeckCandidate?.TemplateId ?? 0));
			newcomerLoanerDeckStatus.ShamanDeckName = ((!flag) ? (newcomerLoanerDeckCandidate?.Name ?? "") : (newcomerOwnedDeck?.Name ?? ""));
			newcomerLoanerDeckStatus.ShamanHasLightningStorm = ((!flag) ? (newcomerLoanerDeckCandidate?.HasLightningStorm ?? false) : (newcomerOwnedDeck?.HasLightningStorm ?? false));
			newcomerLoanerDeckStatus.ClaimedDeckId = newcomerOwnedDeck?.DeckId ?? 0;
			newcomerLoanerDeckStatus.ClaimedDeckName = newcomerOwnedDeck?.Name ?? "";
			newcomerLoanerDeckStatus.ClaimedDeckHasLightningStorm = newcomerOwnedDeck?.HasLightningStorm ?? false;
			newcomerLoanerDeckStatus.Candidates = list.ToArray();
			NewcomerLoanerDeckStatus newcomerLoanerDeckStatus3 = newcomerLoanerDeckStatus;
			string reason;
			if (flag && newcomerOwnedDeck != null)
			{
				reason = "";
			}
			else
			{
				reason = ((newcomerLoanerDeckCandidate == null) ? "No Shaman loaner deck was found." : "");
			}
			newcomerLoanerDeckStatus3.Reason = reason;
			return newcomerLoanerDeckStatus;
		}
		catch (TargetInvocationException ex)
		{
			return NewcomerLoanerDeckStatus.Unavailable(ex.InnerException?.Message ?? ex.Message);
		}
		catch (Exception ex2)
		{
			return NewcomerLoanerDeckStatus.Unavailable(ex2.Message);
		}
	}

	private static object ToNewcomerLoanerDeckStatusPayload(NewcomerLoanerDeckStatus status)
	{
		return new
		{
			supported = status.Supported,
			ready = status.Ready,
			statusValue = status.StatusValue,
			status = status.Status,
			alreadyClaimed = status.AlreadyClaimed,
			claimedTemplateId = status.ClaimedTemplateId,
			canClaimNow = status.CanClaimNow,
			claimPending = status.ClaimPending,
			pendingTemplateId = status.PendingTemplateId,
			shamanTemplateId = status.ShamanTemplateId,
			shamanDeckName = status.ShamanDeckName,
			shamanHasLightningStorm = status.ShamanHasLightningStorm,
			claimedDeckId = status.ClaimedDeckId,
			claimedDeckName = status.ClaimedDeckName,
			claimedDeckHasLightningStorm = status.ClaimedDeckHasLightningStorm,
			reason = status.Reason,
			candidates = status.Candidates.Select((NewcomerLoanerDeckCandidate candidate) => new
			{
				templateId = candidate.TemplateId,
				name = candidate.Name,
				classId = candidate.ClassId,
				hasLightningStorm = candidate.HasLightningStorm,
				cardIds = candidate.CardIds
			}).ToArray()
		};
	}

	private static NewcomerOwnedDeck ReadOwnedNewcomerLightningStormDeck()
	{
		try
		{
			return (from deck in EnumerateNewcomerConstructedDecks(InvokeStaticNoArg("CollectionManager", "Get")).Select((object deck) =>
				{
					string[] source = ((InvokeNoArg(deck, "GetSlots") is IEnumerable source2) ? (from object slot in source2
						where slot != null && ReadIntMember(slot, "get_Count", 0) > 0
						select InvokeNoArg(slot, "get_CardID")?.ToString() ?? "" into cardId
						where !string.IsNullOrWhiteSpace(cardId)
						select cardId).ToArray() : Array.Empty<string>());
					return new NewcomerOwnedDeck
					{
						DeckId = ReadMemberAsLong(deck, "ID", 0L),
						Name = (InvokeNoArg(deck, "get_Name")?.ToString() ?? ""),
						ClassId = ReadNumericIntValue(InvokeNoArg(deck, "GetClass"), 0),
						HasLightningStorm = source.Any(IsLightningStormCardId)
					};
				})
				where deck.DeckId > 0 && deck.HasLightningStorm
				orderby deck.ClassId == 8 descending, deck.Name.IndexOf("备阵", StringComparison.OrdinalIgnoreCase) >= 0 || deck.Name.IndexOf("Loaner", StringComparison.OrdinalIgnoreCase) >= 0 descending, deck.DeckId
				select deck).FirstOrDefault();
		}
		catch
		{
			return null;
		}
	}

	private BridgeResponse ClaimNewcomerShamanLoanerDeck()
	{
		NewcomerPrerequisiteSnapshot newcomerPrerequisiteSnapshot = ReadNewcomerPrerequisiteSnapshot();
		if (!newcomerPrerequisiteSnapshot.Ready || !newcomerPrerequisiteSnapshot.GateReady)
		{
			return BridgeResponse.Failure(string.IsNullOrWhiteSpace(newcomerPrerequisiteSnapshot.Reason) ? "Newcomer prerequisite state is not ready." : newcomerPrerequisiteSnapshot.Reason);
		}
		NewcomerLoanerDeckStatus newcomerLoanerDeckStatus = ReadNewcomerLoanerDeckStatus();
		if (!newcomerLoanerDeckStatus.Supported || !newcomerLoanerDeckStatus.Ready)
		{
			return BridgeResponse.Failure(string.IsNullOrWhiteSpace(newcomerLoanerDeckStatus.Reason) ? "Loaner deck state is not ready." : newcomerLoanerDeckStatus.Reason);
		}
		if (newcomerLoanerDeckStatus.AlreadyClaimed)
		{
			return BridgeResponse.Success(new
			{
				validated = true,
				requestSubmitted = false,
				alreadyClaimed = true,
				claimedTemplateId = newcomerLoanerDeckStatus.ClaimedTemplateId,
				loaner = newcomerLoanerDeckStatus
			});
		}
		if (newcomerLoanerDeckStatus.ClaimPending)
		{
			return BridgeResponse.Success(new
			{
				validated = true,
				requestSubmitted = false,
				pending = true,
				templateId = _newcomerPendingLoanerTemplateId,
				submittedAt = _newcomerPendingLoanerClaimAt.ToString("O"),
				loaner = newcomerLoanerDeckStatus
			});
		}
		if (!newcomerLoanerDeckStatus.CanClaimNow || newcomerLoanerDeckStatus.ShamanTemplateId <= 0 || !newcomerLoanerDeckStatus.ShamanHasLightningStorm)
		{
			return BridgeResponse.Failure(string.IsNullOrWhiteSpace(newcomerLoanerDeckStatus.Reason) ? "The Shaman loaner deck is not claimable now." : newcomerLoanerDeckStatus.Reason);
		}
		try
		{
			object obj = InvokeStaticNoArg("Network", "Get");
			MethodInfo methodInfo = obj?.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) => string.Equals(item.Name, "SendFreeDeckChoice", StringComparison.Ordinal) && item.GetParameters().Length == 2);
			if (methodInfo == null)
			{
				return BridgeResponse.Failure("Network.SendFreeDeckChoice(int,bool) was not found.");
			}
			ParameterInfo[] parameters = methodInfo.GetParameters();
			bool flag = newcomerLoanerDeckStatus.StatusValue == 4;
			methodInfo.Invoke(obj, new object[2]
			{
				ConvertIntArgument(newcomerLoanerDeckStatus.ShamanTemplateId, parameters[0].ParameterType),
				flag
			});
			_newcomerPendingLoanerTemplateId = newcomerLoanerDeckStatus.ShamanTemplateId;
			_newcomerPendingLoanerClaimAt = DateTimeOffset.Now;
			if (!_newcomerRewardDrainInFlight)
			{
				StartCoroutine(DrainNewcomerRewardPopups());
			}
			return BridgeResponse.Success(new
			{
				validated = true,
				requestSubmitted = true,
				method = "Network.SendFreeDeckChoice(templateId,bypassTrialPeriod)",
				templateId = newcomerLoanerDeckStatus.ShamanTemplateId,
				deckName = newcomerLoanerDeckStatus.ShamanDeckName,
				bypassTrialPeriod = flag,
				rewardDrainScheduled = true
			});
		}
		catch (TargetInvocationException ex)
		{
			return BridgeResponse.Failure(ex.InnerException?.Message ?? ex.Message);
		}
		catch (Exception ex2)
		{
			return BridgeResponse.Failure(ex2.Message);
		}
	}

	private IEnumerator DrainNewcomerRewardPopups()
	{
		_newcomerRewardDrainInFlight = true;
		int stableEmptyChecks = 0;
		float deadline = Time.realtimeSinceStartup + 45f;
		yield return new WaitForSecondsRealtime(1f);
		try
		{
			while (Time.realtimeSinceStartup < deadline && stableEmptyChecks < 3 && !IsActiveGameInProgress())
			{
				RewardPopupDismissResult rewardPopupDismissResult = DismissNextNewcomerRewardPopupCore();
				if (rewardPopupDismissResult.Visible || rewardPopupDismissResult.Dismissed)
				{
					stableEmptyChecks = 0;
					Logger.LogInfo("Drained newcomer reward popup kind=" + rewardPopupDismissResult.Kind + " via " + (rewardPopupDismissResult.Method ?? "unknown method") + ".");
				}
				else
				{
					stableEmptyChecks++;
				}
				yield return new WaitForSecondsRealtime(2f);
			}
		}
		finally
		{
			_newcomerRewardDrainInFlight = false;
		}
	}

	private object ReadNewcomerTavernGuideRewardStatus()
	{
		try
		{
			object obj = InvokeStaticNoArg("Hearthstone.Progression.TavernGuideManager", "Get");
			object obj2 = InvokeNoArg(obj, "GetTavernGuideDataModel");
			IEnumerable enumerable = InvokeNoArg(obj2, "get_TavernGuideQuestSetCategories") as IEnumerable;
			if (obj == null || obj2 == null || enumerable == null)
			{
				return new
				{
					ready = false,
					reason = "Tavern guide reward data is not ready.",
					rewards = Array.Empty<object>()
				};
			}
			List<object> list = new List<object>();
			HashSet<int> hashSet = new HashSet<int>();
			object obj3;
			foreach (object item in from object item in enumerable
				where item != null
				select item)
			{
				string category = InvokeNoArg(item, "get_Title")?.ToString() ?? "";
				if (!(InvokeNoArg(item, "get_TavernGuideQuestSets") is IEnumerable source))
				{
					continue;
				}
				foreach (object item2 in from object entry in source
					where entry != null
					select entry)
				{
					object instance = InvokeNoArg(item2, "get_CompletionAchievement");
					int num = ReadIntMember(instance, "get_ID", 0);
					if (num > 0 && hashSet.Add(num))
					{
						obj3 = InvokeIntArgObject(obj, "IsTavernGuideCompletionAchievement", num);
						if (obj3 is bool && (bool)obj3)
						{
							object obj4 = InvokeNoArg(instance, "get_Status");
							bool pendingReward = InvokeTavernGuideAchievementStatusPredicate(obj, "HasPendingAchievementReward", obj4);
							bool grantedReward = InvokeTavernGuideAchievementStatusPredicate(obj, "HasAchievementGrantedReward", obj4);
							bool completed = InvokeTavernGuideAchievementStatusPredicate(obj, "IsACompletedAchievementStatus", obj4);
							list.Add(new
							{
								questSetId = ReadIntMember(item2, "get_ID", 0),
								title = (InvokeNoArg(item2, "get_Title")?.ToString() ?? ""),
								category = category,
								achievementId = num,
								achievementName = (InvokeNoArg(instance, "get_Name")?.ToString() ?? ""),
								status = (obj4?.ToString() ?? ""),
								progress = ReadIntMember(instance, "get_Progress", 0),
								quota = ReadIntMember(instance, "get_Quota", 0),
								rewardSummary = (InvokeNoArg(instance, "get_RewardSummary")?.ToString() ?? ""),
								completed = completed,
								pendingReward = pendingReward,
								grantedReward = grantedReward
							});
						}
					}
				}
			}
			obj3 = InvokeNoArg(obj, "IsTavernGuideActive");
			bool flag = default;
			int num2;
			if (obj3 is bool)
			{
				flag = (bool)obj3;
				num2 = 1;
			}
			else
			{
				num2 = 0;
			}
			int active = num2 & (flag ? 1 : 0);
			obj3 = InvokeNoArg(obj, "HasUnclaimedSetReward");
			bool flag2 = default;
			int num3;
			if (obj3 is bool)
			{
				flag2 = (bool)obj3;
				num3 = 1;
			}
			else
			{
				num3 = 0;
			}
			return new
			{
				ready = true,
				active = ((byte)active != 0),
				hasUnclaimedSetReward = ((byte)((uint)num3 & (flag2 ? 1u : 0u)) != 0),
				rewardCount = list.Count,
				pendingRewardCount = Enumerable.Count(list, (object item) => ReadMemberAsBool(item, "pendingReward", defaultValue: false)),
				grantedRewardCount = Enumerable.Count(list, (object item) => ReadMemberAsBool(item, "grantedReward", defaultValue: false)),
				reason = "",
				rewards = list.ToArray()
			};
		}
		catch (Exception ex)
		{
			return new
			{
				ready = false,
				reason = ((ex is TargetInvocationException && ex.InnerException != null) ? ex.InnerException.Message : ex.Message),
				rewards = Array.Empty<object>()
			};
		}
	}

	private BridgeResponse ClaimNewcomerTavernGuideRewards(BridgeRequest request)
	{
		int num = Math.Min(40, Math.Max(1, GetInt(request.ArgumentsJson, "maxClaims", 40)));
		try
		{
			if (!IsNetworkLoggedIn() || IsActiveGameInProgress())
			{
				return BridgeResponse.Failure("Tavern guide completion rewards require a logged-in account outside an active game.");
			}
			object obj = InvokeStaticNoArg("Hearthstone.Progression.TavernGuideManager", "Get");
			object obj2 = InvokeStaticNoArg("Hearthstone.Progression.AchievementManager", "Get");
			IEnumerable enumerable = InvokeNoArg(InvokeNoArg(obj, "GetTavernGuideDataModel"), "get_TavernGuideQuestSetCategories") as IEnumerable;
			MethodInfo methodInfo = obj2?.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo method) => string.Equals(method.Name, "ClaimAchievementReward", StringComparison.Ordinal) && method.GetParameters().Length == 2);
			if (obj == null || enumerable == null || methodInfo == null)
			{
				return BridgeResponse.Failure("Tavern guide completion reward state is not ready.");
			}
			List<int> list = new List<int>();
			HashSet<int> hashSet = new HashSet<int>();
			bool flag = default;
			foreach (object item in from object item in enumerable
				where item != null
				select item)
			{
				if (!(InvokeNoArg(item, "get_TavernGuideQuestSets") is IEnumerable source))
				{
					continue;
				}
				foreach (object item2 in from object entry in source
					where entry != null
					select entry)
				{
					object instance = InvokeNoArg(item2, "get_CompletionAchievement");
					int num2 = ReadIntMember(instance, "get_ID", 0);
					object status = InvokeNoArg(instance, "get_Status");
					if (num2 <= 0 || !hashSet.Add(num2))
					{
						continue;
					}
					object obj3 = InvokeIntArgObject(obj, "IsTavernGuideCompletionAchievement", num2);
					if (obj3 is bool && (bool)obj3 && InvokeTavernGuideAchievementStatusPredicate(obj, "HasPendingAchievementReward", status))
					{
						ParameterInfo[] parameters = methodInfo.GetParameters();
						obj3 = methodInfo.Invoke(obj2, new object[2]
						{
							ConvertIntArgument(num2, parameters[0].ParameterType),
							ConvertIntArgument(0, parameters[1].ParameterType)
						});
						int num3;
						if (obj3 is bool)
						{
							flag = (bool)obj3;
							num3 = 1;
						}
						else
						{
							num3 = 0;
						}
						if (((uint)num3 & (flag ? 1u : 0u)) != 0)
						{
							list.Add(num2);
						}
						if (list.Count >= num)
						{
							break;
						}
					}
				}
				if (list.Count >= num)
				{
					break;
				}
			}
			if (list.Count > 0 && !_newcomerRewardDrainInFlight)
			{
				StartCoroutine(DrainNewcomerRewardPopups());
			}
			return BridgeResponse.Success(new
			{
				validated = true,
				requestSubmitted = (list.Count > 0),
				method = "AchievementManager.ClaimAchievementReward(achievementId,0)",
				claimedAchievementIds = list.ToArray(),
				rewardDrainScheduled = (list.Count > 0)
			});
		}
		catch (TargetInvocationException ex)
		{
			return BridgeResponse.Failure(ex.InnerException?.Message ?? ex.Message);
		}
		catch (Exception ex2)
		{
			return BridgeResponse.Failure(ex2.Message);
		}
	}

	private static bool InvokeTavernGuideAchievementStatusPredicate(object manager, string methodName, object status)
	{
		if (manager == null || status == null)
		{
			return false;
		}
		MethodInfo methodInfo = manager.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) => string.Equals(item.Name, methodName, StringComparison.Ordinal) && item.GetParameters().Length == 1);
		object obj = methodInfo?.Invoke(methodInfo.IsStatic ? null : manager, new object[1] { status });
		bool flag = default;
		int num;
		if (obj is bool)
		{
			flag = (bool)obj;
			num = 1;
		}
		else
		{
			num = 0;
		}
		return (byte)((uint)num & (flag ? 1u : 0u)) != 0;
	}

	private static bool IsLightningStormCardId(string cardId)
	{
		if (!string.Equals(cardId, "EX1_259", StringComparison.OrdinalIgnoreCase))
		{
			return string.Equals(cardId, "CORE_EX1_259", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private BridgeResponse ExecuteNewcomerPrerequisiteAction(BridgeRequest request)
	{
		int questId = GetInt(request.ArgumentsJson, "questId", 0);
		int num = GetInt(request.ArgumentsJson, "expectedProgress", -1);
		if (!IsNewcomerPrerequisiteQuest(questId))
		{
			return BridgeResponse.Failure("The requested quest is not a supported newcomer Tavern Guide task.");
		}
		NewcomerPrerequisiteSnapshot newcomerPrerequisiteSnapshot = ReadNewcomerPrerequisiteSnapshot();
		if (!newcomerPrerequisiteSnapshot.Ready || !newcomerPrerequisiteSnapshot.GateReady)
		{
			return BridgeResponse.Failure(string.IsNullOrWhiteSpace(newcomerPrerequisiteSnapshot.Reason) ? "Newcomer prerequisite state is not ready." : newcomerPrerequisiteSnapshot.Reason);
		}
		QuestStatusItem questStatusItem = newcomerPrerequisiteSnapshot.PrerequisiteTasks.FirstOrDefault((QuestStatusItem task) => task.QuestId == questId);
		if (questStatusItem == null)
		{
			return BridgeResponse.Success(new
			{
				validated = true,
				requestSubmitted = false,
				alreadyCompleted = true,
				questId = questId
			});
		}
		if (num < 0 || questStatusItem.Progress != num)
		{
			return BridgeResponse.Failure($"Quest {questId} progress changed from expected {num} to {questStatusItem.Progress}; action refused.");
		}
		if (questStatusItem.Quota > 0 && questStatusItem.Progress >= questStatusItem.Quota)
		{
			return BridgeResponse.Success(new
			{
				validated = true,
				requestSubmitted = false,
				alreadyCompleted = true,
				quest = questStatusItem
			});
		}
		switch (questId)
		{
		case 662:
			return PurchaseNewcomerBooster(newcomerPrerequisiteSnapshot, questStatusItem);
		case 663:
			return OpenNewcomerBooster(newcomerPrerequisiteSnapshot, questStatusItem);
		case 666:
			return EditNewcomerDeck(newcomerPrerequisiteSnapshot, questStatusItem);
		case 664:
		case 665:
			return ExecuteNewcomerCraftingPair(newcomerPrerequisiteSnapshot, questStatusItem);
		default:
			return BridgeResponse.Failure("Unsupported newcomer prerequisite quest.");
		}
	}

	private BridgeResponse PurchaseNewcomerBooster(NewcomerPrerequisiteSnapshot snapshot, QuestStatusItem quest)
	{
		if (IsNewcomerPurchasePending(snapshot))
		{
			return BridgeResponse.Success(new
			{
				validated = true,
				requestSubmitted = false,
				pending = true,
				quest = quest,
				boosterId = _newcomerPendingPurchaseBoosterId,
				submittedAt = _newcomerPendingPurchaseAt.ToString("O")
			});
		}
		if (!snapshot.StoreOpen)
		{
			return BridgeResponse.Failure("The Hearthstone store is closed; waiting for StoreManager.IsOpen().");
		}
		if (!snapshot.GoldPurchasesEnabled)
		{
			return BridgeResponse.Failure("Gold purchases are disabled; waiting for StoreManager.IsBuyWithGoldFeatureEnabled().");
		}
		if (snapshot.StoreTransactionInProgress)
		{
			return BridgeResponse.Failure("Another store transaction is still in progress.");
		}
		if (!snapshot.GoldAvailable)
		{
			return BridgeResponse.Failure("Gold balance is not ready; waiting without submitting a purchase.");
		}
		NewcomerGoldBoosterOffer newcomerGoldBoosterOffer = (from item in snapshot.GoldBoosterOffers
			where item.CanBuy && item.Cost > 0 && item.Cost <= snapshot.Gold
			orderby item.Cost, item.IsCatchupPack, item.Premium != 0, item.LatestExpansionOrder descending
			select item).FirstOrDefault();
		if (newcomerGoldBoosterOffer == null)
		{
			return BridgeResponse.Failure("No regular booster pack affordable with the current gold balance was found.");
		}
		return PurchaseNewcomerBoosterViaStore(snapshot, quest, newcomerGoldBoosterOffer);
	}

	private BridgeResponse PurchaseNewcomerBoosterViaStore(NewcomerPrerequisiteSnapshot snapshot, QuestStatusItem quest, NewcomerGoldBoosterOffer offer)
	{
		try
		{
			object obj = InvokeStaticNoArg("StoreManager", "Get");
			if (obj == null)
			{
				return BridgeResponse.Failure("StoreManager.Get() returned null.");
			}
			object obj2 = InvokeStaticNoArg("ShopUtils", "IsGoldVirtualCurrencyEnabled");
			bool flag = default;
			int num;
			if (obj2 is bool)
			{
				flag = (bool)obj2;
				num = 1;
			}
			else
			{
				num = 0;
			}
			bool flag2 = (byte)((uint)num & (flag ? 1u : 0u)) != 0;
			object eventArgs;
			string method;
			if (flag2)
			{
				if (offer.PmtProductId <= 0)
				{
					return BridgeResponse.Failure("Gold is a virtual currency, but the selected booster has no PMT product id.");
				}
				ConstructorInfo constructorInfo = FindLoadedType("BuyPmtProductEventArgs")?.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((ConstructorInfo item) =>
				{
					ParameterInfo[] parameters = item.GetParameters();
					return parameters.Length == 4 && parameters[0].ParameterType == typeof(long) && parameters[1].ParameterType.IsEnum && parameters[2].ParameterType == typeof(int) && parameters[3].ParameterType == typeof(bool);
				});
				if (constructorInfo == null)
				{
					return BridgeResponse.Failure("BuyPmtProductEventArgs(long,CurrencyType,int,bool) was not found.");
				}
				object obj3 = Enum.Parse(constructorInfo.GetParameters()[1].ParameterType, "GOLD", ignoreCase: true);
				eventArgs = constructorInfo.Invoke(new object[4] { offer.PmtProductId, obj3, 1, false });
				method = "StoreManager.StartStoreBuy(BuyPmtProductEventArgs:GOLD)";
			}
			else
			{
				Type type = FindLoadedType("NoGTAPPTransactionData");
				Type type2 = FindLoadedType("BuyNoGTAPPEventArgs");
				object transaction = ((type == null) ? null : Activator.CreateInstance(type));
				PropertyInfo propertyInfo = type?.GetProperty("Product", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				PropertyInfo propertyInfo2 = type?.GetProperty("ProductData", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				PropertyInfo propertyInfo3 = type?.GetProperty("Quantity", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				if (transaction == null || propertyInfo == null || propertyInfo2 == null || propertyInfo3 == null || !propertyInfo.PropertyType.IsEnum)
				{
					return BridgeResponse.Failure("The internal gold-purchase transaction type is incomplete.");
				}
				propertyInfo.SetValue(transaction, Enum.Parse(propertyInfo.PropertyType, "PRODUCT_TYPE_BOOSTER", ignoreCase: true));
				propertyInfo2.SetValue(transaction, offer.BoosterId);
				propertyInfo3.SetValue(transaction, 1);
				ConstructorInfo constructorInfo2 = type2?.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((ConstructorInfo item) =>
				{
					ParameterInfo[] parameters = item.GetParameters();
					return parameters.Length == 1 && parameters[0].ParameterType.IsInstanceOfType(transaction);
				});
				if (constructorInfo2 == null)
				{
					return BridgeResponse.Failure("BuyNoGTAPPEventArgs(NoGTAPPTransactionData) was not found.");
				}
				eventArgs = constructorInfo2.Invoke(new object[1] { transaction });
				method = "StoreManager.StartStoreBuy(BuyNoGTAPPEventArgs)";
			}
			MethodInfo methodInfo = obj.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
			{
				if (!string.Equals(item.Name, "StartStoreBuy", StringComparison.Ordinal))
				{
					return false;
				}
				ParameterInfo[] parameters = item.GetParameters();
				return parameters.Length == 1 && parameters[0].ParameterType.IsInstanceOfType(eventArgs);
			});
			if (methodInfo == null)
			{
				return BridgeResponse.Failure("StoreManager.StartStoreBuy(BuyProductEventArgs) was not found.");
			}
			methodInfo.Invoke(obj, new object[1] { eventArgs });
			_newcomerPendingPurchaseBoosterId = offer.BoosterId;
			_newcomerPendingPurchaseQuestProgress = quest.Progress;
			_newcomerPendingPurchaseGoldBefore = snapshot.Gold;
			_newcomerPendingPurchasePacksBefore = snapshot.TotalTraditionalPacks;
			_newcomerPendingPurchaseAt = DateTimeOffset.Now;
			return BridgeResponse.Success(new
			{
				validated = true,
				requestSubmitted = true,
				method = method,
				product = "PRODUCT_TYPE_BOOSTER",
				goldIsVirtualCurrency = flag2,
				quest = quest,
				offer = offer
			});
		}
		catch (TargetInvocationException ex)
		{
			return BridgeResponse.Failure(ex.InnerException?.Message ?? ex.Message);
		}
		catch (Exception ex2)
		{
			return BridgeResponse.Failure(ex2.Message);
		}
	}

	private BridgeResponse OpenNewcomerBooster(NewcomerPrerequisiteSnapshot snapshot, QuestStatusItem quest)
	{
		if (IsNewcomerPackOpenPending(snapshot))
		{
			return BridgeResponse.Success(new
			{
				validated = true,
				requestSubmitted = false,
				pending = true,
				quest = quest,
				boosterId = _newcomerPendingOpenBoosterId,
				submittedAt = _newcomerPendingOpenAt.ToString("O")
			});
		}
		NewcomerBoosterStack newcomerBoosterStack = (from item in snapshot.BoosterStacks
			where item.Count > 0 && !item.IsCatchupPack && item.Premium == 0
			orderby item.BoosterId == _newcomerPendingPurchaseBoosterId descending, item.Count descending, item.LatestExpansionOrder descending
			select item).FirstOrDefault() ?? (from item in snapshot.BoosterStacks
			where item.Count > 0 && !item.IsCatchupPack
			orderby item.Count descending
			select item).FirstOrDefault();
		if (newcomerBoosterStack == null)
		{
			return BridgeResponse.Failure("No traditional booster pack is available to open.");
		}
		try
		{
			MethodInfo methodInfo = FindLoadedType("BoosterPackUtils")?.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) => string.Equals(item.Name, "OpenBooster", StringComparison.Ordinal) && item.GetParameters().Length == 2);
			if (methodInfo == null)
			{
				return BridgeResponse.Failure("BoosterPackUtils.OpenBooster(int,int) was not found.");
			}
			ParameterInfo[] parameters = methodInfo.GetParameters();
			methodInfo.Invoke(null, new object[2]
			{
				ConvertIntArgument(newcomerBoosterStack.BoosterId, parameters[0].ParameterType),
				ConvertIntArgument(1, parameters[1].ParameterType)
			});
			_newcomerPendingOpenBoosterId = newcomerBoosterStack.BoosterId;
			_newcomerPendingOpenQuestProgress = quest.Progress;
			_newcomerPendingOpenPacksBefore = snapshot.TotalTraditionalPacks;
			_newcomerPendingOpenAt = DateTimeOffset.Now;
			return BridgeResponse.Success(new
			{
				validated = true,
				requestSubmitted = true,
				method = "BoosterPackUtils.OpenBooster(boosterId,1)",
				quest = quest,
				stack = newcomerBoosterStack
			});
		}
		catch (TargetInvocationException ex)
		{
			return BridgeResponse.Failure(ex.InnerException?.Message ?? ex.Message);
		}
		catch (Exception ex2)
		{
			return BridgeResponse.Failure(ex2.Message);
		}
	}

	private BridgeResponse EditNewcomerDeck(NewcomerPrerequisiteSnapshot snapshot, QuestStatusItem quest)
	{
		if (_newcomerDeckEditInFlight)
		{
			return BridgeResponse.Success(new
			{
				validated = true,
				requestSubmitted = false,
				pending = true,
				quest = quest
			});
		}
		try
		{
			object obj = InvokeStaticNoArg("CollectionManager", "Get");
			if (obj == null || !snapshot.DeckStateReady)
			{
				return BridgeResponse.Failure("Constructed deck contents are not ready.");
			}
			int num = 0;
			int num2 = 0;
			int num3 = 0;
			int num4 = 0;
			bool flag = default;
			foreach (object item in EnumerateNewcomerConstructedDecks(obj))
			{
				num++;
				object deck = CreateNewcomerEditableDeckClone(obj, item);
				if (deck == null)
				{
					continue;
				}
				object obj2 = InvokeNoArg(deck, "IsSavingChanges");
				int num5;
				if (obj2 is bool)
				{
					flag = (bool)obj2;
					num5 = 1;
				}
				else
				{
					num5 = 0;
				}
				if (((uint)num5 & (flag ? 1u : 0u)) != 0)
				{
					InvokeNoArg(obj, "ClearEditedDeck");
					continue;
				}
				IEnumerable obj3 = InvokeNoArg(deck, "GetSlots") as IEnumerable;
				object[] array = ((obj3 != null) ? (from object slot in obj3
					where slot != null && ReadIntMember(slot, "get_Count", 0) > 0 && !string.IsNullOrWhiteSpace(InvokeNoArg(slot, "get_CardID")?.ToString())
					select slot).ToArray() : null) ?? Array.Empty<object>();
				if (array.Length < 2)
				{
					InvokeNoArg(obj, "ClearEditedDeck");
					continue;
				}
				HashSet<string> cardIdsInDeck = new HashSet<string>(from slot in array
					select InvokeNoArg(slot, "get_CardID")?.ToString() ?? "" into cardId
					where !string.IsNullOrWhiteSpace(cardId)
					select cardId, StringComparer.OrdinalIgnoreCase);
				IEnumerable obj4 = InvokeNoArg(obj, "GetOwnedCards") as IEnumerable;
				object[] array2 = ((obj4 != null) ? (from object card in obj4
					where card != null && ReadIntMember(card, "get_OwnedCount", 0) > 0 && IsOwnedNewcomerDeckReplacementCandidate(deck, card) && !cardIdsInDeck.Contains(InvokeNoArg(card, "get_CardId")?.ToString() ?? "")
					orderby ReadIntMember(card, "get_OwnedCount", 0) descending, ReadIntMember(card, "get_ManaCost", 0)
					select card).ToArray() : null) ?? Array.Empty<object>();
				object[] array3 = array.OrderByDescending((object slot) => ReadIntMember(slot, "get_Count", 0)).ToArray();
				foreach (object instance in array3)
				{
					string text = InvokeNoArg(instance, "get_CardID")?.ToString() ?? "";
					object obj5 = InvokeNoArg(instance, "get_PreferredPremium");
					int originalSourceCount = ReadNewcomerDeckCardCount(deck, text);
					num2++;
					if (string.IsNullOrWhiteSpace(text) || obj5 == null || !TryMutateNewcomerDeckCard(deck, "RemoveCard", text, obj5))
					{
						continue;
					}
					num3++;
					object obj6 = null;
					string text2 = null;
					object premium = null;
					object[] array4 = array2;
					foreach (object obj7 in array4)
					{
						string text3 = InvokeNoArg(obj7, "get_CardId")?.ToString() ?? "";
						object obj8 = InvokeNoArg(obj7, "get_PremiumType");
						num4++;
						if (!string.IsNullOrWhiteSpace(text3) && obj8 != null && TryMutateNewcomerDeckCard(deck, "AddCard", text3, obj8))
						{
							obj6 = obj7;
							text2 = text3;
							premium = obj8;
							break;
						}
					}
					if (obj6 == null)
					{
						TryMutateNewcomerDeckCard(deck, "AddCard", text, obj5);
						continue;
					}
					int originalTargetCount = Math.Max(0, ReadNewcomerDeckCardCount(deck, text2) - 1);
					if (!TrySendNewcomerDeckChanges(deck, out var methodName, out var error))
					{
						TryMutateNewcomerDeckCard(deck, "RemoveCard", text2, premium);
						TryMutateNewcomerDeckCard(deck, "AddCard", text, obj5);
						InvokeNoArg(obj, "ClearEditedDeck");
						return BridgeResponse.Failure(error);
					}
					_newcomerDeckEditInFlight = true;
					StartCoroutine(RestoreNewcomerDeckAfterEdit(obj, ReadMemberAsLong(deck, "ID", 0L), text, obj5, originalSourceCount, text2, originalTargetCount));
					return BridgeResponse.Success(new
					{
						validated = true,
						requestSubmitted = true,
						method = methodName,
						quest = quest,
						deckId = ReadMemberAsLong(deck, "ID", 0L),
						deckName = (InvokeNoArg(deck, "get_Name")?.ToString() ?? ""),
						sourceCardId = text,
						targetCardId = text2,
						restorationScheduled = true
					});
				}
				InvokeNoArg(obj, "ClearEditedDeck");
			}
			return BridgeResponse.Failure("No owned replacement pair could be saved without changing deck size. " + $"decks={num}, remove={num3}/{num2}, add=0/{num4}.");
		}
		catch (TargetInvocationException ex)
		{
			return BridgeResponse.Failure(ex.InnerException?.Message ?? ex.Message);
		}
		catch (Exception ex2)
		{
			return BridgeResponse.Failure(ex2.Message);
		}
	}

	private object BuildNewcomerCraftingDiagnostics()
	{
		try
		{
			TryReadDustBalance(out var spendableDust, out var massDisenchantDust, out var available, out var reason);
			var array = (from candidate in ReadNewcomerCraftingCandidates().Take(20)
				select new { candidate.CardId, candidate.Name, candidate.OwnedCount, candidate.BuyValue, candidate.SellValue, candidate.NetDustCost }).ToArray();
			bool ready = (array.Length != 0) & available;
			long spendableDust2 = spendableDust;
			long massDisenchantDust2 = massDisenchantDust;
			bool dustAvailable = available;
			string reason2;
			if (array.Length != 0)
			{
				reason2 = (available ? "" : reason);
			}
			else
			{
				reason2 = "No normal craftable card is available.";
			}
			return new
			{
				ready = ready,
				spendableDust = spendableDust2,
				massDisenchantDust = massDisenchantDust2,
				dustAvailable = dustAvailable,
				reason = reason2,
				candidates = array
			};
		}
		catch (Exception ex)
		{
			return new
			{
				ready = false,
				reason = ((ex is TargetInvocationException && ex.InnerException != null) ? ex.InnerException.Message : ex.Message),
				candidates = Array.Empty<object>()
			};
		}
	}

	private BridgeResponse ExecuteNewcomerCraftingPair(NewcomerPrerequisiteSnapshot snapshot, QuestStatusItem quest)
	{
		QuestStatusItem[] source = snapshot.PrerequisiteTasks.Where((QuestStatusItem task) =>
		{
			int questId = task.QuestId;
			return (uint)(questId - 664) <= 1u;
		}).ToArray();
		if (_newcomerCraftingInFlight || (_newcomerPendingCraftingAt != DateTimeOffset.MinValue && source.Any((QuestStatusItem task) => task.Progress < task.Quota) && DateTimeOffset.Now - _newcomerPendingCraftingAt < TimeSpan.FromSeconds(60.0)))
		{
			return BridgeResponse.Success(new
			{
				validated = true,
				requestSubmitted = false,
				pending = true,
				quest = quest,
				submittedAt = _newcomerPendingCraftingAt.ToString("O")
			});
		}
		try
		{
			TryReadDustBalance(out var spendableDust, out var _, out var available, out var reason);
			if (!available)
			{
				return BridgeResponse.Failure(reason);
			}
			NewcomerCraftingCandidate newcomerCraftingCandidate = (from item in ReadNewcomerCraftingCandidates()
				where item.OwnedCount == 0
				select item).FirstOrDefault();
			if (newcomerCraftingCandidate == null)
			{
				return BridgeResponse.Failure("No unowned normal craftable card is available for a reversible craft/disenchant pair.");
			}
			if (newcomerCraftingCandidate.NetDustCost > spendableDust)
			{
				return BridgeResponse.Failure($"Crafting pair requires {newcomerCraftingCandidate.NetDustCost} dust but only {spendableDust} is spendable.");
			}
			object obj = InvokeStaticNoArg("CollectionManager", "Get");
			if (obj == null)
			{
				return BridgeResponse.Failure("The native crafting transaction entry point is not ready.");
			}
			int num = ReadNewcomerCollectionCardCount(obj, newcomerCraftingCandidate.CardId, 0);
			if (num != 0)
			{
				return BridgeResponse.Failure("The selected card is no longer unowned in normal quality.");
			}
			_newcomerPendingCraftingAt = DateTimeOffset.Now;
			_newcomerCraftingInFlight = true;
			StartCoroutine(CompleteNewcomerCraftingPair(newcomerCraftingCandidate, num, spendableDust));
			if (!_newcomerRewardDrainInFlight)
			{
				StartCoroutine(DrainNewcomerRewardPopups());
			}
			return BridgeResponse.Success(new
			{
				validated = true,
				requestSubmitted = true,
				method = "Network.CraftingTransaction(create:1), then disenchant:1 after acknowledgement",
				quest = quest,
				cardId = newcomerCraftingCandidate.CardId,
				cardName = newcomerCraftingCandidate.Name,
				normalOwnedBefore = num,
				expectedDustCost = newcomerCraftingCandidate.NetDustCost,
				cardRestorationScheduled = true,
				rewardDrainScheduled = true
			});
		}
		catch (TargetInvocationException ex)
		{
			return BridgeResponse.Failure(ex.InnerException?.Message ?? ex.Message);
		}
		catch (Exception ex2)
		{
			return BridgeResponse.Failure(ex2.Message);
		}
	}

	private IEnumerator CompleteNewcomerCraftingPair(NewcomerCraftingCandidate candidate, int originalNormalOwned, long originalSpendableDust)
	{
		try
		{
			if (!TrySubmitNewcomerCraftingTransaction(candidate, 0, 1, out var createCost, out var error))
			{
				Logger.LogWarning("Unable to submit newcomer create transaction: " + error);
				yield break;
			}
			object collectionManager = InvokeStaticNoArg("CollectionManager", "Get");
			float createDeadline = Time.realtimeSinceStartup + 30f;
			bool createAcknowledged = false;
			while (Time.realtimeSinceStartup < createDeadline)
			{
				createAcknowledged = ReadNewcomerCollectionCardCount(collectionManager, candidate.CardId, 0) == originalNormalOwned + 1;
				if (createAcknowledged)
				{
					break;
				}
				yield return new WaitForSecondsRealtime(0.5f);
			}
			if (!createAcknowledged)
			{
				Logger.LogWarning("Newcomer create transaction was not acknowledged in 30 seconds. card=" + candidate.CardId + ".");
				yield break;
			}
			yield return new WaitForSecondsRealtime(2f);
			if (!TrySubmitNewcomerCraftingTransaction(candidate, 1, 0, out var disenchantCost, out var error2))
			{
				Logger.LogError("Newcomer card was created but cleanup disenchant could not be submitted: " + error2 + "; card=" + candidate.CardId + ".");
				yield break;
			}
			float restoreDeadline = Time.realtimeSinceStartup + 30f;
			bool restored = false;
			while (Time.realtimeSinceStartup < restoreDeadline)
			{
				restored = ReadNewcomerCollectionCardCount(collectionManager, candidate.CardId, 0) == originalNormalOwned;
				if (restored)
				{
					break;
				}
				yield return new WaitForSecondsRealtime(0.5f);
			}
			if (restored)
			{
				TryReadDustBalance(out var spendableDust, out var _, out var _, out var _);
				Logger.LogInfo("Newcomer craft/disenchant pair completed and card count was restored. " + $"card={candidate.CardId}, dust={originalSpendableDust}->{spendableDust}, " + $"transactions={createCost},{disenchantCost}.");
			}
			else
			{
				Logger.LogError("Newcomer card restoration was not acknowledged in 30 seconds. card=" + candidate.CardId + ".");
			}
		}
		finally
		{
			_newcomerCraftingInFlight = false;
		}
	}

	private BridgeResponse RestoreSpecificNewcomerCraftedCard(BridgeRequest request)
	{
		if (_newcomerCraftingInFlight)
		{
			return BridgeResponse.Success(new
			{
				validated = true,
				requestSubmitted = false,
				pending = true
			});
		}
		string cardId = GetString(request.ArgumentsJson, "cardId") ?? "";
		int num = GetInt(request.ArgumentsJson, "expectedCurrentCount", -1);
		int num2 = GetInt(request.ArgumentsJson, "expectedRestoredCount", -1);
		if (string.IsNullOrWhiteSpace(cardId) || num < 0 || num2 != num + 1)
		{
			return BridgeResponse.Failure("cardId, expectedCurrentCount and expectedRestoredCount=current+1 are required.");
		}
		try
		{
			int num3 = ReadNewcomerCollectionCardCount(InvokeStaticNoArg("CollectionManager", "Get"), cardId, 0);
			if (num3 == num2)
			{
				return BridgeResponse.Success(new
				{
					validated = true,
					requestSubmitted = false,
					verified = true,
					cardId = cardId,
					currentCount = num3
				});
			}
			if (num3 != num)
			{
				return BridgeResponse.Failure($"Card {cardId} count is {num3}; expected {num} before exact restoration.");
			}
			NewcomerCraftingCandidate newcomerCraftingCandidate = ReadNewcomerCraftingCandidates().FirstOrDefault((NewcomerCraftingCandidate item) => string.Equals(item.CardId, cardId, StringComparison.OrdinalIgnoreCase));
			if (newcomerCraftingCandidate == null)
			{
				return BridgeResponse.Failure("Card " + cardId + " is not currently craftable.");
			}
			if (!TrySubmitNewcomerCraftingTransaction(newcomerCraftingCandidate, 0, 1, out var expectedCost, out var error))
			{
				return BridgeResponse.Failure(error);
			}
			_newcomerCraftingInFlight = true;
			StartCoroutine(VerifySpecificNewcomerCardRestoration(cardId, num2));
			return BridgeResponse.Success(new
			{
				validated = true,
				requestSubmitted = true,
				verified = false,
				method = "Network.CraftingTransaction(create:1)",
				cardId = cardId,
				currentCount = num3,
				expectedRestoredCount = num2,
				expectedCost = expectedCost
			});
		}
		catch (TargetInvocationException ex)
		{
			return BridgeResponse.Failure(ex.InnerException?.Message ?? ex.Message);
		}
		catch (Exception ex2)
		{
			return BridgeResponse.Failure(ex2.Message);
		}
	}

	private IEnumerator VerifySpecificNewcomerCardRestoration(string cardId, int expectedRestoredCount)
	{
		float deadline = Time.realtimeSinceStartup + 30f;
		bool verified = false;
		try
		{
			object collectionManager = InvokeStaticNoArg("CollectionManager", "Get");
			while (Time.realtimeSinceStartup < deadline)
			{
				verified = ReadNewcomerCollectionCardCount(collectionManager, cardId, 0) == expectedRestoredCount;
				if (verified)
				{
					break;
				}
				yield return new WaitForSecondsRealtime(0.5f);
			}
			if (verified)
			{
				Logger.LogInfo("Exact newcomer crafted-card restoration was verified. card=" + cardId + ".");
			}
			else
			{
				Logger.LogError("Exact newcomer crafted-card restoration was not verified in 30 seconds. card=" + cardId + ".");
			}
		}
		finally
		{
			_newcomerCraftingInFlight = false;
		}
	}

	private static bool TrySubmitNewcomerCraftingTransaction(NewcomerCraftingCandidate candidate, int normalDisenchantCount, int normalCreateCount, out int expectedCost, out string error)
	{
		expectedCost = 0;
		error = "";
		try
		{
			Type type = FindLoadedType("CraftingPendingTransaction");
			object obj = ((type == null) ? null : Activator.CreateInstance(type));
			object obj2 = InvokeStaticNoArg("Network", "Get");
			object obj3 = InvokeStaticNoArg("CollectionManager", "Get");
			MethodInfo methodInfo = obj2?.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo method) => string.Equals(method.Name, "CraftingTransaction", StringComparison.Ordinal) && method.GetParameters().Length == 6);
			if (obj == null || obj3 == null || methodInfo == null)
			{
				error = "The native crafting transaction entry point is not ready.";
				return false;
			}
			SetNewcomerCraftingTransactionField(obj, "CardID", candidate.CardId);
			SetNewcomerCraftingTransactionField(obj, "Premium", candidate.Premium);
			SetNewcomerCraftingTransactionField(obj, "CardValueOverridden", candidate.OverrideActive);
			SetNewcomerCraftingTransactionField(obj, "NormalDisenchantCount", normalDisenchantCount);
			SetNewcomerCraftingTransactionField(obj, "NormalCreateCount", normalCreateCount);
			expectedCost = ((obj.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo method) => string.Equals(method.Name, "GetExpectedTransactionCost", StringComparison.Ordinal) && method.GetParameters().Length == 1 && method.GetParameters()[0].ParameterType == typeof(string))?.Invoke(obj, new object[1] { candidate.CardId }) is int num) ? num : (normalCreateCount * candidate.BuyValue - normalDisenchantCount * candidate.SellValue));
			if (normalCreateCount > 0)
			{
				TryReadDustBalance(out var spendableDust, out var _, out var available, out var reason);
				if (!available || expectedCost > spendableDust)
				{
					error = (available ? $"Crafting requires {expectedCost} dust but only {spendableDust} is spendable." : reason);
					return false;
				}
			}
			int num2 = ReadNewcomerCollectionCardCount(obj3, candidate.CardId, 0);
			int value = ReadNewcomerCollectionCardCount(obj3, candidate.CardId, 1);
			int value2 = ReadNewcomerCollectionCardCount(obj3, candidate.CardId, 3);
			int value3 = ReadNewcomerCollectionCardCount(obj3, candidate.CardId, 2);
			if (normalDisenchantCount > 0 && num2 < normalDisenchantCount)
			{
				error = "The selected normal card is no longer available to disenchant.";
				return false;
			}
			ParameterInfo[] parameters = methodInfo.GetParameters();
			methodInfo.Invoke(obj2, new object[6]
			{
				obj,
				ConvertIntArgument(expectedCost, parameters[1].ParameterType),
				ConvertIntArgument(num2, parameters[2].ParameterType),
				ConvertIntArgument(value, parameters[3].ParameterType),
				ConvertIntArgument(value2, parameters[4].ParameterType),
				ConvertIntArgument(value3, parameters[5].ParameterType)
			});
			return true;
		}
		catch (TargetInvocationException ex)
		{
			error = ex.InnerException?.Message ?? ex.Message;
			return false;
		}
		catch (Exception ex2)
		{
			error = ex2.Message;
			return false;
		}
	}

	private static NewcomerCraftingCandidate[] ReadNewcomerCraftingCandidates()
	{
		object obj = InvokeStaticNoArg("CollectionManager", "Get");
		MethodInfo methodInfo = FindLoadedType("CraftingManager")?.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo method) => string.Equals(method.Name, "GetCardValue", StringComparison.Ordinal) && method.GetParameters().Length == 2 && method.GetParameters()[0].ParameterType == typeof(string));
		if (obj == null || methodInfo == null || !(InvokeNoArg(obj, "GetAllCards") is IEnumerable source))
		{
			return Array.Empty<NewcomerCraftingCandidate>();
		}
		List<NewcomerCraftingCandidate> list = new List<NewcomerCraftingCandidate>();
		bool flag = default;
		foreach (object item in from object entry in source
			where entry != null
			select entry)
		{
			object obj2 = InvokeNoArg(item, "get_PremiumType");
			int num = ReadNumericIntValue(obj2, -1);
			string text = InvokeNoArg(item, "get_CardId")?.ToString() ?? "";
			int ownedCount = ReadIntMember(item, "get_OwnedCount", 0);
			if (obj2 == null || num != 0 || string.IsNullOrWhiteSpace(text))
			{
				continue;
			}
			object obj3 = InvokeNoArg(item, "get_IsCraftable");
			if (!(obj3 is bool) || !(bool)obj3 || ReadMemberAsBool(item, "IsHeroSkin", defaultValue: false))
			{
				continue;
			}
			ParameterInfo[] parameters = methodInfo.GetParameters();
			object obj4 = methodInfo.Invoke(null, new object[2]
			{
				text,
				parameters[1].ParameterType.IsInstanceOfType(obj2) ? obj2 : ConvertIntArgument(num, parameters[1].ParameterType)
			});
			int num2 = ReadIntMember(obj4, "GetBuyValue", 0);
			int num3 = ReadIntMember(obj4, "GetSellValue", 0);
			if (obj4 != null && num2 > 0 && num3 > 0)
			{
				NewcomerCraftingCandidate newcomerCraftingCandidate = new NewcomerCraftingCandidate
				{
					CardId = text,
					Name = (InvokeNoArg(item, "get_Name")?.ToString() ?? ""),
					Premium = obj2,
					OwnedCount = ownedCount,
					BuyValue = num2,
					SellValue = num3
				};
				obj3 = InvokeNoArg(obj4, "IsOverrideActive");
				int num4;
				if (obj3 is bool)
				{
					flag = (bool)obj3;
					num4 = 1;
				}
				else
				{
					num4 = 0;
				}
				newcomerCraftingCandidate.OverrideActive = (byte)((uint)num4 & (flag ? 1u : 0u)) != 0;
				list.Add(newcomerCraftingCandidate);
			}
		}
		return (from candidate in list
			orderby candidate.NetDustCost, candidate.BuyValue
			select candidate).ThenBy((NewcomerCraftingCandidate candidate) => candidate.CardId, StringComparer.OrdinalIgnoreCase).ToArray();
	}

	private static void SetNewcomerCraftingTransactionField(object transaction, string fieldName, object value)
	{
		FieldInfo fieldInfo = transaction?.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		if (fieldInfo == null)
		{
			throw new MissingFieldException(transaction?.GetType().FullName ?? "CraftingPendingTransaction", fieldName);
		}
		if (value != null && !fieldInfo.FieldType.IsInstanceOfType(value))
		{
			value = ConvertIntArgument(Convert.ToInt32(value, CultureInfo.InvariantCulture), fieldInfo.FieldType);
		}
		fieldInfo.SetValue(transaction, value);
	}

	private static int ReadNewcomerCollectionCardCount(object collectionManager, string cardId, int premiumValue)
	{
		MethodInfo methodInfo = collectionManager?.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) => string.Equals(item.Name, "GetNumCopiesInCollection", StringComparison.Ordinal) && item.GetParameters().Length == 2 && item.GetParameters()[0].ParameterType == typeof(string));
		if (methodInfo == null)
		{
			return 0;
		}
		ParameterInfo[] parameters = methodInfo.GetParameters();
		object obj = methodInfo.Invoke(collectionManager, new object[2]
		{
			cardId,
			ConvertIntArgument(premiumValue, parameters[1].ParameterType)
		});
		if (obj is int)
		{
			return (int)obj;
		}
		return 0;
	}

	private object BuildNewcomerDeckEditDiagnostics()
	{
		object obj = InvokeStaticNoArg("CollectionManager", "Get");
		if (obj == null)
		{
			return new
			{
				ready = false,
				reason = "CollectionManager.Get() returned null."
			};
		}
		IEnumerable obj2 = InvokeNoArg(obj, "GetOwnedCards") as IEnumerable;
		object[] array = ((obj2 != null) ? (from object card in obj2
			where card != null
			select card).ToArray() : null) ?? Array.Empty<object>();
		object[] playableOwned = array.Where((object card) =>
		{
			int num2 = ReadNumericIntValue(InvokeNoArg(card, "get_CardType"), 0);
			return ((uint)(num2 - 4) <= 1u || num2 == 7 || num2 == 39) ? true : false;
		}).ToArray();
		var array2 = EnumerateNewcomerConstructedDecks(obj).Take(20).Select((object deck) =>
		{
			IEnumerable obj4 = InvokeNoArg(deck, "GetSlots") as IEnumerable;
			object[] array3 = ((obj4 != null) ? (from object slot in obj4
				where slot != null
				select slot).ToArray() : null) ?? Array.Empty<object>();
			HashSet<string> inDeck = new HashSet<string>(from slot in array3
				select InvokeNoArg(slot, "get_CardID")?.ToString() ?? "" into cardId
				where !string.IsNullOrWhiteSpace(cardId)
				select cardId, StringComparer.OrdinalIgnoreCase);
			object[] array4 = playableOwned.Where((object card) => IsOwnedNewcomerDeckReplacementCandidate(deck, card)).ToArray();
			object[] array5 = array4.Where((object card) => !inDeck.Contains(InvokeNoArg(card, "get_CardId")?.ToString() ?? "")).ToArray();
			long deckId = ReadMemberAsLong(deck, "ID", 0L);
			string? obj5 = InvokeNoArg(deck, "get_Name")?.ToString() ?? "";
			string? deckClass = InvokeNoArg(deck, "GetClass")?.ToString() ?? "";
			object obj6 = InvokeNoArg(deck, "get_IsStandardDeck");
			bool flag2 = default;
			int num2;
			if (obj6 is bool)
			{
				flag2 = (bool)obj6;
				num2 = 1;
			}
			else
			{
				num2 = 0;
			}
			return new
			{
				deckId = deckId,
				name = obj5,
				deckClass = deckClass,
				standard = ((byte)((uint)num2 & (flag2 ? 1u : 0u)) != 0),
				slotCount = array3.Length,
				playableOwnedCount = playableOwned.Length,
				compatibleOwnedCount = array4.Length,
				absentCompatibleCount = array5.Length,
				sample = (from card in array5.Take(8)
					select new
					{
						cardId = (InvokeNoArg(card, "get_CardId")?.ToString() ?? ""),
						name = (InvokeNoArg(card, "get_Name")?.ToString() ?? ""),
						cardClass = (InvokeNoArg(card, "get_Class")?.ToString() ?? ""),
						cardType = (InvokeNoArg(card, "get_CardType")?.ToString() ?? ""),
						premium = (InvokeNoArg(card, "get_PremiumType")?.ToString() ?? ""),
						owned = ReadIntMember(card, "get_OwnedCount", 0)
					}).ToArray()
			};
		}).ToArray();
		object obj3 = InvokeNoArg(obj, "AreAllDeckContentsReady");
		bool flag = default;
		int num;
		if (obj3 is bool)
		{
			flag = (bool)obj3;
			num = 1;
		}
		else
		{
			num = 0;
		}
		return new
		{
			ready = ((byte)((uint)num & (flag ? 1u : 0u)) != 0),
			ownedCount = array.Length,
			playableOwnedCount = playableOwned.Length,
			deckCount = array2.Length,
			decks = array2
		};
	}

	private IEnumerator RestoreNewcomerDeckAfterEdit(object manager, long deckId, string sourceCardId, object sourcePremium, int originalSourceCount, string targetCardId, int originalTargetCount)
	{
		InvokeNoArg(manager, "ClearEditedDeck");
		float deadline = Time.realtimeSinceStartup + 30f;
		object savedBaseDeck = null;
		while (Time.realtimeSinceStartup < deadline)
		{
			savedBaseDeck = FindNewcomerConstructedDeckById(manager, deckId);
			if (ReadNewcomerDeckCardCount(savedBaseDeck, sourceCardId) == originalSourceCount - 1 && ReadNewcomerDeckCardCount(savedBaseDeck, targetCardId) == originalTargetCount + 1)
			{
				break;
			}
			yield return new WaitForSecondsRealtime(0.5f);
		}
		try
		{
			if (savedBaseDeck == null || ReadNewcomerDeckCardCount(savedBaseDeck, sourceCardId) != originalSourceCount - 1 || ReadNewcomerDeckCardCount(savedBaseDeck, targetCardId) != originalTargetCount + 1)
			{
				Logger.LogWarning($"Newcomer deck edit was not acknowledged in 30 seconds; automatic restoration was deferred. deck={deckId}.");
				yield break;
			}
			InvokeNoArg(manager, "ClearEditedDeck");
			object deck = CreateNewcomerEditableDeckClone(manager, savedBaseDeck);
			object obj = FindNewcomerDeckCardPremium(deck, targetCardId);
			bool flag = obj != null && TryMutateNewcomerDeckCard(deck, "RemoveCard", targetCardId, obj);
			if (!flag || !TryMutateNewcomerDeckCard(deck, "AddCard", sourceCardId, sourcePremium))
			{
				if (flag)
				{
					TryMutateNewcomerDeckCard(deck, "AddCard", targetCardId, obj);
				}
				Logger.LogWarning("Unable to restore the temporary newcomer deck replacement locally.");
				yield break;
			}
			if (!TrySendNewcomerDeckChanges(deck, out var _, out var error))
			{
				Logger.LogWarning("Unable to submit newcomer deck restoration: " + error);
				yield break;
			}
			InvokeNoArg(manager, "ClearEditedDeck");
			float restoreDeadline = Time.realtimeSinceStartup + 30f;
			bool restored = false;
			while (Time.realtimeSinceStartup < restoreDeadline)
			{
				object deck2 = FindNewcomerConstructedDeckById(manager, deckId);
				restored = ReadNewcomerDeckCardCount(deck2, sourceCardId) == originalSourceCount && ReadNewcomerDeckCardCount(deck2, targetCardId) == originalTargetCount;
				if (restored)
				{
					break;
				}
				yield return new WaitForSecondsRealtime(0.5f);
			}
			if (restored)
			{
				Logger.LogInfo($"The temporary newcomer deck replacement was restored and verified through CollectionDeck.SendChanges. deck={deckId}.");
			}
			else
			{
				Logger.LogWarning($"Newcomer deck restoration was submitted but not verified in 30 seconds. deck={deckId}.");
			}
		}
		finally
		{
			UnityBridgePlugin unityBridgePlugin = this;
			InvokeNoArg(manager, "ClearEditedDeck");
			unityBridgePlugin._newcomerDeckEditInFlight = false;
		}
	}

	private BridgeResponse RestoreSpecificNewcomerDeckEdit(BridgeRequest request)
	{
		if (_newcomerDeckEditInFlight)
		{
			return BridgeResponse.Success(new
			{
				validated = true,
				requestSubmitted = false,
				pending = true
			});
		}
		long num = GetInt(request.ArgumentsJson, "deckId", 0);
		string text = GetString(request.ArgumentsJson, "sourceCardId") ?? "";
		string text2 = GetString(request.ArgumentsJson, "targetCardId") ?? "";
		int num2 = GetInt(request.ArgumentsJson, "originalSourceCount", -1);
		int num3 = GetInt(request.ArgumentsJson, "originalTargetCount", -1);
		if (num <= 0 || string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(text2) || num2 <= 0 || num3 < 0)
		{
			return BridgeResponse.Failure("deckId, sourceCardId, targetCardId, originalSourceCount and originalTargetCount are required.");
		}
		try
		{
			if (!IsNetworkLoggedIn() || IsActiveGameInProgress())
			{
				return BridgeResponse.Failure("Deck recovery requires a logged-in account outside an active game.");
			}
			object obj = InvokeStaticNoArg("CollectionManager", "Get");
			object obj2 = FindNewcomerConstructedDeckById(obj, num);
			if (obj == null || obj2 == null)
			{
				return BridgeResponse.Failure($"Constructed deck {num} is not ready.");
			}
			object obj3 = InvokeNoArg(obj2, "NetworkContentsLoaded");
			if (!(obj3 is bool) || !(bool)obj3)
			{
				return BridgeResponse.Failure($"Constructed deck {num} contents are not loaded yet.");
			}
			int num4 = ReadNewcomerDeckCardCount(obj2, text);
			int num5 = ReadNewcomerDeckCardCount(obj2, text2);
			if (num4 == num2 && num5 == num3)
			{
				return BridgeResponse.Success(new
				{
					validated = true,
					requestSubmitted = false,
					verified = true,
					deckId = num,
					sourceCardId = text,
					sourceCount = num4,
					targetCardId = text2,
					targetCount = num5
				});
			}
			if (num4 != num2 - 1 || num5 != num3 + 1)
			{
				return BridgeResponse.Failure($"Deck {num} does not match either the recorded original or temporary replacement state: " + $"{text}={num4}, {text2}={num5}.");
			}
			object obj4 = FindNewcomerDeckCardPremium(obj2, text);
			object obj5 = FindNewcomerDeckCardPremium(obj2, text2);
			InvokeNoArg(obj, "ClearEditedDeck");
			object obj6 = CreateNewcomerEditableDeckClone(obj, obj2);
			if (obj6 == null || obj4 == null || obj5 == null)
			{
				InvokeNoArg(obj, "ClearEditedDeck");
				return BridgeResponse.Failure("Unable to create the exact deck recovery edit.");
			}
			if (!TryMutateNewcomerDeckCard(obj6, "RemoveCard", text2, obj5) || !TryMutateNewcomerDeckCard(obj6, "AddCard", text, obj4))
			{
				InvokeNoArg(obj, "ClearEditedDeck");
				return BridgeResponse.Failure("Unable to reverse the temporary replacement locally.");
			}
			if (!TrySendNewcomerDeckChanges(obj6, out var methodName, out var error))
			{
				InvokeNoArg(obj, "ClearEditedDeck");
				return BridgeResponse.Failure(error);
			}
			InvokeNoArg(obj, "ClearEditedDeck");
			_newcomerDeckEditInFlight = true;
			StartCoroutine(VerifySpecificNewcomerDeckRecovery(obj, num, text, num2, text2, num3));
			return BridgeResponse.Success(new
			{
				validated = true,
				requestSubmitted = true,
				verified = false,
				method = methodName,
				deckId = num,
				sourceCardId = text,
				sourceCountBefore = num4,
				sourceCountExpected = num2,
				targetCardId = text2,
				targetCountBefore = num5,
				targetCountExpected = num3
			});
		}
		catch (TargetInvocationException ex)
		{
			return BridgeResponse.Failure(ex.InnerException?.Message ?? ex.Message);
		}
		catch (Exception ex2)
		{
			return BridgeResponse.Failure(ex2.Message);
		}
	}

	private IEnumerator VerifySpecificNewcomerDeckRecovery(object manager, long deckId, string sourceCardId, int sourceCountExpected, string targetCardId, int targetCountExpected)
	{
		float deadline = Time.realtimeSinceStartup + 30f;
		bool verified = false;
		try
		{
			while (Time.realtimeSinceStartup < deadline)
			{
				object deck = FindNewcomerConstructedDeckById(manager, deckId);
				verified = ReadNewcomerDeckCardCount(deck, sourceCardId) == sourceCountExpected && ReadNewcomerDeckCardCount(deck, targetCardId) == targetCountExpected;
				if (verified)
				{
					break;
				}
				yield return new WaitForSecondsRealtime(0.5f);
			}
			if (verified)
			{
				Logger.LogInfo($"Exact newcomer deck recovery was verified. deck={deckId}.");
			}
			else
			{
				Logger.LogWarning($"Exact newcomer deck recovery was not verified in 30 seconds. deck={deckId}.");
			}
		}
		finally
		{
			UnityBridgePlugin unityBridgePlugin = this;
			InvokeNoArg(manager, "ClearEditedDeck");
			unityBridgePlugin._newcomerDeckEditInFlight = false;
		}
	}

	private static object CreateNewcomerEditableDeckClone(object manager, object baseDeck)
	{
		if (manager == null || baseDeck == null)
		{
			return null;
		}
		object obj = Activator.CreateInstance(baseDeck.GetType());
		MethodInfo methodInfo = obj?.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo method) => string.Equals(method.Name, "CopyFrom", StringComparison.Ordinal) && method.GetParameters().Length == 1);
		MethodInfo methodInfo2 = manager.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo method) => string.Equals(method.Name, "StartEditingDeck", StringComparison.Ordinal) && method.GetParameters().Length == 2);
		if (obj == null || methodInfo == null || methodInfo2 == null)
		{
			return null;
		}
		methodInfo.Invoke(obj, new object[1] { baseDeck });
		methodInfo2.Invoke(manager, new object[2] { obj, false });
		return obj;
	}

	private static object FindNewcomerConstructedDeckById(object manager, long deckId)
	{
		if (manager == null || deckId <= 0)
		{
			return null;
		}
		object obj = InvokeInt64Arg(manager, "GetDeck", deckId);
		if (obj != null)
		{
			return obj;
		}
		if (InvokeNoArg(manager, "GetDecks") is IEnumerable enumerable)
		{
			foreach (object item in enumerable)
			{
				object obj2 = ((item is DictionaryEntry dictionaryEntry) ? dictionaryEntry.Value : ReadMember(item, "Value"));
				if (obj2 != null && ReadMemberAsLong(obj2, "ID", 0L) == deckId)
				{
					return obj2;
				}
			}
		}
		return InvokeInt64Arg(manager, "GetBaseDeck", deckId);
	}

	private static int ReadNewcomerDeckCardCount(object deck, string cardId)
	{
		if (deck == null || string.IsNullOrWhiteSpace(cardId) || !(InvokeNoArg(deck, "GetSlots") is IEnumerable source))
		{
			return 0;
		}
		return (from object slot in source
			where slot != null && string.Equals(InvokeNoArg(slot, "get_CardID")?.ToString(), cardId, StringComparison.OrdinalIgnoreCase)
			select slot).Sum((object slot) => Math.Max(0, ReadIntMember(slot, "get_Count", 0)));
	}

	private static object FindNewcomerDeckCardPremium(object deck, string cardId)
	{
		if (deck == null || string.IsNullOrWhiteSpace(cardId) || !(InvokeNoArg(deck, "GetSlots") is IEnumerable source))
		{
			return null;
		}
		return (from object slot in source
			where slot != null && ReadIntMember(slot, "get_Count", 0) > 0 && string.Equals(InvokeNoArg(slot, "get_CardID")?.ToString(), cardId, StringComparison.OrdinalIgnoreCase)
			select InvokeNoArg(slot, "get_PreferredPremium")).FirstOrDefault((object premium) => premium != null);
	}

	private static bool TryMutateNewcomerDeckCard(object deck, string methodName, string cardId, object premium)
	{
		if (deck == null || string.IsNullOrWhiteSpace(cardId) || premium == null)
		{
			return false;
		}
		MethodInfo methodInfo = deck.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) => string.Equals(item.Name, methodName, StringComparison.Ordinal) && item.GetParameters().Length == 5);
		if (methodInfo == null)
		{
			return false;
		}
		ParameterInfo[] parameters = methodInfo.GetParameters();
		object[] array = ((!string.Equals(methodName, "RemoveCard", StringComparison.Ordinal)) ? new object[5] { cardId, premium, true, null, null } : new object[5] { cardId, premium, true, false, false });
		for (int num = 0; num < array.Length; num++)
		{
			if (num == 1 && array[num] != null && !parameters[num].ParameterType.IsInstanceOfType(array[num]))
			{
				array[num] = ConvertIntArgument(Convert.ToInt32(array[num], CultureInfo.InvariantCulture), parameters[num].ParameterType);
			}
		}
		object obj = methodInfo.Invoke(deck, array);
		bool flag = default;
		int num2;
		if (obj is bool)
		{
			flag = (bool)obj;
			num2 = 1;
		}
		else
		{
			num2 = 0;
		}
		return (byte)((uint)num2 & (flag ? 1u : 0u)) != 0;
	}

	private static bool IsOwnedNewcomerDeckReplacementCandidate(object deck, object card)
	{
		if (deck == null || card == null || ReadMemberAsBool(card, "IsHeroSkin", defaultValue: false))
		{
			return false;
		}
		int num = ReadNumericIntValue(InvokeNoArg(card, "get_CardType"), 0);
		if (num != 4 && num != 5 && num != 7 && num != 39)
		{
			return false;
		}
		int num2 = ReadNumericIntValue(InvokeNoArg(card, "get_Class"), 0);
		object obj;
		if (num2 != 12)
		{
			obj = InvokeEnumArg(deck, "HasClass", num2);
			if (!(obj is bool) || !(bool)obj)
			{
				return false;
			}
		}
		string text = InvokeNoArg(card, "get_CardId")?.ToString() ?? "";
		if (string.IsNullOrWhiteSpace(text))
		{
			return false;
		}
		obj = InvokeNoArg(deck, "get_IsStandardDeck");
		bool flag = default;
		int num3;
		if (obj is bool)
		{
			flag = (bool)obj;
			num3 = 1;
		}
		else
		{
			num3 = 0;
		}
		if (((uint)num3 & (flag ? 1u : 0u)) != 0)
		{
			obj = (FindLoadedType("GameUtils")?.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo method) => string.Equals(method.Name, "IsStandardCard", StringComparison.Ordinal) && method.GetParameters().Length == 1 && method.GetParameters()[0].ParameterType == typeof(string)))?.Invoke(null, new object[1] { text });
			if (!(obj is bool) || !(bool)obj)
			{
				return false;
			}
		}
		return true;
	}

	private static bool TrySendNewcomerDeckChanges(object deck, out string methodName, out string error)
	{
		methodName = "";
		error = "";
		try
		{
			MethodInfo methodInfo = deck?.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) => string.Equals(item.Name, "SendChanges", StringComparison.Ordinal) && item.GetParameters().Length == 1);
			if (methodInfo == null)
			{
				error = "CollectionDeck.SendChanges(ChangeSource) was not found.";
				return false;
			}
			Type parameterType = methodInfo.GetParameters()[0].ParameterType;
			methodInfo.Invoke(deck, new object[1] { ConvertIntArgument(5, parameterType) });
			methodName = "CollectionDeck.SendChanges(ChangeSource.SaveCurrentDeck)";
			return true;
		}
		catch (TargetInvocationException ex)
		{
			error = ex.InnerException?.Message ?? ex.Message;
			return false;
		}
		catch (Exception ex2)
		{
			error = ex2.Message;
			return false;
		}
	}

	private BridgeResponse RefreshNewcomerQuests()
	{
		NewcomerPrerequisiteSnapshot newcomerPrerequisiteSnapshot = ReadNewcomerPrerequisiteSnapshot();
		if (newcomerPrerequisiteSnapshot.InGame || !newcomerPrerequisiteSnapshot.GateReady || newcomerPrerequisiteSnapshot.PrerequisiteTasks.Any())
		{
			return BridgeResponse.Failure("Daily/weekly quest refresh is allowed only after all supported newcomer prerequisites are gone and out of game.");
		}
		try
		{
			object instance = InvokeStaticNoArg("Network", "Get");
			bool flag = TryInvokeZeroArgMethod(instance, "CheckForNewQuests", out var methodName, out var error);
			bool flag2 = TryInvokeZeroArgMethod(instance, "CheckForExpiredQuests", out var methodName2, out var error2);
			if (!flag && !flag2)
			{
				return BridgeResponse.Failure(FirstNonEmpty(error, error2, "Quest refresh methods were not found."));
			}
			return BridgeResponse.Success(new
			{
				requestSubmitted = true,
				checkForNewQuests = flag,
				checkForExpiredQuests = flag2,
				methods = new string[2] { methodName, methodName2 }.Where((string item) => !string.IsNullOrWhiteSpace(item)).ToArray()
			});
		}
		catch (Exception ex)
		{
			return BridgeResponse.Failure((ex is TargetInvocationException && ex.InnerException != null) ? ex.InnerException.Message : ex.Message);
		}
	}

	private bool IsNewcomerPurchasePending(NewcomerPrerequisiteSnapshot snapshot)
	{
		if (_newcomerPendingPurchaseAt == DateTimeOffset.MinValue)
		{
			return false;
		}
		QuestStatusItem questStatusItem = snapshot.PrerequisiteTasks.FirstOrDefault((QuestStatusItem task) => task.QuestId == 662);
		if (questStatusItem == null || questStatusItem.Progress > _newcomerPendingPurchaseQuestProgress)
		{
			_newcomerPendingPurchaseAt = DateTimeOffset.MinValue;
			return false;
		}
		return DateTimeOffset.Now - _newcomerPendingPurchaseAt < TimeSpan.FromSeconds(60.0);
	}

	private bool IsNewcomerPackOpenPending(NewcomerPrerequisiteSnapshot snapshot)
	{
		if (_newcomerPendingOpenAt == DateTimeOffset.MinValue)
		{
			return false;
		}
		QuestStatusItem questStatusItem = snapshot.PrerequisiteTasks.FirstOrDefault((QuestStatusItem task) => task.QuestId == 663);
		if (questStatusItem == null || questStatusItem.Progress > _newcomerPendingOpenQuestProgress)
		{
			_newcomerPendingOpenAt = DateTimeOffset.MinValue;
			return false;
		}
		return DateTimeOffset.Now - _newcomerPendingOpenAt < TimeSpan.FromSeconds(60.0);
	}

	private static bool IsNewcomerPrerequisiteQuest(int questId)
	{
		if (questId == 660 || (uint)(questId - 662) <= 4u)
		{
			return true;
		}
		return false;
	}

	private static NewcomerBoosterStack[] ReadNewcomerBoosterStacks(out bool ready, out string reason)
	{
		ready = false;
		reason = "Booster state is not available yet.";
		try
		{
			object obj = InvokeStaticNoArg("NetCache", "Get");
			Type type = FindLoadedType("NetCache+NetCacheBoosters");
			MethodInfo methodInfo = obj?.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo method) => string.Equals(method.Name, "GetNetObject", StringComparison.Ordinal) && method.IsGenericMethodDefinition && method.GetGenericArguments().Length == 1 && method.GetParameters().Length == 0);
			object obj2 = ((type == null) ? null : methodInfo?.MakeGenericMethod(type).Invoke(obj, null));
			if (obj2 == null || !(ReadMember(obj2, "BoosterStacks") is IEnumerable enumerable))
			{
				return Array.Empty<NewcomerBoosterStack>();
			}
			List<NewcomerBoosterStack> list = new List<NewcomerBoosterStack>();
			foreach (object item in enumerable)
			{
				if (item != null)
				{
					int num = ReadMemberAsInt(item, "Id", 0);
					int num2 = Math.Max(0, ReadMemberAsInt(item, "Count", 0));
					if (num > 0 && num != 629 && num2 > 0)
					{
						NewcomerBoosterMetadata newcomerBoosterMetadata = ReadNewcomerBoosterMetadata(num);
						list.Add(new NewcomerBoosterStack
						{
							BoosterId = num,
							Count = num2,
							EverGrantedCount = Math.Max(0, ReadMemberAsInt(item, "EverGrantedCount", 0)),
							Name = newcomerBoosterMetadata.Name,
							Premium = newcomerBoosterMetadata.Premium,
							IsCatchupPack = newcomerBoosterMetadata.IsCatchupPack,
							LatestExpansionOrder = newcomerBoosterMetadata.LatestExpansionOrder
						});
					}
				}
			}
			ready = true;
			reason = "";
			return (from item in list
				orderby item.Count descending, item.BoosterId
				select item).ToArray();
		}
		catch (Exception ex)
		{
			reason = ((ex is TargetInvocationException && ex.InnerException != null) ? ex.InnerException.Message : ex.Message);
			return Array.Empty<NewcomerBoosterStack>();
		}
	}

	private static void ReadNewcomerStoreAvailability(out bool storeOpen, out bool goldPurchasesEnabled, out bool transactionInProgress, out string reason)
	{
		storeOpen = false;
		goldPurchasesEnabled = false;
		transactionInProgress = false;
		reason = "Store services are not available yet.";
		try
		{
			object obj = InvokeStaticNoArg("StoreManager", "Get");
			if (obj != null)
			{
				object obj2 = InvokeNoArg(obj, "IsOpen");
				bool flag = default;
				int num;
				if (obj2 is bool)
				{
					flag = (bool)obj2;
					num = 1;
				}
				else
				{
					num = 0;
				}
				storeOpen = (byte)((uint)num & (flag ? 1u : 0u)) != 0;
				obj2 = InvokeNoArg(obj, "IsBuyWithGoldFeatureEnabled");
				bool flag2 = default;
				int num2;
				if (obj2 is bool)
				{
					flag2 = (bool)obj2;
					num2 = 1;
				}
				else
				{
					num2 = 0;
				}
				goldPurchasesEnabled = (byte)((uint)num2 & (flag2 ? 1u : 0u)) != 0;
				obj2 = InvokeNoArg(obj, "TransactionInProgress");
				bool flag3 = default;
				int num3;
				if (obj2 is bool)
				{
					flag3 = (bool)obj2;
					num3 = 1;
				}
				else
				{
					num3 = 0;
				}
				transactionInProgress = (byte)((uint)num3 & (flag3 ? 1u : 0u)) != 0;
				ref string reference = ref reason;
				string text;
				if (storeOpen)
				{
					if (goldPurchasesEnabled)
					{
						text = (transactionInProgress ? "A store transaction is already in progress." : "");
					}
					else
					{
						text = "Gold purchases are disabled by the current store feature state.";
					}
				}
				else
				{
					text = "The Hearthstone store is closed.";
				}
				reference = text;
			}
		}
		catch (Exception ex)
		{
			reason = ((ex is TargetInvocationException && ex.InnerException != null) ? ex.InnerException.Message : ex.Message);
		}
	}

	private static NewcomerGoldBoosterOffer[] ReadNewcomerGoldBoosterOffers(out string reason)
	{
		reason = "Store booster offers are not available yet.";
		try
		{
			object obj = InvokeStaticNoArg("StoreManager", "Get");
			if (obj == null || !(InvokeNoArg(obj, "get_AllGoldCostBoosters") is IEnumerable enumerable))
			{
				return Array.Empty<NewcomerGoldBoosterOffer>();
			}
			MethodInfo methodInfo = obj.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo method) => string.Equals(method.Name, "GetBoosterGoldCostNoGTAPP", StringComparison.Ordinal) && method.GetParameters().Length == 2);
			List<NewcomerGoldBoosterOffer> list = new List<NewcomerGoldBoosterOffer>();
			bool flag2 = default;
			foreach (object item in enumerable)
			{
				if (item == null)
				{
					continue;
				}
				int num = ReadMemberAsInt(item, "ID", 0);
				if (num <= 0 || num == 629)
				{
					continue;
				}
				long val = 0L;
				bool flag = false;
				if (methodInfo != null)
				{
					object[] array = new object[2] { num, 0L };
					object obj2 = methodInfo.Invoke(obj, array);
					int num2;
					if (obj2 is bool)
					{
						flag2 = (bool)obj2;
						num2 = 1;
					}
					else
					{
						num2 = 0;
					}
					flag = (byte)((uint)num2 & (flag2 ? 1u : 0u)) != 0;
					if (array[1] != null)
					{
						val = Convert.ToInt64(array[1], CultureInfo.InvariantCulture);
					}
				}
				NewcomerBoosterMetadata newcomerBoosterMetadata = ReadNewcomerBoosterMetadata(num);
				list.Add(new NewcomerGoldBoosterOffer
				{
					BoosterId = num,
					PmtProductId = Math.Max(0L, ReadMemberAsLong(item, "PmtProductId", 0L)),
					Name = newcomerBoosterMetadata.Name,
					Cost = Math.Max(0L, val),
					CostReady = flag,
					CanBuy = (flag && TryInvokeIntArgBool(obj, "CanBuyBoosterWithGold", num)),
					Premium = newcomerBoosterMetadata.Premium,
					IsCatchupPack = newcomerBoosterMetadata.IsCatchupPack,
					LatestExpansionOrder = newcomerBoosterMetadata.LatestExpansionOrder
				});
			}
			reason = "";
			return (from item in list
				orderby item.Cost, item.LatestExpansionOrder descending
				select item).ToArray();
		}
		catch (Exception ex)
		{
			reason = ((ex is TargetInvocationException && ex.InnerException != null) ? ex.InnerException.Message : ex.Message);
			return Array.Empty<NewcomerGoldBoosterOffer>();
		}
	}

	private static NewcomerBoosterMetadata ReadNewcomerBoosterMetadata(int boosterId)
	{
		try
		{
			Type type = FindLoadedType("GameDbf");
			object obj = type?.GetProperty("Booster", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null, null) ?? type?.GetField("Booster", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null);
			object obj2 = (obj?.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo method) => string.Equals(method.Name, "GetRecord", StringComparison.Ordinal) && method.GetParameters().Length == 1))?.Invoke(obj, new object[1] { boosterId });
			if (obj2 == null)
			{
				return NewcomerBoosterMetadata.Empty;
			}
			NewcomerBoosterMetadata newcomerBoosterMetadata = new NewcomerBoosterMetadata
			{
				Name = (InvokeNoArg(obj2, "get_Name")?.ToString() ?? ""),
				Premium = ReadIntMember(obj2, "get_Premium", 0)
			};
			object obj3 = InvokeNoArg(obj2, "get_IsCatchupPack");
			bool flag = default;
			int num;
			if (obj3 is bool)
			{
				flag = (bool)obj3;
				num = 1;
			}
			else
			{
				num = 0;
			}
			newcomerBoosterMetadata.IsCatchupPack = (byte)((uint)num & (flag ? 1u : 0u)) != 0;
			newcomerBoosterMetadata.LatestExpansionOrder = ReadIntMember(obj2, "get_LatestExpansionOrder", 0);
			return newcomerBoosterMetadata;
		}
		catch
		{
			return NewcomerBoosterMetadata.Empty;
		}
	}

	private static int ReadNewcomerConstructedDeckCount(out bool ready, out string reason)
	{
		ready = false;
		reason = "Constructed deck contents are not available yet.";
		try
		{
			object obj = InvokeStaticNoArg("CollectionManager", "Get");
			if (obj != null)
			{
				object obj2 = InvokeNoArg(obj, "AreAllDeckContentsReady");
				if (obj2 is bool && (bool)obj2)
				{
					object[] array = EnumerateNewcomerConstructedDecks(obj).ToArray();
					ready = true;
					reason = "";
					return array.Length;
				}
			}
			obj?.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo method) => string.Equals(method.Name, "RequestDeckContentsForDecksWithoutContentsLoaded", StringComparison.Ordinal) && method.GetParameters().Length == 1)?.Invoke(obj, new object[1]);
			return 0;
		}
		catch (Exception ex)
		{
			reason = ((ex is TargetInvocationException && ex.InnerException != null) ? ex.InnerException.Message : ex.Message);
			return 0;
		}
	}

	private static IEnumerable<object> EnumerateNewcomerConstructedDecks(object manager)
	{
		if (manager == null || !(InvokeNoArg(manager, "GetDecks") is IEnumerable enumerable))
		{
			yield break;
		}
		foreach (object item in enumerable)
		{
			object obj = ((item is DictionaryEntry dictionaryEntry) ? dictionaryEntry.Value : ReadMember(item, "Value"));
			if (obj == null)
			{
				continue;
			}
			object obj2 = InvokeNoArg(obj, "get_IsConstructedDeck");
			if (!(obj2 is bool) || !(bool)obj2)
			{
				continue;
			}
			obj2 = InvokeNoArg(obj, "NetworkContentsLoaded");
			if (obj2 is bool && (bool)obj2)
			{
				long num = ReadMemberAsLong(obj, "ID", 0L);
				if (num > 0 && InvokeInt64Arg(manager, "GetBaseDeck", num) != null)
				{
					yield return obj;
				}
			}
		}
	}

	private static object InvokeInt64Arg(object instance, string methodName, long value)
	{
		return instance?.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) => string.Equals(item.Name, methodName, StringComparison.Ordinal) && item.GetParameters().Length == 1 && item.GetParameters()[0].ParameterType == typeof(long))?.Invoke(instance, new object[1] { value });
	}

	private static string FirstNonEmpty(params string[] values)
	{
		return values?.FirstOrDefault((string value) => !string.IsNullOrWhiteSpace(value)) ?? "";
	}

	private object BuildAccountDetails(BridgeRequest request)
	{
		Stopwatch stopwatch = Stopwatch.StartNew();
		bool flag = IsNetworkLoggedIn();
		bool flag2 = IsActiveGameInProgress();
		if (flag2 && !GetBool(request.ArgumentsJson, "allowInGame", defaultValue: true))
		{
			stopwatch.Stop();
			return new
			{
				ready = false,
				loggedIn = flag,
				rewardTracksReady = false,
				goldAvailable = false,
				dustAvailable = false,
				arenaTicketsAvailable = false,
				battlegroundsRatingAvailable = false,
				rankedPlayAvailable = false,
				inGame = flag2,
				reason = "Account details automatic refresh is deferred during an active game.",
				elapsedMs = stopwatch.ElapsedMilliseconds,
				time = DateTimeOffset.Now.ToString("O"),
				rewardTrack = (object)null,
				gold = 0L,
				spendableDust = 0L,
				massDisenchantDust = 0L,
				dust = 0L,
				arenaTickets = 0L,
				battlegroundsRating = -1,
				constructedRanks = (object)null,
				questStatus = (object)null
			};
		}
		object rewardTrackManager = GetRewardTrackManager();
		bool flag3 = rewardTrackManager != null && ReadMemberAsBool(rewardTrackManager, "HasReceivedRewardTracksFromServer", defaultValue: false);
		object obj = null;
		object obj2 = null;
		int num = 0;
		int num2 = int.MaxValue;
		if (flag3)
		{
			foreach (object item in EnumerateRewardTracks(rewardTrackManager))
			{
				if (item == null)
				{
					continue;
				}
				TryRefreshRewardTrack(item);
				object obj3 = InvokeNoArg(item, "get_TrackDataModel");
				if (obj3 == null || ReadMemberAsBool(obj3, "Expired", defaultValue: false))
				{
					continue;
				}
				int num3 = ReadIntMember(item, "get_RewardTrackId", ReadMemberAsInt(obj3, "RewardTrackId", 0));
				if (num3 <= 0)
				{
					continue;
				}
				int accountDetailsRewardTrackPriority = GetAccountDetailsRewardTrackPriority(ReadIntMember(obj3, "get_RewardTrackType", 0));
				if (accountDetailsRewardTrackPriority < num2)
				{
					obj = item;
					obj2 = obj3;
					num = num3;
					num2 = accountDetailsRewardTrackPriority;
					if (num2 == 0)
					{
						break;
					}
				}
			}
		}
		int num4 = ((num > 0) ? num : ReadIntMember(obj, "get_RewardTrackId", ReadMemberAsInt(obj2, "RewardTrackId", 0)));
		int currentLevel = Math.Max(0, ReadMemberAsInt(obj2, "Level", 0));
		int levelSoftCap = Math.Max(0, ReadMemberAsInt(obj2, "LevelSoftCap", 0));
		int levelHardCap = Math.Max(0, ReadMemberAsInt(obj2, "LevelHardCap", 0));
		long num5 = ReadRewardTrackMaximumExperience(num4, ref levelHardCap);
		long totalExperience = Math.Max(0L, ReadMemberAsLong(obj2, "TotalXp", 0L));
		long currentLevelExperience = Math.Max(0L, ReadMemberAsLong(obj2, "Xp", 0L));
		long nextLevelExperience = Math.Max(0L, ReadMemberAsLong(obj2, "XpNeeded", 0L));
		bool flag4 = TryReadGoldBalance(out var gold, out var available, out var reason);
		bool flag5 = TryReadDustBalance(out var spendableDust, out var massDisenchantDust, out var available2, out var reason2);
		bool preferVisibleRankDataModel = !flag2 && GetBool(request.ArgumentsJson, "preferVisibleConstructedRank", defaultValue: false);
		ConstructedRankReadResult constructedRankReadResult = ReadConstructedRank(2, "Standard", preferVisibleRankDataModel);
		ConstructedRankReadResult constructedRankReadResult2 = ReadConstructedRank(1, "Wild", preferVisibleRankDataModel);
		long? num6 = ReadArenaTicketInventory();
		int num7 = ReadBattlegroundsRating();
		bool battlegroundsRatingAvailable = num7 >= 0;
		bool rankedPlayAvailable = constructedRankReadResult.Available || constructedRankReadResult2.Available;
		object questStatus = BuildQuestStatus(includeTasks: true);
		bool num8 = ((flag & flag3) && obj2 != null && num4 > 0 && num5 > 0) & flag4 & available;
		string reason3;
		if (num8)
		{
			reason3 = "";
		}
		else if (flag)
		{
			if (flag3)
			{
				if (obj2 == null)
				{
					reason3 = "No supported account reward track is available yet.";
				}
				else
				{
					reason3 = ((!flag4 || !available) ? reason : "Account details are not ready yet.");
				}
			}
			else
			{
				reason3 = "Reward track state has not been received from the server yet.";
			}
		}
		else
		{
			reason3 = "Network.IsLoggedIn() returned false.";
		}
		stopwatch.Stop();
		return new
		{
			ready = num8,
			loggedIn = flag,
			rewardTracksReady = flag3,
			goldAvailable = available,
			dustAvailable = available2,
			arenaTicketsAvailable = num6.HasValue,
			battlegroundsRatingAvailable = battlegroundsRatingAvailable,
			rankedPlayAvailable = rankedPlayAvailable,
			inGame = flag2,
			reason = reason3,
			battleTag = ((!flag) ? "" : (InvokeNoArg(InvokeNoArg(InvokeStaticNoArg("BnetPresenceMgr", "Get"), "GetMyPlayer"), "GetBattleTag")?.ToString() ?? "")),
			elapsedMs = stopwatch.ElapsedMilliseconds,
			time = DateTimeOffset.Now.ToString("O"),
			rewardTrack = ((obj2 == null) ? null : new
			{
				trackId = num4,
				endDate = ((num2 == 0 && !flag2) ? ReadCurrentTrackEndDate(obj) : null),
				name = (ReadMemberAsString(obj2, "Name") ?? ""),
				season = Math.Max(0, ReadMemberAsInt(obj2, "Season", 0)),
				currentLevel = currentLevel,
				currentLevelExperience = currentLevelExperience,
				nextLevelExperience = nextLevelExperience,
				totalExperience = totalExperience,
				maximumExperience = num5,
				levelSoftCap = levelSoftCap,
				levelHardCap = levelHardCap
			}),
			gold = Math.Max(0L, gold),
			goldReason = (available ? "" : reason),
			spendableDust = Math.Max(0L, spendableDust),
			massDisenchantDust = Math.Max(0L, massDisenchantDust),
			dust = Math.Max(0L, spendableDust) + Math.Max(0L, massDisenchantDust),
			arenaTickets = num6.GetValueOrDefault(),
			cardPackCount = (flag2 ? ((long?)null) : ReadCardPackCount()),
			undergroundArenaUnlocked = (flag2 ? ((bool?)null) : ReadUndergroundArenaUnlockFlag()),
			arenaTicketsReason = (num6.HasValue ? "" : "Server arena-ticket inventory has not arrived yet."),
			battlegroundsRating = num7,
			dustReason = ((flag5 & available2) ? "" : reason2),
			constructedRanks = new
			{
				standard = constructedRankReadResult,
				wild = constructedRankReadResult2
			},
			questStatus = questStatus
		};
	}

	private static string ReadCurrentTrackEndDate(object track)
	{
		try
		{
			if (!(track is Hearthstone.Progression.RewardTrack rewardTrack))
			{
				return null;
			}
			TimeSpan timeRemaining = rewardTrack.GetTimeRemaining();
			if (timeRemaining > TimeSpan.Zero && timeRemaining < TimeSpan.FromDays(730.0))
			{
				return DateTimeOffset.Now.Add(timeRemaining).LocalDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
			}
		}
		catch
		{
		}
		return null;
	}

	private static int GetAccountDetailsRewardTrackPriority(int rewardTrackType)
	{
		return rewardTrackType switch
		{
			1 => 0, 
			8 => 1, 
			2 => 2, 
			_ => int.MaxValue, 
		};
	}

	private static long ReadRewardTrackMaximumExperience(int trackId, ref int levelHardCap)
	{
		if (trackId <= 0)
		{
			return 0L;
		}
		IEnumerable obj = InvokeStaticIntArg("GameUtils", "GetRewardTrackLevelsForRewardTrack", trackId) as IEnumerable;
		object[] records = ((obj != null) ? (from object record in obj
			where record != null
			select record).ToArray() : null) ?? Array.Empty<object>();
		if (records.Length == 0)
		{
			return 0L;
		}
		if (levelHardCap <= 0)
		{
			levelHardCap = records.Select((object record) => ReadIntMember(record, "get_Level", 0)).DefaultIfEmpty(records.Length).Max();
		}
		if (levelHardCap <= 1)
		{
			return 0L;
		}
		int resolvedLevelHardCap = levelHardCap;
		long key = ((long)trackId << 32) | (uint)resolvedLevelHardCap;
		return RewardTrackMaximumExperienceCache.GetOrAdd(key, (long _) =>
		{
			long num = 0L;
			object[] array = records;
			foreach (object instance in array)
			{
				int num2 = ReadIntMember(instance, "get_Level", 0);
				if (num2 > 0 && num2 < resolvedLevelHardCap)
				{
					num += Math.Max(0, ReadIntMember(instance, "get_XpNeeded", 0));
				}
			}
			return num;
		});
	}

	private static bool TryReadGoldBalance(out long gold, out bool available, out string reason)
	{
		return TryReadCurrencyBalance(1, "Gold", out gold, out available, out reason);
	}

	private static bool TryReadDustBalance(out long spendableDust, out long massDisenchantDust, out bool available, out string reason)
	{
		spendableDust = 0L;
		massDisenchantDust = 0L;
		available = false;
		reason = "Dust balance is not available yet.";
		if (!TryReadCurrencyBalance(2, "Dust", out spendableDust, out var available2, out reason) || !available2)
		{
			return false;
		}
		try
		{
			object obj = InvokeStaticNoArg("CollectionManager", "Get");
			if (obj == null)
			{
				reason = "CollectionManager is not available yet.";
				return false;
			}
			object obj2 = InvokeNoArg(obj, "IsFullyLoaded");
			if (!(obj2 is bool) || !(bool)obj2)
			{
				reason = "CollectionManager has not finished loading the collection.";
				return false;
			}
			if (!TryCalculateMassDisenchantDust(obj, out massDisenchantDust, out reason))
			{
				return false;
			}
			available = true;
			reason = "";
			return true;
		}
		catch (Exception ex)
		{
			reason = ((ex is TargetInvocationException && ex.InnerException != null) ? ex.InnerException.Message : ex.Message);
			return false;
		}
	}

	private static bool TryCalculateMassDisenchantDust(object collectionManager, out long massDisenchantDust, out string reason)
	{
		massDisenchantDust = 0L;
		reason = "";
		if (!(InvokeNoArg(collectionManager, "GetOwnedCards") is IEnumerable enumerable))
		{
			reason = "CollectionManager.GetOwnedCards() was not found.";
			return false;
		}
		foreach (object item in enumerable)
		{
			if (item == null)
			{
				continue;
			}
			object obj = InvokeNoArg(item, "get_DisenchantCount");
			if (((obj != null && Convert.ToInt32(obj, CultureInfo.InvariantCulture) != 0) ? 1 : 0) <= (false ? 1 : 0))
			{
				continue;
			}
			object obj2 = InvokeNoArg(item, "get_PremiumType");
			int num = ((obj2 != null) ? Convert.ToInt32(obj2, CultureInfo.InvariantCulture) : 0);
			if (num == 3)
			{
				continue;
			}
			string text = InvokeNoArg(item, "get_CardId")?.ToString() ?? "";
			if (string.IsNullOrWhiteSpace(text))
			{
				continue;
			}
			object obj3 = InvokeStaticStringEnumArg("CraftingManager", "GetCardValue", text, num);
			if (obj3 != null)
			{
				object obj4 = InvokeNoArg(item, "get_IsCraftableDisenchantCount");
				int num2 = ((obj4 != null) ? Convert.ToInt32(obj4, CultureInfo.InvariantCulture) : 0);
				object obj5 = InvokeNoArg(obj3, "GetSellValue");
				int num3 = ((obj5 != null) ? Convert.ToInt32(obj5, CultureInfo.InvariantCulture) : 0);
				if (num2 > 0 && num3 > 0)
				{
					massDisenchantDust += (long)num2 * (long)num3;
				}
			}
		}
		massDisenchantDust = Math.Max(0L, massDisenchantDust);
		return true;
	}

	private static bool TryReadCurrencyBalance(int currencyTypeValue, string currencyLabel, out long balanceValue, out bool available, out string reason)
	{
		balanceValue = 0L;
		available = false;
		reason = currencyLabel + " balance is not available yet.";
		try
		{
			Type type = FindLoadedType("Blizzard.T5.Services.ServiceManager");
			Type type2 = FindLoadedType("CurrencyManager");
			object obj = (type?.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo method) => string.Equals(method.Name, "Get", StringComparison.Ordinal) && method.IsGenericMethodDefinition && method.GetGenericArguments().Length == 1 && method.GetParameters().Length == 0))?.MakeGenericMethod(type2).Invoke(null, null);
			if (obj == null)
			{
				reason = "CurrencyManager is not available yet.";
				return false;
			}
			return AccountCurrencyReader.TryRead(obj, currencyTypeValue, currencyLabel, DateTime.UtcNow, !IsActiveGameInProgress(), out balanceValue, out available, out reason);
		}
		catch (Exception ex)
		{
			reason = ((ex is TargetInvocationException && ex.InnerException != null) ? ex.InnerException.Message : ex.Message);
			return false;
		}
	}

	private static ConstructedRankReadResult ReadConstructedRank(int formatValue, string formatName, bool preferVisibleRankDataModel)
	{
		try
		{
			object obj = InvokeStaticNoArg("RankMgr", "Get");
			if (obj == null)
			{
				return ConstructedRankReadResult.Unavailable(formatName, "RankMgr is not available yet.");
			}
			object obj2 = InvokeNoArg(obj, "get_HasLocalPlayerMedalInfo");
			if (!(obj2 is bool) || !(bool)obj2)
			{
				return ConstructedRankReadResult.Unavailable(formatName, "RankMgr has not received local player medal information yet.");
			}
			object obj3 = InvokeEnumArg(InvokeNoArg(obj, "GetLocalPlayerMedalInfo"), "GetCurrentMedal", formatValue);
			if (obj3 != null)
			{
				obj2 = InvokeNoArg(obj3, "IsValid");
				if (obj2 is bool && (bool)obj2)
				{
					obj2 = InvokeNoArg(obj3, "IsNewPlayer");
					bool flag = default;
					int num;
					if (obj2 is bool)
					{
						flag = (bool)obj2;
						num = 1;
					}
					else
					{
						num = 0;
					}
					bool isNewPlayer = (byte)((uint)num & (flag ? 1u : 0u)) != 0;
					obj2 = InvokeNoArg(obj3, "IsLegendRank");
					bool flag2 = default;
					int num2;
					if (obj2 is bool)
					{
						flag2 = (bool)obj2;
						num2 = 1;
					}
					else
					{
						num2 = 0;
					}
					bool flag3 = (byte)((uint)num2 & (flag2 ? 1u : 0u)) != 0;
					int num3 = Math.Max(0, ReadMemberAsInt(obj3, "legendIndex", 0));
					int starLevel = Math.Max(0, ReadMemberAsInt(obj3, "starLevel", 0));
					int stars = Math.Max(0, ReadMemberAsInt(obj3, "earnedStars", ReadMemberAsInt(obj3, "Stars", ReadMemberAsInt(obj3, "stars", 0))));
					if (preferVisibleRankDataModel && TryReadVisibleConstructedStars(formatValue, out var stars2))
					{
						stars = stars2;
					}
					int leagueId = Math.Max(0, ReadMemberAsInt(obj3, "leagueId", 0));
					string rankName = InvokeNoArg(obj3, "GetRankName")?.ToString() ?? "";
					string medalText = InvokeNoArg(obj3, "GetMedalText")?.ToString() ?? "";
					string cheatName = ReadMemberAsString(ReadMember(obj3, "RankConfig") ?? InvokeNoArg(obj3, "get_RankConfig"), "CheatName") ?? "";
					string displayName;
					if (flag3)
					{
						displayName = ((num3 > 0) ? $"传说 {num3}" : "传说");
					}
					else
					{
						displayName = JoinRankDisplayName(rankName, medalText, cheatName, starLevel);
					}
					return new ConstructedRankReadResult(available: true, formatName, isNewPlayer, flag3, num3, starLevel, stars, leagueId, rankName, medalText, cheatName, displayName, "");
				}
			}
			return ConstructedRankReadResult.Unavailable(formatName, "No valid " + formatName + " medal is available.");
		}
		catch (Exception ex)
		{
			string reason = ((ex is TargetInvocationException && ex.InnerException != null) ? ex.InnerException.Message : ex.Message);
			return ConstructedRankReadResult.Unavailable(formatName, reason);
		}
	}

	private static bool TryReadVisibleConstructedStars(int formatValue, out int stars)
	{
		stars = 0;
		try
		{
			Type type = FindLoadedComponentType("RankedPlayDisplay");
			if (type != null)
			{
				foreach (Component item in UnityEngine.Object.FindObjectsOfType(type).OfType<Component>())
				{
					if (item == null || item.gameObject == null || !item.gameObject.activeInHierarchy)
					{
						continue;
					}
					object obj = TryGetDataModel(ReadMember(item, "m_rankContainerVisualController"), 123) ?? ReadMember(item, "m_rankedChestDataModel");
					if (obj != null && ReadIntMember(obj, "get_FormatType", -1) == formatValue)
					{
						int num = ReadIntMember(obj, "get_Stars", -1);
						if (num >= 0)
						{
							stars = num;
							return true;
						}
					}
				}
			}
			Type type2 = FindLoadedComponentType("RankedMedal");
			if (type2 == null)
			{
				return false;
			}
			foreach (Component item2 in UnityEngine.Object.FindObjectsOfType(type2).OfType<Component>())
			{
				if (item2 == null || item2.gameObject == null || !item2.gameObject.activeInHierarchy)
				{
					continue;
				}
				object obj2 = InvokeNoArg(item2, "GetRankedPlayDataModel");
				if (obj2 != null && ReadIntMember(obj2, "get_FormatType", -1) == formatValue)
				{
					int num2 = ReadIntMember(obj2, "get_Stars", -1);
					if (num2 >= 0)
					{
						stars = num2;
						return true;
					}
				}
			}
		}
		catch
		{
		}
		return false;
	}

	private static object TryGetDataModel(object provider, int modelId)
	{
		if (provider == null)
		{
			return null;
		}
		try
		{
			MethodInfo methodInfo = provider.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
			{
				if (!string.Equals(item.Name, "GetDataModel", StringComparison.Ordinal))
				{
					return false;
				}
				ParameterInfo[] parameters = item.GetParameters();
				return parameters.Length == 2 && parameters[0].ParameterType == typeof(int) && parameters[1].ParameterType.IsByRef;
			});
			if (methodInfo == null)
			{
				return null;
			}
			object[] array = new object[2] { modelId, null };
			object obj = methodInfo.Invoke(provider, array);
			bool flag = default;
			int num;
			if (obj is bool)
			{
				flag = (bool)obj;
				num = 1;
			}
			else
			{
				num = 0;
			}
			return (((uint)num & (flag ? 1u : 0u)) != 0) ? array[1] : null;
		}
		catch
		{
			return null;
		}
	}

	private static string JoinRankDisplayName(string rankName, string medalText, string cheatName, int starLevel)
	{
		string text = rankName?.Trim() ?? "";
		string text2 = medalText?.Trim() ?? "";
		if (!string.IsNullOrWhiteSpace(text) && !string.IsNullOrWhiteSpace(text2) && text.EndsWith(text2, StringComparison.OrdinalIgnoreCase))
		{
			return text;
		}
		string[] array = new string[2] { text, text2 }.Where((string part) => !string.IsNullOrWhiteSpace(part)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
		if (array.Length != 0)
		{
			return string.Join(" ", array);
		}
		if (!string.IsNullOrWhiteSpace(cheatName))
		{
			return cheatName.Trim();
		}
		if (starLevel <= 0)
		{
			return "未知段位";
		}
		return $"星级 {starLevel}";
	}

	private object BuildQuestStatus(bool includeTasks)
	{
		object questManager = GetQuestManager();
		if (questManager == null)
		{
			return new
			{
				ready = false,
				hasReceivedQuestStatesFromServer = false,
				time = DateTimeOffset.Now.ToString("O"),
				tasks = Array.Empty<object>(),
				pools = Array.Empty<object>(),
				error = "Hearthstone.Progression.QuestManager is not available."
			};
		}
		bool flag = ReadMemberAsBool(questManager, "HasReceivedQuestStatesFromServer", defaultValue: false);
		QuestStatusItem[] array = (flag ? ReadActiveQuestDataModels(questManager) : Array.Empty<QuestStatusItem>());
		QuestStatusItem[] tasks = (includeTasks ? array : Array.Empty<QuestStatusItem>());
		Dictionary<int, string> taskPoolTypes = (from task in array
			where task.PoolId > 0 && !string.IsNullOrWhiteSpace(task.PoolType)
			group task by task.PoolId).ToDictionary((IGrouping<int, QuestStatusItem> group) => group.Key, (IGrouping<int, QuestStatusItem> group) => group.First().PoolType);
		QuestPoolStatusItem[] pools = ReadQuestPoolStates(questManager, taskPoolTypes);
		return new
		{
			ready = flag,
			hasReceivedQuestStatesFromServer = flag,
			time = DateTimeOffset.Now.ToString("O"),
			tasks = tasks,
			pools = pools,
			error = (flag ? "" : "Quest states have not been received from the server yet.")
		};
	}

	private BridgeResponse RerollQuest(BridgeRequest request)
	{
		int questId = GetInt(request.ArgumentsJson, "questId", 0);
		int num = GetInt(request.ArgumentsJson, "expectedProgress", 0);
		string text = GetString(request.ArgumentsJson, "expectedPoolType");
		bool flag = GetBool(request.ArgumentsJson, "dryRun", defaultValue: false);
		bool flag2 = GetBool(request.ArgumentsJson, "allowProgressForExplicitTest", defaultValue: false);
		if (questId <= 0)
		{
			return BridgeResponse.Failure("questId is required.");
		}
		object questManager = GetQuestManager();
		if (questManager == null || !ReadMemberAsBool(questManager, "HasReceivedQuestStatesFromServer", defaultValue: false))
		{
			return BridgeResponse.Failure("Quest states are not ready.");
		}
		QuestStatusItem questStatusItem = ReadActiveQuestDataModels(questManager).FirstOrDefault((QuestStatusItem item) => item.QuestId == questId);
		if (questStatusItem == null)
		{
			return BridgeResponse.Failure("The requested quest is not active.");
		}
		if (questStatusItem.Progress != num)
		{
			return BridgeResponse.Failure($"Quest progress changed from expected {num} to {questStatusItem.Progress}; reroll refused.");
		}
		if (questStatusItem.Progress > 0 && !flag2)
		{
			return BridgeResponse.Failure("Quest already has progress; production reroll refused.");
		}
		if (!string.IsNullOrWhiteSpace(text) && !string.Equals(questStatusItem.PoolType, text, StringComparison.OrdinalIgnoreCase))
		{
			return BridgeResponse.Failure("Quest pool changed from expected " + text + " to " + questStatusItem.PoolType + "; reroll refused.");
		}
		if (questStatusItem.IsChainQuest)
		{
			return BridgeResponse.Failure("Chain quests are protected and cannot be rerolled.");
		}
		if (questStatusItem.RerollCount <= 0)
		{
			return BridgeResponse.Failure("No reroll is available for this quest pool.");
		}
		if (flag)
		{
			return BridgeResponse.Success(new
			{
				validated = true,
				dryRun = true,
				requestSubmitted = false,
				quest = questStatusItem
			});
		}
		try
		{
			MethodInfo methodInfo = questManager.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) => string.Equals(item.Name, "RerollQuest", StringComparison.Ordinal) && item.ReturnType == typeof(bool) && item.GetParameters().Length == 1 && CanPassInt(item.GetParameters()[0].ParameterType));
			if (methodInfo == null)
			{
				return BridgeResponse.Failure("QuestManager.RerollQuest(int) was not found.");
			}
			object obj = methodInfo.Invoke(questManager, new object[1] { ConvertIntArgument(questId, methodInfo.GetParameters()[0].ParameterType) });
			bool flag3 = default;
			int num2;
			if (obj is bool)
			{
				flag3 = (bool)obj;
				num2 = 1;
			}
			else
			{
				num2 = 0;
			}
			if (((uint)num2 & (flag3 ? 1u : 0u)) == 0)
			{
				return BridgeResponse.Failure("Hearthstone refused to submit the quest reroll request.");
			}
			return BridgeResponse.Success(new
			{
				validated = true,
				dryRun = false,
				requestSubmitted = true,
				quest = questStatusItem
			});
		}
		catch (TargetInvocationException ex)
		{
			return BridgeResponse.Failure(ex.InnerException?.Message ?? ex.Message);
		}
		catch (Exception ex2)
		{
			return BridgeResponse.Failure(ex2.Message);
		}
	}

	private static object GetQuestManager()
	{
		try
		{
			return (FindLoadedType("Hearthstone.Progression.QuestManager")?.GetMethod("Get", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null))?.Invoke(null, null);
		}
		catch
		{
			return null;
		}
	}

	private static QuestStatusItem[] ReadActiveQuestDataModels(object manager)
	{
		Dictionary<int, QuestStatusItem> dictionary = new Dictionary<int, QuestStatusItem>();
		int[] array = new int[3] { 0, 1, 2 };
		foreach (int num in array)
		{
			int[] array2 = new int[1] { 1 };
			foreach (int rewardTrackType in array2)
			{
				if (!(ReadMember(CreateActiveQuestListDataModel(manager, num, rewardTrackType), "Quests") is IEnumerable enumerable))
				{
					continue;
				}
				foreach (object item in enumerable)
				{
					if (item != null)
					{
						int num2 = ReadMemberAsInt(item, "QuestId", 0);
						if (num2 > 0)
						{
							dictionary[num2] = new QuestStatusItem
							{
								QuestId = num2,
								PoolId = ReadMemberAsInt(item, "PoolId", 0),
								PoolType = (ReadMemberAsString(item, "PoolType") ?? (num switch
								{
									2 => "WEEKLY", 
									1 => "DAILY", 
									_ => "NONE", 
								})),
								Name = (ReadMemberAsString(item, "Name") ?? ""),
								Description = (ReadMemberAsString(item, "Description") ?? ""),
								Progress = Math.Max(0, ReadMemberAsInt(item, "Progress", 0)),
								Quota = Math.Max(0, ReadMemberAsInt(item, "Quota", 0)),
								RerollCount = Math.Max(0, ReadMemberAsInt(item, "RerollCount", 0)),
								RewardTrackXp = Math.Max(0, ReadMemberAsInt(item, "RewardTrackXp", 0)),
								Status = (ReadMemberAsString(item, "Status") ?? ""),
								IsChainQuest = ReadMemberAsBool(item, "IsChainQuest", defaultValue: false),
								TimeUntilExpiration = (ReadMemberAsString(item, "TimeUntilExpiration") ?? "")
							};
						}
					}
				}
			}
		}
		return (from item in dictionary.Values
			orderby (!string.Equals(item.PoolType, "DAILY", StringComparison.OrdinalIgnoreCase)) ? 1 : 0, item.QuestId descending
			select item).ToArray();
	}

	private static object CreateActiveQuestListDataModel(object manager, int poolType, int rewardTrackType)
	{
		if (manager == null)
		{
			return null;
		}
		try
		{
			MethodInfo methodInfo = manager.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) => string.Equals(item.Name, "CreateActiveQuestsDataModel", StringComparison.Ordinal) && item.GetParameters().Length == 3);
			if (methodInfo == null)
			{
				return null;
			}
			ParameterInfo[] parameters = methodInfo.GetParameters();
			return methodInfo.Invoke(manager, new object[3]
			{
				ConvertIntArgument(poolType, parameters[0].ParameterType),
				ConvertIntArgument(rewardTrackType, parameters[1].ParameterType),
				false
			});
		}
		catch
		{
			return null;
		}
	}

	private static QuestPoolStatusItem[] ReadQuestPoolStates(object manager, IReadOnlyDictionary<int, string> taskPoolTypes)
	{
		if (!(ReadMember(manager, "m_questPoolState") is IEnumerable enumerable))
		{
			return Array.Empty<QuestPoolStatusItem>();
		}
		List<QuestPoolStatusItem> list = new List<QuestPoolStatusItem>();
		foreach (object item in enumerable)
		{
			object obj = ((item is DictionaryEntry dictionaryEntry) ? dictionaryEntry.Value : ReadMember(item, "Value"));
			if (obj != null)
			{
				int num = ReadMemberAsInt(obj, "QuestPoolId", 0);
				if (taskPoolTypes.TryGetValue(num, out var value) && (string.Equals(value, "DAILY", StringComparison.OrdinalIgnoreCase) || string.Equals(value, "WEEKLY", StringComparison.OrdinalIgnoreCase)))
				{
					list.Add(new QuestPoolStatusItem
					{
						PoolId = num,
						PoolType = value,
						RerollAvailableCount = Math.Max(0, ReadMemberAsInt(obj, "RerollAvailableCount", 0)),
						SecondsUntilNextGrant = Math.Max(0, ReadMemberAsInt(obj, "SecondsUntilNextGrant", 0)),
						BankedQuestCount = Math.Max(0, ReadMemberAsInt(obj, "BankedQuestCount", 0))
					});
				}
			}
		}
		return list.OrderBy((QuestPoolStatusItem item) => item.PoolType, StringComparer.Ordinal).ThenBy((QuestPoolStatusItem item) => item.PoolId).ToArray();
	}

	private BridgeResponse ClaimRewardTrackRewards(BridgeRequest request)
	{
		bool flag = GetBool(request.ArgumentsJson, "requireMainMenuReady", defaultValue: false);
		bool flag2 = GetBool(request.ArgumentsJson, "beforeMatch", defaultValue: false);
		if (flag2 && !IsPreMatchRewardSceneSafe())
		{
			return BridgeResponse.Success(new
			{
				unsafeToStart = true
			});
		}
		bool flag3 = flag | flag2;
		if (flag)
		{
			MainMenuReadiness mainMenuReadiness = ReadMainMenuReadiness();
			if (!mainMenuReadiness.ready || mainMenuReadiness.rewardPending)
			{
				return BridgeResponse.Success(new
				{
					deferred = true
				});
			}
		}
		int num = Math.Max(0, GetInt(request.ArgumentsJson, "maxClaims", 20));
		int num2 = Math.Max(1, GetInt(request.ArgumentsJson, "maxRewards", Math.Max(80, num * 2)));
		bool flag4 = GetBool(request.ArgumentsJson, "claimChooseOne", defaultValue: false);
		bool includeEventTracks = GetBool(request.ArgumentsJson, "includeEventTracks", defaultValue: false);
		bool includeApprenticeTracks = GetBool(request.ArgumentsJson, "includeApprenticeTracks", defaultValue: false);
		bool includePetTracks = GetBool(request.ArgumentsJson, "includePetTracks", defaultValue: false);
		int onlyTrackType = GetInt(request.ArgumentsJson, "onlyTrackType", 0);
		RewardTrackReadResult rewardTrackReadResult = ReadRewardTrackClaimCandidates(includeEventTracks, includeApprenticeTracks, includePetTracks, onlyTrackType);
		if (flag3)
		{
			num = Math.Min(num, 1);
			if (rewardTrackReadResult.Candidates.Any((RewardTrackClaimCandidate item) => item.IsClaimable && $"{item.TrackId}:{item.Level}:{item.PaidType}" == _pendingMainMenuRewardKey))
			{
				return BridgeResponse.Success(new
				{
					deferred = true,
					awaitingAcknowledgement = true
				});
			}
			_pendingMainMenuRewardKey = null;
		}
		List<object> list = new List<object>();
		List<object> list2 = new List<object>();
		List<object> list3 = new List<object>();
		if (rewardTrackReadResult.Supported && rewardTrackReadResult.LoggedIn && rewardTrackReadResult.RewardTracksReady && num > 0)
		{
			foreach (RewardTrackClaimCandidate item in rewardTrackReadResult.Candidates.Where((RewardTrackClaimCandidate item) => item.IsClaimable))
			{
				if (list.Count >= num)
				{
					break;
				}
				if (item.ChooseOne && !flag4)
				{
					list2.Add(DescribeRewardTrackCandidate(item));
					continue;
				}
				int chooseOneRewardItemId = (item.ChooseOne ? item.FirstRewardItemAssetId : 0);
				if (TryClaimRewardTrackReward(item, chooseOneRewardItemId, out var methodName, out var error))
				{
					if (flag3)
					{
						_pendingMainMenuRewardKey = $"{item.TrackId}:{item.Level}:{item.PaidType}";
					}
					list.Add(new
					{
						reward = DescribeRewardTrackCandidate(item),
						method = methodName,
						chooseOneRewardItemId = chooseOneRewardItemId
					});
					if (!flag3)
					{
						Thread.Sleep(250);
					}
				}
				else
				{
					list3.Add(new
					{
						reward = DescribeRewardTrackCandidate(item),
						method = methodName,
						error = (string.IsNullOrWhiteSpace(error) ? "ClaimReward returned false." : error)
					});
				}
			}
		}
		if (!flag3 && list.Count > 0)
		{
			Thread.Sleep(400);
		}
		RewardTrackReadResult rewardTrackReadResult2 = ReadRewardTrackClaimCandidates(includeEventTracks, includeApprenticeTracks, includePetTracks, onlyTrackType);
		return BridgeResponse.Success(new
		{
			supported = rewardTrackReadResult.Supported,
			loggedIn = rewardTrackReadResult.LoggedIn,
			rewardTracksReady = rewardTrackReadResult.RewardTracksReady,
			reason = rewardTrackReadResult.Reason,
			maxClaims = num,
			claimChooseOne = flag4,
			includeEventTracks = includeEventTracks,
			includeApprenticeTracks = includeApprenticeTracks,
			includePetTracks = includePetTracks,
			onlyTrackType = onlyTrackType,
			dataModelUnclaimedCountBefore = rewardTrackReadResult.DataModelUnclaimedCount,
			claimableCountBefore = Enumerable.Count(rewardTrackReadResult.Candidates, (RewardTrackClaimCandidate item) => item.IsClaimable && !item.ChooseOne),
			chooseOneClaimableCountBefore = Enumerable.Count(rewardTrackReadResult.Candidates, (RewardTrackClaimCandidate item) => item.IsClaimable && item.ChooseOne),
			claimedCount = list.Count,
			skippedChooseOneCount = list2.Count,
			failedCount = list3.Count,
			remainingClaimableCount = Enumerable.Count(rewardTrackReadResult2.Candidates, (RewardTrackClaimCandidate item) => item.IsClaimable && !item.ChooseOne),
			remainingChooseOneClaimableCount = Enumerable.Count(rewardTrackReadResult2.Candidates, (RewardTrackClaimCandidate item) => item.IsClaimable && item.ChooseOne),
			claimedRewards = list.Take(num2).ToArray(),
			skippedChooseOneRewards = list2.Take(num2).ToArray(),
			failedRewards = list3.Take(num2).ToArray(),
			before = ToRewardTrackPayload(rewardTrackReadResult, num2),
			after = ToRewardTrackPayload(rewardTrackReadResult2, num2)
		});
	}

	private BridgeResponse DismissNewcomerTutorial()
	{
		GameObject gameObject = EnumerateObjects().FirstOrDefault((GameObject gameObject4) => gameObject4.activeInHierarchy && string.Equals(gameObject4.name, "SkipTutorial_Popup", StringComparison.OrdinalIgnoreCase) && GetPath(gameObject4).IndexOf("Popup Bone", StringComparison.OrdinalIgnoreCase) >= 0);
		if (gameObject != null)
		{
			GameObject gameObject2 = (from item in gameObject.GetComponentsInChildren<Transform>(includeInactive: true)
				where item != null && item.gameObject != null
				select item.gameObject).FirstOrDefault((GameObject gameObject4) => gameObject4.activeInHierarchy && (string.Equals(gameObject4.name, "Button_left", StringComparison.OrdinalIgnoreCase) || string.Equals(gameObject4.name, "LeftButton", StringComparison.OrdinalIgnoreCase)));
			string text = ((gameObject2 == null) ? null : (TryInvokePegUiPressRelease(gameObject2) ?? TryInvokePegUiClick(gameObject2) ?? TryInvokeCommonClickMethod(gameObject2)));
			return BridgeResponse.Success(new
			{
				visible = true,
				dismissed = (text != null),
				kind = "SkipTutorialConfirmation",
				target = Describe(gameObject2 ?? gameObject, includeComponents: false),
				method = (text ?? ""),
				error = ((text == null) ? "The verified left-side skip confirmation button was not available." : "")
			});
		}
		GameObject gameObject3 = ResolveObject(Selector.From("{\"path\":\"/BaseUI(Clone)/BnetBar/SkipTutButton/SkipTutButton\"}"));
		if (gameObject3 == null || !gameObject3.activeInHierarchy)
		{
			return BridgeResponse.Success(new
			{
				visible = false,
				dismissed = false,
				kind = "",
				method = "",
				error = ""
			});
		}
		string text2 = TryInvokePegUiClick(gameObject3) ?? TryInvokePegUiPressRelease(gameObject3) ?? TryInvokeCommonClickMethod(gameObject3);
		return BridgeResponse.Success(new
		{
			visible = true,
			dismissed = (text2 != null),
			kind = "SkipTutorialButton",
			target = Describe(gameObject3, includeComponents: false),
			method = (text2 ?? ""),
			error = ((text2 == null) ? "The verified tutorial skip button could not be clicked." : "")
		});
	}

	private BridgeResponse DismissNewcomerPopup()
	{
		if (IsActiveGameInProgress())
		{
			return BridgeResponse.Success(new
			{
				visible = false,
				dismissed = false,
				kind = "",
				method = "",
				error = "Newcomer popup controls are not inspected during active gameplay."
			});
		}
		GameObject gameObject = ResolveObject(Selector.From("{\"path\":\"/OverlayUI(Clone)/UICanvasHeightScale/Center/NPPG_RewardTrackFlow Popup Bone/NPPG_RewardTrackFlow/Root/OkayButton\"}"));
		if (gameObject != null && gameObject.activeInHierarchy)
		{
			string text = TryInvokePegUiTap(gameObject) ?? TryInvokePegUiClick(gameObject) ?? TryInvokePegUiPressRelease(gameObject) ?? TryInvokeCommonClickMethod(gameObject);
			return BridgeResponse.Success(new
			{
				visible = true,
				dismissed = (text != null),
				kind = "NPPG_RewardTrackFlow",
				target = Describe(gameObject, includeComponents: false),
				method = (text ?? ""),
				error = ((text == null) ? "The verified NPPG_RewardTrackFlow OkayButton could not be clicked." : "")
			});
		}
		GameObject gameObject2 = ResolveObject(Selector.From("{\"path\":\"/OverlayUI(Clone)/UICanvasHeightScale/Center/NPPG_DeckPickerArchetypes Popup Bone/NPPG_DeckPickerArchetypes/Root/OkayButton\"}"));
		if (gameObject2 != null && gameObject2.activeInHierarchy)
		{
			string text2 = TryInvokePegUiClick(gameObject2) ?? TryInvokePegUiPressRelease(gameObject2) ?? TryInvokeCommonClickMethod(gameObject2);
			return BridgeResponse.Success(new
			{
				visible = true,
				dismissed = (text2 != null),
				kind = "NPPG_DeckPickerArchetypes",
				target = Describe(gameObject2, includeComponents: false),
				method = (text2 ?? ""),
				error = ((text2 == null) ? "The verified archetype OkayButton could not be clicked." : "")
			});
		}
		GameObject gameObject3 = EnumerateObjects().FirstOrDefault((GameObject gameObject7) => IsVisiblePopupComponent(gameObject7, "CardReward"));
		if (gameObject3 != null)
		{
			GameObject gameObject4 = (from item in gameObject3.GetComponentsInChildren<Transform>(includeInactive: true)
				where item != null && item.gameObject != null
				select item.gameObject).FirstOrDefault((GameObject gameObject7) => gameObject7.activeInHierarchy && string.Equals(gameObject7.name, "ClickCatcher", StringComparison.OrdinalIgnoreCase) && GetPath(gameObject7).IndexOf("/CardReward", StringComparison.OrdinalIgnoreCase) >= 0);
			string text3 = ((gameObject4 == null) ? null : (TryInvokePegUiPressRelease(gameObject4) ?? TryInvokePegUiClick(gameObject4) ?? TryInvokeCommonClickMethod(gameObject4)));
			return BridgeResponse.Success(new
			{
				visible = true,
				dismissed = (text3 != null),
				kind = "CardReward",
				target = Describe(gameObject4 ?? gameObject3, includeComponents: false),
				method = (text3 ?? ""),
				error = ((text3 == null) ? "The verified CardReward ClickCatcher was not available." : "")
			});
		}
		RewardPopupDismissResult rewardPopupDismissResult = DismissRewardScrollPopupCore();
		if (rewardPopupDismissResult.Visible)
		{
			return BridgeResponse.Success(ToRewardPopupDismissPayload(rewardPopupDismissResult));
		}
		GameObject gameObject5 = EnumerateObjects().FirstOrDefault((GameObject gameObject7) => gameObject7.activeInHierarchy && GetPath(gameObject7).IndexOf("Popup Bone", StringComparison.OrdinalIgnoreCase) >= 0 && (gameObject7.name ?? "").IndexOf("ApprenticeTrackRewardsPopup", StringComparison.OrdinalIgnoreCase) >= 0);
		if (gameObject5 != null)
		{
			GameObject gameObject6 = (from item in gameObject5.GetComponentsInChildren<Transform>(includeInactive: true)
				where item != null && item.gameObject != null
				select item.gameObject into gameObject7
				where gameObject7.activeInHierarchy
				select gameObject7).FirstOrDefault((GameObject gameObject7) => ContainsAny(gameObject7.name ?? "", "ClickCatcher", "Clickable", "DoneButton", "CloseButton"));
			string text4 = ((gameObject6 == null) ? null : (TryInvokePegUiPressRelease(gameObject6) ?? TryInvokePegUiClick(gameObject6) ?? TryInvokeCommonClickMethod(gameObject6)));
			return BridgeResponse.Success(new
			{
				visible = true,
				dismissed = (text4 != null),
				kind = "ApprenticeTrackRewardsPopup",
				target = Describe(gameObject6 ?? gameObject5, includeComponents: false),
				method = (text4 ?? ""),
				error = ((text4 == null) ? "No verified close target was available." : "")
			});
		}
		return BridgeResponse.Success(new
		{
			visible = false,
			dismissed = false,
			kind = "",
			method = "",
			error = ""
		});
	}

	private SetRotationTransitionResult TryHandleSetRotationTransitionCore()
	{
		SetRotationTransitionResult setRotationTransitionResult = new SetRotationTransitionResult();
		if (IsActiveGameInProgress())
		{
			return setRotationTransitionResult;
		}
		GameObject gameObject = GameObject.Find("/TheBox(Clone)");
		setRotationTransitionResult.BoxState = ReadBoxState(gameObject);
		if (string.Equals(setRotationTransitionResult.BoxState, "SET_ROTATION", StringComparison.OrdinalIgnoreCase))
		{
			return TryEnterRotationTutorial(setRotationTransitionResult, gameObject);
		}
		GameObject gameObject3 = GameObject.Find("/Tournament(Clone)/DeckPickerTray(Clone)");
		if (gameObject3 == null || !gameObject3.activeInHierarchy)
		{
			return setRotationTransitionResult;
		}
		Component component = gameObject3.GetComponents<Component>().FirstOrDefault((Component component2) => component2 != null && ComponentTypeMatches(component2, "DeckPickerTrayDisplay"));
		setRotationTransitionResult.TutorialState = ReadMember(component, "m_setRotationTutorialState")?.ToString() ?? "";
		if (_setRotationReturnInFlight)
		{
			setRotationTransitionResult.Visible = true;
			setRotationTransitionResult.Pending = true;
			setRotationTransitionResult.Stage = "CompletingSetRotationTutorial";
			setRotationTransitionResult.Target = Describe(gameObject3, includeComponents: false);
			return setRotationTransitionResult;
		}
		if (!string.Equals(setRotationTransitionResult.TutorialState, "READY", StringComparison.OrdinalIgnoreCase))
		{
			return setRotationTransitionResult;
		}
		setRotationTransitionResult.Visible = true;
		setRotationTransitionResult.Pending = true;
		setRotationTransitionResult.Stage = "CompletingSetRotationTutorial";
		setRotationTransitionResult.Target = Describe(gameObject3, includeComponents: false);
		if (!TryInvokeZeroArgMethod(component, "MarkSetRotationComplete", out var methodName, out var error))
		{
			setRotationTransitionResult.Failed = true;
			setRotationTransitionResult.Error = error;
			return setRotationTransitionResult;
		}
		if (!TryInvokeZeroArgMethod(component, "OnWelcomeQuestDismiss", out var methodName2, out var error2))
		{
			setRotationTransitionResult.Failed = true;
			setRotationTransitionResult.Error = error2;
			return setRotationTransitionResult;
		}
		_setRotationReturnInFlight = true;
		StartCoroutine(FinishSetRotationReturn(component));
		setRotationTransitionResult.Dismissed = true;
		setRotationTransitionResult.Returned = true;
		setRotationTransitionResult.Method = methodName + "; " + methodName2 + "; DeckPickerTrayDisplay.BackOutToHub()";
		return setRotationTransitionResult;
	}

	private SetRotationTransitionResult TryEnterRotationTutorial(SetRotationTransitionResult result, GameObject root)
	{
		result.Pending = true;
		result.Visible = true;
		result.Stage = "EnterSetRotationTutorial";
		SceneMgr scene = SceneMgr.Get();
		Box box = Box.Get();
		BoxMenuButton button = box == null ? null : ReadMember(box, "m_setRotationButton") as BoxMenuButton;
		PopupDisplayManager popupDisplay = PopupDisplayManager.Get();
		DialogManager dialogManager = DialogManager.Get();
		if (scene != null && (int)scene.GetMode() == 3 && scene.IsSceneLoaded() && !scene.IsTransitionNowOrPending() && !GameUtils.IsAnyTransitionActive() && box != null && box.gameObject == root && (int)box.GetState() == 11 && button != null && button.isActiveAndEnabled && ((PegUIElement)button).IsEnabled() && ((PegUIElement)button).IsEnabled((UIEventType)2) && button.transform.IsChildOf(root.transform) && IsNetworkLoggedIn() && popupDisplay != null && dialogManager != null && !dialogManager.ShowingDialog())
		{
			object loadingDialog = ReadMember(dialogManager, "m_loadingDialog");
			if ((!(loadingDialog is bool loading) || !loading) && FindReturningWelcomeBanner() == null)
			{
				result.Target = Describe(button.gameObject, includeComponents: false);
				if (!popupDisplay.IsShowing)
				{
					((PegUIElement)button).TriggerPress();
					((PegUIElement)button).TriggerRelease();
					result.Method = "BoxMenuButton.TriggerPress+TriggerRelease()";
					goto Done;
				}
				object onlyShowing = typeof(PopupDisplayManager).GetField("s_isShowing", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null);
				if (onlyShowing is bool showing && showing && UserAttentionManager.IsBlockedBy((UserAttentionBlocker)2) && UserAttentionManager.CanShowAttentionGrabber((UserAttentionBlocker)2, "SetRotation") && WelcomeQuests.Get() == null)
				{
					NarrativeManager narrative = NarrativeManager.Get();
					if (narrative == null || !narrative.IsShowingBlockingDialog())
					{
						BannerManager banner = BannerManager.Get();
						if (banner != null && !banner.IsShowing)
						{
							RewardXpNotificationManager xp = RewardXpNotificationManager.Get();
							if (xp != null && !xp.IsShowingXpGains && !InitialDownloadDialog.IsVisible && FindStartupBlockingPopup() == null)
							{
								if ((object)_blockedRotationButton != (object)button)
								{
									_blockedRotationButton = button;
									_blockedRotationSince = Time.realtimeSinceStartup;
									return result;
								}
								if (Time.realtimeSinceStartup - _blockedRotationSince < 6f)
								{
									return result;
								}
								box.OnSetRotationButtonPressed(new UIEvent((UIEventType)2, (PegUIElement)button));
								result.Method = "Box.OnSetRotationButtonPressed";
								goto Done;
							}
						}
					}
				}
				_blockedRotationButton = null;
				return result;
			}
		}
		_blockedRotationButton = null;
		return result;
	Done:
		_blockedRotationButton = null;
		result.Dismissed = (int)scene.GetMode() == 7 || scene.IsTransitionNowOrPending() || (int)box.GetState() == 12;
		result.Pending = !result.Dismissed;
		return result;
	}

	private BridgeResponse ReturnNewcomerToMainMenu()
	{
		if (IsActiveGameInProgress())
		{
			return BridgeResponse.Failure("Cannot leave the constructed lobby during active gameplay.");
		}
		CardListPopup cardNotice = CurrentCardNotice();
		if (cardNotice != null)
		{
			return AcknowledgeCardNotice(cardNotice.GetInstanceID());
		}
		SetRotationTransitionResult setRotationTransitionResult = TryHandleSetRotationTransitionCore();
		if (setRotationTransitionResult.Failed)
		{
			return BridgeResponse.Failure(setRotationTransitionResult.Error);
		}
		if (setRotationTransitionResult.Visible)
		{
			return BridgeResponse.Success(new
			{
				visible = true,
				returned = setRotationTransitionResult.Returned,
				pending = setRotationTransitionResult.Pending,
				stage = setRotationTransitionResult.Stage,
				boxState = setRotationTransitionResult.BoxState,
				tutorialState = setRotationTransitionResult.TutorialState,
				target = setRotationTransitionResult.Target,
				method = setRotationTransitionResult.Method,
				error = setRotationTransitionResult.Error
			});
		}
		string boxState = setRotationTransitionResult.BoxState;
		GameObject gameObject = ResolveObject(Selector.From("{\"path\":\"/Tournament(Clone)/DeckPickerTray(Clone)\"}"));
		if (gameObject == null || !gameObject.activeInHierarchy)
		{
			return BridgeResponse.Success(new
			{
				visible = false,
				returned = false,
				stage = "NotVisible",
				boxState = boxState,
				method = ""
			});
		}
		Component component = gameObject.GetComponents<Component>().FirstOrDefault((Component component2) => component2 != null && ComponentTypeMatches(component2, "DeckPickerTrayDisplay"));
		string tutorialState = ReadMember(component, "m_setRotationTutorialState")?.ToString() ?? "";
		if (component != null && TryInvokeZeroArgMethod(component, "BackOutToHub", out var methodName, out var _))
		{
			return BridgeResponse.Success(new
			{
				visible = true,
				returned = true,
				stage = "ReturnFromConstructedLobby",
				tutorialState = tutorialState,
				target = Describe(gameObject, includeComponents: false),
				method = methodName,
				error = ""
			});
		}
		GameObject gameObject2 = (from item in gameObject.GetComponentsInChildren<Transform>(includeInactive: true)
			where item != null && item.gameObject != null
			select item.gameObject).FirstOrDefault((GameObject gameObject3) => gameObject3.activeInHierarchy && ContainsAny(gameObject3.name ?? "", "Button_Back", "BackButton", "ReturnButton", "ExitButton") && GetPath(gameObject3).IndexOf("/Tournament(Clone)/DeckPickerTray(Clone)/", StringComparison.OrdinalIgnoreCase) >= 0);
		string text = ((gameObject2 == null) ? null : (TryInvokePegUiClick(gameObject2) ?? TryInvokePegUiPressRelease(gameObject2) ?? TryInvokeCommonClickMethod(gameObject2)));
		return BridgeResponse.Success(new
		{
			visible = true,
			returned = (text != null),
			stage = "ReturnButtonFallback",
			tutorialState = tutorialState,
			target = Describe(gameObject2 ?? gameObject, includeComponents: false),
			method = (text ?? ""),
			error = ((text == null) ? "The verified constructed-lobby back button was not available." : "")
		});
	}

	private IEnumerator FinishSetRotationReturn(Component deckPicker)
	{
		yield return new WaitForSecondsRealtime(4f);
		try
		{
			if (!IsActiveGameInProgress() && deckPicker != null && (object)FindReturningDeckPicker() == deckPicker && ReadMember(deckPicker, "m_setRotationTutorialState")?.ToString() == "INACTIVE")
			{
				if (TryInvokeZeroArgMethod(deckPicker, "BackOutToHub", out var methodName, out var error))
				{
					Logger.LogInfo("Completed set-rotation tutorial and returned to hub via " + methodName + ".");
				}
				else
				{
					Logger.LogWarning("Unable to return from set-rotation tutorial: " + error);
				}
			}
		}
		finally
		{
			_setRotationReturnInFlight = false;
		}
	}

	private RewardPopupDismissResult DismissNextNewcomerRewardPopupCore()
	{
		Func<RewardPopupDismissResult>[] array = new Func<RewardPopupDismissResult>[10] { DismissRewardScrollPopupCore, DismissSeasonEndRewardPopupCore, DismissTavernBrawlRewardChestCore, DismissRankedRewardDisplayCore, DismissCardBackRewardPopupCore, DismissDeckRewardPopupCore, DismissBoosterPackRewardPopupCore, DismissForgotRewardsPopupCore, DismissGenericRewardPopupCore, DismissEndOfGameXpRewardCore };
		for (int i = 0; i < array.Length; i++)
		{
			RewardPopupDismissResult rewardPopupDismissResult = array[i]();
			if (rewardPopupDismissResult.Visible || rewardPopupDismissResult.Dismissed)
			{
				return rewardPopupDismissResult;
			}
		}
		return new RewardPopupDismissResult
		{
			Kind = "",
			Visible = false,
			Dismissed = false,
			Method = "",
			Error = ""
		};
	}

	private BridgeResponse DismissRewardPopup(BridgeRequest request)
	{
		List<RewardPopupDismissResult> list = new List<RewardPopupDismissResult>();
		RewardPopupDismissResult rewardPopupDismissResult = DismissRewardScrollPopupCore(GetBool(request.ArgumentsJson, "requireMainMenuReady", defaultValue: false));
		list.Add(rewardPopupDismissResult);
		if (rewardPopupDismissResult.Visible || rewardPopupDismissResult.Dismissed)
		{
			return BridgeResponse.Success(ToRewardPopupDismissPayload(rewardPopupDismissResult, list));
		}
		RewardPopupDismissResult rewardPopupDismissResult2 = TryAcceptCardReplacementPopup();
		if (rewardPopupDismissResult2.Visible)
		{
			return BridgeResponse.Success(ToRewardPopupDismissPayload(rewardPopupDismissResult2));
		}
		RewardPopupDismissResult rewardPopupDismissResult3 = DismissSeasonEndRewardPopupCore();
		list.Add(rewardPopupDismissResult3);
		if (rewardPopupDismissResult3.Dismissed || rewardPopupDismissResult3.Visible)
		{
			return BridgeResponse.Success(ToRewardPopupDismissPayload(rewardPopupDismissResult3, list));
		}
		RewardPopupDismissResult rewardPopupDismissResult4 = DismissTavernBrawlRewardChestCore();
		list.Add(rewardPopupDismissResult4);
		if (rewardPopupDismissResult4.Visible || rewardPopupDismissResult4.Dismissed)
		{
			return BridgeResponse.Success(ToRewardPopupDismissPayload(rewardPopupDismissResult4, list));
		}
		RewardPopupDismissResult rewardPopupDismissResult5 = DismissRankedRewardDisplayCore();
		list.Add(rewardPopupDismissResult5);
		if (rewardPopupDismissResult5.Dismissed || rewardPopupDismissResult5.Visible)
		{
			return BridgeResponse.Success(ToRewardPopupDismissPayload(rewardPopupDismissResult5, list));
		}
		RewardPopupDismissResult rewardPopupDismissResult6 = DismissCardBackRewardPopupCore();
		list.Add(rewardPopupDismissResult6);
		if (rewardPopupDismissResult6.Visible || rewardPopupDismissResult6.Dismissed)
		{
			return BridgeResponse.Success(ToRewardPopupDismissPayload(rewardPopupDismissResult6, list));
		}
		RewardPopupDismissResult rewardPopupDismissResult7 = DismissDeckRewardPopupCore();
		list.Add(rewardPopupDismissResult7);
		if (rewardPopupDismissResult7.Dismissed)
		{
			return BridgeResponse.Success(ToRewardPopupDismissPayload(rewardPopupDismissResult7, list));
		}
		RewardPopupDismissResult rewardPopupDismissResult8 = DismissBoosterPackRewardPopupCore();
		list.Add(rewardPopupDismissResult8);
		if (rewardPopupDismissResult8.Dismissed)
		{
			return BridgeResponse.Success(ToRewardPopupDismissPayload(rewardPopupDismissResult8, list));
		}
		RewardPopupDismissResult rewardPopupDismissResult9 = DismissForgotRewardsPopupCore();
		list.Add(rewardPopupDismissResult9);
		if (rewardPopupDismissResult9.Dismissed)
		{
			return BridgeResponse.Success(ToRewardPopupDismissPayload(rewardPopupDismissResult9, list));
		}
		RewardPopupDismissResult rewardPopupDismissResult10 = DismissGenericRewardPopupCore();
		list.Add(rewardPopupDismissResult10);
		if (rewardPopupDismissResult10.Dismissed)
		{
			return BridgeResponse.Success(ToRewardPopupDismissPayload(rewardPopupDismissResult10, list));
		}
		if (GetBool(request.ArgumentsJson, "requireMainMenuReady", defaultValue: false) && !list.Any((RewardPopupDismissResult item) => item.Visible))
		{
			object obj = InvokeNoArg(GetRewardTrackManager(), "GetRewardPresenter");
			if (TryInvokeBool(obj, "HasReward") && !TryInvokeBool(obj, "IsShowingReward"))
			{
				obj.GetType().GetMethod("ShowNextReward", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new Type[1] { typeof(Action) }, null)?.Invoke(obj, new object[1]);
				return BridgeResponse.Success(new
				{
					visible = true,
					dismissed = false,
					kind = "RewardTrackPresenter"
				});
			}
		}
		if (GetBool(request.ArgumentsJson, "includeEndOfGameXp", defaultValue: true))
		{
			RewardPopupDismissResult rewardPopupDismissResult11 = DismissEndOfGameXpRewardCore();
			list.Add(rewardPopupDismissResult11);
			RewardPopupDismissResult result;
			if (rewardPopupDismissResult11.Dismissed || rewardPopupDismissResult11.Visible)
			{
				result = rewardPopupDismissResult11;
			}
			else if (rewardPopupDismissResult10.Visible)
			{
				result = rewardPopupDismissResult10;
			}
			else if (rewardPopupDismissResult9.Visible)
			{
				result = rewardPopupDismissResult9;
			}
			else
			{
				result = (rewardPopupDismissResult8.Visible ? rewardPopupDismissResult8 : rewardPopupDismissResult);
			}
			return BridgeResponse.Success(ToRewardPopupDismissPayload(result, list));
		}
		RewardPopupDismissResult result2;
		if (rewardPopupDismissResult10.Visible)
		{
			result2 = rewardPopupDismissResult10;
		}
		else if (rewardPopupDismissResult9.Visible)
		{
			result2 = rewardPopupDismissResult9;
		}
		else
		{
			result2 = (rewardPopupDismissResult8.Visible ? rewardPopupDismissResult8 : rewardPopupDismissResult);
		}
		return BridgeResponse.Success(ToRewardPopupDismissPayload(result2, list));
	}

	private RewardPopupDismissResult DismissRankedRewardDisplayCore()
	{
		Component component = EnumerateObjects(sort: false).SelectMany((GameObject gameObject) => gameObject.GetComponents<Component>()).FirstOrDefault((Component component2) => component2 != null && ComponentTypeMatches(component2, "RankedRewardDisplay") && IsComponentActive(component2));
		if (component == null)
		{
			_rankedRewardDismissedInstanceId = 0;
			return new RewardPopupDismissResult
			{
				Kind = "RankedRewardDisplay",
				Visible = false,
				Dismissed = false
			};
		}
		int instanceID = component.GetInstanceID();
		if (_rankedRewardDismissedInstanceId == instanceID)
		{
			return new RewardPopupDismissResult
			{
				Kind = "RankedRewardDisplay",
				Visible = false,
				Dismissed = false,
				Target = Describe(component.gameObject, includeComponents: false),
				Method = "Hide (confirmed)"
			};
		}
		bool flag = TryInvokeZeroArgMethod(component, "Hide", out var methodName, out var error);
		if (flag)
		{
			_rankedRewardDismissedInstanceId = instanceID;
		}
		return new RewardPopupDismissResult
		{
			Kind = "RankedRewardDisplay",
			Visible = true,
			Dismissed = flag,
			Target = Describe(component.gameObject, includeComponents: false),
			Method = (methodName ?? ""),
			Error = (error ?? "")
		};
	}

	private RewardPopupDismissResult DismissSeasonEndRewardPopupCore()
	{
		Component component = (from component5 in EnumerateObjects(sort: false).SelectMany((GameObject gameObject4) => gameObject4.GetComponents<Component>())
			where component5 != null && ComponentTypeMatches(component5, "RewardBoxesDisplay") && IsComponentActive(component5)
			orderby component5.transform.GetSiblingIndex() descending, component5.GetInstanceID()
			select component5).FirstOrDefault();
		if (component != null)
		{
			GameObject gameObject = ReadGameObjectMember(component, "m_Root") ?? component.gameObject;
			Component component2 = ReadMember(component, "m_DoneButton") as Component;
			bool flag = ReadMemberAsBool(component, "m_doneButtonFinishedShown", defaultValue: false);
			var anon = (from gameObject4 in (((ReadMember(component, "m_rewardPackageInstances") ?? ReadMember(component, "m_RewardObjects")) is IEnumerable source) ? (from gameObject4 in source.Cast<object>().Select((object item) =>
					{
						if (item is GameObject result)
						{
							return result;
						}
						return (!(item is Component { gameObject: var gameObject4 })) ? null : gameObject4;
					})
					where gameObject4 != null
					select gameObject4).ToArray() : (from transform in gameObject.GetComponentsInChildren<Transform>(includeInactive: true)
					where transform != null && transform.gameObject != null
					select transform.gameObject into gameObject4
					where FindComponentByName(gameObject4, "RewardPackage") != null
					select gameObject4).ToArray()).Distinct()
				select new
				{
					GameObject = gameObject4,
					Package = FindComponentByName(gameObject4, "RewardPackage")
				} into item
				where item.Package != null && IsComponentActive(item.Package) && TryInvokeBool(item.Package, "IsEnabled")
				orderby ReadMemberAsInt(item.Package, "m_RewardIndex", int.MaxValue)
				select item).FirstOrDefault();
			if (anon != null)
			{
				bool dismissed = TryInvokeZeroArgMethod(anon.Package, "OpenReward", out var methodName, out var error);
				return new RewardPopupDismissResult
				{
					Kind = "SeasonEndRewardPackage",
					Visible = true,
					Dismissed = dismissed,
					Target = Describe(anon.GameObject, includeComponents: false),
					Method = (methodName ?? ""),
					Error = (error ?? "")
				};
			}
			if (flag && IsComponentActive(component2))
			{
				string text = TryInvokePegUiClick(component2.gameObject) ?? TryInvokePegUiPressRelease(component2.gameObject) ?? TryInvokeCommonClickMethod(component2.gameObject);
				return new RewardPopupDismissResult
				{
					Kind = "SeasonEndRewardPage",
					Visible = true,
					Dismissed = (text != null),
					Target = Describe(component2.gameObject, includeComponents: false),
					Method = (text ?? ""),
					Error = ((text == null) ? "The season-end reward Done button is visible but not clickable." : "")
				};
			}
			return new RewardPopupDismissResult
			{
				Kind = "SeasonEndRewardAnimation",
				Visible = true,
				Dismissed = false,
				Target = Describe(gameObject, includeComponents: false),
				Error = (flag ? "The reward page is complete but its Done button is still animating." : "Waiting for all season-end reward packages to finish opening.")
			};
		}
		var anon2 = (from gameObject4 in EnumerateObjects(sort: false)
			select new
			{
				GameObject = gameObject4,
				Component = gameObject4.GetComponents<Component>().FirstOrDefault((Component component5) => component5 != null && ComponentTypeMatches(component5, "SeasonEndDialog"))
			}).FirstOrDefault(item => item.Component != null && item.GameObject.activeInHierarchy);
		if (anon2 == null)
		{
			return new RewardPopupDismissResult
			{
				Kind = "SeasonEndReward",
				Visible = false,
				Dismissed = false
			};
		}
		Component component3 = anon2.Component;
		string text2 = ReadMemberAsString(component3, "m_currentMode") ?? "";
		string text3 = ReadMemberAsString(component3, "m_showAnimState") ?? "";
		if (string.Equals(text2, "CHEST_EARNED", StringComparison.OrdinalIgnoreCase))
		{
			if (ReadMemberAsBool(component3, "m_chestOpened", defaultValue: false))
			{
				return new RewardPopupDismissResult
				{
					Kind = "SeasonEndRewardChestAnimation",
					Visible = true,
					Dismissed = false,
					Target = Describe(anon2.GameObject, includeComponents: false),
					Error = "Waiting for the season-end reward chest to create its reward pages."
				};
			}
			GameObject gameObject2 = (from transform in anon2.GameObject.GetComponentsInChildren<Transform>(includeInactive: true)
				where transform != null && transform.gameObject != null
				select transform.gameObject).FirstOrDefault((GameObject gameObject4) => gameObject4.activeInHierarchy && GetPath(gameObject4).EndsWith("/Root/RankedRewardChest3D/RankedRewardChest3D/ClickBlocker", StringComparison.OrdinalIgnoreCase) && gameObject4.GetComponents<Component>().Any((Component component5) => component5 != null && (ComponentTypeMatches(component5, "Clickable") || ComponentTypeMatches(component5, "PegUIElement"))));
			string text4 = ((gameObject2 == null) ? null : (TryInvokePegUiClick(gameObject2) ?? TryInvokePegUiPressRelease(gameObject2) ?? TryInvokeCommonClickMethod(gameObject2)));
			return new RewardPopupDismissResult
			{
				Kind = "SeasonEndRewardChest",
				Visible = true,
				Dismissed = (text4 != null),
				Target = Describe(gameObject2 ?? anon2.GameObject, includeComponents: false),
				Method = (text4 ?? ""),
				Error = ((text4 == null) ? "The season-end reward chest click blocker is not ready." : "")
			};
		}
		if (ReadMemberAsBool(component3, "m_isOkayButtonHidden", defaultValue: false) || (!string.IsNullOrWhiteSpace(text3) && !string.Equals(text3, "FINISHED", StringComparison.OrdinalIgnoreCase)))
		{
			RewardPopupDismissResult rewardPopupDismissResult = new RewardPopupDismissResult();
			rewardPopupDismissResult.Kind = "SeasonEndRewardDialogAnimation";
			rewardPopupDismissResult.Visible = true;
			rewardPopupDismissResult.Dismissed = false;
			rewardPopupDismissResult.Target = Describe(anon2.GameObject, includeComponents: false);
			rewardPopupDismissResult.Error = "Waiting for the season-end dialog animation (" + text2 + "/" + text3 + ").";
			return rewardPopupDismissResult;
		}
		Component component4 = ReadMember(component3, "m_okayButton") as Component;
		GameObject gameObject3 = (IsComponentActive(component4) ? component4.gameObject : (from transform in anon2.GameObject.GetComponentsInChildren<Transform>(includeInactive: true)
			where transform != null && transform.gameObject != null
			select transform.gameObject).FirstOrDefault((GameObject gameObject4) => gameObject4.activeInHierarchy && string.Equals(gameObject4.name, "BackButtonV3_Dynamic", StringComparison.OrdinalIgnoreCase) && gameObject4.GetComponents<Component>().Any((Component component5) => component5 != null && ComponentTypeMatches(component5, "UIBButton"))));
		string text5 = ((gameObject3 == null) ? null : (TryInvokePegUiClick(gameObject3) ?? TryInvokePegUiPressRelease(gameObject3) ?? TryInvokeCommonClickMethod(gameObject3)));
		return new RewardPopupDismissResult
		{
			Kind = "SeasonEndRewardDialog",
			Visible = true,
			Dismissed = (text5 != null),
			Target = Describe(gameObject3 ?? anon2.GameObject, includeComponents: false),
			Method = (text5 ?? ""),
			Error = ((text5 == null) ? ("The season-end dialog Continue button is not ready (" + text2 + ").") : "")
		};
	}

	private RewardPopupDismissResult DismissDeckRewardPopupCore()
	{
		GameObject gameObject = EnumerateObjects().FirstOrDefault((GameObject gameObject3) => IsVisiblePopupComponent(gameObject3, "QuestToast"));
		if (gameObject == null)
		{
			return new RewardPopupDismissResult
			{
				Kind = "DeckReward",
				Visible = false,
				Dismissed = false
			};
		}
		GameObject gameObject2 = (from item in gameObject.GetComponentsInChildren<Transform>(includeInactive: true)
			where item != null && item.gameObject != null
			select item.gameObject).FirstOrDefault((GameObject gameObject3) => gameObject3.activeInHierarchy && string.Equals(gameObject3.name, "ClickCatcher", StringComparison.OrdinalIgnoreCase) && GetPath(gameObject3).IndexOf("/QuestToast(Clone)/ClickCatcher", StringComparison.OrdinalIgnoreCase) >= 0 && (from item in gameObject3.GetComponents<Component>()
			where item != null
			select item).Any((Component item) => ComponentTypeMatches(item, "PegUIElement")));
		string text = ((gameObject2 == null) ? null : (TryInvokePegUiClick(gameObject2) ?? TryInvokeCommonClickMethod(gameObject2)));
		if (text == null)
		{
			Component component = (from item in gameObject.GetComponents<Component>()
				where item != null
				select item).FirstOrDefault((Component item) => ComponentTypeMatches(item, "QuestToast"));
			if (component != null && TryInvokeZeroArgMethod(component, "CloseQuestToast", out var methodName, out var _))
			{
				text = methodName;
			}
		}
		return new RewardPopupDismissResult
		{
			Kind = "DeckReward",
			Visible = true,
			Dismissed = (text != null),
			Target = Describe(gameObject2 ?? gameObject, includeComponents: false),
			Method = (text ?? ""),
			Error = ((text == null) ? "The verified QuestToast ClickCatcher/CloseQuestToast was not available." : "")
		};
	}

	private BridgeResponse DismissRewardScrollPopup()
	{
		return BridgeResponse.Success(ToRewardPopupDismissPayload(DismissRewardScrollPopupCore()));
	}

	private RewardPopupDismissResult DismissRewardScrollPopupCore()
	{
		return DismissRewardScrollPopupCore(requireInitialized: false);
	}

	private RewardPopupDismissResult DismissRewardScrollPopupCore(bool requireInitialized)
	{
		Component component = FindVisibleRewardScrollComponent();
		if (component != null)
		{
			return DismissRewardScrollComponent(component, requireInitialized);
		}
		GameObject gameObject = ResolveObject(Selector.From("{\"name\":\"Clickable\",\"pathContains\":\"/RewardScroll Popup Bone/RewardScroll/Clickable\"}"));
		if (gameObject == null)
		{
			return new RewardPopupDismissResult
			{
				Kind = "RewardScroll",
				Visible = false,
				Dismissed = false
			};
		}
		string text = TryInvokePegUiPressRelease(gameObject);
		return new RewardPopupDismissResult
		{
			Kind = "RewardScroll",
			Visible = true,
			Dismissed = (text != null),
			Target = Describe(gameObject, includeComponents: false),
			Method = (text ?? "")
		};
	}

	private static RewardPopupDismissResult DismissRewardScrollComponent(Component rewardScroll, bool requireInitialized)
	{
		if (requireInitialized && !(ReadMember(rewardScroll, "OnRewardScrollHidden") is Delegate))
		{
			return new RewardPopupDismissResult
			{
				Kind = "RewardScroll",
				Visible = true,
				Dismissed = false
			};
		}
		bool dismissed = TryInvokeSingleArgMethod(rewardScroll, "Hide", false, out var methodName, out var error);
		return new RewardPopupDismissResult
		{
			Kind = "RewardScroll",
			Visible = true,
			Dismissed = dismissed,
			Target = Describe(rewardScroll.gameObject, includeComponents: false),
			Method = (methodName ?? ""),
			Error = (error ?? "")
		};
	}

	private static Component FindVisibleRewardScrollComponent()
	{
		Type type = FindLoadedComponentType("Hearthstone.Progression.RewardScroll");
		if (type == null)
		{
			return null;
		}
		return UnityEngine.Object.FindObjectsOfType(type).OfType<Component>().FirstOrDefault((Component component) => component != null && TryGetGameObject(component, out var gameObject) && IsBridgeVisibleObject(gameObject));
	}

	private RewardPopupDismissResult DismissBoosterPackRewardPopupCore()
	{
		GameObject[] array = FindVisibleBoosterPackRewardObjects().Take(4).ToArray();
		if (array.Length == 0)
		{
			return new RewardPopupDismissResult
			{
				Kind = "BoosterPackReward",
				Visible = false,
				Dismissed = false
			};
		}
		GameObject[] array2 = array;
		foreach (GameObject gameObject in array2)
		{
			Component component = (from item in gameObject.GetComponents<Component>()
				where item != null
				select item).FirstOrDefault((Component item) => ComponentTypeMatches(item, "BoosterPackReward"));
			Component component2 = ((component == null) ? null : (ReadMember(component, "m_clickCatcher") as Component));
			if (component2 != null && TryGetGameObject(component2, out var gameObject2))
			{
				string text = TryInvokePegUiClick(gameObject2) ?? TryInvokePegUiPressRelease(gameObject2);
				if (text != null)
				{
					return new RewardPopupDismissResult
					{
						Kind = "BoosterPackReward",
						Visible = true,
						Dismissed = true,
						Target = Describe(gameObject2, includeComponents: false),
						Method = text
					};
				}
			}
			if (component != null && (TryInvokeZeroArgMethod(component, "HideReward", out var methodName, out var error) || TryInvokeZeroArgMethod(component, "HideWithFX", out methodName, out error)))
			{
				return new RewardPopupDismissResult
				{
					Kind = "BoosterPackReward",
					Visible = true,
					Dismissed = true,
					Target = Describe(gameObject, includeComponents: false),
					Method = methodName,
					Error = (error ?? "")
				};
			}
			GameObject gameObject3 = gameObject.transform.Find("Root/ClickCatcher")?.gameObject;
			string text2 = ((gameObject3 == null) ? null : (TryInvokePegUiPressRelease(gameObject3) ?? TryInvokePegUiClick(gameObject3)));
			if (text2 != null)
			{
				return new RewardPopupDismissResult
				{
					Kind = "BoosterPackReward",
					Visible = true,
					Dismissed = true,
					Target = Describe(gameObject3, includeComponents: false),
					Method = text2
				};
			}
		}
		return new RewardPopupDismissResult
		{
			Kind = "BoosterPackReward",
			Visible = true,
			Dismissed = false,
			Target = Describe(array[0], includeComponents: false),
			Error = "No supported BoosterPackReward close method was found."
		};
	}

	private RewardPopupDismissResult DismissForgotRewardsPopupCore()
	{
		GameObject gameObject = EnumerateObjects().FirstOrDefault((GameObject gameObject3) => gameObject3.activeInHierarchy && (from item in gameObject3.GetComponents<Component>()
			where item != null
			select item).Any((Component item) => ComponentTypeMatches(item, "RewardTrackForgotRewardsPopup")));
		if (gameObject == null)
		{
			return new RewardPopupDismissResult
			{
				Kind = "RewardTrackForgotRewardsPopup",
				Visible = false,
				Dismissed = false
			};
		}
		GameObject gameObject2 = (from item in gameObject.GetComponentsInChildren<Transform>(includeInactive: true)
			where item != null && item.gameObject != null
			select item.gameObject).FirstOrDefault((GameObject gameObject3) => gameObject3.activeInHierarchy && string.Equals(gameObject3.name, "ButtonFramed", StringComparison.OrdinalIgnoreCase) && HasDescendantText(gameObject3, "GLOBAL_BUTTON_OK", "确定"));
		string text = ((gameObject2 == null) ? null : (TryInvokePegUiPressRelease(gameObject2) ?? TryInvokePegUiClick(gameObject2)));
		return new RewardPopupDismissResult
		{
			Kind = "RewardTrackForgotRewardsPopup",
			Visible = true,
			Dismissed = (text != null),
			Target = Describe(gameObject2 ?? gameObject, includeComponents: false),
			Method = (text ?? ""),
			Error = ((text == null) ? "The verified GLOBAL_BUTTON_OK confirmation button was not available." : "")
		};
	}

	private RewardPopupDismissResult DismissGenericRewardPopupCore()
	{
		GameObject[] array = (from gameObject3 in (from gameObject3 in EnumerateObjects()
				where !ContainsAny(gameObject3.name + " " + GetPath(gameObject3), "RankedRewardDisplay")
				select gameObject3).Where((GameObject gameObject3) =>
			{
				string text2 = gameObject3.name ?? "";
				string path = GetPath(gameObject3);
				bool activeInHierarchy = gameObject3.activeInHierarchy;
				return RewardPopupObjectPolicy.IsLikelyBlocking(text2, path, activeInHierarchy) && RewardPopupObjectPolicy.IsLikelyBlocking(text2, path, activeInHierarchy, IsHiddenBoosterPackRewardObject(gameObject3));
			})
			orderby GetPath(gameObject3).Length
			select gameObject3).Take(12).ToArray();
		if (array.Length == 0)
		{
			return new RewardPopupDismissResult
			{
				Kind = "GenericReward",
				Visible = false,
				Dismissed = false
			};
		}
		GameObject[] array2 = array;
		foreach (GameObject gameObject in array2)
		{
			GameObject[] array3 = (from gameObject3 in (from transform in gameObject.GetComponentsInChildren<Transform>(includeInactive: true)
					where transform != null && transform.gameObject != null
					select transform.gameObject into gameObject3
					where gameObject3.activeInHierarchy && IsRewardDismissClickTarget(gameObject3)
					select gameObject3).Concat(new GameObject[1] { gameObject }.Where(IsRewardDismissClickTarget))
				group gameObject3 by gameObject3.GetInstanceID() into @group
				select @group.First()).OrderBy(RewardDismissTargetPriority).ThenBy(GetPath).ToArray();
			foreach (GameObject gameObject2 in array3)
			{
				string text = TryInvokePegUiPressRelease(gameObject2) ?? TryInvokePegUiClick(gameObject2) ?? TryInvokeCommonClickMethod(gameObject2);
				if (text != null)
				{
					return new RewardPopupDismissResult
					{
						Kind = "GenericReward",
						Visible = true,
						Dismissed = true,
						Target = Describe(gameObject2, includeComponents: false),
						Method = text
					};
				}
			}
		}
		return new RewardPopupDismissResult
		{
			Kind = "GenericReward",
			Visible = true,
			Dismissed = false,
			Target = Describe(array[0], includeComponents: false),
			Error = "No safe internal reward dismiss target was found."
		};
	}

	private RewardPopupDismissResult DismissEndOfGameXpRewardCore()
	{
		object obj = InvokeStaticNoArg("Hearthstone.Progression.RewardXpNotificationManager", "Get");
		if (obj != null)
		{
			object obj2 = InvokeNoArg(obj, "get_IsShowingXpGains");
			if (obj2 is bool && (bool)obj2)
			{
				obj2 = InvokeNoArg(obj, "get_JustShowGameXp");
				bool flag = default;
				int num;
				if (obj2 is bool)
				{
					flag = (bool)obj2;
					num = 1;
				}
				else
				{
					num = 0;
				}
				bool flag2 = (byte)((uint)num & (flag ? 1u : 0u)) != 0;
				if (!flag2)
				{
					return new RewardPopupDismissResult
					{
						Kind = "EndOfGameRewardXp",
						Visible = true,
						Dismissed = false,
						Target = new
						{
							type = (obj.GetType().FullName ?? obj.GetType().Name)
						},
						Error = "XP notifications are active but are not paused in the end-of-game game-XP flow."
					};
				}
				bool dismissed = TryInvokeZeroArgMethod(obj, "ContinueNotifications", out var methodName, out var error);
				return new RewardPopupDismissResult
				{
					Kind = "EndOfGameRewardXp",
					Visible = true,
					Dismissed = dismissed,
					Target = new
					{
						type = (obj.GetType().FullName ?? obj.GetType().Name),
						justShowGameXp = flag2
					},
					Method = (methodName ?? ""),
					Error = (error ?? "")
				};
			}
		}
		return new RewardPopupDismissResult
		{
			Kind = "EndOfGameRewardXp",
			Visible = false,
			Dismissed = false
		};
	}

	private static bool IsRewardDismissClickTarget(GameObject gameObject)
	{
		string text = gameObject.name + " " + GetPath(gameObject);
		if (ContainsAny(text, "Claim", "Choose", "Purchase", "Shop", "RewardTrackButton"))
		{
			return false;
		}
		return ContainsAny(text, "Clickable", "ClickCatcher", "Hitbox", "Continue", "DoneButton", "CloseButton", "Dismiss", "Button_OK", "Button_Continue");
	}

	private static int RewardDismissTargetPriority(GameObject gameObject)
	{
		string text = gameObject.name + " " + GetPath(gameObject);
		if (ContainsAny(text, "Clickable", "ClickCatcher"))
		{
			return 0;
		}
		if (ContainsAny(text, "Continue", "DoneButton", "Button_OK"))
		{
			return 1;
		}
		if (ContainsAny(text, "CloseButton", "Dismiss"))
		{
			return 2;
		}
		return 3;
	}

	private static object ToRewardPopupDismissPayload(RewardPopupDismissResult result)
	{
		return ToRewardPopupDismissPayload(result, null);
	}

	private static object ToRewardPopupDismissPayload(RewardPopupDismissResult result, IReadOnlyCollection<RewardPopupDismissResult> attempts)
	{
		bool visible = result.Visible;
		bool dismissed = result.Dismissed;
		string kind = result.Kind ?? "";
		object target = result.Target;
		string method = result.Method ?? "";
		string error = result.Error ?? "";
		object[] array = attempts?.Select((RewardPopupDismissResult item) => new
		{
			visible = item.Visible,
			dismissed = item.Dismissed,
			kind = (item.Kind ?? ""),
			method = (item.Method ?? ""),
			error = (item.Error ?? "")
		}).ToArray();
		return new
		{
			visible = visible,
			dismissed = dismissed,
			kind = kind,
			target = target,
			method = method,
			error = error,
			attempts = (array ?? Array.Empty<object>())
		};
	}

	private BridgeResponse DismissInGameMessageModal()
	{
		GameObject gameObject = ResolveObject(Selector.From("{\"component\":\"Hearthstone.InGameMessage.UI.MessageModal\"}"));
		if (gameObject == null)
		{
			GameObject gameObject2 = ResolveObject(Selector.From("{\"component\":\"EventEndedPopup\"}"));
			Component component = ((gameObject2 == null) ? null : (from item in gameObject2.GetComponents<Component>()
				where item != null
				select item).FirstOrDefault((Component item) => ComponentTypeMatches(item, "EventEndedPopup")));
			if (component != null && TryInvokeZeroArgMethod(component, "Hide", out var methodName, out var error))
			{
				return BridgeResponse.Success(new
				{
					visible = true,
					dismissed = true,
					kind = "EventEndedPopup",
					target = Describe(gameObject2, includeComponents: false),
					method = methodName,
					error = (error ?? "")
				});
			}
			return BridgeResponse.Success(new
			{
				visible = false,
				dismissed = false,
				method = ""
			});
		}
		Component component2 = (from item in gameObject.GetComponents<Component>()
			where item != null
			select item).FirstOrDefault((Component item) => ComponentTypeMatches(item, "Hearthstone.InGameMessage.UI.MessageModal"));
		if (component2 != null && (TryInvokeZeroArgMethod(component2, "OnClosePressed", out var methodName2, out var error2) || TryInvokeZeroArgMethod(component2, "ForceClose", out methodName2, out error2)))
		{
			return BridgeResponse.Success(new
			{
				visible = true,
				dismissed = true,
				target = Describe(gameObject, includeComponents: false),
				method = methodName2,
				error = ""
			});
		}
		GameObject gameObject3 = ResolveObject(Selector.From("{\"name\":\"ButtonFramed\",\"pathContains\":\"/MessageModal/Root/BoardRoot/Button_Framed/Button_Framed/ButtonFramed\"}"));
		string text = ((gameObject3 == null) ? null : TryInvokePegUiPressRelease(gameObject3));
		return BridgeResponse.Success(new
		{
			visible = true,
			dismissed = (text != null),
			target = Describe(gameObject, includeComponents: false),
			method = (text ?? ""),
			error = ((component2 == null) ? "MessageModal component not found." : "")
		});
	}

	private BridgeResponse DismissNavigationPopup(BridgeRequest request)
	{
		CardListPopup cardNotice = CurrentCardNotice();
		if (cardNotice != null)
		{
			return AcknowledgeCardNotice(cardNotice.GetInstanceID());
		}
		RewardPopupDismissResult notice = DismissSetRotationNewPlayerNotice(FindSetRotationNewPlayerNotice());
		if (notice.Visible)
		{
			return BridgeResponse.Success(ToRewardPopupDismissPayload(notice));
		}
		Component component = FindVisibleRewardScrollComponent();
		if (component != null)
		{
			return BridgeResponse.Success(ToRewardPopupDismissPayload(DismissRewardScrollComponent(component, requireInitialized: true)));
		}
		RewardPopupDismissResult rewardPopupDismissResult = DismissRotatedBoostersPopup();
		if (rewardPopupDismissResult.Visible)
		{
			return BridgeResponse.Success(ToRewardPopupDismissPayload(rewardPopupDismissResult));
		}
		SetRotationTransitionResult setRotationTransitionResult = TryHandleSetRotationTransitionCore();
		if (setRotationTransitionResult.Failed)
		{
			return BridgeResponse.Failure(setRotationTransitionResult.Error);
		}
		if (setRotationTransitionResult.Visible)
		{
			return BridgeResponse.Success(new
			{
				visible = true,
				dismissed = setRotationTransitionResult.Dismissed,
				pending = setRotationTransitionResult.Pending,
				kind = "SetRotationTransition",
				stage = setRotationTransitionResult.Stage,
				boxState = setRotationTransitionResult.BoxState,
				tutorialState = setRotationTransitionResult.TutorialState,
				target = setRotationTransitionResult.Target,
				method = setRotationTransitionResult.Method,
				error = setRotationTransitionResult.Error
			});
		}
		RewardPopupDismissResult rewardPopupDismissResult2 = TryAcceptCardReplacementPopup();
		if (rewardPopupDismissResult2.Visible)
		{
			return BridgeResponse.Success(ToRewardPopupDismissPayload(rewardPopupDismissResult2));
		}
		GameObject gameObject2 = EnumerateObjects().FirstOrDefault((GameObject gameObject17) => gameObject17.activeInHierarchy && string.Equals(gameObject17.name, "AlertPopup(Clone)", StringComparison.OrdinalIgnoreCase) && (from item in gameObject17.GetComponents<Component>()
			where item != null
			select item).Any((Component item) => ComponentTypeMatches(item, "AlertPopup")));
		if (gameObject2 != null)
		{
			GameObject[] array = (from gameObject17 in (from item in gameObject2.GetComponentsInChildren<Component>(includeInactive: true)
					where item != null && item.gameObject != null && item.gameObject.activeInHierarchy && ComponentTypeMatches(item, "UIBButton")
					select item.gameObject).Distinct()
				orderby GetPath(gameObject17).Length
				select gameObject17).ToArray();
			GameObject gameObject3 = array.FirstOrDefault((GameObject gameObject17) => string.Equals(gameObject17.name, "OkayButton", StringComparison.OrdinalIgnoreCase));
			bool directStrategySingleButtonFallback = false;
			if (gameObject3 == null && array.Length == 1 && GetBool(request.ArgumentsJson, "allowSingleButtonAlertPopupDismissal", defaultValue: false))
			{
				gameObject3 = array[0];
				directStrategySingleButtonFallback = true;
			}
			string text2 = ((gameObject3 == null) ? null : (TryInvokePegUiClick(gameObject3) ?? TryInvokePegUiPressRelease(gameObject3) ?? TryInvokeCommonClickMethod(gameObject3)));
			return BridgeResponse.Success(new
			{
				visible = true,
				dismissed = (text2 != null),
				kind = "AlertPopup",
				target = Describe(gameObject3 ?? gameObject2, includeComponents: false),
				method = (text2 ?? ""),
				directStrategySingleButtonFallback = directStrategySingleButtonFallback,
				buttons = array.Select((GameObject button) => Describe(button, includeComponents: false)).ToArray(),
				error = ((text2 == null) ? "The verified AlertPopup OkayButton was not available." : "")
			});
		}
		GameObject gameObject4 = EnumerateObjects().FirstOrDefault((GameObject gameObject17) => IsVisiblePopupComponent(gameObject17, "TutorialPreviewController"));
		if (gameObject4 != null)
		{
			GameObject gameObject5 = (from item in gameObject4.GetComponentsInChildren<Transform>(includeInactive: true)
				where item != null && item.gameObject != null
				select item.gameObject).FirstOrDefault((GameObject item) => item.activeInHierarchy && string.Equals(item.name, "BlueButtonContainer", StringComparison.OrdinalIgnoreCase));
			string text3 = ((gameObject5 == null) ? null : (TryInvokePegUiPressRelease(gameObject5) ?? TryInvokePegUiClick(gameObject5) ?? TryInvokeCommonClickMethod(gameObject5)));
			if (text3 != null)
			{
				return BridgeResponse.Success(new
				{
					visible = true,
					dismissed = true,
					kind = "TutorialPreviewWidget",
					target = Describe(gameObject5, includeComponents: false),
					method = text3,
					error = ""
				});
			}
			return BridgeResponse.Success(new
			{
				visible = true,
				dismissed = false,
				kind = "TutorialPreviewWidget",
				target = Describe(gameObject4, includeComponents: false),
				method = "",
				error = "Tutorial preview confirmation button was not available."
			});
		}
		GameObject gameObject6 = EnumerateObjects().FirstOrDefault((GameObject gameObject17) => gameObject17.activeInHierarchy && string.Equals(gameObject17.name, "BaconTutorialPopup(Clone)", StringComparison.OrdinalIgnoreCase) && (from item in gameObject17.GetComponents<Component>()
			where item != null
			select item).Any((Component item) => ComponentTypeMatches(item, "TutorialNotification")));
		if (gameObject6 != null)
		{
			GameObject gameObject7 = (from item in gameObject6.GetComponentsInChildren<Transform>(includeInactive: true)
				where item != null && item.gameObject != null
				select item.gameObject).FirstOrDefault((GameObject item) => item.activeInHierarchy && string.Equals(item.name, "StartButton", StringComparison.OrdinalIgnoreCase));
			string text4 = ((gameObject7 == null) ? null : (TryInvokePegUiPressRelease(gameObject7) ?? TryInvokePegUiClick(gameObject7) ?? TryInvokeCommonClickMethod(gameObject7)));
			return BridgeResponse.Success(new
			{
				visible = true,
				dismissed = (text4 != null),
				kind = "BaconTutorialPopup",
				target = Describe(gameObject7 ?? gameObject6, includeComponents: false),
				method = (text4 ?? ""),
				error = ((text4 == null) ? "Battlegrounds tutorial continue button was not available." : "")
			});
		}
		GameObject gameObject8 = EnumerateObjects().FirstOrDefault((GameObject gameObject17) => gameObject17.activeInHierarchy && string.Equals(gameObject17.name, "IGM_TrialCards(Clone)", StringComparison.OrdinalIgnoreCase) && (from item in gameObject17.GetComponents<Component>()
			where item != null
			select item).Any((Component item) => ComponentTypeMatches(item, "TrialCardPeriodPopup")));
		if (gameObject8 != null)
		{
			GameObject gameObject9 = (from item in gameObject8.GetComponentsInChildren<Transform>(includeInactive: true)
				where item != null && item.gameObject != null
				select item.gameObject).FirstOrDefault((GameObject gameObject17) => gameObject17.activeInHierarchy && string.Equals(gameObject17.name, "Button_right", StringComparison.OrdinalIgnoreCase) && HasDescendantText(gameObject17, "GLOBAL_BUTTON_OK", "确定"));
			string text5 = ((gameObject9 == null) ? null : (TryInvokePegUiPressRelease(gameObject9) ?? TryInvokePegUiClick(gameObject9)));
			return BridgeResponse.Success(new
			{
				visible = true,
				dismissed = (text5 != null),
				kind = "TrialCardPeriodPopup",
				target = Describe(gameObject9 ?? gameObject8, includeComponents: false),
				method = (text5 ?? ""),
				error = ((text5 == null) ? "The verified trial-card GLOBAL_BUTTON_OK button was not available." : "")
			});
		}
		GameObject gameObject10 = EnumerateObjects().FirstOrDefault((GameObject gameObject17) => gameObject17.activeInHierarchy && string.Equals(gameObject17.name, "LuckyDrawEventDialog(Clone)", StringComparison.OrdinalIgnoreCase) && (from item in gameObject17.GetComponents<Component>()
			where item != null
			select item).Any((Component item) => ComponentTypeMatches(item, "LuckyDrawEventDialog")));
		if (gameObject10 != null)
		{
			Component component2 = (from item in gameObject10.GetComponents<Component>()
				where item != null
				select item).FirstOrDefault((Component item) => ComponentTypeMatches(item, "LuckyDrawEventDialog"));
			if (component2 != null && TryInvokeZeroArgMethod(component2, "Hide", out var methodName, out var error))
			{
				return BridgeResponse.Success(new
				{
					visible = true,
					dismissed = true,
					kind = "LuckyDrawEventDialog",
					target = Describe(gameObject10, includeComponents: false),
					method = methodName,
					error = (error ?? "")
				});
			}
			return BridgeResponse.Success(new
			{
				visible = true,
				dismissed = false,
				kind = "LuckyDrawEventDialog",
				target = Describe(gameObject10, includeComponents: false),
				method = "",
				error = ((component2 == null) ? "LuckyDrawEventDialog component not found." : "LuckyDrawEventDialog.Hide() failed.")
			});
		}
		GameObject gameObject11 = EnumerateObjects().FirstOrDefault((GameObject gameObject17) => IsVisiblePopupComponent(gameObject17, "RankedIntroPopup"));
		if (gameObject11 != null)
		{
			Component component3 = (from item in gameObject11.GetComponents<Component>()
				where item != null
				select item).FirstOrDefault((Component item) => ComponentTypeMatches(item, "RankedIntroPopup"));
			if (component3 != null && TryInvokeZeroArgMethod(component3, "Hide", out var methodName2, out var error2))
			{
				return BridgeResponse.Success(new
				{
					visible = true,
					dismissed = true,
					kind = "RankedIntroPopup",
					target = Describe(gameObject11, includeComponents: false),
					method = methodName2,
					error = (error2 ?? "")
				});
			}
			return BridgeResponse.Success(new
			{
				visible = true,
				dismissed = false,
				kind = "RankedIntroPopup",
				target = Describe(gameObject11, includeComponents: false),
				method = "",
				error = ((component3 == null) ? "RankedIntroPopup component not found." : "RankedIntroPopup.Hide() failed.")
			});
		}
		GameObject gameObject12 = EnumerateObjects().FirstOrDefault((GameObject gameObject17) => IsVisiblePopupComponent(gameObject17, "RankedBonusStarsPopup"));
		if (gameObject12 != null)
		{
			Component component4 = (from item in gameObject12.GetComponents<Component>()
				where item != null
				select item).FirstOrDefault((Component item) => ComponentTypeMatches(item, "RankedBonusStarsPopup"));
			if (component4 != null && TryInvokeZeroArgMethod(component4, "Hide", out var methodName3, out var error3))
			{
				return BridgeResponse.Success(new
				{
					visible = true,
					dismissed = true,
					kind = "RankedBonusStarsPopup",
					target = Describe(gameObject12, includeComponents: false),
					method = methodName3,
					error = (error3 ?? "")
				});
			}
			return BridgeResponse.Success(new
			{
				visible = true,
				dismissed = false,
				kind = "RankedBonusStarsPopup",
				target = Describe(gameObject12, includeComponents: false),
				method = "",
				error = ((component4 == null) ? "RankedBonusStarsPopup component not found." : "RankedBonusStarsPopup.Hide() failed.")
			});
		}
		GameObject gameObject13 = EnumerateObjects().FirstOrDefault((GameObject gameObject17) => IsVisiblePopupComponent(gameObject17, "Hearthstone.Progression.QuestNotificationPopup"));
		if (gameObject13 != null)
		{
			GameObject gameObject14 = (from item in gameObject13.GetComponentsInChildren<Transform>(includeInactive: true)
				where item != null && item.gameObject != null
				select item.gameObject).FirstOrDefault((GameObject gameObject17) => gameObject17.activeInHierarchy && (string.Equals(gameObject17.name, "OkayButton", StringComparison.OrdinalIgnoreCase) || HasDescendantText(gameObject17, "GLOBAL_BUTTON_OK", "确定")) && (from item in gameObject17.GetComponents<Component>()
				where item != null
				select item).Any((Component item) => ComponentTypeMatches(item, "UIBButton")));
			string text6 = ((gameObject14 == null) ? null : (TryInvokePegUiPressRelease(gameObject14) ?? TryInvokePegUiClick(gameObject14) ?? TryInvokeCommonClickMethod(gameObject14)));
			if (text6 != null)
			{
				return BridgeResponse.Success(new
				{
					visible = true,
					dismissed = true,
					kind = "QuestNotificationPopup",
					target = Describe(gameObject14, includeComponents: false),
					method = text6,
					error = ""
				});
			}
			Component component5 = (from item in gameObject13.GetComponents<Component>()
				where item != null
				select item).FirstOrDefault((Component item) => ComponentTypeMatches(item, "Hearthstone.Progression.QuestNotificationPopup"));
			if (component5 != null && TryInvokeZeroArgMethod(component5, "Hide", out var methodName4, out var error4))
			{
				return BridgeResponse.Success(new
				{
					visible = true,
					dismissed = true,
					kind = "QuestNotificationPopup",
					target = Describe(gameObject13, includeComponents: false),
					method = methodName4,
					error = (error4 ?? "")
				});
			}
			return BridgeResponse.Success(new
			{
				visible = true,
				dismissed = false,
				kind = "QuestNotificationPopup",
				target = Describe(gameObject13, includeComponents: false),
				method = "",
				error = ((component5 == null) ? "QuestNotificationPopup component not found." : "QuestNotificationPopup.Hide() failed.")
			});
		}
		GameObject gameObject15 = EnumerateObjects().FirstOrDefault((GameObject gameObject17) => IsVisiblePopupComponent(gameObject17, "CompletedQuestsUpdatedPopup"));
		if (gameObject15 != null)
		{
			GameObject gameObject16 = (from item in gameObject15.GetComponentsInChildren<Transform>(includeInactive: true)
				where item != null && item.gameObject != null
				select item.gameObject).FirstOrDefault((GameObject gameObject17) => gameObject17.activeInHierarchy && string.Equals(gameObject17.name, "OkayButton", StringComparison.OrdinalIgnoreCase) && (from item in gameObject17.GetComponents<Component>()
				where item != null
				select item).Any((Component item) => ComponentTypeMatches(item, "UIBButton")));
			string text7 = ((gameObject16 == null) ? null : (TryInvokePegUiPressRelease(gameObject16) ?? TryInvokePegUiClick(gameObject16) ?? TryInvokeCommonClickMethod(gameObject16)));
			return BridgeResponse.Success(new
			{
				visible = true,
				dismissed = (text7 != null),
				kind = "CompletedQuestsUpdatedPopup",
				target = Describe(gameObject16 ?? gameObject15, includeComponents: false),
				method = (text7 ?? ""),
				error = ((text7 == null) ? "The verified CompletedQuestsUpdatedPopup OkayButton was not available." : "")
			});
		}
		return BridgeResponse.Success(new
		{
			visible = false,
			dismissed = false,
			kind = "",
			method = "",
			error = ""
		});
	}

	private static bool HasDescendantText(GameObject root, params string[] expectedText)
	{
		if (root != null)
		{
			return (from item in root.GetComponentsInChildren<Transform>(includeInactive: true)
				where item != null && item.gameObject != null
				select item).Any((Transform item) => ContainsAny(GetObjectText(item.gameObject), expectedText));
		}
		return false;
	}

	private static bool IsVisiblePopupComponent(GameObject gameObject, string componentType)
	{
		if (gameObject == null || !gameObject.activeInHierarchy)
		{
			return false;
		}
		if (GetPath(gameObject).IndexOf("Popup Bone", StringComparison.OrdinalIgnoreCase) < 0 && !(from item in gameObject.GetComponents<Component>()
			where item != null
			select item).Any((Component item) => ComponentTypeMatches(item, "Hearthstone.UI.PopupRoot")))
		{
			return false;
		}
		return (from item in gameObject.GetComponents<Component>()
			where item != null
			select item).Any((Component item) => ComponentTypeMatches(item, componentType));
	}

	private static RewardTrackReadResult ReadRewardTrackClaimCandidates(bool includeEventTracks, bool includeApprenticeTracks, bool includePetTracks, int onlyTrackType = 0)
	{
		RewardTrackReadResult rewardTrackReadResult = new RewardTrackReadResult
		{
			LoggedIn = IsNetworkLoggedIn()
		};
		object rewardTrackManager = GetRewardTrackManager();
		if (rewardTrackManager == null)
		{
			rewardTrackReadResult.Supported = false;
			rewardTrackReadResult.Reason = "RewardTrackManager.Get() returned null.";
			return rewardTrackReadResult;
		}
		rewardTrackReadResult.Supported = true;
		rewardTrackReadResult.RewardTracksReady = ReadMemberAsBool(rewardTrackManager, "HasReceivedRewardTracksFromServer", defaultValue: false);
		HashSet<int> hashSet = new HashSet<int>();
		foreach (object item in EnumerateRewardTracks(rewardTrackManager))
		{
			if (item == null)
			{
				continue;
			}
			int hashCode = RuntimeHelpers.GetHashCode(item);
			if (!hashSet.Add(hashCode))
			{
				continue;
			}
			TryRefreshRewardTrack(item);
			object instance = InvokeNoArg(item, "get_TrackDataModel");
			int num = ReadIntMember(item, "get_RewardTrackId", ReadMemberAsInt(instance, "RewardTrackId", 0));
			if (num <= 0)
			{
				continue;
			}
			string trackName = ReadMemberAsString(instance, "Name") ?? "";
			int num2 = ReadIntMember(instance, "get_RewardTrackType", 0);
			string text = InvokeNoArg(instance, "get_RewardTrackType")?.ToString() ?? ReadMemberAsString(instance, "RewardTrackType") ?? "";
			if ((onlyTrackType > 0) ? (num2 != onlyTrackType) : (!ShouldIncludeRewardTrackType(num2, includeEventTracks, includeApprenticeTracks, includePetTracks)))
			{
				continue;
			}
			rewardTrackReadResult.TrackCount++;
			int num3 = ReadMemberAsInt(instance, "Level", 0);
			int levelSoftCap = Math.Max(0, ReadMemberAsInt(instance, "LevelSoftCap", 0));
			int levelHardCap = Math.Max(0, ReadMemberAsInt(instance, "LevelHardCap", 0));
			ReadRewardTrackMaximumExperience(num, ref levelHardCap);
			int num4 = ReadMemberAsInt(instance, "Unclaimed", 0);
			rewardTrackReadResult.DataModelUnclaimedCount += Math.Max(0, num4);
			rewardTrackReadResult.TrackSummaries.Add(new
			{
				trackId = num,
				name = trackName,
				type = text,
				typeValue = num2,
				currentLevel = num3,
				levelSoftCap = levelSoftCap,
				levelHardCap = levelHardCap,
				isComplete = (levelHardCap > 0 && num3 >= levelHardCap),
				expired = ReadMemberAsBool(instance, "Expired", defaultValue: false),
				dataModelUnclaimed = num4
			});
			foreach (RewardTrackClaimCandidate item2 in ReadRewardTrackCandidatesForTrack(item, num, trackName, text, num3, num4))
			{
				rewardTrackReadResult.Candidates.Add(item2);
			}
		}
		if (!rewardTrackReadResult.LoggedIn)
		{
			rewardTrackReadResult.Reason = "Network.IsLoggedIn() returned false.";
		}
		else if (rewardTrackReadResult.TrackCount == 0)
		{
			rewardTrackReadResult.Reason = "No reward tracks were available yet.";
		}
		return rewardTrackReadResult;
	}

	private static IEnumerable<RewardTrackClaimCandidate> ReadRewardTrackCandidatesForTrack(object track, int trackId, string trackName, string trackType, int currentLevel, int dataModelUnclaimed)
	{
		if (!(InvokeStaticIntArg("GameUtils", "GetRewardTrackLevelsForRewardTrack", trackId) is IEnumerable enumerable))
		{
			yield break;
		}
		foreach (object levelRecord in enumerable)
		{
			if (levelRecord == null)
			{
				continue;
			}
			int level = ReadIntMember(levelRecord, "get_Level", 0);
			if (level <= 0 || level > currentLevel)
			{
				continue;
			}
			int[] array = new int[3] { 1, 2, 3 };
			foreach (int num in array)
			{
				object rewardListRecordForPaidType = GetRewardListRecordForPaidType(levelRecord, num);
				if (rewardListRecordForPaidType != null)
				{
					int num2 = CountEnumerable(InvokeNoArg(rewardListRecordForPaidType, "get_RewardItems"));
					bool flag = ReadBoolFromGetter(rewardListRecordForPaidType, "get_Locked");
					if (!flag && num2 > 0)
					{
						bool flag2 = TryInvokeEnumArgBool(track, "HasOwnedRewardTrackPaidType", num, num == 1);
						int statusValue = ReadRewardTrackStatusValue(track, level, num, out var statusName);
						bool flag3 = IsRewardTrackStatusClaimed(statusValue);
						bool chooseOne = ReadBoolFromGetter(rewardListRecordForPaidType, "get_ChooseOne");
						int firstRewardItemAssetId = ReadFirstRewardItemAssetId(rewardListRecordForPaidType);
						yield return new RewardTrackClaimCandidate
						{
							Track = track,
							TrackId = trackId,
							TrackName = trackName,
							TrackType = trackType,
							CurrentLevel = currentLevel,
							DataModelUnclaimed = dataModelUnclaimed,
							Level = level,
							PaidType = num,
							PaidTypeName = GetRewardTrackPaidTypeName(num),
							RewardListId = ReadIntMember(rewardListRecordForPaidType, "get_ID", 0),
							RewardItemCount = num2,
							FirstRewardItemAssetId = firstRewardItemAssetId,
							ChooseOne = chooseOne,
							Random = ReadBoolFromGetter(rewardListRecordForPaidType, "get_Random"),
							Locked = flag,
							Owned = flag2,
							StatusValue = statusValue,
							Status = statusName,
							IsClaimable = (flag2 && !flag3)
						};
					}
				}
			}
		}
	}

	private static bool IsUserActivityCommand(string command)
	{
		switch ((command ?? "").Trim().ToLowerInvariant())
		{
		case "cancelmatchmaking":
		case "continuejourney":
		case "droponhovertarget":
		case "arenastartredraft":
		case "claimachievements":
		case "claimeventrewards":
		case "openconfirmedpack":
		case "claimdarkmoonrewards":
		case "confirmtrinketchoice":
		case "arenapurchasetickets":
		case "selectfriendlychoice":
		case "dismissnewcomerpopup":
		case "anniversaryrewardcleanup":
		case "arenarecoverdraftchoices":
		case "returnnewcomertomainmenu":
		case "dismissrewardscrollpopup":
		case "claimrewardtrackrewards":
		case "skipcompletedapprentice":
		case "restorenewcomerdeckedit":
		case "dismissnewcomertutorial":
		case "constructedswitchformat":
		case "completeconstructeddeck":
		case "sellbattlegroundsminion":
		case "newcomerprerequisiteaction":
		case "restorenewcomercraftedcard":
		case "arenaswitchmode":
		case "claimloanerdeck":
		case "networkresponse":
		case "claimnewcomertavernguiderewards":
		case "playbattlegroundscardwithtarget":
		case "confirmfriendlychoice":
		case "refreshnewcomerquests":
		case "constructedselectdeck":
		case "clickobject":
		case "rerollquest":
		case "buybattlegroundsminion":
		case "dismissnavigationpopup":
		case "dismissingamemessagemodal":
		case "exitbattlegroundstutorial":
		case "arenaclickplay":
		case "arenadraftpick":
		case "arenaredraftremove":
		case "arenaredraftfinish":
		case "constructedendturn":
		case "constructedconcede":
		case "selectmulligancard":
		case "selectmulliganhero":
		case "dismissstartscreen":
		case "arenaadvancerewards":
		case "confirmmulliganhero":
		case "deletestudiodeck":
		case "importstudiodeck":
		case "claimnewcomershamanloanerdeck":
		case "returnaccountdetailstomainmenu":
		case "arenaopen":
		case "constructedopenformatpicker":
		case "invokemethod":
			return true;
		default:
			return false;
		}
	}

	private static void MarkAutomatedUserActivity()
	{
		try
		{
			object obj = (FindLoadedType("InactivePlayerKicker")?.GetMethod("Get", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null))?.Invoke(null, null);
			FieldInfo fieldInfo = ((obj == null) ? null : GetCachedInstanceField(obj.GetType(), "m_activityDetected"));
			if (fieldInfo?.FieldType == typeof(bool))
			{
				fieldInfo.SetValue(obj, true);
			}
		}
		catch
		{
		}
	}

	private static object ToRewardTrackPayload(RewardTrackReadResult result, int maxRewards)
	{
		object[] rewards = (from item in result.Candidates
			where item.IsClaimable
			orderby item.TrackId, item.Level, item.PaidType
			select item).Take(Math.Max(1, maxRewards)).Select(DescribeRewardTrackCandidate).ToArray();
		return new
		{
			supported = result.Supported,
			loggedIn = result.LoggedIn,
			rewardTracksReady = result.RewardTracksReady,
			reason = (result.Reason ?? ""),
			trackCount = result.TrackCount,
			dataModelUnclaimedCount = result.DataModelUnclaimedCount,
			claimableCount = Enumerable.Count(result.Candidates, (RewardTrackClaimCandidate item) => item.IsClaimable && !item.ChooseOne),
			chooseOneClaimableCount = Enumerable.Count(result.Candidates, (RewardTrackClaimCandidate item) => item.IsClaimable && item.ChooseOne),
			rewards = rewards,
			tracks = result.TrackSummaries.ToArray()
		};
	}

	private static object DescribeRewardTrackCandidate(RewardTrackClaimCandidate candidate)
	{
		return new
		{
			trackId = candidate.TrackId,
			trackName = candidate.TrackName,
			trackType = candidate.TrackType,
			currentLevel = candidate.CurrentLevel,
			dataModelUnclaimed = candidate.DataModelUnclaimed,
			level = candidate.Level,
			paidType = candidate.PaidType,
			paidTypeName = candidate.PaidTypeName,
			rewardListId = candidate.RewardListId,
			rewardItemCount = candidate.RewardItemCount,
			firstRewardItemAssetId = candidate.FirstRewardItemAssetId,
			chooseOne = candidate.ChooseOne,
			random = candidate.Random,
			owned = candidate.Owned,
			status = candidate.Status,
			statusValue = candidate.StatusValue
		};
	}

	private static object GetRewardTrackManager()
	{
		return InvokeStaticNoArg("Hearthstone.Progression.RewardTrackManager", "Get");
	}

	private static bool IsAnyTransitionActive()
	{
		object obj = InvokeStaticNoArg("GameUtils", "IsAnyTransitionActive");
		return obj is bool flag && flag;
	}

	private static bool IsNetworkLoggedIn()
	{
		object obj = InvokeStaticNoArg("Network", "IsLoggedIn");
		bool flag = default;
		int num;
		if (obj is bool)
		{
			flag = (bool)obj;
			num = 1;
		}
		else
		{
			num = 0;
		}
		return (byte)((uint)num & (flag ? 1u : 0u)) != 0;
	}

	private static IEnumerable<object> EnumerateRewardTracks(object manager)
	{
		if (manager.GetType().GetField("m_rewardTrackEntries", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(manager) is IDictionary dictionary)
		{
			foreach (DictionaryEntry item in dictionary)
			{
				if (item.Value != null)
				{
					yield return item.Value;
				}
			}
		}
		object obj = InvokeNoArg(manager, "GetCurrentEventRewardTrack");
		if (obj != null)
		{
			yield return obj;
		}
	}

	private static void TryRefreshRewardTrack(object track)
	{
		try
		{
			InvokeNoArg(track, "UpdateRewardsAndBonuses");
		}
		catch
		{
		}
	}

	private static object GetRewardListRecordForPaidType(object levelRecord, int paidType)
	{
		return paidType switch
		{
			1 => InvokeNoArg(levelRecord, "get_FreeRewardListRecord"), 
			2 => InvokeNoArg(levelRecord, "get_PaidRewardListRecord"), 
			3 => InvokeNoArg(levelRecord, "get_PaidPremiumRewardListRecord"), 
			_ => null, 
		};
	}

	private static string GetRewardTrackPaidTypeName(int paidType)
	{
		return paidType switch
		{
			1 => "RTPT_FREE", 
			2 => "RTPT_PAID", 
			3 => "RTPT_PAID_PREMIUM", 
			_ => paidType.ToString(CultureInfo.InvariantCulture), 
		};
	}

	private static bool ShouldIncludeRewardTrackType(int trackType, bool includeEventTracks, bool includeApprenticeTracks, bool includePetTracks)
	{
		return trackType switch
		{
			1 => true, 
			2 => true, 
			7 => includeEventTracks, 
			8 => includeApprenticeTracks, 
			9 => includePetTracks, 
			_ => false, 
		};
	}

	private static int ReadRewardTrackStatusValue(object track, int level, int paidType, out string statusName)
	{
		try
		{
			object obj = InvokeIntEnumArg(track, "GetRewardStatus", level, paidType);
			statusName = obj?.ToString() ?? "UNKNOWN";
			return (obj != null) ? Convert.ToInt32(obj, CultureInfo.InvariantCulture) : 0;
		}
		catch
		{
			statusName = "UNKNOWN";
			return 0;
		}
	}

	private static bool IsRewardTrackStatusClaimed(int statusValue)
	{
		if (statusValue != 1)
		{
			return statusValue == 2;
		}
		return true;
	}

	private static bool TryClaimRewardTrackReward(RewardTrackClaimCandidate candidate, int chooseOneRewardItemId, out string methodName, out string error)
	{
		methodName = "";
		error = "";
		try
		{
			MethodInfo methodInfo = candidate.Track.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
			{
				if (!string.Equals(item.Name, "ClaimReward", StringComparison.Ordinal))
				{
					return false;
				}
				ParameterInfo[] parameters3 = item.GetParameters();
				return parameters3.Length == 4 && CanPassInt(parameters3[0].ParameterType) && CanPassInt(parameters3[1].ParameterType) && CanPassInt(parameters3[2].ParameterType) && CanPassInt(parameters3[3].ParameterType);
			});
			if (methodInfo == null)
			{
				error = "RewardTrack.ClaimReward(int,int,RewardTrackPaidType,int) was not found.";
				return false;
			}
			ParameterInfo[] parameters = methodInfo.GetParameters();
			object[] parameters2 = new object[4]
			{
				ConvertIntArgument(candidate.TrackId, parameters[0].ParameterType),
				ConvertIntArgument(candidate.Level, parameters[1].ParameterType),
				ConvertIntArgument(candidate.PaidType, parameters[2].ParameterType),
				ConvertIntArgument(chooseOneRewardItemId, parameters[3].ParameterType)
			};
			methodName = $"{candidate.Track.GetType().FullName}.{methodInfo.Name}({candidate.TrackId},{candidate.Level},{candidate.PaidTypeName},{chooseOneRewardItemId})";
			object obj = methodInfo.Invoke(candidate.Track, parameters2);
			bool flag = default;
			int num;
			if (obj is bool)
			{
				flag = (bool)obj;
				num = 1;
			}
			else
			{
				num = 0;
			}
			return (byte)((uint)num & (flag ? 1u : 0u)) != 0;
		}
		catch (TargetInvocationException ex)
		{
			error = ex.InnerException?.Message ?? ex.Message;
			return false;
		}
		catch (Exception ex2)
		{
			error = ex2.Message;
			return false;
		}
	}

	private static int CountEnumerable(object value)
	{
		if (value == null)
		{
			return 0;
		}
		int num = ReadMemberAsInt(value, "Count", -1);
		if (num >= 0)
		{
			return num;
		}
		if (value is IEnumerable enumerable)
		{
			int num2 = 0;
			{
				foreach (object item in enumerable)
				{
					_ = item;
					num2++;
				}
				return num2;
			}
		}
		return 0;
	}

	private static int ReadFirstRewardItemAssetId(object rewardList)
	{
		if (!(InvokeNoArg(rewardList, "get_RewardItems") is IEnumerable enumerable))
		{
			return 0;
		}
		int num = 0;
		foreach (object item in enumerable)
		{
			if (item == null)
			{
				continue;
			}
			int num2 = ReadIntMember(item, "get_ID", ReadMemberAsInt(item, "ID", 0));
			if (num2 > 0)
			{
				if (num <= 0)
				{
					num = num2;
				}
				if (!IsRewardItemAlreadyOwned(item))
				{
					return num2;
				}
			}
		}
		return num;
	}

	private static bool IsRewardItemAlreadyOwned(object rewardItemRecord)
	{
		try
		{
			object obj = (FindLoadedType("RewardUtils")?.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
			{
				if (!string.Equals(item.Name, "DoesPlayerAlreadyOwnRewardItem", StringComparison.Ordinal))
				{
					return false;
				}
				ParameterInfo[] parameters = item.GetParameters();
				return parameters.Length == 1 && parameters[0].ParameterType.IsInstanceOfType(rewardItemRecord);
			}))?.Invoke(null, new object[1] { rewardItemRecord });
			bool flag = default;
			int num;
			if (obj is bool)
			{
				flag = (bool)obj;
				num = 1;
			}
			else
			{
				num = 0;
			}
			return (byte)((uint)num & (flag ? 1u : 0u)) != 0;
		}
		catch
		{
			return false;
		}
	}

	private static bool ReadBoolFromGetter(object instance, string getterName)
	{
		object obj = InvokeNoArg(instance, getterName);
		bool flag = default;
		int num;
		if (obj is bool)
		{
			flag = (bool)obj;
			num = 1;
		}
		else
		{
			num = 0;
		}
		return (byte)((uint)num & (flag ? 1u : 0u)) != 0;
	}

	private BridgeResponse ClickObject(BridgeRequest request)
	{
		GameObject gameObject = ResolveObject(Selector.From(ExtractObject(request.ArgumentsJson, "selector")));
		if (gameObject == null)
		{
			return BridgeResponse.Failure("Object not found.");
		}
		Button button = gameObject.GetComponent<Button>() ?? gameObject.GetComponentInChildren<Button>(includeInactive: true);
		if (button != null)
		{
			button.onClick.Invoke();
			return BridgeResponse.Success(new
			{
				clicked = Describe(gameObject, includeComponents: true),
				method = "UnityEngine.UI.Button.onClick"
			});
		}
		string text = TryInvokePegUiClick(gameObject) ?? TryInvokeCommonClickMethod(gameObject);
		if (text != null)
		{
			return BridgeResponse.Success(new
			{
				clicked = Describe(gameObject, includeComponents: true),
				method = text
			});
		}
		SendCommonClickMessages(gameObject);
		return BridgeResponse.Success(new
		{
			clicked = Describe(gameObject, includeComponents: true),
			method = "SendMessage click sequence"
		});
	}

	private BridgeResponse ProjectObject(BridgeRequest request)
	{
		GameObject gameObject = ResolveObject(Selector.From(ExtractObject(request.ArgumentsJson, "selector")));
		if (gameObject == null)
		{
			return BridgeResponse.Failure("Object not found.");
		}
		Camera[] array = Camera.allCameras.Where((Camera camera) => camera != null && camera.isActiveAndEnabled).ToArray();
		if (array.Length == 0 && Camera.main != null)
		{
			array = new Camera[1] { Camera.main };
		}
		if (array.Length == 0)
		{
			return BridgeResponse.Failure("No active camera found.");
		}
		Vector3 position = gameObject.transform.position;
		var source = array.Select((Camera camera) =>
		{
			Vector3 screen = camera.WorldToScreenPoint(position);
			float num = ((Screen.width <= 0) ? 0f : (screen.x / (float)Screen.width));
			float num2 = ((Screen.height <= 0) ? 0f : (1f - screen.y / (float)Screen.height));
			bool inView = screen.z > 0f && num >= 0f && num <= 1f && num2 >= 0f && num2 <= 1f;
			return new
			{
				camera = camera,
				screen = screen,
				normalizedX = num,
				normalizedY = num2,
				inView = inView
			};
		}).ToArray();
		var anon = source.FirstOrDefault(item => item.inView && item.camera == Camera.main) ?? source.FirstOrDefault(item => item.inView) ?? source.First();
		return BridgeResponse.Success(new
		{
			target = Describe(gameObject, includeComponents: false),
			camera = anon.camera.name,
			screenWidth = Screen.width,
			screenHeight = Screen.height,
			screen = new
			{
				anon.screen.x,
				anon.screen.y,
				anon.screen.z
			},
			normalized = new
			{
				x = anon.normalizedX,
				y = anon.normalizedY
			},
			inView = anon.inView,
			candidates = source.Select(item => new
			{
				camera = item.camera.name,
				screen = new
				{
					item.screen.x,
					item.screen.y,
					item.screen.z
				},
				normalized = new
				{
					x = item.normalizedX,
					y = item.normalizedY
				},
				inView = item.inView
			}).ToArray()
		});
	}

	private BridgeResponse ConstructedOpenFormatPicker()
	{
		try
		{
			object deckPickerTrayDisplay = GetDeckPickerTrayDisplay();
			if (deckPickerTrayDisplay == null)
			{
				return BridgeResponse.Failure("DeckPickerTrayDisplay is not available.");
			}
			if (!TryInvokeBool(deckPickerTrayDisplay, "CanSwitchFormats"))
			{
				return BridgeResponse.Failure("DeckPickerTrayDisplay.CanSwitchFormats() returned false.");
			}
			InvokeNoArg(deckPickerTrayDisplay, "SwitchFormatButtonPress");
			return BridgeResponse.Success(new
			{
				opened = true,
				state = DescribeConstructedFormatState(deckPickerTrayDisplay),
				method = "DeckPickerTrayDisplay.SwitchFormatButtonPress"
			});
		}
		catch (Exception ex)
		{
			return BridgeResponse.Failure(FlattenInvocationException(ex));
		}
	}

	private BridgeResponse ConstructedSwitchFormat(BridgeRequest request)
	{
		try
		{
			object deckPickerTrayDisplay = GetDeckPickerTrayDisplay();
			if (deckPickerTrayDisplay == null)
			{
				return BridgeResponse.Failure("DeckPickerTrayDisplay is not available.");
			}
			string text = GetString(request.ArgumentsJson, "format");
			int num = GetInt(request.ArgumentsJson, "visualsFormatType", ToConstructedVisualsFormatType(text));
			if (!IsSupportedConstructedVisualsFormatType(num))
			{
				return BridgeResponse.Failure("Unsupported constructed format: " + text);
			}
			if (!TryInvokeBool(deckPickerTrayDisplay, "CanSwitchFormats"))
			{
				return BridgeResponse.Failure("DeckPickerTrayDisplay.CanSwitchFormats() returned false.");
			}
			object before = DescribeConstructedFormatState(deckPickerTrayDisplay);
			if (!TryInvokeVisualsFormatTypeArg(deckPickerTrayDisplay, "SwitchFormatTypeAndRankedPlayMode", num, out var methodNameWithSignature, out var error))
			{
				return BridgeResponse.Failure(error);
			}
			return BridgeResponse.Success(new
			{
				switched = true,
				requestedFormat = text,
				requestedVisualsFormatType = num,
				before = before,
				after = DescribeConstructedFormatState(deckPickerTrayDisplay),
				method = methodNameWithSignature
			});
		}
		catch (Exception ex)
		{
			return BridgeResponse.Failure(FlattenInvocationException(ex));
		}
	}

	private BridgeResponse ConstructedDecks(BridgeRequest request)
	{
		try
		{
			ConstructedDeckScanResult constructedDeckScanResult = ScanConstructedDeckPages("", null, stopAtMatch: false, restoreOriginalPage: true);
			object[] array = constructedDeckScanResult.Decks.Select(ToConstructedDeckPayload).ToArray();
			return BridgeResponse.Success(new
			{
				count = array.Length,
				decks = array,
				state = DescribeConstructedFormatState(GetDeckPickerTrayDisplay()),
				pagination = ToConstructedDeckPaginationPayload(constructedDeckScanResult)
			});
		}
		catch (Exception ex)
		{
			return BridgeResponse.Failure(FlattenInvocationException(ex));
		}
	}

	private BridgeResponse ConstructedDeckCatalog()
	{
		try
		{
			if (IsActiveGameInProgress())
			{
				return BridgeResponse.Failure("Deck catalog validation is deferred until after gameplay.");
			}
			OwnedConstructedDeckCandidate[] array = ReadOwnedConstructedDeckCatalog().ToArray();
			OwnedConstructedDeckCandidate[] array2 = array;
			foreach (OwnedConstructedDeckCandidate ownedConstructedDeckCandidate in array2)
			{
				if (_deckCompletions.TryGetValue(ownedConstructedDeckCandidate.Id, out var value) && (!value.CallbackFinished || !string.IsNullOrEmpty(value.Error)))
				{
					ownedConstructedDeckCandidate.Availability.IsPlayable = false;
					ownedConstructedDeckCandidate.Availability.CanAutoComplete = false;
					ownedConstructedDeckCandidate.Availability.Reason = (string.IsNullOrEmpty(value.Error) ? "等待游戏完成自动补全" : value.Error);
				}
			}
			if (array.Length != 0)
			{
				return BridgeResponse.Success(new
				{
					count = array.Length,
					decks = array.Select((OwnedConstructedDeckCandidate deck) => new
					{
						deckId = deck.Id,
						name = deck.Name,
						normalizedName = deck.Name,
						pageIndex = -1,
						formatType = deck.FormatType,
						formatSource = deck.FormatSource,
						isStandard = deck.IsStandard,
						isWild = deck.IsWild,
						isPlayable = deck.Availability.IsPlayable,
						cardCount = deck.Availability.CardCount,
						minimumCardCount = deck.Availability.MinimumCardCount,
						maximumCardCount = deck.Availability.MaximumCardCount,
						usableCardCount = deck.Availability.UsableCardCount,
						canAutoComplete = deck.Availability.CanAutoComplete,
						unavailableReason = deck.Availability.Reason
					}).ToArray(),
					pageCount = 0,
					method = "CollectionManager.GetDecks()+GetBaseDeck(long)"
				});
			}
			object deckPickerTrayDisplay = GetDeckPickerTrayDisplay();
			if (deckPickerTrayDisplay == null)
			{
				return BridgeResponse.Failure("Owned constructed decks are not ready and DeckPickerTrayDisplay is not available.");
			}
			if (!(ReadMember(deckPickerTrayDisplay, "m_customPages") is IEnumerable enumerable))
			{
				return BridgeResponse.Failure("DeckPickerTrayDisplay.m_customPages is not ready.");
			}
			List<object> list = new List<object>();
			HashSet<string> hashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			int num = -1;
			foreach (object item in enumerable)
			{
				num++;
				if (item == null || !(ReadMember(item, "m_collectionDecks") is IEnumerable enumerable2))
				{
					continue;
				}
				foreach (object item2 in enumerable2)
				{
					string text = NormalizeConstructedDeckName(ReadMember(item2, "Name")?.ToString() ?? InvokeNoArg(item2, "get_Name")?.ToString() ?? "");
					string text2 = ReadMember(item2, "FormatType")?.ToString() ?? InvokeNoArg(item2, "get_FormatType")?.ToString() ?? "";
					bool flag = text2.IndexOf("STANDARD", StringComparison.OrdinalIgnoreCase) >= 0 || string.Equals(text2, "2", StringComparison.Ordinal);
					bool flag2 = text2.IndexOf("WILD", StringComparison.OrdinalIgnoreCase) >= 0 || string.Equals(text2, "1", StringComparison.Ordinal);
					string formatSource = "FormatType";
					if (!flag && !flag2 && InvokeNoArg(item2, "get_IsStandardDeck") is bool flag3)
					{
						flag = flag3;
						flag2 = !flag3;
						formatSource = "IsStandardDeck";
					}
					if (!string.IsNullOrWhiteSpace(text) && hashSet.Add(text + "\u001f" + text2))
					{
						ConstructedDeckAvailability constructedDeckAvailability = ReadConstructedDeckAvailability(item2);
						list.Add(new
						{
							name = text,
							normalizedName = text,
							pageIndex = num,
							formatType = text2,
							formatSource = formatSource,
							isStandard = flag,
							isWild = flag2,
							isPlayable = constructedDeckAvailability.IsPlayable,
							cardCount = constructedDeckAvailability.CardCount,
							minimumCardCount = constructedDeckAvailability.MinimumCardCount,
							maximumCardCount = constructedDeckAvailability.MaximumCardCount,
							unavailableReason = constructedDeckAvailability.Reason
						});
					}
				}
			}
			return BridgeResponse.Success(new
			{
				count = list.Count,
				decks = list.ToArray(),
				pageCount = num + 1,
				method = "DeckPickerTrayDisplay.m_customPages[].m_collectionDecks[]"
			});
		}
		catch (Exception ex)
		{
			return BridgeResponse.Failure(FlattenInvocationException(ex));
		}
	}

	private static IEnumerable<OwnedConstructedDeckCandidate> ReadOwnedConstructedDeckCatalog()
	{
		object manager = InvokeStaticNoArg("CollectionManager", "Get");
		if (manager == null || !(InvokeNoArg(manager, "GetDecks") is IEnumerable enumerable))
		{
			yield break;
		}
		HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (object item2 in enumerable)
		{
			object obj = ((item2 is DictionaryEntry dictionaryEntry) ? dictionaryEntry.Value : ReadMember(item2, "Value"));
			if (obj == null)
			{
				continue;
			}
			object obj2 = InvokeNoArg(obj, "get_IsConstructedDeck");
			if (!(obj2 is bool) || !(bool)obj2)
			{
				continue;
			}
			long num = ReadMemberAsLong(obj, "ID", 0L);
			object instance = ((num > 0) ? InvokeInt64Arg(manager, "GetBaseDeck", num) : null) ?? obj;
			string text = NormalizeConstructedDeckName(InvokeNoArg(instance, "get_Name")?.ToString() ?? ReadMember(instance, "Name")?.ToString() ?? InvokeNoArg(obj, "get_Name")?.ToString() ?? "");
			if (!string.IsNullOrWhiteSpace(text))
			{
				string text2 = ReadMember(instance, "FormatType")?.ToString() ?? InvokeNoArg(instance, "get_FormatType")?.ToString() ?? ReadMember(obj, "FormatType")?.ToString() ?? InvokeNoArg(obj, "get_FormatType")?.ToString() ?? "";
				bool flag = text2.IndexOf("STANDARD", StringComparison.OrdinalIgnoreCase) >= 0 || string.Equals(text2, "2", StringComparison.Ordinal);
				bool flag2 = text2.IndexOf("WILD", StringComparison.OrdinalIgnoreCase) >= 0 || string.Equals(text2, "1", StringComparison.Ordinal);
				string formatSource = "FormatType";
				if (!flag && !flag2 && (InvokeNoArg(instance, "get_IsStandardDeck") ?? InvokeNoArg(obj, "get_IsStandardDeck")) is bool flag3)
				{
					flag = flag3;
					flag2 = !flag3;
					formatSource = "IsStandardDeck";
				}
				string text3 = text;
				string text4;
				if (flag)
				{
					text4 = "standard";
				}
				else
				{
					text4 = (flag2 ? "wild" : text2);
				}
				string item = text3 + "\u001f" + text4;
				if (seen.Add(item))
				{
					yield return new OwnedConstructedDeckCandidate
					{
						Id = num,
						Deck = obj,
						OriginalFormat = InvokeNoArg(instance, "get_FormatType"),
						Name = text,
						FormatType = text2,
						FormatSource = formatSource,
						IsStandard = flag,
						IsWild = flag2,
						Availability = ReadConstructedDeckAvailability(obj, InvokeNoArg(instance, "get_FormatType"))
					};
				}
			}
		}
	}

	private BridgeResponse ConstructedSelectDeck(BridgeRequest request)
	{
		try
		{
			string requestedName = NormalizeConstructedDeckName(GetString(request.ArgumentsJson, "deckName"));
			int? nullableInt = GetNullableInt(request.ArgumentsJson, "deckIndex");
			int? requestedIndex = ((nullableInt.HasValue && nullableInt.Value >= 0) ? nullableInt : ((int?)null));
			ConstructedDeckScanResult constructedDeckScanResult = ScanConstructedDeckPages(requestedName, requestedIndex, stopAtMatch: true, restoreOriginalPage: false);
			ConstructedDeckCandidate target = constructedDeckScanResult.Target;
			if (target == null)
			{
				return BridgeResponse.Failure("Requested constructed deck was not found after scanning every available page.", new
				{
					requestedName = requestedName,
					requestedIndex = requestedIndex,
					count = constructedDeckScanResult.Decks.Count,
					decks = constructedDeckScanResult.Decks.Select(ToConstructedDeckPayload).ToArray(),
					pagination = ToConstructedDeckPaginationPayload(constructedDeckScanResult)
				});
			}
			string text = TrySelectConstructedDeckInternally(target) ?? TryInvokePegUiPressRelease(target.GameObject) ?? TryInvokePegUiClick(target.GameObject) ?? TryInvokeCommonClickMethod(target.GameObject);
			if (string.IsNullOrWhiteSpace(text))
			{
				SendCommonClickMessages(target.GameObject);
				text = "SendMessage click sequence";
			}
			object[] array = ReadConstructedDeckCandidates(target.PageIndex, target.PageOrdinal).Select(ToConstructedDeckPayload).ToArray();
			object obj = array.FirstOrDefault((object deck) => ReadMemberAsInt(deck, "instanceId", 0) == target.InstanceId);
			return BridgeResponse.Success(new
			{
				selected = (obj != null && ReadMemberAsBool(obj, "selected", defaultValue: false)),
				requestedName = requestedName,
				requestedIndex = requestedIndex,
				deck = ToConstructedDeckPayload(target),
				method = text,
				decks = array,
				pagination = ToConstructedDeckPaginationPayload(constructedDeckScanResult)
			});
		}
		catch (Exception ex)
		{
			return BridgeResponse.Failure(FlattenInvocationException(ex));
		}
	}

	private BridgeResponse ConstructedEndTurn()
	{
		try
		{
			object gameState = GetGameState();
			if (gameState == null)
			{
				return BridgeResponse.Failure("GameState.Get() returned null.");
			}
			if (!(InvokeNoArg(InvokeNoArg(gameState, "GetOptionsPacket"), "get_List") is IEnumerable optionList))
			{
				return BridgeResponse.Failure("GameState.GetOptionsPacket().List was not available.");
			}
			if (TryFindEndTurnOption(optionList, out var selectedIndex, out var selectedType, out var selectedTypeName, out var candidates))
			{
				if (!InvokeIntArg(gameState, "SetSelectedOption", selectedIndex))
				{
					return BridgeResponse.Failure("GameState.SetSelectedOption(int) not found.");
				}
				SendOptionWithProcessUserUi(gameState, 0, 0, holdSource: false, "constructedEndTurn");
				TryNotifyEndTurnButtonRequested();
				return BridgeResponse.Success(new
				{
					accepted = true,
					selectedIndex = selectedIndex,
					selectedType = selectedType,
					selectedTypeName = selectedTypeName,
					method = "GameState.SetSelectedOption(int)+SendOption()",
					candidates = candidates
				});
			}
			return BridgeResponse.Failure("No END_TURN option was available.");
		}
		catch (Exception ex)
		{
			return BridgeResponse.Failure(FlattenInvocationException(ex));
		}
	}

	private BridgeResponse ConstructedTargetedAction(BridgeRequest request)
	{
		int num = GetInt(request.ArgumentsJson, "sourceEntityId", 0);
		int num2 = GetInt(request.ArgumentsJson, "targetEntityId", 0);
		string a = GetString(request.ArgumentsJson, "semanticAction") ?? "";
		if (num <= 0)
		{
			return BridgeResponse.Failure("Source entityId is required.");
		}
		if (num2 <= 0)
		{
			return BridgeResponse.Failure("Target entityId is required.");
		}
		return SubmitOptionTarget(num2, num, null, "No constructed option accepted target entity", null, string.Equals(a, "Attack", StringComparison.OrdinalIgnoreCase));
	}

	private BridgeResponse ConstructedOptionAction(BridgeRequest request)
	{
		int num = GetInt(request.ArgumentsJson, "sourceEntityId", 0);
		int num2 = GetInt(request.ArgumentsJson, "optionIndex", -1);
		int num3 = GetInt(request.ArgumentsJson, "targetEntityId", 0);
		List<int> list = GetIntArray(request.ArgumentsJson, "targetEntityIds") ?? new List<int>();
		int subOptionIndex = GetInt(request.ArgumentsJson, "subOptionIndex", -1);
		int requestedSubOptionEntityId = GetInt(request.ArgumentsJson, "subOptionEntityId", 0);
		string requestedSubOptionCardId = GetString(request.ArgumentsJson, "subOptionCardId") ?? "";
		int requestedSubOptionPosition = GetInt(request.ArgumentsJson, "subOptionPosition", 0);
		int num4 = GetInt(request.ArgumentsJson, "boardPosition", 0);
		string a = GetString(request.ArgumentsJson, "semanticAction") ?? "";
		if (num <= 0 || num2 < 0)
		{
			return BridgeResponse.Failure("Source entityId and optionIndex are required.");
		}
		object gameState = GetGameState();
		if (!(InvokeNoArg(InvokeNoArg(gameState, "GetOptionsPacket"), "get_List") is IEnumerable enumerable))
		{
			return BridgeResponse.Failure("GameState.GetOptionsPacket().List was not available.");
		}
		int num5 = 0;
		foreach (object item in enumerable)
		{
			if (num5++ != num2)
			{
				continue;
			}
			object obj = InvokeNoArg(item, "get_Main");
			int num6 = ReadIntMember(obj, "get_ID", -1);
			if (num6 != num)
			{
				return BridgeResponse.Failure($"Option {num2} belongs to entity {num6}, not {num}.");
			}
			object instance = obj;
			int subOptionEntityId = 0;
			string subOptionCardId = "";
			int subOptionPosition = 0;
			if (subOptionIndex >= 0 || requestedSubOptionEntityId > 0 || !string.IsNullOrWhiteSpace(requestedSubOptionCardId))
			{
				if (!(InvokeNoArg(item, "get_Subs") is IEnumerable enumerable2))
				{
					return BridgeResponse.Failure($"Option {num2} has no sub-options.");
				}
				List<ConstructedSubOptionCandidate> list2 = new List<ConstructedSubOptionCandidate>();
				int num7 = 0;
				foreach (object item2 in enumerable2)
				{
					int index = num7++;
					if (item2 != null)
					{
						int num8 = ReadIntMember(item2, "get_ID", 0);
						object obj2 = ResolveOptionMainEntity(gameState, item2, num8);
						list2.Add(new ConstructedSubOptionCandidate
						{
							Index = index,
							Part = item2,
							EntityId = num8,
							CardId = ResolveOptionMainCardId(item2, obj2),
							ZonePosition = ReadIntMember(obj2, "GetZonePosition", 0),
							IsValid = IsPlayErrorInfoValid(InvokeNoArg(item2, "get_PlayErrorInfo"))
						});
					}
				}
				ConstructedSubOptionCandidate[] array;
				if (string.IsNullOrWhiteSpace(requestedSubOptionCardId))
				{
					array = ((requestedSubOptionEntityId > 0) ? list2.Where((ConstructedSubOptionCandidate candidate) => candidate.EntityId == requestedSubOptionEntityId).ToArray() : list2.Where((ConstructedSubOptionCandidate candidate) => candidate.Index == subOptionIndex).ToArray());
				}
				else
				{
					array = list2.Where((ConstructedSubOptionCandidate candidate) => string.Equals(candidate.CardId, requestedSubOptionCardId, StringComparison.OrdinalIgnoreCase)).ToArray();
				}
				if (array.Length > 1 && requestedSubOptionPosition > 0)
				{
					array = array.Where((ConstructedSubOptionCandidate candidate) => candidate.ZonePosition == requestedSubOptionPosition).ToArray();
				}
				if (array.Length != 1)
				{
					return BridgeResponse.Failure($"Sub-option {subOptionIndex}/{requestedSubOptionEntityId}/{requestedSubOptionCardId} " + $"did not uniquely match option {num2}.");
				}
				ConstructedSubOptionCandidate constructedSubOptionCandidate = array[0];
				if (!constructedSubOptionCandidate.IsValid)
				{
					return BridgeResponse.Failure($"Sub-option {constructedSubOptionCandidate.Index}/{constructedSubOptionCandidate.CardId} is no longer valid for option {num2}.");
				}
				subOptionIndex = constructedSubOptionCandidate.Index;
				subOptionEntityId = constructedSubOptionCandidate.EntityId;
				subOptionCardId = constructedSubOptionCandidate.CardId;
				subOptionPosition = constructedSubOptionCandidate.ZonePosition;
				instance = constructedSubOptionCandidate.Part;
			}
			bool flag = list.Count > 1;
			if (!flag && num3 > 0 && !TryInvokeIntArgBool(instance, "IsValidTarget", num3))
			{
				return BridgeResponse.Failure($"Target entity {num3} is not valid for option {num2}.");
			}
			if (!InvokeIntArg(gameState, "SetSelectedOption", num2))
			{
				return BridgeResponse.Failure("GameState.SetSelectedOption(int) not found.");
			}
			if (subOptionIndex >= 0 && !InvokeIntArg(gameState, "SetSelectedSubOption", subOptionIndex))
			{
				return BridgeResponse.Failure("GameState.SetSelectedSubOption(int) not found.");
			}
			if (!flag && num3 > 0 && !InvokeIntArg(gameState, "SetSelectedOptionTarget", num3))
			{
				return BridgeResponse.Failure("GameState.SetSelectedOptionTarget(int) not found.");
			}
			if (num4 > 0 && !InvokeIntArg(gameState, "SetSelectedOptionPosition", num4))
			{
				return BridgeResponse.Failure("GameState.SetSelectedOptionPosition(int) not found.");
			}
			object obj3 = ResolveOptionMainEntity(gameState, obj, num6);
			bool trackAttackCandidate = string.Equals(a, "Attack", StringComparison.OrdinalIgnoreCase) && IsDirectConstructedAttackOption(gameState, item, obj, obj3, num3, subOptionIndex, num4);
			SendOptionWithProcessUserUi(gameState, num, (!flag) ? num3 : 0, IsHandEntity(obj3), "constructedOptionAction", trackAttackCandidate);
			return BridgeResponse.Success(new
			{
				accepted = true,
				submitted = true,
				sourceEntityId = num,
				targetEntityId = ((!flag) ? num3 : 0),
				targetEntityIds = list,
				awaitingEntityChoices = flag,
				optionIndex = num2,
				subOptionIndex = subOptionIndex,
				subOptionEntityId = subOptionEntityId,
				subOptionCardId = subOptionCardId,
				subOptionPosition = subOptionPosition,
				boardPosition = num4,
				type = ReadIntMember(item, "get_Type", int.MinValue),
				method = (flag ? "GameState.SetSelectedOption(+SubOption+Position)+SendOption(); await EntityChoices" : "GameState.SetSelectedOption(+SubOption+Target+Position)+SendOption()")
			});
		}
		return BridgeResponse.Failure($"Option index {num2} no longer exists.");
	}

	private BridgeResponse ConstructedCancelInput()
	{
		try
		{
			object inputManager = GetInputManager();
			if (inputManager == null)
			{
				return BridgeResponse.Failure("InputManager.Get() returned null.");
			}
			object before = DescribeConstructedInputState(inputManager);
			MethodInfo methodInfo = inputManager.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
			{
				if (!string.Equals(item.Name, "CancelOption", StringComparison.Ordinal))
				{
					return false;
				}
				ParameterInfo[] parameters = item.GetParameters();
				return parameters.Length == 1 && parameters[0].ParameterType == typeof(bool);
			});
			if (methodInfo == null)
			{
				return BridgeResponse.Failure("InputManager.CancelOption(bool) not found.");
			}
			object obj = methodInfo.Invoke(inputManager, new object[1] { false });
			bool flag = default;
			int num;
			if (obj is bool)
			{
				flag = (bool)obj;
				num = 1;
			}
			else
			{
				num = 0;
			}
			bool cancelled = (byte)((uint)num & (flag ? 1u : 0u)) != 0;
			return BridgeResponse.Success(new
			{
				accepted = true,
				cancelled = cancelled,
				method = inputManager.GetType().FullName + ".CancelOption(bool)",
				before = before,
				after = DescribeConstructedInputState(inputManager)
			});
		}
		catch (Exception ex)
		{
			return BridgeResponse.Failure(FlattenInvocationException(ex));
		}
	}

	private static object DescribeConstructedInputState(object inputManager)
	{
		object gameState = GetGameState();
		return new
		{
			inputEnabled = TryInvokeBool(inputManager, "IsInputEnabled"),
			heldCard = (InvokeNoArg(inputManager, "GetHeldCard") != null),
			mainOptionMode = TryInvokeBool(gameState, "IsInMainOptionMode"),
			targetMode = TryInvokeBool(gameState, "IsInTargetMode"),
			subOptionMode = TryInvokeBool(gameState, "IsInSubOptionMode"),
			reverseTargetMode = TryInvokeBool(gameState, "IsInReverseTargetMode")
		};
	}

	private BridgeResponse ConstructedConcede(BridgeRequest request)
	{
		try
		{
			object gameState = GetGameState();
			if (gameState == null)
			{
				return BridgeResponse.Failure("GameState.Get() returned null.");
			}
			if (GetBool(request.ArgumentsJson, "requireTopFour", defaultValue: false))
			{
				int num = ReadBattlegroundsLivingPlayerCount(gameState);
				int valueOrDefault = ReadEntityTagInt(InvokeNoArg(gameState, "GetFriendlySidePlayer"), "HERO_ENTITY").GetValueOrDefault();
				bool flag = ((num < 1 || num > 4) ? true : false);
				if (flag || !TryInvokeBool(InvokeNoArg(gameState, "GetGameEntity"), "IsInBattlegroundsShopPhase") || !int.TryParse(GetString(request.ArgumentsJson, "expectedTurn"), out var result) || result <= 1 || ReadIntMember(gameState, "GetTurn", 0) != result || !int.TryParse(GetString(request.ArgumentsJson, "expectedHero"), out var result2) || valueOrDefault <= 0 || valueOrDefault != result2)
				{
					return BridgeResponse.Failure("TOP_FOUR_STATE_CHANGED; preserved current game.");
				}
			}
			string text = GetString(request.ArgumentsJson, "acceptanceFormat") ?? "";
			if (text.Length > 0)
			{
				object obj = InvokeStaticNoArg("GameMgr", "Get");
				string text2 = InvokeNoArg(obj, "GetGameType")?.ToString() ?? "";
				string text3 = InvokeNoArg(obj, "GetFormatType")?.ToString() ?? "";
				int num2;
				if (obj != null)
				{
					object obj2 = GetCachedInstanceField(obj.GetType(), "m_spectator")?.GetValue(obj);
					num2 = ((!(obj2 is bool) || (bool)obj2) ? 1 : 0);
				}
				else
				{
					num2 = 1;
				}
				bool flag2 = (byte)num2 != 0;
				if (!AcceptanceConcedeScope.Matches(text, text2, text3, flag2))
				{
					return BridgeResponse.Failure($"ACCEPTANCE_SCOPE_MISMATCH expected={text} actual={text2}/{text3} spectator={flag2}; preserved current game.");
				}
				if (!TryInvokeBool(gameState, "IsFriendlySidePlayerTurn"))
				{
					return BridgeResponse.Failure("ACCEPTANCE_LOCAL_TURN_CHANGED; preserved current game.");
				}
			}
			bool flag3 = TryInvokeBool(gameState, "WasConcedeRequested");
			if (GetBool(request.ArgumentsJson, "dryRun", defaultValue: false))
			{
				return BridgeResponse.Success(new
				{
					accepted = true,
					dryRun = true,
					wasConcedeRequested = flag3,
					method = "GameState.Concede()"
				});
			}
			if (!TryInvokeZeroArgMethod(gameState, "Concede", out var methodName, out var error))
			{
				return BridgeResponse.Failure(error);
			}
			return BridgeResponse.Success(new
			{
				accepted = true,
				beforeWasConcedeRequested = flag3,
				afterWasConcedeRequested = TryInvokeBool(gameState, "WasConcedeRequested"),
				method = methodName
			});
		}
		catch (Exception ex)
		{
			return BridgeResponse.Failure(FlattenInvocationException(ex));
		}
	}

	private BridgeResponse ReadFriendlyChoiceCards()
	{
		Component component = FindSingletonComponent("ChoiceCardMgr");
		if (component == null)
		{
			return BridgeResponse.Success(new
			{
				shown = false,
				count = 0,
				objects = Array.Empty<object>()
			});
		}
		bool shown = IsFriendlyChoicesShown(component) || TryInvokeBool(component, "HasFriendlyChoices");
		GameObject[] source = ReadChoiceCardObjects(component).ToArray();
		int visibleCount = source.Count(IsChoiceCardVisuallyShown);
		object[] array = (from gameObject in source
			select TryDescribeObject(gameObject, includeComponents: false) into item
			where item != null
			select item).ToArray();
		return BridgeResponse.Success(new
		{
			shown = shown,
			isMagicItemDiscover = TryInvokeBool(component, "IsFriendlyMagicItemDiscover"),
			isShopChoice = TryInvokeBool(component, "IsFriendlyShopChoice"),
			count = array.Length,
			visibleCount = visibleCount,
			objects = array
		});
	}

	private BridgeResponse CleanupFriendlyChoiceVisuals()
	{
		Component component = FindSingletonComponent("ChoiceCardMgr");
		if (component == null)
		{
			return BridgeResponse.Success(new
			{
				cleaned = 0,
				visibleBefore = 0,
				visibleAfter = 0
			});
		}
		GameObject[] array = ReadChoiceCardObjects(component).ToArray();
		int visibleBefore = array.Count(IsChoiceCardVisuallyShown);
		int num = 0;
		GameObject[] array2 = array;
		foreach (GameObject gameObject in array2)
		{
			if (gameObject == null || !IsChoiceCardVisuallyShown(gameObject))
			{
				continue;
			}
			Component component2 = FindCardComponent(gameObject);
			if (!(component2 == null))
			{
				bool flag = TryInvokeSingleArgMethod(component, "HideChoiceCard", component2, out var methodName, out var error);
				bool flag2 = TryInvokeZeroArgMethod(component2, "HideCard", out error, out methodName);
				object obj = InvokeNoArg(component2, "GetActor");
				bool flag3 = obj != null && TryInvokeZeroArgMethod(obj, "Hide", out methodName, out error);
				if (flag | flag2 | flag3)
				{
					num++;
				}
			}
		}
		int visibleAfter = array.Count(IsChoiceCardVisuallyShown);
		return BridgeResponse.Success(new
		{
			cleaned = num,
			visibleBefore = visibleBefore,
			visibleAfter = visibleAfter
		});
	}

	private bool IsChoiceCardVisuallyShown(GameObject gameObject)
	{
		if (gameObject == null || !gameObject.activeInHierarchy)
		{
			return false;
		}
		Component component = FindCardComponent(gameObject);
		if (component == null)
		{
			return false;
		}
		object obj = InvokeNoArg(component, "GetActor");
		if (!TryInvokeBool(component, "IsShown") && !ReadMemberAsBool(component, "m_shown", defaultValue: false))
		{
			if (obj != null)
			{
				return TryInvokeBool(obj, "IsShown");
			}
			return false;
		}
		return true;
	}

	private BridgeResponse SelectFriendlyChoice(BridgeRequest request)
	{
		bool flag = string.Equals(GetString(request.ArgumentsJson, "mode"), "BuiltInDarkGift", StringComparison.OrdinalIgnoreCase);
		bool flag2 = string.Equals(GetString(request.ArgumentsJson, "mode"), "Jail319Reroll", StringComparison.OrdinalIgnoreCase);
		object gameState = GetGameState();
		int[] targetChoiceEntityIds = ReadFriendlyTargetChoiceEntityIds(gameState, out var choiceId, out var countMin, out var countMax);
		int[] array = ReadFriendlyKerriganChoiceEntityIds(gameState, out var choiceId2, out var _, out var _);
		Component manager = FindSingletonComponent("ChoiceCardMgr");
		bool flag3 = manager != null && (IsFriendlyChoicesShown(manager) || TryInvokeBool(manager, "HasFriendlyChoices"));
		if (!flag3 && targetChoiceEntityIds.Length == 0 && array.Length == 0)
		{
			return BridgeResponse.Failure("No current friendly card or entity target choice is pending.");
		}
		if (flag2)
		{
			return SelectJail319Reroll();
		}
		List<int> list = GetIntArray(request.ArgumentsJson, "targetEntityIds") ?? new List<int>();
		if (list.Count > 1)
		{
			if (targetChoiceEntityIds.Length == 0)
			{
				return BridgeResponse.Failure("A multi-entity response requires a current friendly entity target choice.");
			}
			if (list.Count < countMin || (countMax > 0 && list.Count > countMax))
			{
				return BridgeResponse.Failure($"Friendly logical choice {choiceId} requires {countMin} to {countMax} entities, not {list.Count}.");
			}
			int num = list.FirstOrDefault((int entityId) => !Enumerable.Contains(targetChoiceEntityIds, entityId));
			if (num > 0)
			{
				return BridgeResponse.Failure($"Entity target {num} is not in friendly logical choice {choiceId}.");
			}
			object[] array2 = list.Select((int entityId) => InvokeIntArgObject(gameState, "GetEntity", entityId) ?? InvokeIntArgObject(gameState, "GetEntityByID", entityId)).ToArray();
			if (array2.Any((object entity) => entity == null))
			{
				return BridgeResponse.Failure($"One or more entities from friendly logical choice {choiceId} were not found.");
			}
			if (!TrySubmitExactFriendlyChoices(gameState, array2, out var methodName))
			{
				return BridgeResponse.Failure($"Unable to submit {list.Count} entity targets for friendly logical choice {choiceId}.");
			}
			return BridgeResponse.Success(new
			{
				optionIndex = -1,
				choiceCount = targetChoiceEntityIds.Length,
				targetEntityId = 0,
				targetEntityIds = list,
				choiceId = choiceId,
				accepted = true,
				isEntityTargetChoice = true,
				method = gameState.GetType().FullName + "." + methodName
			});
		}
		IEnumerable<GameObject> source;
		if (!flag3)
		{
			IEnumerable<GameObject> enumerable = Array.Empty<GameObject>();
			source = enumerable;
		}
		else
		{
			source = ReadChoiceCardObjects(manager);
		}
		var array3 = (from item in source.Select((GameObject gameObject) =>
			{
				Component component = FindCardComponent(gameObject);
				object obj3 = ((component == null) ? null : InvokeNoArg(component, "GetEntity"));
				return new
				{
					GameObject = gameObject,
					Card = component,
					Entity = obj3,
					ZonePosition = ReadIntMember(obj3, "GetZonePosition", int.MaxValue),
					EntityId = ReadIntMember(obj3, "GetEntityId", int.MaxValue)
				};
			})
			where item.Card != null && item.Entity != null
			orderby item.ZonePosition, item.EntityId
			select item).ToArray();
		bool flag4 = TryInvokeBool(manager, "HasSubOption");
		object obj = ((flag3 && !flag4) ? InvokeNoArg(manager, "GetFriendlyChoiceState") : null);
		object instance = ((obj == null) ? null : InvokeIntArgObject(gameState, "GetEntity", ReadMemberAsInt(obj, "m_sourceEntityId", 0)));
		bool flag5 = !flag4 && FriendlyChoiceReadiness.IsDarkGift(InvokeNoArg(instance, "GetCardId")?.ToString() ?? "", array3.Any(item => ReadEntityTagInt(item.Entity, "DARK_GIFT_ENTITY") > 0 || ReadEntityTagBool(item.Entity, "HAS_DARK_GIFT")));
		if (flag5)
		{
			object instance2 = InvokeNoArg(gameState, "GetFriendlyEntityChoices");
			int num2 = ReadIntMember(instance2, "get_ID", 0);
			int[] array4 = ReadChoiceEntityIds(InvokeNoArg(instance2, "get_Entities") as IEnumerable).Concat(ReadChoiceEntityIds(InvokeNoArg(instance2, "get_UnchoosableEntities") as IEnumerable)).Distinct().Take(32)
				.ToArray();
			int[] array5 = (from item in array3
				where TryInvokeSingleArgNullableBool(manager, "IsChoiceCardReady", item.Card) == true && IsChoiceCardVisuallyShown(item.GameObject)
				select item.EntityId).ToArray();
			if (!FriendlyChoiceReadiness.CanSelect(num2, ReadMemberAsInt(obj, "m_choiceID", 0), ReadMemberAsBool(obj, "m_waitingToStart", defaultValue: true), ReadMemberAsBool(obj, "m_hasBeenRevealed", defaultValue: false), ReadMemberAsBool(obj, "m_hasBeenConcealed", defaultValue: true), array4, array5))
			{
				return BridgeResponse.Success(new
				{
					accepted = false,
					selectionDeferred = true,
					choiceId = num2,
					expectedCount = array4.Length,
					readyCount = array5.Length,
					reason = "Waiting for every current choice card and its reveal animation."
				});
			}
		}
		if (array3.Length == 0)
		{
			int[] array6 = ((targetChoiceEntityIds.Length != 0) ? targetChoiceEntityIds : array);
			int num3 = ((targetChoiceEntityIds.Length != 0) ? choiceId : choiceId2);
			bool isKerriganTurnStartChoice = array.Length != 0;
			int num4 = GetInt(request.ArgumentsJson, "targetEntityId", 0);
			int num5 = GetInt(request.ArgumentsJson, "optionIndex", 0);
			int num6 = ((num4 > 0) ? num4 : ((num5 >= 0 && num5 < array6.Length) ? array6[num5] : 0));
			if (num6 <= 0 || !Enumerable.Contains(array6, num6))
			{
				return BridgeResponse.Failure($"Entity target {num6} is not in friendly logical choice {num3}.");
			}
			object obj2 = InvokeIntArgObject(gameState, "GetEntity", num6) ?? InvokeIntArgObject(gameState, "GetEntityByID", num6);
			if (obj2 == null)
			{
				return BridgeResponse.Failure($"Entity target {num6} from friendly logical choice {num3} was not found.");
			}
			if (!TrySubmitExactFriendlyChoice(gameState, obj2, out var methodName2))
			{
				return BridgeResponse.Failure($"Unable to submit entity target {num6} for friendly logical choice {num3}.");
			}
			return BridgeResponse.Success(new
			{
				optionIndex = Array.IndexOf(array6, num6),
				choiceCount = array6.Length,
				targetEntityId = num6,
				choiceId = num3,
				accepted = true,
				isEntityTargetChoice = (targetChoiceEntityIds.Length != 0),
				isKerriganTurnStartChoice = isKerriganTurnStartChoice,
				method = gameState.GetType().FullName + "." + methodName2
			});
		}
		int optionIndex = GetInt(request.ArgumentsJson, "optionIndex", 0);
		if (optionIndex < 0 || optionIndex >= array3.Length)
		{
			return BridgeResponse.Failure($"Choice index {optionIndex} is outside the current choice count {array3.Length}.");
		}
		var anon = array3[optionIndex];
		int num7 = GetInt(request.ArgumentsJson, "expectedDarkGiftEntityId", GetInt(request.ArgumentsJson, "targetEntityId", 0));
		if (flag5 && num7 > 0 && anon.EntityId != num7)
		{
			return BridgeResponse.Success(new
			{
				accepted = false,
				selectionDeferred = true,
				reason = "The recommended choice no longer matches the current visible index."
			});
		}
		GameObject[] array7 = (from item in array3.Where((_, index) => index != optionIndex)
			select item.GameObject into gameObject
			where gameObject != null
			select gameObject).ToArray();
		int[] array8 = (from item in array3.Where((_, index) => index != optionIndex)
			select item.EntityId).ToArray();
		if (flag5)
		{
			_lastDarkGiftChoiceId = ReadMemberAsInt(obj, "m_choiceID", 0);
			_lastDarkGiftSelectedId = anon.EntityId;
			_lastDarkGiftReadyCount = array3.Length;
			_lastDarkGiftSourceCardId = InvokeNoArg(instance, "GetCardId")?.ToString() ?? "";
			_lastDarkGiftUnselectedObjects = array7;
			_lastDarkGiftUnselectedIds = array8;
		}
		object inputManager = GetInputManager();
		if (flag4)
		{
			if (!TryHandleClickOnSubOption(inputManager, anon.Entity, out var methodName3))
			{
				return BridgeResponse.Failure("InputManager.HandleClickOnSubOption(Entity, bool, bool) not found.");
			}
			if (array7.Length != 0)
			{
				ScheduleCleanup();
			}
			return BridgeResponse.Success(new
			{
				optionIndex = optionIndex,
				choiceCount = array3.Length,
				target = Describe(anon.GameObject, includeComponents: false),
				accepted = true,
				isSubOption = true,
				staleChoiceCleanupScheduled = array7.Length,
				method = inputManager.GetType().FullName + "." + methodName3
			});
		}
		bool? flag6 = TryInvokeSingleArgNullableBool(manager, "IsCardReady", anon.Card);
		bool? flag7 = TryInvokeSingleArgNullableBool(manager, "IsEntityReady", anon.Entity);
		if (flag6 == false || flag7 == false)
		{
			return BridgeResponse.Failure("Choice card is not ready: cardReady=" + FormatNullableBool(flag6) + ", entityReady=" + FormatNullableBool(flag7) + ".");
		}
		if (flag && TryClearFriendlyChosenEntities(gameState, out var methodName4) && TryHandleClickOnChoice(inputManager, anon.Entity, out var methodName5))
		{
			if (array7.Length != 0)
			{
				ScheduleCleanup();
			}
			return BridgeResponse.Success(new
			{
				optionIndex = optionIndex,
				choiceCount = array3.Length,
				target = Describe(anon.GameObject, includeComponents: false),
				accepted = true,
				staleChoiceCleanupScheduled = array7.Length,
				method = gameState.GetType().FullName + "." + methodName4 + " + " + inputManager.GetType().FullName + "." + methodName5
			});
		}
		if (TrySubmitExactFriendlyChoice(gameState, anon.Entity, out var methodName6))
		{
			if (array7.Length != 0)
			{
				ScheduleCleanup();
			}
			return BridgeResponse.Success(new
			{
				optionIndex = optionIndex,
				choiceCount = array3.Length,
				target = Describe(anon.GameObject, includeComponents: false),
				accepted = true,
				staleChoiceCleanupScheduled = array7.Length,
				method = gameState.GetType().FullName + "." + methodName6
			});
		}
		if (TryHandleClickOnChoice(inputManager, anon.Entity, out var methodName7))
		{
			if (array7.Length != 0)
			{
				ScheduleCleanup();
			}
			return BridgeResponse.Success(new
			{
				optionIndex = optionIndex,
				choiceCount = array3.Length,
				target = Describe(anon.GameObject, includeComponents: false),
				accepted = true,
				staleChoiceCleanupScheduled = array7.Length,
				method = inputManager.GetType().FullName + "." + methodName7
			});
		}
		bool? flag8 = TryDoNetworkResponse(inputManager, anon.Entity, checkValidInput: true, wantDeckActionOption: false, wantDisguisedOption: false, out var methodName8);
		if ((!flag8) ?? true)
		{
			flag8 = TryDoNetworkResponse(inputManager, anon.Entity, checkValidInput: false, wantDeckActionOption: false, wantDisguisedOption: false, out methodName8);
		}
		if (flag8 ?? false)
		{
			if (array7.Length != 0)
			{
				ScheduleCleanup();
			}
			return BridgeResponse.Success(new
			{
				optionIndex = optionIndex,
				choiceCount = array3.Length,
				target = Describe(anon.GameObject, includeComponents: false),
				accepted = true,
				staleChoiceCleanupScheduled = array7.Length,
				method = inputManager.GetType().FullName + "." + methodName8
			});
		}
		string text = TryInvokeCommonClickMethod(anon.GameObject);
		SendCommonClickMessages(anon.GameObject);
		return BridgeResponse.Success(new
		{
			optionIndex = optionIndex,
			choiceCount = array3.Length,
			target = Describe(anon.GameObject, includeComponents: false),
			accepted = false,
			method = (text ?? "SendMessage click sequence")
		});
		void ScheduleCleanup()
		{
			if (array7.Length == 0)
			{
				return;
			}
			if (obj is ChoiceCardMgr.ChoiceState shopChoice && shopChoice.m_isShopChoice && manager is ChoiceCardMgr choiceCardMgr && gameState is GameState gameState2 && gameState2.GetGameEntity() is TB_BaconShop)
			{
				StartCoroutine(ConcealTimewarpRemainders(gameState2, choiceCardMgr, shopChoice, anon.EntityId));
				return;
			}
			ScheduleFriendlyChoiceCleanup(flag, array7, array8);
		}
	}

	private BridgeResponse ReadDarkGiftChoiceStatus()
	{
		int num = 0;
		for (int i = 0; i < _lastDarkGiftUnselectedObjects.Length; i++)
		{
			GameObject gameObject = _lastDarkGiftUnselectedObjects[i];
			if (!(gameObject == null))
			{
				object instance = InvokeNoArg(FindCardComponent(gameObject), "GetEntity");
				if (ReadIntMember(instance, "GetEntityId", 0) == _lastDarkGiftUnselectedIds[i] && string.Equals(InvokeNoArg(instance, "GetZone")?.ToString(), "SETASIDE", StringComparison.Ordinal) && IsChoiceCardVisuallyShown(gameObject))
				{
					num++;
				}
			}
		}
		Component component = InvokeStaticNoArg("ChoiceCardMgr", "Get") as Component;
		return BridgeResponse.Success(new
		{
			choiceId = _lastDarkGiftChoiceId,
			selectedEntityId = _lastDarkGiftSelectedId,
			sourceCardId = _lastDarkGiftSourceCardId,
			readyCount = _lastDarkGiftReadyCount,
			residualVisibleCount = num,
			currentVisibleCount = ((!(component == null)) ? ReadChoiceCardObjects(component).Count(IsChoiceCardVisuallyShown) : 0),
			choicePending = TryInvokeBool(GetGameState(), "IsInChoiceMode")
		});
	}

	private static BridgeResponse SelectJail319Reroll()
	{
		object obj = InvokeStaticNoArg("RerollUIManager", "Get");
		if (obj == null)
		{
			return BridgeResponse.Failure("The current choice does not expose a reroll control.");
		}
		string text = InvokeNoArg(ReadMember(obj, "m_rerollEntity"), "GetCardId")?.ToString() ?? "";
		if (!string.Equals(text, "JAIL_319t", StringComparison.OrdinalIgnoreCase))
		{
			return BridgeResponse.Failure("The current reroll entity is '" + text + "', not the Jail 319 reroll token.");
		}
		MethodInfo methodInfo = obj.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo method) => string.Equals(method.Name, "OnButtonUp", StringComparison.Ordinal) && method.GetParameters().Length == 1 && !method.GetParameters()[0].ParameterType.IsValueType);
		if (methodInfo == null)
		{
			return BridgeResponse.Failure("The Jail 319 reroll control has no compatible release handler.");
		}
		methodInfo.Invoke(obj, new object[1]);
		return BridgeResponse.Success(new
		{
			optionIndex = 3,
			choiceCount = 4,
			cardId = text,
			accepted = true,
			isJail319Reroll = true,
			method = obj.GetType().FullName + "." + methodInfo.Name
		});
	}

	private void ScheduleFriendlyChoiceCleanup(bool useBuiltInDarkGiftChoiceFlow, GameObject[] choiceObjects, int[] expectedEntityIds)
	{
		StartCoroutine(useBuiltInDarkGiftChoiceFlow ? ConcealBuiltInDarkGiftStaleChoicesAfterResponse(choiceObjects, expectedEntityIds) : ConcealLegacyStaleFriendlyChoicesAfterResponse(choiceObjects));
	}

	private IEnumerator ConcealLegacyStaleFriendlyChoicesAfterResponse(GameObject[] choiceObjects)
	{
		yield return new WaitForSeconds(1f);
		Component manager = null;
		for (int attempt = 0; attempt < 10; attempt++)
		{
			manager = FindSingletonComponent("ChoiceCardMgr");
			if (manager == null || (!IsFriendlyChoicesShown(manager) && !TryInvokeBool(manager, "HasFriendlyChoices")))
			{
				break;
			}
			yield return new WaitForSeconds(0.25f);
		}
		if (manager != null && (IsFriendlyChoicesShown(manager) || TryInvokeBool(manager, "HasFriendlyChoices")))
		{
			yield break;
		}
		List<object> pendingCards = new List<object>();
		int nativeHideRequests = 0;
		string methodName;
		string error;
		foreach (GameObject gameObject in choiceObjects)
		{
			if (gameObject == null)
			{
				continue;
			}
			try
			{
				Component component = FindCardComponent(gameObject);
				object obj = ((component == null) ? null : InvokeNoArg(component, "GetEntity"));
				string a = ((obj == null) ? "" : (InvokeNoArg(obj, "GetZone")?.ToString() ?? ""));
				if (!(component == null) && string.Equals(a, "SETASIDE", StringComparison.OrdinalIgnoreCase))
				{
					pendingCards.Add(component);
					if (manager != null && TryInvokeSingleArgMethod(manager, "HideChoiceCard", component, out methodName, out error))
					{
						nativeHideRequests++;
					}
				}
			}
			catch
			{
			}
		}
		yield return new WaitForSeconds(0.75f);
		int num = 0;
		foreach (object item in pendingCards)
		{
			try
			{
				object obj3 = InvokeNoArg(item, "GetActor");
				bool num2 = TryInvokeBool(item, "IsShown") || ReadMemberAsBool(item, "m_shown", defaultValue: false);
				bool flag = obj3 != null && TryInvokeBool(obj3, "IsShown");
				if (num2 || flag)
				{
					bool flag2 = TryInvokeZeroArgMethod(item, "HideCard", out error, out methodName);
					bool flag3 = obj3 != null && TryInvokeZeroArgMethod(obj3, "Hide", out methodName, out error);
					if (flag2 | flag3)
					{
						num++;
					}
				}
			}
			catch
			{
			}
		}
		if (pendingCards.Count > 0)
		{
			Logger.LogInfo($"Friendly choice cleanup completed for {pendingCards.Count} stale card(s): " + $"native={nativeHideRequests}, forced={num}.");
		}
	}

	private IEnumerator ConcealBuiltInDarkGiftStaleChoicesAfterResponse(GameObject[] choiceObjects, int[] expectedEntityIds)
	{
		yield return new WaitForSeconds(1f);
		Component manager = FindSingletonComponent("ChoiceCardMgr");
		List<object> pendingCards = new List<object>();
		int nativeHideRequests = 0;
		string methodName;
		string error;
		for (int i = 0; i < choiceObjects.Length; i++)
		{
			GameObject gameObject = choiceObjects[i];
			if (gameObject == null)
			{
				continue;
			}
			try
			{
				Component component = FindCardComponent(gameObject);
				object obj = ((component == null) ? null : InvokeNoArg(component, "GetEntity"));
				int num = ReadIntMember(obj, "GetEntityId", 0);
				string a = ((obj == null) ? "" : (InvokeNoArg(obj, "GetZone")?.ToString() ?? ""));
				if (!(component == null) && i < expectedEntityIds.Length && num == expectedEntityIds[i] && string.Equals(a, "SETASIDE", StringComparison.OrdinalIgnoreCase))
				{
					pendingCards.Add(component);
					if (manager != null && TryInvokeSingleArgMethod(manager, "HideChoiceCard", component, out methodName, out error))
					{
						nativeHideRequests++;
					}
				}
			}
			catch
			{
			}
		}
		yield return new WaitForSeconds(0.75f);
		int num2 = 0;
		foreach (object item in pendingCards)
		{
			try
			{
				object obj3 = InvokeNoArg(item, "GetActor");
				bool num3 = TryInvokeBool(item, "IsShown") || ReadMemberAsBool(item, "m_shown", defaultValue: false);
				bool flag = obj3 != null && TryInvokeBool(obj3, "IsShown");
				if (num3 || flag)
				{
					bool flag2 = TryInvokeZeroArgMethod(item, "HideCard", out error, out methodName);
					bool flag3 = obj3 != null && TryInvokeZeroArgMethod(obj3, "Hide", out methodName, out error);
					if (flag2 | flag3)
					{
						num2++;
					}
				}
			}
			catch
			{
			}
		}
		bool flag4 = false;
		if (manager != null && !ReadChoiceCardObjects(manager).Any() && !TryInvokeBool(manager, "HasSubOption"))
		{
			object gameState = GetGameState();
			int[] array = ReadFriendlyTargetChoiceEntityIds(gameState, out var _, out var _, out var _);
			int num4 = ReadIntMember(gameState, "GetFriendlyPlayerId", 0);
			if (array.Length == 0 && num4 > 0)
			{
				TryInvokeSingleArgMethod(manager, "OnFinishedConcealChoices", num4, out error, out methodName);
				TryInvokeZeroArgMethod(manager, "HideChoiceUI", out methodName, out error);
				FieldInfo field = manager.GetType().GetField("m_friendlyChoicesShown", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				if (field?.FieldType == typeof(bool))
				{
					field.SetValue(manager, false);
					flag4 = true;
				}
			}
		}
		Logger.LogInfo($"Built-in Dark Gift choice cleanup completed for {pendingCards.Count} stale card(s): " + $"native={nativeHideRequests}, forced={num2}, " + $"managerFinalized={flag4}.");
	}

	private BridgeResponse InspectObject(BridgeRequest request)
	{
		string target = GetString(ExtractObject(request.ArgumentsJson, "selector") ?? "", "name");
		string managerType;
		switch (target)
		{
		case "MulliganManager(Clone)":
			managerType = "MulliganManager";
			break;
		case "ChoiceCardMgr(Clone)":
			managerType = "ChoiceCardMgr";
			break;
		default:
			return BridgeResponse.Failure("Only game choice managers support inspection.");
		}
		GameObject gameObject = GameObject.Find(target);
		Component manager = gameObject?.GetComponents<Component>().FirstOrDefault(item => item != null && item.GetType().FullName == managerType);
		if (manager == null)
		{
			return BridgeResponse.Failure("Choice manager is unavailable.");
		}
		object values;
		if (managerType == "MulliganManager")
		{
			UnityEngine.Object chosen = ReadMember(manager, "m_chosenHero") as UnityEngine.Object;
			values = new { m_chosenHero = chosen == null ? null : new { name = chosen.name } };
		}
		else
		{
			values = new { m_friendlyChoicesShown = ReadMember(manager, "m_friendlyChoicesShown") is true };
		}
		return BridgeResponse.Success(new { components = new[] { new { type = managerType, values } } });
	}

	private BridgeResponse InvokeMethodOnObject(BridgeRequest request)
	{
		string componentType = GetString(request.ArgumentsJson, "componentContains");
		string action = GetString(request.ArgumentsJson, "method");
		bool supported = componentType switch
		{
			"PlayButton" or "UIBButton" or "QuestLogButton" or "NormalButton" or "EndTurnButton" or
			"MulliganButton" or "Card" or "Clickable" => action is "TriggerPress" or "TriggerRelease" or "TriggerTap",
			"PegUIElement" => action is "TriggerPress" or "TriggerRelease" or "TriggerTap",
			"BoxScrollButton" => action is "TriggerPress" or "TriggerRelease" or "TriggerOver",
			"BaconEndGameScreen" => action == "ContinueEvents",
			"Hearthstone.Progression.QuestNotificationPopup" => action is "AckQuests" or "Hide",
			_ => false
		};
		if (!supported)
		{
			return BridgeResponse.Failure("Unsupported gameplay control action.");
		}
		GameObject gameObject = ResolveObject(Selector.From(ExtractObject(request.ArgumentsJson, "selector")));
		Component component = gameObject?.GetComponents<Component>().FirstOrDefault(item => item != null && item.GetType().FullName == componentType);
		if (component == null)
		{
			return BridgeResponse.Failure("Gameplay control is unavailable.");
		}
		if (!TryInvokeZeroArgMethodWithResult(component, action, out _, out _, out string error))
		{
			return BridgeResponse.Failure(error);
		}
		return BridgeResponse.Success(new { component = componentType, method = action });
	}

	private BridgeResponse InvokeNetworkResponse(BridgeRequest request)
	{
		Selector selector = Selector.From(ExtractObject(request.ArgumentsJson, "selector"));
		bool checkValidInput = GetBool(request.ArgumentsJson, "checkValidInput", defaultValue: true);
		bool wantDeckActionOption = GetBool(request.ArgumentsJson, "wantDeckOption", defaultValue: false);
		bool wantDisguisedOption = GetBool(request.ArgumentsJson, "wantDisguisedOption", defaultValue: false);
		GameObject gameObject = ResolveObject(selector);
		if (gameObject == null)
		{
			return BridgeResponse.Failure("Object not found.");
		}
		Component component = FindCardComponent(gameObject);
		if (component == null)
		{
			return BridgeResponse.Failure("Card component not found.");
		}
		object obj = InvokeNoArg(component, "GetEntity");
		if (obj == null)
		{
			return BridgeResponse.Failure("Card.GetEntity() returned null.");
		}
		object inputManager = GetInputManager();
		if (inputManager == null)
		{
			return BridgeResponse.Failure("InputManager.Get() returned null.");
		}
		if (TryInvokeBool(obj, "IsBattlegroundTrinket") && TryHandleClickOnChoice(inputManager, obj, out var methodName))
		{
			return BridgeResponse.Success(new
			{
				target = Describe(gameObject, includeComponents: false),
				card = component.GetType().FullName,
				entity = SafeEntitySummary(obj),
				accepted = true,
				method = inputManager.GetType().FullName + "." + methodName,
				nativeTrinketChoice = true
			});
		}
		bool? flag = TryDoNetworkResponse(inputManager, obj, checkValidInput, wantDeckActionOption, wantDisguisedOption, out var methodName2);
		if (!flag.HasValue)
		{
			return BridgeResponse.Failure("InputManager.DoNetworkResponse compatible overload was not found.");
		}
		return BridgeResponse.Success(new
		{
			target = Describe(gameObject, includeComponents: false),
			card = component.GetType().FullName,
			entity = SafeEntitySummary(obj),
			accepted = flag.Value,
			method = inputManager.GetType().FullName + "." + methodName2
		});
	}

	private BridgeResponse SelectMulliganCard(BridgeRequest request)
	{
		Selector selector = Selector.From(ExtractObject(request.ArgumentsJson, "selector"));
		bool flag = GetBool(request.ArgumentsJson, "replace", defaultValue: true);
		GameObject gameObject = ResolveObject(selector);
		if (gameObject == null)
		{
			return BridgeResponse.Failure("Mulligan card object not found.");
		}
		Component card = FindCardComponent(gameObject);
		if (card == null)
		{
			return BridgeResponse.Failure("Mulligan Card component not found.");
		}
		object obj = InvokeNoArg(card, "GetEntity");
		if (obj == null)
		{
			return BridgeResponse.Failure("Mulligan Card.GetEntity() returned null.");
		}
		object obj2 = InvokeNoArg(obj, "GetEntityId");
		if (obj2 == null)
		{
			return BridgeResponse.Failure("Mulligan entity id is unavailable.");
		}
		int num = Convert.ToInt32(obj2, CultureInfo.InvariantCulture);
		Component component = FindMulliganManager();
		if (component == null)
		{
			return BridgeResponse.Failure("MulliganManager not found.");
		}
		int num2 = ResolveMulliganStartingCardIndex(component, card, obj, num, flag, out var resolution);
		bool value = false;
		bool flag2 = num2 >= 0 && TryReadBoolArrayElement(component, "m_handCardsMarkedForReplace", num2, out value);
		if (flag2 && value == flag)
		{
			bool chosenEntityApplied = EnsureChosenEntityState(obj, !flag, out var methodName, out var error);
			return BridgeResponse.Success(new
			{
				target = Describe(gameObject, includeComponents: false),
				component = component.GetType().FullName,
				entityId = num,
				index = num2,
				indexResolution = resolution,
				replace = flag,
				alreadySelected = true,
				chosenEntityApplied = chosenEntityApplied,
				chosenEntityMethod = methodName,
				chosenEntityError = error
			});
		}
		string text = "";
		string text2 = null;
		try
		{
			MethodInfo methodInfo = component.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo method) =>
			{
				if (!string.Equals(method.Name, "ToggleHoldState", StringComparison.Ordinal))
				{
					return false;
				}
				ParameterInfo[] parameters2 = method.GetParameters();
				return parameters2.Length == 1 && parameters2[0].ParameterType.IsInstanceOfType(card);
			});
			if (methodInfo == null)
			{
				text2 = "MulliganManager.ToggleHoldState(Card) not found.";
			}
			else
			{
				object[] parameters = new Component[1] { card };
				methodInfo.Invoke(component, parameters);
				text = component.GetType().FullName + "." + methodInfo.Name + "(Card)";
			}
		}
		catch (Exception ex)
		{
			text2 = ex.ToString();
		}
		bool value2 = false;
		bool num3 = num2 >= 0 && TryReadBoolArrayElement(component, "m_handCardsMarkedForReplace", num2, out value2) && value2 == flag;
		bool flag3 = false;
		if (!num3 && num2 >= 0)
		{
			flag3 = TrySetBoolArrayElement(component, "m_handCardsMarkedForReplace", num2, flag) && TryReadBoolArrayElement(component, "m_handCardsMarkedForReplace", num2, out value2) && value2 == flag;
		}
		bool flag4 = EnsureChosenEntityState(obj, !flag, out var methodName2, out var error2);
		bool flag5 = !string.IsNullOrWhiteSpace(text);
		if (!num3 && !flag3 && !flag4 && !flag5)
		{
			return BridgeResponse.Failure(text2 ?? "Mulligan card replacement state was not applied.");
		}
		return BridgeResponse.Success(new
		{
			target = Describe(gameObject, includeComponents: false),
			component = component.GetType().FullName,
			entityId = num,
			index = num2,
			indexResolution = resolution,
			replace = flag,
			beforeMarked = (flag2 ? new bool?(value) : ((bool?)null)),
			afterMarked = value2,
			method = text,
			invokeError = text2,
			usedManualFallback = flag3,
			chosenEntityApplied = flag4,
			chosenEntityMethod = methodName2,
			chosenEntityError = error2
		});
	}

	private static int ResolveMulliganStartingCardIndex(object manager, object selectedCard, object selectedEntity, int selectedEntityId, bool replace, out string resolution)
	{
		List<string> list = new List<string>();
		foreach (MethodInfo item in from method in manager.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
			where string.Equals(method.Name, "GetStartingCardIndexOfEntity", StringComparison.Ordinal) && CanPassInt(method.ReturnType) && method.GetParameters().Length == 1
			select method)
		{
			Type parameterType = item.GetParameters()[0].ParameterType;
			object obj;
			string text;
			if (selectedEntity != null && parameterType.IsInstanceOfType(selectedEntity))
			{
				obj = selectedEntity;
				text = "Entity";
			}
			else
			{
				if (!CanPassInt(parameterType))
				{
					list.Add(parameterType.Name + "=unsupported");
					continue;
				}
				obj = ConvertIntArgument(selectedEntityId, parameterType);
				text = "entityId";
			}
			try
			{
				object obj2 = item.Invoke(manager, new object[1] { obj });
				int num = ((obj2 == null) ? (-1) : Convert.ToInt32(obj2, CultureInfo.InvariantCulture));
				list.Add($"{parameterType.Name}/{text}={num}");
				if (num >= 0)
				{
					resolution = "GetStartingCardIndexOfEntity(" + text + ")";
					return num;
				}
			}
			catch (Exception ex)
			{
				list.Add(parameterType.Name + "/" + text + " threw " + ex.GetType().Name);
			}
		}
		int num2 = FindMulliganStartingCardIndex(manager, selectedCard, selectedEntity, selectedEntityId, replace, out var resolution2);
		if (num2 < 0)
		{
			int num3 = ReadIntMember(selectedEntity, "GetZonePosition", 0);
			if (num3 > 0)
			{
				num2 = num3 - 1;
				resolution2 = $"entity zone position {num3}";
			}
		}
		resolution = ((list.Count == 0) ? resolution2 : (resolution2 + "; direct: " + string.Join(", ", list)));
		return num2;
	}

	private static int FindMulliganStartingCardIndex(object manager, object selectedCard, object selectedEntity, int selectedEntityId, bool replace, out string resolution)
	{
		resolution = "starting cards unavailable";
		List<object> list = MaterializeMulliganCards(InvokeNoArg(manager, "GetStartingCards"));
		string text = "GetStartingCards()";
		if (list == null)
		{
			list = MaterializeMulliganCards((manager?.GetType().GetField("m_startingCards", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))?.GetValue(manager));
			text = "m_startingCards";
		}
		if (list == null)
		{
			return -1;
		}
		List<string> list2 = new List<string>();
		resolution = $"{text} count={list.Count}, no match";
		string text2 = InvokeNoArg(selectedEntity, "GetCardId")?.ToString() ?? "";
		int num = -1;
		for (int i = 0; i < list.Count; i++)
		{
			object obj = list[i];
			if (obj == null)
			{
				continue;
			}
			if (obj == selectedCard)
			{
				resolution = text + " card reference";
				return i;
			}
			object obj2 = InvokeNoArg(obj, "GetEntity");
			if (obj2 == null && InvokeNoArg(obj, "GetEntityId") != null)
			{
				obj2 = obj;
			}
			if (obj2 == null)
			{
				list2.Add($"{i}:{obj.GetType().Name}/no-entity");
				continue;
			}
			if (obj2 == selectedEntity)
			{
				resolution = text + " entity reference";
				return i;
			}
			object obj3 = InvokeNoArg(obj2, "GetEntityId");
			string text3 = InvokeNoArg(obj2, "GetCardId")?.ToString() ?? "";
			list2.Add(string.Format("{0}:{1}/entity={2}/card={3}", i, obj.GetType().Name, obj3 ?? "?", text3));
			if (obj3 != null && Convert.ToInt32(obj3, CultureInfo.InvariantCulture) == selectedEntityId)
			{
				resolution = text + " entity id";
				return i;
			}
			if (!string.IsNullOrWhiteSpace(text2) && string.Equals(text3, text2, StringComparison.OrdinalIgnoreCase))
			{
				num = ((num < 0) ? i : num);
				if (TryReadBoolArrayElement(manager, "m_handCardsMarkedForReplace", i, out var value) && value != replace)
				{
					resolution = text + " card id and pending state";
					return i;
				}
			}
		}
		if (num >= 0)
		{
			resolution = text + " card id";
		}
		else if (list2.Count > 0)
		{
			resolution = $"{text} count={list.Count}, selected={selectedEntityId}/{text2}, " + "candidates=[" + string.Join(", ", list2.Take(8)) + "]";
		}
		return num;
	}

	private static List<object> MaterializeMulliganCards(object value)
	{
		if (!(value is IEnumerable enumerable) || value is string)
		{
			return null;
		}
		List<object> list = new List<object>();
		foreach (object item in enumerable)
		{
			list.Add(item);
		}
		return list;
	}

	private BridgeResponse SelectMulliganHero(BridgeRequest request)
	{
		GameObject gameObject = ResolveObject(Selector.From(ExtractObject(request.ArgumentsJson, "selector")));
		if (gameObject == null)
		{
			return BridgeResponse.Failure("Hero card object not found.");
		}
		Component component = FindCardComponent(gameObject);
		if (component == null)
		{
			return BridgeResponse.Failure("Hero Card component not found.");
		}
		object obj = InvokeNoArg(component, "GetEntity");
		if (obj == null)
		{
			return BridgeResponse.Failure("Hero Card.GetEntity() returned null.");
		}
		object obj2 = InvokeNoArg(obj, "GetEntityId");
		if (obj2 == null)
		{
			return BridgeResponse.Failure("Hero entity id is unavailable.");
		}
		int num = Convert.ToInt32(obj2, CultureInfo.InvariantCulture);
		Component component2 = FindMulliganManager();
		if (component2 == null)
		{
			return BridgeResponse.Failure("MulliganManager not found.");
		}
		object inputManager = GetInputManager();
		bool? flag = ((inputManager == null) ? ((bool?)null) : TryDoNetworkResponse(inputManager, obj, checkValidInput: true, wantDeckActionOption: false, wantDisguisedOption: false, out var methodName));
		if (((!flag) ?? true) && inputManager != null)
		{
			flag = TryDoNetworkResponse(inputManager, obj, checkValidInput: false, wantDeckActionOption: false, wantDisguisedOption: false, out methodName);
		}
		Type type = FindLoadedType("Network+MulliganChooseOneTentativeSelection") ?? FindLoadedType("Network.MulliganChooseOneTentativeSelection") ?? FindLoadedType("MulliganChooseOneTentativeSelection");
		if (type == null)
		{
			return BridgeResponse.Failure("Network.MulliganChooseOneTentativeSelection type not found.");
		}
		object selection = Activator.CreateInstance(type);
		type.GetProperty("EntityId")?.SetValue(selection, num, null);
		type.GetProperty("IsConfirmation")?.SetValue(selection, false, null);
		type.GetProperty("IsFromTeammate")?.SetValue(selection, false, null);
		MethodInfo methodInfo = component2.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
		{
			if (!string.Equals(item.Name, "OnMulliganChooseOneTentativeSelection", StringComparison.Ordinal))
			{
				return false;
			}
			ParameterInfo[] parameters = item.GetParameters();
			return parameters.Length == 1 && parameters[0].ParameterType.IsInstanceOfType(selection);
		});
		if (methodInfo == null)
		{
			return BridgeResponse.Failure("MulliganManager.OnMulliganChooseOneTentativeSelection(message) not found.");
		}
		methodInfo.Invoke(component2, new object[1] { selection });
		return BridgeResponse.Success(new
		{
			target = Describe(gameObject, includeComponents: false),
			component = component2.GetType().FullName,
			method = methodInfo.Name,
			entityId = num,
			networkAccepted = (flag ?? false)
		});
	}

	private BridgeResponse ConfirmMulliganHero(BridgeRequest request)
	{
		Component component = FindMulliganManager();
		if (component == null)
		{
			return BridgeResponse.Failure("MulliganManager not found.");
		}
		int selectedHeroEntityId = GetInt(request.ArgumentsJson, "entityId", 0);
		List<int> intArray = GetIntArray(request.ArgumentsJson, "keptEntityIds");
		bool flag = TrySubmitMulliganChoices(component, selectedHeroEntityId, intArray, out var details, out var error);
		if (flag)
		{
			bool localCleanupCompleted = TryInvokeSingleBoolArg(component, "AutomaticContinueMulligan", value: false);
			return BridgeResponse.Success(new
			{
				component = component.GetType().FullName,
				method = "Network.SendChoices+MulliganManager.AutomaticContinueMulligan",
				selectedHeroEntityId = selectedHeroEntityId,
				choicesSubmitted = flag,
				localCleanupCompleted = localCleanupCompleted,
				choiceDetails = details,
				choiceError = error
			});
		}
		MethodInfo methodInfo = component.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
		{
			if (!string.Equals(item.Name, "OnMulliganButtonReleased", StringComparison.Ordinal))
			{
				return false;
			}
			ParameterInfo[] parameters = item.GetParameters();
			return parameters.Length == 1 && string.Equals(parameters[0].ParameterType.Name, "UIEvent", StringComparison.Ordinal);
		});
		if (methodInfo == null)
		{
			return BridgeResponse.Failure("MulliganManager.OnMulliganButtonReleased(UIEvent) not found.");
		}
		methodInfo.Invoke(component, new object[1]);
		return BridgeResponse.Success(new
		{
			component = component.GetType().FullName,
			method = methodInfo.Name,
			selectedHeroEntityId = selectedHeroEntityId,
			choicesSubmitted = flag,
			choiceDetails = details,
			choiceError = error
		});
	}

	private BridgeResponse ConfirmFriendlyChoice(bool requireMagicItemDiscover)
	{
		Component component = FindSingletonComponent("ChoiceCardMgr");
		if (component == null)
		{
			return BridgeResponse.Failure("ChoiceCardMgr not found.");
		}
		if (requireMagicItemDiscover && !TryInvokeBool(component, "IsFriendlyMagicItemDiscover"))
		{
			return BridgeResponse.Failure("The current choice is not a trinket choice.");
		}
		GameObject[] array = ReadChoiceCardObjects(component).ToArray();
		if (array.Length == 0)
		{
			return BridgeResponse.Failure("No current friendly choice cards were found.");
		}
		MethodInfo methodInfo = component.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
		{
			if (!string.Equals(item.Name, "ConfirmChoiceButton_OnRelease", StringComparison.Ordinal))
			{
				return false;
			}
			ParameterInfo[] parameters = item.GetParameters();
			return parameters.Length == 1 && string.Equals(parameters[0].ParameterType.Name, "UIEvent", StringComparison.Ordinal);
		});
		if (methodInfo == null)
		{
			return BridgeResponse.Failure("ChoiceCardMgr.ConfirmChoiceButton_OnRelease(UIEvent) not found.");
		}
		methodInfo.Invoke(component, new object[1]);
		return BridgeResponse.Success(new
		{
			component = component.GetType().FullName,
			method = methodInfo.Name,
			choiceCardCount = array.Length
		});
	}

	private BridgeResponse DropCardOnHoverTarget(BridgeRequest request)
	{
		Selector selector = Selector.From(ExtractObject(request.ArgumentsJson, "cardSelector"));
		Selector selector2 = Selector.From(ExtractObject(request.ArgumentsJson, "targetSelector"));
		GameObject gameObject = ResolveObject(selector);
		if (gameObject == null)
		{
			return BridgeResponse.Failure("Card object not found.");
		}
		GameObject gameObject2 = ResolveObject(selector2);
		if (gameObject2 == null)
		{
			return BridgeResponse.Failure("Hover target object not found.");
		}
		Component card = FindCardComponent(gameObject);
		if (card == null)
		{
			return BridgeResponse.Failure("Card component not found.");
		}
		Component component = FindComponentByName(gameObject2, "MoveMinionHoverTarget") ?? FindComponentByName(gameObject2, "ZoneMoveMinionHoverTarget");
		if (component == null)
		{
			return BridgeResponse.Failure("MoveMinionHoverTarget component not found.");
		}
		MethodInfo methodInfo = component.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
		{
			if (!string.Equals(item.Name, "DropCardOnHoverTarget", StringComparison.Ordinal))
			{
				return false;
			}
			ParameterInfo[] parameters2 = item.GetParameters();
			return parameters2.Length == 1 && parameters2[0].ParameterType.IsInstanceOfType(card);
		});
		if (methodInfo == null)
		{
			return BridgeResponse.Failure("MoveMinionHoverTarget.DropCardOnHoverTarget(Card) not found.");
		}
		object[] parameters = new Component[1] { card };
		methodInfo.Invoke(component, parameters);
		return BridgeResponse.Success(new
		{
			card = Describe(gameObject, includeComponents: false),
			target = Describe(gameObject2, includeComponents: false),
			component = component.GetType().FullName,
			method = methodInfo.Name
		});
	}

	private BridgeResponse BuyBattlegroundsMinion(BridgeRequest request)
	{
		int num = GetInt(request.ArgumentsJson, "entityId", 0);
		string text = GetString(request.ArgumentsJson, "cardId") ?? "";
		int targetPosition = GetInt(request.ArgumentsJson, "position", 0);
		int preferredBuyEntityId = GetInt(request.ArgumentsJson, "buyEntityId", 0);
		GameObject gameObject = null;
		if (num <= 0 && string.IsNullOrWhiteSpace(text))
		{
			gameObject = ResolveObject(Selector.From(ExtractObject(request.ArgumentsJson, "selector")));
			if (gameObject == null)
			{
				return BridgeResponse.Failure("Target minion object not found.");
			}
			Component component = FindCardComponent(gameObject);
			if (component == null)
			{
				return BridgeResponse.Failure("Target minion Card component not found.");
			}
			num = ReadIntMember(InvokeNoArg(component, "GetEntity"), "GetEntityId", 0);
		}
		return SubmitBattlegroundsBuyOptionTarget(num, text, targetPosition, preferredBuyEntityId, gameObject);
	}

	private BridgeResponse SellBattlegroundsMinion(BridgeRequest request)
	{
		int num = GetInt(request.ArgumentsJson, "entityId", 0);
		int num2 = GetInt(request.ArgumentsJson, "sellHoverEntityId", 0);
		if (num <= 0)
		{
			return BridgeResponse.Failure("Sold minion entityId is required.");
		}
		if (num2 <= 0)
		{
			return BridgeResponse.Failure("Sell hover entityId is required.");
		}
		return SubmitOptionTarget(num, num2, null, "No battlegrounds sell option accepted target entity", null);
	}

	private BridgeResponse PlayBattlegroundsCardWithTarget(BridgeRequest request)
	{
		int num = GetInt(request.ArgumentsJson, "sourceEntityId", 0);
		int num2 = GetInt(request.ArgumentsJson, "targetEntityId", 0);
		if (num <= 0)
		{
			return BridgeResponse.Failure("Source card entityId is required.");
		}
		if (num2 <= 0)
		{
			return BridgeResponse.Failure("Target entityId is required.");
		}
		return SubmitOptionTarget(num2, num, null, "No battlegrounds play option accepted target entity", null);
	}

	private BridgeResponse BattlegroundsOptionAction(BridgeRequest request)
	{
		bool flag = GetBool(request.ArgumentsJson, "dryRun", defaultValue: false);
		string text = GetString(request.ArgumentsJson, "actionName") ?? "";
		int sourceEntityId = GetInt(request.ArgumentsJson, "sourceEntityId", 0);
		string sourceCardId = GetString(request.ArgumentsJson, "sourceCardId") ?? "";
		int sourcePosition = GetInt(request.ArgumentsJson, "sourcePosition", 0);
		int targetEntityId = GetInt(request.ArgumentsJson, "targetEntityId", 0);
		string targetCardId = GetString(request.ArgumentsJson, "targetCardId") ?? "";
		int targetPosition = GetInt(request.ArgumentsJson, "targetPosition", 0);
		int subOptionIndex = GetInt(request.ArgumentsJson, "subOptionIndex", -1);
		int subOptionEntityId = GetInt(request.ArgumentsJson, "subOptionEntityId", 0);
		string subOptionCardId = GetString(request.ArgumentsJson, "subOptionCardId") ?? "";
		int subOptionPosition = GetInt(request.ArgumentsJson, "subOptionPosition", 0);
		int num = GetInt(request.ArgumentsJson, "boardPosition", 0);
		if (sourceEntityId <= 0 && string.IsNullOrWhiteSpace(sourceCardId))
		{
			return BridgeResponse.Failure("Battlegrounds option source entityId or cardId is required.");
		}
		object gameState = GetGameState();
		if (gameState == null)
		{
			return BridgeResponse.Failure("GameState.Get() returned null.");
		}
		if (!(InvokeNoArg(InvokeNoArg(gameState, "GetOptionsPacket"), "get_List") is IEnumerable enumerable))
		{
			return BridgeResponse.Failure("GameState.GetOptionsPacket().List was not available.");
		}
		List<BattlegroundsOptionCandidate> candidates = new List<BattlegroundsOptionCandidate>();
		int num2 = -1;
		foreach (object item in enumerable)
		{
			num2++;
			if (item == null)
			{
				continue;
			}
			object obj = InvokeNoArg(item, "get_Main");
			int mainEntityId = ReadIntMember(obj, "get_ID", -1);
			object obj2 = ResolveOptionMainEntity(gameState, obj, mainEntityId);
			string mainCardId = ResolveOptionMainCardId(obj, obj2);
			List<BattlegroundsSubOptionCandidate> list = new List<BattlegroundsSubOptionCandidate>();
			int num3 = 0;
			if (InvokeNoArg(item, "get_Subs") is IEnumerable enumerable2)
			{
				foreach (object item2 in enumerable2)
				{
					int num4 = ReadIntMember(item2, "get_ID", -1);
					object obj3 = ResolveOptionMainEntity(gameState, item2, num4);
					object playErrorInfo = InvokeNoArg(item2, "get_PlayErrorInfo");
					list.Add(new BattlegroundsSubOptionCandidate
					{
						Index = num3++,
						Part = item2,
						EntityId = num4,
						CardId = ResolveOptionMainCardId(item2, obj3),
						ZonePosition = ReadIntMember(obj3, "GetZonePosition", 0),
						IsValid = IsPlayErrorInfoValid(playErrorInfo),
						PlayError = DescribePlayErrorInfo(playErrorInfo)
					});
				}
			}
			candidates.Add(new BattlegroundsOptionCandidate
			{
				Index = num2,
				Main = obj,
				OptionType = ReadIntMember(item, "get_Type", int.MinValue),
				MainEntityId = mainEntityId,
				MainCardId = mainCardId,
				ZonePosition = ReadIntMember(obj2, "GetZonePosition", 0),
				Zone = (InvokeNoArg(obj2, "GetZone")?.ToString() ?? ""),
				PlayerId = ReadIntMember(obj2, "GetControllerId", 0),
				IsMagnetic = (ReadEntityTagBool(obj2, "MODULAR") || ReadEntityTagBool(obj2, "MAGNETIC")),
				IsInteractableObject = TryInvokeBool(obj, "IsInteractableObject"),
				IsValid = TryInvokeBool(InvokeNoArg(obj, "get_PlayErrorInfo"), "IsValid"),
				PlayError = DescribePlayErrorInfo(InvokeNoArg(obj, "get_PlayErrorInfo")),
				SubOptions = list
			});
		}
		bool isActivateAction = string.Equals(text, "activate", StringComparison.OrdinalIgnoreCase);
		List<ResolvedBattlegroundsOptionCandidate> list2 = (from candidate in candidates
			where sourceEntityId > 0 && candidate.MainEntityId == sourceEntityId
			where !isActivateAction || (candidate.OptionType == 3 && candidate.IsInteractableObject && candidate.IsValid)
			select ResolveBattlegroundsOptionCandidate(candidate, candidates, targetEntityId, targetCardId, targetPosition, subOptionIndex, subOptionEntityId, subOptionCardId, subOptionPosition) into candidate
			where candidate != null
			select candidate).ToList();
		string sourceResolution = "entityId";
		if (list2.Count == 0 && !string.IsNullOrWhiteSpace(sourceCardId))
		{
			sourceResolution = "cardId";
			list2 = (from candidate in candidates
				where string.Equals(candidate.MainCardId, sourceCardId, StringComparison.OrdinalIgnoreCase)
				where !isActivateAction || (candidate.OptionType == 3 && candidate.IsInteractableObject && candidate.IsValid)
				select ResolveBattlegroundsOptionCandidate(candidate, candidates, targetEntityId, targetCardId, targetPosition, subOptionIndex, subOptionEntityId, subOptionCardId, subOptionPosition) into candidate
				where candidate != null
				select candidate).ToList();
			IGrouping<int, ResolvedBattlegroundsOptionCandidate>[] array = (from candidate in list2
				where candidate.Source.MainEntityId > 0
				group candidate by candidate.Source.MainEntityId).ToArray();
			if (array.Length > 1 && sourcePosition > 0)
			{
				IGrouping<int, ResolvedBattlegroundsOptionCandidate>[] array2 = array.Where((IGrouping<int, ResolvedBattlegroundsOptionCandidate> group) => group.Any((ResolvedBattlegroundsOptionCandidate candidate) => candidate.Source.ZonePosition == sourcePosition)).ToArray();
				if (array2.Length == 1)
				{
					list2 = array2[0].ToList();
					array = array2;
					sourceResolution = "cardId+zonePosition";
				}
			}
			if (array.Length > 1)
			{
				return BridgeResponse.Failure("Battlegrounds source cardId " + sourceCardId + " matched multiple current entities.", new
				{
					sourceEntityId = sourceEntityId,
					sourceCardId = sourceCardId,
					sourcePosition = sourcePosition,
					targetEntityId = targetEntityId,
					targetCardId = targetCardId,
					targetPosition = targetPosition,
					subOptionIndex = subOptionIndex,
					subOptionEntityId = subOptionEntityId,
					subOptionCardId = subOptionCardId,
					subOptionPosition = subOptionPosition,
					candidates = DescribeBattlegroundsOptionCandidates(candidates, sourceEntityId, sourceCardId, targetEntityId)
				});
			}
		}
		if (list2.Count == 0 && string.Equals(text, "play", StringComparison.OrdinalIgnoreCase))
		{
			ResolvedBattlegroundsOptionCandidate resolvedBattlegroundsOptionCandidate = ResolveMagneticPositionCandidate(candidates, sourceEntityId, sourceCardId, sourcePosition, targetEntityId, targetCardId, targetPosition);
			if (resolvedBattlegroundsOptionCandidate != null)
			{
				list2.Add(resolvedBattlegroundsOptionCandidate);
				sourceResolution = ((resolvedBattlegroundsOptionCandidate.Source.MainEntityId == sourceEntityId) ? "entityId+magnetic" : "cardId+zonePosition+magnetic");
			}
		}
		ResolvedBattlegroundsOptionCandidate resolvedBattlegroundsOptionCandidate2 = list2.FirstOrDefault();
		if (resolvedBattlegroundsOptionCandidate2 == null)
		{
			return BridgeResponse.Failure($"No battlegrounds option matched source {sourceEntityId}/{sourceCardId} " + $"and target {targetEntityId}/{targetCardId}.", new
			{
				sourceEntityId = sourceEntityId,
				sourceCardId = sourceCardId,
				sourcePosition = sourcePosition,
				targetEntityId = targetEntityId,
				targetCardId = targetCardId,
				targetPosition = targetPosition,
				subOptionEntityId = subOptionEntityId,
				subOptionCardId = subOptionCardId,
				subOptionPosition = subOptionPosition,
				subOptionIndex = subOptionIndex,
				boardPosition = num,
				candidates = DescribeBattlegroundsOptionCandidates(candidates, sourceEntityId, sourceCardId, targetEntityId)
			});
		}
		int num5 = ((resolvedBattlegroundsOptionCandidate2.BoardPosition > 0) ? resolvedBattlegroundsOptionCandidate2.BoardPosition : num);
		if (flag)
		{
			return BridgeResponse.Success(new
			{
				accepted = true,
				submitted = false,
				dryRun = true,
				optionIndex = resolvedBattlegroundsOptionCandidate2.Source.Index,
				requestedSourceEntityId = sourceEntityId,
				sourceEntityId = resolvedBattlegroundsOptionCandidate2.Source.MainEntityId,
				sourceCardId = resolvedBattlegroundsOptionCandidate2.Source.MainCardId,
				sourceResolution = sourceResolution,
				requestedTargetEntityId = targetEntityId,
				targetEntityId = resolvedBattlegroundsOptionCandidate2.TargetEntityId,
				targetCardId = targetCardId,
				targetResolution = resolvedBattlegroundsOptionCandidate2.TargetResolution,
				subOptionIndex = resolvedBattlegroundsOptionCandidate2.SubOptionIndex,
				subOptionEntityId = (resolvedBattlegroundsOptionCandidate2.SubOption?.EntityId ?? 0),
				subOptionCardId = (resolvedBattlegroundsOptionCandidate2.SubOption?.CardId ?? ""),
				boardPosition = num5,
				candidates = DescribeBattlegroundsOptionCandidates(candidates, sourceEntityId, sourceCardId, targetEntityId)
			});
		}
		if (!InvokeIntArg(gameState, "SetSelectedOption", resolvedBattlegroundsOptionCandidate2.Source.Index))
		{
			return BridgeResponse.Failure("GameState.SetSelectedOption(int) not found.");
		}
		if (resolvedBattlegroundsOptionCandidate2.SubOptionIndex >= 0 && !InvokeIntArg(gameState, "SetSelectedSubOption", resolvedBattlegroundsOptionCandidate2.SubOptionIndex))
		{
			return BridgeResponse.Failure("GameState.SetSelectedSubOption(int) not found.");
		}
		if (resolvedBattlegroundsOptionCandidate2.TargetEntityId > 0 && !InvokeIntArg(gameState, "SetSelectedOptionTarget", resolvedBattlegroundsOptionCandidate2.TargetEntityId))
		{
			return BridgeResponse.Failure("GameState.SetSelectedOptionTarget(int) not found.");
		}
		if (num5 > 0 && !InvokeIntArg(gameState, "SetSelectedOptionPosition", num5))
		{
			return BridgeResponse.Failure("GameState.SetSelectedOptionPosition(int) not found.");
		}
		SendOptionWithProcessUserUi(gameState, resolvedBattlegroundsOptionCandidate2.Source.MainEntityId, resolvedBattlegroundsOptionCandidate2.TargetEntityId, string.Equals(resolvedBattlegroundsOptionCandidate2.Source.Zone, "HAND", StringComparison.OrdinalIgnoreCase), string.IsNullOrWhiteSpace(text) ? "battlegroundsOptionAction" : text);
		return BridgeResponse.Success(new
		{
			accepted = true,
			submitted = true,
			optionIndex = resolvedBattlegroundsOptionCandidate2.Source.Index,
			requestedSourceEntityId = sourceEntityId,
			sourceEntityId = resolvedBattlegroundsOptionCandidate2.Source.MainEntityId,
			sourceCardId = resolvedBattlegroundsOptionCandidate2.Source.MainCardId,
			sourceResolution = sourceResolution,
			requestedTargetEntityId = targetEntityId,
			targetEntityId = resolvedBattlegroundsOptionCandidate2.TargetEntityId,
			targetCardId = targetCardId,
			targetResolution = resolvedBattlegroundsOptionCandidate2.TargetResolution,
			subOptionIndex = resolvedBattlegroundsOptionCandidate2.SubOptionIndex,
			subOptionEntityId = (resolvedBattlegroundsOptionCandidate2.SubOption?.EntityId ?? 0),
			subOptionCardId = (resolvedBattlegroundsOptionCandidate2.SubOption?.CardId ?? ""),
			boardPosition = num5,
			method = "GameState.SetSelectedOption(+SubOption+Target+Position)+SendOption()",
			candidates = DescribeBattlegroundsOptionCandidates(candidates, sourceEntityId, sourceCardId, targetEntityId)
		});
	}

	private static ResolvedBattlegroundsOptionCandidate ResolveBattlegroundsOptionCandidate(BattlegroundsOptionCandidate source, IReadOnlyList<BattlegroundsOptionCandidate> candidates, int requestedTargetEntityId, string targetCardId, int targetPosition, int requestedSubOptionIndex, int requestedSubOptionEntityId, string subOptionCardId, int subOptionPosition)
	{
		BattlegroundsSubOptionCandidate battlegroundsSubOptionCandidate = null;
		if (requestedSubOptionIndex >= 0 || requestedSubOptionEntityId > 0 || !string.IsNullOrWhiteSpace(subOptionCardId))
		{
			BattlegroundsSubOptionCandidate[] matchingSubOptions;
			if (string.IsNullOrWhiteSpace(subOptionCardId))
			{
				matchingSubOptions = ((requestedSubOptionEntityId > 0) ? source.SubOptions.Where((BattlegroundsSubOptionCandidate candidate) => candidate.EntityId == requestedSubOptionEntityId).ToArray() : source.SubOptions.Where((BattlegroundsSubOptionCandidate candidate) => candidate.Index == requestedSubOptionIndex).ToArray());
			}
			else
			{
				matchingSubOptions = source.SubOptions.Where((BattlegroundsSubOptionCandidate candidate) => string.Equals(candidate.CardId, subOptionCardId, StringComparison.OrdinalIgnoreCase)).ToArray();
			}
			if (matchingSubOptions.Length > 1 && subOptionPosition > 0)
			{
				matchingSubOptions = source.SubOptions.Where((BattlegroundsSubOptionCandidate candidate) => Enumerable.Contains(matchingSubOptions, candidate) && candidate.ZonePosition == subOptionPosition).ToArray();
			}
			if (matchingSubOptions.Length != 1)
			{
				return null;
			}
			battlegroundsSubOptionCandidate = matchingSubOptions[0];
			if (!battlegroundsSubOptionCandidate.IsValid)
			{
				return null;
			}
		}
		object selectedOptionPart = battlegroundsSubOptionCandidate?.Part ?? source.Main;
		if (requestedTargetEntityId <= 0 && string.IsNullOrWhiteSpace(targetCardId))
		{
			return new ResolvedBattlegroundsOptionCandidate
			{
				Source = source,
				SubOption = battlegroundsSubOptionCandidate,
				SubOptionIndex = (battlegroundsSubOptionCandidate?.Index ?? (-1)),
				TargetEntityId = 0,
				TargetResolution = "none"
			};
		}
		if (requestedTargetEntityId > 0 && TryInvokeIntArgBool(selectedOptionPart, "IsValidTarget", requestedTargetEntityId))
		{
			return new ResolvedBattlegroundsOptionCandidate
			{
				Source = source,
				SubOption = battlegroundsSubOptionCandidate,
				SubOptionIndex = (battlegroundsSubOptionCandidate?.Index ?? (-1)),
				TargetEntityId = requestedTargetEntityId,
				TargetResolution = ((battlegroundsSubOptionCandidate == null) ? "entityId" : "subOption+entityId")
			};
		}
		if (string.IsNullOrWhiteSpace(targetCardId))
		{
			return null;
		}
		BattlegroundsOptionCandidate[] array = (from candidate in candidates
			where candidate.MainEntityId > 0
			where string.Equals(candidate.MainCardId, targetCardId, StringComparison.OrdinalIgnoreCase)
			where TryInvokeIntArgBool(selectedOptionPart, "IsValidTarget", candidate.MainEntityId)
			group candidate by candidate.MainEntityId into @group
			select @group.First()).ToArray();
		if (array.Length > 1 && targetPosition > 0)
		{
			array = array.Where((BattlegroundsOptionCandidate candidate) => candidate.ZonePosition == targetPosition).ToArray();
		}
		if (array.Length != 1)
		{
			return null;
		}
		return new ResolvedBattlegroundsOptionCandidate
		{
			Source = source,
			SubOption = battlegroundsSubOptionCandidate,
			SubOptionIndex = (battlegroundsSubOptionCandidate?.Index ?? (-1)),
			TargetEntityId = array[0].MainEntityId,
			TargetResolution = ((battlegroundsSubOptionCandidate == null) ? "" : "subOption+") + ((targetPosition > 0) ? "cardId+zonePosition" : "cardId")
		};
	}

	private static ResolvedBattlegroundsOptionCandidate ResolveMagneticPositionCandidate(IReadOnlyList<BattlegroundsOptionCandidate> candidates, int requestedSourceEntityId, string sourceCardId, int sourcePosition, int requestedTargetEntityId, string targetCardId, int targetPosition)
	{
		BattlegroundsOptionCandidate[] array = (from candidate in candidates
			where candidate.IsMagnetic
			where requestedSourceEntityId > 0 && candidate.MainEntityId == requestedSourceEntityId
			select candidate).ToArray();
		if (array.Length == 0 && !string.IsNullOrWhiteSpace(sourceCardId))
		{
			array = (from candidate in candidates
				where candidate.IsMagnetic
				where string.Equals(candidate.MainCardId, sourceCardId, StringComparison.OrdinalIgnoreCase)
				select candidate).ToArray();
			IGrouping<int, BattlegroundsOptionCandidate>[] array2 = (from candidate in array
				where candidate.MainEntityId > 0
				group candidate by candidate.MainEntityId).ToArray();
			if (array2.Length > 1 && sourcePosition > 0)
			{
				IGrouping<int, BattlegroundsOptionCandidate>[] array3 = array2.Where((IGrouping<int, BattlegroundsOptionCandidate> group) => group.Any((BattlegroundsOptionCandidate candidate) => candidate.ZonePosition == sourcePosition)).ToArray();
				if (array3.Length == 1)
				{
					array = array3[0].ToArray();
				}
			}
		}
		BattlegroundsOptionCandidate[] array4 = (from candidate in array
			group candidate by candidate.MainEntityId into @group
			select @group.First()).ToArray();
		if (array4.Length != 1)
		{
			return null;
		}
		BattlegroundsOptionCandidate source = array4[0];
		BattlegroundsOptionCandidate[] array5 = (from candidate in candidates
			where candidate.MainEntityId > 0
			where string.Equals(candidate.Zone, "PLAY", StringComparison.OrdinalIgnoreCase)
			where source.PlayerId <= 0 || candidate.PlayerId == source.PlayerId
			where requestedTargetEntityId > 0 && candidate.MainEntityId == requestedTargetEntityId
			select candidate).ToArray();
		string targetResolution = "entityId+magnetic-boardPosition";
		if (array5.Length == 0 && !string.IsNullOrWhiteSpace(targetCardId))
		{
			array5 = (from candidate in candidates
				where candidate.MainEntityId > 0
				where string.Equals(candidate.Zone, "PLAY", StringComparison.OrdinalIgnoreCase)
				where source.PlayerId <= 0 || candidate.PlayerId == source.PlayerId
				where string.Equals(candidate.MainCardId, targetCardId, StringComparison.OrdinalIgnoreCase)
				select candidate).ToArray();
			if (array5.Length > 1 && targetPosition > 0)
			{
				array5 = array5.Where((BattlegroundsOptionCandidate candidate) => candidate.ZonePosition == targetPosition).ToArray();
			}
			targetResolution = ((targetPosition > 0) ? "cardId+zonePosition+magnetic-boardPosition" : "cardId+magnetic-boardPosition");
		}
		BattlegroundsOptionCandidate[] array6 = (from candidate in array5
			group candidate by candidate.MainEntityId into @group
			select @group.First()).ToArray();
		if (array6.Length != 1 || array6[0].ZonePosition <= 0)
		{
			return null;
		}
		BattlegroundsOptionCandidate battlegroundsOptionCandidate = array6[0];
		return new ResolvedBattlegroundsOptionCandidate
		{
			Source = source,
			TargetEntityId = 0,
			TargetResolution = targetResolution,
			BoardPosition = battlegroundsOptionCandidate.ZonePosition
		};
	}

	private static object[] DescribeBattlegroundsOptionCandidates(IEnumerable<BattlegroundsOptionCandidate> candidates, int sourceEntityId, string sourceCardId, int targetEntityId)
	{
		return candidates.Take(32).Select((Func<BattlegroundsOptionCandidate, object>)((BattlegroundsOptionCandidate candidate) => new
		{
			index = candidate.Index,
			type = candidate.OptionType,
			mainEntityId = candidate.MainEntityId,
			mainCardId = candidate.MainCardId,
			zonePosition = candidate.ZonePosition,
			zone = candidate.Zone,
			playerId = candidate.PlayerId,
			magnetic = candidate.IsMagnetic,
			interactableObject = candidate.IsInteractableObject,
			valid = candidate.IsValid,
			sourceEntityMatches = (sourceEntityId > 0 && candidate.MainEntityId == sourceEntityId),
			sourceCardMatches = (!string.IsNullOrWhiteSpace(sourceCardId) && string.Equals(candidate.MainCardId, sourceCardId, StringComparison.OrdinalIgnoreCase)),
			targetEntityId = targetEntityId,
			targetValid = (targetEntityId <= 0 || TryInvokeIntArgBool(candidate.Main, "IsValidTarget", targetEntityId)),
			playError = candidate.PlayError,
			subOptions = candidate.SubOptions.Select((BattlegroundsSubOptionCandidate subOption) => new
			{
				index = subOption.Index,
				entityId = subOption.EntityId,
				cardId = subOption.CardId,
				zonePosition = subOption.ZonePosition,
				targetValid = (targetEntityId <= 0 || TryInvokeIntArgBool(subOption.Part, "IsValidTarget", targetEntityId)),
				playError = subOption.PlayError
			}).ToArray()
		})).ToArray();
	}

	private BridgeResponse ReorderBattlegroundsBoard(BridgeRequest request)
	{
		int num = GetInt(request.ArgumentsJson, "entityId", 0);
		int num2 = GetInt(request.ArgumentsJson, "boardPosition", 0);
		bool flag = GetBool(request.ArgumentsJson, "allowUncheckedFinalRecruitSubmission", defaultValue: false);
		if (num <= 0)
		{
			return BridgeResponse.Failure("Reordered minion entityId is required.");
		}
		if (num2 <= 0)
		{
			return BridgeResponse.Failure("Reordered minion boardPosition must be one-based.");
		}
		object gameState = GetGameState();
		if (gameState == null)
		{
			return BridgeResponse.Failure("GameState.Get() returned null.");
		}
		object obj = InvokeIntArgObject(gameState, "GetEntity", num) ?? InvokeIntArgObject(gameState, "GetEntityByID", num);
		if (obj == null)
		{
			return BridgeResponse.Failure($"Battlegrounds board entity {num} was not found.");
		}
		string text = InvokeNoArg(obj, "GetZone")?.ToString() ?? "";
		int num3 = ReadIntMember(obj, "GetZonePosition", 0);
		if (!string.Equals(text, "PLAY", StringComparison.OrdinalIgnoreCase) || num3 <= 0)
		{
			return BridgeResponse.Failure($"Entity {num} is not a current board card ({text}/{num3}).");
		}
		IEnumerable enumerable = InvokeNoArg(InvokeNoArg(gameState, "GetOptionsPacket"), "get_List") as IEnumerable;
		bool flag2 = enumerable != null;
		if (!flag2 && !flag)
		{
			return BridgeResponse.Failure("Battlegrounds board move options are unavailable.");
		}
		List<object> list = new List<object>();
		int num4 = -1;
		int num5 = -1;
		foreach (object item in enumerable ?? Array.Empty<object>())
		{
			num5++;
			if (item != null)
			{
				int num6 = ReadIntMember(item, "get_Type", int.MinValue);
				string text2 = InvokeNoArg(item, "get_Type")?.ToString() ?? "";
				object instance = InvokeNoArg(item, "get_Main");
				int num7 = ReadIntMember(instance, "get_ID", -1);
				list.Add(new
				{
					index = num5,
					optionType = num6,
					optionTypeName = text2,
					mainEntityId = num7,
					heldEntityId = num,
					sourceMatches = (num7 == num),
					playError = DescribePlayErrorInfo(InvokeNoArg(instance, "get_PlayErrorInfo"))
				});
				if (num7 == num && (num6 == 3 || string.Equals(text2, "POWER", StringComparison.OrdinalIgnoreCase)))
				{
					num4 = num5;
					break;
				}
			}
		}
		if (flag2 && num4 < 0)
		{
			return BridgeResponse.Failure($"No POWER option belongs to board entity {num}.", new
			{
				heldEntityId = num,
				boardPosition = num2,
				currentBoardPosition = num3,
				candidates = list.Take(32).ToArray()
			});
		}
		if (!InvokeIntArg(gameState, "SetSelectedOptionPosition", num2))
		{
			return BridgeResponse.Failure("GameState.SetSelectedOptionPosition(int) not found.");
		}
		object inputManager = GetInputManager();
		string methodName = "";
		bool checkedValidInput = true;
		bool? flag3 = ((inputManager == null) ? ((bool?)null) : TryDoNetworkResponse(inputManager, obj, checkValidInput: true, wantDeckActionOption: false, wantDisguisedOption: false, out methodName));
		if (((!flag3) ?? true) && inputManager != null && (num4 >= 0 || (!flag2 & flag)))
		{
			checkedValidInput = false;
			flag3 = TryDoNetworkResponse(inputManager, obj, checkValidInput: false, wantDeckActionOption: false, wantDisguisedOption: false, out methodName);
		}
		if ((!flag3) ?? true)
		{
			InvokeIntArg(gameState, "SetSelectedOptionPosition", 0);
			return BridgeResponse.Failure($"InputManager rejected board move {num} -> {num2}.", new
			{
				heldEntityId = num,
				boardPosition = num2,
				currentBoardPosition = num3,
				accepted = flag3,
				methodName = methodName,
				optionsAvailable = flag2,
				checkedValidInput = checkedValidInput,
				optionIndex = num4,
				candidates = list.Take(32).ToArray()
			});
		}
		return BridgeResponse.Success(new
		{
			accepted = true,
			submitted = true,
			optionIndex = num4,
			heldEntityId = num,
			currentBoardPosition = num3,
			requestedBoardPosition = num2,
			optionsAvailable = flag2,
			checkedValidInput = checkedValidInput,
			method = "GameState.SetSelectedOptionPosition+InputManager." + methodName,
			candidates = list.Take(32).ToArray()
		});
	}

	private static string ResolveOptionMainCardId(object gameState, object main, int mainEntityId)
	{
		return ResolveOptionMainCardId(main, ResolveOptionMainEntity(gameState, main, mainEntityId));
	}

	private static object ResolveOptionMainEntity(object gameState, object main, int mainEntityId)
	{
		object obj = InvokeFirstNoArg(main, "get_Entity", "GetEntity");
		if (obj == null && mainEntityId > 0)
		{
			obj = InvokeIntArgObject(gameState, "GetEntity", mainEntityId) ?? InvokeIntArgObject(gameState, "GetEntityByID", mainEntityId);
		}
		return obj;
	}

	private static string ResolveOptionMainCardId(object main, object entity)
	{
		string text = InvokeFirstNoArg(main, "get_CardId", "GetCardId")?.ToString();
		if (!string.IsNullOrWhiteSpace(text))
		{
			return text;
		}
		return InvokeFirstNoArg(entity, "GetCardId", "get_CardId")?.ToString() ?? "";
	}

	private static int ResolveOptionMainZonePosition(object gameState, object main, int mainEntityId)
	{
		object obj = InvokeFirstNoArg(main, "get_Entity", "GetEntity");
		if (obj == null && mainEntityId > 0)
		{
			obj = InvokeIntArgObject(gameState, "GetEntity", mainEntityId) ?? InvokeIntArgObject(gameState, "GetEntityByID", mainEntityId);
		}
		return ReadIntMember(obj, "GetZonePosition", 0);
	}

	private static bool IsHandEntity(object entity)
	{
		return string.Equals(InvokeNoArg(entity, "GetZone")?.ToString(), "HAND", StringComparison.OrdinalIgnoreCase);
	}

	private static bool IsDirectConstructedAttackOption(object gameState, object option, object main, object sourceEntity, int targetEntityId, int subOptionIndex, int boardPosition)
	{
		if (gameState == null || option == null || main == null || sourceEntity == null || targetEntityId <= 0 || subOptionIndex >= 0 || boardPosition != 0 || ReadIntMember(option, "get_Type", int.MinValue) != 3 || ReadIntMember(main, "get_PowerKeyword", int.MinValue) != 0 || !string.Equals(InvokeNoArg(sourceEntity, "GetZone")?.ToString(), "PLAY", StringComparison.OrdinalIgnoreCase) || (!TryInvokeBool(sourceEntity, "IsMinion") && !TryInvokeBool(sourceEntity, "IsHero")))
		{
			return false;
		}
		if (InvokeNoArg(option, "get_Subs") is IEnumerable enumerable)
		{
			{
				IEnumerator enumerator = enumerable.GetEnumerator();
				try
				{
					if (enumerator.MoveNext())
					{
						_ = enumerator.Current;
						return false;
					}
				}
				finally
				{
					IDisposable disposable = enumerator as IDisposable;
					if (disposable != null)
					{
						disposable.Dispose();
					}
				}
			}
		}
		object instance = InvokeIntArgObject(gameState, "GetEntity", targetEntityId) ?? InvokeIntArgObject(gameState, "GetEntityByID", targetEntityId);
		int num = ReadIntMember(sourceEntity, "GetControllerId", 0);
		int num2 = ReadIntMember(instance, "GetControllerId", 0);
		if (num > 0 && num2 > 0)
		{
			return num != num2;
		}
		return true;
	}

	private static int ReadUserUiEntityId(object entity)
	{
		return ReadIntMember(entity, "GetEntityId", ReadIntMember(entity, "get_ID", 0));
	}

	private static void SendOptionWithProcessUserUi(object gameState, int sourceEntityId, int targetEntityId, bool holdSource, string action, bool trackAttackCandidate = false)
	{
		ProcessScopedUserUiExecution.BeginAction(sourceEntityId, targetEntityId, holdSource, action);
		try
		{
			long token = (trackAttackCandidate ? AttackInputMethodCorrection.RegisterPendingConstructedOption(sourceEntityId, targetEntityId, holdSource) : 0L);
			try
			{
				InvokeNoArg(gameState, "SendOption");
			}
			catch
			{
				AttackInputMethodCorrection.CancelPendingConstructedOption(token);
				throw;
			}
		}
		finally
		{
			ProcessScopedUserUiExecution.CompleteAction(action);
		}
	}

	private BridgeResponse SubmitOptionTarget(int heldEntityId, int? requiredMainEntityId, int? optionType, string failurePrefix, GameObject targetObject, bool trackAttackCandidate = false)
	{
		if (heldEntityId <= 0)
		{
			return BridgeResponse.Failure("Target entityId is required.");
		}
		object gameState = GetGameState();
		if (gameState == null)
		{
			return BridgeResponse.Failure("GameState.Get() returned null.");
		}
		if (!(InvokeNoArg(InvokeNoArg(gameState, "GetOptionsPacket"), "get_List") is IEnumerable enumerable))
		{
			return BridgeResponse.Failure("GameState.GetOptionsPacket().List was not available.");
		}
		List<object> list = new List<object>();
		int num = -1;
		int num2 = -1;
		object option = null;
		object main = null;
		int num3 = 0;
		foreach (object item in enumerable)
		{
			int num4 = ReadIntMember(item, "get_Type", int.MinValue);
			if (optionType.HasValue && num4 != optionType.Value)
			{
				num3++;
				continue;
			}
			object obj = InvokeNoArg(item, "get_Main");
			int num5 = ReadIntMember(obj, "get_ID", -1);
			bool flag = !requiredMainEntityId.HasValue || num5 == requiredMainEntityId.Value;
			bool flag2 = flag && TryInvokeIntArgBool(obj, "IsValidTarget", heldEntityId);
			object playError = DescribePlayErrorInfo(InvokeNoArg(obj, "get_PlayErrorInfo"));
			list.Add(new
			{
				index = num3,
				type = num4,
				mainEntityId = num5,
				requiredMainEntityId = requiredMainEntityId,
				mainMatches = flag,
				validTarget = flag2,
				playError = playError
			});
			if (flag2 && num < 0)
			{
				num = num3;
				num2 = num5;
				option = item;
				main = obj;
			}
			num3++;
		}
		if (num < 0)
		{
			return BridgeResponse.Failure($"{failurePrefix} {heldEntityId}.", new
			{
				targetEntityId = heldEntityId,
				requiredMainEntityId = requiredMainEntityId,
				optionType = optionType,
				target = ((targetObject == null) ? null : Describe(targetObject, includeComponents: false)),
				candidates = list.Take(16).ToArray()
			});
		}
		if (!InvokeIntArg(gameState, "SetSelectedOption", num))
		{
			return BridgeResponse.Failure("GameState.SetSelectedOption(int) not found.");
		}
		if (!InvokeIntArg(gameState, "SetSelectedOptionTarget", heldEntityId))
		{
			return BridgeResponse.Failure("GameState.SetSelectedOptionTarget(int) not found.");
		}
		object obj2 = InvokeIntArgObject(gameState, "GetEntity", num2) ?? InvokeIntArgObject(gameState, "GetEntityByID", num2);
		bool trackAttackCandidate2 = trackAttackCandidate && IsDirectConstructedAttackOption(gameState, option, main, obj2, heldEntityId, -1, 0);
		SendOptionWithProcessUserUi(gameState, num2, heldEntityId, IsHandEntity(obj2), "optionTarget", trackAttackCandidate2);
		return BridgeResponse.Success(new
		{
			accepted = true,
			submitted = true,
			targetEntityId = heldEntityId,
			requiredMainEntityId = requiredMainEntityId,
			optionType = optionType,
			target = ((targetObject == null) ? null : Describe(targetObject, includeComponents: false)),
			optionIndex = num,
			mainEntityId = num2,
			candidates = list.Take(16).ToArray()
		});
	}

	private BridgeResponse SubmitBattlegroundsBuyOptionTarget(int targetEntityId, string targetCardId, int targetPosition, int preferredBuyEntityId, GameObject targetObject)
	{
		if (targetEntityId <= 0 && string.IsNullOrWhiteSpace(targetCardId))
		{
			return BridgeResponse.Failure("Battlegrounds buy target entityId or cardId is required.");
		}
		object gameState = GetGameState();
		if (gameState == null)
		{
			return BridgeResponse.Failure("GameState.Get() returned null.");
		}
		if (!(InvokeNoArg(InvokeNoArg(gameState, "GetOptionsPacket"), "get_List") is IEnumerable enumerable))
		{
			return BridgeResponse.Failure("GameState.GetOptionsPacket().List was not available.");
		}
		List<object> list = new List<object>();
		List<Tuple<int, int, string, object>> list2 = new List<Tuple<int, int, string, object>>();
		int num = -1;
		foreach (object item in enumerable)
		{
			num++;
			if (item != null)
			{
				object obj = InvokeNoArg(item, "get_Main");
				int num2 = ReadIntMember(obj, "get_ID", -1);
				string text = ResolveOptionMainCardId(gameState, obj, num2);
				bool flag = text.StartsWith("TB_BaconShop_DragBuy", StringComparison.OrdinalIgnoreCase);
				bool flag2 = flag && targetEntityId > 0 && TryInvokeIntArgBool(obj, "IsValidTarget", targetEntityId);
				list.Add(new
				{
					index = num,
					type = ReadIntMember(item, "get_Type", int.MinValue),
					mainEntityId = num2,
					mainCardId = text,
					preferredBuyEntityId = preferredBuyEntityId,
					preferred = (preferredBuyEntityId > 0 && num2 == preferredBuyEntityId),
					isBuyOverlay = flag,
					targetEntityId = targetEntityId,
					validTarget = flag2,
					playError = DescribePlayErrorInfo(InvokeNoArg(obj, "get_PlayErrorInfo"))
				});
				if (flag2)
				{
					list2.Add(Tuple.Create(num, num2, text, obj));
				}
				else if (flag)
				{
					list2.Add(Tuple.Create(num, num2, text, obj));
				}
			}
		}
		int resolvedTargetEntityId = ((targetEntityId > 0 && list2.Any((Tuple<int, int, string, object> item) => TryInvokeIntArgBool(item.Item4, "IsValidTarget", targetEntityId))) ? targetEntityId : 0);
		string targetResolution = ((resolvedTargetEntityId > 0) ? "entityId" : "none");
		List<object> list3 = new List<object>();
		if (resolvedTargetEntityId <= 0 && !string.IsNullOrWhiteSpace(targetCardId))
		{
			List<Tuple<int, int, string>> list4 = new List<Tuple<int, int, string>>();
			if (InvokeNoArg(InvokeNoArg(gameState, "GetEntityMap"), "get_Values") is IEnumerable enumerable2)
			{
				foreach (object item2 in enumerable2)
				{
					if (item2 == null)
					{
						continue;
					}
					string text2 = InvokeFirstNoArg(item2, "GetCardId", "get_CardId")?.ToString() ?? "";
					if (string.Equals(text2, targetCardId, StringComparison.OrdinalIgnoreCase))
					{
						int entityId = ReadIntMember(item2, "GetEntityId", 0);
						int num3 = ReadIntMember(item2, "GetZonePosition", 0);
						string text3 = InvokeNoArg(item2, "GetZone")?.ToString() ?? "";
						bool flag3 = entityId > 0 && list2.Any((Tuple<int, int, string, object> item) => TryInvokeIntArgBool(item.Item4, "IsValidTarget", entityId));
						list3.Add(new
						{
							entityId = entityId,
							cardId = text2,
							zonePosition = num3,
							zone = text3,
							acceptedByBuy = flag3
						});
						if (flag3)
						{
							list4.Add(Tuple.Create(entityId, num3, text3));
						}
					}
				}
			}
			Tuple<int, int, string>[] array = (from item in list4
				group item by item.Item1 into @group
				select @group.First()).ToArray();
			if (array.Length > 1 && targetPosition > 0)
			{
				array = array.Where((Tuple<int, int, string> item) => item.Item2 == targetPosition).ToArray();
			}
			if (array.Length == 1)
			{
				resolvedTargetEntityId = array[0].Item1;
				targetResolution = ((targetPosition > 0) ? "cardId+zonePosition+DragBuy" : "cardId+DragBuy");
			}
		}
		Tuple<int, int, string, object> tuple = (from item in list2.Where((Tuple<int, int, string, object> item) => resolvedTargetEntityId > 0 && TryInvokeIntArgBool(item.Item4, "IsValidTarget", resolvedTargetEntityId)).ToArray()
			orderby preferredBuyEntityId > 0 && item.Item2 == preferredBuyEntityId descending
			select item).FirstOrDefault();
		if (tuple == null)
		{
			return BridgeResponse.Failure($"No DragBuy option accepted target {targetEntityId}/{targetCardId}/{targetPosition}.", new
			{
				targetEntityId = targetEntityId,
				targetCardId = targetCardId,
				targetPosition = targetPosition,
				resolvedTargetEntityId = resolvedTargetEntityId,
				targetResolution = targetResolution,
				preferredBuyEntityId = preferredBuyEntityId,
				target = ((targetObject == null) ? null : Describe(targetObject, includeComponents: false)),
				targetCandidates = list3.Take(32).ToArray(),
				candidates = list.Take(32).ToArray()
			});
		}
		if (!InvokeIntArg(gameState, "SetSelectedOption", tuple.Item1))
		{
			return BridgeResponse.Failure("GameState.SetSelectedOption(int) not found.");
		}
		if (!InvokeIntArg(gameState, "SetSelectedOptionTarget", resolvedTargetEntityId))
		{
			return BridgeResponse.Failure("GameState.SetSelectedOptionTarget(int) not found.");
		}
		SendOptionWithProcessUserUi(gameState, resolvedTargetEntityId, 0, holdSource: true, "battlegroundsBuy");
		return BridgeResponse.Success(new
		{
			accepted = true,
			submitted = true,
			requestedTargetEntityId = targetEntityId,
			targetEntityId = resolvedTargetEntityId,
			targetCardId = targetCardId,
			targetPosition = targetPosition,
			targetResolution = targetResolution,
			preferredBuyEntityId = preferredBuyEntityId,
			optionIndex = tuple.Item1,
			mainEntityId = tuple.Item2,
			mainCardId = tuple.Item3,
			method = "GameState.SetSelectedOption(DragBuy)+Target+SendOption()",
			candidates = list.Take(32).ToArray()
		});
	}

	private BridgeResponse DismissStartScreen(BridgeRequest request)
	{
		bool flag = GetBool(request.ArgumentsJson, "dryRun", defaultValue: false);
		bool flag2 = GetBool(request.ArgumentsJson, "force", defaultValue: false);
		MainMenuReadiness mainMenuReadiness = ReadMainMenuReadiness();
		if (mainMenuReadiness.activeGameplay || mainMenuReadiness.startupPending || mainMenuReadiness.atMainMenu)
		{
			return BridgeResponse.Success(new
			{
				visible = false,
				dismissed = false,
				dismissable = false,
				dryRun = flag,
				boxState = mainMenuReadiness.boxState,
				startupPending = mainMenuReadiness.startupPending,
				startupPopupKind = mainMenuReadiness.startupPopupKind
			});
		}
		GameObject gameObject = FindChinaStartClickTarget();
		if (gameObject != null)
		{
			string text = (flag ? null : (TryInvokePegUiPressRelease(gameObject) ?? TryInvokePegUiClick(gameObject)));
			return BridgeResponse.Success(new
			{
				visible = true,
				dismissed = (text != null),
				dismissable = true,
				dryRun = flag,
				boxState = mainMenuReadiness.boxState,
				method = (text ?? ""),
				target = Describe(gameObject, includeComponents: false)
			});
		}
		string text2 = ReadBoxState(FindTheBoxObject());
		bool flag3 = IsStartScreenBoxState(text2);
		GameObject[] array = (from gameObject3 in EnumerateObjects()
			where gameObject3.name.IndexOf("StartText", StringComparison.OrdinalIgnoreCase) >= 0 || gameObject3.name.IndexOf("China_Ratings_SplashScreen", StringComparison.OrdinalIgnoreCase) >= 0 || gameObject3.name.IndexOf("Startup_Hub", StringComparison.OrdinalIgnoreCase) >= 0 || gameObject3.name.IndexOf("Startup_Tutorial", StringComparison.OrdinalIgnoreCase) >= 0 || gameObject3.name.IndexOf("Startup_SetRotation", StringComparison.OrdinalIgnoreCase) >= 0 || GetObjectText(gameObject3).IndexOf("点击开始", StringComparison.OrdinalIgnoreCase) >= 0
			select gameObject3).Take(16).ToArray();
		GameObject gameObject2 = FindPostStartupVisibleObject();
		bool num = gameObject2 == null && (flag3 || (string.IsNullOrWhiteSpace(text2) && array.Length != 0));
		bool flag4 = IsStartScreenDismissable(text2, array);
		if (!num)
		{
			return BridgeResponse.Success(new
			{
				visible = false,
				dismissed = false,
				dryRun = flag,
				dismissable = false,
				boxState = text2,
				startupObjectCount = array.Length,
				postStartupObject = ((gameObject2 == null) ? null : Describe(gameObject2, includeComponents: false)),
				method = ""
			});
		}
		if (flag)
		{
			return BridgeResponse.Success(new
			{
				visible = true,
				dismissed = false,
				dryRun = true,
				dismissable = flag4,
				boxState = text2,
				startupObjectCount = array.Length,
				postStartupObject = ((gameObject2 == null) ? null : Describe(gameObject2, includeComponents: false)),
				targets = array.Select((GameObject item) => Describe(item, includeComponents: false)).ToArray()
			});
		}
		if (!flag4 && !flag2)
		{
			return BridgeResponse.Success(new
			{
				visible = true,
				dismissed = false,
				dryRun = flag,
				dismissable = false,
				boxState = text2,
				startupObjectCount = array.Length,
				postStartupObject = ((gameObject2 == null) ? null : Describe(gameObject2, includeComponents: false)),
				reason = "Start screen is visible but the clickable China ratings/start target has not appeared yet.",
				targets = array.Select((GameObject item) => Describe(item, includeComponents: false)).ToArray()
			});
		}
		List<string> list = new List<string>();
		int num2 = 0;
		foreach (GameObject item in ExpandStartScreenClickTargets(array))
		{
			string text3 = TryInvokeBoxStartButton(item) ?? TryInvokePegUiClick(item) ?? TryInvokeCommonClickMethod(item) ?? TryInvokeLikelyStartMethod(item) ?? TrySendPlayMakerStartScreenEvents(item);
			if (text3 != null)
			{
				list.Add(GetPath(item) + "::" + text3);
			}
			SendCommonClickMessages(item);
			num2++;
		}
		return BridgeResponse.Success(new
		{
			visible = true,
			dismissed = (list.Count > 0),
			dryRun = flag,
			dismissable = flag4,
			boxState = text2,
			methods = list.Take(16).ToArray(),
			messageTargets = num2,
			targets = array.Select((GameObject item) => Describe(item, includeComponents: false)).ToArray()
		});
	}

	private static void SendCommonClickMessages(GameObject gameObject)
	{
		string[] array = new string[7] { "OnMouseEnter", "OnPress", "OnMouseDown", "OnClick", "OnMouseUp", "OnRelease", "OnMouseExit" };
		foreach (string methodName in array)
		{
			gameObject.SendMessage(methodName, SendMessageOptions.DontRequireReceiver);
		}
	}

	private static string TryInvokeCommonClickMethod(GameObject gameObject)
	{
		string[] array = new string[10] { "OnClick", "Click", "OnButtonClick", "OnButtonClicked", "OnPressed", "OnPress", "OnRelease", "OnMouseUpAsButton", "HandleClick", "HandleRelease" };
		foreach (Component item in from component in gameObject.GetComponents<Component>()
			where component != null
			select component)
		{
			string[] array2 = array;
			foreach (string name in array2)
			{
				MethodInfo methodInfo = item.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase) && item.GetParameters().Length == 0);
				if (!(methodInfo == null))
				{
					methodInfo.Invoke(item, null);
					return item.GetType().FullName + "." + methodInfo.Name + "()";
				}
			}
		}
		return null;
	}

	private static string TryInvokeLikelyStartMethod(GameObject gameObject)
	{
		string[] source = new string[11]
		{
			"click", "press", "release", "start", "continue", "confirm", "accept", "dismiss", "close", "done",
			"complete"
		};
		foreach (Component item in from component in gameObject.GetComponents<Component>()
			where component != null
			select component)
		{
			string fullName = item.GetType().FullName;
			if (fullName.IndexOf("Splash", StringComparison.OrdinalIgnoreCase) < 0 && fullName.IndexOf("Start", StringComparison.OrdinalIgnoreCase) < 0 && fullName.IndexOf("Rating", StringComparison.OrdinalIgnoreCase) < 0 && fullName.IndexOf("Age", StringComparison.OrdinalIgnoreCase) < 0 && fullName.IndexOf("China", StringComparison.OrdinalIgnoreCase) < 0)
			{
				continue;
			}
			MethodInfo[] methods = item.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			foreach (MethodInfo method in methods)
			{
				if (method.GetParameters().Length == 0 && !method.IsSpecialName && source.Any((string hint) => method.Name.IndexOf(hint, StringComparison.OrdinalIgnoreCase) >= 0))
				{
					method.Invoke(item, null);
					return item.GetType().FullName + "." + method.Name + "()";
				}
			}
		}
		return null;
	}

	private static string TryInvokePegUiClick(GameObject gameObject)
	{
		foreach (Component item in from component in gameObject.GetComponents<Component>()
			where component != null
			select component)
		{
			Type type = item.GetType();
			if (type.FullName.IndexOf("PegUIElement", StringComparison.OrdinalIgnoreCase) < 0 && !HasNoArgMethod(type, "TriggerPress") && !HasNoArgMethod(type, "TriggerRelease") && !HasNoArgMethod(type, "TriggerTap"))
			{
				continue;
			}
			List<string> list = new List<string>();
			string[] array = new string[5] { "TriggerOver", "TriggerPress", "TriggerRelease", "TriggerTap", "TriggerOut" };
			foreach (string name in array)
			{
				MethodInfo methodInfo = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) => string.Equals(item.Name, name, StringComparison.Ordinal) && item.GetParameters().Length == 0);
				if (!(methodInfo == null))
				{
					methodInfo.Invoke(item, null);
					list.Add(methodInfo.Name);
				}
			}
			if (list.Count > 0)
			{
				return type.FullName + "." + string.Join("+", list.ToArray()) + "()";
			}
		}
		return null;
	}

	private static string TryInvokePegUiTap(GameObject gameObject)
	{
		foreach (Component item in from component in gameObject.GetComponents<Component>()
			where component != null
			select component)
		{
			Type type = item.GetType();
			MethodInfo methodInfo = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) => string.Equals(item.Name, "TriggerTap", StringComparison.Ordinal) && item.GetParameters().Length == 0);
			if (!(methodInfo == null))
			{
				methodInfo.Invoke(item, null);
				return type.FullName + ".TriggerTap()";
			}
		}
		return null;
	}

	private static string TryInvokePegUiPressRelease(GameObject gameObject)
	{
		foreach (Component item in from component in gameObject.GetComponents<Component>()
			where component != null
			select component)
		{
			Type type = item.GetType();
			if (type.FullName.IndexOf("PegUIElement", StringComparison.OrdinalIgnoreCase) < 0 && !HasNoArgMethod(type, "TriggerPress") && !HasNoArgMethod(type, "TriggerRelease"))
			{
				continue;
			}
			List<string> list = new List<string>();
			string[] array = new string[2] { "TriggerPress", "TriggerRelease" };
			foreach (string name in array)
			{
				MethodInfo methodInfo = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) => string.Equals(item.Name, name, StringComparison.Ordinal) && item.GetParameters().Length == 0);
				if (!(methodInfo == null))
				{
					methodInfo.Invoke(item, null);
					list.Add(methodInfo.Name);
				}
			}
			if (list.Count == 2)
			{
				return type.FullName + "." + string.Join("+", list.ToArray()) + "()";
			}
		}
		return null;
	}

	private static bool TryInvokeZeroArgMethod(object instance, string name, out string methodName, out string error)
	{
		object result;
		return TryInvokeZeroArgMethodWithResult(instance, name, out result, out methodName, out error);
	}

	private static bool TryInvokeZeroArgMethodWithResult(object instance, string name, out object result, out string methodName, out string error)
	{
		result = null;
		methodName = "";
		error = "";
		if (instance == null)
		{
			error = "Target instance is null.";
			return false;
		}
		MethodInfo methodInfo = instance.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) => string.Equals(item.Name, name, StringComparison.Ordinal) && item.GetParameters().Length == 0);
		if (methodInfo == null)
		{
			error = "Zero-argument method " + name + " not found.";
			return false;
		}
		try
		{
			result = methodInfo.Invoke(instance, null);
			methodName = instance.GetType().FullName + "." + methodInfo.Name + "()";
			return true;
		}
		catch (TargetInvocationException ex)
		{
			error = ex.InnerException?.Message ?? ex.Message;
			return false;
		}
		catch (Exception ex2)
		{
			error = ex2.Message;
			return false;
		}
	}

	private static bool TryInvokeSingleArgMethod(object instance, string name, object argument, out string methodName, out string error)
	{
		methodName = "";
		error = "";
		if (instance == null || argument == null)
		{
			error = "Target instance or argument is null.";
			return false;
		}
		Type argumentType = argument.GetType();
		MethodInfo methodInfo = instance.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
		{
			if (!string.Equals(item.Name, name, StringComparison.Ordinal))
			{
				return false;
			}
			ParameterInfo[] parameters = item.GetParameters();
			return parameters.Length == 1 && parameters[0].ParameterType.IsAssignableFrom(argumentType);
		});
		if (methodInfo == null)
		{
			error = "Single-argument method " + name + " not found for " + argumentType.FullName + ".";
			return false;
		}
		try
		{
			methodInfo.Invoke(instance, new object[1] { argument });
			methodName = instance.GetType().FullName + "." + methodInfo.Name + "(" + argumentType.FullName + ")";
			return true;
		}
		catch (TargetInvocationException ex)
		{
			error = ex.InnerException?.Message ?? ex.Message;
			return false;
		}
		catch (Exception ex2)
		{
			error = ex2.Message;
			return false;
		}
	}

	private static bool? TryInvokeSingleArgNullableBool(object instance, string name, object argument)
	{
		if (instance == null || argument == null)
		{
			return null;
		}
		try
		{
			Type argumentType = argument.GetType();
			MethodInfo methodInfo = instance.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
			{
				if (!string.Equals(item.Name, name, StringComparison.Ordinal) || item.ReturnType != typeof(bool))
				{
					return false;
				}
				ParameterInfo[] parameters = item.GetParameters();
				return parameters.Length == 1 && parameters[0].ParameterType.IsAssignableFrom(argumentType);
			});
			if (methodInfo == null)
			{
				return null;
			}
			return (methodInfo.Invoke(instance, new object[1] { argument }) is bool value) ? new bool?(value) : ((bool?)null);
		}
		catch
		{
			return null;
		}
	}

	private static string FormatNullableBool(bool? value)
	{
		if (value.HasValue)
		{
			if (value == true)
			{
				return "true";
			}
			return "false";
		}
		return "unknown";
	}

	private static bool HasNoArgMethod(Type type, string name)
	{
		return type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Any((MethodInfo method) => string.Equals(method.Name, name, StringComparison.Ordinal) && method.GetParameters().Length == 0);
	}

	private static string TryInvokeBoxStartButton(GameObject gameObject)
	{
		foreach (Component item in from component in gameObject.GetComponents<Component>()
			where component != null
			select component)
		{
			Type type = item.GetType();
			if (!string.Equals(type.FullName, "Box", StringComparison.Ordinal) && !string.Equals(type.Name, "Box", StringComparison.Ordinal))
			{
				continue;
			}
			MethodInfo methodInfo = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo method) => string.Equals(method.Name, "OnStartButtonPressed", StringComparison.Ordinal) && method.GetParameters().Length == 1);
			if (methodInfo != null)
			{
				methodInfo.Invoke(item, new object[1]);
				return type.FullName + "." + methodInfo.Name + "(null)";
			}
			MethodInfo methodInfo2 = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo method) =>
			{
				if (!string.Equals(method.Name, "FireButtonPressEvent", StringComparison.Ordinal))
				{
					return false;
				}
				ParameterInfo[] parameters2 = method.GetParameters();
				return parameters2.Length == 2 && parameters2[0].ParameterType.IsEnum && parameters2[1].ParameterType == typeof(bool);
			});
			if (methodInfo2 != null)
			{
				ParameterInfo[] parameters = methodInfo2.GetParameters();
				methodInfo2.Invoke(item, new object[2]
				{
					Enum.ToObject(parameters[0].ParameterType, 0),
					false
				});
				return type.FullName + "." + methodInfo2.Name + "(ButtonType.0,false)";
			}
		}
		return null;
	}

	private static GameObject FindTheBoxObject()
	{
		GameObject gameObject = null;
		foreach (GameObject item in EnumerateObjects(sort: false))
		{
			if (string.Equals(GetPath(item), "/TheBox(Clone)", StringComparison.OrdinalIgnoreCase))
			{
				return item;
			}
			if (gameObject == null && string.Equals(item.name, "TheBox(Clone)", StringComparison.OrdinalIgnoreCase))
			{
				gameObject = item;
			}
		}
		return gameObject;
	}

	private static string ReadBoxState(GameObject box)
	{
		return ReadComponentState(box?.GetComponents<Component>().Where((Component item) => item != null).FirstOrDefault((Component item) => string.Equals(item.GetType().Name, "Box", StringComparison.Ordinal)));
	}

	private static string ReadComponentState(Component component)
	{
		if (component == null)
		{
			return "";
		}
		try
		{
			return InvokeNoArg(component, "GetState")?.ToString() ?? ReadMemberAsString(component, "m_state") ?? "";
		}
		catch
		{
			return ReadMemberAsString(component, "m_state") ?? "";
		}
	}

	private static bool IsStartScreenBoxState(string boxState)
	{
		return ContainsAny(boxState, "STARTUP", "PRESS_START");
	}

	private static bool IsStartScreenDismissable(string boxState, IReadOnlyCollection<GameObject> startObjects)
	{
		if (ContainsAny(boxState, "PRESS_START"))
		{
			return true;
		}
		foreach (GameObject startObject in startObjects)
		{
			if (ContainsAny(startObject.name ?? "", "China_Ratings_SplashScreen", "StartText") || GetObjectText(startObject).IndexOf("点击开始", StringComparison.OrdinalIgnoreCase) >= 0)
			{
				return true;
			}
		}
		return false;
	}

	private static GameObject FindPostStartupVisibleObject()
	{
		foreach (GameObject item in EnumerateObjects())
		{
			if (item.activeInHierarchy)
			{
				string text = item.name ?? "";
				string path = GetPath(item);
				if (IsLikelyQuestNotificationPopupObject(text, path) || text.IndexOf("QuestLogPanel", StringComparison.OrdinalIgnoreCase) >= 0 || path.IndexOf("QuestLogPanel", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("BaconLobby", StringComparison.OrdinalIgnoreCase) >= 0 || path.IndexOf("/Gameplay/", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					return item;
				}
			}
		}
		return null;
	}

	private static string TrySendPlayMakerStartScreenEvents(GameObject gameObject)
	{
		string[] array = new string[17]
		{
			"CLICK", "Click", "Clicked", "MOUSE DOWN", "MOUSE UP", "MouseDown", "MouseUp", "RELEASE", "Release", "START",
			"Start", "BEGIN", "Begin", "CONTINUE", "Continue", "FINISHED", "Finished"
		};
		foreach (Component item in from component in gameObject.GetComponents<Component>()
			where component != null
			select component)
		{
			Type type = item.GetType();
			if (type.FullName.IndexOf("PlayMakerFSM", StringComparison.OrdinalIgnoreCase) < 0)
			{
				continue;
			}
			MethodInfo methodInfo = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) => string.Equals(item.Name, "SendEvent", StringComparison.Ordinal) && item.GetParameters().Length == 1 && item.GetParameters()[0].ParameterType == typeof(string));
			if (methodInfo == null)
			{
				continue;
			}
			List<string> list = new List<string>();
			string[] array2 = array;
			foreach (string text in array2)
			{
				try
				{
					methodInfo.Invoke(item, new object[1] { text });
					list.Add(text);
				}
				catch
				{
				}
			}
			if (list.Count > 0)
			{
				return type.FullName + "." + methodInfo.Name + "(" + string.Join("|", list.Take(6).ToArray()) + ")";
			}
		}
		return null;
	}

	private static IEnumerable<GameObject> ExpandStartScreenClickTargets(IEnumerable<GameObject> startObjects)
	{
		HashSet<int> seen = new HashSet<int>();
		foreach (GameObject startObject in startObjects)
		{
			Transform current2 = startObject.transform;
			int depth = 0;
			while (current2 != null && depth++ < 8)
			{
				if (seen.Add(current2.gameObject.GetInstanceID()))
				{
					yield return current2.gameObject;
				}
				if (current2.name.IndexOf("China_Ratings_SplashScreen", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					foreach (Transform item in current2)
					{
						if (item != null && seen.Add(item.gameObject.GetInstanceID()))
						{
							yield return item.gameObject;
						}
					}
				}
				if (current2.name.IndexOf("EventTable", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					foreach (Transform item2 in current2)
					{
						if (!(item2 == null))
						{
							string text = item2.name;
							if ((text.IndexOf("Startup_", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Start", StringComparison.OrdinalIgnoreCase) >= 0) && seen.Add(item2.gameObject.GetInstanceID()))
							{
								yield return item2.gameObject;
							}
						}
					}
				}
				current2 = current2.parent;
			}
		}
	}

	private static Component FindCardComponent(GameObject gameObject)
	{
		Type type = FindLoadedComponentType("Card");
		if (type != null)
		{
			return gameObject.GetComponent(type) ?? gameObject.GetComponentInChildren(type, includeInactive: true);
		}
		return (from component in gameObject.GetComponents<Component>()
			where component != null
			select component).FirstOrDefault((Component component) => string.Equals(component.GetType().Name, "Card", StringComparison.Ordinal)) ?? (from component in gameObject.GetComponentsInChildren<Component>(includeInactive: true)
			where component != null
			select component).FirstOrDefault((Component component) => string.Equals(component.GetType().Name, "Card", StringComparison.Ordinal));
	}

	private static IEnumerable<GameObject> EnumerateCardObjects(object value)
	{
		if (value == null)
		{
			yield break;
		}
		if (value is GameObject gameObject)
		{
			if (TryGetInstanceId(gameObject, out var _))
			{
				yield return gameObject;
			}
			yield break;
		}
		if (value is Component component)
		{
			if (TryGetGameObject(component, out var gameObject2))
			{
				yield return gameObject2;
			}
			yield break;
		}
		if (value is Array array)
		{
			foreach (object item in array)
			{
				foreach (GameObject item2 in EnumerateCardObjects(item))
				{
					yield return item2;
				}
			}
			yield break;
		}
		int count;
		if (value is IList list)
		{
			count = Math.Min(list.Count, 12);
			for (int index = 0; index < count; index++)
			{
				object value2;
				try
				{
					value2 = list[index];
				}
				catch
				{
					continue;
				}
				foreach (GameObject item3 in EnumerateCardObjects(value2))
				{
					yield return item3;
				}
			}
			yield break;
		}
		Type type = value.GetType();
		PropertyInfo property = type.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		PropertyInfo indexer = type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((PropertyInfo propertyInfo) => propertyInfo.GetIndexParameters().Length == 1);
		if (!(property != null) || !(indexer != null))
		{
			yield break;
		}
		object value3 = property.GetValue(value, null);
		count = ((value3 != null) ? Math.Min(Convert.ToInt32(value3, CultureInfo.InvariantCulture), 12) : 0);
		for (int index = 0; index < count; index++)
		{
			object value4;
			try
			{
				value4 = indexer.GetValue(value, new object[1] { index });
			}
			catch
			{
				continue;
			}
			foreach (GameObject item4 in EnumerateCardObjects(value4))
			{
				yield return item4;
			}
		}
	}

	private static IEnumerable<GameObject> ReadChoiceCardObjects(Component manager)
	{
		HashSet<int> seen = new HashSet<int>();
		string[] array = new string[1] { "GetFriendlyCards" };
		foreach (string methodName in array)
		{
			object value;
			try
			{
				value = InvokeNoArg(manager, methodName);
			}
			catch
			{
				continue;
			}
			foreach (GameObject item in EnumerateCardObjects(value))
			{
				if (TryGetInstanceId(item, out var instanceId) && seen.Add(instanceId))
				{
					yield return item;
				}
			}
		}
	}

	private static object TryDescribeLiteChoiceCard(GameObject gameObject)
	{
		try
		{
			Component component = FindCardComponent(gameObject);
			return (component == null) ? null : DescribeLiteCard(gameObject, component);
		}
		catch
		{
			return null;
		}
	}

	private static object TryDescribeLiteLogicalChoiceCard(object gameState, int entityId, int choiceIndex)
	{
		try
		{
			object obj = InvokeIntArgObject(gameState, "GetEntity", entityId) ?? InvokeIntArgObject(gameState, "GetEntityByID", entityId);
			if (obj == null)
			{
				return null;
			}
			string text = InvokeNoArg(obj, "GetCardId")?.ToString() ?? "";
			string arg = InvokeNoArg(obj, "GetName")?.ToString() ?? "";
			string arg2 = InvokeNoArg(obj, "GetZone")?.ToString() ?? "SETASIDE";
			int num = ReadIntMember(obj, "GetControllerId", 0);
			string arg3 = (string.IsNullOrWhiteSpace(text) ? "_" : text);
			string text2 = $"{arg} [id={entityId} cardId={arg3} " + $"zone={arg2} zonePos={choiceIndex + 1} player={num}]";
			return new
			{
				instanceId = -entityId,
				name = text2,
				path = $"/HsAuto/KerriganTurnStartChoice/{choiceIndex + 1}",
				activeInHierarchy = true,
				entity = SafeEntitySummary(obj)
			};
		}
		catch
		{
			return null;
		}
	}

	private static object TryDescribeObject(GameObject gameObject, bool includeComponents)
	{
		try
		{
			return Describe(gameObject, includeComponents);
		}
		catch
		{
			return null;
		}
	}

	private static bool TryGetGameObject(Component component, out GameObject gameObject)
	{
		gameObject = null;
		if (component == null)
		{
			return false;
		}
		try
		{
			gameObject = component.gameObject;
			return gameObject != null;
		}
		catch
		{
			gameObject = null;
			return false;
		}
	}

	private static bool TryGetInstanceId(GameObject gameObject, out int instanceId)
	{
		instanceId = 0;
		try
		{
			if (gameObject == null)
			{
				return false;
			}
			instanceId = gameObject.GetInstanceID();
			return true;
		}
		catch
		{
			instanceId = 0;
			return false;
		}
	}

	private static bool TryInvokeBool(object instance, string methodName)
	{
		try
		{
			object obj = InvokeNoArg(instance, methodName);
			bool flag = default;
			int num;
			if (obj is bool)
			{
				flag = (bool)obj;
				num = 1;
			}
			else
			{
				num = 0;
			}
			return (byte)((uint)num & (flag ? 1u : 0u)) != 0;
		}
		catch
		{
			return false;
		}
	}

	private static Component FindComponentByName(GameObject gameObject, string typeName)
	{
		return (from component in gameObject.GetComponents<Component>()
			where component != null
			select component).FirstOrDefault((Component component) => string.Equals(component.GetType().Name, typeName, StringComparison.Ordinal)) ?? (from component in gameObject.GetComponentsInChildren<Component>(includeInactive: true)
			where component != null
			select component).FirstOrDefault((Component component) => string.Equals(component.GetType().Name, typeName, StringComparison.Ordinal));
	}

	private static object GetInputManager()
	{
		Type type = FindLoadedType("InputManager");
		if (type == null)
		{
			return null;
		}
		return type.GetMethod("Get", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(null, null);
	}

	private static Component FindMulliganManager()
	{
		return FindSingletonComponent("MulliganManager");
	}

	private static Component FindVisibleBattlegroundsEndGameScreen()
	{
		Type type = FindLoadedComponentType("BaconEndGameScreen");
		if (type == null)
		{
			return null;
		}
		return UnityEngine.Object.FindObjectsOfType(type).OfType<Component>().FirstOrDefault((Component component) => TryGetGameObject(component, out var gameObject) && gameObject.activeInHierarchy);
	}

	private Component ProbeVisibleBattlegroundsEndGameScreen(bool force)
	{
		if (_cachedVisibleBattlegroundsEndGameScreen != null && TryGetGameObject(_cachedVisibleBattlegroundsEndGameScreen, out var gameObject) && gameObject.activeInHierarchy)
		{
			return _cachedVisibleBattlegroundsEndGameScreen;
		}
		_cachedVisibleBattlegroundsEndGameScreen = null;
		float realtimeSinceStartup = Time.realtimeSinceStartup;
		if (!force && realtimeSinceStartup < _nextBattlegroundsEndGameProbeAt)
		{
			return null;
		}
		_nextBattlegroundsEndGameProbeAt = realtimeSinceStartup + 2f;
		_cachedVisibleBattlegroundsEndGameScreen = FindVisibleBattlegroundsEndGameScreen();
		return _cachedVisibleBattlegroundsEndGameScreen;
	}

	private static Component FindSingletonComponent(string typeName)
	{
		if (InvokeStaticNoArg(typeName, "Get") is Component component && component != null)
		{
			return component;
		}
		Type type = FindLoadedComponentType(typeName);
		if (!(type == null))
		{
			return UnityEngine.Object.FindObjectsOfType(type).OfType<Component>().FirstOrDefault();
		}
		return null;
	}

	private static bool EnsureChosenEntityState(object entity, bool chosen, out string methodName, out string error)
	{
		methodName = "";
		error = null;
		try
		{
			object gameState = GetGameState();
			if (gameState == null || entity == null)
			{
				error = "GameState or Entity is unavailable.";
				return false;
			}
			if (TryReadChosenEntityState(gameState, entity, out var chosen2) && chosen2 == chosen)
			{
				methodName = "GameState.IsChosenEntity";
				return true;
			}
			string targetMethodName = (chosen ? "AddChosenEntity" : "RemoveChosenEntity");
			MethodInfo methodInfo = gameState.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
			{
				if (!string.Equals(item.Name, targetMethodName, StringComparison.Ordinal))
				{
					return false;
				}
				ParameterInfo[] parameters = item.GetParameters();
				return parameters.Length == 1 && parameters[0].ParameterType.IsInstanceOfType(entity);
			});
			if (methodInfo == null)
			{
				error = targetMethodName + "(Entity) not found.";
				return false;
			}
			methodInfo.Invoke(gameState, new object[1] { entity });
			methodName = gameState.GetType().FullName + "." + methodInfo.Name;
			bool chosen3;
			return !TryReadChosenEntityState(gameState, entity, out chosen3) || chosen3 == chosen;
		}
		catch (Exception ex)
		{
			error = ex.ToString();
			return false;
		}
	}

	private static bool TryInvokeSingleBoolArg(object instance, string methodName, bool value)
	{
		if (instance == null)
		{
			return false;
		}
		try
		{
			MethodInfo methodInfo = instance.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
			{
				if (!string.Equals(item.Name, methodName, StringComparison.Ordinal))
				{
					return false;
				}
				ParameterInfo[] parameters = item.GetParameters();
				return parameters.Length == 1 && parameters[0].ParameterType == typeof(bool);
			});
			if (methodInfo == null)
			{
				return false;
			}
			methodInfo.Invoke(instance, new object[1] { value });
			return true;
		}
		catch
		{
			return false;
		}
	}

	private static bool TryInvokeIntBoolArgs(object instance, string methodName, int intValue, bool boolValue)
	{
		if (instance == null)
		{
			return false;
		}
		try
		{
			MethodInfo methodInfo = instance.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
			{
				if (!string.Equals(item.Name, methodName, StringComparison.Ordinal))
				{
					return false;
				}
				ParameterInfo[] parameters = item.GetParameters();
				return parameters.Length == 2 && CanPassInt(parameters[0].ParameterType) && parameters[1].ParameterType == typeof(bool);
			});
			if (methodInfo == null)
			{
				return false;
			}
			Type parameterType = methodInfo.GetParameters()[0].ParameterType;
			methodInfo.Invoke(instance, new object[2]
			{
				ConvertIntArgument(intValue, parameterType),
				boolValue
			});
			return true;
		}
		catch
		{
			return false;
		}
	}

	private static bool TrySubmitMulliganChoices(object manager, int selectedHeroEntityId, IReadOnlyCollection<int> explicitKeptEntityIds, out object details, out string error)
	{
		details = null;
		error = null;
		try
		{
			object gameState = GetGameState();
			object obj = InvokeNoArg(gameState, "GetFriendlyEntityChoices");
			if (gameState == null || obj == null)
			{
				error = "GameState or friendly entity choices are unavailable.";
				return false;
			}
			object obj2 = InvokeNoArg(obj, "get_ID");
			if (obj2 == null)
			{
				error = "Friendly entity choice id is unavailable.";
				return false;
			}
			int num = Convert.ToInt32(obj2, CultureInfo.InvariantCulture);
			int num2 = Convert.ToInt32(InvokeNoArg(obj, "get_CountMin") ?? ((object)0), CultureInfo.InvariantCulture);
			int num3 = Convert.ToInt32(InvokeNoArg(obj, "get_CountMax") ?? ((object)int.MaxValue), CultureInfo.InvariantCulture);
			List<int> list;
			if (selectedHeroEntityId > 0)
			{
				list = new List<int> { selectedHeroEntityId };
			}
			else
			{
				list = ((explicitKeptEntityIds != null) ? explicitKeptEntityIds.Where((int entityId) => entityId > 0).Distinct().ToList() : ReadKeptMulliganEntityIds(manager));
			}
			if (list.Count < num2 || list.Count > num3)
			{
				error = $"Kept mulligan choice count {list.Count} is outside [{num2}, {num3}].";
				details = new
				{
					choiceId = num,
					countMin = num2,
					countMax = num3,
					keptEntityIds = list
				};
				return false;
			}
			object obj3 = (FindLoadedType("Network")?.GetMethod("Get", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null))?.Invoke(null, null);
			if (obj3 == null)
			{
				error = "Network.Get() returned null.";
				return false;
			}
			MethodInfo methodInfo = obj3.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
			{
				if (!string.Equals(item.Name, "SendChoices", StringComparison.Ordinal))
				{
					return false;
				}
				ParameterInfo[] parameters = item.GetParameters();
				return parameters.Length == 2 && CanPassInt(parameters[0].ParameterType) && parameters[1].ParameterType.IsAssignableFrom(typeof(List<int>));
			});
			if (methodInfo == null)
			{
				error = "Network.SendChoices(int, List<int>) not found.";
				return false;
			}
			methodInfo.Invoke(obj3, new object[2]
			{
				ConvertIntArgument(num, methodInfo.GetParameters()[0].ParameterType),
				list
			});
			InvokeNoArg(gameState, "ClearResponseMode");
			details = new
			{
				choiceId = num,
				countMin = num2,
				countMax = num3,
				keptEntityIds = list
			};
			return true;
		}
		catch (Exception ex)
		{
			error = ex.ToString();
			return false;
		}
	}

	private static List<int> ReadKeptMulliganEntityIds(object manager)
	{
		List<int> list = new List<int>();
		FieldInfo? fieldInfo = manager?.GetType().GetField("m_handCardsMarkedForReplace", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		FieldInfo fieldInfo2 = manager?.GetType().GetField("m_startingCards", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		if (!(fieldInfo?.GetValue(manager) is Array array) || !(fieldInfo2?.GetValue(manager) is IList list2))
		{
			return list;
		}
		int num = Math.Min(array.Length, list2.Count);
		bool flag = default;
		for (int i = 0; i < num; i++)
		{
			object value = array.GetValue(i);
			int num2;
			if (value is bool)
			{
				flag = (bool)value;
				num2 = 1;
			}
			else
			{
				num2 = 0;
			}
			if (((uint)num2 & (flag ? 1u : 0u)) != 0)
			{
				continue;
			}
			object obj = InvokeNoArg(InvokeNoArg(list2[i], "GetEntity"), "GetEntityId");
			if (obj != null)
			{
				int item = Convert.ToInt32(obj, CultureInfo.InvariantCulture);
				if (!list.Contains(item))
				{
					list.Add(item);
				}
			}
		}
		return list;
	}

	private static bool TryReadChosenEntityState(object gameState, object entity, out bool chosen)
	{
		chosen = false;
		try
		{
			MethodInfo methodInfo = gameState.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
			{
				if (!string.Equals(item.Name, "IsChosenEntity", StringComparison.Ordinal) || item.ReturnType != typeof(bool))
				{
					return false;
				}
				ParameterInfo[] parameters = item.GetParameters();
				return parameters.Length == 1 && parameters[0].ParameterType.IsInstanceOfType(entity);
			});
			if (methodInfo == null)
			{
				return false;
			}
			object obj = methodInfo.Invoke(gameState, new object[1] { entity });
			bool flag = default;
			int num;
			if (obj is bool)
			{
				flag = (bool)obj;
				num = 1;
			}
			else
			{
				num = 0;
			}
			chosen = (byte)((uint)num & (flag ? 1u : 0u)) != 0;
			return true;
		}
		catch
		{
			return false;
		}
	}

	private static bool? TryDoNetworkResponse(object inputManager, object entity, bool checkValidInput, bool wantDeckActionOption, bool wantDisguisedOption, out string methodName)
	{
		return TryDoNetworkResponse(inputManager, entity, checkValidInput, wantDeckActionOption, wantDisguisedOption, wantInteractableObject: false, out methodName);
	}

	private static bool? TryDoNetworkResponse(object inputManager, object entity, bool checkValidInput, bool wantDeckActionOption, bool wantDisguisedOption, bool wantInteractableObject, out string methodName)
	{
		methodName = "";
		if (inputManager == null || entity == null)
		{
			return null;
		}
		bool flag = default;
		foreach (MethodInfo item in from item in inputManager.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
			where string.Equals(item.Name, "DoNetworkResponse", StringComparison.Ordinal)
			select item)
		{
			ParameterInfo[] parameters = item.GetParameters();
			object[] parameters2;
			if (parameters.Length == 3 && parameters[0].ParameterType.IsInstanceOfType(entity) && parameters[1].ParameterType == typeof(bool) && parameters[2].ParameterType.IsEnum && string.Equals(parameters[2].ParameterType.Name, "GAME_TAG", StringComparison.Ordinal))
			{
				string text;
				if (wantDisguisedOption)
				{
					text = "DISGUISED";
				}
				else if (wantDeckActionOption)
				{
					text = "DECK_ACTION_COST";
				}
				else
				{
					text = (wantInteractableObject ? "INTERACTABLE_OBJECT" : null);
				}
				object obj;
				try
				{
					obj = ((text == null) ? Enum.ToObject(parameters[2].ParameterType, 0) : Enum.Parse(parameters[2].ParameterType, text, ignoreCase: false));
				}
				catch
				{
					obj = Enum.ToObject(parameters[2].ParameterType, 0);
				}
				parameters2 = new object[3] { entity, checkValidInput, obj };
			}
			else if (parameters.Length == 5 && parameters[0].ParameterType.IsInstanceOfType(entity) && parameters.Skip(1).All((ParameterInfo parameter) => parameter.ParameterType == typeof(bool)))
			{
				parameters2 = new object[5] { entity, checkValidInput, wantDeckActionOption, wantDisguisedOption, wantInteractableObject };
			}
			else if (parameters.Length == 4 && parameters[0].ParameterType.IsInstanceOfType(entity) && parameters.Skip(1).All((ParameterInfo parameter) => parameter.ParameterType == typeof(bool)))
			{
				parameters2 = new object[4] { entity, checkValidInput, wantDeckActionOption, wantDisguisedOption };
			}
			else
			{
				if (parameters.Length != 3 || !parameters[0].ParameterType.IsInstanceOfType(entity) || !parameters.Skip(1).All((ParameterInfo parameter) => parameter.ParameterType == typeof(bool)))
				{
					continue;
				}
				parameters2 = new object[3] { entity, checkValidInput, wantDeckActionOption };
			}
			methodName = ((parameters.Length == 3 && parameters[2].ParameterType.IsEnum) ? $"{item.Name}/{parameters.Length}/{parameters[2].ParameterType.Name}" : $"{item.Name}/{parameters.Length}");
			ProcessScopedUserUiExecution.BeginAction(ReadUserUiEntityId(entity), 0, IsHandEntity(entity), "networkResponse");
			try
			{
				object obj3 = item.Invoke(inputManager, parameters2);
				int num;
				if (obj3 is bool)
				{
					flag = (bool)obj3;
					num = 1;
				}
				else
				{
					num = 0;
				}
				return (byte)((uint)num & (flag ? 1u : 0u)) != 0;
			}
			finally
			{
				ProcessScopedUserUiExecution.CompleteAction("networkResponse");
			}
		}
		return null;
	}

	private static bool TryHandleClickOnSubOption(object inputManager, object entity, out string methodName)
	{
		methodName = "";
		if (inputManager == null || entity == null)
		{
			return false;
		}
		MethodInfo methodInfo = inputManager.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
		{
			if (!string.Equals(item.Name, "HandleClickOnSubOption", StringComparison.Ordinal))
			{
				return false;
			}
			ParameterInfo[] parameters = item.GetParameters();
			return parameters.Length == 3 && parameters[0].ParameterType.IsInstanceOfType(entity) && parameters[1].ParameterType == typeof(bool) && parameters[2].ParameterType == typeof(bool);
		});
		if (methodInfo == null)
		{
			return false;
		}
		ProcessScopedUserUiExecution.BeginAction(ReadUserUiEntityId(entity), 0, holdSource: false, "friendlySubOption");
		try
		{
			methodInfo.Invoke(inputManager, new object[3] { entity, false, true });
			methodName = methodInfo.Name + "/3";
			return true;
		}
		finally
		{
			ProcessScopedUserUiExecution.CompleteAction("friendlySubOption");
		}
	}

	private static bool TryHandleClickOnChoice(object inputManager, object entity, out string methodName)
	{
		methodName = "";
		if (inputManager == null || entity == null)
		{
			return false;
		}
		MethodInfo methodInfo = (from item in inputManager.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Where((MethodInfo item) =>
			{
				ParameterInfo[] parameters = item.GetParameters();
				return parameters.Length == 1 && parameters[0].ParameterType.IsInstanceOfType(entity) && (string.Equals(item.Name, "DoNetworkChoice", StringComparison.Ordinal) || string.Equals(item.Name, "HandleClickOnChoice", StringComparison.Ordinal));
			})
			orderby (!string.Equals(item.Name, "HandleClickOnChoice", StringComparison.Ordinal)) ? 1 : 0
			select item).ToArray().FirstOrDefault();
		if (methodInfo == null)
		{
			return false;
		}
		ProcessScopedUserUiExecution.BeginAction(ReadUserUiEntityId(entity), 0, holdSource: false, "friendlyChoice");
		try
		{
			methodInfo.Invoke(inputManager, new object[1] { entity });
			methodName = methodInfo.Name + "/1";
			return true;
		}
		finally
		{
			ProcessScopedUserUiExecution.CompleteAction("friendlyChoice");
		}
	}

	private static bool TryClearFriendlyChosenEntities(object gameState, out string methodName)
	{
		methodName = "";
		if (gameState == null)
		{
			return false;
		}
		MethodInfo[] methods = gameState.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		MethodInfo methodInfo = methods.FirstOrDefault((MethodInfo item) => string.Equals(item.Name, "GetChosenEntities", StringComparison.Ordinal) && item.GetParameters().Length == 0);
		MethodInfo methodInfo2 = methods.FirstOrDefault((MethodInfo item) => string.Equals(item.Name, "RemoveChosenEntity", StringComparison.Ordinal) && item.GetParameters().Length == 1);
		if (methodInfo == null || methodInfo2 == null)
		{
			return false;
		}
		if (!(methodInfo.Invoke(gameState, null) is IEnumerable source))
		{
			return false;
		}
		object[] array = (from object entry in source
			where entry != null
			select entry).ToArray();
		object[] array2 = array;
		foreach (object obj in array2)
		{
			if (!methodInfo2.GetParameters()[0].ParameterType.IsInstanceOfType(obj))
			{
				return false;
			}
			object obj2 = methodInfo2.Invoke(gameState, new object[1] { obj });
			if (obj2 is bool && !(bool)obj2)
			{
				return false;
			}
		}
		methodName = $"{methodInfo.Name}/0 + {methodInfo2.Name}/1 x{array.Length}";
		return true;
	}

	private static bool TrySubmitExactFriendlyChoice(object gameState, object entity, out string methodName)
	{
		return TrySubmitExactFriendlyChoices(gameState, new object[1] { entity }, out methodName);
	}

	private static bool TrySubmitExactFriendlyChoices(object gameState, IReadOnlyList<object> entities, out string methodName)
	{
		methodName = "";
		if (gameState == null || entities == null || entities.Count == 0 || entities.Any((object entity) => entity == null))
		{
			return false;
		}
		MethodInfo[] methods = gameState.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		MethodInfo methodInfo = methods.FirstOrDefault((MethodInfo item) => string.Equals(item.Name, "GetFriendlyEntityChoices", StringComparison.Ordinal) && item.GetParameters().Length == 0);
		MethodInfo methodInfo2 = methods.FirstOrDefault((MethodInfo item) => string.Equals(item.Name, "ClearFriendlyChoicesList", StringComparison.Ordinal) && item.GetParameters().Length == 0);
		MethodInfo methodInfo3 = methods.FirstOrDefault((MethodInfo item) =>
		{
			if (!string.Equals(item.Name, "AddChosenEntity", StringComparison.Ordinal))
			{
				return false;
			}
			ParameterInfo[] parameters = item.GetParameters();
			return parameters.Length == 1 && entities.All(parameters[0].ParameterType.IsInstanceOfType);
		});
		MethodInfo methodInfo4 = methods.FirstOrDefault((MethodInfo item) => string.Equals(item.Name, "SendChoices", StringComparison.Ordinal) && item.GetParameters().Length == 0);
		if (methodInfo == null || methodInfo2 == null || methodInfo3 == null || methodInfo4 == null)
		{
			return false;
		}
		object friendlyChoices = methodInfo.Invoke(gameState, null);
		if (friendlyChoices == null)
		{
			return false;
		}
		MethodInfo methodInfo5 = methods.FirstOrDefault((MethodInfo item) =>
		{
			if (!string.Equals(item.Name, "EnterChoiceMode", StringComparison.Ordinal))
			{
				return false;
			}
			ParameterInfo[] parameters = item.GetParameters();
			return parameters.Length == 1 && parameters[0].ParameterType.IsInstanceOfType(friendlyChoices);
		});
		if (methodInfo5 == null)
		{
			return false;
		}
		methodInfo5.Invoke(gameState, new object[1] { friendlyChoices });
		methodInfo2.Invoke(gameState, null);
		foreach (object entity in entities)
		{
			object obj = methodInfo3.Invoke(gameState, new object[1] { entity });
			if (obj is bool && !(bool)obj)
			{
				return false;
			}
		}
		ProcessScopedUserUiExecution.BeginAction(ReadUserUiEntityId(entities[0]), 0, holdSource: false, "friendlyChoiceExact");
		try
		{
			methodInfo4.Invoke(gameState, null);
			methodName = $"{methodInfo5.Name}/1 + {methodInfo2.Name}/0 + {methodInfo3.Name}/1 x{entities.Count} + {methodInfo4.Name}/0";
			return true;
		}
		finally
		{
			ProcessScopedUserUiExecution.CompleteAction("friendlyChoiceExact");
		}
	}

	private static int[] ReadFriendlyTargetChoiceEntityIds(object gameState, out int choiceId, out int countMin, out int countMax)
	{
		int[] result = ReadFriendlyChoiceEntityIds(gameState, out var choiceType, out choiceId, out countMin, out countMax);
		if (string.Equals(choiceType, "TARGET", StringComparison.OrdinalIgnoreCase))
		{
			return result;
		}
		choiceId = 0;
		countMin = 0;
		countMax = 0;
		return Array.Empty<int>();
	}

	private static int[] ReadFriendlyKerriganChoiceEntityIds(object gameState, out int choiceId, out int countMin, out int countMax)
	{
		int[] array = ReadFriendlyChoiceEntityIds(gameState, out var choiceType, out choiceId, out countMin, out countMax);
		if (!string.Equals(choiceType, "GENERAL", StringComparison.OrdinalIgnoreCase) || array.Length == 0)
		{
			choiceId = 0;
			countMin = 0;
			countMax = 0;
			return Array.Empty<int>();
		}
		int[] array2 = array;
		foreach (int value in array2)
		{
			if (!(InvokeNoArg(InvokeIntArgObject(gameState, "GetEntity", value) ?? InvokeIntArgObject(gameState, "GetEntityByID", value), "GetCardId")?.ToString() ?? "").StartsWith("BG31_HERO_811t", StringComparison.OrdinalIgnoreCase))
			{
				choiceId = 0;
				countMin = 0;
				countMax = 0;
				return Array.Empty<int>();
			}
		}
		return array;
	}

	private static int[] ReadFriendlyChoiceEntityIds(object gameState, out string choiceType, out int choiceId, out int countMin, out int countMax)
	{
		choiceType = "";
		choiceId = 0;
		countMin = 0;
		countMax = 0;
		if (gameState == null || !TryInvokeBool(gameState, "IsInChoiceMode"))
		{
			return Array.Empty<int>();
		}
		try
		{
			object obj = InvokeNoArg(gameState, "GetFriendlyEntityChoices");
			choiceType = InvokeNoArg(obj, "get_ChoiceType")?.ToString() ?? "";
			if (obj == null)
			{
				return Array.Empty<int>();
			}
			choiceId = Convert.ToInt32(InvokeNoArg(obj, "get_ID") ?? ((object)0), CultureInfo.InvariantCulture);
			countMin = Convert.ToInt32(InvokeNoArg(obj, "get_CountMin") ?? ((object)0), CultureInfo.InvariantCulture);
			countMax = Convert.ToInt32(InvokeNoArg(obj, "get_CountMax") ?? ((object)0), CultureInfo.InvariantCulture);
			HashSet<int> unchoosable = new HashSet<int>(ReadChoiceEntityIds(InvokeNoArg(obj, "get_UnchoosableEntities") as IEnumerable));
			return (from entityId in ReadChoiceEntityIds(InvokeNoArg(obj, "get_Entities") as IEnumerable)
				where !unchoosable.Contains(entityId)
				select entityId).Distinct().Take(32).ToArray();
		}
		catch
		{
			choiceType = "";
			choiceId = 0;
			countMin = 0;
			countMax = 0;
			return Array.Empty<int>();
		}
	}

	private static IEnumerable<int> ReadChoiceEntityIds(IEnumerable values)
	{
		if (values == null)
		{
			yield break;
		}
		foreach (object value in values)
		{
			int num;
			try
			{
				num = Convert.ToInt32(value, CultureInfo.InvariantCulture);
			}
			catch
			{
				continue;
			}
			if (num > 0)
			{
				yield return num;
			}
		}
	}

	private static object GetGameState()
	{
		Type type = FindLoadedType("GameState");
		if (type == null)
		{
			return null;
		}
		return type.GetMethod("Get", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null)?.Invoke(null, null);
	}

	private static bool IsActiveGameInProgress()
	{
		object gameState = GetGameState();
		object obj = InvokeNoArg(gameState, "GetGameEntity");
		if (gameState == null || obj == null || TryInvokeBool(gameState, "IsGameOver"))
		{
			return false;
		}
		object obj2 = InvokeNoArg(gameState, "GetFriendlySidePlayer") ?? InvokeNoArg(gameState, "GetLocalSidePlayer");
		int valueOrDefault = ReadEntityTagInt(obj2, "PLAYSTATE").GetValueOrDefault();
		if (((uint)(valueOrDefault - 4) <= 2u || valueOrDefault == 8) ? true : false)
		{
			return false;
		}
		if (obj2 == null)
		{
			return ReadIntMember(gameState, "GetFriendlyPlayerId", 0) > 0;
		}
		return true;
	}

	private static object GetDeckPickerTrayDisplay()
	{
		object obj = InvokeStaticNoArg("DeckPickerTrayDisplay", "Get");
		if (obj != null)
		{
			return obj;
		}
		return (from component in UnityEngine.Object.FindObjectsOfType<Component>()
			where component != null
			select component).FirstOrDefault((Component component) => string.Equals(component.GetType().Name, "DeckPickerTrayDisplay", StringComparison.Ordinal));
	}

	private static ConstructedDeckScanResult ScanConstructedDeckPages(string requestedName, int? requestedIndex, bool stopAtMatch, bool restoreOriginalPage)
	{
		ConstructedDeckScanResult result = new ConstructedDeckScanResult();
		if (IsActiveGameInProgress())
		{
			return result;
		}
		object deckPickerTrayDisplay = GetDeckPickerTrayDisplay();
		result.LeftClaimedLoanerPage = LeaveClaimedLoanerDeckPage(deckPickerTrayDisplay);
		if (result.LeftClaimedLoanerPage)
		{
			return result;
		}
		if (deckPickerTrayDisplay != null && !TryInvokeBool(deckPickerTrayDisplay, "CustomPagesReady"))
		{
			return result;
		}
		result.OriginalPageIndex = ReadMemberAsInt(deckPickerTrayDisplay, "m_currentPageIndex", -1);
		result.FinalPageIndex = result.OriginalPageIndex;
		if (deckPickerTrayDisplay == null)
		{
			result.Decks.AddRange(ReadConstructedDeckCandidates(-1, 0));
			result.Target = FindRequestedConstructedDeck(result.Decks, requestedName, requestedIndex);
			return result;
		}
		for (int i = 0; i < 64; i++)
		{
			if (TryInvokeBool(deckPickerTrayDisplay, "IsShowingFirstPage"))
			{
				break;
			}
			int num = ReadMemberAsInt(deckPickerTrayDisplay, "m_currentPageIndex", -1);
			if (!TryInvokeSingleBoolArg(deckPickerTrayDisplay, "ShowPreviousPage", value: true))
			{
				break;
			}
			int num2 = ReadMemberAsInt(deckPickerTrayDisplay, "m_currentPageIndex", -1);
			if (num2 < 0 || num2 == num)
			{
				break;
			}
			result.UsedInternalPaging = true;
		}
		HashSet<int> hashSet = new HashSet<int>();
		for (int j = 0; j < 64; j++)
		{
			int num3 = ReadMemberAsInt(deckPickerTrayDisplay, "m_currentPageIndex", -1);
			if (!hashSet.Add(num3))
			{
				break;
			}
			result.VisitedPageIndexes.Add(num3);
			ConstructedDeckCandidate[] array = (from deck in ReadConstructedDeckCandidates(num3, j)
				orderby deck.Index
				select deck).Select((ConstructedDeckCandidate deck, int index) =>
			{
				deck.GlobalIndex = result.Decks.Count + index;
				return deck;
			}).ToArray();
			result.Decks.AddRange(array);
			ConstructedDeckCandidate constructedDeckCandidate = FindRequestedConstructedDeck(array, requestedName, requestedIndex);
			if (constructedDeckCandidate != null)
			{
				result.Target = constructedDeckCandidate;
				if (stopAtMatch)
				{
					break;
				}
			}
			if (TryInvokeBool(deckPickerTrayDisplay, "IsShowingLastPage") || TryInvokeBool(deckPickerTrayDisplay, "IsNextPageDisabled"))
			{
				result.ReachedLastPage = true;
				break;
			}
			int num4 = num3;
			if (!TryInvokeSingleBoolArg(deckPickerTrayDisplay, "ShowNextPage", value: true))
			{
				break;
			}
			int num5 = ReadMemberAsInt(deckPickerTrayDisplay, "m_currentPageIndex", -1);
			if (num5 < 0 || num5 == num4)
			{
				break;
			}
			result.UsedInternalPaging = true;
		}
		result.FinalPageIndex = ReadMemberAsInt(deckPickerTrayDisplay, "m_currentPageIndex", -1);
		if (restoreOriginalPage && result.OriginalPageIndex >= 0 && result.FinalPageIndex != result.OriginalPageIndex && TryInvokeIntBoolArgs(deckPickerTrayDisplay, "ShowPage", result.OriginalPageIndex, boolValue: true))
		{
			result.RestoredOriginalPage = true;
			result.FinalPageIndex = ReadMemberAsInt(deckPickerTrayDisplay, "m_currentPageIndex", -1);
		}
		return result;
	}

	private static object ToConstructedDeckPaginationPayload(ConstructedDeckScanResult scan)
	{
		return new
		{
			originalPageIndex = scan.OriginalPageIndex,
			leftClaimedLoanerPage = scan.LeftClaimedLoanerPage,
			finalPageIndex = scan.FinalPageIndex,
			visitedPageIndexes = scan.VisitedPageIndexes.ToArray(),
			visitedPageCount = scan.VisitedPageIndexes.Count,
			reachedLastPage = scan.ReachedLastPage,
			usedInternalPaging = scan.UsedInternalPaging,
			restoredOriginalPage = scan.RestoredOriginalPage,
			method = "DeckPickerTrayDisplay.ShowPreviousPage(bool)+ShowNextPage(bool)+ShowPage(int,bool)"
		};
	}

	private static IEnumerable<ConstructedDeckCandidate> ReadConstructedDeckCandidates(int pageIndex, int pageOrdinal)
	{
		Type visualType = FindLoadedComponentType("CollectionDeckBoxVisual");
		Component[] visibleVisuals = ((visualType == null) ? Array.Empty<Component>() : UnityEngine.Object.FindObjectsOfType(visualType).OfType<Component>().ToArray());
		HashSet<int> seen = new HashSet<int>();
		foreach (GameObject gameObject in EnumerateObjects(sort: false))
		{
			Match match = Regex.Match(gameObject.name ?? "", "^CollectionDeck\\(Clone\\)\\s*-\\s*(?<index>\\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
			if (!match.Success || !TryGetInstanceId(gameObject, out var instanceId) || !seen.Add(instanceId))
			{
				continue;
			}
			string path = GetPath(gameObject);
			if (path.IndexOf("DeckPicker", StringComparison.OrdinalIgnoreCase) < 0 && path.IndexOf("DeckTray", StringComparison.OrdinalIgnoreCase) < 0 && path.IndexOf("Tournament", StringComparison.OrdinalIgnoreCase) < 0)
			{
				continue;
			}
			int num = (int.TryParse(match.Groups["index"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : (-1));
			Component component = (from component2 in gameObject.GetComponentsInChildren<Component>(includeInactive: true)
				where component2 != null
				select component2).FirstOrDefault((Component component2) => (!(visualType != null)) ? string.Equals(component2.GetType().Name, "CollectionDeckBoxVisual", StringComparison.Ordinal) : visualType.IsAssignableFrom(component2.GetType())) ?? (from component2 in visibleVisuals
				where component2 != null && component2.gameObject != null
				where component2.transform.IsChildOf(gameObject.transform) || gameObject.transform.IsChildOf(component2.transform)
				orderby GetPath(component2.gameObject).Length descending
				select component2).FirstOrDefault();
			object obj = InvokeNoArg(component, "GetCollectionDeck");
			object obj2 = InvokeNoArg(obj, "get_IsLoanerDeck");
			if (!(obj2 is bool) || !(bool)obj2 || (ReadIntValue(InvokeNoArg(InvokeStaticNoArg("FreeDeckMgr", "Get"), "get_Status"), 0) != 2 && ReadIntValue(InvokeNoArg(InvokeStaticNoArg("FreeDeckMgr", "Get"), "get_ClaimedDeckTemplateId"), 0) <= 0))
			{
				string value = InvokeNoArg(obj, "get_Name")?.ToString() ?? ReadConstructedDeckName(gameObject);
				if (obj != null && !string.IsNullOrWhiteSpace(value))
				{
					yield return new ConstructedDeckCandidate
					{
						GameObject = gameObject,
						Visual = component,
						Index = num,
						GlobalIndex = pageOrdinal * 9 + Math.Max(0, num),
						PageIndex = pageIndex,
						PageOrdinal = pageOrdinal,
						Name = value,
						NormalizedName = NormalizeConstructedDeckName(value),
						Path = path,
						InstanceId = instanceId,
						Active = gameObject.activeInHierarchy,
						Selected = IsConstructedDeckSelected(gameObject, component)
					};
				}
			}
		}
	}

	private static ConstructedDeckCandidate FindRequestedConstructedDeck(IReadOnlyList<ConstructedDeckCandidate> decks, string requestedName, int? requestedIndex)
	{
		if (!string.IsNullOrWhiteSpace(requestedName))
		{
			return decks.FirstOrDefault((ConstructedDeckCandidate deck) => string.Equals(deck.NormalizedName, requestedName, StringComparison.OrdinalIgnoreCase));
		}
		if (requestedIndex.HasValue)
		{
			return decks.FirstOrDefault((ConstructedDeckCandidate deck) => deck.GlobalIndex == requestedIndex.Value);
		}
		if (!string.IsNullOrWhiteSpace(requestedName))
		{
			return null;
		}
		return decks.FirstOrDefault();
	}

	private static object ToConstructedDeckPayload(ConstructedDeckCandidate deck)
	{
		return new
		{
			index = deck.GlobalIndex,
			displayIndex = deck.GlobalIndex + 1,
			slotIndex = deck.Index,
			pageIndex = deck.PageIndex,
			pageDisplayIndex = deck.PageOrdinal + 1,
			name = deck.Name,
			normalizedName = deck.NormalizedName,
			path = deck.Path,
			instanceId = deck.InstanceId,
			active = deck.Active,
			selected = deck.Selected
		};
	}

	private static string ReadConstructedDeckName(GameObject deckObject)
	{
		foreach (Component item in from component in deckObject.GetComponentsInChildren<Component>(includeInactive: true)
			where component != null
			select component)
		{
			if (TryGetGameObject(item, out var gameObject) && string.Equals(gameObject.name, "DeckName", StringComparison.OrdinalIgnoreCase))
			{
				string text = NormalizeConstructedDeckName(ReadLikelyText(item));
				if (!string.IsNullOrWhiteSpace(text))
				{
					return text;
				}
			}
		}
		foreach (Component item2 in from component in deckObject.GetComponentsInChildren<Component>(includeInactive: true)
			where component != null
			select component)
		{
			string text2 = NormalizeConstructedDeckName(ReadLikelyText(item2));
			if (!string.IsNullOrWhiteSpace(text2) && !IsConstructedDeckUiText(text2))
			{
				return text2;
			}
		}
		return "";
	}

	private static bool IsConstructedDeckSelected(GameObject deckObject, Component visual)
	{
		if (IsSameUnityObject(ReadMember(GetDeckPickerTrayDisplay(), "m_selectedCustomDeckBox"), visual, deckObject))
		{
			return true;
		}
		if (visual != null)
		{
			if (!TryInvokeBool(visual, "IsSelected"))
			{
				return ReadMemberAsBool(visual, "m_isSelected", defaultValue: false);
			}
			return true;
		}
		return false;
	}

	private static string TrySelectConstructedDeckInternally(ConstructedDeckCandidate deck)
	{
		if (deck?.Visual == null)
		{
			return null;
		}
		object deckPickerTrayDisplay = GetDeckPickerTrayDisplay();
		string[] array = new string[3] { "SelectCustomDeck", "OnCustomDeckPressed", "UpdateDeckVisualsAndSelectDeck" };
		foreach (string methodName in array)
		{
			string text = TryInvokeObjectArgMethod(deckPickerTrayDisplay, methodName, deck.Visual);
			if (!string.IsNullOrWhiteSpace(text))
			{
				return text;
			}
		}
		string text2 = TryInvokeZeroArgComponentMethod(deck.Visual, "OnPress");
		string text3 = TryInvokeZeroArgComponentMethod(deck.Visual, "OnRelease");
		if (!string.IsNullOrWhiteSpace(text2) && !string.IsNullOrWhiteSpace(text3))
		{
			return text2 + "+" + text3;
		}
		return null;
	}

	private static string NormalizeConstructedDeckName(string value)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			return "";
		}
		if (Regex.IsMatch(value, "\\\\u[0-9a-fA-F]{4}"))
		{
			try
			{
				value = Regex.Unescape(value);
			}
			catch
			{
			}
		}
		string input = Regex.Replace(value.Replace("\r", " ").Replace("\n", " "), "<.*?>", " ");
		input = Regex.Replace(input, "\\s+", " ").Trim();
		if (input.Length > 64)
		{
			return "";
		}
		return input;
	}

	private static bool IsConstructedDeckUiText(string value)
	{
		if (!Regex.IsMatch(value ?? "", "^\\d+\\s*/\\s*\\d+$", RegexOptions.CultureInvariant))
		{
			return ContainsAny(value, "DeckPicker", "DeckTray", "Button", "Root", "Visual", "标准模式", "狂野模式", "休闲模式", "我的收藏", "开始");
		}
		return true;
	}

	private static object DescribeConstructedEndTurnButton(Component endTurnButton)
	{
		bool hasEndTurnOption = TryGetEndTurnOption(out var optionIndex);
		if (endTurnButton == null)
		{
			return new
			{
				exists = false,
				hasEndTurnOption = hasEndTurnOption,
				optionIndex = optionIndex,
				isDisabled = true,
				inputBlockedInternally = true,
				isInputBlocked = true,
				isInWaitingState = false,
				isInNmpState = false,
				isInYouHavePlaysState = false,
				hasNoMorePlays = false
			};
		}
		return new
		{
			exists = true,
			hasEndTurnOption = hasEndTurnOption,
			optionIndex = optionIndex,
			isDisabled = ReadMemberAsBool(endTurnButton, "IsDisabled", defaultValue: false),
			inputBlockedInternally = ReadMemberAsBool(endTurnButton, "InputBlockedInternally", defaultValue: false),
			isInputBlocked = TryInvokeBool(endTurnButton, "IsInputBlocked"),
			isInWaitingState = TryInvokeBool(endTurnButton, "IsInWaitingState"),
			isInNmpState = TryInvokeBool(endTurnButton, "IsInNMPState"),
			isInYouHavePlaysState = TryInvokeBool(endTurnButton, "IsInYouHavePlaysState"),
			hasNoMorePlays = TryInvokeBool(endTurnButton, "HasNoMorePlays")
		};
	}

	private static bool TryGetEndTurnOption(out int optionIndex)
	{
		optionIndex = -1;
		if (!(InvokeNoArg(InvokeNoArg(GetGameState(), "GetOptionsPacket"), "get_List") is IEnumerable optionList))
		{
			return false;
		}
		if (TryFindEndTurnOption(optionList, out var selectedIndex, out var _, out var _, out var _))
		{
			optionIndex = selectedIndex;
			return true;
		}
		return false;
	}

	private static bool TryFindEndTurnOption(IEnumerable optionList, out int selectedIndex, out int selectedType, out string selectedTypeName, out List<object> candidates)
	{
		selectedIndex = -1;
		selectedType = int.MinValue;
		selectedTypeName = "";
		candidates = new List<object>();
		int num = -1;
		foreach (object option in optionList)
		{
			num++;
			if (option != null)
			{
				int num2 = ReadIntMember(option, "get_Type", int.MinValue);
				string text = InvokeNoArg(option, "get_Type")?.ToString() ?? "";
				object instance = InvokeNoArg(option, "get_Main");
				object playError = DescribePlayErrorInfo(InvokeNoArg(instance, "get_PlayErrorInfo"));
				candidates.Add(new
				{
					index = num,
					type = num2,
					typeName = text,
					mainEntityId = ReadIntMember(instance, "get_ID", 0),
					playError = playError
				});
				if (num2 == 2 || string.Equals(text, "END_TURN", StringComparison.OrdinalIgnoreCase))
				{
					selectedIndex = num;
					selectedType = num2;
					selectedTypeName = text;
					return true;
				}
			}
		}
		return false;
	}

	private static void TryNotifyEndTurnButtonRequested()
	{
		try
		{
			InvokeNoArg((from component in UnityEngine.Object.FindObjectsOfType<Component>()
				where component != null
				select component).FirstOrDefault((Component component) => string.Equals(component.GetType().Name, "EndTurnButton", StringComparison.Ordinal)), "OnEndTurnRequested");
		}
		catch
		{
		}
	}

	private static int ToConstructedVisualsFormatType(string format)
	{
		string text = (format ?? "").Trim();
		if (text.Equals("wild", StringComparison.OrdinalIgnoreCase) || text.Contains("狂野"))
		{
			return 1;
		}
		if (text.Equals("casual", StringComparison.OrdinalIgnoreCase) || text.Contains("休闲"))
		{
			return 4;
		}
		if (text.Equals("standard", StringComparison.OrdinalIgnoreCase) || text.Contains("标准") || string.IsNullOrWhiteSpace(text))
		{
			return 2;
		}
		return 0;
	}

	private static bool IsSupportedConstructedVisualsFormatType(int value)
	{
		if (value != 1 && value != 2)
		{
			return value == 4;
		}
		return true;
	}

	private static bool TryInvokeVisualsFormatTypeArg(object instance, string methodName, int value, out string methodNameWithSignature, out string error)
	{
		methodNameWithSignature = "";
		error = "";
		if (instance == null)
		{
			error = "Target instance is null.";
			return false;
		}
		try
		{
			MethodInfo methodInfo = instance.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
			{
				if (!string.Equals(item.Name, methodName, StringComparison.Ordinal))
				{
					return false;
				}
				ParameterInfo[] parameters = item.GetParameters();
				return parameters.Length == 1 && (parameters[0].ParameterType.Name.Equals("VisualsFormatType", StringComparison.Ordinal) || CanPassInt(parameters[0].ParameterType));
			});
			if (methodInfo == null)
			{
				error = methodName + "(VisualsFormatType) was not found.";
				return false;
			}
			Type parameterType = methodInfo.GetParameters()[0].ParameterType;
			methodInfo.Invoke(instance, new object[1] { ConvertIntArgument(value, parameterType) });
			methodNameWithSignature = instance.GetType().Name + "." + methodInfo.Name + "(" + parameterType.Name + ")";
			return true;
		}
		catch (Exception ex)
		{
			error = FlattenInvocationException(ex);
			return false;
		}
	}

	private static object DescribeConstructedFormatState(object tray)
	{
		return new
		{
			currentVisualsFormatType = (ReadMemberAsString(tray, "m_visualsFormatType") ?? ""),
			isModeSwitchShowing = ReadMemberAsBool(tray, "IsModeSwitchShowing", defaultValue: false),
			optionsFormatType = (InvokeStaticNoArg("Options", "GetFormatType")?.ToString() ?? ""),
			optionsInRankedPlayMode = (InvokeStaticNoArg("Options", "GetInRankedPlayMode")?.ToString() ?? "")
		};
	}

	private static string FlattenInvocationException(Exception ex)
	{
		if (!(ex is TargetInvocationException) || ex.InnerException == null)
		{
			return ex.ToString();
		}
		return ex.InnerException.ToString();
	}

	private static object InvokeStaticNoArg(string typeName, string methodName)
	{
		Type type = FindLoadedType(typeName);
		if (type == null)
		{
			return null;
		}
		return type.GetMethod(methodName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null)?.Invoke(null, null);
	}

	private static float ReadTurnTimerRemainingSeconds(object turnTimer)
	{
		if (turnTimer == null)
		{
			return -1f;
		}
		try
		{
			object obj = InvokeNoArg(turnTimer, "ComputeCountdownRemainingSec");
			return (obj == null) ? (-1f) : HumanizedVisualTiming.RemainingSeconds(Convert.ToSingle(obj, CultureInfo.InvariantCulture));
		}
		catch
		{
			return -1f;
		}
	}

	private static object BuildRegionDiagnostics()
	{
		return new
		{
			environmentRegion = (Environment.GetEnvironmentVariable("REGION") ?? "").Trim(),
			launchOptionRegion = ReadBattleNetLaunchRegion(),
			currentRegion = ReadStaticPropertyAsString("Hearthstone.Util.RegionUtils", "CurrentRegion"),
			accountRegion = InvokeStaticAsString("BnetUtils", "TryGetBnetRegion"),
			gameRegion = InvokeStaticAsString("BnetUtils", "TryGetGameRegion")
		};
	}

	private static string ReadBattleNetLaunchRegion()
	{
		try
		{
			return ((FindLoadedType("Blizzard.GameService.SDK.Client.Integration.BattleNet") ?? FindLoadedType("BattleNet"))?.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
			{
				if (!string.Equals(item.Name, "GetLaunchOption", StringComparison.Ordinal))
				{
					return false;
				}
				ParameterInfo[] parameters = item.GetParameters();
				return parameters.Length == 2 && parameters[0].ParameterType == typeof(string) && parameters[1].ParameterType == typeof(bool);
			}))?.Invoke(null, new object[2] { "REGION", false })?.ToString() ?? "";
		}
		catch
		{
			return "";
		}
	}

	private static string ReadStaticPropertyAsString(string typeName, string propertyName)
	{
		try
		{
			return FindLoadedType(typeName)?.GetProperty(propertyName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null, null)?.ToString() ?? "";
		}
		catch
		{
			return "";
		}
	}

	private static string InvokeStaticAsString(string typeName, string methodName)
	{
		try
		{
			return InvokeStaticNoArg(typeName, methodName)?.ToString() ?? "";
		}
		catch
		{
			return "";
		}
	}

	private static object InvokeStaticIntArg(string typeName, string methodName, int value)
	{
		Type type = FindLoadedType(typeName);
		if (type == null)
		{
			return null;
		}
		MethodInfo methodInfo = type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
		{
			if (!string.Equals(item.Name, methodName, StringComparison.Ordinal))
			{
				return false;
			}
			ParameterInfo[] parameters = item.GetParameters();
			return parameters.Length == 1 && CanPassInt(parameters[0].ParameterType);
		});
		if (methodInfo == null)
		{
			return null;
		}
		Type parameterType = methodInfo.GetParameters()[0].ParameterType;
		return methodInfo.Invoke(null, new object[1] { ConvertIntArgument(value, parameterType) });
	}

	private static object InvokeStaticStringEnumArg(string typeName, string methodName, string stringValue, int enumValue)
	{
		Type type = FindLoadedType(typeName);
		if (type == null)
		{
			return null;
		}
		MethodInfo methodInfo = type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
		{
			if (!string.Equals(item.Name, methodName, StringComparison.Ordinal))
			{
				return false;
			}
			ParameterInfo[] parameters = item.GetParameters();
			return parameters.Length == 2 && parameters[0].ParameterType == typeof(string) && CanPassInt(parameters[1].ParameterType);
		});
		if (methodInfo == null)
		{
			return null;
		}
		Type parameterType = methodInfo.GetParameters()[1].ParameterType;
		return methodInfo.Invoke(null, new object[2]
		{
			stringValue,
			ConvertIntArgument(enumValue, parameterType)
		});
	}

	private static object InvokeIntEnumArg(object instance, string methodName, int intValue, int enumValue)
	{
		if (instance == null)
		{
			return null;
		}
		MethodInfo methodInfo = instance.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
		{
			if (!string.Equals(item.Name, methodName, StringComparison.Ordinal))
			{
				return false;
			}
			ParameterInfo[] parameters2 = item.GetParameters();
			return parameters2.Length == 2 && CanPassInt(parameters2[0].ParameterType) && CanPassInt(parameters2[1].ParameterType);
		});
		if (methodInfo == null)
		{
			return null;
		}
		ParameterInfo[] parameters = methodInfo.GetParameters();
		return methodInfo.Invoke(instance, new object[2]
		{
			ConvertIntArgument(intValue, parameters[0].ParameterType),
			ConvertIntArgument(enumValue, parameters[1].ParameterType)
		});
	}

	private static object InvokeEnumArg(object instance, string methodName, int enumValue)
	{
		if (instance == null)
		{
			return null;
		}
		MethodInfo methodInfo = instance.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
		{
			if (!string.Equals(item.Name, methodName, StringComparison.Ordinal))
			{
				return false;
			}
			ParameterInfo[] parameters = item.GetParameters();
			return parameters.Length == 1 && CanPassInt(parameters[0].ParameterType);
		});
		if (methodInfo == null)
		{
			return null;
		}
		Type parameterType = methodInfo.GetParameters()[0].ParameterType;
		return methodInfo.Invoke(instance, new object[1] { ConvertIntArgument(enumValue, parameterType) });
	}

	private static bool TryInvokeEnumArgBool(object instance, string methodName, int enumValue, bool defaultValue)
	{
		if (instance == null)
		{
			return defaultValue;
		}
		try
		{
			MethodInfo methodInfo = instance.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
			{
				if (!string.Equals(item.Name, methodName, StringComparison.Ordinal) || item.ReturnType != typeof(bool))
				{
					return false;
				}
				ParameterInfo[] parameters = item.GetParameters();
				return parameters.Length == 1 && CanPassInt(parameters[0].ParameterType);
			});
			if (methodInfo == null)
			{
				return defaultValue;
			}
			Type parameterType = methodInfo.GetParameters()[0].ParameterType;
			return (methodInfo.Invoke(instance, new object[1] { ConvertIntArgument(enumValue, parameterType) }) is bool flag) ? flag : defaultValue;
		}
		catch
		{
			return defaultValue;
		}
	}

	private static object GetGameEntity()
	{
		return InvokeNoArg(GetGameState(), "GetGameEntity");
	}

	private static Type FindLoadedType(string fullNameOrName)
	{
		if (LoadedTypeCache.TryGetValue(fullNameOrName, out var value))
		{
			return value;
		}
		Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
		foreach (Assembly assembly in assemblies)
		{
			Type type = null;
			try
			{
				type = assembly.GetType(fullNameOrName, throwOnError: false);
				if (type != null)
				{
					LoadedTypeCache[fullNameOrName] = type;
					return type;
				}
				type = assembly.GetTypes().FirstOrDefault((Type type2) => string.Equals(type2.FullName, fullNameOrName, StringComparison.Ordinal) || string.Equals(type2.Name, fullNameOrName, StringComparison.Ordinal));
			}
			catch
			{
			}
			if (type != null)
			{
				LoadedTypeCache[fullNameOrName] = type;
				return type;
			}
		}
		return null;
	}

	private static Type FindLoadedComponentType(string fullNameOrName)
	{
		string key = "component::" + fullNameOrName;
		if (LoadedTypeCache.TryGetValue(key, out var value))
		{
			return value;
		}
		Type type = FindLoadedType(fullNameOrName);
		if (type != null && typeof(Component).IsAssignableFrom(type))
		{
			LoadedTypeCache[key] = type;
			return type;
		}
		Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
		foreach (Assembly assembly in assemblies)
		{
			try
			{
				type = assembly.GetTypes().FirstOrDefault((Type type2) => typeof(Component).IsAssignableFrom(type2) && (string.Equals(type2.FullName, fullNameOrName, StringComparison.Ordinal) || string.Equals(type2.Name, fullNameOrName, StringComparison.Ordinal)));
			}
			catch
			{
				type = null;
			}
			if (type != null)
			{
				LoadedTypeCache[key] = type;
				return type;
			}
		}
		return null;
	}

	private static Component[] FindBattlegroundsStateComponents()
	{
		Type type = FindLoadedComponentType("Card");
		if (type == null)
		{
			return UnityEngine.Object.FindObjectsOfType<Component>();
		}
		List<Component> list = new List<Component>();
		list.AddRange(UnityEngine.Object.FindObjectsOfType<Transform>());
		string[] array = new string[8] { "Card", "ChoiceCardMgr", "MulliganManager", "TurnStartManager", "TurnTimer", "EndTurnButton", "ManaCrystal", "BaconEndGameScreen" };
		foreach (string text in array)
		{
			Type type2 = (string.Equals(text, "Card", StringComparison.Ordinal) ? type : FindLoadedComponentType(text));
			if (!(type2 == null))
			{
				list.AddRange(UnityEngine.Object.FindObjectsOfType(type2).OfType<Component>());
			}
		}
		return list.ToArray();
	}

	private static bool TryFindDirectGameplayStateComponents(object gameState, int maxCards, out Component[] components, out int entityMapCount, out string scanSource, HashSet<int> currentInputEntities = null)
	{
		components = Array.Empty<Component>();
		entityMapCount = 0;
		scanSource = "GameState.GetEntityMap";
		List<Component> list = new List<Component>();
		HashSet<int> hashSet = new HashSet<int>();
		object instance = InvokeNoArg(gameState, "GetEntityMap");
		entityMapCount = ReadIntMember(instance, "get_Count", 0);
		bool flag = currentInputEntities == null && entityMapCount > 512;
		if (flag)
		{
			Type type = FindLoadedComponentType("Card");
			if (type != null)
			{
				scanSource = "Unity typed live Card (large entity map)";
				foreach (Component item in UnityEngine.Object.FindObjectsOfType(type).OfType<Component>())
				{
					if (!(item == null) && hashSet.Add(item.GetInstanceID()))
					{
						list.Add(item);
						if (list.Count >= maxCards)
						{
							break;
						}
					}
				}
			}
			else
			{
				flag = false;
			}
		}
		if (!flag && InvokeNoArg(instance, "get_Values") is IEnumerable enumerable)
		{
			int num = 0;
			foreach (object item2 in enumerable)
			{
				if (item2 == null)
				{
					continue;
				}
				num++;
				string zone = InvokeNoArg(item2, "GetZone")?.ToString() ?? "";
				if (currentInputEntities != null && !ConstructedEntityReadPolicy.Include(zone, ReadIntMember(item2, "GetEntityId", 0), currentInputEntities))
				{
					continue;
				}
				string cardId = InvokeNoArg(item2, "GetCardId")?.ToString() ?? "";
				if (IsDirectGameplayEntity(item2, zone, cardId) && InvokeNoArg(item2, "GetCard") is Component component && !(component == null) && hashSet.Add(component.GetInstanceID()))
				{
					list.Add(component);
					if (list.Count >= maxCards)
					{
						break;
					}
				}
			}
			if (entityMapCount <= 0)
			{
				entityMapCount = num;
			}
		}
		string[] array = new string[5] { "ChoiceCardMgr", "MulliganManager", "TurnStartManager", "TurnTimer", "EndTurnButton" };
		for (int i = 0; i < array.Length; i++)
		{
			if (InvokeStaticNoArg(array[i], "Get") is Component component2 && component2 != null && hashSet.Add(component2.GetInstanceID()))
			{
				list.Add(component2);
			}
		}
		components = list.ToArray();
		return true;
	}

	private static bool IsDirectGameplayEntity(object entity, string zone, string cardId)
	{
		if (ContainsAny(zone, "HAND", "PLAY", "CHOICE", "SETASIDE"))
		{
			return true;
		}
		if (TryInvokeBool(entity, "IsCardButton") || TryInvokeBool(entity, "IsMoveMinionHoverTarget"))
		{
			return true;
		}
		return ContainsAny(cardId, "TB_BaconShop", "BaconShop", "BaconBuy", "BaconSell", "BaconRefresh", "BaconReroll", "BaconLock", "BaconTechUp", "DragSell");
	}

	private static Component[] FilterCurrentBattlegroundsStateComponents(IEnumerable<Component> components, int friendlyPlayerId)
	{
		List<Component> list = new List<Component>();
		List<(Component, string, int, int, string, bool)> list2 = new List<(Component, string, int, int, string, bool)>();
		foreach (Component component in components)
		{
			if (component == null)
			{
				continue;
			}
			if (!string.Equals(component.GetType().Name, "Card", StringComparison.Ordinal))
			{
				list.Add(component);
				continue;
			}
			object obj = InvokeNoArg(component, "GetEntity");
			if (obj == null || !TryGetGameObject(component, out var gameObject))
			{
				list.Add(component);
			}
			else
			{
				list2.Add((component, InvokeNoArg(obj, "GetZone")?.ToString() ?? "", ReadIntMember(obj, "GetZonePosition", 0), ReadIntMember(obj, "GetControllerId", 0), InvokeNoArg(obj, "GetCardId")?.ToString() ?? "", gameObject.activeInHierarchy));
			}
		}
		int shopPlayerId = list2.Where(((Component Component, string Zone, int ZonePosition, int PlayerId, string CardId, bool Active) card) => card.CardId.StartsWith("TB_BaconShopBob", StringComparison.OrdinalIgnoreCase)).Select(((Component Component, string Zone, int ZonePosition, int PlayerId, string CardId, bool Active) card) => card.PlayerId).FirstOrDefault((int playerId) => playerId > 0 && playerId != friendlyPlayerId);
		if (shopPlayerId <= 0)
		{
			shopPlayerId = list2.Where(((Component Component, string Zone, int ZonePosition, int PlayerId, string CardId, bool Active) card) => card.Active && card.PlayerId > 0 && card.PlayerId != friendlyPlayerId && string.Equals(card.Zone, "PLAY", StringComparison.OrdinalIgnoreCase) && card.ZonePosition > 0).GroupBy(((Component Component, string Zone, int ZonePosition, int PlayerId, string CardId, bool Active) card) => card.PlayerId).OrderByDescending((IGrouping<int, (Component Component, string Zone, int ZonePosition, int PlayerId, string CardId, bool Active)> group) => group.Count())
				.Select((IGrouping<int, (Component Component, string Zone, int ZonePosition, int PlayerId, string CardId, bool Active)> group) => group.Key)
				.FirstOrDefault();
		}
		Component[] second = list2.Where(((Component Component, string Zone, int ZonePosition, int PlayerId, string CardId, bool Active) card) => (card.Active && IsBattlegroundsControlCardId(card.CardId)) || (card.Active && card.CardId.StartsWith("TB_BaconShopBob", StringComparison.OrdinalIgnoreCase)) || (string.Equals(card.Zone, "HAND", StringComparison.OrdinalIgnoreCase) && card.ZonePosition > 0 && card.PlayerId == friendlyPlayerId) || (string.Equals(card.Zone, "PLAY", StringComparison.OrdinalIgnoreCase) && card.ZonePosition > 0 && (card.PlayerId == friendlyPlayerId || (card.Active && card.PlayerId == shopPlayerId) || (shopPlayerId <= 0 && card.Active)))).Select(((Component Component, string Zone, int ZonePosition, int PlayerId, string CardId, bool Active) card) => card.Component).ToArray();
		return list.Concat(second).ToArray();
	}

	private static bool IsBattlegroundsControlCardId(string cardId)
	{
		if (!string.Equals(cardId, "TB_BaconShop_8p_Reroll_Button", StringComparison.OrdinalIgnoreCase) && !string.Equals(cardId, "TB_BaconShopLockAll_Button", StringComparison.OrdinalIgnoreCase) && !cardId.StartsWith("TB_BaconShopTechUp", StringComparison.OrdinalIgnoreCase) && !string.Equals(cardId, "TB_BaconShop_DragSell", StringComparison.OrdinalIgnoreCase) && !string.Equals(cardId, "TB_BaconShop_DragBuy", StringComparison.OrdinalIgnoreCase))
		{
			return string.Equals(cardId, "TB_BaconShop_DragBuy_Spell", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private static Component[] LimitDirectCardComponents(IEnumerable<Component> components, int maxCards)
	{
		int cardLimit = Math.Max(0, maxCards);
		int cardCount = 0;
		return components.Where((Component component) => component == null || !string.Equals(component.GetType().Name, "Card", StringComparison.Ordinal) || cardCount++ < cardLimit).ToArray();
	}

	private static object InvokeNoArg(object instance, string methodName)
	{
		if (instance == null)
		{
			return null;
		}
		return GetCachedZeroArgMethod(instance.GetType(), methodName)?.Invoke(instance, null);
	}

	private static string TryInvokeObjectArgMethod(object instance, string methodName, object argument)
	{
		if (instance == null || argument == null)
		{
			return null;
		}
		try
		{
			MethodInfo methodInfo = instance.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
			{
				if (!string.Equals(item.Name, methodName, StringComparison.Ordinal))
				{
					return false;
				}
				ParameterInfo[] parameters = item.GetParameters();
				return parameters.Length == 1 && parameters[0].ParameterType.IsInstanceOfType(argument);
			});
			if (methodInfo == null)
			{
				return null;
			}
			methodInfo.Invoke(instance, new object[1] { argument });
			return instance.GetType().Name + "." + methodInfo.Name + "(" + methodInfo.GetParameters()[0].ParameterType.Name + ")";
		}
		catch
		{
			return null;
		}
	}

	private static string TryInvokeZeroArgComponentMethod(Component component, string methodName)
	{
		if (component == null)
		{
			return null;
		}
		try
		{
			MethodInfo methodInfo = component.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) => string.Equals(item.Name, methodName, StringComparison.Ordinal) && item.GetParameters().Length == 0);
			if (methodInfo == null)
			{
				return null;
			}
			methodInfo.Invoke(component, null);
			return component.GetType().Name + "." + methodInfo.Name + "()";
		}
		catch
		{
			return null;
		}
	}

	private static bool InvokeIntArg(object instance, string methodName, int value)
	{
		if (instance == null)
		{
			return false;
		}
		MethodInfo methodInfo = instance.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
		{
			if (!string.Equals(item.Name, methodName, StringComparison.Ordinal))
			{
				return false;
			}
			ParameterInfo[] parameters = item.GetParameters();
			return parameters.Length == 1 && CanPassInt(parameters[0].ParameterType);
		});
		if (methodInfo == null)
		{
			return false;
		}
		Type parameterType = methodInfo.GetParameters()[0].ParameterType;
		methodInfo.Invoke(instance, new object[1] { ConvertIntArgument(value, parameterType) });
		return true;
	}

	private static object InvokeIntArgObject(object instance, string methodName, int value)
	{
		if (instance == null)
		{
			return null;
		}
		try
		{
			MethodInfo methodInfo = instance.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
			{
				if (!string.Equals(item.Name, methodName, StringComparison.Ordinal))
				{
					return false;
				}
				ParameterInfo[] parameters = item.GetParameters();
				return parameters.Length == 1 && CanPassInt(parameters[0].ParameterType);
			});
			if (methodInfo == null)
			{
				return null;
			}
			Type parameterType = methodInfo.GetParameters()[0].ParameterType;
			return methodInfo.Invoke(instance, new object[1] { ConvertIntArgument(value, parameterType) });
		}
		catch
		{
			return null;
		}
	}

	private static int TryInvokeIntArgInt(object instance, string methodName, int value, int defaultValue)
	{
		if (instance == null)
		{
			return defaultValue;
		}
		try
		{
			MethodInfo methodInfo = instance.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
			{
				if (!string.Equals(item.Name, methodName, StringComparison.Ordinal))
				{
					return false;
				}
				ParameterInfo[] parameters = item.GetParameters();
				return parameters.Length == 1 && CanPassInt(parameters[0].ParameterType) && CanPassInt(item.ReturnType);
			});
			if (methodInfo == null)
			{
				return defaultValue;
			}
			Type parameterType = methodInfo.GetParameters()[0].ParameterType;
			object obj = methodInfo.Invoke(instance, new object[1] { ConvertIntArgument(value, parameterType) });
			return (obj == null) ? defaultValue : Convert.ToInt32(obj, CultureInfo.InvariantCulture);
		}
		catch
		{
			return defaultValue;
		}
	}

	private static bool TryReadBoolArrayElement(object instance, string fieldName, int index, out bool value)
	{
		value = false;
		try
		{
			if (!((instance?.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))?.GetValue(instance) is Array array) || index < 0 || index >= array.Length)
			{
				return false;
			}
			object value2 = array.GetValue(index);
			bool flag = default;
			int num;
			if (value2 is bool)
			{
				flag = (bool)value2;
				num = 1;
			}
			else
			{
				num = 0;
			}
			value = (byte)((uint)num & (flag ? 1u : 0u)) != 0;
			return true;
		}
		catch
		{
			return false;
		}
	}

	private static bool TrySetBoolArrayElement(object instance, string fieldName, int index, bool value)
	{
		try
		{
			if (!((instance?.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))?.GetValue(instance) is Array array) || index < 0 || index >= array.Length)
			{
				return false;
			}
			array.SetValue(value, index);
			return true;
		}
		catch
		{
			return false;
		}
	}

	private static bool TryInvokeIntArgBool(object instance, string methodName, int value)
	{
		if (instance == null)
		{
			return false;
		}
		MethodInfo methodInfo = instance.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
		{
			if (!string.Equals(item.Name, methodName, StringComparison.Ordinal))
			{
				return false;
			}
			ParameterInfo[] parameters = item.GetParameters();
			return parameters.Length == 1 && item.ReturnType == typeof(bool) && CanPassInt(parameters[0].ParameterType);
		});
		if (methodInfo == null)
		{
			return false;
		}
		Type parameterType = methodInfo.GetParameters()[0].ParameterType;
		object obj = methodInfo.Invoke(instance, new object[1] { ConvertIntArgument(value, parameterType) });
		bool flag = default;
		int num;
		if (obj is bool)
		{
			flag = (bool)obj;
			num = 1;
		}
		else
		{
			num = 0;
		}
		return (byte)((uint)num & (flag ? 1u : 0u)) != 0;
	}

	private static bool? TryInvokeEntityNullableBoolArgsBool(object instance, string methodName, object entity, bool? firstBoolArg, bool? secondBoolArg)
	{
		if (instance == null || entity == null)
		{
			return null;
		}
		try
		{
			return (EntityArgumentMethodCache.Get(instance.GetType(), methodName, entity.GetType(), withBools: true).Invoke(instance, entity, firstBoolArg, secondBoolArg) is bool value) ? new bool?(value) : ((bool?)null);
		}
		catch
		{
			return null;
		}
	}

	private static object InvokeEntityArg(object instance, string methodName, object entity)
	{
		if (instance == null || entity == null)
		{
			return null;
		}
		try
		{
			return EntityArgumentMethodCache.Get(instance.GetType(), methodName, entity.GetType(), withBools: false).Method?.Invoke(instance, new object[1] { entity });
		}
		catch
		{
			return null;
		}
	}

	private static bool CanPassInt(Type type)
	{
		if (!(type == typeof(int)) && !(type == typeof(short)) && !(type == typeof(long)) && !(type == typeof(uint)) && !(type == typeof(ushort)) && !(type == typeof(ulong)))
		{
			return type.IsEnum;
		}
		return true;
	}

	private static object ConvertIntArgument(int value, Type type)
	{
		if (type.IsEnum)
		{
			return Enum.ToObject(type, value);
		}
		return Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
	}

	private static int ReadIntMember(object instance, string methodName, int defaultValue)
	{
		if (instance == null)
		{
			return defaultValue;
		}
		try
		{
			object obj = InvokeNoArg(instance, methodName);
			return (obj == null) ? defaultValue : Convert.ToInt32(obj, CultureInfo.InvariantCulture);
		}
		catch
		{
			return defaultValue;
		}
	}

	private static MethodInfo GetCachedZeroArgMethod(Type type, string methodName)
	{
		string key = BuildMemberCacheKey(type, methodName);
		return ZeroArgMethodCache.GetOrAdd(key, (string _) => new CachedMethod(type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) => string.Equals(item.Name, methodName, StringComparison.Ordinal) && item.GetParameters().Length == 0))).Method;
	}

	private static object InvokeFirstNoArg(object instance, params string[] methodNames)
	{
		foreach (string methodName in methodNames)
		{
			object obj = InvokeNoArg(instance, methodName);
			if (obj != null)
			{
				return obj;
			}
		}
		return null;
	}

	private static object SafeEntitySummary(object entity)
	{
		try
		{
			Type type = entity.GetType();
			object gameState = GetGameState();
			object obj = InvokeNoArg(entity, "GetZone");
			string cardText = ((!ContainsAny(obj?.ToString() ?? "", "HAND", "CHOICE", "SETASIDE")) ? null : InvokeFirstNoArg(entity, "GetCardTextInHand")?.ToString());
			bool? hasResponse = TryInvokeEntityNullableBoolArgsBool(gameState, "HasResponse", entity, false, null);
			bool? isValidOption = TryInvokeEntityNullableBoolArgsBool(gameState, "IsValidOption", entity, false, null);
			string playError = InvokeEntityArg(gameState, "GetErrorType", entity)?.ToString();
			string playErrorParam = InvokeEntityArg(gameState, "GetErrorParam", entity)?.ToString();
			return new
			{
				type = type.FullName,
				id = InvokeNoArg(entity, "GetEntityId"),
				cardId = InvokeNoArg(entity, "GetCardId"),
				name = InvokeNoArg(entity, "GetName"),
				debugName = InvokeNoArg(entity, "GetDebugName"),
				zone = obj,
				zonePosition = InvokeNoArg(entity, "GetZonePosition"),
				cardText = cardText,
				realTimeCost = InvokeNoArg(entity, "GetRealTimeCost"),
				durability = InvokeFirstNoArg(entity, "GetDurability", "GetRealTimeDurability"),
				locationCooldown = InvokeFirstNoArg(entity, "GetLocationCooldown", "GetCooldown"),
				attack = InvokeFirstNoArg(entity, "GetATK", "GetAtk", "GetAttack"),
				health = InvokeFirstNoArg(entity, "GetHealth"),
				frozen = ReadEntityTagBool(entity, "FROZEN"),
				damage = InvokeFirstNoArg(entity, "GetDamage", "GetDamageAmount"),
				armor = InvokeFirstNoArg(entity, "GetArmor", "GetArmorAmount"),
				techLevel = InvokeFirstNoArg(entity, "GetTechLevel", "GetTier", "GetTavernTier"),
				isSpell = InvokeNoArg(entity, "IsSpell"),
				isBaconSpell = InvokeNoArg(entity, "IsBaconSpell"),
				isMinion = InvokeNoArg(entity, "IsMinion"),
				isHero = InvokeNoArg(entity, "IsHero"),
				isWeapon = InvokeNoArg(entity, "IsWeapon"),
				isHeroPower = InvokeNoArg(entity, "IsHeroPower"),
				taunt = ReadEntityTagBool(entity, "TAUNT"),
				divineShield = ReadEntityTagBool(entity, "DIVINE_SHIELD"),
				rush = ReadEntityTagBool(entity, "RUSH"),
				charge = ReadEntityTagBool(entity, "CHARGE"),
				stealth = ReadEntityTagBool(entity, "STEALTH"),
				cantBeTargetedBySpells = ReadEntityTagBool(entity, "CANT_BE_TARGETED_BY_SPELLS"),
				cantBeTargetedByHeroPowers = ReadEntityTagBool(entity, "CANT_BE_TARGETED_BY_HERO_POWERS"),
				cantBeTargetedByAbilities = ReadEntityTagBool(entity, "CANT_BE_TARGETED_BY_ABILITIES"),
				cantBeTargetedByOpponentAbilities = ReadEntityTagBool(entity, "CANT_BE_TARGETED_BY_OPPONENT_ABILITIES"),
				cantBeTargetedByOpponents = ReadEntityTagBool(entity, "CANT_BE_TARGETED_BY_OPPONENTS"),
				immune = ReadEntityTagBool(entity, "IMMUNE"),
				hasResponse = hasResponse,
				isValidOption = isValidOption,
				playError = playError,
				playErrorParam = playErrorParam
			};
		}
		catch
		{
			return entity.ToString();
		}
	}

	private static object DescribePlayErrorInfo(object playErrorInfo)
	{
		if (playErrorInfo == null)
		{
			return null;
		}
		try
		{
			return new
			{
				valid = TryInvokeBool(playErrorInfo, "IsValid"),
				playError = InvokeNoArg(playErrorInfo, "get_PlayError")?.ToString(),
				playErrorParam = InvokeNoArg(playErrorInfo, "get_PlayErrorParam")?.ToString()
			};
		}
		catch
		{
			return playErrorInfo.ToString();
		}
	}

	private static int ReadBattlegroundsLivingPlayerCount(object gameState)
	{
		if (!(gameState is GameState gameState2) || !(gameState2.GetGameEntity() is TB_BaconShop))
		{
			return -1;
		}
		GameMgr gameMgr = GameMgr.Get();
		if (gameMgr != null && !gameMgr.IsBattlegroundDuoGame())
		{
			object obj = GetCachedInstanceField(gameMgr.GetType(), "m_spectator")?.GetValue(gameMgr);
			if (obj is bool && !(bool)obj)
			{
				Player friendlySidePlayer = gameState2.GetFriendlySidePlayer();
				if (friendlySidePlayer == null || friendlySidePlayer.GetTag(GAME_TAG.PLAYSTATE) != 1 || friendlySidePlayer.GetHero() == null || friendlySidePlayer.GetHero().GetRealTimeRemainingHP() <= 0)
				{
					return -1;
				}
				Map<int, SharedPlayerInfo> playerInfoMap = gameState2.GetPlayerInfoMap();
				if (playerInfoMap == null || playerInfoMap.Values.Count != 8)
				{
					return -1;
				}
				int num = 0;
				{
					foreach (SharedPlayerInfo value in playerInfoMap.Values)
					{
						Entity entity = value?.GetPlayerHero();
						if (entity == null)
						{
							return -1;
						}
						if (entity.GetRealTimeRemainingHP() > 0)
						{
							num++;
						}
					}
					return num;
				}
			}
		}
		return -1;
	}

	private static object[] ReadBattlegroundsPlayerRatings(object gameState)
	{
		Dictionary<int, int> dictionary = new Dictionary<int, int>();
		if (!(InvokeNoArg(InvokeNoArg(gameState, "GetEntityMap"), "get_Values") is IEnumerable enumerable))
		{
			return Array.Empty<object>();
		}
		foreach (object item in enumerable)
		{
			if (item == null)
			{
				continue;
			}
			string a = InvokeNoArg(item, "GetCardType")?.ToString() ?? "";
			if (ReadEntityTagInt(item, "CARDTYPE") == 2 || string.Equals(a, "PLAYER", StringComparison.OrdinalIgnoreCase))
			{
				int num = ReadEntityTagInt(item, "PLAYER_ID") ?? ReadIntMember(item, "GetPlayerId", 0);
				int num2 = ReadEntityTagInt(item, "BACON_RATING_HIDDEN") ?? ReadEntityTagInt(item, "BACON_RATING") ?? ReadIntMember(item, "GetBattlegroundsRating", 0);
				if (num2 <= 0)
				{
					num2 = ReadIntMember(item, "GetBaconRating", 0);
				}
				if (num >= 1 && num <= 7 && num2 > 0)
				{
					dictionary[num] = num2;
				}
			}
		}
		return ((IEnumerable<KeyValuePair<int, int>>)dictionary.OrderBy((KeyValuePair<int, int> pair) => pair.Key)).Select((Func<KeyValuePair<int, int>, object>)((KeyValuePair<int, int> pair) => new
		{
			playerId = pair.Key,
			rating = pair.Value
		})).ToArray();
	}

	private static object[] ReadBattlegroundsPlayerRaceCounts()
	{
		Type type = FindLoadedComponentType("PlayerLeaderboardPlayerOverlay");
		if (type == null)
		{
			return Array.Empty<object>();
		}
		Dictionary<int, Dictionary<int, int>> dictionary = new Dictionary<int, Dictionary<int, int>>();
		foreach (Component item in from component in Resources.FindObjectsOfTypeAll(type).OfType<Component>()
			where component.gameObject.scene.IsValid()
			select component)
		{
			object obj = ReadMember(item, "HeroEntity");
			int num = ReadEntityTagInt(obj, "PLAYER_ID") ?? ReadIntMember(obj, "GetPlayerId", 0);
			bool flag = ((num < 1 || num > 8) ? true : false);
			if (flag || !(ReadMember(item, "m_raceCounts") is IEnumerable enumerable))
			{
				continue;
			}
			Dictionary<int, int> dictionary2 = new Dictionary<int, int>();
			foreach (object item2 in enumerable)
			{
				try
				{
					int num2 = Convert.ToInt32(ReadMember(item2, "Key"), CultureInfo.InvariantCulture);
					int num3 = Convert.ToInt32(ReadMember(item2, "Value"), CultureInfo.InvariantCulture);
					if (num2 > 0 && num3 > 0)
					{
						dictionary2[num2] = num3;
					}
				}
				catch
				{
				}
			}
			dictionary[num] = dictionary2;
		}
		return ((IEnumerable<KeyValuePair<int, Dictionary<int, int>>>)dictionary.OrderBy((KeyValuePair<int, Dictionary<int, int>> pair) => pair.Key)).Select((Func<KeyValuePair<int, Dictionary<int, int>>, object>)((KeyValuePair<int, Dictionary<int, int>> pair) => new
		{
			playerId = pair.Key,
			races = (from race in pair.Value
				orderby race.Key
				select new
				{
					race = race.Key,
					count = race.Value
				}).ToArray()
		})).ToArray();
	}

	private static bool ReadEntityTagBool(object entity, string tagName)
	{
		int? num = ReadEntityTagInt(entity, tagName);
		if (num.HasValue)
		{
			return num.Value > 0;
		}
		return false;
	}

	private static int? ReadEntityTagInt(object entity, string tagName)
	{
		if (entity == null || string.IsNullOrWhiteSpace(tagName))
		{
			return null;
		}
		string[] array = new string[3] { "GetTag", "GetRawTag", "GetGameTag" };
		foreach (string methodName in array)
		{
			int? num = TryInvokeEntityTagMethod(entity, methodName, tagName);
			if (num.HasValue)
			{
				return num.Value;
			}
		}
		array = new string[2] { "HasTag", "HasGameTag" };
		foreach (string methodName2 in array)
		{
			int? num2 = TryInvokeEntityTagMethod(entity, methodName2, tagName);
			if (num2.HasValue)
			{
				return num2.Value;
			}
		}
		return null;
	}

	private static int? TryInvokeEntityTagMethod(object entity, string methodName, string tagName)
	{
		try
		{
			Type entityType = entity.GetType();
			string key = entityType.FullName + "|" + methodName + "|" + tagName.ToUpperInvariant();
			MethodInfo method = EntityTagMethodCache.GetOrAdd(key, (string _) => new CachedMethod(entityType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo item) =>
			{
				if (!string.Equals(item.Name, methodName, StringComparison.Ordinal))
				{
					return false;
				}
				ParameterInfo[] parameters = item.GetParameters();
				return parameters.Length == 1 && CanPassTagArgument(parameters[0].ParameterType, tagName);
			}))).Method;
			if (method == null)
			{
				return null;
			}
			object obj = ConvertTagArgument(tagName, method.GetParameters()[0].ParameterType);
			object obj2 = method.Invoke(entity, new object[1] { obj });
			int? result;
			if (obj2 is bool value)
			{
				result = (value ? 1 : 0);
			}
			else if (obj2 is int value2)
			{
				result = value2;
			}
			else if (obj2 is short value3)
			{
				result = value3;
			}
			else if (obj2 is byte value4)
			{
				result = value4;
			}
			else if (obj2 is long num)
			{
				result = (int)num;
			}
			else
			{
				result = ((!(obj2 is Enum value5)) ? ((int?)null) : new int?(Convert.ToInt32(value5, CultureInfo.InvariantCulture)));
			}
			return result;
		}
		catch
		{
			return null;
		}
	}

	private static bool CanPassTagArgument(Type parameterType, string tagName)
	{
		int value;
		if (parameterType == typeof(int) || parameterType == typeof(short) || parameterType == typeof(byte) || parameterType == typeof(long))
		{
			return TryResolveGameTagValue(tagName, out value);
		}
		if (parameterType.IsEnum)
		{
			return Enum.GetNames(parameterType).Any((string name) => string.Equals(name, tagName, StringComparison.OrdinalIgnoreCase));
		}
		return false;
	}

	private static object ConvertTagArgument(string tagName, Type parameterType)
	{
		if (parameterType.IsEnum)
		{
			return Enum.Parse(parameterType, tagName, ignoreCase: true);
		}
		if (!TryResolveGameTagValue(tagName, out var value))
		{
			value = 0;
		}
		return ConvertIntArgument(value, parameterType);
	}

	private static bool TryResolveGameTagValue(string tagName, out int value)
	{
		string key = tagName.ToUpperInvariant();
		return (value = GameTagValueCache.GetOrAdd(key, (string _) =>
		{
			if (!TryGetGameTagType(out var tagType))
			{
				return -1;
			}
			string[] names = Enum.GetNames(tagType);
			foreach (string text in names)
			{
				if (string.Equals(text, tagName, StringComparison.OrdinalIgnoreCase))
				{
					return Convert.ToInt32(Enum.Parse(tagType, text), CultureInfo.InvariantCulture);
				}
			}
			return -1;
		})) >= 0;
	}

	private static bool TryGetGameTagType(out Type tagType)
	{
		if (_gameTagTypeResolved)
		{
			tagType = _gameTagType;
			return tagType != null;
		}
		lock (GameTagTypeLock)
		{
			if (!_gameTagTypeResolved)
			{
				string[] array = new string[3] { "GameTag", "TAG", "Hearthstone.GameTag" };
				for (int i = 0; i < array.Length; i++)
				{
					Type type = FindLoadedType(array[i]);
					if (!(type == null) && type.IsEnum)
					{
						_gameTagType = type;
						break;
					}
				}
				_gameTagTypeResolved = true;
			}
		}
		tagType = _gameTagType;
		return tagType != null;
	}

	private static object DescribeLiteCard(GameObject gameObject, Component card)
	{
		object obj = ((card == null) ? null : InvokeNoArg(card, "GetEntity"));
		return new
		{
			instanceId = gameObject.GetInstanceID(),
			name = gameObject.name,
			path = GetPath(gameObject),
			activeInHierarchy = gameObject.activeInHierarchy,
			entity = ((obj == null) ? null : SafeEntitySummary(obj))
		};
	}

	private static object DescribeLiteCardFast(GameObject gameObject, Component card, object gameState, int friendlyPlayerId, bool includeConstructedState, bool nativeTradeTags = false)
	{
		object entity = ((card == null) ? null : InvokeNoArg(card, "GetEntity"));
		if (entity == null)
		{
			return DescribeLiteCard(gameObject, card);
		}
		int num = ReadIntMember(entity, "GetEntityId", 0);
		string text = InvokeNoArg(entity, "GetCardId")?.ToString() ?? "";
		string text2 = InvokeNoArg(entity, "GetName")?.ToString() ?? gameObject.name ?? "";
		object obj = InvokeNoArg(entity, "GetZone");
		string text3 = obj?.ToString() ?? "";
		int num2 = ReadIntMember(entity, "GetZonePosition", 0);
		int num3 = ReadIntMember(entity, "GetControllerId", 0);
		int num4;
		bool? flag;
		if (gameState != null && (friendlyPlayerId <= 0 || num3 == friendlyPlayerId))
		{
			num4 = (TryInvokeBool(gameState, "IsFriendlySidePlayerTurn") ? 1 : 0);
			if (num4 != 0)
			{
				flag = TryInvokeEntityNullableBoolArgsBool(gameState, "HasResponse", entity, false, null);
				goto IL_0132;
			}
		}
		else
		{
			num4 = 0;
		}
		flag = false;
		goto IL_0132;
		IL_0132:
		bool? hasResponse = flag;
		bool? flag2 = ((num4 != 0) ? TryInvokeEntityNullableBoolArgsBool(gameState, "IsValidOption", entity, false, null) : new bool?(false));
		bool flag3 = num4 != 0 && (hasResponse == true || flag2 == false);
		bool flag4 = TryInvokeBool(entity, "IsMinion");
		string cardText;
		if (ContainsAny(text3, "HAND", "CHOICE", "SETASIDE"))
		{
			cardText = InvokeNoArg(entity, "GetCardTextInHand")?.ToString();
		}
		else
		{
			cardText = ((!((!includeConstructedState && num3 == friendlyPlayerId && string.Equals(text3, "PLAY", StringComparison.OrdinalIgnoreCase) && num2 > 0) & flag4) || string.IsNullOrWhiteSpace(text)) ? null : BattlegroundsCardTextCache.GetOrAdd(text, (string _) => InvokeNoArg(entity, "GetCardTextInHand")?.ToString() ?? ""));
		}
		bool? flag5 = (includeConstructedState ? (InvokeNoArg(entity, "CanBeTargetedBySpells") as bool?) : ((bool?)null));
		bool? flag6 = (includeConstructedState ? (InvokeNoArg(entity, "CanBeTargetedByHeroPowers") as bool?) : ((bool?)null));
		string text4 = (string.IsNullOrWhiteSpace(text) ? "_" : text);
		string text5 = $"{text2} [id={num} cardId={text4} zone={text3} zonePos={num2} player={num3}]";
		int instanceID = gameObject.GetInstanceID();
		string path = GetPath(gameObject);
		bool activeInHierarchy = gameObject.activeInHierarchy;
		string? fullName = entity.GetType().FullName;
		int realTimeCost = ReadIntMember(entity, "GetRealTimeCost", 0);
		int durability = (includeConstructedState ? ReadIntMember(entity, "GetDurability", ReadEntityTagInt(entity, "DURABILITY").GetValueOrDefault()) : 0);
		int locationCooldown = (includeConstructedState ? ReadIntMember(entity, "GetLocationCooldown", 0) : 0);
		int attack = ReadIntMember(entity, "GetATK", 0);
		int health = ReadIntMember(entity, "GetHealth", 0);
		bool frozen = ReadEntityTagBool(entity, "FROZEN");
		int damage = (includeConstructedState ? ReadIntMember(entity, "GetDamage", 0) : 0);
		int armor = (includeConstructedState ? ReadIntMember(entity, "GetArmor", 0) : 0);
		int techLevel = ReadIntMember(entity, "GetTechLevel", 0);
		bool isSpell = TryInvokeBool(entity, "IsSpell");
		bool isBaconSpell = TryInvokeBool(entity, "IsBaconSpell");
		bool isMinion = flag4;
		bool isHero = includeConstructedState && TryInvokeBool(entity, "IsHero");
		bool isWeapon = includeConstructedState && TryInvokeBool(entity, "IsWeapon");
		bool isHeroPower = includeConstructedState && TryInvokeBool(entity, "IsHeroPower");
		bool? tradeable;
		if (nativeTradeTags && num3 == friendlyPlayerId && string.Equals(text3, "HAND", StringComparison.OrdinalIgnoreCase))
		{
			int? num5 = ReadEntityTagInt(entity, "TRADEABLE");
			if (num5.HasValue)
			{
				int valueOrDefault = num5.GetValueOrDefault();
				tradeable = valueOrDefault > 0;
				goto IL_0491;
			}
		}
		tradeable = null;
		goto IL_0491;
		IL_0491:
		return new
		{
			instanceId = instanceID,
			name = text5,
			path = path,
			activeInHierarchy = activeInHierarchy,
			entity = new
			{
				type = fullName,
				id = num,
				cardId = text,
				name = text2,
				debugName = (string)null,
				zone = obj,
				zonePosition = num2,
				playerId = num3,
				cardText = cardText,
				realTimeCost = realTimeCost,
				durability = durability,
				locationCooldown = locationCooldown,
				attack = attack,
				health = health,
				frozen = frozen,
				damage = damage,
				armor = armor,
				techLevel = techLevel,
				isSpell = isSpell,
				isBaconSpell = isBaconSpell,
				isMinion = isMinion,
				isHero = isHero,
				isWeapon = isWeapon,
				isHeroPower = isHeroPower,
				tradeable = tradeable,
				taunt = (includeConstructedState && TryInvokeBool(entity, "HasTaunt")),
				divineShield = (includeConstructedState && TryInvokeBool(entity, "HasDivineShield")),
				rush = (includeConstructedState && TryInvokeBool(entity, "HasRush")),
				charge = (includeConstructedState && TryInvokeBool(entity, "HasCharge")),
				stealth = (includeConstructedState && TryInvokeBool(entity, "HasStealth")),
				cantBeTargetedBySpells = (flag5.HasValue && !flag5.Value),
				cantBeTargetedByHeroPowers = (flag6.HasValue && !flag6.Value),
				cantBeTargetedByAbilities = (includeConstructedState && ReadEntityTagBool(entity, "CANT_BE_TARGETED_BY_ABILITIES")),
				cantBeTargetedByOpponentAbilities = (includeConstructedState && ReadEntityTagBool(entity, "CANT_BE_TARGETED_BY_OPPONENT_ABILITIES")),
				cantBeTargetedByOpponents = (includeConstructedState && ReadEntityTagBool(entity, "CANT_BE_TARGETED_BY_OPPONENTS")),
				immune = (includeConstructedState && TryInvokeBool(entity, "IsImmune")),
				hasResponse = hasResponse,
				isValidOption = flag2,
				playError = ((!flag3) ? null : InvokeEntityArg(gameState, "GetErrorType", entity)?.ToString()),
				playErrorParam = ((!flag3) ? null : InvokeEntityArg(gameState, "GetErrorParam", entity)?.ToString())
			}
		};
	}

	private static object TryDescribeLiteChoiceCardFast(GameObject gameObject, object gameState, int friendlyPlayerId, bool includeConstructedState)
	{
		try
		{
			Component component = FindCardComponent(gameObject);
			return (component == null) ? null : DescribeLiteCardFast(gameObject, component, gameState, friendlyPlayerId, includeConstructedState);
		}
		catch
		{
			return null;
		}
	}

	private static bool IsFriendlyChoicesShown(Component manager)
	{
		if (!(bool.TryParse(ReadMemberAsString(manager, "m_friendlyChoicesShown"), out var result) & result))
		{
			return TryInvokeBool(manager, "IsFriendlyShown");
		}
		return true;
	}

	private static bool ContainsAny(string text, params string[] needles)
	{
		if (string.IsNullOrWhiteSpace(text))
		{
			return false;
		}
		foreach (string value in needles)
		{
			if (text.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0)
			{
				return true;
			}
		}
		return false;
	}

	private static bool IsBattlegroundsEndGamePlacementObject(GameObject gameObject)
	{
		if (!(gameObject.name ?? "").StartsWith("Placement_", StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}
		return GetPath(gameObject).IndexOf("/BaconTwoScoop", StringComparison.OrdinalIgnoreCase) >= 0;
	}

	private static int ReadBattlegroundsPlacement(object friendlySidePlayer, Component endGameScreen, bool conceded)
	{
		if (conceded)
		{
			if (!(endGameScreen == null))
			{
				object obj = GetCachedInstanceField(typeof(EndGameScreen), "m_shown")?.GetValue(endGameScreen);
				if (obj is bool && (bool)obj)
				{
					goto IL_0040;
				}
			}
			return 0;
		}
		goto IL_0040;
		IL_0040:
		int num = (conceded ? ReadMemberAsInt(endGameScreen, "m_place", 0) : ReadIntMember(endGameScreen, "get_Place", ReadMemberAsInt(endGameScreen, "m_place", 0)));
		if (num >= 1 && num <= 8)
		{
			return num;
		}
		if (endGameScreen != null && TryGetGameObject(endGameScreen, out var gameObject))
		{
			GameObject gameObject2 = (from item in gameObject.GetComponentsInChildren<Transform>(includeInactive: true)
				where item != null && item.gameObject != null
				select item.gameObject).FirstOrDefault((GameObject gameObject3) => gameObject3.activeInHierarchy && IsBattlegroundsEndGamePlacementObject(gameObject3));
			Match match = ((gameObject2 == null) ? Match.Empty : Regex.Match(gameObject2.name ?? "", "^Placement_(?<place>[1-8])(?:\\D|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
			if (match.Success && int.TryParse(match.Groups["place"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
			{
				return result;
			}
		}
		if (conceded)
		{
			return 0;
		}
		int num2 = ReadIntMember(InvokeNoArg(friendlySidePlayer, "GetHero"), "GetRealTimePlayerLeaderboardPlace", 0);
		if (num2 < 1 || num2 > 8)
		{
			return 0;
		}
		return num2;
	}

	private static bool IsConstructedEndGameObject(GameObject gameObject)
	{
		return ContainsAny(gameObject.name + " " + GetPath(gameObject), "VictoryTwoScoop", "DefeatTwoScoop", "EndGameTwoScoop", "RankChangeTwoScoop");
	}

	private static string ResolveConstructedResult(int friendlyPlayState, int opposingPlayState, GameObject endGameScreen)
	{
		bool flag = friendlyPlayState == 4;
		if (!flag)
		{
			bool flag2 = ((opposingPlayState == 5 || opposingPlayState == 8) ? true : false);
			flag = flag2;
		}
		if (flag)
		{
			return "Win";
		}
		flag = ((friendlyPlayState == 5 || friendlyPlayState == 8) ? true : false);
		if (flag || opposingPlayState == 4)
		{
			return "Loss";
		}
		if (friendlyPlayState == 6 || opposingPlayState == 6)
		{
			return "Draw";
		}
		string text = ((endGameScreen == null) ? "" : (endGameScreen.name + " " + GetPath(endGameScreen)));
		if (text.IndexOf("VictoryTwoScoop", StringComparison.OrdinalIgnoreCase) >= 0)
		{
			return "Win";
		}
		if (text.IndexOf("DefeatTwoScoop", StringComparison.OrdinalIgnoreCase) >= 0)
		{
			return "Loss";
		}
		return "Unknown";
	}

	private static bool IsLockOverlayName(string name)
	{
		return ContainsAny(name, "Lock", "Locked", "Disabled", "Cant", "CostLock");
	}

	private static void AppendActiveHandLockOverlayPaths(GameObject cardObject, Component card, int friendlyPlayerId, ICollection<string> lockOverlayPaths)
	{
		object obj = ((card == null) ? null : InvokeNoArg(card, "GetEntity"));
		if (obj == null || !string.Equals(InvokeNoArg(obj, "GetZone")?.ToString(), "HAND", StringComparison.OrdinalIgnoreCase) || (friendlyPlayerId > 0 && ReadIntMember(obj, "GetControllerId", 0) != friendlyPlayerId))
		{
			return;
		}
		Transform[] componentsInChildren = cardObject.GetComponentsInChildren<Transform>(includeInactive: true);
		foreach (Transform transform in componentsInChildren)
		{
			if (!(transform == null) && !(transform.gameObject == cardObject) && transform.gameObject.activeInHierarchy && ContainsAny(transform.gameObject.name, "Card_Hand_LiterallyUnplayable", "Card_Hand_CostLock"))
			{
				lockOverlayPaths.Add(GetPath(transform.gameObject));
			}
		}
	}

	private static bool IsBattlegroundsHeroCardId(string cardId)
	{
		if (string.IsNullOrWhiteSpace(cardId) || cardId.IndexOf("_Buddy", StringComparison.OrdinalIgnoreCase) >= 0)
		{
			return false;
		}
		if (!cardId.StartsWith("TB_BaconShop_HERO", StringComparison.OrdinalIgnoreCase) && cardId.IndexOf("_HERO_", StringComparison.OrdinalIgnoreCase) < 0)
		{
			return cardId.StartsWith("HERO_", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private static bool HasActiveDescendantNamed(GameObject root, string expectedName)
	{
		if (root != null)
		{
			return (from item in root.GetComponentsInChildren<Transform>(includeInactive: true)
				where item != null && item.gameObject != null
				select item).Any((Transform item) => item.gameObject.activeInHierarchy && string.Equals(item.gameObject.name, expectedName, StringComparison.Ordinal));
		}
		return false;
	}

	private static GameObject FindDescendantByName(GameObject root, string expectedName)
	{
		if (!(root == null))
		{
			return (from item in root.GetComponentsInChildren<Transform>(includeInactive: true)
				where item != null && item.gameObject != null
				select item.gameObject).FirstOrDefault((GameObject item) => string.Equals(item.name, expectedName, StringComparison.Ordinal));
		}
		return null;
	}

	private static bool IsLikelyPagePopupObject(string name, string path, bool active)
	{
		if (!active)
		{
			return false;
		}
		string text = name + " " + path;
		if (ContainsAny(text, "Popup", "Dialog", "Toast"))
		{
			return !ContainsAny(text, "DialogManager", "GameToastMgr", "Tooltip", "ToastMgr", "ToastBone", "PopupShadow", "PopupBone", "Popup Bone", "PopupDisplayManagerBones", "DuosPopupTutorial", "LoadingPopup", "QuestNotificationPopup.prefab", "QuestProgressToastBone", "RewardChestBone", "SocialToastBone");
		}
		return false;
	}

	private static bool IsLikelyBlockingRewardObject(string name, string path, bool active)
	{
		return RewardPopupObjectPolicy.IsLikelyBlocking(name, path, active);
	}

	private static bool IsLikelyQuestNotificationPopupObject(string name, string path)
	{
		string text = name + " " + path;
		if (!ContainsAny(text, "QuestNotificationPopup"))
		{
			return false;
		}
		return ContainsAny(text, "QuestNotificationPopup Popup Bone/QuestNotificationPopup");
	}

	private static string TryReadEntityIdFromPath(string path)
	{
		int num = (path ?? "").IndexOf("[id=", StringComparison.Ordinal);
		if (num < 0)
		{
			return null;
		}
		num += "[id=".Length;
		int num2 = path.IndexOf(' ', num);
		if (num2 <= num)
		{
			return null;
		}
		return path.Substring(num, num2 - num);
	}

	private static object ReadManaCrystals()
	{
		int? num = TryReadAvailableResources(GetGameState());
		var array = (from gameObject in EnumerateObjects()
			where gameObject.name.IndexOf("Resource_Coin", StringComparison.OrdinalIgnoreCase) >= 0
			select new
			{
				gameObject = gameObject,
				component = (from component in gameObject.GetComponents<Component>()
					where component != null
					select component).FirstOrDefault((Component component) => string.Equals(component.GetType().Name, "ManaCrystal", StringComparison.Ordinal))
			} into item
			where item.component != null
			select new
			{
				name = item.gameObject.name,
				path = GetPath(item.gameObject),
				instanceId = item.gameObject.GetInstanceID(),
				state = (ReadMemberAsString(item.component, "state") ?? ReadMemberAsString(item.component, "m_state") ?? ReadMemberAsString(item.component, "m_visibleState") ?? ""),
				visibleState = (ReadMemberAsString(item.component, "m_visibleState") ?? "")
			}).ToArray();
		return new
		{
			total = array.Length,
			ready = (num ?? array.Count(item => string.Equals(item.state, "READY", StringComparison.OrdinalIgnoreCase) || string.Equals(item.visibleState, "READY", StringComparison.OrdinalIgnoreCase))),
			visualReady = array.Count(item => string.Equals(item.state, "READY", StringComparison.OrdinalIgnoreCase) || string.Equals(item.visibleState, "READY", StringComparison.OrdinalIgnoreCase)),
			used = array.Count(item => string.Equals(item.state, "USED", StringComparison.OrdinalIgnoreCase) || string.Equals(item.visibleState, "USED", StringComparison.OrdinalIgnoreCase)),
			proposed = array.Count(item => item.state.IndexOf("PROPOSED", StringComparison.OrdinalIgnoreCase) >= 0 || item.visibleState.IndexOf("PROPOSED", StringComparison.OrdinalIgnoreCase) >= 0),
			source = (num.HasValue ? "Player.GetNumAvailableResources" : "ManaCrystal"),
			crystals = array
		};
	}

	private static int? TryReadAvailableResources(object gameState)
	{
		try
		{
			object obj = InvokeNoArg(InvokeNoArg(gameState, "GetFriendlySidePlayer") ?? InvokeNoArg(gameState, "GetLocalSidePlayer"), "GetNumAvailableResources");
			return (obj == null) ? ((int?)null) : new int?(Math.Max(0, Convert.ToInt32(obj, CultureInfo.InvariantCulture)));
		}
		catch
		{
			return null;
		}
	}

	private static string ReadMemberAsString(object instance, string name)
	{
		return ReadMember(instance, name)?.ToString();
	}

	private static object ReadMember(object instance, string name)
	{
		if (instance == null)
		{
			return null;
		}
		try
		{
			Type type = instance.GetType();
			PropertyInfo cachedInstanceProperty = GetCachedInstanceProperty(type, name);
			if (cachedInstanceProperty != null)
			{
				return cachedInstanceProperty.GetValue(instance, null);
			}
			return GetCachedInstanceField(type, name)?.GetValue(instance);
		}
		catch
		{
			return null;
		}
	}

	private static bool IsSameUnityObject(object value, Component expectedComponent, GameObject expectedGameObject)
	{
		try
		{
			if (value == null)
			{
				return false;
			}
			if (expectedComponent != null && value == expectedComponent)
			{
				return true;
			}
			if (expectedGameObject != null && value == expectedGameObject)
			{
				return true;
			}
			if (value is Component component)
			{
				if (expectedComponent != null && component.GetInstanceID() == expectedComponent.GetInstanceID())
				{
					return true;
				}
				return expectedGameObject != null && component.gameObject != null && component.gameObject.GetInstanceID() == expectedGameObject.GetInstanceID();
			}
			return value is GameObject gameObject && expectedGameObject != null && gameObject.GetInstanceID() == expectedGameObject.GetInstanceID();
		}
		catch
		{
			return false;
		}
	}

	private static int ReadMemberAsInt(object instance, string name, int defaultValue)
	{
		if (!int.TryParse(ReadMemberAsString(instance, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
		{
			return defaultValue;
		}
		return result;
	}

	private static long ReadMemberAsLong(object instance, string name, long defaultValue)
	{
		if (!long.TryParse(ReadMemberAsString(instance, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
		{
			return defaultValue;
		}
		return result;
	}

	private static bool ReadMemberAsBool(object instance, string name, bool defaultValue)
	{
		if (!bool.TryParse(ReadMemberAsString(instance, name), out var result))
		{
			return defaultValue;
		}
		return result;
	}

	private static PropertyInfo GetCachedInstanceProperty(Type type, string name)
	{
		string key = BuildMemberCacheKey(type, name);
		return InstancePropertyCache.GetOrAdd(key, (string _) =>
		{
			PropertyInfo property = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			return (property != null && property.GetIndexParameters().Length == 0) ? new CachedProperty(property) : CachedProperty.Missing;
		}).Property;
	}

	private static FieldInfo GetCachedInstanceField(Type type, string name)
	{
		string key = BuildMemberCacheKey(type, name);
		return InstanceFieldCache.GetOrAdd(key, (string _) => new CachedField(type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))).Field;
	}

	private static IEnumerable<GameObject> FindMatchingObjects(Selector selector)
	{
		if (selector.HasComponentSelector)
		{
			return EnumerateObjectsByComponent(selector);
		}
		return from gameObject in EnumerateObjects(!selector.HasExactIdentitySelector)
			where selector.Matches(gameObject)
			select gameObject;
	}

	private static GameObject ResolveObject(Selector selector)
	{
		if (selector.InstanceId.HasValue)
		{
			GameObject gameObject = ResolveGameObjectByInstanceId(selector.InstanceId.Value);
			if (gameObject != null && selector.Matches(gameObject))
			{
				return gameObject;
			}
		}
		if (!string.IsNullOrWhiteSpace(selector.Path))
		{
			try
			{
				GameObject gameObject2 = GameObject.Find(selector.Path);
				if (gameObject2 != null && selector.Matches(gameObject2))
				{
					return gameObject2;
				}
			}
			catch
			{
			}
		}
		return EnumerateObjects(!selector.HasExactIdentitySelector).FirstOrDefault((GameObject gameObject3) => selector.Matches(gameObject3));
	}

	private static GameObject ResolveGameObjectByInstanceId(int instanceId)
	{
		if (instanceId == 0 || FindObjectFromInstanceIdMethod == null)
		{
			return null;
		}
		try
		{
			object obj = FindObjectFromInstanceIdMethod.Invoke(null, new object[1] { instanceId });
			GameObject result;
			if (obj is GameObject gameObject)
			{
				result = gameObject;
			}
			else
			{
				result = ((!(obj is Component component)) ? null : component.gameObject);
			}
			return result;
		}
		catch
		{
			return null;
		}
	}

	private static IEnumerable<GameObject> EnumerateObjects(bool sort = true)
	{
		IEnumerable<GameObject> enumerable = from gameObject in UnityEngine.Object.FindObjectsOfType<GameObject>()
			where IsBridgeVisibleObject(gameObject)
			select gameObject;
		if (!sort)
		{
			return enumerable;
		}
		return enumerable.OrderBy((GameObject gameObject) => gameObject.scene.name).ThenBy(GetPath);
	}

	private static IEnumerable<GameObject> EnumerateObjectsByComponent(Selector selector)
	{
		HashSet<int> seen = new HashSet<int>();
		Type type = (string.Equals(selector.Component, "Card", StringComparison.OrdinalIgnoreCase) ? FindLoadedComponentType(selector.Component) : null);
		IEnumerable<Component> enumerable;
		if (!(type == null))
		{
			enumerable = UnityEngine.Object.FindObjectsOfType(type).OfType<Component>();
		}
		else
		{
			IEnumerable<Component> enumerable2 = UnityEngine.Object.FindObjectsOfType<Component>();
			enumerable = enumerable2;
		}
		IEnumerable<Component> enumerable3 = enumerable;
		foreach (Component item in enumerable3)
		{
			if (TryGetGameObject(item, out var gameObject) && IsBridgeVisibleObject(gameObject) && ComponentTypeMatches(item, selector.Component) && TryGetInstanceId(gameObject, out var instanceId) && seen.Add(instanceId) && selector.Matches(gameObject, componentAlreadyMatched: true))
			{
				yield return gameObject;
			}
		}
	}

	private static IEnumerable<GameObject> FindVisibleBoosterPackRewardObjects()
	{
		HashSet<int> seen = new HashSet<int>();
		Component[] array = UnityEngine.Object.FindObjectsOfType<Component>();
		foreach (Component component in array)
		{
			if (!(component == null) && ComponentTypeMatches(component, "BoosterPackReward") && TryGetGameObject(component, out var gameObject) && IsBridgeVisibleObject(gameObject) && TryGetInstanceId(gameObject, out var instanceId) && seen.Add(instanceId) && IsShownBoosterPackRewardObject(gameObject, component))
			{
				yield return gameObject;
			}
		}
	}

	private static bool IsHiddenBoosterPackRewardObject(GameObject gameObject)
	{
		try
		{
			Transform transform = ((gameObject == null) ? null : gameObject.transform);
			while (transform != null)
			{
				Component component = (from component2 in transform.gameObject.GetComponents<Component>()
					where component2 != null
					select component2).FirstOrDefault((Component component2) => ComponentTypeMatches(component2, "BoosterPackReward"));
				if (component != null)
				{
					return !IsShownBoosterPackRewardObject(transform.gameObject, component);
				}
				transform = transform.parent;
			}
		}
		catch
		{
			return false;
		}
		return false;
	}

	private static bool IsShownBoosterPackRewardObject(GameObject gameObject, Component component)
	{
		if (gameObject == null || component == null || !gameObject.activeInHierarchy)
		{
			return false;
		}
		if (ReadMemberAsBool(component, "IsShown", defaultValue: false) || ReadMemberAsBool(component, "m_shown", defaultValue: false))
		{
			return true;
		}
		try
		{
			return ReadMember(component, "m_root") is GameObject { activeSelf: not false } gameObject2 && gameObject2.activeInHierarchy;
		}
		catch
		{
			return false;
		}
	}

	private static bool IsBridgeVisibleObject(GameObject gameObject)
	{
		try
		{
			return gameObject != null && !gameObject.name.StartsWith("BepInEx", StringComparison.OrdinalIgnoreCase);
		}
		catch
		{
			return false;
		}
	}

	private static bool ComponentTypeMatches(Component component, string componentName)
	{
		if (string.IsNullOrWhiteSpace(componentName))
		{
			return false;
		}
		Type type = component.GetType();
		while (type != null)
		{
			string? obj = type.FullName ?? "";
			string text = type.Name ?? "";
			if (obj.IndexOf(componentName, StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf(componentName, StringComparison.OrdinalIgnoreCase) >= 0)
			{
				return true;
			}
			type = type.BaseType;
		}
		return false;
	}

	private static object Describe(GameObject gameObject, bool includeComponents)
	{
		RectTransform component = gameObject.GetComponent<RectTransform>();
		Renderer component2 = gameObject.GetComponent<Renderer>();
		Component component3 = (from component4 in gameObject.GetComponents<Component>()
			where component4 != null
			select component4).FirstOrDefault((Component component4) => string.Equals(component4.GetType().Name, "Card", StringComparison.Ordinal));
		object obj = ((component3 == null) ? null : InvokeNoArg(component3, "GetEntity"));
		string[] components = (includeComponents ? (from component4 in gameObject.GetComponents<Component>()
			where component4 != null
			select component4.GetType().FullName).Distinct().Take(24).ToArray() : Array.Empty<string>());
		return new
		{
			instanceId = gameObject.GetInstanceID(),
			name = gameObject.name,
			path = GetPath(gameObject),
			tag = SafeGetTag(gameObject),
			layer = gameObject.layer,
			activeSelf = gameObject.activeSelf,
			activeInHierarchy = gameObject.activeInHierarchy,
			scene = gameObject.scene.name,
			text = GetObjectText(gameObject),
			rect = ((component == null) ? null : new
			{
				component.position.x,
				component.position.y,
				component.position.z,
				component.rect.width,
				component.rect.height
			}),
			bounds = ((component2 == null) ? null : new
			{
				center = Vec(component2.bounds.center),
				size = Vec(component2.bounds.size)
			}),
			entity = ((obj == null) ? null : SafeEntitySummary(obj)),
			components = components
		};
	}

	private static object DescribeDiagnosticObject(DiagnosticObjectMatch match, bool includeComponents)
	{
		GameObject gameObject = match.GameObject;
		string[] components = (includeComponents ? (from component in gameObject.GetComponents<Component>()
			where component != null
			select component.GetType().FullName).Distinct().Take(24).ToArray() : Array.Empty<string>());
		return new
		{
			reasons = match.Reasons.ToArray(),
			instanceId = gameObject.GetInstanceID(),
			name = gameObject.name,
			path = GetPath(gameObject),
			activeSelf = gameObject.activeSelf,
			activeInHierarchy = gameObject.activeInHierarchy,
			scene = gameObject.scene.name,
			text = GetObjectText(gameObject),
			components = components
		};
	}

	private static object Vec(Vector3 value)
	{
		return new { value.x, value.y, value.z };
	}

	private static string SafeGetTag(GameObject gameObject)
	{
		try
		{
			return gameObject.tag;
		}
		catch
		{
			return "";
		}
	}

	private static string GetPath(GameObject gameObject)
	{
		Stack<string> stack = new Stack<string>();
		Transform parent = gameObject.transform;
		while (parent != null)
		{
			stack.Push(parent.name);
			parent = parent.parent;
		}
		return "/" + string.Join("/", stack.ToArray());
	}

	private static string GetObjectText(GameObject gameObject)
	{
		return GetObjectText(from component in gameObject.GetComponents<Component>()
			where component != null
			select component);
	}

	private static string ReadLikelyText(Component component)
	{
		Type type = component.GetType();
		bool tmpText = type.FullName is "TMPro.TextMeshPro" or "TMPro.TextMeshProUGUI";
		if (!(component is TextMesh) && !(component is Text) && type.FullName != "UberText" && !tmpText)
		{
			return "";
		}
		if (component.GetComponentInParent<InputField>() != null)
		{
			return "";
		}
		if (tmpText && component.GetComponentInParent(type.Assembly.GetType("TMPro.TMP_InputField", true)) != null)
		{
			return "";
		}
		if (component is TextMesh textMesh)
		{
			return textMesh.text;
		}
		if (component is Text text)
		{
			return text.text;
		}
		return (string)type.GetProperty(tmpText ? "text" : "Text").GetValue(component, null);
	}

	private static string GetObjectText(IEnumerable<Component> components)
	{
		return string.Join(" ", components.Select(ReadLikelyText).Where(text => !string.IsNullOrWhiteSpace(text)).Distinct().Take(8));
	}

	private static string BuildMemberCacheKey(Type type, string memberName)
	{
		return (type.AssemblyQualifiedName ?? type.FullName ?? type.Name) + "::" + memberName;
	}

	private static bool IsPlayErrorInfoValid(object playErrorInfo)
	{
		if (playErrorInfo == null)
		{
			return true;
		}
		if (TryInvokeBool(playErrorInfo, "IsValid"))
		{
			return true;
		}
		return string.Equals(InvokeNoArg(playErrorInfo, "get_PlayError")?.ToString(), "NONE", StringComparison.OrdinalIgnoreCase);
	}

	private BridgeResponse ConstructedDeckCardGroup(BridgeRequest request)
	{
		try
		{
			string requestedName = NormalizeConstructedDeckName(GetString(request.ArgumentsJson, "deckName"));
			if (string.IsNullOrWhiteSpace(requestedName))
			{
				return BridgeResponse.Failure("deckName is required for constructed deck cardgroup.");
			}
			object obj = InvokeStaticNoArg("CollectionManager", "Get");
			if (obj != null)
			{
				object obj2 = InvokeNoArg(obj, "AreAllDeckContentsReady");
				if (obj2 is bool && (bool)obj2)
				{
					var array = (from deck in EnumerateNewcomerConstructedDecks(obj)
						select new
						{
							Deck = deck,
							Name = NormalizeConstructedDeckName(InvokeNoArg(deck, "get_Name")?.ToString() ?? "")
						} into item
						where string.Equals(item.Name, requestedName, StringComparison.OrdinalIgnoreCase)
						select item).ToArray();
					if (array.Length != 1)
					{
						return BridgeResponse.Failure((array.Length == 0) ? "Requested constructed deck was not found in CollectionManager." : "Requested constructed deck name is ambiguous in CollectionManager.");
					}
					IEnumerable obj3 = InvokeNoArg(array[0].Deck, "GetSlots") as IEnumerable;
					KeyValuePair<string, int>[] array2 = ((obj3 != null) ? (from object slot in obj3
						where slot != null
						select new KeyValuePair<string, int>(InvokeNoArg(slot, "get_CardID")?.ToString() ?? "", ReadIntMember(slot, "get_Count", 0)) into slot
						where !string.IsNullOrWhiteSpace(slot.Key) && slot.Value > 0
						select slot).OrderBy((KeyValuePair<string, int> slot) => slot.Key, StringComparer.Ordinal).ToArray() : null) ?? Array.Empty<KeyValuePair<string, int>>();
					int num = array2.Sum((KeyValuePair<string, int> slot) => slot.Value);
					if ((num != 20 && num != 30 && num != 40) || 1 == 0)
					{
						return BridgeResponse.Failure($"Constructed deck cardgroup has invalid size {num}.");
					}
					List<KeyValuePair<string, KeyValuePair<string, int>>> list = new List<KeyValuePair<string, KeyValuePair<string, int>>>();
					if (InvokeNoArg(array[0].Deck, "GetAllSideboards") is IDictionary dictionary)
					{
						foreach (DictionaryEntry item in dictionary)
						{
							string ownerCardId = item.Key?.ToString() ?? "";
							if (!string.IsNullOrWhiteSpace(ownerCardId) && item.Value != null)
							{
								IEnumerable obj4 = InvokeNoArg(item.Value, "GetSlots") as IEnumerable;
								IEnumerable<KeyValuePair<string, int>> source = ((obj4 != null) ? (from object slot in obj4
									where slot != null
									select new KeyValuePair<string, int>(InvokeNoArg(slot, "get_CardID")?.ToString() ?? "", ReadIntMember(slot, "get_Count", 0)) into slot
									where !string.IsNullOrWhiteSpace(slot.Key) && slot.Value > 0
									select slot) : null) ?? Enumerable.Empty<KeyValuePair<string, int>>();
								list.AddRange(source.Select((KeyValuePair<string, int> slot) => new KeyValuePair<string, KeyValuePair<string, int>>(ownerCardId, slot)));
							}
						}
					}
					KeyValuePair<string, KeyValuePair<string, int>>[] array3 = list.OrderBy((KeyValuePair<string, KeyValuePair<string, int>> slot) => slot.Key, StringComparer.Ordinal).ThenBy((KeyValuePair<string, KeyValuePair<string, int>> slot) => slot.Value.Key, StringComparer.Ordinal).ToArray();
					string text = string.Join(",", array2.Select((KeyValuePair<string, int> slot) => $"{slot.Key}:{slot.Value}"));
					string cardGroup = ((array3.Length == 0) ? text : (text + "|" + string.Join(",", array3.Select((KeyValuePair<string, KeyValuePair<string, int>> slot) => $"{slot.Key}+{slot.Value.Key}:{slot.Value.Value}"))));
					return BridgeResponse.Success(new
					{
						deckName = array[0].Name,
						deckSize = num,
						entryCount = array2.Length,
						sideboardEntryCount = array3.Length,
						cardGroup = cardGroup
					});
				}
			}
			return BridgeResponse.Failure("Constructed deck contents are not ready.");
		}
		catch (Exception ex)
		{
			return BridgeResponse.Failure(FlattenInvocationException(ex));
		}
	}

	private static int GetInt(string json, string name, int defaultValue)
	{
		Match match = Regex.Match(json ?? "", "\"" + Regex.Escape(name) + "\"\\s*:\\s*(-?\\d+)");
		if (!match.Success || !int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
		{
			return defaultValue;
		}
		return result;
	}

	private static int? GetNullableInt(string json, string name)
	{
		Match match = Regex.Match(json ?? "", "\"" + Regex.Escape(name) + "\"\\s*:\\s*(-?\\d+)");
		if (!match.Success || !int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
		{
			return null;
		}
		return result;
	}

	private static List<int> GetIntArray(string json, string name)
	{
		Match match = Regex.Match(json ?? "", "\"" + Regex.Escape(name) + "\"\\s*:\\s*\\[([^\\]]*)\\]");
		if (!match.Success)
		{
			return null;
		}
		return (from Match item in Regex.Matches(match.Groups[1].Value, "-?\\d+")
			select int.TryParse(item.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : 0 into value
			where value > 0
			select value).Distinct().ToList();
	}

	private static long GetLong(string json, string name, long defaultValue)
	{
		Match match = Regex.Match(json ?? "", "\"" + Regex.Escape(name) + "\"\\s*:\\s*(-?\\d+)");
		if (!match.Success || !long.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
		{
			return defaultValue;
		}
		return result;
	}

	private static bool GetBool(string json, string name, bool defaultValue)
	{
		Match match = Regex.Match(json ?? "", "\"" + Regex.Escape(name) + "\"\\s*:\\s*(true|false)", RegexOptions.IgnoreCase);
		if (!match.Success)
		{
			return defaultValue;
		}
		return string.Equals(match.Groups[1].Value, "true", StringComparison.OrdinalIgnoreCase);
	}

	private static string GetString(string json, string name)
	{
		Match match = Regex.Match(json ?? "", "\"" + Regex.Escape(name) + "\"\\s*:\\s*\"((?:\\\\.|[^\"])*)\"");
		if (!match.Success)
		{
			return null;
		}
		return UnescapeJson(match.Groups[1].Value);
	}

	private static string ExtractObject(string json, string name)
	{
		if (json == null)
		{
			json = "";
		}
		Match match = Regex.Match(json, "\"" + Regex.Escape(name) + "\"\\s*:\\s*\\{");
		if (!match.Success)
		{
			return null;
		}
		int num = match.Index + match.Length - 1;
		int num2 = 0;
		bool flag = false;
		bool flag2 = false;
		for (int i = num; i < json.Length; i++)
		{
			char c = json[i];
			if (flag2)
			{
				flag2 = false;
			}
			else if ((c == '\\') & flag)
			{
				flag2 = true;
			}
			else if (c == '"')
			{
				flag = !flag;
			}
			else
			{
				if (flag)
				{
					continue;
				}
				switch (c)
				{
				case '{':
					num2++;
					break;
				case '}':
					num2--;
					if (num2 == 0)
					{
						return json.Substring(num, i - num + 1);
					}
					break;
				}
			}
		}
		return null;
	}

	private static string UnescapeJson(string value)
	{
		return value.Replace("\\\"", "\"").Replace("\\\\", "\\").Replace("\\/", "/")
			.Replace("\\n", "\n")
			.Replace("\\r", "\r")
			.Replace("\\t", "\t");
	}

	private static float GetFloat(string json, string name, float defaultValue)
	{
		Match match = Regex.Match(json ?? "", "\"" + Regex.Escape(name) + "\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)");
		if (!match.Success || !float.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result))
		{
			return defaultValue;
		}
		return result;
	}

	private static void ReconcileUserDeckImportOwnership(object draft, object shareable)
	{
		string[] array = (from object slot in (IEnumerable)StudioCall(draft, "GetSlotsIncludingSideboards")
			select (string)StudioCall(slot, "get_CardID")).Distinct(StringComparer.Ordinal).ToArray();
		foreach (string text in array)
		{
			StudioCall(draft, "ReconcileOwnershipOnCollectionCardAdded", text);
		}
		if (StudioDeckSignature(StudioCall(draft, "GetShareableDeck")) != StudioDeckSignature(shareable))
		{
			throw new InvalidOperationException("匹配已有卡牌版本后卡组内容不一致，未保存卡组。");
		}
		object obj = StudioCall(shareable, "get_FormatType");
		object instance = StudioCall(draft, "CountCardsByStatus", obj, false);
		object target = StudioCall(draft, "GetRuleset", obj);
		Array array2 = Array.CreateInstance(FindLoadedType("DeckRule").GetNestedType("RuleType"), 0);
		if (ReadMemberAsInt(instance, "Invalid", -1) == 0 && ReadMemberAsInt(instance, "Missing", -1) == 0)
		{
			object obj2 = StudioCall(target, "IsDeckValid", draft, array2);
			if (obj2 is bool && (bool)obj2 && Convert.ToInt32(StudioCall(draft, "GetMissingSideboardCardCount")) == 0 && Convert.ToInt32(StudioCall(draft, "GetInvalidSideboardCardCount", obj)) == 0)
			{
				return;
			}
		}
		throw new InvalidOperationException("匹配已有卡牌版本后仍有缺失或不可用卡牌，未保存卡组。");
	}

	private ImportMissingCard[] PrepareUserDeckImport(string code, out object manager, out object shareable, out long cost)
	{
		manager = StudioDeckManager();
		if (!_studioImportPending && !_newcomerCraftingInFlight)
		{
			object obj = StudioCall(manager, "IsInEditMode");
			if (!(obj is bool) || !(bool)obj)
			{
				if (StudioDeckObjects(manager).Length >= 27)
				{
					throw new InvalidOperationException("卡组槽位已满，请手动腾出空位后重试；未删除旧卡组。");
				}
				StudioDeckCreationCompatibility.Resolve(manager.GetType());
				shareable = StudioParseDeck(code);
				object format = StudioCall(shareable, "get_FormatType");
				if (Convert.ToInt32(format) != 1 && Convert.ToInt32(format) != 2)
				{
					throw new InvalidOperationException("只支持标准或狂野卡组。");
				}
				object obj2 = Activator.CreateInstance(FindLoadedType("CollectionDeck"));
				StudioCall(obj2, "FillFromShareableDeck", shareable);
				if (StudioDeckSignature(StudioCall(obj2, "GetShareableDeck")) != StudioDeckSignature(shareable))
				{
					throw new InvalidOperationException("卡组代码包含无法导入的卡牌或备牌，未创建卡组。");
				}
				Type nestedType = FindLoadedType("DeckRule").GetNestedType("RuleType");
				Array array = Array.CreateInstance(nestedType, 1);
				array.SetValue(Enum.Parse(nestedType, "PLAYER_OWNS_EACH_COPY"), 0);
				obj = StudioCall(StudioCall(obj2, "GetRuleset", format), "IsDeckValid", obj2, array);
				if (!(obj is bool) || !(bool)obj)
				{
					throw new InvalidOperationException("卡组未通过游戏卡组规则校验，未消耗粉尘。");
				}
				object instance = StudioCall(obj2, "CountCardsByStatus", format, true);
				int num = ReadMemberAsInt(instance, "Total", -1);
				int num2 = ReadMemberAsInt(instance, "Min", -1);
				int num3 = ReadMemberAsInt(instance, "Max", -1);
				if (num2 <= 0 || num < num2 || num > num3 || ReadMemberAsInt(instance, "Invalid", -1) != 0 || ((IDictionary)StudioCall(obj2, "GetAllSideboards")).Values.Cast<object>().Any((object side) => ReadMemberAsInt(StudioCall(side, "CountCardsByStatus", format, true), "Invalid", -1) != 0) || Convert.ToInt32(StudioCall(obj2, "GetMissingSideboardCardCount")) != 0)
				{
					throw new InvalidOperationException("卡组张数、卡牌格式或备牌不符合游戏规则，未消耗粉尘。");
				}
				object target = StudioCall(shareable, "get_DeckContents");
				var array2 = (from c in ((IEnumerable)StudioCall(target, "get_Cards")).Cast<object>().Concat(((IEnumerable)StudioCall(target, "get_SideboardCards")).Cast<object>())
					group c by (string)StudioCall(FindLoadedType("GameUtils"), "TranslateDbIdToCardId", StudioCall(StudioCall(c, "get_Def"), "get_Asset"), false) into g
					select new
					{
						CardId = g.Key,
						Count = g.Sum((object c) => Convert.ToInt32(StudioCall(c, "get_Qty")))
					}).ToArray();
				Dictionary<string, NewcomerCraftingCandidate> dictionary = ReadNewcomerCraftingCandidates().ToDictionary((NewcomerCraftingCandidate c) => c.CardId, StringComparer.Ordinal);
				List<ImportMissingCard> list = new List<ImportMissingCard>();
				var array3 = array2;
				foreach (var anon in array3)
				{
					string primary = StudioCall(FindLoadedType("GameUtils"), "GetBundledCardPrimaryId", anon.CardId) as string;
					if (!string.IsNullOrEmpty(primary))
					{
						if (!array2.Any(c => c.CardId == primary))
						{
							throw new InvalidOperationException("卡组中的附属卡缺少对应主卡，未消耗粉尘。");
						}
						continue;
					}
					int num5 = Convert.ToInt32(StudioCall(manager, "GetTotalNumCopiesInCollection", anon.CardId));
					if (num5 < anon.Count)
					{
						if (!dictionary.TryGetValue(anon.CardId, out var value))
						{
							throw new InvalidOperationException("缺少无法用粉尘合成普通版本的卡牌：" + anon.CardId + "；未消耗粉尘。");
						}
						list.Add(new ImportMissingCard
						{
							CardId = anon.CardId,
							Name = value.Name,
							Count = anon.Count - num5,
							Owned = num5,
							Candidate = value
						});
					}
				}
				cost = list.Sum((ImportMissingCard c) => (long)c.Count * (long)c.Candidate.BuyValue);
				if (cost > 0)
				{
					TryReadDustBalance(out var spendableDust, out var _, out var available, out var reason);
					if (!available)
					{
						throw new InvalidOperationException("无法读取可用粉尘：" + reason);
					}
					if (spendableDust < cost)
					{
						throw new InvalidOperationException($"粉尘不足：补齐普通卡需要{cost}，可用{spendableDust}；未消耗粉尘。");
					}
				}
				return list.ToArray();
			}
		}
		throw new InvalidOperationException("正在处理其他卡组或合成请求，请稍后再试。");
	}

	private BridgeResponse UserDeckImportPlan(BridgeRequest request)
	{
		try
		{
			ImportMissingCard[] source = PrepareUserDeckImport(StudioString(request.ArgumentsJson, "code"), out var manager, out var shareable, out var cost);
			return BridgeResponse.Success(new
			{
				ready = true,
				signature = StudioDeckSignature(shareable),
				format = ((Convert.ToInt32(StudioCall(shareable, "get_FormatType")) == 2) ? "Standard" : "Wild"),
				cost = cost,
				names = (from d in StudioDeckObjects(manager)
					select StudioCall(d, "get_Name")).ToArray(),
				missing = source.Select((ImportMissingCard c) => new
				{
					cardId = c.CardId,
					name = c.Name,
					count = c.Count,
					owned = c.Owned
				}).ToArray()
			});
		}
		catch (StudioDeckNotReadyException ex)
		{
			return ex.ToResponse();
		}
		catch (Exception ex2)
		{
			return BridgeResponse.Failure(ex2.GetBaseException().Message);
		}
	}

	private BridgeResponse CraftUserDeckImportCard(BridgeRequest request)
	{
		try
		{
			ImportMissingCard importMissingCard = PrepareUserDeckImport(StudioString(request.ArgumentsJson, "code"), out var _, out var _, out var _).SingleOrDefault((ImportMissingCard c) => c.CardId == StudioString(request.ArgumentsJson, "cardId"));
			if (importMissingCard == null)
			{
				return BridgeResponse.Success(new
				{
					submitted = false,
					alreadyOwned = true
				});
			}
			if (importMissingCard.Owned != GetInt(request.ArgumentsJson, "expectedOwned", -1) || importMissingCard.Count != GetInt(request.ArgumentsJson, "count", -1))
			{
				throw new InvalidOperationException("收藏已变化，请重新核对缺卡。");
			}
			string item = importMissingCard.CardId + ":" + importMissingCard.Owned;
			if (_userDeckCraftSubmissions.Contains(item))
			{
				throw new InvalidOperationException("此合成请求已提交，请等待服务器确认；不会重复消耗粉尘。");
			}
			if (_userDeckCraftSubmissions.Count >= 512)
			{
				throw new InvalidOperationException("本次客户端合成记录已满，请重启后重试。");
			}
			_userDeckCraftSubmissions.Add(item);
			if (!TrySubmitNewcomerCraftingTransaction(importMissingCard.Candidate, 0, importMissingCard.Count, out var expectedCost, out var error))
			{
				throw new InvalidOperationException(error);
			}
			return BridgeResponse.Success(new
			{
				submitted = true,
				cardId = importMissingCard.CardId,
				count = importMissingCard.Count,
				cost = expectedCost,
				premium = 0
			});
		}
		catch (StudioDeckNotReadyException ex)
		{
			return ex.ToResponse();
		}
		catch (Exception ex2)
		{
			return BridgeResponse.Failure(ex2.GetBaseException().Message);
		}
	}

	private BridgeResponse UserDeckImportCardState(BridgeRequest request)
	{
		try
		{
			return BridgeResponse.Success(new
			{
				owned = StudioCall(StudioDeckManager(), "GetTotalNumCopiesInCollection", StudioString(request.ArgumentsJson, "cardId"))
			});
		}
		catch (StudioDeckNotReadyException ex)
		{
			return ex.ToResponse();
		}
		catch (Exception ex2)
		{
			return BridgeResponse.Failure(ex2.GetBaseException().Message);
		}
	}
}
