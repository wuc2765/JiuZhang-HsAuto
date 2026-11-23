using System;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace HsAuto.UnityBridge;

internal static class RuntimeAccelerationPatches
{
	private const string HarmonyId = "local.hsauto.unitybridge.battlegrounds-acceleration";

	private static readonly object SyncRoot = new object();

	private static readonly string[] QuickCombatControllerTypes = new string[4] { "AttackSpellController", "DeathSpellController", "TriggerSpellController", "SubSpellController" };

	private static Harmony _harmony;

	private static ManualLogSource _logger;

	private static Action<object> _baseSpellControllerInvoker;

	private static MethodInfo _gameMgrGetMethod;

	private static MethodInfo _isBattlegroundsMethod;

	private static MethodInfo _timeScaleGetMethod;

	private static MethodInfo _timeScaleUpdateMethod;

	private static FieldInfo _timeScaleMultiplierField;

	private static FieldInfo _gameTimeScaleField;

	private static int _quickCombatPatchCount;

	private static bool _fastActorTriggersPatched;

	private static bool _timeGearPatched;

	private static bool _quickCombatEnabled;

	private static bool _timeGearEnabled;

	private static float _timeGearMultiplier = 2f;

	private static bool _quickCombatFailureLogged;

	private static long _quickCombatInterceptCount;

	public static void Install(ManualLogSource logger)
	{
		if (logger == null)
		{
			throw new ArgumentNullException("logger");
		}
		lock (SyncRoot)
		{
			_logger = logger;
			if (_harmony != null)
			{
				return;
			}
			Harmony harmony = null;
			try
			{
				ResolveBattlegroundsStateMethods();
				harmony = new Harmony("local.hsauto.unitybridge.battlegrounds-acceleration");
				InstallQuickCombatPatches(harmony);
				InstallTimeGearPatch(harmony);
				_harmony = harmony;
				_logger.LogInfo($"Battlegrounds acceleration patches ready. quickControllers={_quickCombatPatchCount}, " + $"fastActorTriggers={_fastActorTriggersPatched}, timeGear={_timeGearPatched}");
			}
			catch (Exception arg)
			{
				if (harmony != null)
				{
					try
					{
						harmony.UnpatchSelf();
					}
					catch (Exception arg2)
					{
						_logger.LogWarning($"Battlegrounds acceleration partial-patch cleanup failed: {arg2}");
					}
				}
				_quickCombatPatchCount = 0;
				_fastActorTriggersPatched = false;
				_timeGearPatched = false;
				_logger.LogWarning($"Battlegrounds acceleration patches unavailable: {arg}");
			}
		}
	}

	public static object Configure(bool quickCombatEnabled, bool timeGearEnabled, float multiplier)
	{
		lock (SyncRoot)
		{
			bool timeGearEnabled2 = _timeGearEnabled;
			_quickCombatEnabled = quickCombatEnabled && _quickCombatPatchCount > 0;
			_timeGearEnabled = timeGearEnabled && _timeGearPatched;
			_timeGearMultiplier = Clamp(multiplier, 1f, 8f);
			if (_timeGearPatched && (timeGearEnabled2 || _timeGearEnabled))
			{
				RefreshGameTimeScale();
			}
			_logger?.LogInfo($"Battlegrounds acceleration configured. quickCombat={_quickCombatEnabled}, " + $"timeGear={_timeGearEnabled}, multiplier={_timeGearMultiplier:0.0}x");
			return BuildStatus();
		}
	}

	public static object GetStatus()
	{
		lock (SyncRoot)
		{
			return BuildStatus();
		}
	}

	public static void DisableAndUnpatch()
	{
		lock (SyncRoot)
		{
			_quickCombatEnabled = false;
			bool timeGearEnabled = _timeGearEnabled;
			_timeGearEnabled = false;
			if (timeGearEnabled)
			{
				RefreshGameTimeScale();
			}
			if (_harmony == null)
			{
				return;
			}
			try
			{
				_harmony.UnpatchSelf();
				_logger?.LogInfo("Battlegrounds acceleration patches removed.");
			}
			finally
			{
				_harmony = null;
			}
		}
	}

	private static void ResolveBattlegroundsStateMethods()
	{
		Type type = AccessTools.TypeByName("GameMgr");
		_gameMgrGetMethod = AccessTools.Method(type, "Get", Type.EmptyTypes);
		_isBattlegroundsMethod = AccessTools.Method(type, "IsBattlegrounds", Type.EmptyTypes);
	}

	private static void InstallQuickCombatPatches(Harmony harmony)
	{
		MethodInfo methodInfo = AccessTools.Method(AccessTools.TypeByName("SpellController"), "OnProcessTaskList", Type.EmptyTypes);
		if (methodInfo == null || methodInfo.ReturnType != typeof(void))
		{
			_logger?.LogWarning("Quick combat skipped: SpellController.OnProcessTaskList() was not found.");
			return;
		}
		_baseSpellControllerInvoker = CreateNonVirtualInvoker(harmony, methodInfo);
		HarmonyMethod prefix = new HarmonyMethod(AccessTools.Method(typeof(RuntimeAccelerationPatches), "QuickCombatPrefix"));
		string[] quickCombatControllerTypes = QuickCombatControllerTypes;
		foreach (string text in quickCombatControllerTypes)
		{
			MethodInfo methodInfo2 = AccessTools.Method(AccessTools.TypeByName(text), "OnProcessTaskList", Type.EmptyTypes);
			if (methodInfo2 == null)
			{
				_logger?.LogWarning("Quick combat target was not found: " + text + ".OnProcessTaskList().");
				continue;
			}
			harmony.Patch(methodInfo2, prefix);
			_quickCombatPatchCount++;
		}
		MethodInfo methodInfo3 = AccessTools.Method(AccessTools.TypeByName("GameState"), "IsUsingFastActorTriggers", Type.EmptyTypes);
		if (methodInfo3 != null && methodInfo3.ReturnType == typeof(bool))
		{
			harmony.Patch(methodInfo3, new HarmonyMethod(AccessTools.Method(typeof(RuntimeAccelerationPatches), "FastActorTriggersPrefix")));
			_fastActorTriggersPatched = true;
		}
		else
		{
			_logger?.LogWarning("Quick combat fast-actor target was not found.");
		}
	}

	private static void InstallTimeGearPatch(Harmony harmony)
	{
		Type type = AccessTools.TypeByName("Blizzard.T5.Core.Time.TimeScaleMgr");
		_timeScaleGetMethod = AccessTools.Method(type, "Get", Type.EmptyTypes);
		_timeScaleUpdateMethod = AccessTools.Method(type, "Update", Type.EmptyTypes);
		_timeScaleMultiplierField = AccessTools.Field(type, "m_timeScaleMultiplier");
		_gameTimeScaleField = AccessTools.Field(type, "m_gameTimeScale");
		if (_timeScaleUpdateMethod == null || _timeScaleMultiplierField == null || _gameTimeScaleField == null)
		{
			_logger?.LogWarning("Time gear skipped: TimeScaleMgr members were not found.");
			return;
		}
		harmony.Patch(_timeScaleUpdateMethod, new HarmonyMethod(AccessTools.Method(typeof(RuntimeAccelerationPatches), "TimeScaleUpdatePrefix")));
		_timeGearPatched = true;
	}

	private static Action<object> CreateNonVirtualInvoker(Harmony harmony, MethodInfo baseMethod)
	{
		MethodInfo method = AccessTools.Method(typeof(RuntimeAccelerationPatches), "InvokeBaseSpellControllerOnProcessTaskList");
		harmony.CreateReversePatcher(baseMethod, new HarmonyMethod(method)).Patch();
		return InvokeBaseSpellControllerOnProcessTaskList;
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static void InvokeBaseSpellControllerOnProcessTaskList(object instance)
	{
		throw new NotSupportedException("Harmony reverse patch was not installed.");
	}

	private static bool QuickCombatPrefix(object __instance)
	{
		if (!_quickCombatEnabled || !IsBattlegrounds())
		{
			return true;
		}
		try
		{
			_baseSpellControllerInvoker(__instance);
			Interlocked.Increment(ref _quickCombatInterceptCount);
			return false;
		}
		catch (Exception arg)
		{
			if (!_quickCombatFailureLogged)
			{
				_quickCombatFailureLogged = true;
				_logger?.LogWarning($"Quick combat base dispatch failed; using the original animation path: {arg}");
			}
			return true;
		}
	}

	private static bool FastActorTriggersPrefix(ref bool __result)
	{
		if (!_quickCombatEnabled || !IsBattlegrounds())
		{
			return true;
		}
		__result = true;
		return false;
	}

	private static bool TimeScaleUpdatePrefix(object __instance)
	{
		if (!_timeGearEnabled || !IsBattlegrounds())
		{
			return true;
		}
		try
		{
			float num = Convert.ToSingle(_timeScaleMultiplierField.GetValue(__instance), CultureInfo.InvariantCulture);
			float num2 = Convert.ToSingle(_gameTimeScaleField.GetValue(__instance), CultureInfo.InvariantCulture);
			float timeGearMultiplier = _timeGearMultiplier;
			Time.timeScale = ((timeGearMultiplier > num) ? ((timeGearMultiplier + (num - 1f) * 0.5f) * num2) : ((num + (timeGearMultiplier - 1f) * 0.5f) * num2));
			return false;
		}
		catch (Exception ex)
		{
			_logger?.LogWarning("Time gear update failed; using the game's original time scale: " + ex.Message);
			return true;
		}
	}

	private static bool IsBattlegrounds()
	{
		try
		{
			object obj = _gameMgrGetMethod?.Invoke(null, null);
			bool flag = default;
			int num;
			if (obj != null)
			{
				object obj2 = _isBattlegroundsMethod?.Invoke(obj, null);
				if (obj2 is bool)
				{
					flag = (bool)obj2;
					num = 1;
				}
				else
				{
					num = 0;
				}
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

	private static void RefreshGameTimeScale()
	{
		try
		{
			object obj = _timeScaleGetMethod?.Invoke(null, null);
			if (obj != null)
			{
				_timeScaleUpdateMethod?.Invoke(obj, null);
				return;
			}
		}
		catch (Exception ex)
		{
			_logger?.LogWarning("Unable to refresh TimeScaleMgr: " + ex.Message);
		}
		if (!_timeGearEnabled)
		{
			Time.timeScale = 1f;
		}
	}

	private static object BuildStatus()
	{
		return new
		{
			quickCombatEnabled = _quickCombatEnabled,
			quickCombatPatchCount = _quickCombatPatchCount,
			quickCombatInterceptCount = Interlocked.Read(ref _quickCombatInterceptCount),
			fastActorTriggersPatched = _fastActorTriggersPatched,
			timeGearEnabled = _timeGearEnabled,
			timeGearPatched = _timeGearPatched,
			multiplier = _timeGearMultiplier,
			currentTimeScale = Time.timeScale,
			battlegrounds = IsBattlegrounds()
		};
	}

	private static float Clamp(float value, float minimum, float maximum)
	{
		if (float.IsNaN(value) || float.IsInfinity(value))
		{
			return 2f;
		}
		if (!(value < minimum))
		{
			if (!(value > maximum))
			{
				return value;
			}
			return maximum;
		}
		return minimum;
	}
}
