namespace HsAuto.Core.Configuration;

public sealed record NewcomerTutorialEligibility(bool Ready, bool Required, string Reason)
{
	public static NewcomerTutorialEligibility Pending(string reason)
	{
		return new NewcomerTutorialEligibility(Ready: false, Required: false, reason);
	}

	public static NewcomerTutorialEligibility Resolved(bool required, string reason)
	{
		return new NewcomerTutorialEligibility(Ready: true, required, reason);
	}
}
