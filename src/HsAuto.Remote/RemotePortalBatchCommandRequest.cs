using System.Collections.Generic;

namespace HsAuto.Remote;

public sealed class RemotePortalBatchCommandRequest
{
	public List<RemotePortalCommandRequest> Commands { get; set; } = new List<RemotePortalCommandRequest>();
}
