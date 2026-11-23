using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using BepInEx.Logging;

namespace HsAuto.UnityBridge;

internal static class ProcessScopedUserUiExecution
{
	internal const string EnabledEnvironmentVariable = "HSAUTO_PROCESS_USER_UI_EXECUTION_ENABLED";

	private const BindingFlags InstanceFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

	private const BindingFlags StaticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

	private static readonly object ResolveLock = new object();

	private static ManualLogSource _logger;

	private static MethodInfo _networkGetMethod;

	private static MethodInfo _sendUserUiMethod;

	private static int _enabled;

	private static int _resolutionAttempts;

	private static long _actionSequences;

	private static long _packetsAttempted;

	private static long _packetsSent;

	private static long _packetsFailed;

	private static long _lastPacketUtcTicks;

	private static string _lastAction = "";

	private static string _lastError = "";

	internal static bool Enabled => Volatile.Read(ref _enabled) != 0;

	internal static void InitializeFromEnvironment(ManualLogSource logger)
	{
		_logger = logger;
		string environmentVariable = Environment.GetEnvironmentVariable("HSAUTO_PROCESS_USER_UI_EXECUTION_ENABLED");
		Configure(string.Equals(environmentVariable?.Trim(), "1", StringComparison.OrdinalIgnoreCase) || string.Equals(environmentVariable?.Trim(), "true", StringComparison.OrdinalIgnoreCase));
	}

	internal static void Configure(bool enabled)
	{
		Volatile.Write(ref _enabled, enabled ? 1 : 0);
	}

	internal static void BeginAction(int sourceEntityId, int targetEntityId, bool holdSource, string action)
	{
		if (!Enabled)
		{
			return;
		}
		Interlocked.Increment(ref _actionSequences);
		_lastAction = action ?? "";
		if (sourceEntityId <= 0)
		{
			TrySend(0, 0, 0);
			return;
		}
		TrySend(sourceEntityId, 0, 0);
		if (targetEntityId > 0)
		{
			TrySend(targetEntityId, holdSource ? sourceEntityId : 0, sourceEntityId);
		}
		else if (holdSource)
		{
			TrySend(0, sourceEntityId, 0);
		}
	}

	internal static void CompleteAction(string action)
	{
		if (Enabled)
		{
			_lastAction = action ?? _lastAction;
			TrySend(0, 0, 0);
		}
	}

	internal static object BuildStatus()
	{
		long num = Interlocked.Read(ref _lastPacketUtcTicks);
		return new
		{
			enabled = Enabled,
			defaultEnabled = false,
			isolation = "process-network-singleton",
			processId = Process.GetCurrentProcess().Id,
			operatingSystemInput = false,
			bridgeRoundTripsPerAction = 0,
			actionSequences = Interlocked.Read(ref _actionSequences),
			packetsAttempted = Interlocked.Read(ref _packetsAttempted),
			packetsSent = Interlocked.Read(ref _packetsSent),
			packetsFailed = Interlocked.Read(ref _packetsFailed),
			resolutionAttempts = Volatile.Read(ref _resolutionAttempts),
			nativeMethodResolved = (_sendUserUiMethod != null),
			lastAction = _lastAction,
			lastPacketUtc = ((num > 0) ? new DateTimeOffset(num, TimeSpan.Zero).ToString("O") : ""),
			lastError = _lastError
		};
	}

	private static void TrySend(int overCard, int heldCard, int arrowOrigin)
	{
		Interlocked.Increment(ref _packetsAttempted);
		try
		{
			if (!TryResolveMethods())
			{
				Interlocked.Increment(ref _packetsFailed);
				return;
			}
			object obj = _networkGetMethod.Invoke(null, null);
			if (obj == null)
			{
				_lastError = "Network.Get() returned null.";
				Interlocked.Increment(ref _packetsFailed);
				return;
			}
			_sendUserUiMethod.Invoke(obj, new object[5] { overCard, heldCard, arrowOrigin, 0, 0 });
			Interlocked.Increment(ref _packetsSent);
			Interlocked.Exchange(ref _lastPacketUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
			_lastError = "";
		}
		catch (Exception exception)
		{
			_lastError = Flatten(exception);
			Interlocked.Increment(ref _packetsFailed);
		}
	}

	private static bool TryResolveMethods()
	{
		if (_networkGetMethod != null && _sendUserUiMethod != null)
		{
			return true;
		}
		lock (ResolveLock)
		{
			if (_networkGetMethod != null && _sendUserUiMethod != null)
			{
				return true;
			}
			Interlocked.Increment(ref _resolutionAttempts);
			try
			{
				Type type = AppDomain.CurrentDomain.GetAssemblies().Select((Assembly assembly) =>
				{
					try
					{
						return assembly.GetType("Network", throwOnError: false);
					}
					catch
					{
						return (Type)null;
					}
				}).FirstOrDefault((Type type2) => type2 != null);
				if (type == null)
				{
					_lastError = "Network type was not loaded.";
					return false;
				}
				MethodInfo method = type.GetMethod("Get", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
				MethodInfo methodInfo = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo methodInfo2) =>
				{
					if (!string.Equals(methodInfo2.Name, "SendUserUI", StringComparison.Ordinal))
					{
						return false;
					}
					ParameterInfo[] parameters = methodInfo2.GetParameters();
					return parameters.Length == 5 && parameters.All((ParameterInfo parameter) => parameter.ParameterType == typeof(int));
				});
				if (method == null || methodInfo == null)
				{
					_lastError = "Network.Get()/SendUserUI(int,int,int,int,int) was not found.";
					return false;
				}
				_networkGetMethod = method;
				_sendUserUiMethod = methodInfo;
				_lastError = "";
				return true;
			}
			catch (Exception exception)
			{
				_lastError = Flatten(exception);
				_logger?.LogWarning("Process-scoped UserUI resolution failed: " + _lastError);
				return false;
			}
		}
	}

	private static string Flatten(Exception exception)
	{
		while (exception is TargetInvocationException { InnerException: not null } ex)
		{
			exception = ex.InnerException;
		}
		return exception?.Message ?? "unknown error";
	}
}
