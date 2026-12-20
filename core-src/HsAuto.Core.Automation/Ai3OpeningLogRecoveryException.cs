using System;

namespace HsAuto.Core.Automation;

internal sealed class Ai3OpeningLogRecoveryException : InvalidOperationException
{
	public Ai3OpeningLogRecoveryException(int logTurn, int turn)
		: base($"开局日志失步请求恢复：开局反复读取旧回合（日志={logTurn}，客户端={turn}），已尝试重新读取本进程日志")
	{
	}
}
