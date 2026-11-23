namespace HsAuto.Core.Automation;

public sealed record ShamanLoanerDeckPreparation(bool OfferDetected, bool Ready, bool Claimed, bool ClaimSubmitted, bool AccountReconfigurationRequired, string DeckName, string Reason)
{
	public static ShamanLoanerDeckPreparation NotDetected(string reason)
	{
		return new ShamanLoanerDeckPreparation(OfferDetected: false, Ready: true, Claimed: false, ClaimSubmitted: false, AccountReconfigurationRequired: false, "", reason ?? "");
	}

	public static ShamanLoanerDeckPreparation Blocked(string reason)
	{
		return new ShamanLoanerDeckPreparation(OfferDetected: true, Ready: false, Claimed: false, ClaimSubmitted: false, AccountReconfigurationRequired: false, "", reason ?? "");
	}
}
