using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace HsAuto.Core.Automation.Native;

internal sealed class BoxEntityOrder
{
	private readonly LinkedList<int> _items = new LinkedList<int>();

	private readonly Dictionary<int, LinkedListNode<int>> _nodes = new Dictionary<int, LinkedListNode<int>>();

	private readonly Dictionary<int, LinkedListNode<int>> _first = new Dictionary<int, LinkedListNode<int>>();

	private int _bucketCount = 8;

	public IEnumerable<int> Items => _items;

	public void Add(int id)
	{
		if (_nodes.ContainsKey(id))
		{
			return;
		}
		if (_nodes.Count >= 20000 || id < 0)
		{
			throw new InvalidDataException("Invalid entity order input.");
		}
		Insert(id);
		checked
		{
			if (_nodes.Count > _bucketCount)
			{
				_bucketCount *= 8;
				int[] array = _items.ToArray();
				_items.Clear();
				_nodes.Clear();
				_first.Clear();
				int[] array2 = array;
				foreach (int id2 in array2)
				{
					Insert(id2);
				}
			}
		}
	}

	private void Insert(int id)
	{
		long num = (long)(id % 127773) * 16807L - (long)(id / 127773) * 2836L;
		if (num < 0)
		{
			num += int.MaxValue;
		}
		int key = (int)num & (_bucketCount - 1);
		LinkedListNode<int> value = (_first.TryGetValue(key, out LinkedListNode<int> value2) ? _items.AddBefore(value2, id) : _items.AddLast(id));
		_first[key] = value;
		_nodes.Add(id, value);
	}

	public static int[] Enumerate(IEnumerable<int> insertionOrder)
	{
		BoxEntityOrder boxEntityOrder = new BoxEntityOrder();
		foreach (int item in insertionOrder)
		{
			boxEntityOrder.Add(item);
		}
		return boxEntityOrder.Items.ToArray();
	}
}
