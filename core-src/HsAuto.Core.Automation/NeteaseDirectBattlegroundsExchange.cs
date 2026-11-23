using System;

namespace HsAuto.Core.Automation;

public sealed record NeteaseDirectBattlegroundsExchange(DateTimeOffset CapturedAt, string EndpointPath, string RequestJson, string ResponseJson);
