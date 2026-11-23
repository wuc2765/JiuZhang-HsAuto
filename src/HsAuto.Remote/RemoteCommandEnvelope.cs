using System;

namespace HsAuto.Remote;

public sealed class RemoteCommandEnvelope
{
	public string CommandId { get; set; } = "";

	public string Type { get; set; } = "";

	public string? RemoteAccountId { get; set; }

	public string PayloadJson { get; set; } = "{}";

	public long? ExpectedRevision { get; set; }

	public DateTime IssuedAtUtc { get; set; }

	public DateTime ExpiresAtUtc { get; set; }
}
