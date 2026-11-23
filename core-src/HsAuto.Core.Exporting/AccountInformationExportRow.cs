using System.Text.Json.Serialization;

namespace HsAuto.Core.Exporting;

public sealed record AccountInformationExportRow([property: JsonPropertyName("account")] string Account, [property: JsonPropertyName("token")] string Token, [property: JsonPropertyName("region")] string Region, [property: JsonPropertyName("level")] int? Level, [property: JsonPropertyName("gold")] long? Gold, [property: JsonPropertyName("dust")] long? Dust, [property: JsonPropertyName("arenaTickets")] long? ArenaTickets);
