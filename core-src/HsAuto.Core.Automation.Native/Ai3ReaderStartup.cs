using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Automation.Native;

internal static class Ai3ReaderStartup
{
	private const int Attempts = 4;

	internal static async Task<(T Reader, string Session)> OpenAsync<T>(Func<T> open, Func<T, string?> readSession, Func<bool> processAlive, Action<string>? log, CancellationToken token) where T : class, IDisposable
	{
		int attempt = 1;
		Exception? ex;
		string value = "";
		while (true)
		{
			token.ThrowIfCancellationRequested();
			if (!processAlive())
			{
				throw new InvalidOperationException("最强AI3.0 目标炉石已退出。");
			}
			T val = null;
			ex = null;
			try
			{
				val = open();
				string text = readSession(val);
				token.ThrowIfCancellationRequested();
				if (!processAlive())
				{
					throw new InvalidOperationException("最强AI3.0 目标炉石已退出。");
				}
				if (!string.IsNullOrWhiteSpace(text))
				{
					(T, string) result = (val, text);
					val = null;
					return result;
				}
			}
			catch (Exception ex2) when ((ex2 is InvalidDataException && ex2.Message == RemoteMonoRuntime.InvalidReadBounds) || (ex2 is IOException && (ex2.Message == RemoteMonoRuntime.ObjectUnavailable || ex2.Message == HearthstoneNativeReader.LogSessionChanged)))
			{
				ex = ex2;
			}
			finally
			{
				val?.Dispose();
			}
			token.ThrowIfCancellationRequested();
			if (ex is InvalidDataException)
			{
				value = "原生读取地址或范围校验未通过";
			}
			else
			{
				value = ex is IOException ? "原生对象或日志会话发生变化" : "原生日志目录尚未就绪";
			}
			if (attempt == Attempts)
			{
				break;
			}
			log?.Invoke($"最强AI3.0 初始化时{value}，将重新读取本进程（{attempt + 1}/{Attempts}）。");
			await Task.Delay(150 * attempt, token).ConfigureAwait(continueOnCapturedContext: false);
			attempt++;
		}
		throw new InvalidOperationException($"最强AI3.0 初始化失败，已尝试 {Attempts} 次，{value}。", ex);
	}
}
