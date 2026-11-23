using System;

namespace HsAuto.Core.Strategy;

public sealed record NeteaseBoxRecommendationObservation(NeteaseBoxRecommendation Payload, DateTimeOffset CapturedAt, int RendererProcessId, ulong Address);
