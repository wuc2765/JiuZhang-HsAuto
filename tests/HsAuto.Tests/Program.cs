using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using HsAuto.App;
using HsAuto.Core.Automation;
using HsAuto.Core.Configuration;
using HsAuto.Core.Maintenance;
using HsAuto.Core.Models;
using HsAuto.Core.Monitoring;
using HsAuto.Core.Strategy;
using HsAuto.Core.Updating;
using HsAuto.Runtime;
using HsAuto.UnityBridge;

int passed = 0;
int failed = 0;

async Task RunAsync(string name, Func<Task> body)
{
    try
    {
        await body();
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"[FAIL] {name}: {ex.GetType().Name}: {ex.Message}");
    }
}

void Run(string name, Action body)
{
    try
    {
        body();
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"[FAIL] {name}: {ex.GetType().Name}: {ex.Message}");
    }
}

void Assert(bool cond, string msg)
{
    if (!cond) throw new Exception(msg);
}

Run("Login legal popup: only matching native login, once per popup", () =>
{
    var gate = new LoginLegalChallengeGate();
    gate.Observe(42);
    bool Try(int id = 42, string account = "A", int pid = 5, string state = "native", string scene = "LOGIN", bool playing = false, bool ready = true)
        => gate.TryContinue(id, "A", account, 5, pid, state, scene, playing, ready);
    Assert(!Try(41) && !Try(account: "B") && !Try(pid: 6) && !Try(state: "authenticated"), "identity");
    Assert(!Try(scene: "HUB") && !Try(playing: true) && !Try(ready: false), "scene");
    Assert(Try() && !Try(), "once");
    gate.Observe(42);
    Assert(!Try(), "duplicate");
    gate.Observe(43);
    Assert(Try(43), "new popup");
});

Run("Watchdog: timeout, repeated progress and unresponsive window thresholds", () =>
{
    var now = DateTime.UtcNow;
    var h = new WatchdogHeartbeat { UpdatedAtUtc = now, RepeatedProgressCount = 60 };
    Assert(new BotSettings().EnableWatchdog, "enabled");
    Assert(IndependentWatchdog.Reason(h, now.AddSeconds(239), 240, 60, 59) == null, "healthy");
    Assert(IndependentWatchdog.Reason(h, now.AddSeconds(240), 240, 60, 0) != null, "timeout");
    Assert(IndependentWatchdog.Reason(h, now, 240, 60, 60) != null, "hung");
    h.MonitorRepeatedProgress = true;
    Assert(IndependentWatchdog.Reason(h, now, 240, 60, 0) != null, "loop");
});

// 1. AttackInputMethodCorrectionState state machine & telemetry math
Run("AttackInputCorrection: register -> confirm -> consume -> merge drag telemetry", () =>
{
    var state = new AttackInputMethodCorrectionState(candidateLifetimeTicks: 1000);
    state.ObserveGameHandle(42);
    long tok = state.RegisterCandidate(10, 20, 100);
    Assert(tok > 0 && state.HasPendingCandidates, "candidate should be registered");
    Assert(state.ConfirmAttack(10, 20, 200), "matching attack should confirm");
    Assert(!state.HasPendingCandidates, "pending should clear after confirm");
    Assert(state.TryConsumeConfirmedAttacks(out long confirmed) && confirmed == 1, "should consume 1 confirmed attack");
    Assert(!state.TryConsumeConfirmedAttacks(out _), "second consume should be empty");

    var merged = AttackInputMethodCorrectionState.MergeConfirmedDragAttacks(
        new AttackInputTelemetryValues(2, 1, 50, 1, 50), 3);
    Assert(merged.TotalNumAttacks == 5, $"expected total 5, got {merged.TotalNumAttacks}");
    Assert(merged.TotalClickAttacks == 1, "click count should remain 1");
    Assert(merged.TotalDragAttacks == 4, "drag count should become 4");
    Assert(merged.PercentClickAttacks == 20 && merged.PercentDragAttacks == 80, "percentages should be 20/80");
});

Run("AttackInputCorrection: cancel prevents confirmation", () =>
{
    var state = new AttackInputMethodCorrectionState(candidateLifetimeTicks: 1000);
    long tok = state.RegisterCandidate(11, 22, 100);
    state.CancelCandidate(tok);
    Assert(!state.ConfirmAttack(11, 22, 150), "cancelled candidate must not confirm");
    Assert(state.Snapshot().CancelledCandidates == 1, "cancelled count should be 1");
});

Run("AttackInputCorrection: expiry & overflow & GameHandle reset", () =>
{
    var state = new AttackInputMethodCorrectionState(candidateLifetimeTicks: 50);
    state.ObserveGameHandle(100);
    state.RegisterCandidate(1, 2, 10);
    Assert(!state.ConfirmAttack(1, 2, 200), "expired candidate must not confirm");
    Assert(state.Snapshot().ExpiredCandidates == 1, "expired count should be 1");

    for (int i = 1; i <= 18; i++)
        state.RegisterCandidate(i, i + 100, 300);
    var snap = state.Snapshot();
    Assert(snap.PendingCandidates == 16 && snap.OverflowedCandidates == 2, "max 16 pending with 2 overflowed");
    Assert(state.ConfirmAttack(18, 118, 310), "latest candidate should confirm");

    state.ObserveGameHandle(200);
    var afterReset = state.Snapshot();
    Assert(afterReset.GameHandle == 200 && afterReset.ConfirmedAttacks == 0 && afterReset.AbandonedConfirmedAttacks == 1,
        "new game handle should abandon prior confirmed attacks and reset");
});

// 2. Live Hearthstone managed DLL Harmony & reflection target check
Run("Live DLL Reflection: verify Harmony & game targets exist in refs/Hearthstone", () =>
{
    var managedDirs = new List<string> { @"D:\AutoHS\clean\refs\Hearthstone\Hearthstone_Data\Managed" };
    if (Directory.Exists(@"E:\Hearthstone\Hearthstone_Data\Managed"))
        managedDirs.Add(@"E:\Hearthstone\Hearthstone_Data\Managed");

    var found = new Dictionary<string, HashSet<string>>();
    foreach (var dir in managedDirs)
    {
        foreach (var dll in Directory.EnumerateFiles(dir, "*.dll"))
        {
            using var fs = File.OpenRead(dll);
            using var pe = new PEReader(fs);
            if (!pe.HasMetadata) continue;
            var mr = pe.GetMetadataReader();
            foreach (var h in mr.TypeDefinitions)
            {
                var td = mr.GetTypeDefinition(h);
                var ns = mr.GetString(td.Namespace);
                var nm = mr.GetString(td.Name);
                var full = string.IsNullOrEmpty(ns) ? nm : $"{ns}.{nm}";
                if (full is not ("Network" or "PegasusGame.PowerHistoryStart" or "HearthstoneTelemetry.TelemetryClient"
                    or "SetRotationNewPlayerPopup" or "SpjManager" or "Blizzard.T5.Network.RpcController"))
                    continue;
                if (!found.TryGetValue(full, out var set))
                    found[full] = set = new HashSet<string>();
                foreach (var mh in td.GetMethods())
                    set.Add(mr.GetString(mr.GetMethodDefinition(mh).Name));
            }
        }
    }

    Assert(found.ContainsKey("Network") && found["Network"].Contains("GetBlockStart"), "Network.GetBlockStart missing");
    Assert(found.ContainsKey("PegasusGame.PowerHistoryStart") && found["PegasusGame.PowerHistoryStart"].IsSupersetOf(new[] { "get_Type", "get_Source", "get_Target" }), "PowerHistoryStart getters missing");
    Assert(found.ContainsKey("HearthstoneTelemetry.TelemetryClient") && found["HearthstoneTelemetry.TelemetryClient"].Contains("SendAttackInputMethod"), "TelemetryClient.SendAttackInputMethod missing");
    Assert(found.ContainsKey("SetRotationNewPlayerPopup"), "SetRotationNewPlayerPopup missing");
    Assert(found.ContainsKey("SpjManager") && found["SpjManager"].IsSupersetOf(new[] { "GetNetCacheSpjState", "SendMissionCompleteRequest", "SendConfirmMissionSelectRequest" }), "SpjManager methods missing");
    if (Directory.Exists(@"E:\Hearthstone\Hearthstone_Data\Managed"))
        Assert(found.ContainsKey("Blizzard.T5.Network.RpcController") && found["Blizzard.T5.Network.RpcController"].Contains("SendData"), "RpcController.SendData missing in live Hearthstone");
});

// 3. MemoryFailure classifier
Run("MemoryFailure: recognizes direct, wrapped, aggregate, and text OOM only", () =>
{
    Assert(MemoryFailure.Is(new OutOfMemoryException()), "direct OOM");
    Assert(MemoryFailure.Is(new InvalidOperationException("outer", new OutOfMemoryException())), "wrapped OOM");
    Assert(MemoryFailure.Is(new AggregateException(new Exception("ok"), new Exception("inner", new OutOfMemoryException()))), "aggregate OOM");
    Assert(MemoryFailure.Is(new Exception("fatal: system.outofmemory happened")), "message text OOM");
    Assert(MemoryFailure.Is("fatal: OutOfMemoryException in worker"), "string OOM");
    Assert(!MemoryFailure.Is(new InvalidOperationException("normal error")), "normal error must be false");
    Assert(!MemoryFailure.Is((string?)null), "null string must be false");
});

// 4. JourneyProgressionCoordinator
await RunAsync("JourneyProgressionCoordinator: disabled, cancelled, ready+done, unsafeToStart, failure skip", async () =>
{
    int calls = 0;
    var coord = new JourneyProgressionCoordinator((_, _) => { calls++; return Task.FromResult(new BridgeResponse(true, null, JsonDocument.Parse("{\"ready\":true,\"done\":true}").RootElement)); }, TimeSpan.FromSeconds(5));
    Assert(await coord.CheckBeforeMatchAsync(false, _ => { }, CancellationToken.None), "disabled returns true");
    Assert(calls == 0, "disabled must not call bridge");

    using var cts = new CancellationTokenSource();
    cts.Cancel();
    bool threw = false;
    try { await coord.CheckBeforeMatchAsync(false, _ => { }, cts.Token); }
    catch (OperationCanceledException) { threw = true; }
    Assert(threw, "caller cancellation must propagate even when disabled");

    var logs = new List<string>();
    var readyCoord = new JourneyProgressionCoordinator((_, _) =>
        Task.FromResult(new BridgeResponse(true, null, JsonDocument.Parse("{\"ready\":true,\"done\":true,\"confirmedCount\":1}").RootElement)),
        TimeSpan.FromSeconds(5));
    Assert(await readyCoord.CheckBeforeMatchAsync(true, logs.Add, CancellationToken.None), "ready+done returns true");
    Assert(logs.Any(l => l.Contains("1")), "should log confirmed step count");

    var unsafeCoord = new JourneyProgressionCoordinator((_, _) =>
        Task.FromResult(new BridgeResponse(true, null, JsonDocument.Parse("{\"unsafeToStart\":true}").RootElement)),
        TimeSpan.FromSeconds(5));
    Assert(!(await unsafeCoord.CheckBeforeMatchAsync(true, _ => { }, CancellationToken.None)), "unsafeToStart returns false");

    var failCoord = new JourneyProgressionCoordinator((_, _) =>
        Task.FromResult(new BridgeResponse(false, "bridge down", default)),
        TimeSpan.FromSeconds(5));
    Assert(await failCoord.CheckBeforeMatchAsync(true, _ => { }, CancellationToken.None), "bridge failure skips and returns true");
});

await RunAsync("JourneyProgressionCoordinator: propagates OutOfMemoryException instead of swallowing", async () =>
{
    var directOomCoord = new JourneyProgressionCoordinator((_, _) => throw new OutOfMemoryException("sim oom"), TimeSpan.FromSeconds(5));
    bool directThrew = false;
    try { await directOomCoord.CheckBeforeMatchAsync(true, _ => { }, CancellationToken.None); }
    catch (OutOfMemoryException) { directThrew = true; }
    Assert(directThrew, "direct OOM must propagate out of JourneyProgressionCoordinator");

    var wrappedOomCoord = new JourneyProgressionCoordinator((_, _) => throw new InvalidOperationException("wrapped", new OutOfMemoryException("inner oom")), TimeSpan.FromSeconds(5));
    bool wrappedThrew = false;
    try { await wrappedOomCoord.CheckBeforeMatchAsync(true, _ => { }, CancellationToken.None); }
    catch (InvalidOperationException ex) when (MemoryFailure.Is(ex)) { wrappedThrew = true; }
    Assert(wrappedThrew, "wrapped OOM must propagate out of JourneyProgressionCoordinator");
});

await RunAsync("NeteaseDirectProfileBootstrapper: validates via beforeSave before saving and rejects stale profiles", async () =>
{
    var bootstrapper = new NeteaseDirectProfileBootstrapper();
    int afterAttachCalls = 0;
    int openCalls = 0;
    var saved = new List<NeteaseDirectRequestProfile>();
    var stale = new NeteaseDirectRequestProfile { Sid = "stale-sid", Cookie = "c=1", Rc4Key = new byte[16] };
    var fresh = new NeteaseDirectRequestProfile { Sid = "fresh-sid", Cookie = "c=2", Rc4Key = new byte[16], BattleTag = "tag#1234" };

    var result = await bootstrapper.CaptureAndSaveAsync(
        hsAngProcessId: 0,
        cancellationToken: CancellationToken.None,
        timeout: TimeSpan.FromSeconds(2),
        beforeSave: p => p.Sid == "stale-sid" ? Task.FromException(new InvalidOperationException("stale session")) : Task.CompletedTask,
        afterAttach: () => { afterAttachCalls++; return Task.CompletedTask; },
        openSession: _ => Task.FromResult<NeteaseDirectRequestProfile?>(++openCalls == 1 ? stale : fresh),
        saveProfile: saved.Add,
        pollInterval: TimeSpan.FromMilliseconds(10));

    Assert(afterAttachCalls == 1, $"afterAttach should run once, got {afterAttachCalls}");
    Assert(openCalls == 2, $"expected 2 open attempts, got {openCalls}");
    Assert(result.Sid == "fresh-sid", "should return validated fresh profile");
    Assert(saved.Count == 1 && saved[0].Sid == "fresh-sid" && saved[0].BattleTag == "", "only validated AuthenticationOnly profile may be saved");

    var savedOnFailure = new List<NeteaseDirectRequestProfile>();
    bool threw = false;
    try
    {
        await bootstrapper.CaptureAndSaveAsync(
            hsAngProcessId: 0,
            cancellationToken: CancellationToken.None,
            timeout: TimeSpan.FromMilliseconds(60),
            beforeSave: _ => Task.FromException(new InvalidOperationException("always rejected")),
            afterAttach: null,
            openSession: _ => Task.FromResult<NeteaseDirectRequestProfile?>(stale),
            saveProfile: savedOnFailure.Add,
            pollInterval: TimeSpan.FromMilliseconds(15));
    }
    catch (NeteaseDirectAuthenticationException ex) when (ex.Message.Contains("always rejected", StringComparison.Ordinal))
    {
        threw = true;
    }
    Assert(threw, "timeout after repeated validation failures must throw NeteaseDirectAuthenticationException with cause");
    Assert(savedOnFailure.Count == 0, "unvalidated profile must NEVER be saved");
});

Run("HsAutoUpdateChecker & Form1 strategy round-trip: D16 version aligned, updater disabled, AI2/AI3 preserved", () =>
{
    Assert(HsAutoUpdateChecker.LocalVersion == "0.9.75-clean.6", $"expected 0.9.75-clean.6, got {HsAutoUpdateChecker.LocalVersion}");
    Assert(HsAutoUpdateChecker.ReadPackageInfo(AppContext.BaseDirectory).Version == "0.9.75-clean.6", "package info version aligned");
    Assert(HsAuto.App.Bai.BaiChannel.DisplayVersion == "0.9.75-clean.6", $"expected BaiChannel.DisplayVersion 0.9.75-clean.6, got {HsAuto.App.Bai.BaiChannel.DisplayVersion}");
    Assert(!HsAuto.App.Bai.BaiChannel.SoftwareUpdatesEnabled, "BaiChannel.SoftwareUpdatesEnabled must be false per D2");
    Assert(HsAuto.App.Bai.BaiChannel.IsTrustedDocument("https://hskeeper.local/index.html"), "index.html must be trusted");
    Assert(!HsAuto.App.Bai.BaiChannel.IsTrustedDocument("https://hskeeper.local/login.html"), "deleted login.html must not be trusted");
    var opts = HsAutoUpdateChecker.ReadSourceOptions(AppContext.BaseDirectory, AppContext.BaseDirectory);
    Assert(!opts.Enabled && opts.ManifestUrls.Length == 0, "updater must remain disabled");

    foreach (var bg in new[] { "BuiltInHeuristic", "NeteaseBoxBattlegroundsMax10", "NeteaseDirectBattlegrounds", "NeteaseNativeBattlegrounds", "BuiltInBattlegroundsDuos", "NeteaseNativeBattlegroundsDuos" })
        Assert(Form1.ParseBattlegroundsStrategyName(Form1.FormatBattlegroundsStrategyLabel(bg)) == bg, $"BG round-trip failed for {bg}");
    foreach (var con in new[] { "BuiltInConstructedBasic", "NeteaseBoxConstructed", "NeteaseDirectConstructed", "NeteaseFileConstructed", "NeteaseNativeConstructed" })
        Assert(Form1.ParseConstructedStrategyName(Form1.FormatConstructedStrategyLabel(con)) == con, $"Constructed round-trip failed for {con}");
});

// 5. BepInExRuntimeInstaller retired-component safety
Run("BepInExRuntimeInstaller: IsRetiredRuntimePath & hash-safe cleanup preserves unrelated files", () =>
{
    Assert(BepInExRuntimeInstaller.IsRetiredRuntimePath(@"BepInEx\hsreplay\hdt_v2.dll"), "hdt_v2 retired");
    Assert(BepInExRuntimeInstaller.IsRetiredRuntimePath(@"BepInEx\native\hsloader.dll"), "hsloader retired");
    Assert(BepInExRuntimeInstaller.IsRetiredRuntimePath(@"BepInEx\patchers\hdt_v3.dll"), "hdt_v3 retired");
    Assert(!BepInExRuntimeInstaller.IsRetiredRuntimePath(@"winhttp.dll"), "winhttp NOT retired");
    Assert(!BepInExRuntimeInstaller.IsRetiredRuntimePath(@"BepInEx\core\BepInEx.dll"), "BepInEx.dll NOT retired");

    string tmpDir = Path.Combine(Path.GetTempPath(), "hsauto-test-bep-" + Guid.NewGuid().ToString("N"));
    try
    {
        Directory.CreateDirectory(Path.Combine(tmpDir, "BepInEx", "core"));
        Directory.CreateDirectory(Path.Combine(tmpDir, "BepInEx", "hsreplay"));
        Directory.CreateDirectory(Path.Combine(tmpDir, "BepInEx", "native"));
        File.WriteAllText(Path.Combine(tmpDir, "Hearthstone.exe"), "stub");
        File.WriteAllText(Path.Combine(tmpDir, "winhttp.dll"), "keep");
        File.WriteAllText(Path.Combine(tmpDir, "BepInEx", "core", "BepInEx.dll"), "keep");

        // Place unrelated custom DLL at hsloader.dll (must NOT be deleted!)
        string customPath = Path.Combine(tmpDir, "BepInEx", "native", "hsloader.dll");
        File.WriteAllText(customPath, "user-custom-unrelated-bytes");

        // Place real retired 0.9.75 hdt_v2.dll if official baseline exists (MUST be deleted!)
        string realRetired = @"D:\AutoHS\pkg\v0.9.75\pkg\HsAuto-Package-win-x64\BepInEx.Runtime\BepInEx\hsreplay\hdt_v2.dll";
        string retiredTarget = Path.Combine(tmpDir, "BepInEx", "hsreplay", "hdt_v2.dll");
        if (File.Exists(realRetired))
            File.Copy(realRetired, retiredTarget);

        var notes = BepInExRuntimeInstaller.CleanupRetiredNativeComponents(tmpDir);
        Assert(notes.Length == 0, $"unexpected cleanup errors: {string.Join("; ", notes)}");
        Assert(File.Exists(customPath), "unrelated file with unknown hash MUST be preserved");
        Assert(File.Exists(Path.Combine(tmpDir, "winhttp.dll")), "winhttp.dll MUST be preserved");
        Assert(File.Exists(Path.Combine(tmpDir, "BepInEx", "core", "BepInEx.dll")), "BepInEx.dll MUST be preserved");
        if (File.Exists(realRetired))
            Assert(!File.Exists(retiredTarget), "known-hash retired hdt_v2.dll MUST be deleted");
    }
    finally
    {
        if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
    }
});

// 6. RuntimeImageLauncher.WindowTitle stealth
Run("RuntimeImageLauncher: CreateWindowTitle uses random runtime code and never static bot name", () =>
{
    Assert(RuntimeImageLauncher.CreateWindowTitle(@"C:\app\k7M9pQx2.exe") == "k7M9pQx2", "should match random runtime exe name");
    Assert(RuntimeImageLauncher.CreateWindowTitle(@"C:\app\aB3cD4eF5gH6k.exe") == "aB3cD4eF5gH6k", "should accept 13-char random runtime exe name");
    for (int i = 0; i < 100; i++)
    {
        string fallback = RuntimeImageLauncher.CreateWindowTitle(@"C:\app\HsAuto.exe");
        Assert(fallback.Length >= 6 && fallback.Length <= 13 && fallback.Any(char.IsAsciiDigit) && fallback.Any(char.IsAsciiLetter),
            $"fallback title '{fallback}' should be 6-13 alphanumeric with letter+digit");
        Assert(!fallback.Contains("HsAuto", StringComparison.OrdinalIgnoreCase) && !fallback.Contains("酒章"),
            "title must not expose static product name");
    }
});

// 7. EmailLoginAutomation 401 credential rejection
Run("EmailLoginAutomation: tightly-scoped Battle.net 401 detection", () =>
{
    Assert(EmailLoginAutomation.IsCredentialRejectionResponse("https://identity.battle.net/authn/v1/providers/bnet/srp/step2", "POST", 401), "exact bnet 401");
    Assert(!EmailLoginAutomation.IsCredentialRejectionResponse("https://evil.example.com/authn/v1/providers/bnet/srp/step2", "POST", 401), "wrong host");
    Assert(!EmailLoginAutomation.IsCredentialRejectionResponse("https://identity.battle.net/authn/v1/providers/bnet/srp/step2", "GET", 401), "wrong method");
    Assert(!EmailLoginAutomation.IsCredentialRejectionResponse("https://identity.battle.net/authn/v1/providers/bnet/srp/step2", "POST", 200), "non-401");
});

// 8. BattlegroundsDuosStrategyCatalog & D13 DailyPowerSchedule / ArenaTicketBudget
Run("BattlegroundsDuosStrategyCatalog: preserves AI3 Duos and legacy aliases", () =>
{
    Assert(BattlegroundsDuosStrategyCatalog.Normalize("NeteaseNativeBattlegroundsDuos") == "NeteaseNativeBattlegroundsDuos", "canonical");
    Assert(BattlegroundsDuosStrategyCatalog.Normalize("AI3.0 双人") == "NeteaseNativeBattlegroundsDuos", "display alias");
    Assert(BattlegroundsDuosStrategyCatalog.Normalize("超强AI3.0") == "NeteaseNativeBattlegroundsDuos", "legacy alias");
    Assert(BattlegroundsDuosStrategyCatalog.Normalize("unknown") == "BuiltInBattlegroundsDuos", "fallback");
});

Run("DailyPowerSchedule: weekly restart scheduling and daily/weekly mutual exclusion", () =>
{
    var mon = new DateTime(2026, 12, 14, 12, 0, 0);
    var schedule = new DailyPowerSchedule();
    var settings = new BotSettings { EnableWeeklyRestart = true, WeeklyRestartDay = DayOfWeek.Monday };
    Assert(schedule.Configure(settings, mon), "weekly configure");
    Assert(schedule.Poll(new DateTime(2026, 12, 21, 0, 0, 0)) == DailyPowerAction.Restart, "weekly fires Monday midnight");
    Assert(schedule.Poll(new DateTime(2026, 12, 21, 12, 0, 0)) == null, "weekly does not refire same day");
    Assert(schedule.Poll(new DateTime(2026, 12, 28, 0, 0, 0)) == DailyPowerAction.Restart, "weekly reschedules next Monday");

    bool threw = false;
    try { DailyPowerSchedule.Validate(new BotSettings { EnableDailyRestart = true, DailyRestartTime = "10:00", EnableWeeklyRestart = true }); }
    catch (ArgumentException) { threw = true; }
    Assert(threw, "daily+weekly together must throw ArgumentException");
});

Run("ArenaTicketBudget: reserve, reconcile, limit enforcement, and reset", () =>
{
    string tmpBudgetDir = Path.Combine(Path.GetTempPath(), "hsauto-test-budget-" + Guid.NewGuid().ToString("N"));
    try
    {
        var budget = new ArenaTicketBudget("test:owner", 300, tmpBudgetDir);
        var state1 = new ArenaNavigationState { Ready = true, SceneReady = true, ArenaLandingVisible = true, GoldAvailable = true, Gold = 1000, TicketsOwned = 0, TicketGoldCost = 150 };
        var policy = new ArenaEntryOptionsPolicy(false, true, budget);
        policy.MarkPurchaseSubmitted(state1, DateTimeOffset.UtcNow);
        Assert(budget.Spent == 150 && budget.Remaining == 150 && budget.HasPendingPurchase, "reserve first ticket");
        var state2 = new ArenaNavigationState { Ready = true, SceneReady = true, ArenaLandingVisible = true, GoldAvailable = true, Gold = 850, TicketsOwned = 1, TicketGoldCost = 150 };
        _ = policy.Evaluate(state2, DateTimeOffset.UtcNow);
        Assert(!budget.HasPendingPurchase && budget.Spent == 150, "reconcile confirmed purchase");
        policy.MarkPurchaseSubmitted(state2, DateTimeOffset.UtcNow);
        Assert(budget.Spent == 300 && budget.Remaining == 0 && !budget.CanPurchase(150), "budget exhausted");
        ArenaTicketBudget.ResetForAccount("test:owner", tmpBudgetDir);
        var reset = new ArenaTicketBudget("test:owner", 300, tmpBudgetDir);
        Assert(reset.Spent == 0 && reset.Remaining == 300, "reset restores full budget");
    }
    finally
    {
        if (Directory.Exists(tmpBudgetDir)) Directory.Delete(tmpBudgetDir, true);
    }
});

Run("D15 Ai3OpeningLogRecovery: replay, wait, recover escalation and guards", () =>
{
    var recovery = new Ai3OpeningLogRecovery();
    var state = new ConstructedGameState { Phase = ConstructedPhase.LocalTurn, Turn = 1 };
    var t0 = new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero);
    Assert(recovery.Observe("", state, 5, t0) == OpeningLogAction.Wait, "empty epoch waits");
    Assert(recovery.Observe("ep", state, 4, t0) == OpeningLogAction.Wait, "gap < 4 waits");
    Assert(recovery.Observe("ep", state, 5, t0) == OpeningLogAction.Replay, "first stale observation replays");
    Assert(recovery.Observe("ep", state, 5, t0.AddSeconds(1)) == OpeningLogAction.Wait, "second observation waits");
    Assert(recovery.Observe("ep", state, 5, t0.AddSeconds(5)) == OpeningLogAction.RecoverClient, "third after >=5s recovers client");
    recovery.Reset();
    Assert(recovery.Observe("ep", state, 5, t0.AddSeconds(6)) == OpeningLogAction.Replay, "reset re-arms replay");
    var midGame = new ConstructedGameState { Phase = ConstructedPhase.LocalTurn, Turn = 3 };
    Assert(recovery.Observe("ep", midGame, 9, t0.AddSeconds(7)) == OpeningLogAction.Wait, "turn 3 is not opening");
});

Run("D15 MainMenuStartupCoordinator: stability wait follows 0.9.94 policy", () =>
{
    TimeSpan min = MainMenuStartupCoordinator.GetStabilityWait(0.0, false);
    TimeSpan max = MainMenuStartupCoordinator.GetStabilityWait(1.0, false);
    TimeSpan studioMin = MainMenuStartupCoordinator.GetStabilityWait(0.0, true);
    TimeSpan nan = MainMenuStartupCoordinator.GetStabilityWait(double.NaN, false);
    Assert(Math.Abs(min.TotalSeconds - 4.5) < 1e-6 && Math.Abs(max.TotalSeconds - 8.5) < 1e-6, "non-studio range is 4.5-8.5s");
    Assert(Math.Abs(studioMin.TotalSeconds - 6.5) < 1e-6, "studio minimum is 6.5s");
    Assert(Math.Abs(nan.TotalSeconds - 6.5) < 1e-6, "NaN sample falls back to 0.5");
});

Run("D15 KeepFriendlyChallenge: protects friendly and spectate-win quest ids", () =>
{
    foreach (int id in new[] { 29, 30, 114, 342, 343 })
        Assert(QuestAutomationCoordinator.ShouldKeepQuest(id, true), $"quest {id} should be kept");
    foreach (int id in new[] { 31, 113, 341, 344 })
        Assert(!QuestAutomationCoordinator.ShouldKeepQuest(id, true), $"quest {id} should not be kept");
    Assert(!QuestAutomationCoordinator.ShouldKeepQuest(29, false), "flag off must not keep quests");
});

Run("D15 AchievementAcknowledgementWait: defers after 30s continuous awaitingOnly state", () =>
{
    using var doc = JsonDocument.Parse("{\"awaitingOnly\":\"HUB:1,2\",\"pendingCount\":2,\"inFlightCount\":2}");
    var wait = new AchievementAcknowledgementWait();
    Assert(!wait.CanDefer(doc.RootElement, TimeSpan.Zero), "not deferred initially");
    for (int s = 5; s <= 25; s += 5)
        Assert(!wait.CanDefer(doc.RootElement, TimeSpan.FromSeconds(s)), $"not deferred at {s}s");
    Assert(wait.CanDefer(doc.RootElement, TimeSpan.FromSeconds(30)), "deferred at 30s");
    using var mismatched = JsonDocument.Parse("{\"awaitingOnly\":\"HUB:1,2\",\"pendingCount\":2,\"inFlightCount\":1}");
    Assert(!wait.CanDefer(mismatched.RootElement, TimeSpan.FromSeconds(31)), "mismatched counts reset wait");
});

Run("D15 Manual pack opening: PackInventory ordering and ExpansionCollectionProgress counting", () =>
{
    var inventory = new PackInventory(new[] { new PackStack(2, 3, "B", 2), new PackStack(1, 2, "A", 1, true) }, false);
    Assert(inventory.Stacks.Length == 2 && inventory.Stacks[0].Id == 1 && inventory.Stacks[1].Id == 2, "catchup packs sort first then by id");
    Assert(inventory.Total == 5, "total counts all stacks");
    Assert(inventory.Matches(new[] { new PackStack(1, 2, "A"), new PackStack(2, 3, "B") }), "matches by id and count only");
    Assert(!inventory.Matches(new[] { new PackStack(1, 1, "A") }), "count mismatch must not match");

    using var doc = JsonDocument.Parse("{\"setId\":1,\"name\":\"测试扩展\",\"cards\":[{\"name\":\"A\",\"rarity\":1,\"owned\":true},{\"name\":\"A\",\"rarity\":1,\"owned\":false},{\"name\":\"B\",\"rarity\":3,\"owned\":false},{\"name\":\"C\",\"rarity\":4,\"owned\":true},{\"name\":\"D\",\"rarity\":5,\"owned\":false}]}");
    ExpansionCollectionProgress progress = ExpansionCollectionProgress.FromBridge(doc.RootElement);
    Assert(progress.Common.Owned == 1 && progress.Common.Total == 1, "duplicate card names counted once");
    Assert(progress.Rare.Owned == 0 && progress.Rare.Total == 1 && progress.Epic.Owned == 1 && progress.Legendary.Total == 1, "rarity buckets");
    Assert(progress.Labels()[0].StartsWith("普通 1/1", StringComparison.Ordinal), "label format");
});

Run("D15 GoldStudioReview: AtReviewHub gate and Explain wait reasons", () =>
{
    using var hub = JsonDocument.Parse("{\"reviewHub\":true,\"scene\":\"HUB\",\"activeGameplay\":false,\"startupPending\":false,\"startScreen\":false,\"returningStartupPending\":false,\"setRotationStartupPending\":false}");
    Assert(GoldStudioReview.AtReviewHub(hub.RootElement), "stable hub recognized");
    using var pending = JsonDocument.Parse("{\"reviewHub\":true,\"scene\":\"HUB\",\"activeGameplay\":false,\"startupPending\":true}");
    Assert(!GoldStudioReview.AtReviewHub(pending.RootElement), "startup pending blocks hub");
    var snapshot = new HearthstoneAccountDetailsSnapshot(Ready: false, LoggedIn: true, RewardTracksReady: false, GoldAvailable: false, InGame: false, Error: "", ElapsedMilliseconds: 0, TrackId: 0, TrackName: "", Season: 0, CurrentLevel: 0, CurrentLevelExperience: 0, NextLevelExperience: 0, TotalExperience: 0, MaximumExperience: 0, LevelSoftCap: 0, LevelHardCap: 0, Gold: 0, QuestsReady: false, Quests: Array.Empty<HearthstoneAccountQuestSnapshot>());
    Assert(GoldStudioReview.Explain(null, snapshot).Contains("通行证等级", StringComparison.Ordinal), "missing field explained");
});

Run("D15 Form1.IsKnownLegacyUnityBridgeDll: detects official 0.9.97 firestone.dll and preserves third-party DLLs", () =>
{
    string tmpPluginDir = Path.Combine(Path.GetTempPath(), "hsauto-test-legacy-plugin-" + Guid.NewGuid().ToString("N"));
    try
    {
        Directory.CreateDirectory(tmpPluginDir);
        string nonPeFirestone = Path.Combine(tmpPluginDir, "firestone.dll");
        File.WriteAllText(nonPeFirestone, "not-a-managed-assembly");
        Assert(!Form1.IsKnownLegacyUnityBridgeDll(nonPeFirestone), "non-PE firestone.dll must not be flagged");

        // Copy an unrelated legitimate managed DLL (e.g. System.Text.Json or Microsoft.Data.Sqlite) as firestone.dll -> must NOT be deleted!
        string unrelatedManagedSource = typeof(JsonDocument).Assembly.Location;
        if (File.Exists(unrelatedManagedSource))
        {
            File.Copy(unrelatedManagedSource, nonPeFirestone, overwrite: true);
            Assert(!Form1.IsKnownLegacyUnityBridgeDll(nonPeFirestone), "third-party managed firestone.dll with non-HsAuto identity MUST be preserved");
        }

        // Copy clean overlay_bridge.dll -> must NEVER be flagged as legacy!
        string ownOverlay = Path.Combine(tmpPluginDir, "overlay_bridge.dll");
        File.Copy(typeof(PackBatchLimits).Assembly.Location, ownOverlay, overwrite: true);
        Assert(!Form1.IsKnownLegacyUnityBridgeDll(ownOverlay), "overlay_bridge.dll must never be flagged as legacy");

        // Verify official 0.9.97 firestone.dll if present on Desktop or E:\Hearthstone
        string deskFirestone = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "HsAuto", "HsAuto-Package-win-x64", "firestone.dll");
        if (File.Exists(deskFirestone))
        {
            File.Copy(deskFirestone, nonPeFirestone, overwrite: true);
            Assert(Form1.IsKnownLegacyUnityBridgeDll(nonPeFirestone), "official 0.9.97 firestone.dll MUST be detected as legacy HsAuto bridge");
        }
    }
    finally
    {
        if (Directory.Exists(tmpPluginDir)) Directory.Delete(tmpPluginDir, true);
    }
});

await RunAsync("D15 NeteaseBoxConstructedStrategy: propagates NeteaseDirectAuthenticationException and OutOfMemoryException", async () =>
{
    var authSource = new ThrowingRecommendationSource(() => new NeteaseDirectAuthenticationException("direct token expired"));
    var authStrategy = new NeteaseBoxConstructedStrategy(authSource, requireManaSync: false, enableMissingOptionsRecovery: false);
    await authStrategy.InitializeAsync(new ConstructedStrategyRuntimeContext(0), CancellationToken.None);
    bool authPropagated = false;
    try
    {
        await authStrategy.DecideAsync(new ConstructedGameState { Phase = ConstructedPhase.Mulligan, MatchId = "m1" }, new ConstructedSettings(), CancellationToken.None);
    }
    catch (NeteaseDirectAuthenticationException)
    {
        authPropagated = true;
    }
    Assert(authPropagated, "NeteaseDirectAuthenticationException must propagate out of NeteaseBoxConstructedStrategy.DecideAsync");

    var oomSource = new ThrowingRecommendationSource(() => new OutOfMemoryException("simulated constructed OOM"));
    var oomStrategy = new NeteaseBoxConstructedStrategy(oomSource, requireManaSync: false, enableMissingOptionsRecovery: false);
    await oomStrategy.InitializeAsync(new ConstructedStrategyRuntimeContext(0), CancellationToken.None);
    bool oomPropagated = false;
    try
    {
        await oomStrategy.DecideAsync(new ConstructedGameState { Phase = ConstructedPhase.Mulligan, MatchId = "m2" }, new ConstructedSettings(), CancellationToken.None);
    }
    catch (OutOfMemoryException)
    {
        oomPropagated = true;
    }
    Assert(oomPropagated, "OutOfMemoryException must propagate out of NeteaseBoxConstructedStrategy.DecideAsync");
});

Run("D15 PackBatchLimits & HumanizedVisualTiming.IsLocalUrgency: official 0.9.97 rules", () =>
{
    var disabled = new PackBatchLimits(false, 40, 20, false, 10, 5);
    Assert(disabled.Next(10, golden: false, catchup: false) == 1, "disabled mass opening opens 1 at a time");

    var enabled = new PackBatchLimits(true, 50, 10, true, 15, 5);
    Assert(enabled.Standard == 40, "standard batch capped at 40");
    Assert(enabled.Next(45, golden: false, catchup: false) == 40, "45 regular packs open batch of 40");
    Assert(enabled.Next(4, golden: false, catchup: false) == 1, "below minimum hoover chunk opens 1");
    Assert(enabled.Next(12, golden: true, catchup: false) == 10, "golden cap respected");
    Assert(enabled.Next(20, golden: false, catchup: true) == 15, "catchup cap respected");
    Assert(enabled.Next(0, golden: false, catchup: false) == 0, "empty stack returns 0");

    object g1 = new object();
    object g2 = new object();
    Assert(HumanizedVisualTiming.IsLocalUrgency(true, rope: false, timedOut: true, seconds: 60, g1, 3, g1, 3), "same game+turn timeout is urgent");
    Assert(!HumanizedVisualTiming.IsLocalUrgency(true, rope: false, timedOut: true, seconds: 60, g1, 4, g1, 3), "stale timeout on next turn must NOT disable animations");
    Assert(!HumanizedVisualTiming.IsLocalUrgency(false, rope: true, timedOut: true, seconds: 5, g2, 3, g2, 3), "opponent turn is never locally urgent");
});

Run("D15 TokenAccountConfigLineCodec.FormatSimple & AchievementAcknowledgementWait malformed JSON safety", () =>
{
    var entry = new HsAuto.Login.TokenAccountConfigLine { Account = "user@example.com", Token = "US-tok123" };
    string simple = HsAuto.Login.TokenAccountConfigLineCodec.FormatSimple(entry);
    Assert(simple == "user@example.com US-tok123", $"unexpected simple format: {simple}");
    Assert(HsAuto.Login.TokenAccountConfigLineCodec.TryParse(simple, out var parsed, out _) && parsed.Account == "user@example.com" && parsed.Token == "US-tok123", "FormatSimple must round-trip");

    var entryWithSpaces = new HsAuto.Login.TokenAccountConfigLine { Account = "acc with, special \"chars\"", Token = "KR-tok456" };
    string simpleQuoted = HsAuto.Login.TokenAccountConfigLineCodec.FormatSimple(entryWithSpaces);
    Assert(HsAuto.Login.TokenAccountConfigLineCodec.TryParse(simpleQuoted, out var parsedQuoted, out _) && parsedQuoted.Account == entryWithSpaces.Account && parsedQuoted.Token == "KR-tok456", "quoted FormatSimple must round-trip");

    var wait = new AchievementAcknowledgementWait();
    using var nullCounts = JsonDocument.Parse("{\"awaitingOnly\":\"HUB:1\",\"pendingCount\":null,\"inFlightCount\":\"2\"}");
    Assert(!wait.CanDefer(nullCounts.RootElement, TimeSpan.FromSeconds(40)), "null/string counts must safely return false without throwing");
    using var arrayJson = JsonDocument.Parse("[1,2,3]");
    Assert(!wait.CanDefer(arrayJson.RootElement, TimeSpan.FromSeconds(40)), "non-object JSON must safely return false");
});

Console.WriteLine($"\n=== TEST SUMMARY: {passed} passed, {failed} failed ===");
return failed == 0 ? 0 : 1;

sealed class ThrowingRecommendationSource(Func<Exception> exceptionFactory) : INeteaseBoxRecommendationSource
{
    public event Action<string>? Log { add { } remove { } }
    public Task InitializeAsync(int hearthstoneProcessId, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task<IReadOnlyList<NeteaseBoxRecommendationObservation>> ReadAsync(int desiredOptionId, CancellationToken cancellationToken) => throw exceptionFactory();
}
