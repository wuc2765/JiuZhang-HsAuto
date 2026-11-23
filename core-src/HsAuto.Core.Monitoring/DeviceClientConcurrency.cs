using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace HsAuto.Core.Monitoring;

public sealed class DeviceClientConcurrency
{
	public sealed record Slot(string Owner, string AccountId, int OwnerPid, long OwnerStarted, int GamePid, long GameStarted);

	public sealed class Journal
	{
		public int ServerLimit { get; set; }

		public long PolicyIssuedAt { get; set; }

		public List<Slot> Slots { get; set; } = new List<Slot>();
	}

	private readonly string _path;

	private readonly string _mutexName;

	private readonly Func<int, long, bool> _isAlive;

	public DeviceClientConcurrency(string directory, int licenseId, Func<int, long, bool>? isAlive = null)
	{
		if (licenseId <= 0)
		{
			throw new ArgumentOutOfRangeException("licenseId");
		}
		_path = Path.Combine(Path.GetFullPath(directory), licenseId + ".json");
		_mutexName = "Global\\HsAuto.Concurrency." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_path.ToUpperInvariant())));
		_isAlive = isAlive ?? new Func<int, long, bool>(IsProcessAlive);
	}

	public ClientConcurrencyAdmission TryAcquire(string owner, string accountId, int ownerPid, long ownerStarted, int serverLimit, long issuedAt, int localLimit, int existingPid = 0, long existingStarted = 0L)
	{
		bool flag = ((serverLimit < 1 || serverLimit > 500) ? true : false);
		if (flag || localLimit < 1)
		{
			throw new ArgumentOutOfRangeException("serverLimit");
		}
		return Change((Journal state) =>
		{
			if (issuedAt > state.PolicyIssuedAt || state.ServerLimit == 0)
			{
				state.PolicyIssuedAt = issuedAt;
				state.ServerLimit = serverLimit;
			}
			else if (issuedAt == state.PolicyIssuedAt)
			{
				state.ServerLimit = Math.Min(state.ServerLimit, serverLimit);
			}
			int num = Math.Min(serverLimit, state.ServerLimit);
			Slot? slot = state.Slots.Find((Slot s) => s.Owner == owner && s.AccountId == accountId);
			int num2 = Enumerable.Count(state.Slots, (Slot s) => s.Owner == owner);
			if (slot != null)
			{
				return new ClientConcurrencyAdmission(Allowed: true, state.Slots.Count, num2, num);
			}
			bool flag2 = existingPid > 0 && _isAlive(existingPid, existingStarted);
			int num3 = (flag2 ? state.Slots.FindIndex((Slot s) => s.GamePid == existingPid && s.GameStarted == existingStarted) : (-1));
			if (num3 >= 0)
			{
				Slot slot2 = state.Slots[num3];
				if (_isAlive(slot2.OwnerPid, slot2.OwnerStarted))
				{
					return new ClientConcurrencyAdmission(Allowed: false, state.Slots.Count, num2, num);
				}
				state.Slots[num3] = new Slot(owner, accountId, ownerPid, ownerStarted, existingPid, existingStarted);
				return new ClientConcurrencyAdmission(Allowed: true, state.Slots.Count, num2 + 1, num);
			}
			if (!flag2 && (state.Slots.Count >= num || num2 >= Math.Min(localLimit, num)))
			{
				return new ClientConcurrencyAdmission(Allowed: false, state.Slots.Count, num2, num);
			}
			state.Slots.Add(new Slot(owner, accountId, ownerPid, ownerStarted, existingPid, existingStarted));
			return new ClientConcurrencyAdmission(Allowed: true, state.Slots.Count, num2 + 1, num);
		});
	}

	public void BindProcess(string owner, string accountId, int pid, long started)
	{
		Change((Journal state) =>
		{
			int num = state.Slots.FindIndex((Slot s) => s.Owner == owner && s.AccountId == accountId);
			if (num < 0)
			{
				throw new InvalidOperationException("客户端启动缺少并发名额。");
			}
			state.Slots[num] = state.Slots[num] with
			{
				GamePid = pid,
				GameStarted = started
			};
			return true;
		});
	}

	public void ReleaseIfIdle(string owner, string accountId)
	{
		Change((Journal state) =>
		{
			state.Slots.RemoveAll((Slot s) => s.Owner == owner && s.AccountId == accountId && !GameAlive(s));
			return true;
		});
	}

	private bool GameAlive(Slot slot)
	{
		if (slot.GamePid > 0)
		{
			return _isAlive(slot.GamePid, slot.GameStarted);
		}
		return false;
	}

	private T Change<T>(Func<Journal, T> action)
	{
		using Mutex mutex = new Mutex(initiallyOwned: false, _mutexName);
		bool flag = false;
		try
		{
			try
			{
				flag = mutex.WaitOne(TimeSpan.FromSeconds(2.0));
			}
			catch (AbandonedMutexException)
			{
				flag = true;
			}
			if (!flag)
			{
				throw new IOException("并发名额正在由其他控制台更新，请稍后重试。");
			}
			Directory.CreateDirectory(Path.GetDirectoryName(_path));
			Journal journal = (File.Exists(_path) ? (JsonSerializer.Deserialize<Journal>(File.ReadAllText(_path)) ?? throw new InvalidDataException("并发记录损坏。")) : new Journal());
			if (journal.Slots == null || journal.Slots.Count > 5000)
			{
				throw new InvalidDataException("并发记录无效。");
			}
			journal.Slots.RemoveAll((Slot s) => (s.GamePid <= 0) ? (!_isAlive(s.OwnerPid, s.OwnerStarted)) : (!GameAlive(s)));
			T result = action(journal);
			string text = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
			try
			{
				File.WriteAllText(text, JsonSerializer.Serialize(journal));
				File.Move(text, _path, overwrite: true);
			}
			finally
			{
				if (File.Exists(text))
				{
					File.Delete(text);
				}
			}
			return result;
		}
		finally
		{
			if (flag)
			{
				mutex.ReleaseMutex();
			}
		}
	}

	public static bool IsProcessAlive(int pid, long started)
	{
		try
		{
			using Process process = Process.GetProcessById(pid);
			return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == started;
		}
		catch (ArgumentException)
		{
			return false;
		}
		catch (InvalidOperationException)
		{
			return false;
		}
		catch (Win32Exception)
		{
			return true;
		}
	}
}
