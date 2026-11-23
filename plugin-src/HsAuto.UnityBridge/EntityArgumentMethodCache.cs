using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;

namespace HsAuto.UnityBridge;

internal static class EntityArgumentMethodCache
{
	internal sealed class Binding
	{
		internal MethodInfo Method { get; }

		internal bool FirstNullable { get; }

		internal bool SecondNullable { get; }

		internal Binding(MethodInfo method, bool withBools)
		{
			Method = method;
			if (!(method == null) && withBools)
			{
				ParameterInfo[] parameters = method.GetParameters();
				FirstNullable = parameters[1].ParameterType == typeof(bool?);
				SecondNullable = parameters[2].ParameterType == typeof(bool?);
			}
		}

		internal object Invoke(object instance, object entity, bool? first = null, bool? second = null)
		{
			if (Method == null)
			{
				return null;
			}
			return Method.Invoke(instance, new object[3]
			{
				entity,
				FirstNullable ? ((object)first) : ((object)(first == true)),
				SecondNullable ? ((object)second) : ((object)(second == true))
			});
		}
	}

	private static readonly ConcurrentDictionary<(Type Owner, string Name, Type Entity, bool WithBools), Binding> Methods = new ConcurrentDictionary<(Type, string, Type, bool), Binding>();

	internal static Binding Get(Type owner, string name, Type entity, bool withBools)
	{
		return Methods.GetOrAdd((owner, name, entity, withBools), ((Type Owner, string Name, Type Entity, bool WithBools) key) => new Binding(key.Owner.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo candidate) =>
		{
			if (candidate.Name != key.Name || (key.WithBools && candidate.ReturnType != typeof(bool)))
			{
				return false;
			}
			ParameterInfo[] parameters = candidate.GetParameters();
			return parameters.Length == ((!key.WithBools) ? 1 : 3) && parameters[0].ParameterType.IsAssignableFrom(key.Entity) && (!key.WithBools || (IsBool(parameters[1].ParameterType) && IsBool(parameters[2].ParameterType)));
		}), key.WithBools));
	}

	private static bool IsBool(Type type)
	{
		if (!(type == typeof(bool)))
		{
			return type == typeof(bool?);
		}
		return true;
	}
}
