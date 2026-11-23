using System;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using HsAuto.Login;

namespace HsAuto.UnityBridge;

internal static class NativeLoginStatus
{
	private static ManualLogSource _logger;

	private static string _sessionAccountId = "";

	private static volatile string _state = "native";

	private static volatile bool _gameUpdateRequired;

	private static volatile bool _duplicateLoginDetected;

	public static string SessionAccountId => _sessionAccountId;

	public static string State
	{
		get
		{
			return _state;
		}
		private set
		{
			_state = value;
		}
	}

	public static int GameAccountRestrictionErrorCode { get; private set; }

	public static string GameAccountRestrictionErrorName { get; private set; } = "";

	public static int GameAccountRestrictionContext { get; private set; }

	public static bool GameUpdateRequired => _gameUpdateRequired;

	public static bool DuplicateLoginDetected => _duplicateLoginDetected;

	public static void Observe(ManualLogSource logger, string accountId)
	{
		_logger = logger;
		_sessionAccountId = (accountId ?? "").Trim();
		Type loginService = AccessTools.TypeByName("Hearthstone.Login.LoginService");
		MethodInfo isLoggedIn = AccessTools.Method(loginService, "IsLoggedIn");
		MethodInfo fatalBattleNetError = AccessTools.Method(AccessTools.TypeByName("Network"), "OnFatalBnetError");
		MethodInfo gameUnavailable = AccessTools.Method(AccessTools.TypeByName("NetCache"), "OnHearthstoneUnavailable", new Type[1] { typeof(bool) });
		Harmony harmony = new Harmony("local.hsauto.nativeloginstatus");
		if (gameUnavailable != null)
		{
			try
			{
				harmony.Patch(gameUnavailable, null, new HarmonyMethod(AccessTools.Method(typeof(NativeLoginStatus), "HearthstoneUnavailablePostfix")));
			}
			catch (Exception ex)
			{
				_logger.LogWarning("Game version rejection hook unavailable: " + ex.Message);
			}
		}
		if (isLoggedIn != null)
		{
			harmony.Patch(isLoggedIn, null, new HarmonyMethod(AccessTools.Method(typeof(NativeLoginStatus), "IsLoggedInPostfix")));
		}
		if (fatalBattleNetError != null)
		{
			try
			{
				harmony.Patch(fatalBattleNetError, new HarmonyMethod(AccessTools.Method(typeof(NativeLoginStatus), "DuplicateLoginPrefix")), new HarmonyMethod(AccessTools.Method(typeof(NativeLoginStatus), "FatalBnetErrorPostfix")));
			}
			catch (Exception ex2)
			{
				_logger.LogWarning("Exact Battle.net account restriction hook was not installed: " + ex2.Message);
			}
		}
		else
		{
			_logger.LogWarning("Exact Battle.net account restriction hook was not found; generic login failures will remain unclassified.");
		}
		InstallQueuedAuthenticationErrorHook(harmony);
	}

	private static void IsLoggedInPostfix(bool __result)
	{
		if (__result)
		{
			ClearGameAccountRestriction();
			State = "authenticated";
		}
		else if (State == "authenticated")
		{
			State = "native";
		}
	}

	private static void HearthstoneUnavailablePostfix(bool __0)
	{
		try
		{
			Type type = AccessTools.TypeByName("Network");
			object obj = AccessTools.Method(type, "Get")?.Invoke(null, null);
			object obj2 = AccessTools.Method(type, "GetHearthstoneUnavailable", new Type[1] { typeof(bool) })?.Invoke(obj, new object[1] { __0 });
			if (obj2 != null && AccessTools.Field(obj2.GetType(), "mainReason")?.GetValue(obj2) as string == "VERSION")
			{
				_gameUpdateRequired = true;
				_logger?.LogWarning("Hearthstone update required: server availability reason VERSION.");
			}
		}
		catch (Exception ex)
		{
			_logger?.LogWarning("Unable to classify game availability: " + ex.Message);
		}
	}

	private static void DuplicateLoginPrefix(object __0)
	{
		if (string.IsNullOrWhiteSpace(_sessionAccountId) || __0 == null)
		{
			return;
		}
		try
		{
			object obj = AccessTools.Method(__0.GetType(), "GetError")?.Invoke(__0, null);
			if (obj != null && Convert.ToInt32(obj) == 60 && string.Equals(obj.ToString(), "ERROR_SESSION_DUPLICATE", StringComparison.Ordinal))
			{
				_duplicateLoginDetected = true;
				_logger?.LogWarning("Managed client received ERROR_SESSION_DUPLICATE; restart is required.");
			}
		}
		catch (Exception ex)
		{
			_logger?.LogWarning("Duplicate-login event could not be classified: " + ex.Message);
		}
	}

	private static void FatalBnetErrorPostfix(object __0)
	{
		if (string.IsNullOrWhiteSpace(_sessionAccountId) || __0 == null)
		{
			return;
		}
		try
		{
			object obj = AccessTools.Method(__0.GetType(), "GetError")?.Invoke(__0, null);
			if (obj != null)
			{
				int num = Convert.ToInt32(obj);
				string text = obj.ToString() ?? "";
				if (GameAccountRestrictionClassifier.TryClassify(num, text, out string restrictionState))
				{
					object obj2 = AccessTools.Method(__0.GetType(), "GetContext")?.Invoke(__0, null);
					GameAccountRestrictionErrorCode = num;
					GameAccountRestrictionErrorName = text;
					GameAccountRestrictionContext = ((obj2 != null) ? Convert.ToInt32(obj2) : 0);
					State = restrictionState;
					_logger?.LogWarning($"Battle.net explicitly restricted this managed account: code={num}, " + $"name={text}, context={GameAccountRestrictionContext}.");
				}
			}
		}
		catch (Exception ex)
		{
			_logger?.LogWarning("Exact Battle.net account restriction classification failed: " + ex.Message);
		}
	}

	private static void InstallQueuedAuthenticationErrorHook(Harmony harmony)
	{
		try
		{
			Type type = AccessTools.TypeByName("Blizzard.GameService.SDK.Client.Integration." + "BattleNetCSharp");
			Type type2 = AccessTools.TypeByName("Blizzard.GameService.SDK.Client.Integration." + "BnetFeature");
			Type type3 = AccessTools.TypeByName("Blizzard.GameService.SDK.Client.Integration." + "BnetFeatureEvent");
			Type type4 = AccessTools.TypeByName("Blizzard.GameService.SDK.Client.Integration." + "BattleNetErrors");
			if (!(type == null) && !(type2 == null) && !(type3 == null) && !(type4 == null))
			{
				MethodInfo methodInfo = AccessTools.Method(type, "EnqueueErrorInfo", new Type[4]
				{
					type2,
					type3,
					type4,
					typeof(int)
				});
				if (methodInfo == null || methodInfo.ReturnType != typeof(void))
				{
					throw new MissingMethodException("BGS authentication error queue signature is unsupported.");
				}
				harmony.Patch(methodInfo, null, new HarmonyMethod(AccessTools.Method(typeof(NativeLoginStatus), "QueuedAuthenticationErrorPostfix")));
			}
		}
		catch (Exception ex)
		{
			_logger?.LogWarning("Exact BGS authentication restriction hook was not installed: " + ex.Message);
		}
	}

	private static void QueuedAuthenticationErrorPostfix(object __0, object __1, object __2, int __3)
	{
		if (string.IsNullOrWhiteSpace(_sessionAccountId))
		{
			return;
		}
		try
		{
			if (BattleNetRestrictionCompatibility.TryClassify(__0, __1, __2, out var state, out var code, out var name))
			{
				GameAccountRestrictionErrorCode = code;
				GameAccountRestrictionErrorName = name;
				GameAccountRestrictionContext = __3;
				State = state;
				_logger?.LogWarning($"Battle.net explicitly restricted this managed account: code={code}, name={name}, context={__3}, source=Auth_Logon.");
			}
		}
		catch (Exception ex)
		{
			_logger?.LogWarning("Exact BGS authentication restriction classification failed: " + ex.Message);
		}
	}

	private static void ClearGameAccountRestriction()
	{
		GameAccountRestrictionErrorCode = 0;
		GameAccountRestrictionErrorName = "";
		GameAccountRestrictionContext = 0;
	}
}
