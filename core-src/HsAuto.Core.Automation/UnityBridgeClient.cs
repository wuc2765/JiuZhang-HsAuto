using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Core.Statistics;
using HsAuto.Security;
using HsAuto.Transport;

namespace HsAuto.Core.Automation;

public sealed class UnityBridgeClient
{
	private sealed record AuthenticatedBridgeRequest(string Command, object Arguments, BridgeRequestAuthentication Authentication);

	private static readonly JsonElement EmptyData = JsonDocument.Parse("{}").RootElement.Clone();

	private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
	{
		WriteIndented = false,
		PropertyNameCaseInsensitive = true
	};

	public const string DefaultPipeName = "HsAuto.UnityBridge";

	private string? _matchFileDirectory;

	public const string DuplicateLoginError = "HSAUTO_DUPLICATE_LOGIN";

	public string PipeName { get; }

	public int MatchFileProcessId { get; set; }

	public bool CaptureStateReadDetails { get; set; }

	public bool FailOnDuplicateLogin { get; set; }

	public event Action<MatchExperienceReceipt>? MatchExperienceReceived;

	public event Action<UnityBridgeCallTiming>? CallCompleted;

	public UnityBridgeClient(string pipeName = "HsAuto.UnityBridge")
	{
		PipeName = (string.IsNullOrWhiteSpace(pipeName) ? "HsAuto.UnityBridge" : pipeName);
	}

	public async Task<BridgeResponse> SendAsync(string command, object? arguments = null, int timeoutMs = 3000, CancellationToken cancellationToken = default(CancellationToken))
	{
		long startedAt = Stopwatch.GetTimestamp();
		bool ok = false;
		int responseBytes = 0;
		string error = null;
		long? stateBuildMs = null;
		int? gameFrame = null;
		int? entityMapCount = null;
		FileStream commandFile = null;
		FileStream resultFile = null;
		JsonElement? stateBuildPhases = null;
		using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(timeoutMs);
		try
		{
			using NamedPipeClientStream pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
			await pipe.ConnectAsync(timeout.Token);
			using StreamReader reader = new StreamReader(pipe, null, detectEncodingFromByteOrderMarks: true, -1, leaveOpen: true);
			StreamWriter writer = new StreamWriter(pipe, null, -1, leaveOpen: true)
			{
				AutoFlush = true
			};
			string json = JsonSerializer.Serialize(arguments ?? new { }, JsonOptions);
			using JsonDocument argumentsDocument = JsonDocument.Parse(json);
			JsonElement jsonElement = argumentsDocument.RootElement.Clone();
			string command2 = command;
			if (MatchFileProcessId > 0 && MatchFileChannel.Supports(command))
			{
				string id = Guid.NewGuid().ToString("N");
				if (_matchFileDirectory == null)
				{
					_matchFileDirectory = Directory.CreateDirectory(MatchFileChannel.DirectoryPath(PipeName, MatchFileProcessId)).FullName;
				}
				string text = MatchFileChannel.RequestPath(_matchFileDirectory, id);
				byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new BridgeRequest(command, jsonElement), JsonOptions);
				commandFile = CreateExchangeFile(text);
				resultFile = CreateExchangeFile(text + ".result");
				await commandFile.WriteAsync(payload, timeout.Token);
				await commandFile.FlushAsync(timeout.Token);
				jsonElement = JsonSerializer.SerializeToElement(new
				{
					id = id,
					hash = MatchFileChannel.Digest(payload),
					pid = MatchFileProcessId,
					expires = DateTimeOffset.UtcNow.AddMilliseconds((double)timeoutMs - Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds).ToUnixTimeMilliseconds()
				}, JsonOptions);
				command2 = "matchFile";
			}
			object value = new BridgeRequest(command2, jsonElement);
			if (UnityBridgeSecurityRegistry.TryGet(PipeName, out UnityBridgeSecurityContext context))
			{
				BridgeRequestAuthentication authentication = BridgeRequestAuthenticator.Create(context.CapabilityToken, DateTime.UtcNow);
				value = new AuthenticatedBridgeRequest(command2, jsonElement, authentication);
			}
			await writer.WriteLineAsync(JsonSerializer.Serialize(value, JsonOptions));
			string text2 = await reader.ReadLineAsync(timeout.Token);
			if (resultFile != null && text2 != null)
			{
				BridgeResponse receipt = JsonSerializer.Deserialize<BridgeResponse>(text2, JsonOptions);
				if ((object)receipt != null && receipt.Ok)
				{
					byte[] payload = new byte[checked((int)resultFile.Length)];
					await resultFile.ReadExactlyAsync(payload, timeout.Token);
					if (receipt.Data.GetProperty("hash").GetString() != MatchFileChannel.Digest(payload))
					{
						throw new InvalidDataException("对局文件回执校验失败。");
					}
					text2 = Encoding.UTF8.GetString(payload);
				}
			}
			if (text2 == null)
			{
				throw new IOException("Unity bridge closed the pipe without a response.");
			}
			responseBytes = text2.Length;
			BridgeResponse bridgeResponse = JsonSerializer.Deserialize<BridgeResponse>(text2, JsonOptions) ?? throw new InvalidOperationException("Unity bridge returned an invalid response.");
			ok = bridgeResponse.Ok;
			error = bridgeResponse.Error;
			if (bridgeResponse.Experience != null)
			{
				MatchExperienceReceived?.Invoke(bridgeResponse.Experience);
			}
			if (FailOnDuplicateLogin && error == "HSAUTO_DUPLICATE_LOGIN")
			{
				throw new DuplicateClientLoginException();
			}
			if (CaptureStateReadDetails && command == "battlegroundsStateLite" && bridgeResponse.Data.ValueKind == JsonValueKind.Object)
			{
				if (bridgeResponse.Data.TryGetProperty("elapsedMs", out var value2) && value2.TryGetInt64(out var value3))
				{
					stateBuildMs = value3;
				}
				if (bridgeResponse.Data.TryGetProperty("frame", out var value4) && value4.TryGetInt32(out var value5))
				{
					gameFrame = value5;
				}
				if (bridgeResponse.Data.TryGetProperty("entityMapCount", out var value6) && value6.TryGetInt32(out var value7))
				{
					entityMapCount = value7;
				}
				if (bridgeResponse.Data.TryGetProperty("ai3PhaseTimes", out var value8) && value8.ValueKind == JsonValueKind.Object)
				{
					stateBuildPhases = value8.Clone();
				}
			}
			return bridgeResponse;
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			error = $"Unity bridge request '{command}' timed out after {timeoutMs}ms.";
			return new BridgeResponse(Ok: false, error, EmptyData);
		}
		catch (Exception ex2)
		{
			error = ex2.Message;
			throw;
		}
		finally
		{
			resultFile?.Dispose();
			commandFile?.Dispose();
			TimeSpan elapsedTime = Stopwatch.GetElapsedTime(startedAt);
			CallCompleted?.Invoke(new UnityBridgeCallTiming(PipeName, command, ok, elapsedTime, responseBytes, error, stateBuildMs, gameFrame, entityMapCount, stateBuildPhases));
		}
	}

	private static FileStream CreateExchangeFile(string path)
	{
		return new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
	}

	public async Task<bool> PingAsync(CancellationToken cancellationToken = default(CancellationToken))
	{
		try
		{
			return (await SendAsync("ping", null, 1200, cancellationToken)).Ok;
		}
		catch
		{
			return false;
		}
	}
}
