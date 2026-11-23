using System;

namespace HsAuto.Core.Strategy;

public sealed record ConstructedWinRateSnapshot(string MatchId, double Percent, DateTimeOffset CapturedAt, int TurnId);
