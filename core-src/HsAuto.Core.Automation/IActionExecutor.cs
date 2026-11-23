using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Models;

namespace HsAuto.Core.Automation;

public interface IActionExecutor
{
	Task<ActionExecutionResult> ExecuteAsync(BotDecisionEnvelope decision, CancellationToken cancellationToken);
}
