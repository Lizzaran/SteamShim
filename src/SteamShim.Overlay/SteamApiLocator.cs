using System.Runtime.InteropServices;

namespace SteamShim.Overlay;

/// <summary>
/// Finds the steam_api library in the current process, even when it was
/// renamed (for example steam_api64.dll.vdf modes, steam_api.dll, *_realm.dll).
/// Genuine Valve DLLs always keep their flat exports, so the locator simply
/// tries every loaded module with the steam_api prefix.
/// </summary>
internal static unsafe class SteamApiLocator
{
    private const uint TH32CS_SNAPMODULE = 0x00000008;
    private const uint TH32CS_SNAPMODULE32 = 0x00000010;

    // Static on purpose: the idle-poll contract ( FromActiveApi with no active
    // pipe ) must allocate ZERO managed bytes, and a per-call new[] costs
    // exactly 40 bytes on x64.
    private static readonly string[] StandardNames = ["steam_api64.dll", "steam_api.dll"];

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MODULEENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public uint th32ModuleID;
        public uint GlblcntUsage;
        public uint ProccntUsage;
        public nint modBaseAddr;
        public uint modBaseSize;
        public nint hModule;
        fixed char szModule[256];
        fixed char szExePath[260];

        public readonly string ModuleName
        {
            get
            {
                fixed (char* p = szModule)
                {
                    return new string(p);
                }
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Module32FirstW(nint snapshot, ref MODULEENTRY32W entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Module32NextW(nint snapshot, ref MODULEENTRY32W entry);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);

    /// <summary>
    /// Returns the module base of the first loaded steam_api library with an
    /// OWN reference ( +1 ): the caller transfers that reference into the
    /// binding's ModuleReference or releases it on failure. The host may
    /// FreeLibrary its own reference at any time without invalidating our
    /// exported pointers - plain GetModuleHandleW would NOT give that
    /// guarantee ( the handle would go dangling on host unload ).
    /// Prefers the standard names; afterwards any module with the
    /// steam_api prefix.
    /// </summary>
    internal static nint FindSteamApiModule()
    {
        foreach (string name in StandardNames)
        {
            // flags = 0: increments the module's reference count.
            if (GetModuleHandleExW(0, name, out var handle) && handle != 0)
            {
                return handle;
            }
        }

        var snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, 0);
        if (snapshot == 0 || snapshot == -1)
        {
            return 0;
        }

        try
        {
            var entry = new MODULEENTRY32W { dwSize = (uint)sizeof(MODULEENTRY32W) };
            if (!Module32FirstW(snapshot, ref entry))
            {
                return 0;
            }

            do
            {
                string module = entry.ModuleName;
                if (
                    module.StartsWith("steam_api", StringComparison.OrdinalIgnoreCase)
                    && module.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                )
                {
                    // FROM_ADDRESS without UNCHANGED_REFCOUNT: takes a +1
                    // reference on the module containing the base address.
                    if (GetModuleHandleExFromAddress(FromAddress, entry.hModule, out var handle))
                    {
                        return handle;
                    }

                    return 0;
                }
            } while (Module32NextW(snapshot, ref entry));

            return 0;
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    private const uint FromAddress = 0x00000004;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetModuleHandleExW(uint flags, string moduleName, out nint module);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "GetModuleHandleExW")]
    private static extern bool GetModuleHandleExFromAddress(uint flags, nint address, out nint module);
}
