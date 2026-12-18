using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using static SteamShim.Demo.SteamApi;

namespace SteamShim.Demo;

internal sealed record ShimCheck(string Category, string Name, string Status, string? Detail = null);

internal sealed record ShimTestResult(string Module, string? DataDirectory, ShimCheck[] Checks)
{
    public bool Passed => Checks.Length > 0 && Checks.All(check => check.Status == "passed");
    public int PassedCount => Checks.Count(check => check.Status == "passed");
    public int FailedCount => Checks.Count(check => check.Status == "failed");
    public ShimCheck[] OptionalChecks { get; init; } = [];
    public int OptionalFailedCount => OptionalChecks.Count(check => check.Status != "passed");
}

// Explicit live checks for the SteamShim Core and Native components. The runner
// calls the real Steamworks flat API through the injected SteamShim module and
// the native SteamShim vtable, then reports every check to the caller.
internal static unsafe class ShimTest
{
    internal const string ModuleName = "SteamShim.dll";
    internal const int FailureExitCode = 6;

    private const int MemCommit = 0x1000;
    private const int MemImage = 0x1000000;
    private const int MemReserve = 0x2000;
    private const int MemRelease = 0x8000;
    private const uint PageReadWrite = 0x04;
    private const uint PageExecuteReadWrite = 0x40;
    private const int MaximumResultBytes = 1 << 20;

    // Pinned ordinals of the shim-contract exports ( tools/internal/finalize_pe.py,
    // tests/SteamShim.Native.Tests/verify_pe.py ). The final x64 image hides
    // those names; x86 keeps them, so the helpers try the name first and fall
    // back to the pinned ordinal.
    private const int FactoryOrdinal = 8;
    private const int AttachOrdinal = 50;
    private const int BootstrapWorkerOrdinal = 51;
    private const int InitializeOrdinal = 52;
    private const int LastErrorOrdinal = 53;
    private const int ResolveExportOrdinal = 54;
    private const int WrapInterfaceOrdinal = 55;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint GetModuleHandleW(string? name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetModuleFileNameW(nint module, StringBuilder path, int count);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint VirtualQuery(nint address, out MemoryBasicInformation buffer, nuint length);

    [DllImport("psapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetMappedFileNameW(nint process, nint address, StringBuilder path, int count);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public nint BaseAddress;
        public nint AllocationBase;
        public uint AllocationProtect;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint VirtualAlloc(nint address, nuint size, uint allocationType, uint protection);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFree(nint address, nuint size, uint freeType);

    [DllImport("ucrtbase.dll", EntryPoint = "free", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FreeCrt(nint block);

    internal static bool WaitForModule(int milliseconds)
    {
        long deadline = Environment.TickCount64 + milliseconds;
        while (true)
        {
            if (GetModuleHandleW(ModuleName) != 0)
                return true;
            if (Environment.TickCount64 >= deadline)
                return false;
            Thread.Sleep(25);
        }
    }

    internal static ShimTestResult NotRun(string reason) =>
        new("", null, [new ShimCheck("setup", "setup.integrity", "failed", reason)]);

    internal static void TraceStartup(string message)
    {
        string? tracePath = Environment.GetEnvironmentVariable("SHIM_TEST_LOG");
        if (string.IsNullOrEmpty(tracePath))
            return;
        try
        {
            File.AppendAllText(tracePath, $"[{DateTime.Now:HH:mm:ss.fff}] startup: {message}\n");
        }
        catch
        {
            // Diagnostics must never change the test result.
        }
    }

    internal static ShimTestResult Run(
        SteamSession session,
        RuntimeProtection? runtime = null,
        bool compatibility = false
    ) => new Runner(session, runtime, compatibility).Run();

    private sealed unsafe class Runner
    {
        private readonly SteamSession session;
        private readonly RuntimeProtection? runtime;
        private readonly bool compatibility;
        private readonly List<ShimCheck> checks = [];
        private readonly List<ShimCheck> optionalChecks = [];
        private readonly Dictionary<ulong, ApiCallResult> callResults = [];
        private readonly HashSet<int> events = [];
        private readonly int processId = Environment.ProcessId;
        private readonly string? tracePath = Environment.GetEnvironmentVariable("SHIM_TEST_LOG");
        private nint module;

        // SteamShim() returns the API object; its first pointer is the 15-slot method table.
        private nint vtable;
        private nint methods;
        private string modulePath = "";
        private string? dataDirectory;
        private uint realAppId;
        private ulong leaderboard;
        private bool fixtureEnabled;
        private bool steamReady;
        private int apiCallCompletions;
        private int apiCallMismatches;

        public Runner(SteamSession session, RuntimeProtection? runtime, bool compatibility)
        {
            this.session = session;
            this.runtime = runtime;
            this.compatibility = compatibility;
        }

        public ShimTestResult Run()
        {
            Trace("ShimTest start");
            module = GetModuleHandleW(ModuleName);
            if (module == 0)
            {
                // HideModule unlinks the module from the PEB loader lists but
                // leaves the mapped image in place. Resolve its base from the
                // mapped IMAGE regions so the explicit test path still works.
                module = FindMappedModule(ModuleName);
                if (module != 0)
                    Trace("Module resolved from mapped IMAGE regions (hidden from PEB).");
            }
            if (module == 0)
            {
                Fail(
                    "setup",
                    "setup.module",
                    "SteamShim.dll is not loaded; start the demo through SteamShim.Loader with --shim-test."
                );
                return Finish();
            }

            modulePath = ReadModulePath(module);
            if (modulePath.Length == 0)
                modulePath = Path.Combine(AppContext.BaseDirectory, ModuleName);
            Trace($"Module: {modulePath}");
            string appDirectory = Path.GetFullPath(AppContext.BaseDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string moduleDirectory = Path.GetDirectoryName(Path.GetFullPath(modulePath)) ?? "";
            bool inAppDirectory = string.Equals(
                moduleDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                appDirectory,
                StringComparison.OrdinalIgnoreCase
            );
            Add(
                "setup",
                "setup.module",
                inAppDirectory,
                modulePath,
                $"Expected SteamShim.dll in the application folder {appDirectory}, found '{modulePath}'."
            );
            if (!inAppDirectory)
                return Finish();

            (string Name, int Ordinal)[] requiredExports =
            [
                ("SteamShim", FactoryOrdinal),
                ("SteamShim_Attach", AttachOrdinal),
                ("SteamShim_BootstrapWorker", BootstrapWorkerOrdinal),
                ("SteamShim_Initialize", InitializeOrdinal),
                ("SteamShim_WrapInterface", WrapInterfaceOrdinal),
                ("SteamShim_LastError", LastErrorOrdinal),
                ("SteamShim_ResolveExport", ResolveExportOrdinal),
                ("Steam_BGetCallback", 0),
                ("Steam_FreeLastCallback", 0),
                ("Steam_GetAPICallResult", 0),
                ("CreateInterface", 0),
            ];
            string[] missingExports = requiredExports
                .Where(export =>
                    export.Ordinal == 0
                        ? !TryExport(export.Name, out _)
                        : !TryExportContract(export.Name, export.Ordinal, out _)
                )
                .Select(export => export.Name)
                .ToArray();
            Add(
                "native",
                "native.exports",
                missingExports.Length == 0,
                "All required native exports are present",
                $"Missing exports: {string.Join(", ", missingExports)}"
            );
            if (!TryExportContract("SteamShim", FactoryOrdinal, out nint shimExport))
                return Finish();

            if (TryExportContract("SteamShim_Attach", AttachOrdinal, out nint attachExport))
            {
                byte attached = ((delegate* unmanaged[Cdecl]<nint, byte>)attachExport)(module);
                Trace($"SteamShim_Attach -> {attached}");
                Add(
                    "native",
                    "native.attach",
                    attached != 0,
                    "SteamShim_Attach returned 1",
                    $"SteamShim_Attach returned {attached}"
                );
            }
            else
            {
                Fail("native", "native.attach", "SteamShim_Attach is not exported");
            }

            vtable = ((delegate* unmanaged[Cdecl]<nint>)shimExport)();
            methods = vtable == 0 ? 0 : Marshal.ReadIntPtr(vtable, 0);
            Trace($"SteamShim -> 0x{vtable:X}, methods 0x{methods:X}");
            bool vtableOkay =
                vtable != 0
                && methods != 0
                && Enumerable.Range(0, 15).All(index => ((nint*)methods)[index] != 0);
            Add(
                "native",
                "native.vtable",
                vtableOkay,
                "All 15 SteamShim vtable slots are populated",
                "SteamShim() returned null or a vtable slot is zero"
            );
            if (!vtableOkay)
                return Finish();

            fixtureEnabled = ConfigFlag("ShimTest", "Enable");
            Add(
                "setup",
                "setup.fixture",
                fixtureEnabled,
                "[ShimTest] Enable=true",
                "[ShimTest] Enable is not true; refusing to modify Steam data"
            );
            steamReady = session.SteamReady;
            Add(
                "setup",
                "setup.steam",
                steamReady,
                "Steam session is initialized",
                $"Steam session is not initialized (status: {session.Status})"
            );

            RunNativeChecks();
            RunDetectionChecks();
            RunExposureChecks();
            if (fixtureEnabled && steamReady)
            {
                RunCategory("apps", AppsChecks);
                RunCategory("appticket", AppTicketChecks);
                RunCategory("storage", StorageChecks);
                RunCategory("stats", StatsChecks);
                RunCategory("inventory", InventoryChecks);
                RunCategory("workshop", WorkshopChecks);
                RunCategory("callbacks", CallbackChecks);
            }

            return Finish();
        }

        private ShimTestResult Finish() =>
            new(modulePath, dataDirectory, [.. checks]) { OptionalChecks = [.. optionalChecks] };

        private void RunCategory(string category, Action action)
        {
            Trace($"{category}: start");
            try
            {
                action();
                Trace($"{category}: done");
            }
            catch (Exception error)
            {
                Fail(category, $"{category}.exception", Describe(error));
            }
        }

        private void Test(string category, string name, Action action)
        {
            Trace($"{category}:{name}: start");
            try
            {
                action();
                Trace($"{category}:{name}: done");
            }
            catch (Exception error)
            {
                Fail(category, name, Describe(error));
            }
        }

        private void TestOptional(string category, string name, Action action)
        {
            Trace($"{category}:{name}: start");
            try
            {
                action();
                Trace($"{category}:{name}: done");
            }
            catch (Exception error)
            {
                Trace($"{category}:{name}: error {error}");
                AddOptional(category, name, false, "", "Check could not be evaluated (internal error).");
            }
        }

        private static string Describe(Exception error) => $"{error.GetType().Name}: {error.Message}";

        private void Trace(string message)
        {
            if (string.IsNullOrEmpty(tracePath))
                return;
            try
            {
                File.AppendAllText(tracePath, $"[{DateTime.Now:HH:mm:ss.fff}] {message}\n");
            }
            catch
            {
                // Diagnostics must never change the test result.
            }
        }

        private void Add(string category, string name, bool condition, string passDetail, string failDetail)
        {
            Trace(
                $"{category}/{name}: {(condition ? "passed" : "failed")} {(condition ? passDetail : failDetail)}"
            );
            checks.Add(
                new(category, name, condition ? "passed" : "failed", condition ? passDetail : failDetail)
            );
        }

        private void AddOptional(
            string category,
            string name,
            bool condition,
            string passDetail,
            string failDetail
        )
        {
            string status = condition ? "passed" : "failed";
            string detail = condition ? passDetail : failDetail;
            Trace($"{category}/{name}: {status} {detail}");
            optionalChecks.Add(new(category, name, status, detail));
        }

        private void Pass(string category, string name, string? detail = null) =>
            AddCheck(new(category, name, "passed", detail));

        private void Fail(string category, string name, string? detail = null) =>
            AddCheck(new(category, name, "failed", detail));

        private void AddCheck(ShimCheck check)
        {
            Trace($"{check.Category}/{check.Name}: {check.Status} {check.Detail}");
            checks.Add(check);
        }

        private static string ReadModulePath(nint module)
        {
            var path = new StringBuilder(32768);
            uint length = GetModuleFileNameW(module, path, path.Capacity);
            return length is > 0 and < 32768 ? path.ToString() : "";
        }

        private static nint FindMappedModule(string moduleName)
        {
            nint address = 0;
            nint lastImageBase = 0;
            while (true)
            {
                if (
                    VirtualQuery(
                        address,
                        out MemoryBasicInformation info,
                        (nuint)Marshal.SizeOf<MemoryBasicInformation>()
                    ) == 0
                )
                    break;

                if (
                    info.Type == MemImage
                    && info.State == MemCommit
                    && info.AllocationBase != 0
                    && info.AllocationBase != lastImageBase
                )
                {
                    lastImageBase = info.AllocationBase;
                    var path = new StringBuilder(1024);
                    if (
                        GetMappedFileNameW(
                            NativeWindows.GetCurrentProcess(),
                            info.BaseAddress,
                            path,
                            path.Capacity
                        ) > 0
                        && string.Equals(
                            Path.GetFileName(path.ToString()),
                            moduleName,
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                        return info.AllocationBase;
                }

                nuint next = (nuint)info.BaseAddress + info.RegionSize;
                if (next <= (nuint)address)
                    break;
                address = (nint)next;
            }
            return 0;
        }

        private bool TryExport(string name, out nint address) =>
            NativeLibrary.TryGetExport(module, name, out address);

        private bool TryExportContract(string name, int ordinal, out nint address)
        {
            if (TryExport(name, out address))
                return true;
            address = NativeWindows.GetProcAddressOrdinal(module, (nint)ordinal);
            return address != 0;
        }

        private string? ConfigString(string section, string key)
        {
            nint sectionPointer = Marshal.StringToCoTaskMemUTF8(section);
            nint keyPointer = Marshal.StringToCoTaskMemUTF8(key);
            nint result = 0;
            try
            {
                result = ((delegate* unmanaged[Cdecl]<nint, nint, nint, nint>)((nint*)methods)[1])(
                    vtable,
                    sectionPointer,
                    keyPointer
                );
            }
            finally
            {
                Marshal.FreeCoTaskMem(sectionPointer);
                Marshal.FreeCoTaskMem(keyPointer);
            }

            if (result == 0)
                return null;
            try
            {
                return Marshal.PtrToStringUTF8(result);
            }
            finally
            {
                FreeCrt(result);
            }
        }

        private bool ConfigFlag(string section, string key)
        {
            nint sectionPointer = Marshal.StringToCoTaskMemUTF8(section);
            nint keyPointer = Marshal.StringToCoTaskMemUTF8(key);
            try
            {
                return ((delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)((nint*)methods)[2])(
                        vtable,
                        sectionPointer,
                        keyPointer
                    ) != 0;
            }
            finally
            {
                Marshal.FreeCoTaskMem(sectionPointer);
                Marshal.FreeCoTaskMem(keyPointer);
            }
        }

        private string? TestValue(string key)
        {
            string? value = ConfigString("ShimTest", key);
            return string.IsNullOrEmpty(value) ? null : value;
        }

        private int? TestInt(string key) =>
            int.TryParse(TestValue(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
                ? value
                : null;

        private ulong? TestUlong(string key) =>
            ulong.TryParse(TestValue(key), NumberStyles.None, CultureInfo.InvariantCulture, out ulong value)
                ? value
                : null;

        private void RunNativeChecks()
        {
            Test("native", "native.initialize", InitializeGuard);
            Test("native", "native.config-string", ConfigStringCheck);
            Test("native", "native.config-flag", ConfigFlagCheck);
            Test("native", "native.convert-utf8", ConvertUtf8Check);
            Test("native", "native.data-directory", DataDirectoryCheck);
            Test("native", "native.module-range", ModuleRangeCheck);
            Test("native", "native.memory-write", MemoryWriteCheck);
            Test("native", "native.hook", HookCheck);
            Test("native", "native.hide-module-guard", HideModuleGuard);
            Test("native", "native.resolve-export", ResolveExportCheck);
            Test("native", "native.steam-id", SteamIdCheck);
            Test("native", "native.persona", PersonaCheck);
            Test("native", "native.generic-interface", GenericInterfaceCheck);
        }

        private void RunDetectionChecks()
        {
            Test("detection", "detection.environment", EnvironmentDetectionCheck);
            Test("detection", "detection.ini-map", IniMapDetectionCheck);
        }

        private void EnvironmentDetectionCheck()
        {
            var markers = new List<string>();
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STEAMSHIM_READY_EVENT")))
                markers.Add("STEAMSHIM_READY_EVENT");
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STEAMSHIM_EARLY_CLOAK")))
                markers.Add("STEAMSHIM_EARLY_CLOAK");
            if (
                ConfigFlag("Misc", "HideModule")
                && !string.IsNullOrEmpty(
                    Environment.GetEnvironmentVariable(IniMapDetection.EnvironmentVariable)
                )
            )
                markers.Add(IniMapDetection.EnvironmentVariable);

            NamedObjectScan events = NamedObjectProbe.FindEvents("");
            string namedEvents = events.Names.Length == 0 ? "none" : string.Join(", ", events.Names);
            string environmentMarkers = markers.Count == 0 ? "none" : string.Join(", ", markers);
            string detail = $"environmentMarkers=[{environmentMarkers}], namedEvents=[{namedEvents}]";
            if (!string.IsNullOrEmpty(events.Error))
                detail += $", probeError={events.Error}";
            Add(
                "detection",
                "detection.environment",
                markers.Count == 0 && events.Names.Length == 0 && string.IsNullOrEmpty(events.Error),
                $"No loader handshake markers or SteamShim-named events are visible: {detail}.",
                $"Loader handshake markers or SteamShim-named events are visible: {detail}."
            );
        }

        private void IniMapDetectionCheck()
        {
            bool hideModule = ConfigFlag("Misc", "HideModule");
            IniMapExposure exposure = IniMapDetection.Inspect();
            if (hideModule)
            {
                string hiddenSections =
                    exposure.Sections.Length == 0 ? "none" : string.Join(", ", exposure.Sections);
                string hiddenDetail =
                    $"HideModule=true: environmentConfigured={exposure.Configured}, "
                    + $"sections=[{hiddenSections}]";
                if (!string.IsNullOrEmpty(exposure.Error))
                    hiddenDetail += $", probeError={exposure.Error}";
                Add(
                    "detection",
                    "detection.ini-map",
                    !exposure.Configured
                        && exposure.Sections.Length == 0
                        && string.IsNullOrEmpty(exposure.Error),
                    $"The configuration mapping is hidden from the game: {hiddenDetail}.",
                    $"HideModule=true, but the configuration mapping is still discoverable: {hiddenDetail}."
                );
                return;
            }

            if (!exposure.Configured)
            {
                Pass(
                    "detection",
                    "detection.ini-map",
                    "No named in-memory configuration mapping is configured."
                );
                return;
            }

            string sections = exposure.Sections.Length == 0 ? "none" : string.Join(", ", exposure.Sections);
            string detail =
                $"STEAMSHIM_INI_MAP='{exposure.MapName}', namedSection={exposure.SectionVisible}, "
                + $"openable={exposure.Openable}, sections=[{sections}]";
            if (!string.IsNullOrEmpty(exposure.Error))
                detail += $", probeError={exposure.Error}";
            Add(
                "detection",
                "detection.ini-map",
                exposure.SectionVisible && exposure.Openable,
                $"The game can detect the named configuration mapping: {detail}",
                $"The configured named mapping is not fully detectable: {detail}"
            );
        }

        private void RunExposureChecks()
        {
            bool hideModule = ConfigFlag("Misc", "HideModule");
            var context = new ExposureContext(session, runtime, new NativeExposureProbe());
            foreach (var definition in ExposureAudit.Definitions)
            {
                ExposureDefinition check = definition;
                string category = check.Category;
                string name = check.Name;
                if (ExposureAudit.IsRequiredWithCompatibility(name, hideModule, compatibility))
                {
                    Test(category, name, () =>
                    {
                        ExposureOutcome outcome = ExposureAudit.EvaluateSafely(check, context);
                        Add(category, name, outcome.Passed, outcome.PassDetail, outcome.FailDetail);
                    });
                }
                else
                {
                    TestOptional(category, name, () =>
                    {
                        ExposureOutcome outcome = ExposureAudit.EvaluateSafely(check, context);
                        AddOptional(category, name, outcome.Passed, outcome.PassDetail, outcome.FailDetail);
                    });
                }
            }
        }

        private void InitializeGuard()
        {
            if (
                !TryExportContract("SteamShim_Initialize", InitializeOrdinal, out nint initialize)
                || !TryExportContract("SteamShim_LastError", LastErrorOrdinal, out nint lastError)
            )
            {
                Fail(
                    "native",
                    "native.initialize",
                    "SteamShim_Initialize or SteamShim_LastError is not exported"
                );
                return;
            }

            byte result = ((delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)initialize)(0, 0, 0);
            nint errorPointer = ((delegate* unmanaged[Cdecl]<nint>)lastError)();
            string message = ReadUtf8(errorPointer);
            Add(
                "native",
                "native.initialize",
                result == 0 && message.Contains("Already initialized", StringComparison.OrdinalIgnoreCase),
                $"SteamShim_Initialize returned 0; LastError='{message}'",
                $"SteamShim_Initialize returned {result}; LastError='{message}'"
            );
        }

        private void ConfigStringCheck()
        {
            string? value = ConfigString("Main", "RealAppId");
            Add(
                "native",
                "native.config-string",
                uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out uint id) && id > 0,
                $"[Main] RealAppId={value}",
                $"[Main] RealAppId is missing or invalid ('{value}')"
            );
        }

        private void ConfigFlagCheck()
        {
            bool on = ConfigFlag("ShimTest", "FlagOn");
            bool off = ConfigFlag("ShimTest", "FlagOff");
            Add(
                "native",
                "native.config-flag",
                on && !off,
                "[ShimTest] FlagOn=true, FlagOff=false",
                $"[ShimTest] FlagOn={on}, FlagOff={off}"
            );
        }

        private void ConvertUtf8Check()
        {
            const string Sample = "SteamShim Ω";
            nint input = Marshal.StringToCoTaskMemUTF8(Sample);
            nint output = 0;
            try
            {
                var convert = (delegate* unmanaged[Cdecl]<nint, nint, nint>)((nint*)methods)[0];
                output = convert(vtable, input);
                string? value = output == 0 ? null : Marshal.PtrToStringUni(output);
                nint nullResult = convert(vtable, 0);
                Add(
                    "native",
                    "native.convert-utf8",
                    value == Sample && nullResult == 0,
                    $"Round-tripped '{Sample}' and accepted a null input",
                    $"Converted value='{value}', null input result=0x{nullResult:X}"
                );
            }
            finally
            {
                if (output != 0)
                    FreeCrt(output);
                Marshal.FreeCoTaskMem(input);
            }
        }

        private void DataDirectoryCheck()
        {
            nint pointer = ((delegate* unmanaged[Cdecl]<nint, nint>)((nint*)methods)[14])(vtable);
            string? value = null;
            if (pointer != 0)
            {
                try
                {
                    value = Marshal.PtrToStringUTF8(pointer);
                }
                finally
                {
                    FreeCrt(pointer);
                }
            }

            dataDirectory = value;
            Add(
                "native",
                "native.data-directory",
                !string.IsNullOrWhiteSpace(value) && Directory.Exists(value),
                value ?? "",
                $"GetDataDirectory returned '{value ?? "<null>"}', which does not exist"
            );
        }

        private void ModuleRangeCheck()
        {
            nint name = Marshal.StringToCoTaskMemUTF8("kernel32.dll");
            nint mask = Marshal.StringToCoTaskMemUTF8("XX");
            nint range = 0;
            byte[] mz = [(byte)'M', (byte)'Z'];
            try
            {
                range = ((delegate* unmanaged[Cdecl]<nint, nint, nint>)((nint*)methods)[7])(vtable, name);
                if (range == 0)
                {
                    Fail("native", "native.module-range", "GetModuleRange('kernel32.dll') returned null");
                    return;
                }

                nint start = Marshal.ReadIntPtr(range, 0);
                nint end = Marshal.ReadIntPtr(range, IntPtr.Size);
                fixed (byte* pattern = mz)
                {
                    nint found = (
                        (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint>)((nint*)methods)[8]
                    )(vtable, range, (nint)pattern, mask);
                    Add(
                        "native",
                        "native.module-range",
                        start != 0 && end > start && found == start,
                        $"kernel32.dll range 0x{start:X}-0x{end:X}; MZ found at the module base",
                        $"kernel32.dll range 0x{start:X}-0x{end:X}; MZ search returned 0x{found:X}"
                    );
                }
            }
            finally
            {
                if (range != 0)
                    FreeCrt(range);
                Marshal.FreeCoTaskMem(name);
                Marshal.FreeCoTaskMem(mask);
            }
        }

        private void MemoryWriteCheck()
        {
            nint target = VirtualAlloc(0, 4096, MemCommit | MemReserve, PageReadWrite);
            if (target == 0)
            {
                Fail("native", "native.memory-write", "VirtualAlloc failed");
                return;
            }

            nint range = (nint)NativeMemory.AllocZeroed((nuint)(2 * IntPtr.Size + 8));
            // FillMemory/CopyMemory only write inside the caller-supplied
            // NativeModuleRange. Point it at the scratch VirtualAlloc buffer.
            Marshal.WriteIntPtr(range, 0, target);
            Marshal.WriteIntPtr(range, IntPtr.Size, target + 4096);
            byte[] source = [0x10, 0x20, 0x30, 0x40];
            try
            {
                byte filled = (
                    (delegate* unmanaged[Cdecl]<nint, nint, nint, byte, nuint, byte>)((nint*)methods)[9]
                )(vtable, range, target, 0xAB, 8);
                bool fillOkay =
                    filled != 0
                    && Enumerable.Range(0, 8).All(index => Marshal.ReadByte(target, index) == 0xAB);
                fixed (byte* sourcePointer = source)
                {
                    byte copied = (
                        (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nuint, byte>)((nint*)methods)[10]
                    )(vtable, range, target, (nint)sourcePointer, (nuint)source.Length);
                    bool copyOkay =
                        copied != 0
                        && Enumerable
                            .Range(0, source.Length)
                            .All(index => Marshal.ReadByte(target, index) == source[index]);
                    Add(
                        "native",
                        "native.memory-write",
                        fillOkay && copyOkay,
                        "FillMemory and CopyMemory changed the target buffer",
                        $"FillMemory result={filled}, CopyMemory result={copied}"
                    );
                }
            }
            finally
            {
                NativeMemory.Free((void*)range);
                VirtualFree(target, 0, MemRelease);
            }
        }

        private void HookCheck()
        {
            nint target = VirtualAlloc(0, 4096, MemCommit | MemReserve, PageExecuteReadWrite);
            nint detour = VirtualAlloc(0, 4096, MemCommit | MemReserve, PageExecuteReadWrite);
            if (target == 0 || detour == 0)
            {
                if (target != 0)
                    VirtualFree(target, 0, MemRelease);
                if (detour != 0)
                    VirtualFree(detour, 0, MemRelease);
                Fail("native", "native.hook", "VirtualAlloc failed for the hook stubs");
                return;
            }

            nint original = 0;
            bool created = false;
            bool removed = false;
            byte[] before = new byte[16];
            byte[] after = new byte[16];
            byte[] restored = new byte[16];
            // The stubs live outside a CFG-registered module, so the test verifies
            // the installed/removed patch instead of executing an unregistered target.
            try
            {
                Marshal.Copy([0xB8, 0x01, 0x00, 0x00, 0x00, 0xC3], 0, target, 6);
                Marshal.Copy([0xB8, 0x02, 0x00, 0x00, 0x00, 0xC3], 0, detour, 6);
                Marshal.Copy(target, before, 0, before.Length);
                Trace("native.hook: creating hook");
                created =
                    ((delegate* unmanaged[Cdecl]<nint, nint, nint, nint, byte>)((nint*)methods)[11])(
                        vtable,
                        target,
                        detour,
                        (nint)(&original)
                    ) != 0;
                Trace($"native.hook: create -> {created}; original=0x{original:X}");
                if (created)
                {
                    Marshal.Copy(target, after, 0, after.Length);
                    Trace("native.hook: removing hook");
                    removed =
                        ((delegate* unmanaged[Cdecl]<nint, nint, byte>)((nint*)methods)[12])(vtable, target)
                        != 0;
                    Trace($"native.hook: remove -> {removed}");
                    Marshal.Copy(target, restored, 0, restored.Length);
                }

                bool changed = false;
                bool restoredBytes = true;
                for (int index = 0; index < before.Length; index++)
                {
                    changed |= before[index] != after[index];
                    restoredBytes &= restored[index] == before[index];
                }
                Add(
                    "native",
                    "native.hook",
                    created && original != 0 && changed && removed && restoredBytes,
                    "CreateNativeHook patched the target and RemoveNativeHook restored the original bytes",
                    $"created={created}, original=0x{original:X}, changed={changed}, removed={removed}, restored={restoredBytes}"
                );
            }
            finally
            {
                if (created && !removed)
                {
                    _ = ((delegate* unmanaged[Cdecl]<nint, nint, byte>)((nint*)methods)[12])(vtable, target);
                }

                VirtualFree(target, 0, MemRelease);
                VirtualFree(detour, 0, MemRelease);
            }
        }

        private void HideModuleGuard()
        {
            byte result = ((delegate* unmanaged[Cdecl]<nint, nint, byte>)((nint*)methods)[6])(vtable, 0);
            Add(
                "native",
                "native.hide-module-guard",
                result == 0,
                "HideModule(null) returned 0",
                $"HideModule(null) returned {result}"
            );
        }

        private void ResolveExportCheck()
        {
            if (!TryExportContract("SteamShim_ResolveExport", ResolveExportOrdinal, out nint resolve))
            {
                Fail("native", "native.resolve-export", "SteamShim_ResolveExport is not exported");
                return;
            }

            nint name = Marshal.StringToCoTaskMemUTF8("CreateInterface");
            try
            {
                nint address = ((delegate* unmanaged[Cdecl]<nint, nint>)resolve)(name);
                Add(
                    "native",
                    "native.resolve-export",
                    address != 0,
                    "SteamShim_ResolveExport('CreateInterface') returned an address",
                    "SteamShim_ResolveExport('CreateInterface') returned null"
                );
            }
            finally
            {
                Marshal.FreeCoTaskMem(name);
            }
        }

        private void SteamIdCheck()
        {
            if (!steamReady)
            {
                Fail("native", "native.steam-id", "Steam session is not initialized");
                return;
            }

            ulong real = SteamAPI_ISteamUser_GetSteamID(session.User);
            ulong nativeId = ((delegate* unmanaged[Cdecl]<nint, ulong>)((nint*)methods)[3])(vtable);
            nint stringPointer = ((delegate* unmanaged[Cdecl]<nint, nint>)((nint*)methods)[4])(vtable);
            string value = "";
            try
            {
                if (stringPointer != 0)
                    value = Marshal.PtrToStringUTF8(stringPointer) ?? "";
            }
            finally
            {
                if (stringPointer != 0)
                    FreeCrt(stringPointer);
            }

            Add(
                "native",
                "native.steam-id",
                real != 0 && nativeId == real && value == real.ToString("D", CultureInfo.InvariantCulture),
                $"SteamID {value}",
                $"GetSteamID={real}, SteamShim={nativeId}, string='{value}'"
            );
        }

        private void PersonaCheck()
        {
            if (!steamReady)
            {
                Fail("native", "native.persona", "Steam session is not initialized");
                return;
            }

            string real = ReadUtf8(SteamAPI_ISteamFriends_GetPersonaName(session.Friends));
            nint pointer = ((delegate* unmanaged[Cdecl]<nint, nint>)((nint*)methods)[5])(vtable);
            string value = "";
            try
            {
                if (pointer != 0)
                    value = Marshal.PtrToStringUTF8(pointer) ?? "";
            }
            finally
            {
                if (pointer != 0)
                    FreeCrt(pointer);
            }

            Add(
                "native",
                "native.persona",
                real.Length != 0 && value == real,
                value,
                $"GetPersonaName='{real}', SteamShim='{value}'"
            );
        }

        private void GenericInterfaceCheck()
        {
            if (!steamReady)
            {
                Fail("native", "native.generic-interface", "Steam session is not initialized");
                return;
            }

            nint version = Marshal.StringToCoTaskMemUTF8("SteamUtils011");
            try
            {
                nint result = ((delegate* unmanaged[Cdecl]<nint, nint, byte, nint>)((nint*)methods)[13])(
                    vtable,
                    version,
                    0
                );
                Add(
                    "native",
                    "native.generic-interface",
                    result != 0,
                    "GetGenericSteamInterface('SteamUtils011') returned an interface",
                    "GetGenericSteamInterface('SteamUtils011') returned null"
                );
            }
            finally
            {
                Marshal.FreeCoTaskMem(version);
            }
        }

        private void AppsChecks()
        {
            nint apps = session.Apps;
            nint utils = session.Utils;
            string? realText = ConfigString("Main", "RealAppId");
            string? buildText = ConfigString("Main", "BuildId");
            string? languageText = ConfigString("Main", "Language");
            bool realParsed = uint.TryParse(
                realText,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out realAppId
            );

            uint appId = SteamAPI_ISteamUtils_GetAppID(utils);
            Add(
                "apps",
                "apps.app-id",
                realParsed && appId == realAppId,
                $"GetAppID={appId}",
                $"GetAppID={appId}, expected [Main] RealAppId={realAppId}"
            );

            int buildId = SteamAPI_ISteamApps_GetAppBuildId(apps);
            bool buildExpected = int.TryParse(
                buildText,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out int expectedBuild
            );
            Add(
                "apps",
                "apps.build-id",
                buildExpected && buildId == expectedBuild,
                $"GetAppBuildId={buildId}",
                $"GetAppBuildId={buildId}, expected [Main] BuildId={buildText}"
            );

            string language = ReadUtf8(SteamAPI_ISteamApps_GetCurrentGameLanguage(apps));
            Add(
                "apps",
                "apps.language",
                languageText is not null && language == languageText,
                $"GetCurrentGameLanguage={language}",
                $"GetCurrentGameLanguage='{language}', expected [Main] Language='{languageText}'"
            );

            Add(
                "apps",
                "apps.subscribed",
                SteamAPI_ISteamApps_BIsSubscribed(apps) != 0,
                "BIsSubscribed=true",
                "BIsSubscribed=false"
            );
            Add(
                "apps",
                "apps.real-app",
                realAppId != 0
                    && SteamAPI_ISteamApps_BIsSubscribedApp(apps, realAppId) != 0
                    && SteamAPI_ISteamApps_BIsDlcInstalled(apps, realAppId) != 0,
                $"RealAppId {realAppId} is owned",
                $"RealAppId {realAppId} is not reported as owned/installed"
            );

            bool unlockAll = ConfigFlag("Main", "UnlockAllDLC");
            const uint unownedId = 0x7FFFFFFF;
            bool unownedSubscribed = SteamAPI_ISteamApps_BIsSubscribedApp(apps, unownedId) != 0;
            bool unownedInstalled = SteamAPI_ISteamApps_BIsDlcInstalled(apps, unownedId) != 0;
            Add(
                "apps",
                "apps.unowned",
                unlockAll ? unownedSubscribed && unownedInstalled : !unownedSubscribed && !unownedInstalled,
                $"UnlockAllDLC={unlockAll}; unowned subscription={unownedSubscribed}, installed={unownedInstalled}",
                $"UnlockAllDLC={unlockAll}; unowned subscription={unownedSubscribed}, installed={unownedInstalled}"
            );

            int dlcCount = SteamAPI_ISteamApps_GetDLCCount(apps);
            int? expectedDlcCount = TestInt("DlcCount");
            Add(
                "apps",
                "apps.dlc-count",
                expectedDlcCount is not null && dlcCount == expectedDlcCount.Value,
                $"GetDLCCount={dlcCount}",
                $"GetDLCCount={dlcCount}, expected [ShimTest] DlcCount='{expectedDlcCount}'"
            );

            bool foundDlc = false;
            string dlcName = "";
            byte available = 0;
            Span<byte> nameBuffer = stackalloc byte[256];
            for (int index = 0; index < dlcCount; index++)
            {
                if (
                    SteamAPI_ISteamApps_BGetDLCDataByIndex(
                        apps,
                        index,
                        out uint id,
                        out available,
                        nameBuffer,
                        nameBuffer.Length
                    ) != 0
                    && id == Product.DlcId
                )
                {
                    foundDlc = true;
                    dlcName = ReadUtf8(nameBuffer);
                    break;
                }
            }

            string? expectedDlcName = ConfigString(
                "DLC",
                Product.DlcId.ToString(CultureInfo.InvariantCulture)
            );
            bool dlcSubscribed = SteamAPI_ISteamApps_BIsSubscribedApp(apps, Product.DlcId) != 0;
            bool dlcInstalled = SteamAPI_ISteamApps_BIsDlcInstalled(apps, Product.DlcId) != 0;
            Add(
                "apps",
                "apps.dlc-entry",
                foundDlc && available != 0 && dlcName == expectedDlcName && dlcSubscribed && dlcInstalled,
                $"DLC {Product.DlcId} '{dlcName}' is available, subscribed and installed",
                $"found={foundDlc}, available={available}, name='{dlcName}', expected='{expectedDlcName}', subscribed={dlcSubscribed}, installed={dlcInstalled}"
            );

            if (realAppId != 0)
            {
                byte[] ticket = new byte[256];
                uint handle;
                uint ticketSize = 0;
                fixed (byte* ticketPointer = ticket)
                {
                    handle = SteamAPI_ISteamUser_GetAuthSessionTicket(
                        session.User,
                        (nint)ticketPointer,
                        ticket.Length,
                        out ticketSize,
                        0
                    );
                }
                bool patched =
                    handle != 0
                    && ticketSize >= 0x4c
                    && BinaryPrimitives.ReadUInt32LittleEndian(ticket.AsSpan(0x48)) == realAppId;
                if (handle != 0)
                    SteamAPI_ISteamUser_CancelAuthTicket(session.User, handle);
                Add(
                    "apps",
                    "apps.ticket",
                    patched,
                    $"GetAuthSessionTicket returned a {ticketSize}-byte ticket with RealAppId at offset 0x48",
                    $"handle=0x{handle:X}, size={ticketSize}, expected RealAppId {realAppId} at offset 0x48"
                );
            }
            else
            {
                Fail("apps", "apps.ticket", "RealAppId is invalid");
            }
        }

        private void AppTicketChecks()
        {
            // The flat Steamworks API has no AppTicket getter. A legacy game
            // reaches ISteamAppTicket001 through the steamclient export, so
            // the demo asks the injected shim for that interface directly.
            // Requesting an unowned app id makes the FakeAppId replacement
            // observable: with AppTicket enabled the result must still be a
            // ticket for FakeAppId, with the interface disabled it must not.
            const uint probeAppId = 0x7FFFFFFF;
            bool enabled = InterfaceEnabled("AppTicket");
            uint? fakeApp = ParseConfigUInt("Main", "FakeAppId");
            nint appTicket = CreateInterface("STEAMAPPTICKET_INTERFACE_VERSION001");
            if (appTicket == 0)
            {
                Fail(
                    "appticket",
                    "appticket.ownership",
                    "CreateInterface('STEAMAPPTICKET_INTERFACE_VERSION001') returned null"
                );
                return;
            }

            byte[] ticket = new byte[4096];
            uint appOffset = 0;
            uint steamIdOffset = 0;
            uint signatureOffset = 0;
            uint signatureLength = 0;
            uint length;
            fixed (byte* pointer = ticket)
            {
                length = CallGetAppOwnershipTicketData(
                    appTicket,
                    probeAppId,
                    (nint)pointer,
                    (uint)ticket.Length,
                    (nint)(&appOffset),
                    (nint)(&steamIdOffset),
                    (nint)(&signatureOffset),
                    (nint)(&signatureLength)
                );
            }

            bool returned = length > 0 && length <= ticket.Length;
            bool layout =
                returned
                && (ulong)appOffset + sizeof(uint) <= length
                && (ulong)steamIdOffset + sizeof(ulong) <= length
                && (ulong)signatureOffset + signatureLength <= length;
            uint ticketApp = layout
                ? BinaryPrimitives.ReadUInt32LittleEndian(ticket.AsSpan((int)appOffset, sizeof(uint)))
                : 0;
            ulong ticketSteamId = layout
                ? BinaryPrimitives.ReadUInt64LittleEndian(ticket.AsSpan((int)steamIdOffset, sizeof(ulong)))
                : 0;
            ulong currentSteamId = steamReady ? SteamAPI_ISteamUser_GetSteamID(session.User) : 0;
            uint fakeAppId = fakeApp ?? 0;
            bool substituted =
                enabled
                && returned
                && layout
                && fakeAppId != 0
                && ticketApp == fakeAppId
                && (currentSteamId == 0 || ticketSteamId == currentSteamId);
            // With [Interfaces] AppTicket=false the original interface is passed
            // through unwrapped: the shim must not replace the caller's app id.
            bool bypassed = !enabled && (!returned || (layout && ticketApp != fakeAppId));
            bool okay = substituted || bypassed;
            string summary =
                $"enabled={enabled}, requested=0x{probeAppId:X}, length={length}, "
                + $"appOffset={appOffset}, ticketAppId={ticketApp}, fakeAppId={fakeAppId}, "
                + $"steamIdOffset={steamIdOffset}, ticketSteamId={ticketSteamId}, "
                + $"currentSteamId={currentSteamId}, signatureOffset={signatureOffset}, "
                + $"signatureLength={signatureLength}";
            Add(
                "appticket",
                "appticket.ownership",
                okay,
                enabled
                    ? $"ISteamAppTicket001 returned a {length}-byte ticket for FakeAppId {fakeAppId} ({summary})"
                    : $"ISteamAppTicket001 bypassed the FakeAppId replacement ({summary})",
                summary
            );
        }

        private bool InterfaceEnabled(string name)
        {
            string? value = ConfigString("Interfaces", name);
            if (string.IsNullOrWhiteSpace(value))
                return true;
            return value.Trim().ToLowerInvariant() is "true" or "1" or "yes" or "on";
        }

        private nint CreateInterface(string version)
        {
            if (!TryExport("CreateInterface", out nint createInterface))
                return 0;
            nint versionPointer = Marshal.StringToCoTaskMemUTF8(version);
            try
            {
                return ((delegate* unmanaged[Cdecl]<nint, nint, nint>)createInterface)(versionPointer, 0);
            }
            finally
            {
                Marshal.FreeCoTaskMem(versionPointer);
            }
        }

#if DEMO_X86
        private static uint CallGetAppOwnershipTicketData(
            nint self,
            uint appId,
            nint buffer,
            uint bufferLength,
            nint appIdOffset,
            nint steamIdOffset,
            nint signatureOffset,
            nint signatureLength
        ) =>
            (
                (delegate* unmanaged[Thiscall]<nint, uint, nint, uint, nint, nint, nint, nint, uint>)(
                    (*(nint**)self)[0]
                )
            )(
                self,
                appId,
                buffer,
                bufferLength,
                appIdOffset,
                steamIdOffset,
                signatureOffset,
                signatureLength
            );
#else
        private static uint CallGetAppOwnershipTicketData(
            nint self,
            uint appId,
            nint buffer,
            uint bufferLength,
            nint appIdOffset,
            nint steamIdOffset,
            nint signatureOffset,
            nint signatureLength
        ) =>
            (
                (delegate* unmanaged[Cdecl]<nint, uint, nint, uint, nint, nint, nint, nint, uint>)(
                    (*(nint**)self)[0]
                )
            )(
                self,
                appId,
                buffer,
                bufferLength,
                appIdOffset,
                steamIdOffset,
                signatureOffset,
                signatureLength
            );
#endif

        private void StorageChecks()
        {
            nint storage = SteamAPI_SteamRemoteStorage_v016();
            if (storage == 0)
            {
                Fail("storage", "storage.quota", "SteamRemoteStorage is unavailable");
                return;
            }

            bool quota =
                SteamAPI_ISteamRemoteStorage_GetQuota(storage, out ulong total, out ulong available) != 0;
            Add(
                "storage",
                "storage.quota",
                quota && total == 100UL * 1024 * 1024 && available > 0,
                $"Total={total}, available={available}",
                $"GetQuota result={quota}, total={total}, available={available}"
            );

            string prefix = TestValue("FilePrefix") ?? "";
            if (prefix.Length == 0)
            {
                Fail("storage", "storage.roundtrip", "Missing [ShimTest] FilePrefix");
                Fail("storage", "storage.async", "Missing [ShimTest] FilePrefix");
                Fail("storage", "storage.stream", "Missing [ShimTest] FilePrefix");
                Fail("storage", "storage.safety", "Missing [ShimTest] FilePrefix");
                return;
            }

            string baseName = $"{prefix}-{processId}";
            byte[] data = Encoding.UTF8.GetBytes("SteamShim storage roundtrip");

            string fileA = baseName + "-a.bin";
            try
            {
                int before = SteamAPI_ISteamRemoteStorage_GetFileCount(storage);
                bool written;
                fixed (byte* dataPointer = data)
                {
                    written =
                        SteamAPI_ISteamRemoteStorage_FileWrite(storage, fileA, (nint)dataPointer, data.Length)
                        != 0;
                }
                bool exists = SteamAPI_ISteamRemoteStorage_FileExists(storage, fileA) != 0;
                bool persisted = SteamAPI_ISteamRemoteStorage_FilePersisted(storage, fileA) != 0;
                int size = SteamAPI_ISteamRemoteStorage_GetFileSize(storage, fileA);
                long timestamp = SteamAPI_ISteamRemoteStorage_GetFileTimestamp(storage, fileA);
                byte[] buffer = new byte[data.Length];
                int read;
                fixed (byte* bufferPointer = buffer)
                {
                    read = SteamAPI_ISteamRemoteStorage_FileRead(
                        storage,
                        fileA,
                        (nint)bufferPointer,
                        buffer.Length
                    );
                }
                bool countUpdated = SteamAPI_ISteamRemoteStorage_GetFileCount(storage) == before + 1;
                bool enumerated = false;
                for (int index = 0; index < SteamAPI_ISteamRemoteStorage_GetFileCount(storage); index++)
                {
                    nint name = SteamAPI_ISteamRemoteStorage_GetFileNameAndSize(
                        storage,
                        index,
                        out int fileSize
                    );
                    if (Marshal.PtrToStringUTF8(name) == fileA && fileSize == data.Length)
                    {
                        enumerated = true;
                        break;
                    }
                }

                Add(
                    "storage",
                    "storage.roundtrip",
                    written
                        && exists
                        && persisted
                        && size == data.Length
                        && timestamp > 0
                        && read == data.Length
                        && buffer.AsSpan().SequenceEqual(data)
                        && countUpdated
                        && enumerated,
                    $"Wrote and read {data.Length} bytes, count increased by one",
                    $"written={written}, exists={exists}, persisted={persisted}, size={size}, timestamp={timestamp}, read={read}, countUpdated={countUpdated}, enumerated={enumerated}"
                );
            }
            finally
            {
                _ = SteamAPI_ISteamRemoteStorage_FileDelete(storage, fileA);
            }

            string fileB = baseName + "-b.bin";
            try
            {
                ulong writeCall;
                fixed (byte* dataPointer = data)
                {
                    writeCall = SteamAPI_ISteamRemoteStorage_FileWriteAsync(
                        storage,
                        fileB,
                        (nint)dataPointer,
                        (uint)data.Length
                    );
                }
                ApiCallResult? writeResult = WaitForCall(writeCall, 1331);
                bool writeSucceeded =
                    writeResult is { Payload.Length: 4 }
                    && BinaryPrimitives.ReadInt32LittleEndian(writeResult.Payload) == 1;
                ulong readCall = SteamAPI_ISteamRemoteStorage_FileReadAsync(
                    storage,
                    fileB,
                    0,
                    (uint)data.Length
                );
                ApiCallResult? readResult = WaitForCall(readCall, 1332);
                bool readCallback =
                    readResult is { Payload.Length: 24 }
                    && BinaryPrimitives.ReadUInt64LittleEndian(readResult.Payload) == readCall
                    && BinaryPrimitives.ReadInt32LittleEndian(readResult.Payload.AsSpan(8)) == 1
                    && BinaryPrimitives.ReadUInt32LittleEndian(readResult.Payload.AsSpan(16))
                        == (uint)data.Length;
                byte[] buffer = new byte[data.Length];
                bool completed;
                fixed (byte* bufferPointer = buffer)
                {
                    completed =
                        SteamAPI_ISteamRemoteStorage_FileReadAsyncComplete(
                            storage,
                            readCall,
                            (nint)bufferPointer,
                            (uint)data.Length
                        ) != 0;
                }
                Add(
                    "storage",
                    "storage.async",
                    writeSucceeded && readCallback && completed && buffer.AsSpan().SequenceEqual(data),
                    "FileWriteAsync/FileReadAsync completed through the local call handles",
                    $"writeSucceeded={writeSucceeded}, readCallback={readCallback}, completed={completed}"
                );
            }
            finally
            {
                _ = SteamAPI_ISteamRemoteStorage_FileDelete(storage, fileB);
            }

            string fileC = baseName + "-c.bin";
            ulong streamHandle = 0;
            bool streamClosed = false;
            try
            {
                streamHandle = SteamAPI_ISteamRemoteStorage_FileWriteStreamOpen(storage, fileC);
                bool chunkWritten = false;
                if (streamHandle != 0)
                {
                    fixed (byte* dataPointer = data)
                    {
                        chunkWritten =
                            SteamAPI_ISteamRemoteStorage_FileWriteStreamWriteChunk(
                                storage,
                                streamHandle,
                                (nint)dataPointer,
                                data.Length
                            ) != 0;
                    }
                    streamClosed =
                        SteamAPI_ISteamRemoteStorage_FileWriteStreamClose(storage, streamHandle) != 0;
                }

                byte[] buffer = new byte[data.Length];
                int read = 0;
                if (streamClosed)
                {
                    fixed (byte* bufferPointer = buffer)
                    {
                        read = SteamAPI_ISteamRemoteStorage_FileRead(
                            storage,
                            fileC,
                            (nint)bufferPointer,
                            buffer.Length
                        );
                    }
                }

                Add(
                    "storage",
                    "storage.stream",
                    streamHandle != 0
                        && chunkWritten
                        && streamClosed
                        && read == data.Length
                        && buffer.AsSpan().SequenceEqual(data),
                    "FileWriteStreamOpen/WriteChunk/Close round-tripped",
                    $"handle=0x{streamHandle:X}, chunk={chunkWritten}, closed={streamClosed}, read={read}"
                );
            }
            finally
            {
                if (streamHandle != 0 && !streamClosed)
                    _ = SteamAPI_ISteamRemoteStorage_FileWriteStreamClose(storage, streamHandle);
                _ = SteamAPI_ISteamRemoteStorage_FileDelete(storage, fileC);
            }

            string escaped = "../" + baseName + "-escape.bin";
            bool escapeWritten;
            fixed (byte* dataPointer = data)
            {
                escapeWritten =
                    SteamAPI_ISteamRemoteStorage_FileWrite(storage, escaped, (nint)dataPointer, data.Length)
                    != 0;
            }
            bool escapeExists = SteamAPI_ISteamRemoteStorage_FileExists(storage, escaped) != 0;
            Add(
                "storage",
                "storage.safety",
                !escapeWritten && !escapeExists,
                "A parent-relative storage path was rejected",
                $"FileWrite={escapeWritten}, FileExists={escapeExists} for '{escaped}'"
            );
        }

        private void StatsChecks()
        {
            nint stats = SteamAPI_SteamUserStats_v013();
            if (stats == 0)
            {
                Fail("stats", "stats.values", "SteamUserStats is unavailable");
                return;
            }

            string? statInt = TestValue("StatInt");
            string? statFloat = TestValue("StatFloat");
            if (statInt is null || statFloat is null)
            {
                Fail("stats", "stats.values", "Missing [ShimTest] StatInt or StatFloat");
            }
            else
            {
                bool setInt = SteamAPI_ISteamUserStats_SetStatInt32(stats, statInt, 123456) != 0;
                bool gotInt =
                    SteamAPI_ISteamUserStats_GetStatInt32(stats, statInt, out int intValue) != 0
                    && intValue == 123456;
                bool setFloat = SteamAPI_ISteamUserStats_SetStatFloat(stats, statFloat, 1.25f) != 0;
                bool gotFloat =
                    SteamAPI_ISteamUserStats_GetStatFloat(stats, statFloat, out float floatValue) != 0
                    && floatValue == 1.25f;
                Add(
                    "stats",
                    "stats.values",
                    setInt && gotInt && setFloat && gotFloat,
                    $"Set/Get int {statInt}=123456 and float {statFloat}=1.25",
                    $"setInt={setInt}, gotInt={gotInt}, setFloat={setFloat}, gotFloat={gotFloat}"
                );
            }

            string? achievement = TestValue("Achievement");
            if (achievement is null)
            {
                Fail("stats", "stats.achievement", "Missing [ShimTest] Achievement");
                Fail("stats", "stats.store", "Missing [ShimTest] Achievement");
                Fail("stats", "stats.clear", "Missing [ShimTest] Achievement");
                Fail("stats", "stats.schema", "Missing [ShimTest] Achievement");
            }
            else
            {
                bool set = SteamAPI_ISteamUserStats_SetAchievement(stats, achievement) != 0;
                bool got =
                    SteamAPI_ISteamUserStats_GetAchievement(stats, achievement, out byte unlocked) != 0
                    && unlocked != 0;
                bool timed =
                    SteamAPI_ISteamUserStats_GetAchievementAndUnlockTime(
                        stats,
                        achievement,
                        out byte timedUnlocked,
                        out uint unlockTime
                    ) != 0
                    && timedUnlocked != 0
                    && unlockTime > 0;
                Add(
                    "stats",
                    "stats.achievement",
                    set && got && timed,
                    $"Achievement {achievement} was set and returned an unlock timestamp",
                    $"set={set}, got={got}, timed={timed}"
                );

                ApiCallResult? userStats = null;
                if (steamReady)
                {
                    ulong requestCall = SteamAPI_ISteamUserStats_RequestUserStats(
                        stats,
                        SteamAPI_ISteamUser_GetSteamID(session.User)
                    );
                    userStats = WaitForCall(requestCall, 1101);
                }
                bool request =
                    userStats is { Payload.Length: 24 }
                    && BinaryPrimitives.ReadUInt64LittleEndian(userStats.Payload) == realAppId
                    && BinaryPrimitives.ReadInt32LittleEndian(userStats.Payload.AsSpan(8)) == 1
                    && BinaryPrimitives.ReadUInt64LittleEndian(userStats.Payload.AsSpan(12))
                        == SteamAPI_ISteamUser_GetSteamID(session.User);
                Add(
                    "stats",
                    "stats.user",
                    request,
                    "RequestUserStats completed with the configured AppID and current SteamID",
                    $"RequestUserStats callback matched={request}"
                );

                bool stored = SteamAPI_ISteamUserStats_StoreStats(stats) != 0;
                Drain();
                bool storedEvents = events.Contains(1102) && events.Contains(1103);
                string statsFile = Path.Combine(dataDirectory ?? "", "Stats", "Stats.ini");
                string achievementsFile = Path.Combine(dataDirectory ?? "", "Stats", "Achievements.ini");
                bool filesOkay =
                    dataDirectory is not null
                    && statInt is not null
                    && statFloat is not null
                    && File.Exists(statsFile)
                    && File.Exists(achievementsFile)
                    && File.ReadAllText(statsFile).Contains(statInt)
                    && File.ReadAllText(statsFile).Contains(statFloat)
                    && File.ReadAllText(statsFile).Contains("1.250000")
                    && File.ReadAllText(achievementsFile).Contains(achievement);
                Add(
                    "stats",
                    "stats.store",
                    stored && storedEvents && filesOkay,
                    $"StoreStats wrote Stats.ini and Achievements.ini; callbacks 1102/1103 arrived",
                    $"stored={stored}, events={storedEvents}, files={filesOkay}, data={dataDirectory}"
                );

                bool cleared =
                    SteamAPI_ISteamUserStats_ClearAchievement(stats, achievement) != 0
                    && SteamAPI_ISteamUserStats_GetAchievement(stats, achievement, out byte after) != 0
                    && after == 0;
                bool clearedStored = SteamAPI_ISteamUserStats_StoreStats(stats) != 0;
                Drain();
                bool clearedFile =
                    dataDirectory is not null
                    && File.Exists(achievementsFile)
                    && !File.ReadAllText(achievementsFile).Contains(achievement);
                Add(
                    "stats",
                    "stats.clear",
                    cleared && clearedStored && clearedFile,
                    $"Cleared {achievement} and persisted the empty achievement set",
                    $"cleared={cleared}, stored={clearedStored}, file={clearedFile}"
                );

                uint count = SteamAPI_ISteamUserStats_GetNumAchievements(stats);
                bool found = false;
                string displayName = "";
                string description = "";
                for (uint index = 0; index < count; index++)
                {
                    string name = ReadUtf8(SteamAPI_ISteamUserStats_GetAchievementName(stats, index));
                    if (name == achievement)
                    {
                        found = true;
                        displayName = ReadUtf8(
                            SteamAPI_ISteamUserStats_GetAchievementDisplayAttribute(
                                stats,
                                achievement,
                                "name"
                            )
                        );
                        description = ReadUtf8(
                            SteamAPI_ISteamUserStats_GetAchievementDisplayAttribute(
                                stats,
                                achievement,
                                "desc"
                            )
                        );
                        break;
                    }
                }

                string? expectedDisplay = TestValue("AchievementName");
                string? expectedDescription = TestValue("AchievementDescription");
                Add(
                    "stats",
                    "stats.schema",
                    count > 0
                        && found
                        && displayName == expectedDisplay
                        && description == expectedDescription,
                    $"Schema exposes {count} achievement(s); '{achievement}' has '{displayName}' / '{description}'",
                    $"count={count}, found={found}, name='{displayName}', description='{description}', expected='{expectedDisplay}' / '{expectedDescription}'"
                );
            }

            string? leaderboardName = TestValue("Leaderboard");
            if (leaderboardName is null)
            {
                Fail("stats", "stats.leaderboard", "Missing [ShimTest] Leaderboard");
                Fail("stats", "stats.leaderboard-download", "Missing [ShimTest] Leaderboard");
                Fail("stats", "stats.leaderboard-upload", "Missing [ShimTest] Leaderboard");
                Fail("stats", "stats.leaderboard-ugc", "Missing [ShimTest] Leaderboard");
                return;
            }

            ulong call = SteamAPI_ISteamUserStats_FindOrCreateLeaderboard(stats, leaderboardName, 1, 1);
            ApiCallResult? result = WaitForCall(call, 1104);
            bool created =
                result is { Payload.Length: 16 }
                && BinaryPrimitives.ReadUInt64LittleEndian(result.Payload) != 0
                && result.Payload[8] != 0;
            leaderboard = created ? BinaryPrimitives.ReadUInt64LittleEndian(result!.Payload) : 0;
            bool details =
                leaderboard != 0
                && ReadUtf8(SteamAPI_ISteamUserStats_GetLeaderboardName(stats, leaderboard))
                    == leaderboardName
                && SteamAPI_ISteamUserStats_GetLeaderboardSortMethod(stats, leaderboard) == 1
                && SteamAPI_ISteamUserStats_GetLeaderboardDisplayType(stats, leaderboard) == 1;
            Add(
                "stats",
                "stats.leaderboard",
                created && details,
                $"Created leaderboard '{leaderboardName}' (0x{leaderboard:X})",
                $"created={created}, details={details}, handle=0x{leaderboard:X}"
            );

            if (leaderboard == 0)
            {
                Fail("stats", "stats.leaderboard-download", "Leaderboard handle is zero");
                Fail("stats", "stats.leaderboard-upload", "Leaderboard handle is zero");
                Fail("stats", "stats.leaderboard-ugc", "Leaderboard handle is zero");
                return;
            }

            ulong downloadCall = SteamAPI_ISteamUserStats_DownloadLeaderboardEntries(
                stats,
                leaderboard,
                0,
                0,
                0
            );
            ApiCallResult? download = WaitForCall(downloadCall, 1105);
            bool downloadCount =
                download is { Payload.Length: 24 }
                && BinaryPrimitives.ReadUInt64LittleEndian(download.Payload) == leaderboard
                && BinaryPrimitives.ReadUInt64LittleEndian(download.Payload.AsSpan(8)) != 0
                && BinaryPrimitives.ReadInt32LittleEndian(download.Payload.AsSpan(16)) == 1;
            ulong entries = downloadCount
                ? BinaryPrimitives.ReadUInt64LittleEndian(download!.Payload.AsSpan(8))
                : 0;
            byte[] entry = new byte[32];
            bool entryOkay = false;
            bool consumed = false;
            if (entries != 0)
            {
                fixed (byte* entryPointer = entry)
                {
                    entryOkay =
                        SteamAPI_ISteamUserStats_GetDownloadedLeaderboardEntry(
                            stats,
                            entries,
                            0,
                            (nint)entryPointer,
                            0,
                            0
                        ) != 0;
                    consumed =
                        SteamAPI_ISteamUserStats_GetDownloadedLeaderboardEntry(
                            stats,
                            entries,
                            0,
                            (nint)entryPointer,
                            0,
                            0
                        ) == 0;
                }
            }

            Add(
                "stats",
                "stats.leaderboard-download",
                downloadCount
                    && entryOkay
                    && consumed
                    && BinaryPrimitives.ReadUInt64LittleEndian(entry) != 0
                    && BinaryPrimitives.ReadInt32LittleEndian(entry.AsSpan(8)) == 1
                    && BinaryPrimitives.ReadInt32LittleEndian(entry.AsSpan(12)) == 1337,
                "Downloaded one leaderboard entry (rank 1, score 1337) and consumed its list",
                $"downloadCount={downloadCount}, entryOkay={entryOkay}, consumed={consumed}"
            );

            ulong uploadCall = SteamAPI_ISteamUserStats_UploadLeaderboardScore(
                stats,
                leaderboard,
                2,
                500,
                0,
                0
            );
            ApiCallResult? upload = WaitForCall(uploadCall, 1106);
            bool uploadOkay =
                upload is { Payload.Length: 32 }
                && upload.Payload[0] != 0
                && BinaryPrimitives.ReadUInt64LittleEndian(upload.Payload.AsSpan(8)) == leaderboard
                && BinaryPrimitives.ReadInt32LittleEndian(upload.Payload.AsSpan(16)) == 500;
            Add(
                "stats",
                "stats.leaderboard-upload",
                uploadOkay,
                "Uploaded score 500 and received a matching completion",
                $"upload callback matched={uploadOkay}"
            );

            ulong ugcCall = SteamAPI_ISteamUserStats_AttachLeaderboardUGC(stats, leaderboard, 0xDEADBEEF);
            ApiCallResult? attached = WaitForCall(ugcCall, 1111);
            bool attachedOkay =
                attached is { Payload.Length: 16 }
                && attached.Payload[0] != 0
                && BinaryPrimitives.ReadUInt64LittleEndian(attached.Payload.AsSpan(8)) == leaderboard;
            Add(
                "stats",
                "stats.leaderboard-ugc",
                attachedOkay,
                "AttachLeaderboardUGC completed for the created leaderboard",
                $"attach callback matched={attachedOkay}"
            );
        }

        private void InventoryChecks()
        {
            nint inventory = SteamAPI_SteamInventory_v003();
            if (inventory == 0)
            {
                Fail("inventory", "inventory.definitions", "SteamInventory is unavailable");
                return;
            }

            bool haveIds = TryGetDefinitionIds(inventory, out int[] definitionIds);
            int definitionId = TestInt("InventoryDefinitionId") ?? 0;
            string? definitionName = TestValue("InventoryDefinitionName");
            string? propertyName = TestValue("InventoryProperty");
            string? propertyValue = TestValue("InventoryValue");
            bool property =
                definitionId != 0
                && definitionName is not null
                && ReadDefinitionProperty(inventory, definitionId, "name") == definitionName;
            Add(
                "inventory",
                "inventory.definitions",
                haveIds && definitionIds.Length > 0 && definitionId != 0 && property,
                $"Definitions: [{string.Join(", ", definitionIds)}]; item {definitionId} is '{definitionName}'",
                $"ids={haveIds}, count={definitionIds.Length}, item={definitionId}, property={property}"
            );

            bool prices = false;
            if (definitionId != 0)
            {
                ulong priceCall = SteamAPI_ISteamInventory_RequestPrices(inventory);
                byte completedFailed = 0;
                bool completed =
                    steamReady
                    && SteamAPI_ISteamUtils_IsAPICallCompleted(session.Utils, priceCall, out completedFailed)
                        != 0;
                ApiCallResult? result = WaitForCall(priceCall, 4705);
                bool payload =
                    result is { Payload.Length: 8 }
                    && result.Payload[0] == 1
                    && result.Payload[4] == (byte)'U'
                    && result.Payload[5] == (byte)'S'
                    && result.Payload[6] == (byte)'D';
                bool itemPrice =
                    SteamAPI_ISteamInventory_GetItemPrice(
                        inventory,
                        definitionId,
                        out ulong current,
                        out ulong basePrice
                    ) != 0
                    && current == 0
                    && basePrice == 0;
                bool count =
                    SteamAPI_ISteamInventory_GetNumItemsWithPrices(inventory) == (uint)definitionIds.Length;
                prices = completed && payload && itemPrice && count;
            }
            Add(
                "inventory",
                "inventory.prices",
                prices,
                "RequestPrices and GetItemPrice completed; the definition count matches",
                $"prices={prices}"
            );

            byte[]? success = null;
            bool allItems = false;
            int allHandle = 0;
            if (TryGetDefinitionIds(inventory, out int[] ids2) && ids2.Length > 0)
            {
                bool created = SteamAPI_ISteamInventory_GetAllItems(inventory, out allHandle) != 0;
                byte[] items = [];
                uint itemCount = 0;
                bool enumerated = false;
                if (created && allHandle != 0)
                {
                    enumerated =
                        SteamAPI_ISteamInventory_GetResultItems(inventory, allHandle, 0, (nint)(&itemCount))
                            != 0
                        && itemCount is > 0 and <= 1024;
                    if (enumerated)
                    {
                        items = new byte[(int)itemCount * 16];
                        uint capacity = itemCount;
                        fixed (byte* pointer = items)
                        {
                            enumerated =
                                SteamAPI_ISteamInventory_GetResultItems(
                                    inventory,
                                    allHandle,
                                    (nint)pointer,
                                    (nint)(&capacity)
                                ) != 0;
                        }
                    }
                }
                bool itemsOkay = enumerated && itemCount == (uint)ids2.Length;
                if (itemsOkay)
                {
                    for (int index = 0; index < itemCount; index++)
                    {
                        int itemDefinition = BinaryPrimitives.ReadInt32LittleEndian(
                            items.AsSpan(index * 16 + 8)
                        );
                        ushort quantity = BinaryPrimitives.ReadUInt16LittleEndian(
                            items.AsSpan(index * 16 + 12)
                        );
                        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(items.AsSpan(index * 16 + 14));
                        if (!ids2.Contains(itemDefinition) || quantity != 1 || flags != 1)
                        {
                            itemsOkay = false;
                            break;
                        }
                    }
                }
                bool status =
                    created
                    && SteamAPI_ISteamInventory_GetResultStatus(inventory, allHandle) == 1
                    && SteamAPI_ISteamInventory_GetResultTimestamp(inventory, allHandle) > 0
                    && SteamAPI_ISteamInventory_CheckResultSteamID(
                        inventory,
                        allHandle,
                        steamReady ? SteamAPI_ISteamUser_GetSteamID(session.User) : 0
                    ) != 0;
                allItems = created && status && itemsOkay;
                success = items;
            }
            Drain();
            if (allHandle != 0)
                SteamAPI_ISteamInventory_DestroyResult(inventory, allHandle);
            Add(
                "inventory",
                "inventory.all-items",
                allItems,
                "GetAllItems returned the local definition list with quantity 1",
                $"allItems={allItems}, handle={allHandle}, bytes={success?.Length ?? 0}"
            );

            int serializeHandle = 0;
            bool serialize = false;
            try
            {
                if (SteamAPI_ISteamInventory_GetAllItems(inventory, out serializeHandle) != 0)
                {
                    uint size = 0;
                    bool sized =
                        SteamAPI_ISteamInventory_SerializeResult(inventory, serializeHandle, 0, (nint)(&size))
                            != 0
                        && size is > 8 and < MaximumResultBytes;
                    byte[] bytes = sized ? new byte[(int)size] : [];
                    bool copied = false;
                    if (sized)
                    {
                        uint capacity = size;
                        fixed (byte* pointer = bytes)
                        {
                            copied =
                                SteamAPI_ISteamInventory_SerializeResult(
                                    inventory,
                                    serializeHandle,
                                    (nint)pointer,
                                    (nint)(&capacity)
                                ) != 0;
                        }
                    }
                    bool envelope = copied && bytes.AsSpan(0, 4).SequenceEqual("SSHM"u8);
                    bool restored = false;
                    int deserialized = 0;
                    if (envelope)
                    {
                        fixed (byte* pointer = bytes)
                        {
                            restored =
                                SteamAPI_ISteamInventory_DeserializeResult(
                                    inventory,
                                    out deserialized,
                                    (nint)pointer,
                                    size,
                                    0
                                ) != 0;
                        }
                    }
                    serialize =
                        envelope
                        && restored
                        && deserialized != 0
                        && SteamAPI_ISteamInventory_GetResultStatus(inventory, deserialized) == 1;
                    if (deserialized != 0)
                        SteamAPI_ISteamInventory_DestroyResult(inventory, deserialized);
                }
            }
            finally
            {
                if (serializeHandle != 0)
                    SteamAPI_ISteamInventory_DestroyResult(inventory, serializeHandle);
            }
            Add(
                "inventory",
                "inventory.serialize",
                serialize,
                "SerializeResult/DeserializeResult round-tripped the SSHM envelope",
                $"serialize={serialize}"
            );

            bool update = false;
            int updateResult = 0;
            if (
                definitionId != 0
                && propertyName is not null
                && propertyValue is not null
                && dataDirectory is not null
            )
            {
                ulong handle = SteamAPI_ISteamInventory_StartUpdateProperties(inventory);
                bool set =
                    handle != 0
                    && SteamAPI_ISteamInventory_SetPropertyString(
                        inventory,
                        handle,
                        (ulong)definitionId,
                        propertyName,
                        propertyValue
                    ) != 0;
                bool submitted =
                    set
                    && SteamAPI_ISteamInventory_SubmitUpdateProperties(inventory, handle, out updateResult)
                        != 0;
                string saved = Path.Combine(dataDirectory, "inventory.json");
                bool file =
                    submitted
                    && File.Exists(saved)
                    && File.ReadAllText(saved).Contains(propertyName)
                    && File.ReadAllText(saved).Contains(propertyValue);
                update =
                    submitted
                    && file
                    && SteamAPI_ISteamInventory_GetResultStatus(inventory, updateResult) == 1;
                if (handle != 0)
                    SteamAPI_ISteamInventory_DestroyResult(inventory, unchecked((int)handle));
            }
            Add(
                "inventory",
                "inventory.update",
                update,
                "StartUpdateProperties/SetPropertyString/SubmitUpdateProperties wrote inventory.json",
                $"update={update}"
            );
        }

        private bool TryGetDefinitionIds(nint inventory, out int[] ids)
        {
            uint count = 0;
            bool queried = SteamAPI_ISteamInventory_GetItemDefinitionIDs(inventory, 0, (nint)(&count)) != 0;
            if (!queried || count is > 1024)
            {
                ids = [];
                return false;
            }

            ids = new int[(int)count];
            if (count > 0)
            {
                uint capacity = count;
                fixed (int* pointer = ids)
                {
                    queried =
                        SteamAPI_ISteamInventory_GetItemDefinitionIDs(
                            inventory,
                            (nint)pointer,
                            (nint)(&capacity)
                        ) != 0
                        && capacity == count;
                }
            }
            return queried;
        }

        private static string? ReadDefinitionProperty(nint inventory, int id, string property)
        {
            uint size = 0;
            bool queried =
                SteamAPI_ISteamInventory_GetItemDefinitionProperty(inventory, id, property, 0, (nint)(&size))
                != 0;
            if (!queried || size is 0 or > MaximumResultBytes)
                return null;
            byte[] buffer = new byte[(int)size];
            uint capacity = size;
            bool copied;
            fixed (byte* pointer = buffer)
            {
                copied =
                    SteamAPI_ISteamInventory_GetItemDefinitionProperty(
                        inventory,
                        id,
                        property,
                        (nint)pointer,
                        (nint)(&capacity)
                    ) != 0;
            }
            if (!copied)
                return null;
            return ReadUtf8(buffer);
        }

        private void WorkshopChecks()
        {
            nint ugc = SteamAPI_SteamUGC_v021();
            string? title = TestValue("WorkshopTitle");
            int? count = TestInt("WorkshopCount");
            ulong? size = TestUlong("WorkshopSize");
            ulong? id = TestUlong("WorkshopId");
            uint? appId = ParseConfigUInt("Main", "RealAppId");
            if (ugc == 0 || id is null || title is null || count is null || size is null || appId is null)
            {
                Fail("workshop", "workshop.subscriptions", "Missing workshop fixture values or SteamUGC");
                Fail("workshop", "workshop.install", "Missing workshop fixture values or SteamUGC");
                Fail("workshop", "workshop.query", "Missing workshop fixture values or SteamUGC");
                Fail("workshop", "workshop.details", "Missing workshop fixture values or SteamUGC");
                Fail("workshop", "workshop.details-query", "Missing workshop fixture values or SteamUGC");
                return;
            }

            ulong workshopId = id.Value;
            uint slotCount = SteamAPI_ISteamUGC_GetNumSubscribedItems(ugc, 0);
            ulong[] slotIds = new ulong[(int)slotCount];
            uint copiedIds = 0;
            fixed (ulong* pointer = slotIds)
            {
                copiedIds = SteamAPI_ISteamUGC_GetSubscribedItems(ugc, (nint)pointer, slotCount, 0);
            }
            bool subscriptions =
                slotCount == (uint)count.Value
                && copiedIds == slotCount
                && slotIds.Contains(workshopId)
                && SteamAPI_ISteamUGC_GetItemState(ugc, workshopId) == 5
                && SteamAPI_ISteamUGC_GetItemState(ugc, workshopId + 1_000_000) == 0;
            Add(
                "workshop",
                "workshop.subscriptions",
                subscriptions,
                $"Subscribed items: [{string.Join(", ", slotIds)}]",
                $"expected count={count}, returned={slotCount}, copied={copiedIds}, contains={slotIds.Contains(workshopId)}"
            );

            ulong installedSize = 0;
            uint timestamp = 0;
            byte[] folder = new byte[1024];
            bool install;
            fixed (byte* pointer = folder)
            {
                install =
                    SteamAPI_ISteamUGC_GetItemInstallInfo(
                        ugc,
                        workshopId,
                        (nint)(&installedSize),
                        (nint)pointer,
                        (uint)folder.Length,
                        (nint)(&timestamp)
                    ) != 0;
            }
            string folderText = ReadUtf8(folder);
            Add(
                "workshop",
                "workshop.install",
                install
                    && installedSize == size.Value
                    && timestamp != 0
                    && Path.GetFileName(folderText.TrimEnd('\\', '/'))
                        == workshopId.ToString(CultureInfo.InvariantCulture),
                $"Workshop {workshopId}: {installedSize} bytes in '{folderText}'",
                $"install={install}, size={installedSize}, expected={size}, timestamp={timestamp}, folder='{folderText}'"
            );

            ulong query = SteamAPI_ISteamUGC_CreateQueryAllUGCRequestPage(
                ugc,
                0,
                0,
                appId.Value,
                appId.Value,
                1
            );
            Add(
                "workshop",
                "workshop.query",
                QueryResult(ugc, query, 3401, id: workshopId, title: title, appId: appId.Value),
                "CreateQueryAllUGCRequestPage/SendQueryUGCRequest/GetQueryUGCResult returned the fixture item",
                $"query=0x{query:X}, expected workshop {workshopId} '{title}'"
            );

            ulong detailsCall = SteamAPI_ISteamUGC_RequestUGCDetails(ugc, workshopId, 0);
            ApiCallResult? details = WaitForCall(detailsCall, 3402);
            bool detailsOkay =
                details is { Payload.Length: 0x2640 }
                && details.Payload[0] != 0
                && BinaryPrimitives.ReadInt32LittleEndian(details.Payload.AsSpan(8)) == 1
                && BinaryPrimitives.ReadUInt64LittleEndian(details.Payload) == workshopId
                && ReadAsciiZ(details.Payload, 0x18, 0x81) == title;
            Add(
                "workshop",
                "workshop.details",
                detailsOkay,
                "RequestUGCDetails returned the fixture item",
                $"details callback matched={detailsOkay}"
            );

            ulong[] requested = [workshopId];
            ulong detailsQuery;
            fixed (ulong* pointer = requested)
            {
                detailsQuery = SteamAPI_ISteamUGC_CreateQueryUGCDetailsRequest(
                    ugc,
                    (nint)pointer,
                    (uint)requested.Length
                );
            }
            Add(
                "workshop",
                "workshop.details-query",
                QueryResult(ugc, detailsQuery, 3401, id: workshopId, title: title, appId: appId.Value),
                "CreateQueryUGCDetailsRequest returned the fixture item",
                $"query=0x{detailsQuery:X}, expected workshop {workshopId} '{title}'"
            );
        }

        private bool QueryResult(nint ugc, ulong query, int callbackId, ulong id, string title, uint appId)
        {
            if (query is 0 or ulong.MaxValue)
                return false;
            ulong call = SteamAPI_ISteamUGC_SendQueryUGCRequest(ugc, query);
            ApiCallResult? result = WaitForCall(call, callbackId);
            bool payload =
                result is { Payload.Length: 280 }
                && BinaryPrimitives.ReadUInt64LittleEndian(result.Payload) == query
                && BinaryPrimitives.ReadInt32LittleEndian(result.Payload.AsSpan(8)) == 1;
            byte[] details = new byte[0x2638];
            bool got;
            fixed (byte* pointer = details)
            {
                got = SteamAPI_ISteamUGC_GetQueryUGCResult(ugc, query, 0, (nint)pointer) != 0;
            }
            bool values =
                got
                && BinaryPrimitives.ReadInt32LittleEndian(details.AsSpan(8)) == 1
                && BinaryPrimitives.ReadUInt64LittleEndian(details) == id
                && ReadAsciiZ(details, 0x18, 0x81) == title
                && BinaryPrimitives.ReadUInt32LittleEndian(details.AsSpan(0x14)) == appId;
            bool released =
                SteamAPI_ISteamUGC_ReleaseQueryUGCRequest(ugc, query) != 0
                && SteamAPI_ISteamUGC_ReleaseQueryUGCRequest(ugc, query) == 0;
            return payload && values && released;
        }

        private void CallbackChecks()
        {
            Add(
                "callbacks",
                "callbacks.api-results",
                apiCallCompletions >= 8 && apiCallMismatches == 0,
                $"Observed {apiCallCompletions} API call completions with no mismatches",
                $"apiCallCompletions={apiCallCompletions}, mismatches={apiCallMismatches}"
            );
            bool eventsOkay = events.Contains(1102) && events.Contains(1103) && events.Contains(4604);
            Add(
                "callbacks",
                "callbacks.local-events",
                eventsOkay,
                $"Observed local events: {string.Join(", ", events.Order())}",
                $"events=[{string.Join(", ", events.Order())}]"
            );
        }

        private void Drain()
        {
            if (!steamReady)
                return;
            int pipe = session.Pipe;
            SteamAPI_ManualDispatch_RunFrame(pipe);
            while (SteamAPI_ManualDispatch_GetNextCallback(pipe, out var callback) != 0)
            {
                try
                {
                    if (callback.Id == 703 && callback.Size >= 16 && callback.Data != 0)
                    {
                        ulong handle = (ulong)Marshal.ReadInt64(callback.Data, 0);
                        int callbackId = Marshal.ReadInt32(callback.Data, 8);
                        int size = Marshal.ReadInt32(callback.Data, 12);
                        if (size is < 0 or > MaximumResultBytes)
                        {
                            apiCallMismatches++;
                            continue;
                        }

                        byte[] payload = size == 0 ? [] : new byte[size];
                        bool failed = false;
                        if (size > 0)
                        {
                            bool ok;
                            fixed (byte* pointer = payload)
                            {
                                byte failedByte;
                                ok =
                                    SteamAPI_ManualDispatch_GetAPICallResult(
                                        pipe,
                                        handle,
                                        (nint)pointer,
                                        size,
                                        callbackId,
                                        out failedByte
                                    ) != 0;
                                failed = failedByte != 0;
                            }
                            if (!ok)
                            {
                                apiCallMismatches++;
                                continue;
                            }
                        }

                        callResults[handle] = new(callbackId, payload, failed);
                        apiCallCompletions++;
                    }
                    else
                    {
                        events.Add(callback.Id);
                    }
                }
                finally
                {
                    SteamAPI_ManualDispatch_FreeLastCallback(pipe);
                }
            }
        }

        private ApiCallResult? WaitForCall(ulong handle, int expected, int timeout = 3000)
        {
            Trace($"WaitForCall handle=0x{handle:X} callback={expected}");
            if (handle == 0)
            {
                apiCallMismatches++;
                return null;
            }

            long deadline = Environment.TickCount64 + timeout;
            while (true)
            {
                if (callResults.Remove(handle, out ApiCallResult? result))
                {
                    if (result.CallbackId != expected || result.Failed)
                    {
                        apiCallMismatches++;
                        return null;
                    }
                    Trace($"WaitForCall handle=0x{handle:X} completed");
                    return result;
                }

                if (Environment.TickCount64 >= deadline)
                {
                    apiCallMismatches++;
                    Trace($"WaitForCall handle=0x{handle:X} timed out");
                    return null;
                }

                Drain();
                Thread.Sleep(10);
            }
        }

        private uint? ParseConfigUInt(string section, string key) =>
            uint.TryParse(
                ConfigString(section, key),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out uint value
            )
                ? value
                : null;

        private static string ReadUtf8(nint pointer) =>
            pointer == 0 ? "" : Marshal.PtrToStringUTF8(pointer) ?? "";

        private static string ReadUtf8(ReadOnlySpan<byte> buffer) => ReadUtf8(buffer.ToArray());

        private static string ReadUtf8(byte[] buffer)
        {
            int end = Array.IndexOf(buffer, (byte)0);
            return Encoding.UTF8.GetString(buffer, 0, end < 0 ? buffer.Length : end);
        }

        private static string ReadAsciiZ(byte[] buffer, int offset, int maximum)
        {
            int length = 0;
            while (length < maximum && offset + length < buffer.Length && buffer[offset + length] != 0)
                length++;
            return Encoding.UTF8.GetString(buffer, offset, length);
        }

        private sealed record ApiCallResult(int CallbackId, byte[] Payload, bool Failed);
    }
}
