using System;
using System.Linq;

namespace HsAuto.Core.Automation.Native;

internal sealed class Ai3ExactRequestCache<T> where T : class
{
	private readonly object _gate = new object();

	private byte[]? _json;

	private string _tasks = "";

	private T? _response;

	private long _generation;

	public T? Begin(byte[] json, string tasks, out long generation)
	{
		lock (_gate)
		{
			if (json.Length > 8388608)
			{
				Clear();
				generation = -1L;
				return null;
			}
			if (_json == null || tasks != _tasks || !json.AsSpan().SequenceEqual(_json))
			{
				_generation++;
				_json = json.ToArray();
				_tasks = tasks;
				_response = null;
			}
			generation = _generation;
			return _response;
		}
	}

	public void Store(long generation, T response)
	{
		lock (_gate)
		{
			if (generation >= 0 && generation == _generation)
			{
				_response = response;
			}
		}
	}

	public void Clear()
	{
		lock (_gate)
		{
			_generation++;
			_json = null;
			_tasks = "";
			_response = null;
		}
	}
}
