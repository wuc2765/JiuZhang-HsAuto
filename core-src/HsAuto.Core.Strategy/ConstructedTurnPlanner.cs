using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

public sealed class ConstructedTurnPlanner
{
	public ConstructedTurnPlan Plan<TState>(ConstructedGameState observed, IConstructedTurnPlanningProfile<TState> profile, TimeSpan? budget = null, int maxDepth = 10) where TState : notnull
	{
		Stopwatch stopwatch = Stopwatch.StartNew();
		TimeSpan limit = budget ?? TimeSpan.FromMilliseconds(80.0);
		Dictionary<string, double> memo = new Dictionary<string, double>(StringComparer.Ordinal);
		List<ConstructedPlanCandidate> candidates = new List<ConstructedPlanCandidate>();
		bool timedOut = false;
		Search(profile.CreateInitialState(observed), new List<ConstructedAction>(), 0.0, 0, 0, 0, 0);
		stopwatch.Stop();
		ConstructedPlanCandidate[] array = (from candidate in candidates
			orderby candidate.Score descending, candidate.EnemyHeroDamage descending, candidate.SelfDamage, candidate.ManaSpent descending, candidate.Actions.Count
			select candidate).ThenBy(CandidateKey, StringComparer.Ordinal).Take(3).ToArray();
		ConstructedPlanCandidate constructedPlanCandidate = array.FirstOrDefault() ?? new ConstructedPlanCandidate(0.0, 0, 0, 0, Array.Empty<ConstructedAction>(), "无合法动作");
		return new ConstructedTurnPlan
		{
			TotalScore = constructedPlanCandidate.Score,
			Actions = constructedPlanCandidate.Actions,
			TopCandidates = array,
			Elapsed = stopwatch.Elapsed,
			TimedOut = timedOut,
			Summary = constructedPlanCandidate.Summary
		};
		void ConsiderCandidate(ConstructedPlanCandidate candidate)
		{
			candidates.Add(candidate);
			if (candidates.Count > 3)
			{
				ConstructedPlanCandidate item = (from constructedPlanCandidate2 in candidates
					orderby constructedPlanCandidate2.Score, constructedPlanCandidate2.EnemyHeroDamage, constructedPlanCandidate2.SelfDamage descending, constructedPlanCandidate2.ManaSpent, constructedPlanCandidate2.Actions.Count descending
					select constructedPlanCandidate2).ThenByDescending(CandidateKey, StringComparer.Ordinal).First();
				candidates.Remove(item);
			}
		}
		void Search(TState state, List<ConstructedAction> path, double score, int enemyDamage, int selfDamage, int manaSpent, int depth)
		{
			if (depth > 1 && stopwatch.Elapsed >= limit)
			{
				timedOut = true;
			}
			else
			{
				double score2 = score + profile.CompletionAdjustment(observed, state);
				ConsiderCandidate(new ConstructedPlanCandidate(score2, enemyDamage, selfDamage, manaSpent, path.ToArray(), BuildSummary(score2, path)));
				if (depth < maxDepth && !profile.IsTerminal(state))
				{
					string stateKey = profile.GetStateKey(state);
					if (!memo.TryGetValue(stateKey, out var value) || !(value >= score))
					{
						memo[stateKey] = score;
						List<(ConstructedActionEvaluation, TState)> list = new List<(ConstructedActionEvaluation, TState)>();
						foreach (ConstructedAction item2 in profile.GenerateActions(observed, state))
						{
							if (depth > 0 && stopwatch.Elapsed >= limit)
							{
								timedOut = true;
								break;
							}
							ConstructedActionEvaluation constructedActionEvaluation = profile.TryApply(observed, state, item2, out TState nextState);
							if (constructedActionEvaluation.Legal)
							{
								list.Add((constructedActionEvaluation, nextState));
							}
						}
						foreach (var item3 in list.OrderByDescending(((ConstructedActionEvaluation Evaluation, TState State) item) => item.Evaluation.Score).ThenByDescending(((ConstructedActionEvaluation Evaluation, TState State) item) => item.Evaluation.EnemyHeroDamage).ThenBy(((ConstructedActionEvaluation Evaluation, TState State) item) => ActionKey(item.Evaluation.Action), StringComparer.Ordinal)
							.Take(18))
						{
							path.Add(item3.Item1.Action);
							Search(item3.Item2, path, score + item3.Item1.Score, enemyDamage + item3.Item1.EnemyHeroDamage, selfDamage + item3.Item1.SelfDamage, manaSpent + item3.Item1.ManaSpent, depth + 1);
							path.RemoveAt(path.Count - 1);
						}
					}
				}
			}
		}
	}

	private static string BuildSummary(double score, IReadOnlyList<ConstructedAction> actions)
	{
		string value = ((actions.Count == 0) ? "等待" : string.Join(" -> ", actions.Select((ConstructedAction action) => (!action.Parameters.TryGetValue("plan.sourceName", out string value2)) ? action.SourceEntityId : value2)));
		return $"总分 {score:0.#}，{value}";
	}

	private static string CandidateKey(ConstructedPlanCandidate candidate)
	{
		return string.Join("|", candidate.Actions.Select(ActionKey));
	}

	private static string ActionKey(ConstructedAction action)
	{
		return $"{action.Type}:{action.SourceEntityId}:{action.TargetEntityId}";
	}
}
