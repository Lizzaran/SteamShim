using System.Runtime.InteropServices;
using System.Text;

namespace SteamShim.Demo;

internal sealed partial class RuntimeProtection
{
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
        target = new CleanExportTarget(module, rva, bytes);
        return true;
    }

    private static bool CheckCriticalExports(CriticalExport[] exports, List<string> findings)
    {
        bool detected = false;
        foreach (var export in exports)
        {
            nint address = export.Target.Module + (nint)export.Target.Rva;
            string label = $"{export.RootDll}!{export.ExportName}";
            byte[] expected = export.Target.Bytes;
            byte[] actual = new byte[expected.Length];
            if (!HookAudit.TryReadBytes(address, actual) || !actual.AsSpan().SequenceEqual(expected))
            {
                detected = true;
                findings.Add($"inlineHook:{label}");
            }
        }
        return detected;
    }

    private bool CheckAuditedExport(CriticalExport export, LoadedModule[] modules, List<string> findings)
    {
        nint address = export.Target.Module + (nint)export.Target.Rva;
        string label = $"{export.RootDll}!{export.ExportName}";
        byte[] expected = export.Target.Bytes;
        byte[] actual = new byte[expected.Length];
        if (!HookAudit.TryReadBytes(address, actual))
        {
            // A hook that made the audited export unreadable is not evidence of
            // a clean prologue; report it as a finding instead of touching the
            // page with a raw read.
            findings.Add($"unreadableExport:{label}");
            return true;
        }
        if (actual.AsSpan().SequenceEqual(expected))
            return false;
        if (HookAudit.IsValveOverlayHook(address, modules, IsValveSignedModule, out _))
            return false;
        findings.Add($"inlineHook:{label}");
        return true;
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
}
