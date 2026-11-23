using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HsAuto.Core.Automation;

internal static class NeteaseAccountSession
{
	private const string Version = "4.0.4.486";

	private const string InitEndpoint = "https://hs-api.lushi.163.com/hs/i/initbox_with_tokenverify";

	private const string ServerPublicKey = "MIGfMA0GCSqGSIb3DQEBAQUAA4GNADCBiQKBgQDNmtTSQuaXSVvmkzTk94P+mrghqivjnOxKN5rLPggFOhBOgUEECNKFiutp7XLJZI8h0xiIKq/AghhOHxSLI4I8ak7gBBVAbOHHRZ3lAXucXqFs4Q/nThN9PipoX8zZWTt8+kkNR0Y1Bq224WU5S6v8/5HNVG49RO84cIWqe1nOFQIDAQAB";

	public static async Task<NeteaseDirectRequestProfile?> OpenAsync(CancellationToken token)
	{
		string text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HSAng", "user.dat");
		bool flag = !File.Exists(text);
		if (!flag)
		{
			long length = new FileInfo(text).Length;
			bool flag2 = ((length > 1048576 || length == 0L) ? true : false);
			flag = flag2;
		}
		if (flag)
		{
			return null;
		}
		using JsonDocument login = ReadDocument(profile: MakeProfile("1234"), input: await File.ReadAllBytesAsync(text, token).ConfigureAwait(continueOnCapturedContext: false));
		if (!login.RootElement.TryGetProperty("token", out var value) || value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
		{
			return null;
		}
		int bytesRead = RandomNumberGenerator.GetInt32(100000);
		string text2 = bytesRead.ToString(CultureInfo.InvariantCulture);
		NeteaseDirectRequestProfile profile = MakeProfile(text2);
		using RSA rsa = RSA.Create();
		rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String("MIGfMA0GCSqGSIb3DQEBAQUAA4GNADCBiQKBgQDNmtTSQuaXSVvmkzTk94P+mrghqivjnOxKN5rLPggFOhBOgUEECNKFiutp7XLJZI8h0xiIKq/AghhOHxSLI4I8ak7gBBVAbOHHRZ3lAXucXqFs4Q/nThN9PipoX8zZWTt8+kkNR0Y1Bq224WU5S6v8/5HNVG49RO84cIWqe1nOFQIDAQAB"), out bytesRead);
		string stringToEscape = Encode(rsa.Encrypt(Encoding.ASCII.GetBytes(text2), RSAEncryptionPadding.Pkcs1));
		string stringToEscape2 = Encode(NeteaseDirectCipher.Apply(JsonSerializer.SerializeToUtf8Bytes(new
		{
			skin = 1,
			token = value.GetString()
		}), profile));
		byte[] array = (from x in NetworkInterface.GetAllNetworkInterfaces()
			select x.GetPhysicalAddress().GetAddressBytes()).FirstOrDefault((byte[] bytes) => bytes.Length == 6 && bytes.Any((byte b) => b != 0));
		if (array == null)
		{
			return null;
		}
		string text3 = "00000000-0000-0000-0000-" + Convert.ToHexString(array).ToLowerInvariant();
		string requestUri = "https://hs-api.lushi.163.com/hs/i/initbox_with_tokenverify?q=" + Uri.EscapeDataString(stringToEscape) + "&data=" + Uri.EscapeDataString(stringToEscape2) + "&source=qtpc&game=hs&version=4.0.4.486&pt=windows_10&lang=zh_CN&machineId=" + text3;
		CookieContainer cookies = new CookieContainer();
		using HttpClient http = new HttpClient(new SocketsHttpHandler
		{
			CookieContainer = cookies,
			UseProxy = false,
			AllowAutoRedirect = false,
			AutomaticDecompression = (DecompressionMethods.GZip | DecompressionMethods.Deflate)
		})
		{
			Timeout = TimeSpan.FromSeconds(12.0),
			MaxResponseContentBufferSize = 1048576L
		};
		using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, requestUri);
		request.Headers.TryAddWithoutValidation("User-Agent", profile.UserAgent);
		request.Headers.TryAddWithoutValidation("Accept", "*/*");
		using HttpResponseMessage response = await http.SendAsync(request, token).ConfigureAwait(continueOnCapturedContext: false);
		if (!response.IsSuccessStatusCode)
		{
			return null;
		}
		using JsonDocument jsonDocument = ReadDocument(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(continueOnCapturedContext: false), profile);
		JsonElement rootElement = jsonDocument.RootElement;
		flag = !rootElement.TryGetProperty("session", out var value2);
		if (!flag)
		{
			JsonValueKind valueKind = value2.ValueKind;
			bool flag2 = valueKind - 3 <= JsonValueKind.Object;
			flag = !flag2;
		}
		if (flag || (rootElement.TryGetProperty("token_verify_res", out var value3) && value3.ValueKind == JsonValueKind.Object && value3.TryGetProperty("status", out var value4) && value4.ValueKind == JsonValueKind.False))
		{
			return null;
		}
		profile = profile with
		{
			Sid = value2.ToString(),
			Cookie = cookies.GetCookieHeader(new Uri(profile.Endpoint))
		};
		profile.Validate();
		return profile;
	}

	private static NeteaseDirectRequestProfile MakeProfile(string number)
	{
		return new NeteaseDirectRequestProfile
		{
			Rc4Key = MD5.HashData(Encoding.ASCII.GetBytes(number)),
			UserAgent = "HSAng/4.0.4.486",
			Version = "4.0.4.486"
		};
	}

	private static string Encode(byte[] bytes)
	{
		return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_');
	}

	private static JsonDocument ReadDocument(byte[] input, NeteaseDirectRequestProfile profile)
	{
		try
		{
			return JsonDocument.Parse(input);
		}
		catch (JsonException)
		{
			string text = Encoding.ASCII.GetString(input).Trim().Replace('-', '+')
				.Replace('_', '/');
			return JsonDocument.Parse(NeteaseDirectCipher.Apply(Convert.FromBase64String(text.PadRight((text.Length + 3) / 4 * 4, '=')), profile));
		}
	}
}
