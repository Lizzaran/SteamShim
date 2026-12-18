using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

public sealed partial class DemoTests
{
    private const string TestClientPath = @"C:\Program Files (x86)\Steam\steamclient64.dll";

    private static SignedModuleObservation ValveClient(string? path = null) =>
        new(path ?? TestClientPath, "valid", "Valve Corp.");

    private static ModuleOrigin ValveOrigin(nint address) =>
        new(address, TestClientPath, "valid", "Valve Corp.");

    private sealed class FakeExposureProbe : IExposureProbe
    {
        public Dictionary<string, string> Environment { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ClientObservation Client { get; set; } = default!;
        public List<InterfaceObservation> Interfaces { get; } = [];
        public List<RegistryObservation> Registry { get; } = [];
        public List<ImageObservation> Images { get; } = [];
        public HookObservation Hooks { get; set; } = new("clear", null);
        public List<ThreadObservation> Threads { get; } = [];
        public LocalArtifactsObservation LocalArtifacts { get; set; } = new([], [], null, null, null);
        public List<string> Loaders { get; } = [];
        public NamedDetectionObservation NamedDetection { get; set; } =
            new([], null, new IniMapExposure(false, null, false, false, [], null));

        public static FakeExposureProbe Clear()
        {
            var probe = new FakeExposureProbe
            {
                Client = new(
                    0x1000,
                    0x1000,
                    ValveClient(),
                    ValveClient(),
                    ["CreateInterface", "SteamAPI_InitFlat", "SteamAPI_Shutdown"],
                    null
                ),
            };
            foreach (string name in new[] { "SteamApps", "SteamUser", "SteamFriends", "SteamUtils" })
            {
                probe.Interfaces.Add(
                    new(
                        name,
                        0x2000,
                        0x3000,
                        ValveOrigin(0x3000),
                        [ValveOrigin(0x4000), ValveOrigin(0x4010)],
                        null
                    )
                );
            }
            probe.Registry.Add(
                new("x64", "SteamClientDll64", TestClientPath, TestClientPath, ValveClient(), null)
            );
            probe.Threads.Add(new(7, ".NET Finalizer", 0x5000, TestClientPath));
            return probe;
        }

        public IReadOnlyDictionary<string, string> ObserveEnvironment() => Environment;

        public ClientObservation ObserveClient() => Client;

        public IReadOnlyList<InterfaceObservation> ObserveInterfaces(SteamSession session) => Interfaces;

        public IReadOnlyList<RegistryObservation> ObserveRegistry() => Registry;

        public IReadOnlyList<ImageObservation> ObserveImages() => Images;

        public HookObservation ObserveHooks(RuntimeProtection? runtime) => Hooks;

        public IReadOnlyList<ThreadObservation> ObserveThreads() => Threads;

        public LocalArtifactsObservation ObserveLocalArtifacts() => LocalArtifacts;

        public IReadOnlyList<string> ObserveLoaderProcesses() => Loaders;

        public NamedDetectionObservation ObserveNamedDetection() => NamedDetection;
    }

    private sealed class FakeRegistryAccessor : IRegistryAccessor
    {
        public List<string> SubKeys { get; } = [];
        public List<uint> Views { get; } = [];
        public List<string[]> RequestedValues { get; } = [];
        public IReadOnlyList<RegistryRawValue> Values { get; set; } = [];

        public bool TryRead(
            string subKey,
            uint viewFlags,
            IReadOnlyList<string> valueNames,
            out IReadOnlyList<RegistryRawValue> values
        )
        {
            SubKeys.Add(subKey);
            Views.Add(viewFlags);
            RequestedValues.Add([.. valueNames]);
            values =
                subKey == @"Software\Valve\Steam\ActiveProcess" && viewFlags == 0x0100
                    ? Values
                    : [];
            return true;
        }
    }

    private static readonly string[] ExposureCheckNames =
    [
        "exposure.client-signature",
        "exposure.interface-origin",
        "exposure.client-exports",
        "exposure.client-handle",
        "exposure.client-path-env",
        "exposure.registry-redirect",
        "exposure.hidden-image",
        "exposure.hooks",
        "exposure.overlay-thread",
        "exposure.local-artifacts",
        "exposure.steam-app-id",
        "exposure.loader",
    ];

    private static readonly string[] StrictCheckNames =
    [
        .. ExposureCheckNames,
        "detection.environment",
        "detection.ini-map",
    ];

    private StrictAuditResult RunStrict(FakeExposureProbe probe)
    {
        using var session = new SteamSession();
        return ExposureAudit.RunStrict(session, null, probe);
    }

    private void CheckExposureFailure(string expectedName, Action<FakeExposureProbe> configure)
    {
        var probe = FakeExposureProbe.Clear();
        configure(probe);
        var result = RunStrict(probe);
        var failed = result.Checks.FirstOrDefault(check => check.Name == expectedName);
        Check(
            !result.Passed && failed is { Status: "failed" } && !string.IsNullOrWhiteSpace(failed.Detail),
            $"{expectedName} should fail: {string.Join(" | ", result.Checks.Where(check => check.Status == "failed").Select(check => $"{check.Name}={check.Detail}"))}"
        );
        Check(
            failed!.Category
                == (
                    expectedName.StartsWith("detection.", StringComparison.Ordinal)
                        ? "detection"
                        : ExposureAudit.Category
                ),
            $"{expectedName} must stay in its declared category"
        );
    }

    [TestMethod]
    public void StrictAuditExposesAllSignalNamesAndPassesCleanState()
    {
        var probe = FakeExposureProbe.Clear();
        var result = RunStrict(probe);
        Check(
            result.Passed,
            $"Clean strict state failed: {string.Join(" | ", result.Checks.Where(check => check.Status != "passed").Select(check => $"{check.Name}={check.Detail}"))}"
        );
        Check(
            result.Checks.Select(check => check.Name).SequenceEqual(StrictCheckNames),
            "All exposure and required detection checks are present in the documented order"
        );
        Check(
            result.Checks.All(check =>
                check.Category is ExposureAudit.Category or "detection" && check.Status == "passed"
            ),
            "Every clean check is a passed exposure or detection check"
        );
        Check(
            result.PassedCount == StrictCheckNames.Length && result.FailedCount == 0,
            "Strict summary counts"
        );
        Check(
            ExposureAudit.Definitions.Select(definition => definition.Name).SequenceEqual(ExposureCheckNames)
                && ExposureAudit.Definitions.All(definition => definition.Category == ExposureAudit.Category),
            "The optional --shim-test set contains only exposure checks, not the required detection checks"
        );
    }

    [TestMethod]
    public void StrictAuditDetectsEachExposureVector()
    {
        CheckExposureFailure("exposure.client-signature", probe =>
            probe.Client = probe.Client with
            {
                LoadedModule = new(@"C:\Game\SteamShim.dll", "NotSigned", null),
            }
        );
        CheckExposureFailure("exposure.interface-origin", probe =>
            probe.Interfaces.Add(
                new(
                    "SteamShimInterface",
                    0x2000,
                    0x3000,
                    ValveOrigin(0x3000),
                    [new ModuleOrigin(0x4010, @"C:\Game\SteamShim.dll", "NotSigned", null)],
                    null
                )
            )
        );
        CheckExposureFailure("exposure.interface-origin", probe =>
            probe.Interfaces.Add(
                new(
                    "SteamShimPrivateMethod",
                    0x2000,
                    0x3000,
                    ValveOrigin(0x3000),
                    [new ModuleOrigin(0x4010, null, null, null)],
                    null
                )
            )
        );
        CheckExposureFailure("exposure.client-exports", probe =>
            probe.Client = probe.Client with
            {
                Exports = ["CreateInterface", "SteamShim_Attach", "SHIM_LoadLibraryW"],
            }
        );
        CheckExposureFailure("exposure.client-handle", probe =>
            probe.Client = probe.Client with { ModuleHandle = 0x2000 }
        );
        CheckExposureFailure("exposure.client-path-env", probe =>
            probe.Environment["STEAMSHIM_CLIENT_PATH"] = "123|" + TestClientPath
        );
        CheckExposureFailure("exposure.client-path-env", probe =>
            probe.Environment["SHIM_DEBUG_LOG"] = @"C:\Game\shim-debug.log"
        );
        CheckExposureFailure("exposure.registry-redirect", probe =>
            probe.Registry.Add(
                new(
                    "x64",
                    "SteamClientDll64",
                    @"C:\Game\SteamShim.dll",
                    TestClientPath,
                    new(@"C:\Game\SteamShim.dll", "NotSigned", null),
                    null
                )
            )
        );
        CheckExposureFailure("exposure.registry-redirect", probe =>
            probe.Registry.Add(
                new(
                    "x64",
                    "SteamClientDll64",
                    @"D:\Other\Steam\steamclient64.dll",
                    TestClientPath,
                    ValveClient(@"D:\Other\Steam\steamclient64.dll"),
                    null
                )
            )
        );
        CheckExposureFailure("exposure.hidden-image", probe =>
            probe.Images.Add(
                new(
                    "image",
                    0x7000,
                    @"C:\Game\SteamShim.dll",
                    "mapped image 0x7000 'C:\\Game\\SteamShim.dll'"
                )
            )
        );
        CheckExposureFailure("exposure.hooks", probe =>
            probe.Hooks = new("detected", "inlineHook:kernel32.dll!LoadLibraryW")
        );
        CheckExposureFailure("exposure.overlay-thread", probe =>
            probe.Threads.Add(new(42, "SteamShim overlay host", 0x8000, TestClientPath))
        );
        CheckExposureFailure("exposure.overlay-thread", probe =>
            probe.Threads.Add(new(43, "Finalizer", 0x8000, @"C:\Game\SteamShim.Overlay.dll"))
        );
        CheckExposureFailure("exposure.local-artifacts", probe =>
            probe.LocalArtifacts = new(
                ["SteamShim.ini", "schema.json"],
                ["SteamShim"],
                @"C:\Users\Test\AppData\Local\SteamShim",
                @"C:\Users\Test\AppData\Local\SteamShim\Games\480\welcome.mark",
                null
            )
        );
        CheckExposureFailure("exposure.steam-app-id", probe =>
            probe.Environment["SteamAppId"] = (Product.AppId + 1).ToString(CultureInfo.InvariantCulture)
        );
        CheckExposureFailure("exposure.steam-app-id", probe =>
            probe.Environment["SteamOverlayGameId"] = (Product.AppId + 1).ToString(
                CultureInfo.InvariantCulture
            )
        );
        CheckExposureFailure("exposure.loader", probe => probe.Loaders.Add("SteamShim.Loader:1234"));
        CheckExposureFailure("detection.environment", probe =>
            probe.Environment["STEAMSHIM_READY_EVENT"] = @"Local\SteamShim.Ready.1"
        );
        CheckExposureFailure("detection.environment", probe =>
            probe.NamedDetection = probe.NamedDetection with { Events = ["SteamShim.Ready.1"] }
        );
        CheckExposureFailure("detection.ini-map", probe =>
            probe.NamedDetection = probe.NamedDetection with
            {
                IniMap = new IniMapExposure(
                    true,
                    @"Local\SteamShim.Map",
                    true,
                    true,
                    ["SteamShim.Map"],
                    null
                ),
            }
        );
    }

    [TestMethod]
    public void ExposureHelpersIgnoreLegitimateDemoAndSteamArtifacts()
    {
        Check(ExposureAudit.IsShimModulePath(@"C:\Game\SteamShim.dll"), "Shim DLL by name");
        Check(ExposureAudit.IsShimModulePath(@"C:\Game\SteamShim.Overlay.dll"), "Shim overlay by name");
        Check(!ExposureAudit.IsShimModulePath(@"C:\Game\SteamShim.Demo.exe"), "Own demo EXE");
        Check(!ExposureAudit.IsShimModulePath(TestClientPath), "Real Steam client");
        Check(
            ExposureAudit.IsShimExportName("SteamShim_Attach")
                && ExposureAudit.IsShimExportName("SHIM_RegQueryValueExW")
                && ExposureAudit.IsShimExportName("DotNetRuntimeContractDescriptor"),
            "SteamShim export markers"
        );
        Check(!ExposureAudit.IsShimExportName("CreateInterface"), "Valve export");
        Check(
            ExposureAudit.IsProductEnvironmentName("STEAMSHIM_CLIENT_PATH")
                && ExposureAudit.IsProductEnvironmentName("SHIM_DEBUG_LOG")
                && !ExposureAudit.IsProductEnvironmentName("SteamAppId"),
            "Product environment prefixes"
        );
        Check(
            ExposureAudit.IsShimArtifactName("SteamShim.dll")
                && ExposureAudit.IsShimArtifactName("SteamShim.ini")
                && ExposureAudit.IsShimArtifactName("SteamShim.Overlay.dll")
                && ExposureAudit.IsShimArtifactName("shim-debug.log")
                && ExposureAudit.IsShimArtifactName("steamshim-compat-1.json")
                && ExposureAudit.IsShimArtifactName("steam_appid.txt.steamshim-bak"),
            "Shim artifact file names"
        );
        Check(
            !ExposureAudit.IsShimArtifactName("SteamShim.Demo.exe")
                && !ExposureAudit.IsShimArtifactName("raylib.dll")
                && !ExposureAudit.IsShimArtifactName("schema.json"),
            "Legitimate package files"
        );
        Check(
            ExposureAudit.IsShimWindowTitle("SteamShim")
                && ExposureAudit.IsShimWindowTitle("SteamShim is active")
                && !ExposureAudit.IsShimWindowTitle("Solar Run  /  SteamShim.Demo"),
            "Welcome window titles"
        );

        var probe = FakeExposureProbe.Clear();
        probe.Environment["SteamAppId"] = Product.AppId.ToString(CultureInfo.InvariantCulture);
        probe.Environment["SteamGameId"] = Product.AppId.ToString(CultureInfo.InvariantCulture);
        probe.LocalArtifacts = new(
            ["SteamShim.Demo.exe", "SteamShim.Demo.exe.sha256", "raylib.dll", "schema.json"],
            ["Solar Run  /  SteamShim.Demo"],
            null,
            null,
            null
        );
        probe.Threads.Add(new(8, "Steam client", 0x9000, TestClientPath));
        var result = RunStrict(probe);
        Check(
            result.Passed,
            $"Legitimate artifacts must not fail: {string.Join(" | ", result.Checks.Where(check => check.Status != "passed").Select(check => $"{check.Name}={check.Detail}"))}"
        );

        var heapTable = FakeExposureProbe.Clear();
        heapTable.Interfaces.Clear();
        heapTable.Interfaces.Add(
            new(
                "HeapWrapper",
                0x2000,
                0x3000,
                new ModuleOrigin(0x3000, null, null, null),
                [ValveOrigin(0x4000)],
                null
            )
        );
        Check(
            RunStrict(heapTable).Passed,
            "A heap vtable whose methods are Valve-signed code is a legitimate wrapper"
        );
    }

    [TestMethod]
    public void NativeExposureProbeSmokeReadsLocalObservations()
    {
        nint kernel = NativeLibrary.Load("kernel32.dll");
        try
        {
            string[] exports = NativeExposureProbe.ModuleExportNames(kernel);
            Check(
                exports.Contains("LoadLibraryW") && exports.Contains("CreateFileW"),
                "The native PE export reader enumerates real module exports"
            );
        }
        finally
        {
            NativeLibrary.Free(kernel);
        }

        var probe = new NativeExposureProbe();
        Check(probe.ObserveEnvironment() is not null, "Environment snapshot");
        var threads = probe.ObserveThreads();
        Check(
            threads.Count > 0 && threads.Any(thread => thread.ThreadId != 0),
            "Current-process threads are enumerable"
        );
        Check(probe.ObserveImages() is not null, "Image scan completes");
        var local = probe.ObserveLocalArtifacts();
        Check(local.Error is null && local.Files is not null, "Local artifact enumeration");
        var registry = probe.ObserveRegistry();
        Check(
            registry.All(observation => observation.Error is null),
            $"Registry observation completes without query errors: {string.Join(" | ", registry.Select(observation => observation.Error).Where(error => error is not null))}"
        );
        using var session = new SteamSession();
        Check(
            probe.ObserveInterfaces(session).Count == 0,
            "An unstarted session exposes no interface pointers"
        );
        Check(
            probe.ObserveHooks(null)
                == new HookObservation("unavailable", "runtime protection instance is unavailable"),
            "Missing runtime instance is reported as unavailable"
        );
        Check(probe.ObserveLoaderProcesses() is not null, "Loader process observation");
        Check(probe.ObserveNamedDetection().IniMap is not null, "Named-object observation");
    }

    [TestMethod]
    public void NativePathHelpersRejectInconsistentReportedLengths()
    {
        var partial = new StringBuilder(32768);
        partial.Append("SteamShim.dll");
        Check(
            NativeExposureProbe.ReportedPath(partial, (uint)partial.Length, 32768)
                == "SteamShim.dll",
            "A consistent reported length is converted"
        );
        Check(
            NativeExposureProbe.ReportedPath(partial, (uint)partial.Length + 4096, 32768)
                == "",
            "A reported length longer than the written buffer is rejected"
        );
        Check(
            NativeExposureProbe.ReportedPath(partial, 32768, 32768) == "",
            "A full-buffer length is rejected"
        );
        Check(NativeExposureProbe.ReportedPath(partial, 0, 32768) == "", "A zero length is rejected");
        var empty = new StringBuilder(32768);
        Check(
            NativeExposureProbe.ReportedPath(empty, 4096, 32768) == "",
            "A hidden-module length against an empty buffer is rejected"
        );

        nint kernel = NativeLibrary.Load("kernel32.dll");
        try
        {
            Check(
                NativeExposureProbe.ModulePathForTesting(kernel)
                    .EndsWith("kernel32.dll", StringComparison.OrdinalIgnoreCase),
                "A normal module still resolves through GetModuleFileNameW"
            );
        }
        finally
        {
            NativeLibrary.Free(kernel);
        }
        Check(
            NativeExposureProbe.ModulePathForTesting(1) == "",
            "An invalid module handle yields no path without throwing"
        );
    }

    [TestMethod]
    public void RegistryProbeReadsActiveProcessValuesAndDetectsRedirect()
    {
        var accessor = new FakeRegistryAccessor
        {
            Values =
            [
                new(
                    "SteamClientDll",
                    @"C:\Test\SteamShim.dll",
                    @"C:\Test\steamclient.dll",
                    null
                ),
                new(
                    "SteamClientDll64",
                    @"C:\Test\steamclient64.dll",
                    @"D:\Other\steamclient64.dll",
                    null
                ),
            ],
        };
        var observations = new NativeExposureProbe(accessor).ObserveRegistry();
        Check(
            accessor.SubKeys.Count == 2
                && accessor
                    .SubKeys.All(key => key == @"Software\Valve\Steam\ActiveProcess"),
            "The registry probe opens ActiveProcess in both views"
        );
        Check(
            accessor.Views.Contains(0x0100u) && accessor.Views.Contains(0x0200u),
            "Both WOW64 registry views are queried"
        );
        Check(
            accessor.RequestedValues.Count == 2
                && accessor.RequestedValues.All(values =>
                    values.SequenceEqual(["SteamClientDll", "SteamClientDll64"])
                ),
            "Both Steam client value names are queried"
        );
        Check(
            observations.Count == 2
                && observations.Any(item =>
                    item.ValueName == "SteamClientDll"
                    && item.ApiPath == @"C:\Test\SteamShim.dll"
                    && item.DirectPath == @"C:\Test\steamclient.dll"
                ),
            "Win32 and direct values are read and carried into the observation"
        );

        var redirected = ExposureAudit.EvaluateRegistry(observations);
        Check(
            !redirected.Passed
                && redirected.FailDetail.Contains("Win32 API returned SteamShim path", StringComparison.Ordinal)
                && redirected.FailDetail.Contains("!= direct NtQueryValueKey", StringComparison.Ordinal),
            $"Shim path and API/direct mismatch fail: {redirected.FailDetail}"
        );

        var mismatchAccessor = new FakeRegistryAccessor
        {
            Values =
            [
                new(
                    "SteamClientDll64",
                    @"C:\Test\steamclient64.dll",
                    @"D:\Other\steamclient64.dll",
                    null
                ),
            ],
        };
        var mismatchObservations = new NativeExposureProbe(mismatchAccessor).ObserveRegistry();
        var mismatch = ExposureAudit.EvaluateRegistry(mismatchObservations);
        Check(
            !mismatch.Passed
                && mismatch.FailDetail.Contains("!= direct NtQueryValueKey", StringComparison.Ordinal),
            $"An API/direct path mismatch alone is a finding: {mismatch.FailDetail}"
        );
    }

    [TestMethod]
    public void StrictFailureBlocksAndSerializesWhileOptionalFailureDoesNot()
    {
        var probe = FakeExposureProbe.Clear();
        probe.Hooks = new("detected", "inlineHook:kernel32.dll!LoadLibraryW");
        var strict = RunStrict(probe);
        Check(!strict.Passed && strict.FailedCount == 1, "One detected hook fails strict");

        var files = Development with { Strict = strict };
        Check(!files.Passed && files.Failure == "strict", "Strict failure blocks the demo");
        Check(files.PackageFailure is null, "Strict is not a package failure");
        var report = ExampleReport() with { Integrity = files, Status = "integrityFailed", Strict = strict };
        Check(report.ExitCode == 3, "Strict failure uses the integrity exit code");
        Check(report.Strict is { Passed: false }, "Strict result is retained in the snapshot");

        using var document = JsonDocument.Parse(report.Json());
        var json = document.RootElement;
        Check(
            json.GetProperty("integrity").GetProperty("passed").GetBoolean() == false
                && json.GetProperty("integrity").GetProperty("failure").GetString() == "strict",
            "Integrity reports the strict failure"
        );
        var strictJson = json.GetProperty("strict");
        Check(
            strictJson.GetProperty("passed").GetBoolean() == false
                && strictJson.GetProperty("failedCount").GetInt32() == 1
                && strictJson.GetProperty("checks")[0].GetProperty("name").GetString()
                    == "exposure.client-signature",
            "Strict checks are serialized"
        );
        Check(
            strictJson
                .GetProperty("checks")
                .EnumerateArray()
                .Any(check =>
                    check.GetProperty("name").GetString() == "exposure.hooks"
                    && check.GetProperty("status").GetString() == "failed"
                ),
            "Failed hook check is serialized under strict"
        );

        var optional = new ShimTestResult(
            @"C:\Game\SteamShim.dll",
            @"C:\Game\Data",
            [new ShimCheck("native", "native.vtable", "passed", "All slots")]
        )
        {
            OptionalChecks = strict.Checks.Where(check => check.Category == ExposureAudit.Category).ToArray(),
        };
        Check(
            optional.Passed && optional.FailedCount == 0 && optional.OptionalFailedCount == 1,
            "The same failed exposure stays non-blocking as an optional check"
        );
        var optionalReport = ExampleReport() with { Shim = optional };
        Check(optionalReport.ExitCode == 0, "Optional exposure failure keeps exit code 0");
        using var optionalDocument = JsonDocument.Parse(optionalReport.Json());
        Check(
            !optionalDocument.RootElement.TryGetProperty("strict", out _),
            "Absent strict result is omitted from the JSON"
        );

        var clean = RunStrict(FakeExposureProbe.Clear());
        var passingFiles = Development with { Strict = clean };
        var passingReport = ExampleReport() with { Integrity = passingFiles, Strict = clean };
        Check(
            clean.Passed && passingFiles.Passed && passingFiles.Failure is null,
            "A clean strict profile passes"
        );
        Check(passingReport.ExitCode == 0, "A passing strict profile keeps exit code 0");
        using var passingDocument = JsonDocument.Parse(passingReport.Json());
        var passingJson = passingDocument.RootElement;
        Check(
            passingJson.GetProperty("strict").GetProperty("passed").GetBoolean()
                && passingJson.GetProperty("strict").GetProperty("failedCount").GetInt32() == 0
                && passingJson.GetProperty("integrity").GetProperty("passed").GetBoolean(),
            "Passing strict profile is serialized"
        );

        var skipped = StrictAuditResult.NotRun("integrity failed first (steamApi)");
        var blocked = Development with { SteamApi = "mismatch", Strict = skipped };
        Check(
            !blocked.Passed && blocked.Failure == "steamApi",
            "An earlier integrity failure keeps precedence over a strict not-run result"
        );
        var skippedReport = ExampleReport() with
        {
            Integrity = blocked,
            Status = "integrityFailed",
            Strict = skipped,
        };
        Check(skippedReport.ExitCode == 3, "An integrity failure with strict not-run exits 3");
        using var skippedDocument = JsonDocument.Parse(skippedReport.Json());
        var skippedJson = skippedDocument.RootElement;
        Check(
            skippedJson.GetProperty("integrity").GetProperty("failure").GetString() == "steamApi"
                && skippedJson.GetProperty("strict").GetProperty("passed").GetBoolean() == false
                && skippedJson.GetProperty("strict").GetProperty("checks")[0].GetProperty("name").GetString()
                    == "strict.not-run"
                && skippedJson
                    .GetProperty("strict")
                    .GetProperty("checks")[0]
                    .GetProperty("detail")
                    .GetString()!
                    .Contains("Strict profile not run", StringComparison.Ordinal)
                && skippedJson
                    .GetProperty("strict")
                    .GetProperty("checks")[0]
                    .GetProperty("detail")
                    .GetString()!
                    .Contains("integrity failed first (steamApi)", StringComparison.Ordinal),
            "A strict not-run result explains the earlier integrity failure in the report"
        );
    }
}
