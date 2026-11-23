using System;

namespace HsAuto.Core.Automation.Native;

internal sealed record NativeInputs(string Epoch, DateTimeOffset CapturedAt, NativePlayer[] Players, NativeOptions? Options, NativeChoice[] Choices, NativeEntity[] OptionEntities);
