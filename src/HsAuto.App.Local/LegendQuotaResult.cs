using System;

namespace HsAuto.App.Local;

public sealed record LegendQuotaResult(bool Success, bool Allowed, string Status, string Message, string MonthKey, int MonthlyQuota, int UsedCount, int RemainingCount, int ActiveReservations, bool AccountAuthorized, bool ReservationActive, bool QuotaConsumed, DateTime ServerTimeUtc);
