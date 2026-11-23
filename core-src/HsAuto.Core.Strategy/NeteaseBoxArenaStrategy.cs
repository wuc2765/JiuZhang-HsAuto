using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Automation;
using HsAuto.Core.Configuration;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public sealed class NeteaseBoxArenaStrategy : IConstructedStrategy, IInitializableConstructedStrategy, IConstructedActionExecutionObserver
{
	public const string StrategyName = "NeteaseBoxArena";

	public const string DisplayName = "更强AI";

	private readonly NeteaseBoxConstructedStrategy _inner;

	public string Name => "NeteaseBoxArena";

	public event Action<string>? Log;

	public NeteaseBoxArenaStrategy(INeteaseBoxRecommendationSource? source = null, bool enableDiagnostics = false, NeteaseBoxConstructedRecoveryState? recoveryState = null, TimeProvider? timeProvider = null)
	{
		if (source == null)
		{
			source = new NeteaseBoxRecommendationSource(enableDiagnostics, TimeSpan.FromSeconds(1.0));
		}
		_inner = new NeteaseBoxConstructedStrategy(source, enableDiagnostics, recoveryState, timeProvider);
		_inner.Log += (string message) =>
		{
			Log?.Invoke(FormatArenaLog(message));
		};
	}

	public Task InitializeAsync(ConstructedStrategyRuntimeContext context, CancellationToken cancellationToken)
	{
		return _inner.InitializeAsync(context, cancellationToken);
	}

	public Task<IReadOnlyList<ConstructedAction>> DecideAsync(ConstructedGameState state, ConstructedSettings settings, CancellationToken cancellationToken)
	{
		return _inner.DecideAsync(state, settings, cancellationToken);
	}

	public void OnActionExecutionSucceeded(ConstructedGameState state, ConstructedAction action)
	{
		_inner.OnActionExecutionSucceeded(state, action);
	}

	private static string FormatArenaLog(string message)
	{
		return (message ?? "").Replace("最强AI传统对战策略", "竞技场更强AI对局策略", StringComparison.Ordinal).Replace("最强AI", "更强AI", StringComparison.Ordinal).Replace("传统对战", "竞技场对局", StringComparison.Ordinal);
	}
}
