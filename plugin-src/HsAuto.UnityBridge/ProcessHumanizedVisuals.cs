using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using HsAuto.Automation;
using UnityEngine;

namespace HsAuto.UnityBridge;

internal sealed class ProcessHumanizedVisuals : IDisposable
{
	private enum Kind
	{
		Move,
		Hover,
		Hold,
		Drag,
		Target
	}

	private sealed class Step
	{
		internal Kind Kind;

		internal Card Card;

		internal Vector3 Destination;

		internal float Duration;

		internal bool AttackArrow;
	}

	private const string PatchId = "local.hsauto.process-visuals";

	private static ProcessHumanizedVisuals _current;

	private static readonly MethodInfo UpdateManagers = AccessTools.Method(typeof(InputManager), "UpdateManagers");

	private static readonly MethodInfo MouseOver = AccessTools.Method(typeof(InputManager), "HandleMouseOverCard");

	private static readonly MethodInfo MouseOff = AccessTools.Method(typeof(InputManager), "HandleMouseOffCard");

	private static readonly MethodInfo TooltipTick = AccessTools.Method(typeof(InputManager), "ShowTooltipIfNecessary");

	private static readonly MethodInfo Grab = AccessTools.Method(typeof(InputManager), "GrabCard");

	private static readonly MethodInfo SetHeldCard = AccessTools.Method(typeof(InputManager), "SetHeldCardValue");

	private static readonly MethodInfo SetDragging = AccessTools.Method(typeof(InputManager), "SetDragging");

	private static readonly MethodInfo FireSpellDropped = AccessTools.Method(typeof(InputManager), "OnFireSpellDropped");

	private static readonly FieldInfo MousePosition = AccessTools.Field(typeof(UniversalInputManager), "m_mousePosition");

	private static readonly FieldInfo OverrideHandFocus = AccessTools.Field(typeof(ZoneHand), "m_overrideFocusCard");

	private readonly HumanizedVisualTiming _timing = new HumanizedVisualTiming(Guid.NewGuid().GetHashCode());

	private readonly HumanizedVisualPoints _points = new HumanizedVisualPoints(Guid.NewGuid().GetHashCode());

	private readonly HumanizedVisualActionPolicy _actionPolicy = new HumanizedVisualActionPolicy();

	private readonly RepeatedTargetSpellSequence _repeatedSpell = new RepeatedTargetSpellSequence();

	private string _repeatCardId = "";

	private string _repeatSourceId = "";

	private string _repeatTargetId = "";

	private bool _rapidRepeat;

	private bool _minionAttack;

	private bool _rapidAttack;

	private long _rapidAttackSequences;

	private long _rapidAttackAccepted;

	private long _directHandPowerSkips;

	private double _lastAttackDuration;

	private long _rapidRepeatSequences;

	private long _rapidRepeatAccepted;

	private readonly List<Card> _candidates = new List<Card>(32);

	private readonly List<Step> _steps = new List<Step>(8);

	private readonly Harmony _harmony = new Harmony("local.hsauto.process-visuals");

	private int _enabled = 1;

	private int _automation;

	private float _lastSnapshot = -100f;

	private float _nextIdleCheck;

	private float _nextObservation;

	private int _observedTurn = -1;

	private int _observationsInTurn;

	private int _observationLimit;

	private readonly List<int> _observedEntityIds = new List<int>(3);

	private GameEntity _observedGame;

	private GameEntity _game;

	private int _turn;

	private bool _localTurn;

	private object _options;

	private object _choices;

	private object _lastPreviewedChoices;

	private Card[] _previewChoiceCards = Array.Empty<Card>();

	private int _stepIndex;

	private float _stepStarted;

	private float _sequenceStarted;

	private bool _stepEntered;

	private bool _active;

	private bool _action;

	private bool _previewComplete;

	private bool _submitted;

	private float _submittedAt;

	private bool _arrowOwned;

	private int _viewWidth;

	private int _viewHeight;

	private RemoteActionHandler _opponentActions;

	private bool _opponentHold;

	private Card _hovered;

	private ZoneHand _hoveredHand;

	private Card _previousHandFocus;

	private float _hoverVisibleAt = -1f;

	private float _nextHoverRepair;

	private int _hoverRepairs;

	private int _hoverRenderedFrames;

	private int _hoverVisibility;

	private object[] _recentIdleHovers = Array.Empty<object>();

	private Card _held;

	private Card _source;

	private Card _target;

	private TAG_ZONE _sourceZone;

	private TAG_ZONE _targetZone;

	private Vector3 _cursor;

	private Vector3 _segmentStart;

	private Vector3 _segmentEnd;

	private Vector3 _bend;

	private Vector3 _heldStart;

	private Vector3 _heldOffset;

	private bool _hasCursor;

	private bool _cursorDown;

	private Texture2D _upTexture;

	private Texture2D _dragTexture;

	private Vector2 _upHotspot;

	private Vector2 _dragHotspot;

	private long _dragSequences;

	private long _attackSequences;

	private long _hoverSequences;

	private long _choiceSequences;

	private long _cancelled;

	private long _cursorFrames;

	private long _heldFrames;

	private long _arrowFrames;

	private long _tooltipFrames;

	private long _activeFrames;

	private long _tickTicks;

	private long _maxTickTicks;

	private long _previewRequests;

	private long _unavailableSkips;

	private long _urgentSkips;

	private long _occupiedSkips;

	private long _visibilitySkips;

	private long _placementCompletions;

	private long _placementTimeouts;

	private long _handHoverSequences;

	private long _minionHoverSequences;

	private long _handHoverVisibleFrames;

	private long _minionHoverVisibleFrames;

	private int _lastChoiceHoverEntityId;

	private int _lastChoiceSelectedEntityId;

	private string _lastCancellation = "";

	private string _availability = "not-observed";

	private float _timerRemaining;

	private int _timerState;

	private TurnTimer _watchedTimer;

	private GameEntity _timedOutGame;

	private int _timedOutTurn;

	private string _lastError = "";

	private string _lastKind = "";

	private bool _ready;

	internal bool Active => _active;

	internal bool ActionActive
	{
		get
		{
			if (_active && _action && !_previewComplete)
			{
				return !_submitted;
			}
			return false;
		}
	}

	internal bool ActionContextValid { get; private set; }

	internal string CancellationReason => _lastCancellation;

	internal bool Enabled => Volatile.Read(ref _enabled) != 0;

	internal ProcessHumanizedVisuals()
	{
		_current = this;
		try
		{
			if (UpdateManagers == null || MouseOver == null || MouseOff == null || TooltipTick == null || Grab == null || SetHeldCard == null || SetDragging == null || FireSpellDropped == null || MousePosition == null || OverrideHandFocus == null)
			{
				throw new MissingMethodException("Native visual input methods unavailable.");
			}
			HarmonyMethod prefix = new HarmonyMethod(typeof(ProcessHumanizedVisuals), "AllowNativeInput");
			_harmony.Patch(AccessTools.Method(typeof(InputManager), "Update"), prefix);
			_harmony.Patch(AccessTools.Method(typeof(ZoneHand), "HandleInput"), prefix);
			_harmony.Patch(AccessTools.Method(typeof(ZoneHand), "UpdateLayout", new Type[3]
			{
				typeof(Card),
				typeof(bool),
				typeof(int)
			}), new HarmonyMethod(typeof(ProcessHumanizedVisuals), "KeepIdleHandFocus"));
			string[] array = new string[3] { "Show", "Hide", "SetMode" };
			foreach (string name in array)
			{
				_harmony.Patch(AccessTools.Method(typeof(PegCursor), name), prefix);
			}
			_ready = true;
		}
		catch (Exception ex)
		{
			_lastError = ex.GetBaseException().Message;
			_harmony.UnpatchSelf();
		}
	}

	private static bool AllowNativeInput()
	{
		if (_current != null)
		{
			return !_current._active;
		}
		return true;
	}

	private static void KeepIdleHandFocus(ZoneHand __instance, ref Card cardMousedOver)
	{
		ProcessHumanizedVisuals current = _current;
		if (current != null && current._active && !current._action && current.Enabled && Volatile.Read(ref current._automation) != 0 && !(current._hoveredHand != __instance) && !(current._hovered == null) && !(current._hovered.GetZone() != __instance))
		{
			GameState gameState = GameState.Get();
			if (gameState != null && gameState.GetGameEntity() == current._game && gameState.GetTurn() == current._turn && !gameState.IsFriendlySidePlayerTurn())
			{
				cardMousedOver = current._hovered;
			}
		}
	}

	internal void Configure(bool enabled, bool automation)
	{
		Volatile.Write(ref _enabled, enabled ? 1 : 0);
		Volatile.Write(ref _automation, automation ? 1 : 0);
	}

	internal void ObserveSnapshot(bool constructed)
	{
		_lastSnapshot = (constructed ? Time.realtimeSinceStartup : (-100f));
	}

	private bool Available()
	{
		GameState gameState = GameState.Get();
		ref string availability = ref _availability;
		string text;
		if (_ready)
		{
			if (Enabled)
			{
				if (Volatile.Read(ref _automation) != 0)
				{
					if (Time.realtimeSinceStartup - _lastSnapshot >= 8f)
					{
						text = "snapshot-expired";
					}
					else if (gameState == null || !gameState.IsMainPhase() || gameState.IsGameOverNowOrPending())
					{
						text = "phase";
					}
					else if (gameState.IsMulliganManagerActive())
					{
						text = "mulligan";
					}
					else if (GameMgr.Get() == null || GameMgr.Get().IsBattlegroundsMatchOrTutorial())
					{
						text = "mode";
					}
					else
					{
						text = ((InputManager.Get() == null || Camera.main == null) ? "native-input" : "ready");
					}
				}
				else
				{
					text = "automation-inactive";
				}
			}
			else
			{
				text = "disabled";
			}
		}
		else
		{
			text = "native-methods";
		}
		availability = text;
		return _availability == "ready";
	}

	private static bool TraditionalMatch()
	{
		GameMgr gameMgr = GameMgr.Get();
		if (gameMgr != null)
		{
			PegasusShared.GameType gameType = gameMgr.GetGameType();
			if ((int)gameType == 2 || (uint)(gameType - 7) <= 1u)
			{
				return true;
			}
		}
		return false;
	}

	private void ObserveTimerState(TurnTimerState state)
	{
		_timedOutGame = null;
		if (state == TurnTimerState.TIMEOUT)
		{
			GameState gameState = GameState.Get();
			if (gameState != null && gameState.IsFriendlySidePlayerTurn())
			{
				_timedOutGame = gameState.GetGameEntity();
				_timedOutTurn = gameState.GetTurn();
			}
		}
	}

	private void WatchTimer(TurnTimer timer)
	{
		if (timer != _watchedTimer)
		{
			if (_watchedTimer != null)
			{
				_watchedTimer.OnStateChanged -= ObserveTimerState;
			}
			_watchedTimer = timer;
			_timedOutGame = null;
			if (timer != null)
			{
				timer.OnStateChanged += ObserveTimerState;
			}
		}
	}

	private bool Urgent(bool localTurn = true)
	{
		TurnTimer turnTimer = TurnTimer.Get();
		WatchTimer(turnTimer);
		if (turnTimer == null)
		{
			return false;
		}
		_timerRemaining = HumanizedVisualTiming.RemainingSeconds(turnTimer.ComputeCountdownRemainingSec());
		TurnTimerState turnTimerState = turnTimer.GetCurrentTurnTimerState();
		_timerState = (int)turnTimerState;
		bool timedOut = turnTimerState == TurnTimerState.TIMEOUT;
		bool rope = turnTimer.IsRopeActive();
		bool urgent = HumanizedVisualTiming.IsUrgent(rope, timedOut, _timerRemaining);
		if (!urgent || (localTurn && !timedOut) || !TraditionalMatch())
		{
			return urgent;
		}
		GameState gameState = GameState.Get();
		if (gameState == null)
		{
			return urgent;
		}
		return HumanizedVisualTiming.IsLocalUrgency(localTurn, rope, timedOut, _timerRemaining, gameState.GetGameEntity(), gameState.GetTurn(), _timedOutGame, _timedOutTurn);
	}

	private static bool Visible(Card card)
	{
		if (card != null && card.gameObject.activeInHierarchy && card.GetEntity() != null && card.IsActorReady())
		{
			return card.IsInputEnabled();
		}
		return false;
	}

	private static bool ReadyToGrab(Card card)
	{
		if (Visible(card) && card.GetZone() is ZoneHand zoneHand && zoneHand.IsInputEnabled() && zoneHand.GetCards().Contains(card) && card.GetActor() != null)
		{
			return !card.IsMoving();
		}
		return false;
	}

	internal bool TryPreview(Card source, Card target, int boardPosition, bool discover, bool attack = false, int choiceIndex = -1)
	{
		_previewRequests++;
		if (_active)
		{
			Finish(cancelled: false);
		}
		_repeatCardId = "";
		_rapidRepeat = false;
		_minionAttack = (_rapidAttack = false);
		ActionContextValid = true;
		if (!Available() || !GameState.Get().IsFriendlySidePlayerTurn())
		{
			_unavailableSkips++;
			return false;
		}
		if (Urgent())
		{
			_urgentSkips++;
			return false;
		}
		if (!(InputManager.Get().GetHeldCard() != null))
		{
			TargetReticleManager targetReticleManager = TargetReticleManager.Get();
			if ((object)targetReticleManager == null || !targetReticleManager.IsActive())
			{
				_steps.Clear();
				_timing.BeginMovementSequence();
				if (discover)
				{
					ChoiceCardMgr choiceCardMgr = ChoiceCardMgr.Get();
					Network.EntityChoices friendlyEntityChoices = GameState.Get().GetFriendlyEntityChoices();
					if (choiceCardMgr == null || !choiceCardMgr.IsFriendlyShown() || choiceCardMgr.HasSubOption() || friendlyEntityChoices == null || friendlyEntityChoices == _lastPreviewedChoices)
					{
						return false;
					}
					if (choiceCardMgr.GetFriendlyCards().Count > 32)
					{
						return false;
					}
					_lastPreviewedChoices = friendlyEntityChoices;
					if (!_timing.ObserveChoice())
					{
						return false;
					}
					_candidates.Clear();
					foreach (Card friendlyCard in choiceCardMgr.GetFriendlyCards())
					{
						if (friendlyCard != null && friendlyCard.GetEntity() != null)
						{
							_candidates.Add(friendlyCard);
						}
					}
					_candidates.Sort(CompareChoices);
					if (choiceIndex < 0 || choiceIndex >= _candidates.Count)
					{
						return false;
					}
					Card card = _candidates[choiceIndex];
					if (!Visible(card))
					{
						return false;
					}
					_candidates.RemoveAt(choiceIndex);
					_candidates.RemoveAll((Card card3) => !Visible(card3));
					int num = _timing.ChoiceCount(_candidates.Count + 1);
					_previewChoiceCards = choiceCardMgr.GetFriendlyCards().ToArray();
					if (num > 1)
					{
						int index = _timing.Pick(_candidates.Count);
						Card card2 = _candidates[index];
						AddHover(card2, (float)_timing.Between(1.0, 1.5));
					}
					AddHover(card, (float)_timing.Between(1.0, 1.5));
					_lastChoiceSelectedEntityId = card.GetEntity().GetEntityId();
					_choiceSequences++;
					_lastKind = "discover";
				}
				else if (attack)
				{
					if (!Visible(source) || !Visible(target) || source.GetEntity().GetZone() != TAG_ZONE.PLAY || !source.GetEntity().IsControlledByFriendlySidePlayer() || (!source.GetEntity().IsMinion() && !source.GetEntity().IsHero()))
					{
						_visibilitySkips++;
						return false;
					}
					_minionAttack = source.GetEntity().IsMinion();
					GameState gameState = GameState.Get();
					_rapidAttack = _minionAttack && _actionPolicy.IsConsecutiveMinionAttack(gameState.GetGameEntity(), gameState.GetTurn(), Time.realtimeSinceStartup);
					Vector3 sourcePoint = ScreenPoint(source, _minionAttack ? VisualContact.MinionAttack : VisualContact.HeroAttack);
					Vector3 targetPoint = ScreenPoint(target);
					double num2 = _timing.AttackMoveDuration(_rapidAttack, MovementDistance(CursorOrigin(), sourcePoint));
					double num3 = _timing.AttackAimDuration(_rapidAttack, MovementDistance(sourcePoint, targetPoint));
					_lastAttackDuration = num2 + num3;
					_steps.Add(new Step
					{
						Kind = Kind.Move,
						Card = source,
						Destination = sourcePoint,
						Duration = (float)num2
					});
					_steps.Add(new Step
					{
						Kind = Kind.Target,
						Card = target,
						Destination = targetPoint,
						Duration = (float)num3,
						AttackArrow = true
					});
					if (_rapidAttack)
					{
						_rapidAttackSequences++;
					}
					_attackSequences++;
					_lastKind = "attack";
				}
				else
				{
					if (!ReadyToGrab(source) || source.GetEntity().GetZone() != TAG_ZONE.HAND || !source.GetEntity().IsControlledByFriendlySidePlayer() || (target != null && !Visible(target)))
					{
						_visibilitySkips++;
						return false;
					}
					if (source.GetEntity().IsSpell() && target != null && target.GetEntity().IsMinion() && target.GetEntity().IsControlledByFriendlySidePlayer())
					{
						_repeatCardId = source.GetEntity().GetCardId();
						_repeatSourceId = source.GetEntity().GetEntityId().ToString();
						_repeatTargetId = target.GetEntity().GetEntityId().ToString();
						GameState gameState2 = GameState.Get();
						_rapidRepeat = _repeatedSpell.IsContinuation(gameState2.GetGameEntity(), gameState2.GetTurn(), _repeatCardId, _repeatSourceId, _repeatTargetId, Time.realtimeSinceStartup);
					}
					Vector3 destination = ScreenPoint(source, VisualContact.HandDrag);
					ZonePlay battlefieldZone = GameState.Get().GetFriendlySidePlayer().GetBattlefieldZone();
					List<Card> cards = battlefieldZone.GetCards();
					Vector3 position = battlefieldZone.transform.position;
					if (cards.Count > 0)
					{
						int num4 = Math.Max(0, Math.Min(cards.Count, (boardPosition > 0) ? (boardPosition - 1) : cards.Count));
						if (num4 != 0)
						{
							position = ((num4 == cards.Count) ? (cards[cards.Count - 1].transform.position + Vector3.right * 1.4f) : ((cards[num4 - 1].transform.position + cards[num4].transform.position) * 0.5f));
						}
						else
						{
							position = cards[0].transform.position + Vector3.left * 1.4f;
						}
					}
					Vector3 destination2 = Camera.main.WorldToScreenPoint(position);
					double distance = MovementDistance(CursorOrigin(), destination);
					double distance2 = MovementDistance(destination, destination2);
					_steps.Add(new Step
					{
						Kind = Kind.Move,
						Card = source,
						Destination = destination,
						Duration = (float)(_rapidRepeat ? _timing.MovementDuration(0.1, 0.18, distance) : _timing.TravelDuration(distance))
					});
					_steps.Add(new Step
					{
						Kind = Kind.Hold,
						Card = source,
						Destination = destination,
						Duration = (float)(_rapidRepeat ? _timing.Between(0.035, 0.075) : _timing.Between(0.09, 0.18))
					});
					_steps.Add(new Step
					{
						Kind = Kind.Drag,
						Card = source,
						Destination = destination2,
						Duration = (float)(_rapidRepeat ? _timing.MovementDuration(0.16, 0.28, distance2) : _timing.DragDuration(distance2))
					});
					if (target != null)
					{
						Vector3 targetPoint2 = ScreenPoint(target);
						double distance3 = MovementDistance(destination2, targetPoint2);
						_steps.Add(new Step
						{
							Kind = Kind.Target,
							Card = target,
							Destination = targetPoint2,
							Duration = (float)(_rapidRepeat ? _timing.MovementDuration(0.1, 0.18, distance3) : _timing.MovementDuration(0.32, 0.55, distance3))
						});
					}
					_dragSequences++;
					if (_rapidRepeat)
					{
						_rapidRepeatSequences++;
					}
					_lastKind = "drag";
				}
				if (string.IsNullOrEmpty(_repeatCardId))
				{
					_repeatedSpell.Reset();
				}
				if (!_minionAttack)
				{
					_actionPolicy.Reset();
				}
				Begin(action: true, source, target);
				return true;
			}
		}
		_occupiedSkips++;
		return false;
	}

	private bool ChoicesUnchanged()
	{
		List<Card> list = ChoiceCardMgr.Get()?.GetFriendlyCards();
		if (list == null || list.Count != _previewChoiceCards.Length)
		{
			return false;
		}
		for (int i = 0; i < list.Count; i++)
		{
			if (list[i] != _previewChoiceCards[i])
			{
				return false;
			}
		}
		return true;
	}

	private static int CompareChoices(Card left, Card right)
	{
		int num = left.GetEntity().GetZonePosition().CompareTo(right.GetEntity().GetZonePosition());
		if (num == 0)
		{
			return left.GetEntity().GetEntityId().CompareTo(right.GetEntity().GetEntityId());
		}
		return num;
	}

	private void AddHover(Card card, float duration, VisualContact? contact = null)
	{
		Vector3 destination = ScreenPoint(card, contact);
		_steps.Add(new Step
		{
			Kind = Kind.Move,
			Card = card,
			Destination = destination,
			Duration = (float)_timing.TravelDuration()
		});
		_steps.Add(new Step
		{
			Kind = Kind.Hover,
			Card = card,
			Destination = destination,
			Duration = duration
		});
	}

	private Vector3 CursorOrigin()
	{
		if (!_hasCursor)
		{
			_cursor = new Vector3((float)Screen.width * (float)_timing.Between(0.35, 0.65), (float)Screen.height * 0.38f, 0f);
			_hasCursor = true;
		}
		return _cursor;
	}

	private static double MovementDistance(Vector3 from, Vector3 to)
	{
		return Vector2.Distance(new Vector2(from.x, from.y), new Vector2(to.x, to.y)) / (float)Math.Max(1, Screen.height);
	}

	private Vector3 ScreenPoint(Card card, VisualContact? contact = null)
	{
		Zone zone = card.GetZone();
		ZoneHand zoneHand = zone as ZoneHand;
		CardStandIn cardStandIn = zoneHand?.GetStandIn(card);
		Camera main = Camera.main;
		Vector3 point = main.WorldToScreenPoint((cardStandIn != null) ? cardStandIn.transform.position : card.transform.position);
		if (!contact.HasValue || point.z <= 0f || !TraditionalMatch())
		{
			return point;
		}
		Actor actor = card.GetActor();
		MeshRenderer meshRenderer = (actor != null) ? actor.GetMeshRenderer(false) : null;
		if (meshRenderer == null)
		{
			return point;
		}
		Bounds bounds = meshRenderer.bounds;
		Vector3 delta = main.WorldToScreenPoint(bounds.max) - main.WorldToScreenPoint(bounds.min);
		float width = Math.Abs(delta.x);
		float height = Math.Abs(delta.y);
		float handSpacing = (zoneHand != null && zoneHand.GetCards().Count > 1) ? zoneHand.GetCardWidth() : width;
		(float x, float y) offset = _points.Sample(contact.Value, width, height, handSpacing, Math.Min(point.x, (float)Screen.width - point.x), Math.Min(point.y, (float)Screen.height - point.y));
		point.x += offset.x;
		point.y += offset.y;
		return point;
	}

	private void Begin(bool action, Card source, Card target)
	{
		GameState gameState = GameState.Get();
		_game = gameState.GetGameEntity();
		_turn = gameState.GetTurn();
		_localTurn = gameState.IsFriendlySidePlayerTurn();
		_options = gameState.GetOptionsPacket();
		_choices = gameState.GetFriendlyEntityChoices();
		_source = source;
		_target = target;
		_opponentActions = (action ? RemoteActionHandler.Get() : null);
		_sourceZone = ((source != null) ? source.GetEntity().GetZone() : TAG_ZONE.INVALID);
		_targetZone = ((target != null) ? target.GetEntity().GetZone() : TAG_ZONE.INVALID);
		_action = action;
		_previewComplete = (_submitted = false);
		_active = true;
		_stepIndex = 0;
		_stepEntered = false;
		_sequenceStarted = Time.realtimeSinceStartup;
		CursorOrigin();
		_viewWidth = Screen.width;
		_viewHeight = Screen.height;
		PegCursor pegCursor = PegCursor.Get();
		if (pegCursor != null)
		{
			_upTexture = pegCursor.m_cursorUp;
			_dragTexture = pegCursor.m_cursorDrag;
			_upHotspot = pegCursor.m_cursorUpHotspot;
			_dragHotspot = pegCursor.m_cursorDragHotspot;
		}
		UpdateManagers.Invoke(InputManager.Get(), null);
	}

	internal void Tick()
	{
		if (!_active && (Time.realtimeSinceStartup < _nextIdleCheck || !Enabled || Volatile.Read(ref _automation) == 0))
		{
			return;
		}
		long timestamp = Stopwatch.GetTimestamp();
		try
		{
			if (!_active)
			{
				_nextIdleCheck = Time.realtimeSinceStartup + 0.5f;
				TryIdleHover();
				return;
			}
			_activeFrames++;
			if (_submitted)
			{
				TickPlacement();
				return;
			}
			if (!ContextValid())
			{
				Finish(cancelled: true);
				return;
			}
			if (Urgent(_localTurn))
			{
				CompletePreview();
				return;
			}
			if (_stepIndex >= _steps.Count)
			{
				CompletePreview();
				return;
			}
			Step step = _steps[_stepIndex];
			if (!Visible(step.Card))
			{
				_visibilitySkips++;
				CompletePreview();
				return;
			}
			if (!_stepEntered && step.Kind == Kind.Hold && !ReadyToGrab(step.Card))
			{
				_visibilitySkips++;
				CompletePreview();
				return;
			}
			ResizePreview(Screen.width, Screen.height);
			if (!_stepEntered)
			{
				Enter(step);
			}
			float num = Math.Min(1f, (Time.realtimeSinceStartup - _stepStarted) / step.Duration);
			float num2 = (float)HumanizedVisualTiming.Ease(num);
			if (step.Kind == Kind.Move || step.Kind == Kind.Drag || step.Kind == Kind.Target)
			{
				_cursor = Vector3.Lerp(_segmentStart, _segmentEnd, num2) + _bend * (4f * num2 * (1f - num2));
				if (step.Kind == Kind.Drag && _held != null)
				{
					Ray ray = Camera.main.ScreenPointToRay(_cursor);
					if (new Plane(Vector3.up, new Vector3(0f, _heldStart.y, 0f)).Raycast(ray, out var enter))
					{
						_held.transform.position = ray.GetPoint(enter) + _heldOffset * (1f - num2);
					}
					_heldFrames++;
				}
			}
			else if (step.Kind == Kind.Hover)
			{
				if (_action)
				{
					TooltipTick.Invoke(InputManager.Get(), null);
					Card hovered = _hovered;
					if ((object)hovered != null && hovered.IsShowingTooltip())
					{
						_tooltipFrames++;
					}
				}
				else
				{
					MaintainIdleHover();
					num = ((_hoverVisibleAt < 0f) ? 0f : Math.Min(1f, (Time.realtimeSinceStartup - _hoverVisibleAt) / step.Duration));
				}
			}
			if (num >= 1f)
			{
				if (!_action || _stepIndex + 1 < _steps.Count)
				{
					LeaveHover();
				}
				_stepIndex++;
				_stepEntered = false;
			}
		}
		catch (Exception ex)
		{
			Exception baseException = ex.GetBaseException();
			_lastError = baseException.Message + " at " + baseException.StackTrace;
			if (_lastError.Length > 2500)
			{
				_lastError = _lastError.Substring(0, 2500);
			}
			if (!_submitted && _source != null && InputManager.Get()?.GetHeldCard() == _source)
			{
				_held = _source;
			}
			Finish(cancelled: false);
		}
		finally
		{
			RecordTickTime(timestamp);
		}
	}

	private void RecordTickTime(long started)
	{
		long elapsed = Stopwatch.GetTimestamp() - started;
		_tickTicks += elapsed;
		if (elapsed > _maxTickTicks)
		{
			_maxTickTicks = elapsed;
		}
	}

	private void ResizePreview(int width, int height)
	{
		if ((width != _viewWidth || height != _viewHeight) && width > 0 && height > 0 && _viewHeight > 0 && _lastKind != "discover" && TraditionalMatch())
		{
			float scale = (float)height / (float)_viewHeight;
			float shift = ((float)width - (float)_viewWidth * scale) * 0.5f;
			Vector3 Resize(Vector3 point)
			{
				return new Vector3(point.x * scale + shift, point.y * scale, point.z);
			}
			_cursor = Resize(_cursor);
			_segmentStart = Resize(_segmentStart);
			_segmentEnd = Resize(_segmentEnd);
			_bend *= scale;
			for (int i = _stepIndex; i < _steps.Count; i++)
			{
				_steps[i].Destination = Resize(_steps[i].Destination);
			}
			_viewWidth = width;
			_viewHeight = height;
		}
	}

	private void Enter(Step step)
	{
		_stepEntered = true;
		_stepStarted = Time.realtimeSinceStartup;
		_segmentStart = _cursor;
		_segmentEnd = step.Destination;
		Vector3 vector = _segmentEnd - _segmentStart;
		_bend = new Vector3(0f - vector.y, vector.x, 0f).normalized * Math.Min((float)Screen.height * 0.025f, vector.magnitude * (float)_timing.Between(0.025, 0.075)) * ((_timing.Pick(2) != 0) ? 1 : (-1));
		if (step.Kind == Kind.Hover)
		{
			MouseOff.Invoke(InputManager.Get(), null);
			_hovered = step.Card;
			if (_lastKind == "discover")
			{
				_lastChoiceHoverEntityId = _hovered.GetEntity().GetEntityId();
			}
			_hoverVisibleAt = -1f;
			_hoverRepairs = (_hoverRenderedFrames = (_hoverVisibility = 0));
			_nextHoverRepair = Time.realtimeSinceStartup + 0.65f;
			if (_hovered.GetZone() is ZoneHand zoneHand)
			{
				_hoveredHand = zoneHand;
				_previousHandFocus = OverrideHandFocus.GetValue(zoneHand) as Card;
				zoneHand.SetOverrideFocusCard(_hovered);
				zoneHand.UpdateLayout(_hovered, forced: true);
			}
			else
			{
				MouseOver.Invoke(InputManager.Get(), new object[1] { _hovered });
			}
		}
		else if (step.Kind == Kind.Hold)
		{
			MouseOff.Invoke(InputManager.Get(), null);
			Grab.Invoke(InputManager.Get(), new object[1] { step.Card.gameObject });
			_held = InputManager.Get().GetHeldCard();
			if (_held != step.Card)
			{
				throw new InvalidOperationException("Native GrabCard did not hold the requested card.");
			}
			if (_opponentActions != null)
			{
				_opponentActions.NotifyOpponentOfCardPickedUp(_held);
				_opponentHold = true;
			}
			_cursorDown = true;
		}
		else if (step.Kind == Kind.Drag)
		{
			_heldStart = _held.transform.position;
			Ray ray = Camera.main.ScreenPointToRay(_cursor);
			_heldOffset = (new Plane(Vector3.up, new Vector3(0f, _heldStart.y, 0f)).Raycast(ray, out var enter) ? (_heldStart - ray.GetPoint(enter)) : Vector3.zero);
		}
		else if (step.Kind == Kind.Target)
		{
			_cursorDown = true;
			TargetReticleManager.Get().CreateFriendlyTargetArrow(_source.GetEntity(), showDamageIndicatorText: false, showArrow: true, null, useHandAsOrigin: false, step.AttackArrow);
			_arrowOwned = true;
			if (_opponentActions != null)
			{
				_opponentActions.NotifyOpponentOfTargetModeBegin(_source);
				_opponentActions.NotifyOpponentOfMouseOverEntity(step.Card);
			}
		}
	}

	private void UpdateArrow()
	{
		UniversalInputManager obj = UniversalInputManager.Get();
		object value = MousePosition.GetValue(obj);
		try
		{
			MousePosition.SetValue(obj, _cursor);
			TargetReticleManager.Get().UpdateArrowPosition();
			if (TargetReticleManager.Get().IsLocalArrowActive())
			{
				_arrowFrames++;
			}
		}
		finally
		{
			MousePosition.SetValue(obj, value);
		}
	}

	internal void LateTick()
	{
		if (!_arrowOwned || !_active)
		{
			return;
		}
		long timestamp = Stopwatch.GetTimestamp();
		try
		{
			UpdateArrow();
		}
		catch (Exception ex)
		{
			_lastError = ex.GetBaseException().Message;
			Finish(cancelled: false);
		}
		finally
		{
			RecordTickTime(timestamp);
		}
	}

	private bool ContextValid()
	{
		if (!Available())
		{
			_lastCancellation = _availability;
			return false;
		}
		if (Time.realtimeSinceStartup - _sequenceStarted > 4.5f)
		{
			_lastCancellation = "preview-timeout";
			return false;
		}
		GameState gameState = GameState.Get();
		if (gameState.GetGameEntity() != _game || gameState.GetTurn() != _turn || gameState.IsFriendlySidePlayerTurn() != _localTurn)
		{
			_lastCancellation = "game-or-turn";
			return false;
		}
		if (_action && !HumanizedVisualTiming.SameActionContext(_game, gameState.GetGameEntity(), _turn, gameState.GetTurn(), _options, gameState.GetOptionsPacket(), _choices, gameState.GetFriendlyEntityChoices(), gameState.IsMainPhase(), gameState.IsFriendlySidePlayerTurn(), gameState.IsGameOverNowOrPending()))
		{
			_lastCancellation = "options-or-choices";
			return false;
		}
		if ((object)_source != null && (_source == null || _source.GetEntity()?.GetZone() != _sourceZone || gameState.GetEntity(_source.GetEntity().GetEntityId()) != _source.GetEntity()))
		{
			_lastCancellation = "source";
			return false;
		}
		if ((object)_target != null && (_target == null || _target.GetEntity()?.GetZone() != _targetZone || gameState.GetEntity(_target.GetEntity().GetEntityId()) != _target.GetEntity()))
		{
			_lastCancellation = "target";
			return false;
		}
		if (_action && _lastKind == "discover" && !ChoicesUnchanged())
		{
			_lastCancellation = "visible-choices";
			return false;
		}
		if (!_action && _source != null && !IsObservationCandidate(_source))
		{
			_lastCancellation = "hover-candidate";
			return false;
		}
		return true;
	}

	private void CompletePreview()
	{
		if (!_action)
		{
			Finish(cancelled: false);
			return;
		}
		ActionContextValid = ContextValid();
		if (!ActionContextValid)
		{
			Finish(cancelled: true);
		}
		else
		{
			_previewComplete = true;
		}
	}

	internal void AfterSubmission(bool accepted)
	{
		if (!_active || !_action || !_previewComplete)
		{
			return;
		}
		if (!accepted)
		{
			Finish(cancelled: true);
			return;
		}
		_submitted = true;
		_submittedAt = Time.realtimeSinceStartup;
		if (_minionAttack)
		{
			_actionPolicy.RecordMinionAttack(_game, _turn, _submittedAt);
			if (_rapidAttack)
			{
				_rapidAttackAccepted++;
			}
		}
		if (!string.IsNullOrEmpty(_repeatCardId))
		{
			_repeatedSpell.Record(_game, _turn, _repeatCardId, _repeatSourceId, _repeatTargetId, _submittedAt);
			if (_rapidRepeat)
			{
				_rapidRepeatAccepted++;
			}
		}
		if (_held == null)
		{
			Finish(cancelled: false);
			return;
		}
		try
		{
			ReleaseOpponentPresentation();
			InputManager inputManager = InputManager.Get();
			Card held = _held;
			held.SetDoNotSort(on: false);
			held.IsBeingDragged = false;
			if (inputManager != null && inputManager.GetHeldCard() == held)
			{
				SetHeldCard.Invoke(inputManager, new object[1]);
				SetDragging.Invoke(inputManager, new object[1] { false });
				FireSpellDropped.Invoke(inputManager, new object[1] { held });
			}
			held.GetComponent<DragCardSoundEffects>()?.Disable();
			held.GetActor()?.GetComponentInChildren<ProjectedShadow>()?.DisableShadow();
			_held = null;
		}
		catch (Exception ex)
		{
			_lastError = ex.GetBaseException().Message;
			Finish(cancelled: true);
		}
	}

	private void TickPlacement()
	{
		GameState gameState = GameState.Get();
		if (!Enabled || Volatile.Read(ref _automation) == 0 || gameState == null || gameState.GetGameEntity() != _game || gameState.GetTurn() != _turn || gameState.IsGameOverNowOrPending() || Urgent())
		{
			Finish(cancelled: false);
			return;
		}
		float num = Time.realtimeSinceStartup - _submittedAt;
		if (!(_source == null))
		{
			Entity entity = _source.GetEntity();
			if ((entity != null && entity.GetZone() == TAG_ZONE.HAND) || _source.GetZone() is ZoneHand || _source.IsMoving())
			{
				goto IL_00d3;
			}
		}
		if (num >= 0.08f)
		{
			_placementCompletions++;
			Finish(cancelled: false);
			return;
		}
		goto IL_00d3;
		IL_00d3:
		if (num >= 2.5f)
		{
			_placementTimeouts++;
			Finish(cancelled: false);
		}
	}

	private static bool IsObservationCandidate(Card card)
	{
		if (!Visible(card))
		{
			return false;
		}
		Entity entity = card.GetEntity();
		if (entity.GetZone() != TAG_ZONE.HAND || !entity.IsControlledByFriendlySidePlayer())
		{
			if (entity.GetZone() == TAG_ZONE.PLAY)
			{
				return entity.IsMinion();
			}
			return false;
		}
		return true;
	}

	private void MaintainIdleHover()
	{
		if (_hovered == null)
		{
			return;
		}
		float realtimeSinceStartup = Time.realtimeSinceStartup;
		InputManager inputManager = InputManager.Get();
		if (_hoveredHand != null)
		{
			if (_hoveredHand.GetLastMousedOverCard() != _hovered || !_hoveredHand.IsCardFocused)
			{
				_hoveredHand.UpdateLayout(_hovered);
			}
		}
		else
		{
			if (inputManager.GetMousedOverCard() != _hovered)
			{
				MouseOver.Invoke(inputManager, new object[1] { _hovered });
			}
			TooltipTick.Invoke(inputManager, null);
		}
		_hoverVisibility = ReadIdleHoverVisibility();
		if (_hoverVisibility == 15)
		{
			if (_hoverVisibleAt < 0f)
			{
				_hoverVisibleAt = realtimeSinceStartup;
			}
			_hoverRenderedFrames++;
			_tooltipFrames++;
			if (_hoveredHand != null)
			{
				_handHoverVisibleFrames++;
			}
			else
			{
				_minionHoverVisibleFrames++;
			}
			return;
		}
		_hoverVisibleAt = -1f;
		if (!(realtimeSinceStartup < _nextHoverRepair) && _hoverRepairs < 2)
		{
			_hoverRepairs++;
			_nextHoverRepair = realtimeSinceStartup + 0.65f;
			bool resetTimer;
			if (_hoveredHand != null)
			{
				_hoveredHand.UpdateLayout(_hovered, forced: true);
			}
			else if (_hovered.IsShowingTooltip() && _hovered.IsAllowedToShowTooltip() && !GameState.Get().GetGameEntity().SuppressMousedOverCardTooltip(out resetTimer))
			{
				_hovered.UpdateTooltip();
			}
		}
	}

	private int ReadIdleHoverVisibility()
	{
		int num = 0;
		Actor actor;
		if (_hoveredHand != null)
		{
			if (_hoveredHand.GetLastMousedOverCard() == _hovered && _hoveredHand.IsCardFocused && _hovered.transform.localScale.x > _hoveredHand.GetCardScale().x * 1.05f)
			{
				num |= 1;
			}
			actor = _hovered.GetActor();
		}
		else
		{
			BigCard bigCard = BigCard.Get();
			if (bigCard == null || bigCard.GetCard() != _hovered)
			{
				return 0;
			}
			num |= 1;
			actor = bigCard.GetBigCardActor();
		}
		if (actor == null || !actor.gameObject.activeInHierarchy || !actor.IsShown())
		{
			return num;
		}
		num |= 2;
		MeshRenderer meshRenderer = actor.GetMeshRenderer() ?? actor.GetMeshRenderer(getPortrait: true);
		if (meshRenderer == null || !meshRenderer.enabled || !meshRenderer.gameObject.activeInHierarchy)
		{
			return num;
		}
		num |= 4;
		Camera main = Camera.main;
		if (main == null)
		{
			return num;
		}
		Vector3 vector = main.WorldToViewportPoint(meshRenderer.bounds.center);
		if (meshRenderer.isVisible && vector.z > 0f && vector.x > 0f && vector.x < 1f && vector.y > 0f && vector.y < 1f)
		{
			num |= 8;
		}
		return num;
	}

	private void TryIdleHover()
	{
		if (!Available())
		{
			return;
		}
		GameState gameState = GameState.Get();
		if (gameState.IsFriendlySidePlayerTurn() || Urgent(localTurn: false))
		{
			return;
		}
		ChoiceCardMgr choiceCardMgr = ChoiceCardMgr.Get();
		if ((object)choiceCardMgr != null && choiceCardMgr.HasFriendlyChoices())
		{
			return;
		}
		if (_observedGame != gameState.GetGameEntity() || _observedTurn != gameState.GetTurn())
		{
			_observedGame = gameState.GetGameEntity();
			_observedTurn = gameState.GetTurn();
			_observationsInTurn = 0;
			_observationLimit = _timing.ObservationCount();
			_observedEntityIds.Clear();
			_nextObservation = Time.realtimeSinceStartup + (float)_timing.FirstObservationDelay();
		}
		if (_observationsInTurn >= _observationLimit || Time.realtimeSinceStartup < _nextObservation)
		{
			return;
		}
		_nextObservation = Time.realtimeSinceStartup + (float)_timing.NextObservationDelay();
		if (InputManager.Get().GetHeldCard() != null)
		{
			return;
		}
		TargetReticleManager targetReticleManager = TargetReticleManager.Get();
		if ((object)targetReticleManager != null && targetReticleManager.IsActive())
		{
			return;
		}
		_candidates.Clear();
		AddCandidates(gameState.GetFriendlySidePlayer()?.GetHandZone());
		AddCandidates(gameState.GetFriendlySidePlayer()?.GetBattlefieldZone());
		AddCandidates(gameState.GetOpposingSidePlayer()?.GetBattlefieldZone());
		if (_candidates.Count != 0)
		{
			Card card = _candidates[_timing.Pick(_candidates.Count)];
			_observedEntityIds.Add(card.GetEntity().GetEntityId());
			_observationsInTurn++;
			_steps.Clear();
			AddHover(card, (float)_timing.HoverDuration(), (card.GetZone() is ZoneHand) ? VisualContact.HandHover : VisualContact.MinionHover);
			_hoverSequences++;
			_lastKind = ((card.GetZone() is ZoneHand) ? "opponent-turn-hand" : "opponent-turn-minion");
			if (card.GetZone() is ZoneHand)
			{
				_handHoverSequences++;
			}
			else
			{
				_minionHoverSequences++;
			}
			Begin(action: false, card, null);
		}
	}

	private void AddCandidates(Zone zone)
	{
		if (zone == null)
		{
			return;
		}
		foreach (Card card in zone.GetCards())
		{
			if (_candidates.Count < 32 && IsObservationCandidate(card) && !card.IsMoving() && !_observedEntityIds.Contains(card.GetEntity().GetEntityId()))
			{
				_candidates.Add(card);
			}
		}
	}

	private void LeaveHover()
	{
		Card hovered = _hovered;
		ZoneHand hoveredHand = _hoveredHand;
		_hovered = null;
		_hoveredHand = null;
		if (hoveredHand != null)
		{
			if (OverrideHandFocus.GetValue(hoveredHand) as Card == hovered)
			{
				hoveredHand.SetOverrideFocusCard(_previousHandFocus);
			}
			hoveredHand.UpdateLayout(_previousHandFocus);
		}
		_previousHandFocus = null;
		if (!(hovered == null))
		{
			if (!_action)
			{
				object[] array = Volatile.Read(ref _recentIdleHovers);
				int num = Math.Min(array.Length, 7);
				object[] array2 = new object[num + 1];
				Array.Copy(array, array.Length - num, array2, 0, num);
				array2[num] = new
				{
					kind = _lastKind,
					entityId = (hovered.GetEntity()?.GetEntityId() ?? 0),
					turn = _turn,
					observation = _observationsInTurn,
					plannedObservations = _observationLimit,
					visibleFrames = _hoverRenderedFrames,
					visibilityBits = _hoverVisibility,
					repairs = _hoverRepairs
				};
				Volatile.Write(ref _recentIdleHovers, array2);
			}
			if (InputManager.Get() != null)
			{
				MouseOff.Invoke(InputManager.Get(), null);
			}
			hovered.HideTooltip();
		}
	}

	internal void Cancel()
	{
		Finish(cancelled: true);
	}

	private void ReleaseOpponentPresentation()
	{
		RemoteActionHandler opponentActions = _opponentActions;
		_opponentActions = null;
		bool opponentHold = _opponentHold;
		_opponentHold = false;
		if (!(opponentActions == null))
		{
			if (_arrowOwned)
			{
				opponentActions.NotifyOpponentOfTargetEnd();
				opponentActions.NotifyOpponentOfMouseOut();
			}
			if (opponentHold)
			{
				opponentActions.NotifyOpponentOfCardDropped();
			}
		}
	}

	internal void ResetActionSequences()
	{
		_repeatedSpell.Reset();
		_actionPolicy.Reset();
	}

	internal void SkipDirectHandPower()
	{
		Finish(cancelled: true);
		_directHandPowerSkips++;
	}

	private void Finish(bool cancelled)
	{
		if (cancelled)
		{
			ResetActionSequences();
		}
		if (!_active)
		{
			return;
		}
		ActionContextValid = _submitted || (!cancelled && ContextValid());
		if (cancelled)
		{
			_cancelled++;
		}
		try
		{
			ReleaseOpponentPresentation();
		}
		catch (Exception ex)
		{
			_lastError = ex.GetBaseException().Message;
		}
		try
		{
			LeaveHover();
		}
		catch (Exception ex2)
		{
			_lastError = ex2.GetBaseException().Message;
		}
		try
		{
			if (_arrowOwned)
			{
				TargetReticleManager.Get()?.DestroyFriendlyTargetArrow(isLocallyCanceled: true);
			}
		}
		catch (Exception ex3)
		{
			_lastError = ex3.GetBaseException().Message;
		}
		try
		{
			if (_held != null && InputManager.Get()?.GetHeldCard() == _held)
			{
				if (_submitted)
				{
					_held.SetDoNotSort(on: false);
					_held.IsBeingDragged = false;
					SetHeldCard.Invoke(InputManager.Get(), new object[1]);
				}
				else
				{
					InputManager.Get().ReturnHeldCardToHand();
				}
			}
		}
		catch (Exception ex4)
		{
			_lastError = ex4.GetBaseException().Message;
		}
		_held = (_hovered = null);
		_arrowOwned = (_cursorDown = (_active = false));
		_previewComplete = (_submitted = false);
		_steps.Clear();
	}

	internal void DrawCursor()
	{
		if (!_active || Event.current.type != EventType.Repaint)
		{
			return;
		}
		Texture2D texture2D = (_cursorDown ? _dragTexture : _upTexture);
		Vector2 vector = (_cursorDown ? _dragHotspot : _upHotspot);
		if (texture2D == null)
		{
			return;
		}
		try
		{
			GUI.depth = -10000;
			GUI.DrawTexture(new Rect(_cursor.x - vector.x, (float)Screen.height - _cursor.y - vector.y, texture2D.width, texture2D.height), texture2D);
			_cursorFrames++;
		}
		finally
		{
			GUI.depth = 0;
		}
	}

	internal object BuildStatus()
	{
		return new
		{
			enabled = Enabled,
			automation = (Volatile.Read(ref _automation) != 0),
			ready = _ready,
			active = _active,
			kind = _lastKind,
			processId = Process.GetCurrentProcess().Id,
			operatingSystemInput = false,
			sceneFinds = 0,
			additionalPipeRequests = 0,
			dragSequences = _dragSequences,
			attackSequences = _attackSequences,
			directHandPowerSkips = _directHandPowerSkips,
			rapidAttackSequences = _rapidAttackSequences,
			rapidAttackAccepted = _rapidAttackAccepted,
			lastAttackDurationSeconds = _lastAttackDuration,
			rapidRepeatSequences = _rapidRepeatSequences,
			rapidRepeatAccepted = _rapidRepeatAccepted,
			hoverSequences = _hoverSequences,
			choiceSequences = _choiceSequences,
			handHoverSequences = _handHoverSequences,
			minionHoverSequences = _minionHoverSequences,
			handHoverVisibleFrames = _handHoverVisibleFrames,
			minionHoverVisibleFrames = _minionHoverVisibleFrames,
			recentIdleHovers = Volatile.Read(ref _recentIdleHovers),
			cancelled = _cancelled,
			cursorRepaints = _cursorFrames,
			heldCardFrames = _heldFrames,
			nativeArrowFrames = _arrowFrames,
			nativeTooltipFrames = _tooltipFrames,
			activeFrames = _activeFrames,
			tickTotalMs = (double)_tickTicks * 1000.0 / (double)Stopwatch.Frequency,
			tickMaxMs = (double)_maxTickTicks * 1000.0 / (double)Stopwatch.Frequency,
			lastError = _lastError,
			previewRequests = _previewRequests,
			unavailableSkips = _unavailableSkips,
			placementCompletions = _placementCompletions,
			placementTimeouts = _placementTimeouts,
			lastChoiceHoverEntityId = _lastChoiceHoverEntityId,
			lastChoiceSelectedEntityId = _lastChoiceSelectedEntityId,
			lastCancellation = _lastCancellation,
			urgentSkips = _urgentSkips,
			occupiedSkips = _occupiedSkips,
			visibilitySkips = _visibilitySkips,
			lastAvailability = _availability,
			lastTimerState = _timerState,
			lastTimerRemaining = _timerRemaining
		};
	}

	public void Dispose()
	{
		WatchTimer(null);
		Finish(cancelled: true);
		_harmony.UnpatchSelf();
		_current = null;
	}
}
