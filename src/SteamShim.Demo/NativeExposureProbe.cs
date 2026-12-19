using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace SteamShim.Demo;

/// <summary>
/// Native implementation of the exposure observations. All probes are
/// read-only with respect to the process state; the client lookup uses
/// LoadLibraryW deliberately because that is the exact API redirected by the
/// shim. The reference is released again unless the returned module is the
/// hidden/renamed shim handle.
/// </summary>
internal sealed class NativeExposureProbe : IExposureProbe
{
    internal const string ActiveProcessRegistryKey = @"Software\Valve\Steam\ActiveProcess";

    private const uint KeyQueryValue = 0x0001;
    private const uint KeyWow6464 = 0x0100;
    private const uint KeyWow6432 = 0x0200;
    private const uint RegSz = 1;
    private const uint RegExpandSz = 2;
    private const uint StatusObjectNameNotFound = 0xC0000034;
    private const uint StatusBufferTooSmall = 0xC0000023;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const nint HkeyCurrentUser = unchecked((nint)(int)0x80000001);

    private readonly Dictionary<string, SignedModuleObservation?> signedModules = new(
        StringComparer.OrdinalIgnoreCase
    );
    private readonly IRegistryAccessor registryAccessor;
    private ClientObservation? client;
    private IReadOnlyDictionary<string, string>? environment;
    private IReadOnlyList<RegistryObservation>? registry;
    private LocalArtifactsObservation? localArtifacts;
    private NamedDetectionObservation? namedDetection;

    internal NativeExposureProbe(IRegistryAccessor? registryAccessor = null) =>
        this.registryAccessor = registryAccessor ?? new WindowsRegistryAccessor();

    public IReadOnlyDictionary<string, string> ObserveEnvironment()
    {
        if (environment is not null)
            return environment;
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry item in Environment.GetEnvironmentVariables())
        {
            if (item.Key is string key && item.Value is string value)
                values[key] = value;
        }
        environment = values;
        return values;
    }

    public ClientObservation ObserveClient()
    {
        if (client is not null)
            return client;

        nint loaded = LoadLibraryW(ExposureAudit.SteamClientLibrary);
        nint module = GetModuleHandleW(ExposureAudit.SteamClientLibrary);
        string loadedPath = ModulePath(loaded);
        string modulePath = ModulePath(module);
        string[] exports = [];
        string? exportError = null;
        nint exportHandle = loaded != 0 ? loaded : module;
        if (exportHandle == 0)
        {
            exportError = "steamclient is not loaded";
        }
        else
        {
            exports = ReadExportNames(exportHandle, out exportError);
        }

        if (loaded != 0 && loaded == module && !ExposureAudit.IsShimModulePath(loadedPath))
            _ = FreeLibrary(loaded);

        client = new(
            loaded,
            module,
            InspectSigned(loadedPath),
            InspectSigned(modulePath),
            exports,
            exportError
        );
        return client;
    }

    public IReadOnlyList<RegistryObservation> ObserveRegistry()
    {
        if (registry is not null)
            return registry;

        var result = new List<RegistryObservation>();
        (string View, uint Flags)[] views = [("x64", KeyWow6464), ("x86", KeyWow6432)];
        string[] valueNames = ["SteamClientDll", "SteamClientDll64"];
        foreach (var (viewName, viewFlags) in views)
        {
            if (!registryAccessor.TryRead(ActiveProcessRegistryKey, viewFlags, valueNames, out var values))
                continue;
            foreach (var value in values)
            {
                SignedModuleObservation? apiModule = SignedOrNull(value.ApiPath);
                result.Add(
                    new(viewName, value.ValueName, value.ApiPath, value.DirectPath, apiModule, value.Error)
                );
            }
        }
        registry = result;
        return result;
    }

    public HookObservation ObserveHooks(RuntimeProtection? runtime)
    {
        if (runtime is null)
            return new("unavailable", "runtime protection instance is unavailable");
        (string status, string? finding) = runtime.AuditHooks();
        return new(status, finding);
    }

    public NamedDetectionObservation ObserveNamedDetection()
    {
        if (namedDetection is not null)
            return namedDetection;
        NamedObjectScan events = NamedObjectProbe.FindEvents("");
        IniMapExposure map = IniMapDetection.Inspect();
        namedDetection = new([.. events.Names], events.Error, map);
        return namedDetection;
    }

    public LocalArtifactsObservation ObserveLocalArtifacts()
    {
        if (localArtifacts is not null)
            return localArtifacts;

        var files = new List<string>();
        string? error = null;
        try
        {
            foreach (string file in Directory.EnumerateFiles(AppContext.BaseDirectory))
                files.Add(Path.GetFileName(file));
        }
        catch (Exception exception)
            when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error = $"{exception.GetType().Name}: {exception.Message}";
        }

        var windows = new List<string>();
        EnumWindows(
            (window, _) =>
            {
                GetWindowThreadProcessId(window, out uint processId);
                if (processId != (uint)Environment.ProcessId || !IsWindowVisible(window))
                    return true;
                int length = GetWindowTextLengthW(window);
                if (length <= 0)
                    return true;
                var title = new StringBuilder(length + 1);
                _ = GetWindowTextW(window, title, title.Capacity);
                if (title.Length > 0)
                    windows.Add(title.ToString());
                return true;
            },
            0
        );

        string localRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SteamShim"
        );
        string? localData = Directory.Exists(localRoot) ? localRoot : null;
        string welcomeMarker = Path.Combine(
            localRoot,
            "Games",
            Product.AppId.ToString(CultureInfo.InvariantCulture),
            "welcome.mark"
        );
        localArtifacts = new(
            [.. files.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)],
            [.. windows.OrderBy(title => title, StringComparer.OrdinalIgnoreCase)],
            localData,
            File.Exists(welcomeMarker) ? welcomeMarker : null,
            error
        );
        return localArtifacts;
    }

    public IReadOnlyList<string> ObserveLoaderProcesses()
    {
        Process[] processes =
        [
            .. Process.GetProcessesByName("SteamShim.Loader"),
            .. Process.GetProcessesByName("SteamShim.Loader.x86"),
        ];
        try
        {
            return
            [
                .. processes
                    .OrderBy(process => process.Id)
                    .Select(process => $"{process.ProcessName}:{process.Id}"),
            ];
        }
        finally
        {
            foreach (Process process in processes)
                process.Dispose();
        }
    }

    private SignedModuleObservation? InspectSigned(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        if (signedModules.TryGetValue(path, out SignedModuleObservation? cached))
            return cached;

        string status = SignatureVerifier.Verify(path);
        string? publisher = status == "valid" ? Publisher(path) : null;
        var result = new SignedModuleObservation(path, status, publisher);
        signedModules[path] = result;
        return result;
    }

    private SignedModuleObservation? SignedOrNull(string? path) => InspectSigned(path);

    private static string ModulePath(nint module)
    {
        if (module == 0)
            return "";
        var buffer = new StringBuilder(32768);
        uint length = GetModuleFileNameW(module, buffer, buffer.Capacity);
        string path = ReportedPath(buffer, length, buffer.Capacity);
        if (path.Length > 0)
            return path;
        // PEB-cloaked modules can have their loader name wiped so that
        // GetModuleFileNameW reports a length that was not actually written.
        // The mapped-file name still resolves the hidden image without touching
        // the loader lists.
        return MappedPath(module) ?? "";
    }

    internal static string ReportedPath(StringBuilder buffer, uint reportedLength, int capacity)
    {
        if (reportedLength == 0 || reportedLength >= (uint)capacity || reportedLength > (uint)buffer.Length)
            return "";
        return buffer.ToString(0, (int)reportedLength);
    }

    private static string? Publisher(string path)
    {
        try
        {
#pragma warning disable SYSLIB0057 // Signed-file certificate extraction is the Win32 API this probe needs.
            using X509Certificate certificate = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
            using var parsed = new X509Certificate2(certificate);
            return parsed.GetNameInfo(X509NameType.SimpleName, false);
        }
        catch (Exception error)
            when (error
                    is CryptographicException
                        or IOException
                        or UnauthorizedAccessException
                        or ArgumentException
                        or PlatformNotSupportedException
            )
        {
            return null;
        }
    }

    private static string? MappedPath(nint address)
    {
        var buffer = new StringBuilder(1024);
        uint length = GetMappedFileNameW(GetCurrentProcess(), address, buffer, buffer.Capacity);
        string path = ReportedPath(buffer, length, buffer.Capacity);
        return path.Length > 0 ? path : null;
    }

    private static bool TryRead(nint address, byte[] buffer)
    {
        if (address == 0 || buffer.Length == 0)
            return false;
        return ReadProcessMemory(GetCurrentProcess(), address, buffer, (nuint)buffer.Length, out nuint read)
            && read == (nuint)buffer.Length;
    }

    private static string[] ReadExportNames(nint module, out string? error)
    {
        error = null;
        if (module == 0)
        {
            error = "module handle is null";
            return [];
        }

        var dos = new byte[0x40];
        if (!TryRead(module, dos) || dos[0] != (byte)'M' || dos[1] != (byte)'Z')
        {
            error = "missing MZ header";
            return [];
        }
        int peOffset = unchecked((int)ReadU32(dos, 0x3C));
        if (peOffset <= 0 || peOffset > 0x100000)
        {
            error = "invalid PE offset";
            return [];
        }
        var nt = new byte[24];
        if (!TryRead(module + peOffset, nt) || ReadU32(nt, 0) != 0x00004550)
        {
            error = "missing PE signature";
            return [];
        }
        var magicBytes = new byte[2];
        if (!TryRead(module + peOffset + 24, magicBytes))
        {
            error = "unreadable optional header";
            return [];
        }
        ushort magic = BitConverter.ToUInt16(magicBytes, 0);
        bool is64Bit = magic == 0x020B;
        if (!is64Bit && magic != 0x010B)
        {
            error = "unsupported optional header";
            return [];
        }
        int optional = peOffset + 24;
        int directoryOffset = optional + (is64Bit ? 112 : 96);
        var exportEntry = new byte[8];
        if (!TryRead(module + directoryOffset, exportEntry))
        {
            error = "unreadable export directory entry";
            return [];
        }
        uint exportRva = ReadU32(exportEntry, 0);
        uint exportSize = ReadU32(exportEntry, 4);
        if (exportRva == 0 || exportSize < 40)
        {
            error = "no export directory";
            return [];
        }
        var exportDirectory = new byte[40];
        if (!TryRead(module + (nint)exportRva, exportDirectory))
        {
            error = "unreadable export directory";
            return [];
        }
        uint nameCount = ReadU32(exportDirectory, 24);
        uint namesRva = ReadU32(exportDirectory, 32);
        if (nameCount > 65536)
        {
            error = "invalid export name count";
            return [];
        }
        var names = new string[nameCount];
        for (uint index = 0; index < nameCount; index++)
        {
            var pointer = new byte[4];
            if (!TryRead(module + (nint)(namesRva + index * 4), pointer))
            {
                error = "unreadable export name RVA";
                return [];
            }
            uint nameRva = ReadU32(pointer, 0);
            string? name = ReadAsciiCString(module + (nint)nameRva, 512);
            if (name is null)
            {
                error = "unreadable export name";
                return [];
            }
            names[index] = name;
        }
        return names;
    }

    internal static string[] ModuleExportNames(nint module) => ReadExportNames(module, out _);

    internal static string ModulePathForTesting(nint module) => ModulePath(module);

    private static string? ReadAsciiCString(nint address, int maximum)
    {
        var bytes = new List<byte>(32);
        for (int offset = 0; offset < maximum; offset += 32)
        {
            int count = Math.Min(32, maximum - offset);
            var chunk = new byte[count];
            if (!TryRead(address + offset, chunk))
                return bytes.Count == 0 ? null : Encoding.ASCII.GetString([.. bytes]);
            foreach (byte value in chunk)
            {
                if (value == 0)
                    return Encoding.ASCII.GetString([.. bytes]);
                bytes.Add(value);
            }
        }
        return null;
    }

    private static uint ReadU32(byte[] data, int offset) => BitConverter.ToUInt32(data, offset);

    private static (string? Path, bool Absent, string? Error) QueryWin32Registry(nint key, string valueName)
    {
        var buffer = new byte[65536];
        uint size = (uint)buffer.Length;
        int result = RegQueryValueExW(key, valueName, 0, out uint type, buffer, ref size);
        if (result is ErrorFileNotFound or ErrorPathNotFound)
            return (null, true, null);
        if (result != 0)
            return (null, false, $"RegQueryValueExW={result}");
        if (type is not (RegSz or RegExpandSz))
            return (null, false, $"RegQueryValueExW type={type}");
        int length = (int)Math.Min(size, (uint)buffer.Length);
        string path = Encoding.Unicode.GetString(buffer, 0, length).TrimEnd('\0');
        return (path, false, null);
    }

    private static (string? Path, bool Absent, string? Error) QueryNativeRegistry(nint key, string valueName)
    {
        nint nameBuffer = Marshal.StringToHGlobalUni(valueName);
        try
        {
            int capacity = 65536;
            var info = new UnicodeString
            {
                Length = (ushort)(valueName.Length * 2),
                MaximumLength = (ushort)((valueName.Length + 1) * 2),
                Buffer = nameBuffer,
            };
            var buffer = new byte[capacity];
            int status;
            int returned;
            while (true)
            {
                // KeyValuePartialInformation ( 2 ), NOT KeyValueBasicInformation
                // ( 0 ) or KeyValueFullInformation ( 1 ): class 1 returns
                // NameLength/Name before Data and class 0 returns only the name;
                // the parser below expects TitleIndex/Type/DataLength/Data at
                // offsets 0/4/8/12.
                status = NtQueryValueKey(key, ref info, 2, buffer, buffer.Length, out returned);
                if (
                    unchecked((uint)status) == StatusBufferTooSmall
                    && returned > buffer.Length
                    && returned <= 1 << 20
                )
                {
                    buffer = new byte[returned];
                    continue;
                }
                break;
            }
            if (unchecked((uint)status) == StatusObjectNameNotFound)
                return (null, true, null);
            if (status != 0)
                return (null, false, $"NtQueryValueKey=0x{status:X8}");
            if (buffer.Length < 12)
                return (null, false, "NtQueryValueKey returned a short buffer");
            uint type = ReadU32(buffer, 4);
            uint dataLength = ReadU32(buffer, 8);
            if (type is not (RegSz or RegExpandSz))
                return (null, false, $"NtQueryValueKey type={type}");
            if (12 + (long)dataLength > buffer.Length)
                return (null, false, "NtQueryValueKey data is truncated");
            string path = Encoding.Unicode.GetString(buffer, 12, (int)dataLength).TrimEnd('\0');
            return (path, false, null);
        }
        finally
        {
            Marshal.FreeHGlobal(nameBuffer);
        }
    }

    private sealed class WindowsRegistryAccessor : IRegistryAccessor
    {
        public bool TryRead(
            string subKey,
            uint viewFlags,
            IReadOnlyList<string> valueNames,
            out IReadOnlyList<RegistryRawValue> values
        )
        {
            values = [];
            int opened = RegOpenKeyExW(HkeyCurrentUser, subKey, 0, KeyQueryValue | viewFlags, out nint key);
            if (opened != 0)
                return false;
            try
            {
                var result = new List<RegistryRawValue>(valueNames.Count);
                foreach (string valueName in valueNames)
                {
                    (string? apiPath, bool apiAbsent, string? apiError) = QueryWin32Registry(key, valueName);
                    (string? directPath, bool directAbsent, string? directError) = QueryNativeRegistry(
                        key,
                        valueName
                    );
                    if (apiAbsent && directAbsent)
                        continue;
                    result.Add(new(valueName, apiPath, directPath, apiError ?? directError));
                }
                values = result;
                return true;
            }
            finally
            {
                _ = RegCloseKey(key);
            }
        }
    }

    private delegate bool EnumWindowsProc(nint window, nint parameter);

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public nint Buffer;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadLibraryW(string fileName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(nint module);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint GetModuleHandleW(string? moduleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetModuleFileNameW(nint module, StringBuilder fileName, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GetCurrentProcess();

    [DllImport("psapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetMappedFileNameW(
        nint process,
        nint address,
        StringBuilder fileName,
        int size
    );

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadProcessMemory(
        nint process,
        nint baseAddress,
        [Out] byte[] buffer,
        nuint size,
        out nuint read
    );

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegOpenKeyExW(
        nint key,
        string subKey,
        uint options,
        uint desiredAccess,
        out nint result
    );

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegQueryValueExW(
        nint key,
        string valueName,
        nint reserved,
        out uint type,
        [Out] byte[] data,
        ref uint size
    );

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(nint key);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryValueKey(
        nint key,
        ref UnicodeString valueName,
        int keyValueInformationClass,
        [Out] byte[] keyValueInformation,
        int length,
        out int resultLength
    );

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, nint parameter);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(nint window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint window, StringBuilder text, int capacity);
}
