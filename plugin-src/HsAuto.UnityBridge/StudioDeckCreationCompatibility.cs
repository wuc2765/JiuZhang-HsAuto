using System;
using System.Linq;
using System.Reflection;

namespace HsAuto.UnityBridge;

internal static class StudioDeckCreationCompatibility
{
	internal const string ErrorCode = "STUDIO_DECK_API_UNSUPPORTED";

	internal static MethodInfo Resolve(Type managerType)
	{
		MethodInfo[] source = (from m in managerType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
			where m.Name == "SendCreateDeck" && !m.IsGenericMethod && m.ReturnType == typeof(void)
			where Matches(m.GetParameters())
			select m).ToArray();
		int[] array = new int[2] { 6, 5 };
		foreach (int count in array)
		{
			MethodInfo[] array2 = source.Where((MethodInfo m) => m.GetParameters().Length == count).ToArray();
			if (array2.Length == 1)
			{
				return array2[0];
			}
			if (array2.Length > 1)
			{
				break;
			}
		}
		throw new NotSupportedException("STUDIO_DECK_API_UNSUPPORTED: CollectionManager.SendCreateDeck has no unambiguous supported signature.");
	}

	private static bool Matches(ParameterInfo[] p)
	{
		if ((p.Length == 5 || p.Length == 6) && p[0].ParameterType.IsEnum && p[0].ParameterType.FullName == "PegasusShared.DeckType" && p[1].ParameterType == typeof(string) && p[2].ParameterType == typeof(string) && p[3].ParameterType.IsEnum && p[3].ParameterType.FullName == "PegasusShared.DeckSourceType" && p[4].ParameterType == typeof(string))
		{
			if (p.Length != 5)
			{
				if (p[5].ParameterType == typeof(bool) && p[5].Name == "isHeroOverridden" && p[5].IsOptional)
				{
					return object.Equals(p[5].DefaultValue, false);
				}
				return false;
			}
			return true;
		}
		return false;
	}

	internal static object[] Arguments(MethodInfo method, string name, object hero, string code)
	{
		ParameterInfo[] parameters = method.GetParameters();
		if (!Matches(parameters))
		{
			throw new NotSupportedException("STUDIO_DECK_API_UNSUPPORTED: unsupported deck creation parameters.");
		}
		object[] array = new object[parameters.Length];
		array[0] = Enum.ToObject(parameters[0].ParameterType, 1);
		array[1] = name;
		array[2] = hero;
		array[3] = Enum.ToObject(parameters[3].ParameterType, 5);
		array[4] = code;
		if (parameters.Length == 6)
		{
			array[5] = false;
		}
		return array;
	}
}
