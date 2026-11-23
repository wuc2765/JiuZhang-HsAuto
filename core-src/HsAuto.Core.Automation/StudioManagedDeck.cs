namespace HsAuto.Core.Automation;

public sealed record StudioManagedDeck(long DeckId, string Name, string Code, string Signature, bool? IsPlayable, int? CardCount, bool Saving, string UnavailableReason);
