namespace HsAuto.Core.Automation;

internal sealed record NeteaseDirectBattlegroundsRequestBinding(string AccountIdentity, int HearthstoneProcessId, string MatchId, int GameTurn, int PredictorTurn, int OptionsPacketId, string StateFingerprint, string PayloadFingerprint, string SessionUuid, string BoxSceneSignature = "");
