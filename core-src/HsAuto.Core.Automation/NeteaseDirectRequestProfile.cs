using System;

namespace HsAuto.Core.Automation;

public sealed record NeteaseDirectRequestProfile
{
	public string Endpoint { get; set; } = "https://hs-api.lushi.163.com/hs/predict/standard_substep";

	public string Sid { get; set; } = "";

	public string Cookie { get; set; } = "";

	public string UserAgent { get; set; } = "Mozilla/5.0 HSAng/4.0.4.459";

	public string ClientType { get; set; } = "win";

	public string Version { get; set; } = "4.0.4.459";

	public string BattleTag { get; set; } = "";

	public string CardGroup { get; set; } = "";

	public int HearthstoneBuildNumber { get; set; } = 246003;

	public byte[] Rc4Key { get; set; } = Array.Empty<byte>();

	public byte[] Rc4State { get; set; } = Array.Empty<byte>();

	public byte Rc4X { get; set; }

	public byte Rc4Y { get; set; }

	public byte[] XorStream { get; set; } = Array.Empty<byte>();

	public DateTimeOffset CapturedAt { get; set; } = DateTimeOffset.UtcNow;

	public NeteaseDirectRequestProfile AuthenticationOnly()
	{
		return this with
		{
			BattleTag = "",
			CardGroup = ""
		};
	}

	public void Validate()
	{
		if (!Uri.TryCreate(Endpoint, UriKind.Absolute, out Uri result) || result.Scheme != Uri.UriSchemeHttps || !result.Host.Equals("hs-api.lushi.163.com", StringComparison.OrdinalIgnoreCase))
		{
			throw new InvalidOperationException("最强AI2.0 请求地址无效。");
		}
		if (string.IsNullOrWhiteSpace(Sid) || string.IsNullOrWhiteSpace(Cookie))
		{
			throw new InvalidOperationException("AI2.0 鉴权信息缺失，等待自动重新采集。");
		}
		if (Rc4Key.Length != 16 && Rc4State.Length != 256 && XorStream.Length < 1024)
		{
			throw new InvalidOperationException("AI2.0 鉴权信息不完整，等待自动重新采集。");
		}
	}
}
