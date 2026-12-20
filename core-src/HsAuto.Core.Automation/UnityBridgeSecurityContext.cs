namespace HsAuto.Core.Automation;

public sealed record UnityBridgeSecurityContext(string CapabilityToken, string BridgeSecret, string ClientInstanceId, bool GoldStudioEnabled = false);
