using System;
using System.Collections.Generic;

namespace HsAuto.Core.Automation;

public sealed record NeteasePredictorDiagnosticCaptureResult(string OutputDirectory, DateTimeOffset StartedAtUtc, DateTimeOffset CompletedAtUtc, IReadOnlyDictionary<string, int> RecordCounts, int DroppedRecords);
