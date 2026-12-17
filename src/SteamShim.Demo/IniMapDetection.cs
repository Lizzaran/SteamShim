using System.Diagnostics;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SteamShim.Demo;

internal sealed record IniMapExposure(
    bool Configured,
    string? MapName,
    bool Openable,
    bool SectionVisible,
    string[] Sections,
    string? Error
);

/// <summary>
/// Developer diagnostics for the managed runtime configuration transport.
/// It deliberately looks for the same artifacts an anti-cheat could find:
/// the environment variable in the game process and the named section in the
/// session object namespace.
/// </summary>
internal static unsafe class IniMapDetection
{
    internal const string EnvironmentVariable = "STEAMSHIM_INI_MAP";

    // The shim and loader derive this opaque name from the target PID when
    // HideModule is active. The diagnostic knows the derivation so it can
    // verify that the per-process mapping is really gone after startup, not
    // merely that it was renamed.
    internal static string ProcessMapName()
    {
        byte[] hash = SHA256.HashData(
            Encoding.UTF8.GetBytes(
                "SteamShim.IniMap.v1:" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture)
            )
        );
        return @"Local\" + Convert.ToHexString(hash.AsSpan(0, 16));
    }

    internal static IniMapExposure Inspect()
    {
        string? mapName = Environment.GetEnvironmentVariable(EnvironmentVariable);
        bool configured = !string.IsNullOrWhiteSpace(mapName);
        string bare = configured ? mapName! : ProcessMapName();
        int separator = bare.LastIndexOf('\\');
        if (separator >= 0)
            bare = bare[(separator + 1)..];

        bool openable = false;
        string? openError = null;
        if (configured)
        {
            try
            {
                using var mapping = MemoryMappedFile.OpenExisting(mapName!, MemoryMappedFileRights.Read);
                openable = true;
            }
            catch (Exception exception)
                when (exception
                        is IOException
                            or UnauthorizedAccessException
                            or ArgumentException
                            or PlatformNotSupportedException
                )
            {
                openError = $"{exception.GetType().Name}: {exception.Message}";
            }
        }

        NamedObjectScan scan = NamedObjectProbe.FindSections(bare);
        string[] sections = scan.Names;
        bool sectionVisible = sections.Any(name => name.Equals(bare, StringComparison.OrdinalIgnoreCase));
        string? error = string.Join(
            "; ",
            new[] { openError, scan.Error }.Where(message => !string.IsNullOrEmpty(message))
        );
        return new(configured, mapName, openable, sectionVisible, sections, error.Length == 0 ? null : error);
    }
}

internal sealed record NamedObjectScan(string[] Names, string? Error);

internal static unsafe class NamedObjectProbe
{
    private const uint DirectoryQuery = 0x0001;
    private const uint ObjCaseInsensitive = 0x40;
    private const int BufferSize = 1 << 16;
    private const int StatusSuccess = 0;
    private const int StatusMoreEntries = 0x00000105;
    private const int StatusNoMoreEntries = unchecked((int)0x8000001A);
    private const int MaxQueries = 10000;

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public nint Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public uint Length;
        public nint RootDirectory;
        public nint ObjectName;
        public uint Attributes;
        public nint SecurityDescriptor;
        public nint SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectDirectoryInformation
    {
        public UnicodeString Name;
        public UnicodeString TypeName;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtOpenDirectoryObject(
        out nint directoryHandle,
        uint desiredAccess,
        ref ObjectAttributes objectAttributes
    );

    [DllImport("ntdll.dll")]
    private static extern int NtQueryDirectoryObject(
        nint directoryHandle,
        void* buffer,
        uint length,
        [MarshalAs(UnmanagedType.U1)] bool returnSingleEntry,
        [MarshalAs(UnmanagedType.U1)] bool restartScan,
        ref uint context,
        out uint returnLength
    );

    [DllImport("ntdll.dll")]
    private static extern int NtClose(nint handle);

    internal static NamedObjectScan FindSections(string exactName) => Find(exactName, "Section");

    internal static NamedObjectScan FindEvents(string exactName) => Find(exactName, "Event");

    private static NamedObjectScan Find(string exactName, string typeName)
    {
        string sessionPath = $"\\Sessions\\{Process.GetCurrentProcess().SessionId}\\BaseNamedObjects";
        (string[] names, string? error) = Scan(sessionPath, exactName, typeName);
        if (error is not null)
        {
            (string[] fallback, string? fallbackError) = Scan("\\BaseNamedObjects", exactName, typeName);
            if (fallbackError is null)
                return new(fallback, null);
        }
        return new(names, error);
    }

    private static (string[] Names, string? Error) Scan(string path, string exactName, string typeName)
    {
        var found = new List<string>();
        nint pathBuffer = Marshal.StringToHGlobalUni(path);
        nint unicodePointer = 0;
        nint directoryHandle = 0;
        nint buffer = 0;
        try
        {
            var unicode = new UnicodeString
            {
                Length = (ushort)(path.Length * 2),
                MaximumLength = (ushort)((path.Length + 1) * 2),
                Buffer = pathBuffer,
            };
            unicodePointer = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
            Marshal.StructureToPtr(unicode, unicodePointer, false);
            var attributes = new ObjectAttributes
            {
                Length = (uint)Marshal.SizeOf<ObjectAttributes>(),
                ObjectName = unicodePointer,
                Attributes = ObjCaseInsensitive,
            };
            int openStatus = NtOpenDirectoryObject(out directoryHandle, DirectoryQuery, ref attributes);
            if (openStatus != StatusSuccess)
                return ([], $"NtOpenDirectoryObject('{path}')=0x{openStatus:X8}");

            buffer = Marshal.AllocHGlobal(BufferSize);
            uint context = 0;
            for (int query = 0; query < MaxQueries; query++)
            {
                int status = NtQueryDirectoryObject(
                    directoryHandle,
                    (void*)buffer,
                    (uint)BufferSize,
                    false,
                    context == 0,
                    ref context,
                    out uint returned
                );
                if (status != StatusSuccess && status != StatusMoreEntries && status != StatusNoMoreEntries)
                    return ([], $"NtQueryDirectoryObject=0x{status:X8}");

                if (returned > 0)
                {
                    byte* start = (byte*)buffer;
                    byte* end = start + returned;
                    for (
                        ObjectDirectoryInformation* entry = (ObjectDirectoryInformation*)start;
                        (byte*)entry + sizeof(ObjectDirectoryInformation) <= end;
                        entry++
                    )
                    {
                        if (entry->Name.Length == 0)
                            break;
                        string type =
                            entry->TypeName.Buffer == 0
                                ? ""
                                : Marshal.PtrToStringUni(entry->TypeName.Buffer, entry->TypeName.Length / 2)
                                    ?? "";
                        if (!type.Equals(typeName, StringComparison.OrdinalIgnoreCase))
                            continue;
                        string name = Marshal.PtrToStringUni(entry->Name.Buffer, entry->Name.Length / 2)
                            ?? "";
                        if (
                            name.Equals(exactName, StringComparison.OrdinalIgnoreCase)
                            || name.StartsWith("SteamShim", StringComparison.OrdinalIgnoreCase)
                        )
                            found.Add(name);
                    }
                }

                if (status == StatusNoMoreEntries || context == 0)
                    break;
            }
            return ([.. found.Distinct(StringComparer.OrdinalIgnoreCase)], null);
        }
        catch (Exception error)
            when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return ([], $"{error.GetType().Name}: {error.Message}");
        }
        finally
        {
            if (buffer != 0)
                Marshal.FreeHGlobal(buffer);
            if (directoryHandle != 0)
                NtClose(directoryHandle);
            if (unicodePointer != 0)
                Marshal.FreeHGlobal(unicodePointer);
            Marshal.FreeHGlobal(pathBuffer);
        }
    }
}
