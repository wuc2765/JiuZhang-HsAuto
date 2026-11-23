using System;
using System.Linq;
using System.Reflection;

namespace HsAuto.UnityBridge;

internal static class AccountInventoryReader
{
	private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

	public static bool? UndergroundUnlocked(object? saves)
	{
		try
		{
			MethodInfo methodInfo = saves?.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo m) => m.Name == "IsDataReady" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.IsEnum);
			if (methodInfo == null)
			{
				return null;
			}
			object key = Enum.Parse(methodInfo.GetParameters()[0].ParameterType, "PLAYER_FLAGS");
			object obj = methodInfo.Invoke(saves, new object[1] { key });
			if (!(obj is bool) || !(bool)obj)
			{
				return null;
			}
			MethodInfo methodInfo2 = saves.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo m) => m.Name == "GetSubkeyValue" && m.ReturnType == typeof(bool) && m.GetParameters().Length == 3 && m.GetParameters()[0].ParameterType == key.GetType() && m.GetParameters()[1].ParameterType.IsEnum && m.GetParameters()[2].ParameterType == typeof(long).MakeByRefType());
			if (methodInfo2 == null)
			{
				return null;
			}
			object[] array = new object[3]
			{
				key,
				Enum.Parse(methodInfo2.GetParameters()[1].ParameterType, "PLAYER_FLAGS_HAS_UNLOCKED_UNDERGROUND_ARENA"),
				0L
			};
			obj = methodInfo2.Invoke(saves, array);
			return obj is bool && (bool)obj && array[2] is long num && num == 1;
		}
		catch
		{
			return null;
		}
	}

	public static long? ArenaTickets(object? cache, Type? inventoryType)
	{
		try
		{
			MethodInfo methodInfo = cache?.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo m) => m.Name == "GetNetObject" && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 1 && m.GetParameters().Length == 0);
			object obj = ((inventoryType == null) ? null : methodInfo?.MakeGenericMethod(inventoryType).Invoke(cache, null));
			return (obj?.GetType().GetProperty("Balance", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(obj) is int num && num >= 0) ? new long?(num) : ((long?)null);
		}
		catch
		{
			return null;
		}
	}
}
