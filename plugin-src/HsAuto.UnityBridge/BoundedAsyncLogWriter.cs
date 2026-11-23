using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;

namespace HsAuto.UnityBridge;

internal sealed class BoundedAsyncLogWriter : IDisposable
{
	private const int DefaultCapacity = 512;

	private const long DefaultMaximumBytes = 4194304L;

	private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(2.0);

	private readonly ConcurrentQueue<string> _queue = new ConcurrentQueue<string>();

	private readonly AutoResetEvent _signal = new AutoResetEvent(initialState: false);

	private readonly Thread _writerThread;

	private readonly string _path;

	private readonly int _capacity;

	private readonly long _maximumBytes;

	private int _queuedCount;

	private int _droppedCount;

	private int _disposed;

	private int _accepting = 1;

	public string Path => _path;

	public BoundedAsyncLogWriter(string path, int capacity = 512, long maximumBytes = 4194304L)
	{
		if (string.IsNullOrWhiteSpace(path))
		{
			throw new ArgumentException("A diagnostic log path is required.", "path");
		}
		_path = path;
		_capacity = Math.Max(8, capacity);
		_maximumBytes = Math.Max(65536L, maximumBytes);
		_writerThread = new Thread(WriterLoop)
		{
			IsBackground = true,
			Name = "HsAuto.UnityBridge.DiagnosticLog",
			Priority = ThreadPriority.BelowNormal
		};
		_writerThread.Start();
	}

	public bool TryEnqueue(string line)
	{
		if (string.IsNullOrEmpty(line) || Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _accepting) == 0)
		{
			return false;
		}
		if (line.Length > 16384)
		{
			line = line.Substring(0, 16384) + " [truncated]";
		}
		if (Interlocked.Increment(ref _queuedCount) > _capacity)
		{
			Interlocked.Decrement(ref _queuedCount);
			Interlocked.Increment(ref _droppedCount);
			return false;
		}
		_queue.Enqueue(line);
		try
		{
			_signal.Set();
		}
		catch (ObjectDisposedException)
		{
			return false;
		}
		return true;
	}

	public void Dispose()
	{
		if (Interlocked.Exchange(ref _disposed, 1) == 0)
		{
			Interlocked.Exchange(ref _accepting, 0);
			_signal.Set();
			if (_writerThread.Join(TimeSpan.FromSeconds(3.0)))
			{
				_signal.Dispose();
			}
		}
	}

	private void WriterLoop()
	{
		try
		{
			string directoryName = System.IO.Path.GetDirectoryName(_path);
			if (!string.IsNullOrWhiteSpace(directoryName))
			{
				Directory.CreateDirectory(directoryName);
			}
			using FileStream stream = new FileStream(_path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 16384, FileOptions.SequentialScan);
			using StreamWriter streamWriter = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 16384);
			long writtenBytes = 0L;
			while (Volatile.Read(ref _disposed) == 0)
			{
				_signal.WaitOne(FlushInterval);
				Drain(streamWriter, ref writtenBytes);
				streamWriter.Flush();
			}
			Drain(streamWriter, ref writtenBytes);
			streamWriter.Flush();
		}
		catch
		{
		}
		finally
		{
			Interlocked.Exchange(ref _accepting, 0);
			string result;
			while (_queue.TryDequeue(out result))
			{
				Interlocked.Decrement(ref _queuedCount);
			}
		}
	}

	private void Drain(StreamWriter writer, ref long writtenBytes)
	{
		int num = Interlocked.Exchange(ref _droppedCount, 0);
		if (num > 0)
		{
			WriteLine(writer, ref writtenBytes, $"[HsAuto] Dropped {num} diagnostic log entries because the bounded queue was full.");
		}
		string result;
		while (_queue.TryDequeue(out result))
		{
			Interlocked.Decrement(ref _queuedCount);
			if (!WriteLine(writer, ref writtenBytes, result))
			{
				Interlocked.Exchange(ref _accepting, 0);
				string result2;
				while (_queue.TryDequeue(out result2))
				{
					Interlocked.Decrement(ref _queuedCount);
				}
				break;
			}
		}
	}

	private bool WriteLine(StreamWriter writer, ref long writtenBytes, string line)
	{
		int num = Encoding.UTF8.GetByteCount(line) + Environment.NewLine.Length;
		if (writtenBytes + num > _maximumBytes)
		{
			if (writtenBytes + Encoding.UTF8.GetByteCount("[HsAuto] Diagnostic log size limit reached; later entries were discarded.") + Environment.NewLine.Length <= _maximumBytes)
			{
				writer.WriteLine("[HsAuto] Diagnostic log size limit reached; later entries were discarded.");
			}
			return false;
		}
		writer.WriteLine(line);
		writtenBytes += num;
		return true;
	}
}
