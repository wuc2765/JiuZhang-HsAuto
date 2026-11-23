using HsAuto.Core.Models;

namespace HsAuto.Core.Automation;

public sealed record ActionExecutionResult(bool Attempted, bool Succeeded, BotAction? Action, string Reason)
{
	public static ActionExecutionResult NoAction(string reason)
	{
		return new ActionExecutionResult(Attempted: false, Succeeded: false, null, reason);
	}

	public static ActionExecutionResult Success(BotAction action)
	{
		return new ActionExecutionResult(Attempted: true, Succeeded: true, action, "执行成功");
	}

	public static ActionExecutionResult Failed(BotAction action, string reason)
	{
		return new ActionExecutionResult(Attempted: true, Succeeded: false, action, reason);
	}
}
