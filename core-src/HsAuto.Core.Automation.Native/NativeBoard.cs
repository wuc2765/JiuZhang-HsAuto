using System;

namespace HsAuto.Core.Automation.Native;

internal sealed record NativeBoard(string Epoch, int NextTaskId, DateTimeOffset CapturedAt, NativeEntity[] Entities, NativePlayer[] Players, NativeOptions? Options, NativeChoice[] Choices, NativeTask[] Tasks, int[] UnobservedTaskIds, double ReadMs);
