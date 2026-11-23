using HsAuto.Core.Automation;

namespace HsAuto.Core.Strategy;

internal interface IConstructedTerminalStateProvider
{
	PowerLogTerminalState? AuthoritativeTerminalState { get; }
}
