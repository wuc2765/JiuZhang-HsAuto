using System;
using System.Threading;

namespace HsAuto.Core.Automation;

public sealed class PostGameScreenMonitor : IDisposable
{
	private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30.0);

	private readonly HearthstoneClientNavigator _navigator;

	private readonly CancellationTokenSource _cancellation;

	private readonly Func<bool>? _canNavigate;

	private readonly Thread _thread;

	public event Action<string>? Log;

	public PostGameScreenMonitor(HearthstoneClientNavigator navigator, CancellationToken cancellationToken, Func<bool>? canNavigate = null)
	{
		_navigator = navigator;
		_cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		_canNavigate = canNavigate;
		_thread = new Thread(Run)
		{
			IsBackground = true,
			Name = "HsAuto.PostGameScreenMonitor"
		};
	}

	public void Start()
	{
		_thread.Start();
	}

	public void Dispose()
	{
		_cancellation.Cancel();
		if (_thread.IsAlive && Thread.CurrentThread != _thread)
		{
			_thread.Join(TimeSpan.FromSeconds(3.0));
		}
		_cancellation.Dispose();
	}

	private void Run()
	{
		CancellationToken token = _cancellation.Token;
		while (!token.IsCancellationRequested)
		{
			try
			{
				Func<bool>? canNavigate = _canNavigate;
				if (canNavigate != null && !canNavigate())
				{
					if (token.WaitHandle.WaitOne(Interval))
					{
						break;
					}
					continue;
				}
				if (_navigator.TryContinueEndGameOrStartNextMatchAsync(token).GetAwaiter().GetResult())
				{
					Log?.Invoke("后台结算监视器已完成一次自动处理。");
				}
				goto IL_009a;
			}
			catch (OperationCanceledException)
			{
				break;
			}
			catch (Exception ex2)
			{
				Log?.Invoke("后台页面巡检失败：" + ex2.Message);
				goto IL_009a;
			}
			IL_009a:
			if (token.WaitHandle.WaitOne(Interval))
			{
				break;
			}
		}
	}
}
