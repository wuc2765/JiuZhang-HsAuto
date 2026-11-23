using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;

namespace HsAuto.Updating;

public static class UpdateRetryPolicy
{
	public static TimeSpan InitialDelay()
	{
		return TimeSpan.Zero;
	}

	public static TimeSpan RetryDelay(int failedAttempt, TimeSpan? retryAfter = null, double? jitter = null)
	{
		double num = Math.Min(1800.0, 120.0 * Math.Pow(2.0, Math.Clamp((long)failedAttempt - 1L, 0L, 4L))) * 0.5;
		if (retryAfter.HasValue)
		{
			TimeSpan valueOrDefault = retryAfter.GetValueOrDefault();
			if (valueOrDefault > TimeSpan.Zero)
			{
				num = Math.Max(num, Math.Min(valueOrDefault.TotalSeconds, 86400.0) + 0.0);
			}
		}
		return TimeSpan.FromSeconds(num);
	}

	public static TimeSpan? GetRetryAfter(Exception exception)
	{
		if (exception is UpdateSourceException ex)
		{
			return ex.RetryAfter;
		}
		if (exception is AggregateException { InnerExceptions: var innerExceptions })
		{
			return innerExceptions.Select(GetRetryAfter).Max();
		}
		if (exception.InnerException != null)
		{
			return GetRetryAfter(exception.InnerException);
		}
		return null;
	}

	public static void EnsureSuccess(HttpResponseMessage response)
	{
		if (response.IsSuccessStatusCode)
		{
			return;
		}
		RetryConditionHeaderValue retryAfter = response.Headers.RetryAfter;
		TimeSpan? retryAfter2 = retryAfter?.Delta ?? (retryAfter?.Date - DateTimeOffset.UtcNow);
		throw new UpdateSourceException(response.StatusCode, retryAfter2);
	}
}
