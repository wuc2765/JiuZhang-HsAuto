using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace HsAuto.UnityBridge;

internal static class HearthstoneWindowResizePatchInstaller
{
	internal const string EnableEnvironmentVariable = "HSAUTO_MINIMUM_HEARTHSTONE_WINDOW";

	internal const string LayoutEnvironmentVariable = "HSAUTO_ARRANGE_HEARTHSTONE_WINDOWS";

	internal const int TargetClientWidth = 144;

	internal const int TargetClientHeight = 108;

	private const string HarmonyId = "local.hsauto.unitybridge.minimum-window";

	private const string GraphicsResolutionTypeName = "GraphicsResolution";

	private const string ResizeManagerTypeName = "ResizeManagerV2";

	private const string OptionsTypeName = "Options";

	private const string OptionTypeName = "Option";

	private const int OriginalMinimumDimension = 400;

	private static readonly object SyncRoot = new object();

	private static Harmony _harmony;

	private static ManualLogSource _logger;

	private static MethodInfo _optionsGetMethod;

	private static MethodInfo _optionsGetIntMethod;

	private static object _graphicsWidthOption;

	private static object _graphicsHeightOption;

	private static bool _enabled;

	private static bool _shrinkOnStart;

	private static bool _resizeTranspilerValidated;

	private static bool _resolutionRequested;

	private static bool _optionsReadWarningLogged;

	private static string _lastError = "";

	internal static bool Enabled
	{
		get
		{
			lock (SyncRoot)
			{
				return _enabled;
			}
		}
	}

	internal static bool IsPatched
	{
		get
		{
			lock (SyncRoot)
			{
				return _harmony != null;
			}
		}
	}

	internal static bool ResolutionRequested
	{
		get
		{
			lock (SyncRoot)
			{
				return _resolutionRequested;
			}
		}
	}

	internal static string LastError
	{
		get
		{
			lock (SyncRoot)
			{
				return _lastError;
			}
		}
	}

	internal static void InitializeFromEnvironment(ManualLogSource logger)
	{
		if (logger == null)
		{
			throw new ArgumentNullException("logger");
		}
		lock (SyncRoot)
		{
			_logger = logger;
			_shrinkOnStart = IsEnabledEnvironmentValue(Environment.GetEnvironmentVariable("HSAUTO_MINIMUM_HEARTHSTONE_WINDOW"));
			_enabled = _shrinkOnStart || IsEnabledEnvironmentValue(Environment.GetEnvironmentVariable("HSAUTO_ARRANGE_HEARTHSTONE_WINDOWS"));
			_lastError = "";
			_resolutionRequested = false;
			_optionsReadWarningLogged = false;
			if (!_enabled || _harmony != null)
			{
				return;
			}
			Harmony harmony = null;
			try
			{
				harmony = new Harmony("local.hsauto.unitybridge.minimum-window");
				Type type = RequireType("GraphicsResolution");
				Type type2 = RequireType("ResizeManagerV2");
				Type type3 = RequireType("Options");
				Type type4 = RequireType("Option");
				MethodInfo original = AccessTools.Method(type, "IsAspectRatioWithinLimit", new Type[3]
				{
					typeof(int),
					typeof(int),
					typeof(bool)
				}) ?? throw new MissingMethodException("GraphicsResolution", "IsAspectRatioWithinLimit(int,int,bool)");
				MethodInfo original2 = AccessTools.Method(type2, "Update", Type.EmptyTypes) ?? throw new MissingMethodException("ResizeManagerV2", "Update()");
				MethodInfo original3 = AccessTools.Method(typeof(Screen), "SetResolution", new Type[3]
				{
					typeof(int),
					typeof(int),
					typeof(bool)
				}) ?? throw new MissingMethodException(typeof(Screen).FullName, "SetResolution(int,int,bool)");
				_optionsGetMethod = AccessTools.Method(type3, "Get", Type.EmptyTypes) ?? throw new MissingMethodException("Options", "Get()");
				_optionsGetIntMethod = AccessTools.Method(type3, "GetInt", new Type[1] { type4 }) ?? throw new MissingMethodException("Options", "GetInt(Option)");
				_graphicsWidthOption = Enum.Parse(type4, "GFX_WIDTH");
				_graphicsHeightOption = Enum.Parse(type4, "GFX_HEIGHT");
				harmony.Patch(original, new HarmonyMethod(AccessTools.Method(typeof(HearthstoneWindowResizePatchInstaller), "AspectRatioWithinLimitPrefix")));
				_resizeTranspilerValidated = false;
				harmony.Patch(original2, null, null, new HarmonyMethod(AccessTools.Method(typeof(HearthstoneWindowResizePatchInstaller), "ResizeManagerUpdateTranspiler"))
				{
					priority = 800
				});
				if (!_resizeTranspilerValidated)
				{
					throw new InvalidOperationException("ResizeManagerV2.Update minimum-size structure was not validated.");
				}
				harmony.Patch(original3, new HarmonyMethod(AccessTools.Method(typeof(HearthstoneWindowResizePatchInstaller), "ScreenSetResolutionPrefix"))
				{
					priority = 800
				});
				int num = CountPatchedMethods(harmony);
				if (num != 3)
				{
					throw new InvalidOperationException($"Expected 3 minimum-window patches, but Harmony reported {num}.");
				}
				_harmony = harmony;
				logger.LogInfo($"Minimum Hearthstone window patch installed ({144}x{108}).");
			}
			catch (Exception ex)
			{
				_enabled = false;
				_harmony = null;
				_lastError = ex.Message;
				try
				{
					harmony?.UnpatchSelf();
				}
				catch (Exception ex2)
				{
					_lastError = _lastError + "; rollback: " + ex2.Message;
					logger.LogWarning($"Minimum Hearthstone window patch rollback failed: {ex2}");
				}
				ResetPatchBindings();
				logger.LogWarning($"Minimum Hearthstone window patch was not installed; the desktop client will use its legacy resize fallback: {ex}");
			}
		}
	}

	internal static bool TryApplyMinimumResolution()
	{
		lock (SyncRoot)
		{
			if (!_shrinkOnStart || _harmony == null)
			{
				return false;
			}
		}
		try
		{
			Screen.SetResolution(144, 108, fullscreen: false);
			lock (SyncRoot)
			{
				_resolutionRequested = true;
			}
			_logger?.LogInfo($"Requested minimum Hearthstone client resolution {144}x{108}.");
			return true;
		}
		catch (Exception ex)
		{
			lock (SyncRoot)
			{
				_lastError = ex.Message;
			}
			_logger?.LogWarning($"Unable to request the minimum Hearthstone resolution: {ex}");
			return false;
		}
	}

	internal static void Unpatch()
	{
		lock (SyncRoot)
		{
			try
			{
				_harmony?.UnpatchSelf();
			}
			finally
			{
				_harmony = null;
				_enabled = false;
				_resolutionRequested = false;
				_lastError = "";
				ResetPatchBindings();
			}
		}
	}

	private static Type RequireType(string typeName)
	{
		return AccessTools.TypeByName(typeName) ?? throw new TypeLoadException("Cannot find Hearthstone type: " + typeName);
	}

	private static bool IsEnabledEnvironmentValue(string value)
	{
		if (!string.Equals(value, "1", StringComparison.Ordinal) && !string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
		{
			return string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private static bool AspectRatioWithinLimitPrefix(ref bool __result)
	{
		if (!Enabled)
		{
			return true;
		}
		__result = true;
		return false;
	}

	private static IEnumerable<CodeInstruction> ResizeManagerUpdateTranspiler(IEnumerable<CodeInstruction> instructions)
	{
		List<CodeInstruction> list = instructions.ToList();
		int[] array = (from item in list.Select((CodeInstruction instruction, int index) => new { instruction, index })
			where item.instruction.opcode == OpCodes.Ldc_I4 && item.instruction.operand is int num2 && num2 == 400
			select item.index).ToArray();
		if (array.Length != 4 || !HasExpectedResizeManagerStructure(list, array))
		{
			throw new InvalidOperationException($"ResizeManagerV2.Update no longer has the expected four guarded {400}px limits.");
		}
		int[] array2 = new int[4] { 144, 108, 144, 108 };
		for (int num = 0; num < array.Length; num++)
		{
			list[array[num]].operand = array2[num];
		}
		_resizeTranspilerValidated = true;
		return list;
	}

	private static bool HasExpectedResizeManagerStructure(IReadOnlyList<CodeInstruction> instructions, IReadOnlyList<int> matches)
	{
		MethodInfo methodInfo = AccessTools.PropertyGetter(typeof(Screen), "width");
		MethodInfo methodInfo2 = AccessTools.PropertyGetter(typeof(Screen), "height");
		MethodInfo methodInfo3 = AccessTools.Method(typeof(Math), "Max", new Type[2]
		{
			typeof(int),
			typeof(int)
		});
		if (methodInfo == null || methodInfo2 == null || methodInfo3 == null)
		{
			return false;
		}
		if (Calls(instructions, matches[0] - 1, methodInfo) && Calls(instructions, matches[1] - 1, methodInfo2) && Calls(instructions, matches[2] + 1, methodInfo) && Calls(instructions, matches[2] + 2, methodInfo3) && Calls(instructions, matches[3] + 1, methodInfo2))
		{
			return Calls(instructions, matches[3] + 2, methodInfo3);
		}
		return false;
	}

	private static bool Calls(IReadOnlyList<CodeInstruction> instructions, int index, MethodInfo method)
	{
		if (index >= 0 && index < instructions.Count && (instructions[index].opcode == OpCodes.Call || instructions[index].opcode == OpCodes.Callvirt))
		{
			return object.Equals(instructions[index].operand, method);
		}
		return false;
	}

	private static bool ScreenSetResolutionPrefix(ref int width, ref int height, ref bool fullscreen)
	{
		if (!Enabled || !_shrinkOnStart)
		{
			return true;
		}
		if (width == 144 && height == 108 && !fullscreen)
		{
			return true;
		}
		try
		{
			object obj = _optionsGetMethod?.Invoke(null, null);
			if (obj == null || _optionsGetIntMethod == null || _graphicsWidthOption == null || _graphicsHeightOption == null)
			{
				return true;
			}
			int num = Convert.ToInt32(_optionsGetIntMethod.Invoke(obj, new object[1] { _graphicsWidthOption }));
			int num2 = Convert.ToInt32(_optionsGetIntMethod.Invoke(obj, new object[1] { _graphicsHeightOption }));
			return num != width || num2 != height;
		}
		catch (Exception ex)
		{
			if (!_optionsReadWarningLogged)
			{
				_optionsReadWarningLogged = true;
				_logger?.LogWarning("Unable to inspect the saved Hearthstone resolution; allowing the request: " + ex.Message);
			}
			return true;
		}
	}

	private static int CountPatchedMethods(Harmony harmony)
	{
		int num = 0;
		foreach (MethodBase patchedMethod in harmony.GetPatchedMethods())
		{
			_ = patchedMethod;
			num++;
		}
		return num;
	}

	private static void ResetPatchBindings()
	{
		_optionsGetMethod = null;
		_optionsGetIntMethod = null;
		_graphicsWidthOption = null;
		_graphicsHeightOption = null;
		_resizeTranspilerValidated = false;
	}
}
