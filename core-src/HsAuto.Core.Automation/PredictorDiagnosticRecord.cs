using System;

namespace HsAuto.Core.Automation;

internal sealed record PredictorDiagnosticRecord(DateTimeOffset CapturedAtUtc, string Kind, byte[] Bytes);
