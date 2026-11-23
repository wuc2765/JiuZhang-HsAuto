namespace HsAuto.Core.Models;

public enum ConstructedActionType
{
	NoOp,
	Wait,
	MulliganKeep,
	MulliganReplace,
	ConfirmMulligan,
	PlayCard,
	PlayCardWithTarget,
	Attack,
	UseHeroPower,
	UseHeroPowerWithTarget,
	UseLocation,
	UseLocationWithTarget,
	TradeCard,
	InternalOption,
	ChooseOption,
	EndTurn,
	CancelPendingInput,
	Concede
}
