using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Automation;

internal sealed class ArenaDraftScoreCache(int capacity = 4096) : IDisposable
{
	private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

	private readonly Dictionary<(bool Underground, bool Hero, string Id), int> _scores = new Dictionary<(bool, bool, string), int>();

	private readonly Queue<(bool Underground, bool Hero, string Id)> _order = new Queue<(bool, bool, string)>();

	public async Task<IReadOnlyDictionary<string, int>> ReadAsync(IReadOnlyCollection<string> ids, bool underground, bool hero, Func<IReadOnlyCollection<string>, CancellationToken, Task<IReadOnlyDictionary<string, int>>> fetch, CancellationToken token)
	{
		await _gate.WaitAsync(token).ConfigureAwait(continueOnCapturedContext: false);
		try
		{
			string[] candidates = ids.Distinct(StringComparer.Ordinal).ToArray();
			string[] missing = candidates.Where((string id) => !_scores.ContainsKey((underground, hero, id))).ToArray();
			IReadOnlyDictionary<string, int> readOnlyDictionary = ((missing.Length != 0) ? (await fetch(missing, token).ConfigureAwait(continueOnCapturedContext: false)) : null);
			IReadOnlyDictionary<string, int> readOnlyDictionary2 = readOnlyDictionary;
			Dictionary<string, int> dictionary = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			string[] array = candidates;
			foreach (string text in array)
			{
				(bool, bool, string) key = (underground, hero, text);
				int value2;
				if (_scores.TryGetValue(key, out var value))
				{
					dictionary[text] = value;
				}
				else if (readOnlyDictionary2 != null && readOnlyDictionary2.TryGetValue(text, out value2))
				{
					dictionary[text] = value2;
				}
			}
			array = missing;
			foreach (string text2 in array)
			{
				if (capacity > 0 && dictionary.TryGetValue(text2, out var value3))
				{
					while (_scores.Count >= capacity)
					{
						_scores.Remove(_order.Dequeue());
					}
					(bool, bool, string) tuple = (underground, hero, text2);
					_scores.Add(tuple, value3);
					_order.Enqueue(tuple);
				}
			}
			return dictionary;
		}
		finally
		{
			_gate.Release();
		}
	}

	public void Dispose()
	{
		_gate.Dispose();
	}
}
