using System.IO;

namespace HsAuto.Core.Automation;

public sealed class DuplicateClientLoginException : IOException
{
	public DuplicateClientLoginException()
		: base("登录恢复途中再次被顶下线，需要重新启动本账号客户端。")
	{
	}
}
