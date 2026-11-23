using System;

namespace HsAuto.Runtime;

public static class ProcessDiagnosticLoggingPolicy
{
	public const string EnvironmentVariableName = "HSAUTO_PROCESS_DIAGNOSTIC_LOGGING_ENABLED";

	public static string ToEnvironmentValue(bool enabled)
	{
		if (!enabled)
		{
			return "0";
		}
		return "1";
	}

	public static bool IsEnabled(string? value)
	{
		return string.Equals(value?.Trim(), "1", StringComparison.Ordinal);
	}

	public static bool IsEnabledFromEnvironment()
	{
		return IsEnabled(Environment.GetEnvironmentVariable("HSAUTO_PROCESS_DIAGNOSTIC_LOGGING_ENABLED"));
	}
}
