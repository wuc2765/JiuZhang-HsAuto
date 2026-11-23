using System.Text.Json;

namespace HsAuto.Core.Monitoring;

public sealed record AccountRecoveryRequest(AccountRecoveryTarget Target, string Reason)
{
	public bool IsValid
	{
		get
		{
			if ((object)Target != null && !string.IsNullOrWhiteSpace(Target.AccountId) && !string.IsNullOrWhiteSpace(Target.SessionId) && Target.HearthstoneProcessId > 0)
			{
				return !string.IsNullOrWhiteSpace(Reason);
			}
			return false;
		}
	}

	public bool Matches(string accountId, string sessionId, int processId)
	{
		if (IsValid && Target.AccountId == accountId && Target.SessionId == sessionId)
		{
			return Target.HearthstoneProcessId == processId;
		}
		return false;
	}

	public string Serialize()
	{
		return JsonSerializer.Serialize(this);
	}

	public static bool TryParse(string? value, out AccountRecoveryRequest? request)
	{
		request = null;
		if (string.IsNullOrWhiteSpace(value))
		{
			return false;
		}
		try
		{
			AccountRecoveryRequest accountRecoveryRequest = JsonSerializer.Deserialize<AccountRecoveryRequest>(value);
			if ((object)accountRecoveryRequest == null || !accountRecoveryRequest.IsValid)
			{
				return false;
			}
			request = accountRecoveryRequest;
			return true;
		}
		catch (JsonException)
		{
			return false;
		}
	}
}
