using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace HsAuto.Core.Automation;

public sealed class ArenaTicketBudget
{
	private sealed record Reservation(long GoldBefore, int TicketsBefore, int Cost, DateTimeOffset SubmittedAt);

	private sealed record Ledger(string Generation, long Spent, Reservation? Pending = null);

	private readonly string _path;

	private readonly string _mutexName;

	private readonly long _limit;

	private Ledger _ledger;

	public long Spent => _ledger.Spent;

	public long Remaining => Math.Max(0L, _limit - Spent);

	public bool HasPendingPurchase => _ledger.Pending != null;

	public ArenaTicketBudget(string ownerIdentity, long limit, string? directory = null)
		: this(ownerIdentity, limit, directory, reset: false)
	{
	}

	private ArenaTicketBudget(string ownerIdentity, long limit, string? directory, bool reset)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(ownerIdentity, "ownerIdentity");
		if (limit < 0)
		{
			throw new ArgumentOutOfRangeException("limit");
		}
		_limit = limit;
		string text = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ownerIdentity)));
		_path = Path.Combine(directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HsAuto", "arena-ticket-budgets"), text + ".json");
		_mutexName = "Local\\HsAuto.ArenaTicketBudget." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(_path).ToUpperInvariant())));
		_ledger = Locked(() =>
		{
			if (!reset && File.Exists(_path))
			{
				return Read();
			}
			Ledger ledger = new Ledger(Guid.NewGuid().ToString("N"), 0L);
			Write(ledger);
			return ledger;
		});
	}

	public bool CanPurchase(int cost)
	{
		if (cost > 0 && !HasPendingPurchase)
		{
			return Remaining >= cost;
		}
		return false;
	}

	public void Reserve(ArenaNavigationState state, DateTimeOffset now)
	{
		_ledger = Locked(() =>
		{
			Ledger ledger = ReadCurrent();
			if (ledger.Pending != null || state.TicketGoldCost <= 0 || !state.GoldAvailable || state.Gold < state.TicketGoldCost || state.TicketsOwned < 0 || _limit - ledger.Spent < state.TicketGoldCost)
			{
				throw new ArenaNavigationException("购票累计额度不足或上次购买尚未确认，未发送购买请求。");
			}
			Ledger ledger2 = ledger with
			{
				Spent = checked(ledger.Spent + state.TicketGoldCost),
				Pending = new Reservation(state.Gold, state.TicketsOwned, state.TicketGoldCost, now)
			};
			Write(ledger2);
			return ledger2;
		});
	}

	public ArenaEntryOptionAction? Reconcile(ArenaNavigationState state, DateTimeOffset now)
	{
		Reservation pending = _ledger.Pending;
		if (pending == null)
		{
			return null;
		}
		if (state.GoldAvailable && state.TicketsOwned > pending.TicketsBefore && state.Gold <= pending.GoldBefore - pending.Cost)
		{
			_ledger = Locked(() =>
			{
				Ledger ledger = ReadCurrent();
				if (ledger.Pending != pending)
				{
					return ledger;
				}
				Ledger ledger2 = ledger with
				{
					Pending = null
				};
				Write(ledger2);
				return ledger2;
			});
			if (_ledger.Pending != null)
			{
				return ArenaEntryOptionAction.Wait;
			}
			return null;
		}
		return (now - pending.SubmittedAt >= TimeSpan.FromSeconds(45.0)) ? ArenaEntryOptionAction.PurchaseUnconfirmed : ArenaEntryOptionAction.Wait;
	}

	public void Reset()
	{
		_ledger = Locked(() =>
		{
			Ledger ledger = new Ledger(Guid.NewGuid().ToString("N"), 0L);
			Write(ledger);
			return ledger;
		});
	}

	public static void ResetForAccount(string ownerIdentity, string? directory = null)
	{
		new ArenaTicketBudget(ownerIdentity, 0L, directory, reset: true);
	}

	private Ledger ReadCurrent()
	{
		Ledger ledger = Read();
		if (ledger.Generation != _ledger.Generation)
		{
			throw new ArenaNavigationException("购票额度已重设，请重新启动本账号脚本。");
		}
		return ledger;
	}

	private Ledger Read()
	{
		try
		{
			Ledger ledger = JsonSerializer.Deserialize<Ledger>(File.ReadAllText(_path));
			if (ledger != null && !string.IsNullOrEmpty(ledger.Generation) && ledger.Spent >= 0)
			{
				Reservation pending = ledger.Pending;
				if (pending == null || (pending.Cost > 0 && pending.Cost <= ledger.Spent && pending.TicketsBefore >= 0))
				{
					return ledger;
				}
			}
			throw new JsonException();
		}
		catch (JsonException innerException)
		{
			throw new InvalidOperationException("购票累计记录损坏，已停止购买；请核对余额后手动重设额度。", innerException);
		}
	}

	private void Write(Ledger value)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(_path));
		string text = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
		try
		{
			using (FileStream fileStream = new FileStream(text, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
			{
				JsonSerializer.Serialize(fileStream, value);
				fileStream.Flush(flushToDisk: true);
			}
			File.Move(text, _path, overwrite: true);
		}
		finally
		{
			if (File.Exists(text))
			{
				File.Delete(text);
			}
		}
	}

	private T Locked<T>(Func<T> action)
	{
		using Mutex mutex = new Mutex(initiallyOwned: false, _mutexName);
		bool flag = false;
		try
		{
			try
			{
				flag = mutex.WaitOne(TimeSpan.FromSeconds(5.0));
			}
			catch (AbandonedMutexException)
			{
				flag = true;
			}
			if (!flag)
			{
				throw new IOException("购票记录正被其他客户端使用，请稍后重试。");
			}
			return action();
		}
		finally
		{
			if (flag)
			{
				mutex.ReleaseMutex();
			}
		}
	}
}
