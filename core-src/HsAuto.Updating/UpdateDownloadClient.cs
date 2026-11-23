using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Updating;

public sealed class UpdateDownloadClient(HttpClient httpClient)
{
	public async Task DownloadAsync(string source, string destination, string sha256, long expectedSize, Action<long, long> progress, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		if (sha256.Length != 64 || !sha256.All(Uri.IsHexDigit))
		{
			throw new InvalidDataException("更新文件缺少有效 SHA256。");
		}
		Directory.CreateDirectory(Path.GetDirectoryName(destination));
		if (await IsValidAsync(destination, sha256, expectedSize, cancellationToken))
		{
			progress(new FileInfo(destination).Length, expectedSize);
			return;
		}
		File.Delete(destination);
		string partial = destination + ".partial";
		if (await IsValidAsync(partial, sha256, expectedSize, cancellationToken))
		{
			File.Move(partial, destination, overwrite: true);
			progress(new FileInfo(destination).Length, expectedSize);
			return;
		}
		long offset = (File.Exists(partial) ? new FileInfo(partial).Length : 0);
		if (expectedSize <= 0 || offset >= expectedSize)
		{
			File.Delete(partial);
			offset = 0L;
		}
		if (File.Exists(source) || (Uri.TryCreate(source, UriKind.Absolute, out Uri result) && result.IsFile))
		{
			string path = (File.Exists(source) ? source : new Uri(source).LocalPath);
			await using FileStream input = File.OpenRead(path);
			await CopyAsync(input, partial, 0L, expectedSize, progress, cancellationToken);
		}
		else
		{
			bool flag = !Uri.TryCreate(source, UriKind.Absolute, out Uri result2);
			if (!flag)
			{
				string scheme = result2.Scheme;
				bool flag2 = ((scheme == "http" || scheme == "https") ? true : false);
				flag = !flag2;
			}
			if (flag)
			{
				throw new InvalidDataException("不支持的更新下载地址。");
			}
			using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, result2);
			if (offset > 0)
			{
				request.Headers.Range = new RangeHeaderValue(offset, null);
			}
			using HttpResponseMessage response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
			if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
			{
				File.Delete(partial);
			}
			UpdateRetryPolicy.EnsureSuccess(response);
			if (response.StatusCode == HttpStatusCode.PartialContent)
			{
				ContentRangeHeaderValue contentRange = response.Content.Headers.ContentRange;
				if (contentRange?.Unit != "bytes" || contentRange.From != offset || !contentRange.To.HasValue || (expectedSize > 0 && (contentRange.Length != expectedSize || contentRange.To >= expectedSize)))
				{
					File.Delete(partial);
					throw new InvalidDataException("更新源返回的续传范围不正确。");
				}
			}
			else
			{
				offset = 0L;
			}
			await using Stream input2 = await response.Content.ReadAsStreamAsync(cancellationToken);
			await CopyAsync(input2, partial, offset, expectedSize, progress, cancellationToken);
		}
		if (expectedSize > 0 && new FileInfo(partial).Length < expectedSize)
		{
			throw new IOException("更新下载中断，已保存进度，稍后继续。");
		}
		if (!(await IsValidAsync(partial, sha256, expectedSize, cancellationToken)))
		{
			File.Delete(partial);
			throw new InvalidDataException("更新文件 SHA256 校验失败，将重新下载该文件。");
		}
		File.Move(partial, destination, overwrite: true);
	}

	public static async Task<bool> IsValidAsync(string path, string sha256, long expectedSize, CancellationToken token)
	{
		if (!File.Exists(path) || (expectedSize > 0 && new FileInfo(path).Length != expectedSize))
		{
			return false;
		}
		bool result;
		await using (FileStream input = File.OpenRead(path))
		{
			string a = Convert.ToHexString(await SHA256.HashDataAsync(input, token));
			result = string.Equals(a, sha256, StringComparison.OrdinalIgnoreCase);
		}
		return result;
	}

	private static async Task CopyAsync(Stream input, string path, long offset, long expectedSize, Action<long, long> progress, CancellationToken token)
	{
		await using FileStream output = new FileStream(path, (offset > 0) ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 131072, useAsync: true);
		byte[] buffer = new byte[131072];
		long copied = offset;
		long lastReport = Environment.TickCount64;
		progress(copied, expectedSize);
		while (true)
		{
			int num;
			int read = (num = await input.ReadAsync(buffer, token));
			if (num <= 0)
			{
				break;
			}
			if (expectedSize > 0 && copied + read > expectedSize)
			{
				throw new InvalidDataException("更新下载超出清单声明的大小。");
			}
			await output.WriteAsync(buffer.AsMemory(0, read), token);
			copied += read;
			if (Environment.TickCount64 - lastReport >= 500)
			{
				progress(copied, expectedSize);
				lastReport = Environment.TickCount64;
			}
		}
		progress(copied, expectedSize);
	}
}
