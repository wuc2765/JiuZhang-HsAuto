using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Remote;

namespace HsAuto.App;

internal sealed class EmailLoginProxyTunnel : IDisposable
{
	private sealed class ProxyFailureException(string code) : IOException("Proxy connection failed")
	{
		public string Code { get; } = code;
	}

	private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);

	private readonly CancellationTokenSource _stop = new CancellationTokenSource();

	private readonly LoginProxyConnection _proxy;

	private readonly Task _accept;

	private int _connections;

	private int _loginConnections;

	public string Address { get; }

	public string LastFailureCode { get; private set; } = "";

	public int LoginConnections => Volatile.Read(in _loginConnections);

	public EmailLoginProxyTunnel(LoginProxyConnection proxy)
	{
		bool flag;
		switch (proxy.Type)
		{
		case "socks5":
		case "http":
		case "https":
		case "ss":
			flag = true;
			break;
		default:
			flag = false;
			break;
		}
		if (!flag)
		{
			throw new ArgumentException("Unsupported email login proxy type.");
		}
		_proxy = proxy;
		_listener.Start(16);
		Address = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port;
		_accept = AcceptAsync();
	}

	private async Task AcceptAsync()
	{
		try
		{
			while (!_stop.IsCancellationRequested)
			{
				TcpClient tcpClient = await _listener.AcceptTcpClientAsync(_stop.Token);
				if (Interlocked.Increment(ref _connections) > 32)
				{
					Interlocked.Decrement(ref _connections);
					tcpClient.Dispose();
				}
				else
				{
					ForwardAsync(tcpClient);
				}
			}
		}
		catch (Exception) when (_stop.IsCancellationRequested)
		{
		}
	}

	private async Task ForwardAsync(TcpClient browser)
	{
		using (browser)
		{
			using TcpClient upstream = new TcpClient();
			using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
			string stage = "browser-request";
			bool mainLoginHost = false;
			try
			{
				deadline.CancelAfter(TimeSpan.FromSeconds(25.0));
				CancellationToken ct = deadline.Token;
				NetworkStream local = browser.GetStream();
				string[] array = (await ReadHeaderAsync(local, ct)).Split('\r')[0].Split(' ');
				if (array.Length != 3 || array[0] != "CONNECT" || !Uri.TryCreate("https://" + array[1], UriKind.Absolute, out Uri destination) || destination.Port != 443 || destination.HostNameType == UriHostNameType.Unknown)
				{
					throw new IOException("Unsupported browser proxy request.");
				}
				stage = "proxy-connect";
				string dnsSafeHost = destination.DnsSafeHost;
				bool flag = ((dnsSafeHost == "account.battle.net" || dnsSafeHost == "identity.battle.net") ? true : false);
				mainLoginHost = flag;
				await upstream.ConnectAsync(_proxy.Host, _proxy.Port, ct);
				Stream remote = upstream.GetStream();
				if (_proxy.Type == "https")
				{
					SslStream tls = new SslStream(remote, leaveInnerStreamOpen: false);
					await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
					{
						TargetHost = _proxy.Host
					}, ct);
					remote = tls;
				}
				else if (_proxy.Type == "ss")
				{
					remote = new ShadowsocksAeadStream(remote, _proxy.Username, _proxy.Password);
				}
				await using (remote)
				{
					stage = "proxy-handshake";
					if (remote is ShadowsocksAeadStream shadowsocksAeadStream)
					{
						await shadowsocksAeadStream.ConnectAsync(destination.DnsSafeHost, destination.Port, ct);
					}
					else if (!(_proxy.Type == "socks5"))
					{
						await ConnectHttpAsync(remote, destination.DnsSafeHost, destination.Port, ct);
					}
					else
					{
						await ConnectSocksAsync(remote, destination.DnsSafeHost, destination.Port, ct);
					}
					if (mainLoginHost && _proxy.Type != "ss")
					{
						LastFailureCode = "";
						Interlocked.Increment(ref _loginConnections);
					}
					await local.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n"), ct);
					stage = "proxy-stream";
					deadline.CancelAfter(Timeout.InfiniteTimeSpan);
					Task sending = local.CopyToAsync(remote, ct);
					Task receiving = ((_proxy.Type == "ss") ? CopyShadowsocksResponseAsync(remote, local, mainLoginHost, ct) : remote.CopyToAsync(local, ct));
					Task completed = await Task.WhenAny(sending, receiving);
					deadline.Cancel();
					try
					{
						await Task.WhenAll(sending, receiving);
					}
					catch (Exception)
					{
						if (_proxy.Type == "ss" && completed.IsFaulted)
						{
							await completed;
						}
					}
				}
			}
			catch (Exception ex2)
			{
				if (!_stop.IsCancellationRequested & mainLoginHost)
				{
					EmailLoginProxyTunnel emailLoginProxyTunnel = this;
					string lastFailureCode;
					if (ex2 is ProxyFailureException ex3)
					{
						lastFailureCode = ex3.Code;
					}
					else if (ex2 is CryptographicException)
					{
						lastFailureCode = "proxy-authentication-failed";
					}
					else if (stage == "proxy-connect")
					{
						lastFailureCode = "proxy-connect-failed";
					}
					else
					{
						lastFailureCode = ((stage == "proxy-handshake" || (_proxy.Type == "ss" && ex2 is EndOfStreamException)) ? "proxy-upstream-failed" : "");
					}
					emailLoginProxyTunnel.LastFailureCode = lastFailureCode;
				}
				try
				{
					await browser.GetStream().WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\n\r\n"), _stop.Token);
				}
				catch
				{
				}
			}
			finally
			{
				Interlocked.Decrement(ref _connections);
			}
		}
	}

	private async Task CopyShadowsocksResponseAsync(Stream remote, Stream local, bool loginHost, CancellationToken ct)
	{
		byte[] buffer = new byte[16384];
		bool confirmed = false;
		int length;
		while ((length = await remote.ReadAsync(buffer, ct)) > 0)
		{
			if (!confirmed & loginHost)
			{
				LastFailureCode = "";
				Interlocked.Increment(ref _loginConnections);
			}
			confirmed = true;
			await local.WriteAsync(buffer.AsMemory(0, length), ct);
		}
	}

	private async Task ConnectSocksAsync(Stream stream, string host, int port, CancellationToken ct)
	{
		bool flag = !string.IsNullOrEmpty(_proxy.Username);
		await stream.WriteAsync((!flag) ? new byte[3] { 5, 1, 0 } : new byte[4] { 5, 2, 0, 2 }, ct);
		byte[] greeting = new byte[2];
		await stream.ReadExactlyAsync(greeting, ct);
		if (greeting[0] != 5)
		{
			throw new IOException("Invalid SOCKS reply.");
		}
		int num;
		if (greeting[1] == 2)
		{
			byte[] bytes = Encoding.UTF8.GetBytes(_proxy.Username);
			byte[] bytes2 = Encoding.UTF8.GetBytes(_proxy.Password);
			num = bytes.Length;
			bool flag2 = ((num < 1 || num > 255) ? true : false);
			if (flag2 || bytes2.Length > 255)
			{
				throw new IOException("Invalid proxy authentication.");
			}
			await stream.WriteAsync(new byte[2]
			{
				1,
				(byte)bytes.Length
			}.Concat(bytes).Append((byte)bytes2.Length).Concat(bytes2)
				.ToArray(), ct);
			await stream.ReadExactlyAsync(greeting, ct);
			if (greeting[0] != 1 || greeting[1] != 0)
			{
				throw new ProxyFailureException("proxy-authentication-failed");
			}
		}
		else if (greeting[1] != 0)
		{
			throw new ProxyFailureException("proxy-authentication-failed");
		}
		byte[] bytes3 = Encoding.ASCII.GetBytes(host);
		num = bytes3.Length;
		if ((num < 1 || num > 255) ? true : false)
		{
			throw new IOException("Invalid destination.");
		}
		await stream.WriteAsync(new byte[5]
		{
			5,
			1,
			0,
			3,
			(byte)bytes3.Length
		}.Concat(bytes3).Concat(new byte[2]
		{
			(byte)(port >> 8),
			(byte)port
		}).ToArray(), ct);
		byte[] reply = new byte[4];
		await stream.ReadExactlyAsync(reply, ct);
		if (reply[0] != 5 || reply[1] != 0)
		{
			throw new IOException("Proxy connection failed.");
		}
		int num2;
		if (reply[3] == 1)
		{
			num2 = 4;
		}
		else if (reply[3] == 4)
		{
			num2 = 16;
		}
		else
		{
			if (reply[3] != 3)
			{
				throw new IOException("Invalid SOCKS address.");
			}
			await stream.ReadExactlyAsync(greeting.AsMemory(0, 1), ct);
			num2 = greeting[0];
		}
		await stream.ReadExactlyAsync(new byte[num2 + 2], ct);
	}

	private async Task ConnectHttpAsync(Stream stream, string host, int port, CancellationToken ct)
	{
		string value = (string.IsNullOrEmpty(_proxy.Username) ? "" : ("Proxy-Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(_proxy.Username + ":" + _proxy.Password)) + "\r\n"));
		await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {host}:{port} HTTP/1.1\r\nHost: {host}:{port}\r\n{value}\r\n"), ct);
		string[] array = (await ReadHeaderAsync(stream, ct)).Split('\r')[0].Split(' ');
		if (array.Length > 1 && array[1] == "407")
		{
			throw new ProxyFailureException("proxy-authentication-failed");
		}
		if (array.Length < 2 || array[1] != "200")
		{
			throw new ProxyFailureException("proxy-upstream-failed");
		}
	}

	private static async Task<string> ReadHeaderAsync(Stream stream, CancellationToken ct)
	{
		using MemoryStream bytes = new MemoryStream();
		byte[] one = new byte[1];
		int tail = 0;
		while (bytes.Length < 16384)
		{
			await stream.ReadExactlyAsync(one, ct);
			bytes.WriteByte(one[0]);
			tail = (tail << 8) | one[0];
			if (tail == 218762506)
			{
				return Encoding.ASCII.GetString(bytes.ToArray());
			}
		}
		throw new IOException("Proxy header exceeds limit.");
	}

	public void Dispose()
	{
		_stop.Cancel();
		_listener.Stop();
	}
}
