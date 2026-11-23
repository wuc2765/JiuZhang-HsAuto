using System;

namespace HsAuto.Core.Automation;

internal sealed record NeteaseBoxPredictorExchange(DateTimeOffset CapturedAt, string EndpointPath, string SceneSignature, string ResponseJson);
