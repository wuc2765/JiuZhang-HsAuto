using System;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Threading;
using BepInEx.Logging;
using HarmonyLib;

namespace HsAuto.UnityBridge;

internal static class AttackInputMethodCorrection
{
	private const string HarmonyId = "local.overlay.input-telemetry";

	private const string AutomationEnvironmentVariable = "HSAUTO_ATTACK_INPUT_CORRECTION_AUTOMATION_ACTIVE";

	private const int HandshakePacketType = 168;

	private const int AttackHistoryBlockType = 1;

	private static readonly object LifecycleLock = new object();

	private static readonly AttackInputMethodCorrectionState State = new AttackInputMethodCorrectionState(0L);

	private static ManualLogSource _logger;

	private static Harmony _harmony;

	private static MethodInfo _historyTypeGetter;

	private static MethodInfo _historySourceGetter;

	private static MethodInfo _historyTargetGetter;

	private static int _installed;

	private static int _automationActive;

	private static long _correctedEvents;

	private static long _failures;

	private static string _lastError = "";

	public static bool Installed => Volatile.Read(ref _installed) != 0;

	public static bool AutomationActive => Volatile.Read(ref _automationActive) != 0;

	public static void InitializeFromEnvironment(ManualLogSource logger)
	{
		_logger = logger;
		Configure(string.Equals(Environment.GetEnvironmentVariable(AutomationEnvironmentVariable), "1", StringComparison.Ordinal));
		Install();
	}

	public static void Configure(bool automationActive)
	{
		Volatile.Write(ref _automationActive, automationActive ? 1 : 0);
	}

	public static long RegisterPendingConstructedOption(int sourceEntityId, int targetEntityId, bool sourceWasInHand)
	{
		if ((!AutomationActive | sourceWasInHand) || sourceEntityId <= 0 || targetEntityId <= 0)
		{
			return 0L;
		}
		return State.RegisterCandidate(sourceEntityId, targetEntityId, Stopwatch.GetTimestamp());
	}

	public static void CancelPendingConstructedOption(long token)
	{
		State.CancelCandidate(token);
	}

	public static object BuildStatus()
	{
		AttackInputMethodCorrectionSnapshot attackInputMethodCorrectionSnapshot = State.Snapshot();
		return new
		{
			installed = Installed,
			automationActive = AutomationActive,
			processScoped = true,
			operatingSystemInput = false,
			gameHandle = attackInputMethodCorrectionSnapshot.GameHandle,
			pendingCandidates = attackInputMethodCorrectionSnapshot.PendingCandidates,
			confirmedAttacks = attackInputMethodCorrectionSnapshot.ConfirmedAttacks,
			registeredCandidates = attackInputMethodCorrectionSnapshot.RegisteredCandidates,
			matchedCandidates = attackInputMethodCorrectionSnapshot.MatchedCandidates,
			cancelledCandidates = attackInputMethodCorrectionSnapshot.CancelledCandidates,
			expiredCandidates = attackInputMethodCorrectionSnapshot.ExpiredCandidates,
			overflowedCandidates = attackInputMethodCorrectionSnapshot.OverflowedCandidates,
			abandonedConfirmedAttacks = attackInputMethodCorrectionSnapshot.AbandonedConfirmedAttacks,
			consumedMatches = attackInputMethodCorrectionSnapshot.ConsumedMatches,
			lastCorrectedAttackCount = attackInputMethodCorrectionSnapshot.LastConsumedAttackCount,
			correctedEvents = Interlocked.Read(ref _correctedEvents),
			failures = Interlocked.Read(ref _failures),
			lastError = (Volatile.Read(ref _lastError) ?? "")
		};
	}

	public static void Shutdown()
	{
		lock (LifecycleLock)
		{
			Volatile.Write(ref _automationActive, 0);
			if (_harmony == null)
			{
				Volatile.Write(ref _installed, 0);
				return;
			}
			try
			{
				_harmony.UnpatchSelf();
			}
			catch (Exception exception)
			{
				RecordFailure("unpatch", exception);
			}
			finally
			{
				_harmony = null;
				Volatile.Write(ref _installed, 0);
			}
		}
	}

	private static void Install()
	{
		lock (LifecycleLock)
		{
			if (Installed)
			{
				return;
			}
			try
			{
				Type type = AccessTools.TypeByName("Blizzard.T5.Network.RpcController") ?? throw new MissingMemberException("Blizzard.T5.Network.RpcController was not found.");
				MethodInfo original = AccessTools.Method(type, "SendData", new Type[1] { typeof(byte[]) }) ?? throw new MissingMethodException(type.FullName, "SendData(byte[])");
				Type type2 = AccessTools.TypeByName("PegasusGame.PowerHistoryStart") ?? throw new MissingMemberException("PegasusGame.PowerHistoryStart was not found.");
				Type type3 = AccessTools.TypeByName("Network") ?? throw new MissingMemberException("Network was not found.");
				MethodInfo original2 = AccessTools.Method(type3, "GetBlockStart", new Type[1] { type2 }) ?? throw new MissingMethodException(type3.FullName, "GetBlockStart(PowerHistoryStart)");
				_historyTypeGetter = AccessTools.PropertyGetter(type2, "Type") ?? throw new MissingMethodException(type2.FullName, "get_Type");
				_historySourceGetter = AccessTools.PropertyGetter(type2, "Source") ?? throw new MissingMethodException(type2.FullName, "get_Source");
				_historyTargetGetter = AccessTools.PropertyGetter(type2, "Target") ?? throw new MissingMethodException(type2.FullName, "get_Target");
				Type type4 = AccessTools.TypeByName("HearthstoneTelemetry.TelemetryClient") ?? throw new MissingMemberException("HearthstoneTelemetry.TelemetryClient was not found.");
				MethodInfo original3 = AccessTools.Method(type4, "SendAttackInputMethod", new Type[5]
				{
					typeof(long),
					typeof(long),
					typeof(int),
					typeof(long),
					typeof(int)
				}) ?? throw new MissingMethodException(type4.FullName, "SendAttackInputMethod(long,long,int,long,int)");
				_harmony = new Harmony(HarmonyId);
				_harmony.Patch(original, new HarmonyMethod(typeof(AttackInputMethodCorrection), "HandshakeSendDataPrefix"));
				_harmony.Patch(original2, new HarmonyMethod(typeof(AttackInputMethodCorrection), "PowerHistoryStartPrefix"));
				_harmony.Patch(original3, new HarmonyMethod(typeof(AttackInputMethodCorrection), "SendAttackInputMethodPrefix"));
				Volatile.Write(ref _installed, 1);
				Volatile.Write(ref _lastError, "");
				_logger?.LogInfo("AttackInputMethod correction installed with process-scoped option/history correlation.");
			}
			catch (Exception exception)
			{
				try
				{
					_harmony?.UnpatchSelf();
				}
				catch
				{
				}
				_harmony = null;
				Volatile.Write(ref _installed, 0);
				RecordFailure("install", exception);
			}
		}
	}

	private static void HandshakeSendDataPrefix(byte[] __0)
	{
		if (__0 == null || __0.Length < 10 || ReadLittleEndianInt32(__0, 0) != HandshakePacketType)
		{
			return;
		}
		try
		{
			int offset = 8;
			if (TryReadVarint(__0, ref offset, out var value) && value == 8 && TryReadVarint(__0, ref offset, out var value2) && value2 <= long.MaxValue)
			{
				State.ObserveGameHandle((long)value2);
			}
		}
		catch (Exception exception)
		{
			RecordFailure("handshake", exception);
		}
	}

	private static void PowerHistoryStartPrefix(object __0)
	{
		if (__0 == null || !State.HasPendingCandidates)
		{
			return;
		}
		try
		{
			if (Convert.ToInt32(_historyTypeGetter.Invoke(__0, null), CultureInfo.InvariantCulture) == AttackHistoryBlockType)
			{
				int sourceEntityId = Convert.ToInt32(_historySourceGetter.Invoke(__0, null), CultureInfo.InvariantCulture);
				int targetEntityId = Convert.ToInt32(_historyTargetGetter.Invoke(__0, null), CultureInfo.InvariantCulture);
				State.ConfirmAttack(sourceEntityId, targetEntityId, Stopwatch.GetTimestamp());
			}
		}
		catch (Exception exception)
		{
			RecordFailure("power-history", exception);
		}
	}

	private static void SendAttackInputMethodPrefix(ref long __0, ref long __1, ref int __2, ref long __3, ref int __4)
	{
		try
		{
			if (State.TryConsumeConfirmedAttacks(out var confirmedAttacks))
			{
				AttackInputTelemetryValues attackInputTelemetryValues = AttackInputMethodCorrectionState.MergeConfirmedDragAttacks(new AttackInputTelemetryValues(__0, __1, __2, __3, __4), confirmedAttacks);
				__0 = attackInputTelemetryValues.TotalNumAttacks;
				__1 = attackInputTelemetryValues.TotalClickAttacks;
				__2 = attackInputTelemetryValues.PercentClickAttacks;
				__3 = attackInputTelemetryValues.TotalDragAttacks;
				__4 = attackInputTelemetryValues.PercentDragAttacks;
				Interlocked.Increment(ref _correctedEvents);
			}
		}
		catch (Exception exception)
		{
			RecordFailure("telemetry", exception);
		}
	}

	private static int ReadLittleEndianInt32(byte[] data, int offset)
	{
		return data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24);
	}

	private static bool TryReadVarint(byte[] data, ref int offset, out ulong value)
	{
		value = 0uL;
		for (int i = 0; i < 64; i += 7)
		{
			if (offset >= data.Length)
			{
				break;
			}
			byte b = data[offset++];
			value |= (ulong)((long)(b & 0x7F) << i);
			if ((b & 0x80) == 0)
			{
				return true;
			}
		}
		return false;
	}

	private static void RecordFailure(string stage, Exception exception)
	{
		Interlocked.Increment(ref _failures);
		string text = stage + ": " + exception.GetType().Name + ": " + exception.Message;
		Volatile.Write(ref _lastError, text);
		if (string.Equals(stage, "install", StringComparison.Ordinal) || string.Equals(stage, "unpatch", StringComparison.Ordinal))
		{
			_logger?.LogWarning("AttackInputMethod correction " + text);
		}
	}
}
