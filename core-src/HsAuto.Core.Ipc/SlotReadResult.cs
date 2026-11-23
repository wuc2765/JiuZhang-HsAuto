using System;

namespace HsAuto.Core.Ipc;

public sealed record SlotReadResult<T>(long Sequence, DateTimeOffset Timestamp, T Payload, string RawJson);
