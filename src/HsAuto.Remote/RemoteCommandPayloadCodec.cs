using System.Text.Json;

namespace HsAuto.Remote;

public static class RemoteCommandPayloadCodec
{
	private static readonly JsonSerializerOptions ReadOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
	{
		PropertyNameCaseInsensitive = true
	};

	public static T? Deserialize<T>(string? payload)
	{
		return JsonSerializer.Deserialize<T>(string.IsNullOrWhiteSpace(payload) ? "{}" : payload, ReadOptions);
	}

	public static string SerializeClientCompatible<T>(T value)
	{
		return JsonSerializer.Serialize(value);
	}
}
