using System.Collections.Generic;

namespace HsAuto.Remote;

public sealed class LoginProxyBatch
{
	public List<string> Ids { get; set; } = new List<string>();

	public string Action { get; set; } = "";
}
