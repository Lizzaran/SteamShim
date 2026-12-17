using System.Text.Json;

public sealed partial class DemoTests
{
    private static Snapshot ExampleReport() =>
        new(
            "ready",
            "steam",
            null,
            Development,
            Game with
            {
                Player = "Zoë \"🚀\"\nFlight ★",
                Trial = new(120, 45),
            },
            OverlayRequested: true,
            OverlayActive: true,
            OverlayEvents: 1,
            Playable: true,
            DlcUnlocked: true,
            Course: "aurora",
            Collected: 4,
            Total: 12,
            Seconds: 9.25f,
            Finished: false,
            Paused: true
        );

    [TestMethod]
    public void FailedStartupReportsNoSteamOrGameplayState()
    {
        var files = Development with { SteamApi = "mismatch" };
        using var session = new SteamSession();
        session.Start(files, probe: true);
        session.Update();
        session.OpenFriends();
        var report = Snapshot.Read(files, session, new Flight(), false);
        Check(
            report is { Status: "integrityFailed", ExitCode: 3, Launch: "notChecked" },
            "Stop before Steam"
        );
        Check(!report.Playable && !report.DlcUnlocked && report.Steam == null, "No access after failure");
        Check(!report.OverlayRequested && !report.OverlayActive && report.OverlayEvents == 0, "No overlay");
        Check(report.LicenseChecks == 0 && report.LicenseEvents == 0, "No stale license state");
        Check(
            report is { Course: "sunset", Collected: 0, Total: 8, Seconds: 0, Finished: false },
            "Initial course"
        );
        using var doc = JsonDocument.Parse(report.Json());
        var json = doc.RootElement;
        Check(json.GetProperty("status").GetString() == "integrityFailed", "Report reason");
        Check(json.GetProperty("steam").ValueKind == JsonValueKind.Null, "Explicit null Steam state");
        var integrity = json.GetProperty("integrity");
        Check(!integrity.GetProperty("passed").GetBoolean(), "Report failed check");
        Check(integrity.GetProperty("failure").GetString() == "steamApi", "Report failed component");
        foreach (
            var name in new[]
            {
                "nativeDebugger",
                "dllInjection",
                "hooking",
                "codeIntegrity",
                "steamApiSignature",
                "emulator",
            }
        )
            Check(integrity.GetProperty(name).GetString() == "unavailable", $"Unmeasured {name}");
    }

    [TestMethod]
    public void JsonPreservesPlayerIdentityAndNestedState()
    {
        var report = ExampleReport();
        using var doc = JsonDocument.Parse(report.Json());
        var json = doc.RootElement;
        Check(json.GetProperty("schemaVersion").GetInt32() == 1, "Report version");
        Check(
            json.GetProperty("architecture").GetString() == (Environment.Is64BitProcess ? "x64" : "x86"),
            "Process architecture"
        );
        Check(json.GetProperty("capturedUtc").GetDateTime().Kind == DateTimeKind.Utc, "UTC timestamp");
        Check(json.GetProperty("expectedAppId").GetUInt32() == Product.AppId, "App ID");
        Check(json.GetProperty("dlcAppId").GetUInt32() == Product.DlcId, "DLC ID");
        Check(
            json.GetProperty("exitCode").GetInt32() == 0 && json.GetProperty("playable").GetBoolean(),
            "Ready"
        );
        Check(
            json.GetProperty("overlayActive").GetBoolean() && json.GetProperty("paused").GetBoolean(),
            "Paused"
        );
        Check(json.GetProperty("seconds").GetSingle() == 9.25f, "Fractional seconds");
        var steam = json.GetProperty("steam");
        Check(steam.GetProperty("steamId").GetString() == Game.SteamId, "Exact SteamID as a string");
        Check(
            steam.GetProperty("player").GetString() == report.Steam!.Player,
            "Unicode and escaped characters"
        );
        Check(steam.GetProperty("licenseStatus").GetString() == "ready", "Base license");
        Check(steam.GetProperty("dlcStatus").GetString() == "ready", "Bonus license");
        var trial = steam.GetProperty("trial");
        Check(
            trial.GetProperty("playedSeconds").GetUInt32() == 45
                && !trial.GetProperty("expired").GetBoolean(),
            "Remaining trial time"
        );
    }

    [TestMethod]
    public void MachineExitCodesDistinguishFailureReasons()
    {
        var example = ExampleReport();
        (int Code, string[] Statuses)[] cases =
        [
            (0, ["ready"]),
            (
                2,
                [
                    "invalidAppFile",
                    "steamUnavailable",
                    "apiLoadFailed",
                    "steamShutdown",
                    "steamIpcFailure",
                    "notStarted",
                    "unknown",
                ]
            ),
            (3, ["integrityFailed"]),
            (
                4,
                ["wrongApp", "noLicense", "invalidAccount", "accountChanged", "ownerMismatch", "trialExpired"]
            ),
            (5, ["restartRequested"]),
        ];
        foreach (var (code, statuses) in cases)
        foreach (var status in statuses)
            Check((example with { Status = status }).ExitCode == code, $"Exit code {code} for {status}");
    }

    [TestMethod]
    public void ReportReplacesPreviousSnapshotWithoutLeavingTemporaryFiles()
    {
        var path = Path.Combine(root.FullName, "nested folder", "state.json");
        var first = ExampleReport();
        first.Write(path);
        Check(File.ReadAllText(path) == first.Json(), "Write into a new directory");
        var next = first with
        {
            Steam = null,
            Status = "steamShutdown",
            Playable = false,
            DlcUnlocked = false,
        };
        next.Write(path);
        Check(File.ReadAllText(path) == next.Json(), "Replace with a shorter snapshot");
        Check(
            Directory.GetFiles(Path.GetDirectoryName(path)!).Length == 1,
            "No stale files after replacement"
        );
    }

    [TestMethod]
    public void LockedReportKeepsPreviousContentsAndCanBeRetried()
    {
        var path = Path.Combine(root.FullName, "state.json");
        var next = ExampleReport();
        File.WriteAllText(path, "previous");
        using (File.OpenRead(path))
        {
            try
            {
                next.Write(path);
                Assert.Fail("A reader without delete sharing must block replacement on Windows");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Windows may report either a sharing violation or access denied.
            }
        }
        Check(File.ReadAllText(path) == "previous", "Existing contents preserved");
        Check(root.GetFiles().Length == 1, "No stale files after failure");
        next.Write(path);
        Check(File.ReadAllText(path) == next.Json(), "Retry after reader closes");
    }

    [TestMethod]
    public void ReportDoesNotOverwriteUnrelatedTemporaryFile()
    {
        var path = Path.Combine(root.FullName, "state.json");
        var unrelated = $"{path}.{Environment.ProcessId}.tmp";
        File.WriteAllText(unrelated, "unrelated");
        ExampleReport().Write(path);
        Check(File.Exists(unrelated) && File.ReadAllText(unrelated) == "unrelated", "Preserve existing file");
        Check(root.GetFiles().Length == 2, "Only the report and the original file should remain");
    }

    [TestMethod]
    public void ShimTestReportIsSerializedAndFailsARunWithFailedChecks()
    {
        var shim = new ShimTestResult(
            @"C:\Game\SteamShim.dll",
            @"C:\Data",
            [
                new ShimCheck("native", "native.vtable", "passed", "All slots"),
                new ShimCheck("stats", "stats.store", "failed", "No stats file"),
            ]
        );
        Check(!shim.Passed && shim.PassedCount == 1 && shim.FailedCount == 1, "Summary counts");
        var report = ExampleReport() with { Shim = shim };
        Check(report.ExitCode == ShimTest.FailureExitCode, "A failed shim test changes the ready exit code");

        using var document = JsonDocument.Parse(report.Json());
        var json = document.RootElement.GetProperty("shim");
        Check(json.GetProperty("module").GetString() == shim.Module, "Module path");
        Check(json.GetProperty("dataDirectory").GetString() == shim.DataDirectory, "Data directory");
        Check(!json.GetProperty("passed").GetBoolean(), "Failed result");
        Check(
            json.GetProperty("passedCount").GetInt32() == 1
                && json.GetProperty("failedCount").GetInt32() == 1,
            "Serialized counts"
        );
        var checks = json.GetProperty("checks");
        Check(checks.GetArrayLength() == 2, "Serialized checks");
        Check(
            checks[0].GetProperty("category").GetString() == "native"
                && checks[0].GetProperty("name").GetString() == "native.vtable"
                && checks[0].GetProperty("status").GetString() == "passed",
            "First check"
        );
        Check(checks[1].GetProperty("detail").GetString() == "No stats file", "Failure detail");

        var withoutShim = ExampleReport();
        using var plain = JsonDocument.Parse(withoutShim.Json());
        Check(
            withoutShim.ExitCode == 0
                && plain.RootElement.GetProperty("shim").ValueKind == JsonValueKind.Null,
            "Normal reports have a null shim section"
        );
        Check(
            (ExampleReport() with { Shim = shim, Status = "integrityFailed" }).ExitCode == 3,
            "A failed integrity status keeps priority over the shim test exit code"
        );
    }

    [TestMethod]
    public void OptionalExposureChecksAreSerializedWithoutFailingTheRun()
    {
        var shim = new ShimTestResult(
            @"C:\Game\SteamShim.dll",
            @"C:\Data",
            [new ShimCheck("native", "native.vtable", "passed", "All slots")]
        )
        {
            OptionalChecks =
            [
                new ShimCheck("exposure", "exposure.hidden-image", "failed", "SteamShim.dll is mapped"),
            ],
        };
        Check(
            shim.Passed && shim.OptionalFailedCount == 1,
            "Optional exposure findings do not fail the required shim test"
        );
        var report = ExampleReport() with { Shim = shim };
        Check(report.ExitCode == 0, "A passing required shim test keeps the ready exit code");

        using var document = JsonDocument.Parse(report.Json());
        var optional = document.RootElement.GetProperty("shim").GetProperty("optionalChecks");
        Check(
            optional.GetArrayLength() == 1
                && optional[0].GetProperty("name").GetString() == "exposure.hidden-image"
                && optional[0].GetProperty("status").GetString() == "failed",
            "Optional exposure checks are serialized separately"
        );
    }
}
