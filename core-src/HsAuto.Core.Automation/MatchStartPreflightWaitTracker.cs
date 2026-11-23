using System;

namespace HsAuto.Core.Automation;

public sealed class MatchStartPreflightWaitTracker
{
	public const string RecoveryStatus = "匹配前数据超时请求恢复";

	public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60.0);

	private string? _scope;

	private DateTimeOffset? _startedAt;

	private DateTimeOffset _lastLogAt;

	private string? _lastReason;

	private bool _recoveryLogged;

	public void Reset()
	{
		_scope = null;
		_startedAt = null;
		_lastReason = null;
		_recoveryLogged = false;
	}

	public MatchStartPreflightResult Wait(string scope, string reason, string diagnostic, DateTimeOffset now)
	{
		if (_scope != scope || !_startedAt.HasValue)
		{
			Reset();
			_scope = scope;
			_startedAt = now;
		}
		TimeSpan timeSpan = ((now >= _startedAt.Value) ? (now - _startedAt.Value) : TimeSpan.Zero);
		bool flag = timeSpan >= Timeout;
		bool flag2 = _lastReason != reason || now - _lastLogAt >= TimeSpan.FromSeconds(15.0) || (flag && !_recoveryLogged);
		if (flag2)
		{
			_lastReason = reason;
			_lastLogAt = now;
			_recoveryLogged |= flag;
		}
		string message = (flag ? $"{"匹配前数据超时请求恢复"}：{reason}已持续 {timeSpan.TotalSeconds:0} 秒，重启本账号客户端和脚本" : $"{reason}，已等待 {timeSpan.TotalSeconds:0}/{Timeout.TotalSeconds:0} 秒，暂不开始对局");
		return MatchStartPreflightResult.WaitFor(message) with
		{
			ShouldLog = flag2,
			Diagnostic = diagnostic
		};
	}
}
