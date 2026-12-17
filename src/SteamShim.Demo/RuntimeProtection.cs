using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace SteamShim.Demo;

internal sealed record ProtectionStatus(
    string NativeDebugger,
    string Hooking,
    string DllInjection,
    string CodeIntegrity,
    string SteamApiSignature,
    string Emulator,
    string? Finding
)
{
    public static ProtectionStatus Unchecked { get; } =
        new("unavailable", "unavailable", "unavailable", "unavailable", "unavailable", "unavailable", null);

    public bool Passed =>
        NativeDebugger == "clear"
        && Hooking == "clear"
        && DllInjection == "clear"
        && CodeIntegrity == "clear"
        && SteamApiSignature == "valid"
        && Emulator == "clear";

    public string? Failure =>
        NativeDebugger != "clear" ? "debugger"
        : Hooking != "clear" ? "hooking"
        : DllInjection != "clear" ? "dllInjection"
        : CodeIntegrity != "clear" ? "codeIntegrity"
        : SteamApiSignature != "valid" ? "steamApiSignature"
        : Emulator != "clear" ? "emulator"
        : null;
}

// Runtime checks run before Steam starts and repeatedly while the game loop is alive.
// Failures are fail-closed: any unavailable or positive finding blocks gameplay.
internal sealed class RuntimeProtection
{
    // Do not add graphics or input APIs here. The official Valve-signed Steam overlay
    // hooks OpenGL, DirectInput and XInput and loads its signed helper modules.
    private static readonly (string Dll, string Name)[] CriticalApis =
    [
        ("kernel32.dll", "IsDebuggerPresent"),
        ("kernel32.dll", "CheckRemoteDebuggerPresent"),
        ("kernel32.dll", "GetThreadContext"),
        ("kernel32.dll", "GetCurrentProcess"),
        ("kernel32.dll", "GetCurrentThread"),
        ("kernel32.dll", "GetCurrentProcessId"),
        ("kernel32.dll", "GetModuleHandleW"),
        ("kernel32.dll", "GetProcAddress"),
        ("kernel32.dll", "GetModuleHandleExW"),
        ("kernel32.dll", "VirtualQuery"),
        ("kernel32.dll", "SetProcessMitigationPolicy"),
        ("kernel32.dll", "GetProcessMitigationPolicy"),
        ("kernel32.dll", "CreateToolhelp32Snapshot"),
        ("kernel32.dll", "Module32FirstW"),
        ("kernel32.dll", "Module32NextW"),
        ("kernel32.dll", "CloseHandle"),
        ("kernel32.dll", "ReadFile"),
        ("kernel32.dll", "CreateFileW"),
        ("ntdll.dll", "NtQueryInformationProcess"),
        ("ntdll.dll", "NtQueryInformationThread"),
        ("ntdll.dll", "NtQueryVirtualMemory"),
        ("ntdll.dll", "NtProtectVirtualMemory"),
        ("ntdll.dll", "NtAllocateVirtualMemory"),
        ("ntdll.dll", "NtSetInformationThread"),
        ("ntdll.dll", "NtClose"),
        ("bcrypt.dll", "BCryptOpenAlgorithmProvider"),
        ("bcrypt.dll", "BCryptCreateHash"),
        ("bcrypt.dll", "BCryptHashData"),
        ("bcrypt.dll", "BCryptFinishHash"),
        ("bcrypt.dll", "BCryptDestroyHash"),
        ("bcrypt.dll", "BCryptCloseAlgorithmProvider"),
        ("bcrypt.dll", "BCryptGetProperty"),
        ("bcrypt.dll", "BCryptGenRandom"),
    ];

    private readonly string appRoot;
    private readonly string windowsRoot;
    private readonly string tempRoot;
    private readonly string expectedSteamApiPath;
    private readonly string expectedRaylibPath;
    private readonly string steamApiFileStatus;
    private readonly SignatureCache signatures = new();
    private readonly ModuleAudit moduleAudit;
    private readonly CleanImageCache cleanImages = new();
    private readonly Dictionary<(nint Module, string Name), CleanExportTarget> cleanTargets = [];
    private readonly Dictionary<(string Contract, string Name), nint> resolvedImportAddresses = [];
    private CriticalExport[]? criticalExports;

    public ProtectionStatus Status { get; private set; } = ProtectionStatus.Unchecked;

    private RuntimeProtection(
        string appRoot,
        string windowsRoot,
        string tempRoot,
        string expectedSteamApiPath,
        string expectedRaylibPath,
        string steamApiFileStatus,
        string mainExecutableName,
        bool nativeAot,
        bool allowShimModules
    )
    {
        this.appRoot = appRoot;
        this.windowsRoot = windowsRoot;
        this.tempRoot = tempRoot;
        this.expectedSteamApiPath = expectedSteamApiPath;
        this.expectedRaylibPath = expectedRaylibPath;
        this.steamApiFileStatus = steamApiFileStatus;
        string[] expectedAppFiles = allowShimModules
            ? [SteamApi.Library, "raylib.dll", mainExecutableName, "SteamShim.dll", "SteamShim.Overlay.dll"]
            : [SteamApi.Library, "raylib.dll", mainExecutableName];
        moduleAudit = new ModuleAudit(
            windowsRoot,
            appRoot,
            tempRoot,
            expectedAppFiles,
            allowAnyAppModule: !nativeAot,
            signatures
        );
    }

    public static RuntimeProtection Create(Integrity integrity, bool allowShimModules = false)
    {
        string appRoot = ModuleAudit.Normalize(AppContext.BaseDirectory);
        if (appRoot.Length == 0)
            appRoot = AppContext.BaseDirectory.TrimEnd('\\');
        string windowsRoot = ModuleAudit.Normalize(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows)
        );
        string tempRoot = ModuleAudit.Normalize(Path.GetTempPath());
        string mainName = Path.GetFileName(Environment.ProcessPath ?? "");
        if (mainName.Length == 0)
            mainName = "SteamShim.Demo.exe";
        return new RuntimeProtection(
            appRoot,
            windowsRoot,
            tempRoot,
            Path.Combine(appRoot, SteamApi.Library),
            Path.Combine(appRoot, "raylib.dll"),
            integrity.SteamApi,
            mainName,
            !RuntimeFeature.IsDynamicCodeSupported,
            allowShimModules
        );
    }

    public void Refresh()
    {
        var findings = new List<string>();
        LoadedModule[]? modules;
        try
        {
            modules = NativeWindows.EnumerateModules(out _);
        }
        catch (Exception)
        {
            modules = null;
        }

        string debugger;
        try
        {
            debugger = DebuggerChecks.Inspect(out string? debuggerFinding);
            if (debugger != "clear")
                Note(findings, "debugger", debuggerFinding ?? "probe");
        }
        catch (Exception ex)
        {
            debugger = "unavailable";
            Note(findings, "debugger", ex.GetType().Name);
        }

        string hooking;
        string? hookFinding;
        try
        {
            if (modules == null)
            {
                hooking = "unavailable";
                Note(findings, "hooking", "moduleEnumeration");
            }
            else
            {
                (hooking, hookFinding) = CheckHooks(modules);
                if (hooking != "clear")
                    Note(findings, "hooking", hookFinding ?? "check");
            }
        }
        catch (Exception ex)
        {
            hooking = "unavailable";
            Note(findings, "hooking", ex.GetType().Name);
        }

        string injection;
        string? injectionFinding;
        try
        {
            (injection, injectionFinding) = moduleAudit.Inspect(modules);
            if (injection != "clear")
                Note(findings, "dllInjection", injectionFinding ?? "check");
        }
        catch (Exception ex)
        {
            injection = "unavailable";
            Note(findings, "dllInjection", ex.GetType().Name);
        }

        string codeIntegrity;
        string? codeFinding;
        try
        {
            if (modules == null)
            {
                codeIntegrity = "unavailable";
                Note(findings, "codeIntegrity", "moduleEnumeration");
            }
            else
            {
                (codeIntegrity, codeFinding) = CheckCodeIntegrity(modules);
                if (codeIntegrity != "clear")
                    Note(findings, "codeIntegrity", codeFinding ?? "check");
            }
        }
        catch (Exception ex)
        {
            codeIntegrity = "unavailable";
            Note(findings, "codeIntegrity", ex.GetType().Name);
        }

        string signature;
        string emulator;
        string? emulatorFinding;
        try
        {
            (signature, emulator, emulatorFinding) = CheckSteamApi(modules);
            if (signature != "valid")
                Note(findings, "steamApiSignature", signature);
            if (emulator != "clear")
                Note(findings, "emulator", emulatorFinding ?? "check");
        }
        catch (Exception ex)
        {
            signature = "unavailable";
            emulator = "unavailable";
            Note(findings, "steamApi", ex.GetType().Name);
        }

        Status = new(
            debugger,
            hooking,
            injection,
            codeIntegrity,
            signature,
            emulator,
            findings.Count == 0 ? null : string.Join("; ", findings)
        );
    }

    private static void Note(List<string> findings, string category, string finding) =>
        findings.Add($"{category}:{finding}");

    private static LoadedModule? FindModule(LoadedModule[] modules, nint baseAddress)
    {
        foreach (var module in modules)
        {
            if (module.Base == baseAddress)
                return module;
        }
        return null;
    }

    private static LoadedModule? FindModuleByName(LoadedModule[] modules, string fileName)
    {
        foreach (var module in modules)
        {
            string name = Path.GetFileName(ModuleAudit.Normalize(module.Path));
            if (name.Length == 0)
                name = module.Name;
            if (string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase))
                return module;
        }
        return null;
    }

    private static LoadedModule? FindModuleByAddress(LoadedModule[] modules, nint address)
    {
        ulong value = unchecked((ulong)address);
        foreach (var module in modules)
        {
            ulong start = unchecked((ulong)module.Base);
            if (module.Size != 0 && value >= start && value - start < module.Size)
                return module;
        }
        return null;
    }

    private static LoadedModule? FindMainModule(LoadedModule[] modules)
    {
        string expected = ModuleAudit.Normalize(Environment.ProcessPath ?? "");
        if (expected.Length != 0)
        {
            foreach (var module in modules)
            {
                if (
                    string.Equals(
                        ModuleAudit.Normalize(module.Path),
                        expected,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                    return module;
            }
        }
        return null;
    }

    private (string Status, string? Finding) CheckHooks(LoadedModule[] modules)
    {
        var findings = new List<string>();
        bool detected = false;
        bool incomplete = false;
        if (FindMainModule(modules) is not { } mainModule)
        {
            incomplete = true;
            findings.Add("mainModule");
        }
        else if (CheckImports(mainModule, modules, findings, ref incomplete))
        {
            detected = true;
        }

        if (!EnsureCriticalExports(modules, findings, ref incomplete))
        {
            // The next refresh retries when a required system module became available.
        }
        if (criticalExports != null && CheckCriticalExports(criticalExports, findings))
            detected = true;

        string status =
            detected ? "detected"
            : incomplete ? "unavailable"
            : "clear";
        return (status, status == "clear" ? null : Compact(findings));
    }

    /// <summary>
    /// Optional exposure audit for the loader-redirection hooks that the normal
    /// protection check intentionally does not include. The shim needs these
    /// hooks, so finding them must not fail a normal run; the demo reports them
    /// separately in its optional exposure list.
    /// </summary>
    internal (string Status, string? Finding) AuditHooks()
    {
        LoadedModule[]? modules;
        try
        {
            modules = NativeWindows.EnumerateModules(out _);
        }
        catch (Exception error)
        {
            return ("unavailable", error.GetType().Name);
        }
        if (modules is null)
            return ("unavailable", "moduleEnumeration");

        (string Dll, string Name)[] targets =
        [
            ("kernel32.dll", "LoadLibraryW"),
            ("kernel32.dll", "LoadLibraryA"),
            ("kernel32.dll", "LoadLibraryExW"),
            ("kernel32.dll", "LoadLibraryExA"),
            ("advapi32.dll", "RegQueryValueExW"),
            ("advapi32.dll", "RegQueryValueExA"),
            ("advapi32.dll", "RegGetValueW"),
            ("advapi32.dll", "RegGetValueA"),
        ];
        var findings = new List<string>();
        bool detected = false;
        bool incomplete = false;
        foreach (var (dll, name) in targets)
        {
            LoadedModule? root = FindModuleByName(modules, dll);
            if (root is not { } rootModule)
            {
                incomplete = true;
                findings.Add($"missingModule:{dll}");
                continue;
            }
            if (
                !TryResolveCleanTarget(
                    rootModule.Base,
                    name,
                    0,
                    modules,
                    allowApiSetLookup: true,
                    out CleanExportTarget target,
                    out string error
                )
            )
            {
                incomplete = true;
                findings.Add($"exportSetup:{dll}!{name}:{error}");
                continue;
            }
            if (CheckCriticalExports([new CriticalExport(dll, name, target)], findings))
                detected = true;
        }

        string status =
            detected ? "detected"
            : incomplete ? "unavailable"
            : "clear";
        return (status, status == "clear" ? null : Compact(findings));
    }

    private bool EnsureCriticalExports(LoadedModule[] modules, List<string> findings, ref bool incomplete)
    {
        if (criticalExports != null)
            return true;
        var built = new List<CriticalExport>(CriticalApis.Length);
        bool complete = true;
        foreach (var (dll, name) in CriticalApis)
        {
            LoadedModule? root = FindModuleByName(modules, dll);
            if (root is not { } rootModule)
            {
                complete = false;
                findings.Add($"missingModule:{dll}");
                continue;
            }
            if (
                !TryResolveCleanTarget(
                    rootModule.Base,
                    name,
                    0,
                    modules,
                    allowApiSetLookup: true,
                    out CleanExportTarget target,
                    out string error
                )
            )
            {
                complete = false;
                findings.Add($"exportSetup:{dll}!{name}:{error}");
                continue;
            }
            built.Add(new CriticalExport(dll, name, target));
        }
        if (!complete)
        {
            incomplete = true;
            return false;
        }
        criticalExports = [.. built];
        return true;
    }

    private bool TryResolveCleanTarget(
        nint module,
        string exportName,
        int depth,
        LoadedModule[] modules,
        bool allowApiSetLookup,
        out CleanExportTarget target,
        out string error
    )
    {
        target = null!;
        error = "";
        if (depth > 8)
        {
            error = "forwarderDepth";
            return false;
        }
        LoadedModule? info = FindModule(modules, module);
        string path = info is { } loaded ? ModuleAudit.Normalize(loaded.Path) : "";
        if (path.Length == 0)
        {
            error = "path";
            return false;
        }
        PeImage? image = cleanImages.Get(module, path, out string imageError);
        if (image == null)
        {
            error = imageError;
            return false;
        }
        if (!image.TryGetExport(exportName, out uint rva, out string? forwarder, out string exportError))
        {
            error = exportError;
            return false;
        }
        if (forwarder != null)
        {
            int dot = forwarder.IndexOf('.');
            if (dot <= 0 || dot >= forwarder.Length - 1)
            {
                error = "forwarder";
                return false;
            }
            string targetDll = forwarder[..dot];
            string targetName = forwarder[(dot + 1)..];
            bool apiSet =
                targetDll.StartsWith("api-ms-", StringComparison.OrdinalIgnoreCase)
                || targetDll.StartsWith("ext-ms-", StringComparison.OrdinalIgnoreCase);
            LoadedModule? targetModule = null;
            if (!apiSet)
            {
                string fileName = targetDll.Contains('.') ? targetDll : targetDll + ".dll";
                targetModule = FindModuleByName(modules, fileName);
                if (targetModule is { } same && same.Base == module)
                    targetModule = null;
            }
            if (targetModule == null)
            {
                if (!allowApiSetLookup)
                {
                    error = "apiSet";
                    return false;
                }
                // API-set contracts are not loaded modules. Resolve the host through the final
                // address and then validate that host's clean export table below.
                nint forwarded = NativeWindows.GetProcAddress(module, exportName);
                if (forwarded == 0)
                {
                    error = "forwarderModule";
                    return false;
                }
                targetModule = FindModuleByAddress(modules, forwarded);
                if (targetModule == null)
                {
                    error = "forwarderModule";
                    return false;
                }
            }
            return TryResolveCleanTarget(
                targetModule.Value.Base,
                targetName,
                depth + 1,
                modules,
                allowApiSetLookup,
                out target,
                out error
            );
        }
        if (!image.TryGetExpectedBytes(rva, 32, out byte[] bytes))
        {
            error = "bytes";
            return false;
        }
        target = new CleanExportTarget(module, image.SizeOfImage, rva, bytes);
        return true;
    }

    private static unsafe bool CheckCriticalExports(CriticalExport[] exports, List<string> findings)
    {
        bool detected = false;
        foreach (var export in exports)
        {
            nint address = export.Target.Module + (nint)export.Target.Rva;
            string label = $"{export.RootDll}!{export.ExportName}";
            byte[] expected = export.Target.Bytes;
            ReadOnlySpan<byte> memory = new((void*)address, expected.Length);
            if (!memory.SequenceEqual(expected))
            {
                detected = true;
                findings.Add($"inlineHook:{label}");
            }
        }
        return detected;
    }

    private bool TryResolveCached(
        nint module,
        string name,
        LoadedModule[] modules,
        out CleanExportTarget target,
        out string error
    )
    {
        if (cleanTargets.TryGetValue((module, name), out CleanExportTarget? cached))
        {
            target = cached;
            error = "";
            return true;
        }
        if (!TryResolveCleanTarget(module, name, 0, modules, allowApiSetLookup: false, out target, out error))
            return false;
        cleanTargets[(module, name)] = target;
        return true;
    }

    private bool TryMatchSystemExport(
        string contractDll,
        string name,
        nint actual,
        LoadedModule[] modules,
        out bool anyResolved
    )
    {
        anyResolved = false;
        if (resolvedImportAddresses.TryGetValue((contractDll, name), out nint known))
        {
            anyResolved = true;
            return actual == known;
        }
        var tried = new HashSet<nint>();
        bool matched = false;
        bool resolvedAny = false;
        bool ResolveCandidate(LoadedModule candidate)
        {
            if (!tried.Add(candidate.Base))
                return false;
            if (!ModulePolicy.IsUnder(ModuleAudit.Normalize(candidate.Path), windowsRoot))
                return false;
            if (!TryResolveCached(candidate.Base, name, modules, out CleanExportTarget expected, out _))
                return false;
            resolvedAny = true;
            if (actual != expected.Module + (nint)expected.Rva)
                return false;
            resolvedImportAddresses[(contractDll, name)] = actual;
            return true;
        }
        void TryFile(string fileName)
        {
            if (matched)
                return;
            if (FindModuleByName(modules, fileName) is { } module && ResolveCandidate(module))
                matched = true;
        }
        bool crt =
            contractDll.StartsWith("api-ms-win-crt-", StringComparison.OrdinalIgnoreCase)
            || contractDll.StartsWith("ext-ms-win-crt-", StringComparison.OrdinalIgnoreCase);
        bool core =
            contractDll.StartsWith("api-ms-win-core-", StringComparison.OrdinalIgnoreCase)
            || contractDll.StartsWith("ext-ms-win-core-", StringComparison.OrdinalIgnoreCase)
            || string.Equals(contractDll, "kernel32.dll", StringComparison.OrdinalIgnoreCase);
        if (crt)
            TryFile("ucrtbase.dll");
        if (core)
        {
            TryFile("kernelbase.dll");
            TryFile("kernel32.dll");
            TryFile("ntdll.dll");
        }
        if (matched)
        {
            anyResolved = resolvedAny;
            return true;
        }
        foreach (var module in modules)
        {
            if (ResolveCandidate(module))
            {
                anyResolved = resolvedAny;
                return true;
            }
        }
        anyResolved = resolvedAny;
        return false;
    }

    private bool CheckImports(
        LoadedModule main,
        LoadedModule[] modules,
        List<string> findings,
        ref bool incomplete
    )
    {
        bool detected = false;
        nint b = main.Base;
        if (Marshal.ReadInt16(b, 0) != 0x5A4D)
        {
            incomplete = true;
            findings.Add("iat:header");
            return false;
        }
        int pe = Marshal.ReadInt32(b, 0x3C);
        if (pe <= 0 || PeSignatureAt(b, pe) != 0x00004550)
        {
            incomplete = true;
            findings.Add("iat:header");
            return false;
        }
        int optional = pe + 24;
        ushort optionalMagic = (ushort)Marshal.ReadInt16(b, optional);
        bool is64Bit = optionalMagic == 0x020B;
        if (!is64Bit && optionalMagic != 0x010B)
        {
            incomplete = true;
            findings.Add("iat:optional");
            return false;
        }
        int directoryOffset = optional + (is64Bit ? 112 : 96);
        uint directoryCount = unchecked((uint)Marshal.ReadInt32(b, optional + (is64Bit ? 108 : 92)));
        if (directoryCount <= 1)
            return false;
        uint importRva = unchecked((uint)Marshal.ReadInt32(b, directoryOffset + 8));
        uint importSize = unchecked((uint)Marshal.ReadInt32(b, directoryOffset + 12));
        uint sizeOfImage = unchecked((uint)Marshal.ReadInt32(b, optional + 56));
        if (importRva == 0 || importSize < 20)
            return false;
        if ((ulong)importRva + importSize > sizeOfImage)
        {
            incomplete = true;
            findings.Add("iat:bounds");
            return false;
        }
        int descriptorCount = (int)Math.Min(importSize / 20, 65536);
        for (int i = 0; i < descriptorCount; i++)
        {
            nint descriptor = At(b, importRva + (uint)(i * 20));
            uint originalFirstThunk = ReadU32(descriptor);
            uint nameRva = ReadU32(descriptor + 12);
            uint firstThunk = ReadU32(descriptor + 16);
            if (nameRva == 0 && firstThunk == 0)
                break;
            if (nameRva == 0 || firstThunk == 0)
            {
                incomplete = true;
                findings.Add("iat:descriptor");
                break;
            }
            string dll = ReadAsciiZ(At(b, nameRva), 260);
            if (dll.Length == 0)
            {
                incomplete = true;
                findings.Add("iat:moduleName");
                break;
            }
            LoadedModule? declaredModule = FindModuleByName(modules, dll);
            uint lookupRva = originalFirstThunk != 0 ? originalFirstThunk : firstThunk;
            int thunkSize = is64Bit ? 8 : 4;
            ulong ordinalFlag = is64Bit ? 0x8000000000000000UL : 0x80000000UL;
            for (int j = 0; j < 65536; j++)
            {
                nint lookupAddress = At(b, lookupRva + (uint)(j * thunkSize));
                ulong lookup = is64Bit ? ReadU64(lookupAddress) : ReadU32(lookupAddress);
                if (lookup == 0)
                    break;
                nint slot = At(b, firstThunk + (uint)(j * thunkSize));
                nint actual = Marshal.ReadIntPtr(slot);
                string? name = null;
                int ordinal = 0;
                if ((lookup & ordinalFlag) != 0)
                {
                    ordinal = (int)(lookup & 0xFFFF);
                }
                else
                {
                    uint importNameRva = is64Bit ? (uint)lookup : (uint)lookup & 0x7FFFFFFFu;
                    name = ReadAsciiZ(At(b, importNameRva + 2), 512);
                    if (name.Length == 0)
                    {
                        incomplete = true;
                        findings.Add("iat:importName");
                        continue;
                    }
                }
                string label = name ?? $"#{ordinal}";
                if (actual == 0)
                {
                    detected = true;
                    findings.Add($"iat:{dll}!{label}:null");
                    continue;
                }
                if (name == null)
                {
                    // The pinned executable imports by name only. Keep ordinal imports
                    // fail-closed if a future dependency introduces one.
                    LoadedModule? ordinalOwner = declaredModule ?? FindModuleByAddress(modules, actual);
                    nint ordinalExpected = ordinalOwner is { } ordinalModule
                        ? NativeWindows.GetProcAddressOrdinal(ordinalModule.Base, (nint)ordinal)
                        : 0;
                    if (ordinalExpected == 0)
                    {
                        incomplete = true;
                        findings.Add($"iatResolve:{dll}!#{ordinal}");
                    }
                    else if (actual != ordinalExpected)
                    {
                        detected = true;
                        findings.Add($"iat:{dll}!#{ordinal}");
                    }
                    continue;
                }
                if (declaredModule is { } declared)
                {
                    if (
                        TryResolveCached(
                            declared.Base,
                            name,
                            modules,
                            out CleanExportTarget expected,
                            out string resolveError
                        )
                    )
                    {
                        if (actual != expected.Module + (nint)expected.Rva)
                        {
                            detected = true;
                            findings.Add($"iat:{dll}!{label}");
                        }
                        continue;
                    }
                    if (resolveError != "apiSet")
                    {
                        incomplete = true;
                        findings.Add($"iatResolve:{dll}!{label}:{resolveError}");
                        continue;
                    }
                }
                // API-set contracts have no loaded module entry. Match the IAT slot against
                // a clean export of a loaded Windows module instead of trusting GetProcAddress.
                if (TryMatchSystemExport(dll, name, actual, modules, out bool anyResolved))
                    continue;
                if (anyResolved)
                {
                    detected = true;
                    findings.Add($"iat:{dll}!{label}");
                }
                else
                {
                    incomplete = true;
                    findings.Add($"iatResolve:{dll}!{label}:apiSet");
                }
            }
        }
        return detected;
    }

    private (string Status, string? Finding) CheckCodeIntegrity(LoadedModule[] modules)
    {
        var findings = new List<string>();
        bool detected = false;
        bool incomplete = false;
        if (FindMainModule(modules) is not { } mainModule)
        {
            incomplete = true;
            findings.Add("mainModule");
        }
        else
        {
            CheckImage("exe", mainModule, ref detected, ref incomplete, findings);
        }
        CheckLoadedPath(
            SteamApi.Library,
            expectedSteamApiPath,
            modules,
            ref detected,
            ref incomplete,
            findings
        );
        CheckLoadedPath("raylib.dll", expectedRaylibPath, modules, ref detected, ref incomplete, findings);

        string status =
            detected ? "detected"
            : incomplete ? "unavailable"
            : "clear";
        return (status, status == "clear" ? null : Compact(findings));
    }

    private void CheckLoadedPath(
        string label,
        string expectedPath,
        LoadedModule[] modules,
        ref bool detected,
        ref bool incomplete,
        List<string> findings
    )
    {
        foreach (var module in modules)
        {
            string path = ModuleAudit.Normalize(module.Path);
            if (path.Length == 0 || !string.Equals(path, expectedPath, StringComparison.OrdinalIgnoreCase))
                continue;
            CheckImage(label, module, ref detected, ref incomplete, findings);
            return;
        }
        // The module is verified against its pinned file before it is loaded. Modules not
        // loaded yet (raylib during startup, steam_api before SteamSession.Start) are skipped.
    }

    private void CheckImage(
        string label,
        LoadedModule module,
        ref bool detected,
        ref bool incomplete,
        List<string> findings
    )
    {
        string path = ModuleAudit.Normalize(module.Path);
        if (path.Length == 0)
        {
            incomplete = true;
            findings.Add($"code:{label}:path");
            return;
        }
        PeImage? image = cleanImages.Get(module.Base, path, out string error);
        if (image == null)
        {
            incomplete = true;
            findings.Add($"code:{label}:{error}");
            return;
        }
        if (!image.MatchesMemory(module.Base, out string? section))
        {
            detected = true;
            findings.Add($"code:{label}:{section ?? "?"}");
        }
    }

    private (string Signature, string Emulator, string? Finding) CheckSteamApi(LoadedModule[]? modules)
    {
        string signature = signatures.Get(expectedSteamApiPath);
        if (steamApiFileStatus == "mismatch")
            return (signature, "detected", "apiFile");
        if (steamApiFileStatus != "match")
            return (signature, "unavailable", "apiFile");
        if (modules == null)
            return (signature, "unavailable", "moduleEnumeration");
        string? unexpected = null;
        foreach (var module in modules)
        {
            string path = ModuleAudit.Normalize(module.Path);
            string name = path.Length != 0 ? Path.GetFileName(path) : module.Name;
            if (
                name.StartsWith("steam_api", StringComparison.OrdinalIgnoreCase)
                && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(path, expectedSteamApiPath, StringComparison.OrdinalIgnoreCase)
            )
            {
                unexpected ??= name;
            }
        }
        if (unexpected != null)
            return (signature, "detected", $"unexpectedModule:{unexpected}");
        if (signature == "invalid")
            return (signature, "detected", "apiSignature");
        if (signature != "valid")
            return (signature, "unavailable", "apiSignature");
        return (signature, "clear", null);
    }

    private static string Compact(List<string> findings)
    {
        const int maximum = 5;
        string value = string.Join(", ", findings.Take(maximum));
        return findings.Count > maximum ? $"{value}, +{findings.Count - maximum}" : value;
    }

    private static nint At(nint baseAddress, uint rva) => unchecked(baseAddress + (nint)rva);

    private static uint ReadU32(nint address) => unchecked((uint)Marshal.ReadInt32(address));

    private static ulong ReadU64(nint address) => unchecked((ulong)Marshal.ReadInt64(address));

    private static int PeSignatureAt(nint baseAddress, int offset) => Marshal.ReadInt32(baseAddress, offset);

    private static string ReadAsciiZ(nint address, int maximum)
    {
        var bytes = new List<byte>();
        for (int i = 0; i < maximum; i++)
        {
            byte value = Marshal.ReadByte(address, i);
            if (value == 0)
                break;
            bytes.Add(value);
        }
        return bytes.Count == 0 ? "" : Encoding.ASCII.GetString([.. bytes]);
    }

    private sealed record CleanExportTarget(nint Module, uint Size, uint Rva, byte[] Bytes);

    private sealed record CriticalExport(string RootDll, string ExportName, CleanExportTarget Target);

    private sealed class CleanImageCache
    {
        private readonly Dictionary<nint, Entry> entries = [];

        public PeImage? Get(nint module, string path, out string error)
        {
            error = "";
            if (
                entries.TryGetValue(module, out Entry? entry)
                && string.Equals(entry.Path, path, StringComparison.OrdinalIgnoreCase)
            )
                return entry.Image;
            PeImage? image = PeImage.Load(path, module, out error);
            if (image != null)
                entries[module] = new Entry(path, image);
            return image;
        }

        private sealed record Entry(string Path, PeImage Image);
    }
}
