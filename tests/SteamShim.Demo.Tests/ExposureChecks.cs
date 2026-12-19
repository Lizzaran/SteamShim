using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

public sealed partial class DemoTests
{
    private const string TestClientPath = @"C:\Program Files (x86)\Steam\steamclient64.dll";
    private const uint LoadLibraryAsImageResource = 0x00000020;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadLibraryExW(string fileName, nint file, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(nint module);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint GetModuleHandleW(string? moduleName);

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
        public RegistryReadResult Result { get; set; } = RegistryReadResult.Values;
        public string? Error { get; set; }

        public RegistryReadResult Read(
            string subKey,
            uint viewFlags,
            IReadOnlyList<string> valueNames,
            out IReadOnlyList<RegistryRawValue> values,
            out string? error
        )
        {
            SubKeys.Add(subKey);
            Views.Add(viewFlags);
            RequestedValues.Add([.. valueNames]);
            error = Error;
            values =
                Result == RegistryReadResult.Values
                && subKey == @"Software\Valve\Steam\ActiveProcess"
                && viewFlags == 0x0100
                    ? Values
                    : [];
            return Result;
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

    private static readonly string[] AuditCheckNames =
    [
        .. ExposureCheckNames,
        "detection.environment",
        "detection.ini-map",
    ];

    private ExposureAuditResult RunAudit(FakeExposureProbe probe)
    {
        using var session = new SteamSession();
        return ExposureAudit.RunAudit(session, null, probe);
    }

    private void CheckExposureFailure(string expectedName, Action<FakeExposureProbe> configure)
    {
        var probe = FakeExposureProbe.Clear();
        configure(probe);
        var result = RunAudit(probe);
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
    public void DefaultAuditExposesAllSignalNamesAndPassesCleanState()
    {
        var probe = FakeExposureProbe.Clear();
        var result = RunAudit(probe);
        Check(
            result.Passed,
            $"Clean audit state failed: {string.Join(" | ", result.Checks.Where(check => check.Status != "passed").Select(check => $"{check.Name}={check.Detail}"))}"
        );
        Check(
            result.Checks.Select(check => check.Name).SequenceEqual(AuditCheckNames),
            "All exposure and required detection checks are present in the documented order"
        );
        Check(
            result.Checks.All(check =>
                check.Category is ExposureAudit.Category or "detection" && check.Status == "passed"
            ),
            "Every clean check is a passed exposure or detection check"
        );
        Check(
            result.PassedCount == AuditCheckNames.Length && result.FailedCount == 0,
            "Audit summary counts"
        );
        Check(
            ExposureAudit.Definitions.Select(definition => definition.Name).SequenceEqual(ExposureCheckNames)
                && ExposureAudit.Definitions.All(definition => definition.Category == ExposureAudit.Category),
            "The shim-test exposure set contains only exposure checks, not the detection checks"
        );
    }

    [TestMethod]
    public void EvaluatedExposureDefinitionsProduceRequiredShimChecks()
    {
        ShimTestResult Build(FakeExposureProbe probe)
        {
            using var session = new SteamSession();
            var context = new ExposureContext(session, null, probe);
            var required = new List<ShimCheck> { new("native", "native.vtable", "passed", "All slots") };
            required.AddRange(ExposureAudit.EvaluateChecks(ExposureAudit.Definitions, context));
            return new(@"C:\Game\SteamShim.dll", null, [.. required]);
        }

        var clean = Build(FakeExposureProbe.Clear());
        Check(
            clean.Passed
                && clean.Checks.Length == 1 + ExposureAudit.Definitions.Count
                && clean.FailedCount == 0,
            "A clean shim test registers the base check plus every exposure definition"
        );
        Check(
            ExposureAudit.Definitions.All(definition =>
                clean.Checks.Any(check => check.Name == definition.Name && check.Status == "passed")
            ),
            "Every exposure check is a required shim.checks entry"
        );
        Check((ExampleReport() with { Shim = clean }).ExitCode == 0, "A clean shim test keeps exit code 0");

        var hookProbe = FakeExposureProbe.Clear();
        hookProbe.Hooks = new("detected", "inlineHook:kernel32.dll!LoadLibraryW");
        var failed = Build(hookProbe);
        Check(
            !failed.Passed
                && failed.FailedCount == 1
                && failed.Checks.Any(check => check.Name == "exposure.hooks" && check.Status == "failed"),
            "A detected hook is a required failure"
        );
        Check(
            (ExampleReport() with { Shim = failed }).ExitCode == ShimTest.FailureExitCode,
            "A failed exposure check yields shim-test exit code 6"
        );
    }

    [TestMethod]
    public void ExposureEvaluationErrorsNeverLeakExceptionDetails()
    {
        using var session = new SteamSession();
        var context = new ExposureContext(session, null, FakeExposureProbe.Clear());
        var throwing = new ExposureDefinition(ExposureAudit.Category, "exposure.throwing", _ =>
            throw new InvalidOperationException("secret-detail")
        );
        ExposureOutcome outcome = ExposureAudit.EvaluateSafely(throwing, context);
        Check(
            !outcome.Passed
                && outcome.Detail == ExposureAudit.InternalFailureDetail
                && !outcome.Detail.Contains("secret-detail", StringComparison.Ordinal)
                && !outcome.Detail.Contains(nameof(InvalidOperationException), StringComparison.Ordinal),
            "A throwing exposure check becomes a generic internal failure"
        );
    }

    [TestMethod]
    public void AuditDetectsEachExposureVector()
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
        CheckExposureFailure("exposure.registry-redirect", probe =>
            probe.Registry.Add(new("x64", "SteamClientDll64", null, null, null, "RegQueryValueExW=5"))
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
        var result = RunAudit(probe);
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
            RunAudit(heapTable).Passed,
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
            NativeExposureProbe.ReportedPath(partial, (uint)partial.Length, 32768) == "SteamShim.dll",
            "A consistent reported length is converted"
        );
        Check(
            NativeExposureProbe.ReportedPath(partial, (uint)partial.Length + 4096, 32768) == "",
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
                NativeExposureProbe
                    .ModulePathForTesting(kernel)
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

    private static nint MapHiddenFixture(string fileName, out string directory, out string fixture)
    {
        directory = Path.Combine(Path.GetTempPath(), "SteamShim-Hidden-" + Guid.NewGuid().ToString("N"));
        fixture = Path.Combine(directory, fileName);
        Directory.CreateDirectory(directory);
        try
        {
            File.Copy(Path.Combine(Environment.SystemDirectory, "version.dll"), fixture);
            nint image = LoadLibraryExW(fixture, 0, LoadLibraryAsImageResource);
            if (image == 0)
                throw new InvalidOperationException(
                    $"Image-resource fixture mapping failed (error {Marshal.GetLastWin32Error()})."
                );
            return image;
        }
        catch
        {
            DeleteFixtureDirectory(directory);
            throw;
        }
    }

    private static void DeleteFixtureDirectory(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of the temporary fixture.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of the temporary fixture.
        }
    }

    private static nint FixtureEntryPoint(nint image, string fixture)
    {
        byte[] file = File.ReadAllBytes(fixture);
        int pe = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(0x3C));
        int entryRva = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(pe + 24 + 16));
        return image + entryRva;
    }

    [TestMethod]
    public void NativeProbeDetectsMappedHiddenImageFixture()
    {
        nint image = 0;
        string directory = "";
        string fixture = "";
        try
        {
            image = MapHiddenFixture("SteamShim.MappedFixture.dll", out directory, out fixture);
            Check(
                GetModuleHandleW(Path.GetFileName(fixture)) == 0,
                "The image-resource fixture is hidden from the PEB module list"
            );

            var images = new NativeExposureProbe().ObserveImages();
            Check(
                images.Any(item =>
                    string.Equals(
                        Path.GetFileName(item.Path ?? ""),
                        "SteamShim.MappedFixture.dll",
                        StringComparison.OrdinalIgnoreCase
                    ) && item.Summary.Contains("pebVisible=False", StringComparison.OrdinalIgnoreCase)
                ),
                $"The mapped hidden image is reported: {string.Join(" | ", images.Select(item => item.Summary))}"
            );

            var probe = FakeExposureProbe.Clear();
            probe.Images.AddRange(images);
            var result = RunAudit(probe);
            var hiddenImage = result.Checks.FirstOrDefault(item => item.Name == "exposure.hidden-image");
            Check(
                hiddenImage is { Status: "failed" },
                $"The hidden-image check fails for the mapped fixture: {hiddenImage?.Detail}"
            );
        }
        finally
        {
            if (image != 0)
                _ = FreeLibrary(image);
            if (directory.Length != 0)
                DeleteFixtureDirectory(directory);
        }
    }

    [TestMethod]
    public void NativeProbeDetectsHiddenInterfaceFixture()
    {
        nint image = 0;
        nint wrapper = 0;
        nint vtable = 0;
        string directory = "";
        string fixture = "";
        try
        {
            image = MapHiddenFixture("SteamShim.HiddenInterfaceFixture.dll", out directory, out fixture);
            nint code = FixtureEntryPoint(image, fixture);
            wrapper = Marshal.AllocHGlobal(IntPtr.Size);
            vtable = Marshal.AllocHGlobal(IntPtr.Size * 4);
            Marshal.WriteIntPtr(wrapper, vtable);
            for (int slot = 0; slot < 4; slot++)
                Marshal.WriteIntPtr(vtable + slot * IntPtr.Size, code + slot);

            using var session = new SteamSession();
            session.SetInterfacesForTesting(wrapper, 0, 0, 0);
            InterfaceObservation[] observations = [.. new NativeExposureProbe().ObserveInterfaces(session)];
            Check(
                observations.Length == 1 && observations[0].Name == "SteamApps",
                "The fixture wrapper is observed as the SteamApps interface"
            );
            Check(
                observations[0].VtableOrigin is { ModulePath: null },
                "The fixture vtable is heap memory, which the interface check allows for wrappers"
            );
            Check(
                observations[0].MethodOrigins.Length == 4
                    && observations[0]
                        .MethodOrigins.All(origin =>
                            origin.ModulePath is not null
                            && string.Equals(
                                Path.GetFileName(origin.ModulePath),
                                Path.GetFileName(fixture),
                                StringComparison.OrdinalIgnoreCase
                            )
                        ),
                $"Vtable methods resolve to the hidden mapped fixture: {string.Join(" | ", observations[0].MethodOrigins.Select(origin => origin.ModulePath ?? "<null>"))}"
            );
            Check(
                observations[0]
                    .MethodOrigins.All(origin => ExposureAudit.IsShimModulePath(origin.ModulePath)),
                "The hidden fixture methods are classified as shim-module code"
            );

            var probe = FakeExposureProbe.Clear();
            probe.Interfaces.Clear();
            probe.Interfaces.AddRange(observations);
            var result = RunAudit(probe);
            var interfaceOrigin = result.Checks.FirstOrDefault(item =>
                item.Name == "exposure.interface-origin"
            );
            Check(
                interfaceOrigin is { Status: "failed" } failedInterface
                    && failedInterface.Detail?.Contains(
                        Path.GetFileName(fixture),
                        StringComparison.OrdinalIgnoreCase
                    ) == true,
                $"The interface-origin check fails for methods in the hidden fixture: {interfaceOrigin?.Detail}"
            );
        }
        finally
        {
            if (wrapper != 0)
                Marshal.FreeHGlobal(wrapper);
            if (vtable != 0)
                Marshal.FreeHGlobal(vtable);
            if (image != 0)
                _ = FreeLibrary(image);
            if (directory.Length != 0)
                DeleteFixtureDirectory(directory);
        }
    }

    [TestMethod]
    public void NativeProbeDetectsHiddenThreadFixture()
    {
        nint image = 0;
        nint thread = 0;
        string directory = "";
        string fixture = "";
        try
        {
            image = MapHiddenFixture("SteamShim.HiddenThreadFixture.dll", out directory, out fixture);
            nint code = FixtureEntryPoint(image, fixture);
            thread = CreateThread(0, 0, code, 0, CreateSuspended, out uint threadId);
            Check(
                thread != 0,
                $"The hidden-image thread fixture starts suspended (error {Marshal.GetLastWin32Error()})"
            );

            var threads = new NativeExposureProbe().ObserveThreads();
            var observed = threads.FirstOrDefault(item => item.ThreadId == threadId);
            Check(observed is not null, "The suspended fixture thread is enumerated");
            Check(
                observed!.StartModulePath is not null
                    && string.Equals(
                        Path.GetFileName(observed.StartModulePath),
                        Path.GetFileName(fixture),
                        StringComparison.OrdinalIgnoreCase
                    ),
                $"The thread start address is attributed to the hidden mapped fixture: {observed.StartModulePath ?? "<null>"}"
            );
            Check(
                ExposureAudit.IsShimModulePath(observed.StartModulePath),
                "A thread start in the hidden fixture is classified as a shim-owned thread"
            );

            var probe = FakeExposureProbe.Clear();
            probe.Threads.Clear();
            probe.Threads.AddRange(threads);
            var result = RunAudit(probe);
            var overlayThread = result.Checks.FirstOrDefault(item => item.Name == "exposure.overlay-thread");
            Check(
                overlayThread is { Status: "failed" },
                $"The overlay-thread check fails for the hidden fixture thread: {overlayThread?.Detail}"
            );
        }
        finally
        {
            if (thread != 0)
            {
                _ = TerminateThread(thread, 0);
                _ = WaitForSingleObject(thread, 5000);
                _ = CloseHandle(thread);
            }
            if (image != 0)
                _ = FreeLibrary(image);
            if (directory.Length != 0)
                DeleteFixtureDirectory(directory);
        }
    }

    [TestMethod]
    public void RegistryProbeReadsActiveProcessValuesAndDetectsRedirect()
    {
        var accessor = new FakeRegistryAccessor
        {
            Values =
            [
                new("SteamClientDll", @"C:\Test\SteamShim.dll", @"C:\Test\steamclient.dll", null),
                new("SteamClientDll64", @"C:\Test\steamclient64.dll", @"D:\Other\steamclient64.dll", null),
            ],
        };
        var observations = new NativeExposureProbe(accessor).ObserveRegistry();
        Check(
            accessor.SubKeys.Count == 2
                && accessor.SubKeys.All(key => key == @"Software\Valve\Steam\ActiveProcess"),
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
                && redirected.FailDetail.Contains(
                    "Win32 API returned SteamShim path",
                    StringComparison.Ordinal
                )
                && redirected.FailDetail.Contains("!= direct NtQueryValueKey", StringComparison.Ordinal),
            $"Shim path and API/direct mismatch fail: {redirected.FailDetail}"
        );

        var mismatchAccessor = new FakeRegistryAccessor
        {
            Values =
            [
                new("SteamClientDll64", @"C:\Test\steamclient64.dll", @"D:\Other\steamclient64.dll", null),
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
    public void RegistryAuditFailsClosedOnAccessAndQueryErrors()
    {
        var deniedAccessor = new FakeRegistryAccessor
        {
            Result = RegistryReadResult.Error,
            Error = "RegOpenKeyExW=5",
        };
        var deniedObservations = new NativeExposureProbe(deniedAccessor).ObserveRegistry();
        Check(
            deniedObservations.Count == 2
                && deniedObservations.All(observation =>
                    observation.Error == "RegOpenKeyExW=5" && !observation.KeyAbsent
                ),
            "A denied key open is reported for both registry views instead of being skipped"
        );
        var denied = ExposureAudit.EvaluateRegistry(deniedObservations);
        Check(
            !denied.Passed
                && denied.FailDetail.Contains("audit unavailable", StringComparison.Ordinal)
                && denied.FailDetail.Contains("RegOpenKeyExW=5", StringComparison.Ordinal),
            $"A denied key open must fail the check: {denied.FailDetail}"
        );

        var partialAccessor = new FakeRegistryAccessor
        {
            Values = [new("SteamClientDll64", null, null, "RegQueryValueExW=5")],
        };
        var partialObservations = new NativeExposureProbe(partialAccessor).ObserveRegistry();
        Check(
            partialObservations.Count == 1 && partialObservations[0].Error == "RegQueryValueExW=5",
            "A partial query error is carried into the observation"
        );
        var partial = ExposureAudit.EvaluateRegistry(partialObservations);
        Check(
            !partial.Passed && partial.FailDetail.Contains("RegQueryValueExW=5", StringComparison.Ordinal),
            $"A partial query error must fail the check: {partial.FailDetail}"
        );

        var absentAccessor = new FakeRegistryAccessor { Result = RegistryReadResult.KeyAbsent };
        var absentObservations = new NativeExposureProbe(absentAccessor).ObserveRegistry();
        Check(
            absentObservations.Count == 2
                && absentObservations.All(observation => observation.KeyAbsent && observation.Error is null),
            "A missing key is distinguished from an access error"
        );
        var absent = ExposureAudit.EvaluateRegistry(absentObservations);
        Check(
            absent.Passed
                && absent.PassDetail.Contains("absent", StringComparison.Ordinal)
                && absent.PassDetail.Contains("no redirect", StringComparison.Ordinal),
            $"A missing key is the documented clean case: {absent.PassDetail}"
        );

        var emptyAccessor = new FakeRegistryAccessor();
        var emptyObservations = new NativeExposureProbe(emptyAccessor).ObserveRegistry();
        Check(
            emptyObservations.Count == 0 && emptyAccessor.SubKeys.Count == 2,
            "An existing key without Steam client values yields no observations"
        );
        var empty = ExposureAudit.EvaluateRegistry(emptyObservations);
        Check(
            empty.Passed
                && empty.PassDetail.Contains(
                    "no SteamClientDll/SteamClientDll64 values",
                    StringComparison.Ordinal
                ),
            $"An existing key without values is reported distinctly: {empty.PassDetail}"
        );
    }

    [TestMethod]
    public void AuditFailureBlocksAndSerializesInIntegrity()
    {
        var probe = FakeExposureProbe.Clear();
        probe.Hooks = new("detected", "inlineHook:kernel32.dll!LoadLibraryW");
        var audit = RunAudit(probe);
        Check(!audit.Passed && audit.FailedCount == 1, "One detected hook fails the audit");

        var files = Development with { Checks = audit.Checks };
        Check(!files.Passed && files.Failure == "exposure", "Audit failure blocks the demo");
        Check(files.PackageFailure is null, "The audit is not a package failure");
        var report = ExampleReport() with { Integrity = files, Status = "integrityFailed" };
        Check(report.ExitCode == 3, "Audit failure uses the integrity exit code");

        using var document = JsonDocument.Parse(report.Json());
        var json = document.RootElement;
        var integrity = json.GetProperty("integrity");
        var checks = integrity.GetProperty("checks");
        Check(
            integrity.GetProperty("passed").GetBoolean() == false
                && integrity.GetProperty("failure").GetString() == "exposure",
            "Integrity reports the exposure audit failure"
        );
        Check(
            checks.GetArrayLength() == AuditCheckNames.Length
                && checks
                    .EnumerateArray()
                    .Any(check =>
                        check.GetProperty("name").GetString() == "exposure.hooks"
                        && check.GetProperty("status").GetString() == "failed"
                    ),
            "All required audit checks are serialized under integrity.checks"
        );
        Check(!json.TryGetProperty("strict", out _), "There is no separate strict result in the report");

        var clean = RunAudit(FakeExposureProbe.Clear());
        var passingFiles = Development with { Checks = clean.Checks };
        var passingReport = ExampleReport() with { Integrity = passingFiles };
        Check(
            clean.Passed && passingFiles.Passed && passingFiles.Failure is null,
            "A clean exposure audit passes"
        );
        Check(passingReport.ExitCode == 0, "A passing audit keeps exit code 0");
        using var passingDocument = JsonDocument.Parse(passingReport.Json());
        var passingJson = passingDocument.RootElement.GetProperty("integrity");
        Check(
            passingJson.GetProperty("passed").GetBoolean()
                && passingJson.GetProperty("checks").GetArrayLength() == AuditCheckNames.Length
                && passingJson
                    .GetProperty("checks")
                    .EnumerateArray()
                    .All(check => check.GetProperty("status").GetString() == "passed"),
            "Passing audit checks are serialized under integrity.checks"
        );

        var skipped = ExposureAuditResult.NotRun("integrity failed first (steamApi)");
        var blocked = Development with { SteamApi = "mismatch", Checks = skipped.Checks };
        Check(
            !blocked.Passed && blocked.Failure == "steamApi",
            "An earlier integrity failure keeps precedence over an audit not-run result"
        );
        var skippedReport = ExampleReport() with { Integrity = blocked, Status = "integrityFailed" };
        Check(skippedReport.ExitCode == 3, "An integrity failure with audit not-run exits 3");
        using var skippedDocument = JsonDocument.Parse(skippedReport.Json());
        var skippedJson = skippedDocument.RootElement.GetProperty("integrity");
        Check(
            skippedJson.GetProperty("failure").GetString() == "steamApi"
                && skippedJson.GetProperty("checks")[0].GetProperty("name").GetString() == "audit.not-run"
                && skippedJson
                    .GetProperty("checks")[0]
                    .GetProperty("detail")
                    .GetString()!
                    .Contains("Exposure audit not run", StringComparison.Ordinal)
                && skippedJson
                    .GetProperty("checks")[0]
                    .GetProperty("detail")
                    .GetString()!
                    .Contains("integrity failed first (steamApi)", StringComparison.Ordinal)
                && !skippedDocument.RootElement.TryGetProperty("strict", out _),
            "An audit not-run result explains the earlier integrity failure in the report"
        );
    }
}
