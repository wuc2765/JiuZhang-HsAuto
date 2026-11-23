using System;
using System.Net;
using System.Net.Http;

namespace HsAuto.Updating;

public sealed class UpdateSourceException(HttpStatusCode statusCode, TimeSpan? retryAfter) : HttpRequestException($"更新源暂时不可用（HTTP {(int)statusCode}）。", null, statusCode)
{
	public TimeSpan? RetryAfter { get; } = retryAfter;
}
