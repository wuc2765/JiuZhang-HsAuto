using System;

namespace HsAuto.Core.Strategy;

public sealed record NeteaseBoxWinRateObservation(NeteaseBoxWinRatePayload Payload, DateTimeOffset CapturedAt, int RendererProcessId, ulong Address);
