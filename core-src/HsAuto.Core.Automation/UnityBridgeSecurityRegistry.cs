using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace HsAuto.Core.Automation;

public static class UnityBridgeSecurityRegistry
{
	private static readonly ConcurrentDictionary<string, UnityBridgeSecurityContext> Contexts = new ConcurrentDictionary<string, UnityBridgeSecurityContext>(StringComparer.Ordinal);

	public static void Register(string pipeName, string capabilityToken, string bridgeSecret, string clientInstanceId, bool goldStudioEnabled = false)
	{
		if (string.IsNullOrWhiteSpace(pipeName) || string.IsNullOrWhiteSpace(capabilityToken) || string.IsNullOrWhiteSpace(bridgeSecret) || string.IsNullOrWhiteSpace(clientInstanceId))
		{
			throw new ArgumentException("UnityBridge 安全上下文不能为空。");
		}
		Contexts[pipeName] = new UnityBridgeSecurityContext(capabilityToken, bridgeSecret, clientInstanceId, goldStudioEnabled);
	}

	public static void RefreshCapability(string clientInstanceId, string bridgeSecret, string capabilityToken, bool goldStudioEnabled = false)
	{
		if (string.IsNullOrWhiteSpace(capabilityToken))
		{
			throw new ArgumentException("授权不能为空。", "capabilityToken");
		}
		foreach (KeyValuePair<string, UnityBridgeSecurityContext> context in Contexts)
		{
			UnityBridgeSecurityContext value = context.Value;
			if (value.ClientInstanceId == clientInstanceId && value.BridgeSecret == bridgeSecret)
			{
				Contexts.TryUpdate(context.Key, value with
				{
					CapabilityToken = capabilityToken,
					GoldStudioEnabled = goldStudioEnabled
				}, value);
			}
		}
	}

	public static bool TryGet(string pipeName, out UnityBridgeSecurityContext context)
	{
		return Contexts.TryGetValue(pipeName, out context);
	}

	public static void Remove(string pipeName)
	{
		Contexts.TryRemove(pipeName, out UnityBridgeSecurityContext _);
	}
}
