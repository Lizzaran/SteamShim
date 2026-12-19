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
}

// Explicit live checks for the SteamShim Core and Native components. The runner
// calls the real Steamworks flat API through the injected SteamShim module and
// the native SteamShim vtable, then reports every check to the caller.
internal static unsafe partial class ShimTest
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

    internal static ShimTestResult Run(SteamSession session, RuntimeProtection? runtime = null) =>
        new Runner(session, runtime).Run();

    private sealed unsafe partial class Runner
    {
        private readonly SteamSession session;
        private readonly RuntimeProtection? runtime;
        private readonly List<ShimCheck> checks = [];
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

        public Runner(SteamSession session, RuntimeProtection? runtime)
        {
            this.session = session;
            this.runtime = runtime;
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

        private ShimTestResult Finish() => new(modulePath, dataDirectory, [.. checks]);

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
            if (ExposureAudit.SuppressedForFunctionalHarness)
            {
                Trace("exposure audit skipped: functional harness suppression");
                return;
            }
            var context = new ExposureContext(session, runtime, new NativeExposureProbe());
            foreach (var definition in ExposureAudit.Definitions)
            {
                ExposureDefinition check = definition;
                string category = check.Category;
                string name = check.Name;
                Test(category, name, () =>
                {
                    ExposureOutcome outcome = ExposureAudit.EvaluateSafely(check, context);
                    Add(category, name, outcome.Passed, outcome.PassDetail, outcome.FailDetail);
                });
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
