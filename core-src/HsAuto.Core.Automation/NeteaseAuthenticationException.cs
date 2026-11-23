using System;
using System.Net.Http;

namespace HsAuto.Core.Automation;

public sealed class NeteaseAuthenticationException : HttpRequestException
{
	public NeteaseAuthenticationException(string message)
		: base(message)
	{
	}

	public NeteaseAuthenticationException(string message, Exception innerException)
		: base(message, innerException)
	{
	}
}
