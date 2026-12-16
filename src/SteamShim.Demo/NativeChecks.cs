using System.Runtime.InteropServices;

namespace SteamShim.Demo;

internal readonly record struct LoadedModule(nint Base, uint Size, string Name, string Path);

internal readonly record struct DebuggerSignals(
    bool Api,
    bool Remote,
    bool Peb,
    bool GlobalFlags,
    bool DebugPort,
    bool DebugObject,
    bool DebugFlags,
    bool HardwareBreakpoint
)
{
    public bool Any =>
        Api || Remote || Peb || GlobalFlags || DebugPort || DebugObject || DebugFlags || HardwareBreakpoint;

    public string Describe()
    {
        var reasons = new List<string>();
        if (Api)
            reasons.Add("api");
        if (Remote)
            reasons.Add("remote");
        if (Peb)
            reasons.Add("peb");
        if (GlobalFlags)
            reasons.Add("globalFlags");
        if (DebugPort)
            reasons.Add("port");
        if (DebugObject)
            reasons.Add("object");
        if (DebugFlags)
            reasons.Add("flags");
        if (HardwareBreakpoint)
            reasons.Add("hardwareBreakpoint");
        return string.Join(",", reasons);
    }
}

internal static class DebuggerChecks
{
    private const int ProcessBasicInformation = 0;
    private const int ProcessDebugPort = 7;
    private const int ProcessDebugObjectHandle = 30;
    private const int ProcessDebugFlags = 31;
    private const int PortNotSet = unchecked((int)0xC0000353);

    internal static unsafe string Inspect(out string? finding)
    {
        finding = null;
        bool api = false,
            remote = false,
            peb = false,
            globalFlags = false,
            debugPort = false,
            debugObject = false,
            debugFlags = false,
            hardware = false;
        bool incomplete = false;
        var incompleteReasons = new List<string>();
        try
        {
            nint process = NativeWindows.GetCurrentProcess();
            api = NativeWindows.IsDebuggerPresent() != 0;
            if (NativeWindows.CheckRemoteDebuggerPresent(process, out int remotePresent) == 0)
            {
                incomplete = true;
                incompleteReasons.Add("remote");
            }
            else
                remote = remotePresent != 0;

            if (
                NativeWindows.NtQueryInformationProcessBasic(
                    process,
                    ProcessBasicInformation,
                    out NativeWindows.ProcessBasicInformationData basic,
                    sizeof(NativeWindows.ProcessBasicInformationData),
                    out _
                ) != 0
                || basic.PebBaseAddress == 0
            )
            {
                incomplete = true;
                incompleteReasons.Add("peb");
            }
            else
            {
                peb = Marshal.ReadByte(basic.PebBaseAddress, 2) != 0;
                int globalFlagsOffset = IntPtr.Size == 8 ? 0xBC : 0x68;
                globalFlags = (Marshal.ReadInt32(basic.PebBaseAddress, globalFlagsOffset) & 0x70) != 0;
            }

            if (
                NativeWindows.NtQueryInformationProcessValue(
                    process,
                    ProcessDebugPort,
                    out nint port,
                    sizeof(nint),
                    out _
                ) != 0
            )
            {
                incomplete = true;
                incompleteReasons.Add("port");
            }
            else
                debugPort = port != 0;

            int objectStatus = NativeWindows.NtQueryInformationProcessValue(
                process,
                ProcessDebugObjectHandle,
                out nint debugObjectHandle,
                sizeof(nint),
                out _
            );
            if (objectStatus == 0)
                debugObject = debugObjectHandle != 0;
            else if (objectStatus != PortNotSet)
            {
                incomplete = true;
                incompleteReasons.Add("object");
            }

            if (
                NativeWindows.NtQueryInformationProcessValue(
                    process,
                    ProcessDebugFlags,
                    out nint noDebugInherit,
                    4,
                    out _
                ) != 0
            )
            {
                incomplete = true;
                incompleteReasons.Add("flags");
            }
            else
                debugFlags = noDebugInherit == 0;

            // CONTEXT needs 16-byte alignment. The stack slot of a managed local is not
            // guaranteed to provide it, which makes GetThreadContext fail with ERROR_NOACCESS.
            int contextSize = IntPtr.Size == 8 ? 1232 : 716;
            void* contextMemory = NativeMemory.AlignedAlloc((nuint)contextSize, 16);
            try
            {
                NativeMemory.Clear(contextMemory, (nuint)contextSize);
                int contextResult;
                if (IntPtr.Size == 8)
                {
                    var context = (NativeWindows.ThreadContext64*)contextMemory;
                    context->ContextFlags = 0x00100010;
                    contextResult = NativeWindows.GetThreadContext(
                        NativeWindows.GetCurrentThread(),
                        (nint)context
                    );
                    if (contextResult != 0)
                    {
                        ulong enabled = context->Dr7 & 0xFF;
                        hardware =
                            ((enabled & 0x03) != 0 && context->Dr0 != 0)
                            || ((enabled & 0x0C) != 0 && context->Dr1 != 0)
                            || ((enabled & 0x30) != 0 && context->Dr2 != 0)
                            || ((enabled & 0xC0) != 0 && context->Dr3 != 0);
                    }
                }
                else
                {
                    var context = (NativeWindows.ThreadContext32*)contextMemory;
                    context->ContextFlags = 0x00010010;
                    contextResult = NativeWindows.GetThreadContext(
                        NativeWindows.GetCurrentThread(),
                        (nint)context
                    );
                    if (contextResult != 0)
                    {
                        uint enabled = context->Dr7 & 0xFF;
                        hardware =
                            ((enabled & 0x03) != 0 && context->Dr0 != 0)
                            || ((enabled & 0x0C) != 0 && context->Dr1 != 0)
                            || ((enabled & 0x30) != 0 && context->Dr2 != 0)
                            || ((enabled & 0xC0) != 0 && context->Dr3 != 0);
                    }
                }
                if (contextResult == 0)
                {
                    incomplete = true;
                    incompleteReasons.Add($"context:{Marshal.GetLastWin32Error()}");
                }
            }
            finally
            {
                NativeMemory.AlignedFree(contextMemory);
            }
        }
        catch (Exception ex)
            when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            incomplete = true;
            incompleteReasons.Add("api");
        }

        var signals = new DebuggerSignals(
            api,
            remote,
            peb,
            globalFlags,
            debugPort,
            debugObject,
            debugFlags,
            hardware
        );
        string status = Classify(signals, incomplete);
        finding = status switch
        {
            "detected" => signals.Describe(),
            "unavailable" => incompleteReasons.Count == 0
                ? "probeUnavailable"
                : string.Join(",", incompleteReasons),
            _ => null,
        };
        return status;
    }

    internal static string Classify(DebuggerSignals signals, bool incomplete) =>
        signals.Any ? "detected"
        : incomplete ? "unavailable"
        : "clear";
}

internal static unsafe class NativeWindows
{
    internal const uint SnapshotModule = 0x00000008;
    internal const uint SnapshotModule32 = 0x00000010;

    [DllImport("kernel32.dll", ExactSpelling = true)]
    internal static extern int IsDebuggerPresent();

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    internal static extern int CheckRemoteDebuggerPresent(nint process, out int present);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    internal static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    internal static extern nint GetCurrentThread();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    internal static extern uint GetCurrentProcessId();

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    internal static extern int GetThreadContext(nint thread, nint context);

    [DllImport("ntdll.dll", ExactSpelling = true, EntryPoint = "NtQueryInformationProcess")]
    internal static extern int NtQueryInformationProcessValue(
        nint process,
        int informationClass,
        out nint value,
        int length,
        out int returnLength
    );

    [DllImport("ntdll.dll", ExactSpelling = true, EntryPoint = "NtQueryInformationProcess")]
    internal static extern int NtQueryInformationProcessBasic(
        nint process,
        int informationClass,
        out ProcessBasicInformationData information,
        int length,
        out int returnLength
    );

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern nint CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "Module32FirstW")]
    internal static extern int Module32First(nint snapshot, ref ModuleEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "Module32NextW")]
    internal static extern int Module32Next(nint snapshot, ref ModuleEntry32 entry);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    internal static extern int CloseHandle(nint handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)]
    internal static extern nint GetProcAddress(nint module, string procName);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, EntryPoint = "GetProcAddress")]
    internal static extern nint GetProcAddressOrdinal(nint module, nint ordinal);

    [DllImport("wintrust.dll", ExactSpelling = true, PreserveSig = true)]
    internal static extern int WinVerifyTrust(nint window, ref Guid action, nint data);

    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessBasicInformationData
    {
        public nint ExitStatus;
        public nint PebBaseAddress;
        public nint AffinityMask;
        public nint BasePriority;
        public nint UniqueProcessId;
        public nint InheritedFromUniqueProcessId;
    }

    [StructLayout(LayoutKind.Explicit, Size = 1232)]
    internal struct ThreadContext64
    {
        [FieldOffset(0x30)]
        public uint ContextFlags;

        [FieldOffset(0x48)]
        public ulong Dr0;

        [FieldOffset(0x50)]
        public ulong Dr1;

        [FieldOffset(0x58)]
        public ulong Dr2;

        [FieldOffset(0x60)]
        public ulong Dr3;

        [FieldOffset(0x68)]
        public ulong Dr6;

        [FieldOffset(0x70)]
        public ulong Dr7;
    }

    [StructLayout(LayoutKind.Explicit, Size = 716)]
    internal struct ThreadContext32
    {
        [FieldOffset(0x00)]
        public uint ContextFlags;

        [FieldOffset(0x04)]
        public uint Dr0;

        [FieldOffset(0x08)]
        public uint Dr1;

        [FieldOffset(0x0C)]
        public uint Dr2;

        [FieldOffset(0x10)]
        public uint Dr3;

        [FieldOffset(0x14)]
        public uint Dr6;

        [FieldOffset(0x18)]
        public uint Dr7;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct ModuleEntry32
    {
        public uint Size;
        public uint ModuleId;
        public uint ProcessId;
        public uint GlobalCount;
        public uint ProcessCount;
        public nint BaseAddress;
        public uint BaseSize;
        public nint ModuleHandle;
        public fixed char ModuleName[256];
        public fixed char ExePath[260];

        public readonly string Name
        {
            get
            {
                fixed (char* value = ModuleName)
                    return new string(value);
            }
        }

        public readonly string Path
        {
            get
            {
                fixed (char* value = ExePath)
                    return new string(value);
            }
        }
    }

    internal static LoadedModule[]? EnumerateModules(out string? error)
    {
        error = null;
        nint snapshot = CreateToolhelp32Snapshot(SnapshotModule | SnapshotModule32, GetCurrentProcessId());
        if (snapshot == 0 || snapshot == -1)
        {
            error = "snapshot";
            return null;
        }
        try
        {
            var modules = new List<LoadedModule>();
            var entry = new ModuleEntry32 { Size = (uint)sizeof(ModuleEntry32) };
            if (Module32First(snapshot, ref entry) == 0)
            {
                error = "first";
                return null;
            }
            do
            {
                modules.Add(new LoadedModule(entry.BaseAddress, entry.BaseSize, entry.Name, entry.Path));
            } while (Module32Next(snapshot, ref entry) != 0);
            return [.. modules];
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }
}

internal sealed class SignatureCache
{
    private readonly Dictionary<string, string> results = new(StringComparer.OrdinalIgnoreCase);

    public string Get(string path)
    {
        if (results.TryGetValue(path, out string? cached))
            return cached;
        string status = SignatureVerifier.Verify(path);
        results[path] = status;
        return status;
    }
}

internal static unsafe class SignatureVerifier
{
    [StructLayout(LayoutKind.Sequential)]
    private struct WintrustFileInfo
    {
        public uint Size;
        public char* FilePath;
        public nint FileHandle;
        public nint KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WintrustData
    {
        public uint Size;
        public nint PolicyCallbackData;
        public nint SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public WintrustFileInfo* File;
        public uint StateAction;
        public nint StateData;
        public nint UrlReference;
        public uint ProviderFlags;
        public uint UiContext;
        public nint SignatureSettings;
    }

    internal static string Verify(string path)
    {
        if (!File.Exists(path))
            return "unavailable";
        try
        {
            var action = new Guid("00aac56b-cd44-11d0-8cc2-00c04fc295ee");
            int result;
            fixed (char* filePath = path)
            {
                var file = new WintrustFileInfo
                {
                    Size = (uint)sizeof(WintrustFileInfo),
                    FilePath = filePath,
                };
                var data = new WintrustData
                {
                    Size = (uint)sizeof(WintrustData),
                    UiChoice = 2,
                    RevocationChecks = 0,
                    UnionChoice = 1,
                    File = &file,
                    StateAction = 1,
                    ProviderFlags = 0x1010,
                };
                result = NativeWindows.WinVerifyTrust(0, ref action, (nint)(&data));
                if (data.StateData != 0)
                {
                    data.StateAction = 2;
                    _ = NativeWindows.WinVerifyTrust(0, ref action, (nint)(&data));
                }
            }
            return result == 0 ? "valid" : "invalid";
        }
        catch (Exception ex)
            when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return "unavailable";
        }
    }
}

internal static class ModulePolicy
{
    internal static string? Suspicion(
        string? fullPath,
        string? fileName,
        string windowsRoot,
        string appRoot,
        IReadOnlySet<string> expectedAppFiles,
        bool signatureTrusted,
        string tempRoot,
        bool allowAnyAppModule
    )
    {
        if (string.IsNullOrEmpty(fullPath) || string.IsNullOrEmpty(fileName))
            return "moduleWithoutPath";
        if (IsUnder(fullPath, windowsRoot))
            return null;
        if (IsUnder(fullPath, appRoot))
        {
            if (allowAnyAppModule)
                return null;
            string directory = Path.GetDirectoryName(fullPath) ?? "";
            if (
                string.Equals(directory, appRoot, StringComparison.OrdinalIgnoreCase)
                && expectedAppFiles.Contains(fileName)
            )
                return null;
            return "unexpectedAppModule";
        }
        if (expectedAppFiles.Contains(fileName))
            return "unexpectedAppModuleCopy";
        if (IsUnder(fullPath, tempRoot))
            return "tempModule";
        return signatureTrusted ? null : "untrustedModule";
    }

    internal static bool IsUnder(string path, string root)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(root))
            return false;
        string prefix = root.EndsWith('\\') ? root : root + "\\";
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}

internal sealed class ModuleAudit
{
    private readonly string windowsRoot;
    private readonly string appRoot;
    private readonly string tempRoot;
    private readonly HashSet<string> expectedAppFiles;
    private readonly bool allowAnyAppModule;
    private readonly SignatureCache signatures;

    public ModuleAudit(
        string windowsRoot,
        string appRoot,
        string tempRoot,
        IEnumerable<string> expectedAppFiles,
        bool allowAnyAppModule,
        SignatureCache signatures
    )
    {
        this.windowsRoot = windowsRoot;
        this.appRoot = appRoot;
        this.tempRoot = tempRoot;
        this.expectedAppFiles = new(expectedAppFiles, StringComparer.OrdinalIgnoreCase);
        this.allowAnyAppModule = allowAnyAppModule;
        this.signatures = signatures;
    }

    public (string Status, string? Finding) Inspect(LoadedModule[]? modules)
    {
        if (modules == null)
            return ("unavailable", "moduleEnumeration");
        var suspicious = new List<string>();
        foreach (var module in modules)
        {
            string fullPath = Normalize(module.Path);
            string fileName = fullPath.Length != 0 ? Path.GetFileName(fullPath) : module.Name;
            bool signatureTrusted = false;
            if (
                fullPath.Length != 0
                && !ModulePolicy.IsUnder(fullPath, windowsRoot)
                && !ModulePolicy.IsUnder(fullPath, appRoot)
                && !ModulePolicy.IsUnder(fullPath, tempRoot)
                && !expectedAppFiles.Contains(fileName)
            )
                signatureTrusted = signatures.Get(fullPath) == "valid";
            string? reason = ModulePolicy.Suspicion(
                fullPath,
                fileName,
                windowsRoot,
                appRoot,
                expectedAppFiles,
                signatureTrusted,
                tempRoot,
                allowAnyAppModule
            );
            if (reason != null)
                suspicious.Add($"{reason}:{fileName}");
        }
        if (suspicious.Count == 0)
            return ("clear", null);
        string finding =
            string.Join(", ", suspicious.Take(3))
            + (suspicious.Count > 3 ? $", +{suspicious.Count - 3}" : "");
        return ("detected", finding);
    }

    internal static string Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "";
        try
        {
            string value = path;
            if (value.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                value = @"\\" + value[8..];
            else if (value.StartsWith(@"\\?\", StringComparison.Ordinal))
                value = value[4..];
            string full = Path.GetFullPath(value);
            return full.Length > 3 ? full.TrimEnd('\\') : full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return "";
        }
    }
}
