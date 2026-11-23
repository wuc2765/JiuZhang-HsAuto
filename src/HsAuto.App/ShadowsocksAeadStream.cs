using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Remote;

namespace HsAuto.App;

internal sealed class ShadowsocksAeadStream : Stream
{
	private sealed class AeadCipher : IDisposable
	{
		private readonly AesGcm? _aes;

		private readonly ChaCha20Poly1305? _chacha;

		public AeadCipher(string method, byte[] key)
		{
			if (method == "chacha20-ietf-poly1305")
			{
				_chacha = new ChaCha20Poly1305(key);
			}
			else
			{
				_aes = new AesGcm(key, 16);
			}
		}

		public void Encrypt(byte[] nonce, ReadOnlySpan<byte> input, Span<byte> output)
		{
			if (_aes != null)
			{
				AesGcm? aes = _aes;
				ReadOnlySpan<byte> nonce2 = nonce;
				ReadOnlySpan<byte> plaintext = input;
				Span<byte> ciphertext = output.Slice(0, input.Length);
				int length = input.Length;
				aes.Encrypt(nonce2, plaintext, ciphertext, output.Slice(length, output.Length - length));
			}
			else
			{
				ChaCha20Poly1305? chacha = _chacha;
				ReadOnlySpan<byte> nonce3 = nonce;
				ReadOnlySpan<byte> plaintext2 = input;
				Span<byte> ciphertext2 = output.Slice(0, input.Length);
				int length = input.Length;
				chacha.Encrypt(nonce3, plaintext2, ciphertext2, output.Slice(length, output.Length - length));
			}
		}

		public void Decrypt(byte[] nonce, ReadOnlySpan<byte> input, Span<byte> output)
		{
			if (_aes != null)
			{
				AesGcm? aes = _aes;
				ReadOnlySpan<byte> nonce2 = nonce;
				ReadOnlySpan<byte> ciphertext = input.Slice(0, input.Length - 16);
				int length = input.Length;
				int num = length - 16;
				aes.Decrypt(nonce2, ciphertext, input.Slice(num, length - num), output);
			}
			else
			{
				ChaCha20Poly1305? chacha = _chacha;
				ReadOnlySpan<byte> nonce3 = nonce;
				ReadOnlySpan<byte> ciphertext2 = input.Slice(0, input.Length - 16);
				int num = input.Length;
				int length = num - 16;
				chacha.Decrypt(nonce3, ciphertext2, input.Slice(length, num - length), output);
			}
		}

		public void Dispose()
		{
			_aes?.Dispose();
			_chacha?.Dispose();
		}
	}

	private const int MaximumPayload = 16383;

	private const int TagSize = 16;

	private readonly Stream _transport;

	private readonly string _method;

	private readonly byte[] _masterKey;

	private readonly byte[] _sendSalt;

	private readonly byte[] _sendNonce = new byte[12];

	private readonly byte[] _receiveNonce = new byte[12];

	private readonly byte[] _sendBuffer = new byte[16417];

	private readonly byte[] _receiveBuffer = new byte[16399];

	private readonly byte[] _plaintext = new byte[16383];

	private AeadCipher? _sender;

	private AeadCipher? _receiver;

	private int _offset;

	private int _available;

	private bool _disposed;

	private static readonly Queue<string> RecentSalts = new Queue<string>();

	private static readonly HashSet<string> ReceivedSalts = new HashSet<string>(StringComparer.Ordinal);

	public static string[] SupportedCiphers
	{
		get
		{
			if (ChaCha20Poly1305.IsSupported)
			{
				return new string[4] { "aes-128-gcm", "aes-192-gcm", "aes-256-gcm", "chacha20-ietf-poly1305" };
			}
			return new string[3] { "aes-128-gcm", "aes-192-gcm", "aes-256-gcm" };
		}
	}

	public override bool CanRead => !_disposed;

	public override bool CanWrite => !_disposed;

	public override bool CanSeek => false;

	public override long Length
	{
		get
		{
			throw new NotSupportedException();
		}
	}

	public override long Position
	{
		get
		{
			throw new NotSupportedException();
		}
		set
		{
			throw new NotSupportedException();
		}
	}

	public ShadowsocksAeadStream(Stream transport, string method, string password)
	{
		int num = LoginProxyProtocol.ShadowsocksKeySize(method);
		if (num == 0 || string.IsNullOrEmpty(password) || !Enumerable.Contains(SupportedCiphers, method))
		{
			throw new ArgumentException("Unsupported Shadowsocks configuration.");
		}
		_transport = transport;
		_method = method;
		_masterKey = DeriveMasterKey(password, num);
		_sendSalt = RandomNumberGenerator.GetBytes(num);
	}

	public async Task ConnectAsync(string host, int port, CancellationToken ct)
	{
		byte[] bytes = Encoding.ASCII.GetBytes(host);
		int num = bytes.Length;
		bool flag = ((num < 1 || num > 255) ? true : false);
		bool flag2 = flag;
		if (!flag2)
		{
			bool flag3 = ((port < 1 || port > 65535) ? true : false);
			flag2 = flag3;
		}
		if (flag2)
		{
			throw new IOException("Invalid destination.");
		}
		byte[] array = new byte[bytes.Length + 4];
		array[0] = 3;
		array[1] = (byte)bytes.Length;
		bytes.CopyTo(array, 2);
		BinaryPrimitives.WriteUInt16BigEndian(array.AsSpan(array.Length - 2), (ushort)port);
		await WriteAsync(array, ct);
	}

	public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default(CancellationToken))
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (!buffer.IsEmpty)
		{
			if (_sender == null)
			{
				_sender = CreateCipher(_sendSalt);
				await _transport.WriteAsync(_sendSalt, cancellationToken);
			}
			while (!buffer.IsEmpty)
			{
				int count = Math.Min(buffer.Length, 16383);
				byte[] array = new byte[2]
				{
					(byte)(count >> 8),
					(byte)count
				};
				_sender.Encrypt(_sendNonce, array, _sendBuffer.AsSpan(0, 18));
				Increment(_sendNonce);
				_sender.Encrypt(_sendNonce, buffer.Span.Slice(0, count), _sendBuffer.AsSpan(18, count + 16));
				Increment(_sendNonce);
				await _transport.WriteAsync(_sendBuffer.AsMemory(0, count + 2 + 32), cancellationToken);
				int num = count;
				buffer = buffer.Slice(num, buffer.Length - num);
			}
		}
	}

	public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default(CancellationToken))
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		if (buffer.IsEmpty)
		{
			return 0;
		}
		while (_available == 0)
		{
			byte[] salt = null;
			if (_receiver == null)
			{
				salt = new byte[_masterKey.Length];
				if (await _transport.ReadAsync(salt.AsMemory(0, 1), cancellationToken) == 0)
				{
					throw new EndOfStreamException("Shadowsocks upstream closed before its response.");
				}
				await _transport.ReadExactlyAsync(salt.AsMemory(1), cancellationToken);
				if (CryptographicOperations.FixedTimeEquals(salt, _sendSalt))
				{
					throw new CryptographicException("Reflected Shadowsocks stream.");
				}
				_receiver = CreateCipher(salt);
			}
			if (await _transport.ReadAsync(_receiveBuffer.AsMemory(0, 1), cancellationToken) == 0)
			{
				if (salt != null)
				{
					throw new EndOfStreamException("Incomplete Shadowsocks stream.");
				}
				return 0;
			}
			await _transport.ReadExactlyAsync(_receiveBuffer.AsMemory(1, 17), cancellationToken);
			_receiver.Decrypt(_receiveNonce, _receiveBuffer.AsSpan(0, 18), _plaintext.AsSpan(0, 2));
			Increment(_receiveNonce);
			if (salt != null)
			{
				RememberSalt(salt);
			}
			ushort count = BinaryPrimitives.ReadUInt16BigEndian(_plaintext.AsSpan(0, 2));
			if (count > 16383)
			{
				throw new IOException("Invalid Shadowsocks frame length.");
			}
			await _transport.ReadExactlyAsync(_receiveBuffer.AsMemory(0, count + 16), cancellationToken);
			_receiver.Decrypt(_receiveNonce, _receiveBuffer.AsSpan(0, count + 16), _plaintext.AsSpan(0, count));
			Increment(_receiveNonce);
			_offset = 0;
			_available = count;
		}
		int num = Math.Min(buffer.Length, _available);
		_plaintext.AsMemory(_offset, num).CopyTo(buffer);
		_offset += num;
		_available -= num;
		return num;
	}

	private AeadCipher CreateCipher(byte[] salt)
	{
		byte[] array = HKDF.DeriveKey(HashAlgorithmName.SHA1, _masterKey, _masterKey.Length, salt, "ss-subkey"u8.ToArray());
		try
		{
			return new AeadCipher(_method, array);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(array);
		}
	}

	private void RememberSalt(byte[] salt)
	{
		byte[] array = new byte[_masterKey.Length + salt.Length];
		_masterKey.CopyTo(array, 0);
		salt.CopyTo(array, _masterKey.Length);
		string item = Convert.ToHexString(SHA256.HashData(array));
		CryptographicOperations.ZeroMemory(array);
		lock (RecentSalts)
		{
			if (!ReceivedSalts.Add(item))
			{
				throw new CryptographicException("Replayed Shadowsocks stream.");
			}
			RecentSalts.Enqueue(item);
			if (RecentSalts.Count > 4096)
			{
				ReceivedSalts.Remove(RecentSalts.Dequeue());
			}
		}
	}

	private static byte[] DeriveMasterKey(string password, int size)
	{
		byte[] bytes = Encoding.UTF8.GetBytes(password);
		byte[] array = new byte[size];
		byte[] array2 = Array.Empty<byte>();
		try
		{
			int num;
			for (int i = 0; i < size; i += num)
			{
				byte[] array3 = new byte[array2.Length + bytes.Length];
				array2.CopyTo(array3, 0);
				bytes.CopyTo(array3, array2.Length);
				CryptographicOperations.ZeroMemory(array2);
				array2 = MD5.HashData(array3);
				CryptographicOperations.ZeroMemory(array3);
				num = Math.Min(array2.Length, size - i);
				array2.AsSpan(0, num).CopyTo(array.AsSpan(i));
			}
			return array;
		}
		finally
		{
			CryptographicOperations.ZeroMemory(bytes);
			CryptographicOperations.ZeroMemory(array2);
		}
	}

	private static void Increment(byte[] nonce)
	{
		for (int i = 0; i < nonce.Length; i++)
		{
			if (++nonce[i] != 0)
			{
				return;
			}
		}
		throw new CryptographicException("Shadowsocks nonce exhausted.");
	}

	protected override void Dispose(bool disposing)
	{
		if (!_disposed & disposing)
		{
			_disposed = true;
			_sender?.Dispose();
			_receiver?.Dispose();
			_transport.Dispose();
			CryptographicOperations.ZeroMemory(_masterKey);
			CryptographicOperations.ZeroMemory(_plaintext);
		}
		base.Dispose(disposing);
	}

	public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
	{
		return ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
	}

	public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
	{
		return WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
	}

	public override void Flush()
	{
		_transport.Flush();
	}

	public override Task FlushAsync(CancellationToken ct)
	{
		return _transport.FlushAsync(ct);
	}

	public override int Read(byte[] buffer, int offset, int count)
	{
		throw new NotSupportedException();
	}

	public override void Write(byte[] buffer, int offset, int count)
	{
		throw new NotSupportedException();
	}

	public override long Seek(long offset, SeekOrigin origin)
	{
		throw new NotSupportedException();
	}

	public override void SetLength(long value)
	{
		throw new NotSupportedException();
	}
}
