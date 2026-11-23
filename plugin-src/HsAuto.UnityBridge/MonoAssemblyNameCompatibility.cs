using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using MonoMod.RuntimeDetour;

namespace HsAuto.UnityBridge;

internal static class MonoAssemblyNameCompatibility
{
	private static NativeDetour _detour;

	private static Func<Assembly, bool, AssemblyName> _createName;

	private static readonly ConditionalWeakTable<Assembly, object> InvalidCodeBases = new ConditionalWeakTable<Assembly, object>();

	internal static bool Enabled
	{
		get
		{
			if (_detour != null)
			{
				return _detour.IsApplied;
			}
			return false;
		}
	}

	internal static void Initialize(ManualLogSource logger)
	{
		if (Enabled || Type.GetType("Mono.Runtime") == null)
		{
			return;
		}
		try
		{
			Assembly assembly = null;
			Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
			foreach (Assembly assembly2 in assemblies)
			{
				try
				{
					assembly2.GetName();
				}
				catch (Exception error) when (IsPathEncodingError(error))
				{
					assembly = assembly2;
					break;
				}
			}
			if (!(assembly == null))
			{
				MethodInfo method = typeof(Assembly).Assembly.GetType("System.Reflection.RuntimeAssembly", throwOnError: true).GetMethod("GetName", new Type[1] { typeof(bool) });
				MethodInfo method2 = typeof(AssemblyName).GetMethod("Create", BindingFlags.Static | BindingFlags.NonPublic, null, new Type[2]
				{
					typeof(Assembly),
					typeof(bool)
				}, null) ?? throw new MissingMethodException("Mono AssemblyName.Create");
				_createName = (Func<Assembly, bool, AssemblyName>)Delegate.CreateDelegate(typeof(Func<Assembly, bool, AssemblyName>), method2);
				AssemblyName assemblyName = _createName(assembly, arg2: false);
				if (assemblyName.FullName != assembly.FullName)
				{
					throw new InvalidOperationException("Mono assembly identity validation failed.");
				}
				InvalidCodeBases.GetValue(assembly, (Assembly _) => new object());
				MethodInfo method3 = typeof(MonoAssemblyNameCompatibility).GetMethod("GetName", BindingFlags.Static | BindingFlags.NonPublic);
				_detour = new NativeDetour(method, method3, new NativeDetourConfig
				{
					ManualApply = true,
					SkipILCopy = true
				});
				_detour.Apply();
				if (ReadName(assembly).FullName != assemblyName.FullName)
				{
					throw new InvalidOperationException("Mono assembly compatibility verification failed.");
				}
				logger.LogInfo("Mono assembly-name path compatibility enabled.");
			}
		}
		catch (Exception arg)
		{
			try
			{
				_detour?.Dispose();
			}
			catch (Exception arg2)
			{
				logger.LogWarning($"Mono assembly compatibility rollback failed: {arg2}");
			}
			_detour = null;
			logger.LogError($"Mono assembly-name path compatibility failed: {arg}");
		}
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static AssemblyName ReadName(Assembly assembly)
	{
		return assembly.GetName();
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static AssemblyName GetName(Assembly assembly, bool copiedName)
	{
		if (InvalidCodeBases.TryGetValue(assembly, out var _))
		{
			return _createName(assembly, arg2: false);
		}
		try
		{
			return _createName(assembly, arg2: true);
		}
		catch (Exception error) when (IsPathEncodingError(error))
		{
			InvalidCodeBases.GetValue(assembly, (Assembly _) => new object());
			return _createName(assembly, arg2: false);
		}
	}

	internal static bool IsPathEncodingError(Exception error)
	{
		if (error is ExecutionEngineException && error.Message.IndexOf("String conversion error", StringComparison.Ordinal) >= 0)
		{
			return error.Message.IndexOf("Illegal byte sequence", StringComparison.Ordinal) >= 0;
		}
		return false;
	}
}
