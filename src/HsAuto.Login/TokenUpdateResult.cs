namespace HsAuto.Login;

public enum TokenUpdateResult
{
	Updated,
	InvalidToken,
	AccountNotFound,
	TokenOwnerMismatch,
	TokenOwnerConflict
}
