using System.Runtime.InteropServices;

namespace SteamShim.Overlay;

internal interface ISteamApiModuleAlternatives
{
    bool MoveNext(out nint module);
}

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

        // Allocation-free prefix/suffix test on the fixed module-name buffer.
        public readonly bool IsSteamApiModuleName()
        {
            fixed (char* p = szModule)
            {
                var name = new ReadOnlySpan<char>(p, 256);
                var length = name.IndexOf('\0');
                if (length < 0)
                {
                    length = name.Length;
                }
                if (length < 13)
                {
                    return false;
                }
                var text = name[..length];
                return text.StartsWith("steam_api", StringComparison.OrdinalIgnoreCase)
                    && text.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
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
                if (entry.IsSteamApiModuleName())
                {
                    // FROM_ADDRESS without UNCHANGED_REFCOUNT: takes a +1
                    // reference on the module containing the base address.
                    if (GetModuleHandleExFromAddress(FromAddress, entry.hModule, out var handle))
                    {
                        return handle;
                    }
                    // Pinning this candidate failed: keep looking for another
                    // steam_api module instead of committing to the dead one.
                }
            } while (Module32NextW(snapshot, ref entry));

            return 0;
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    /// <summary>
    /// Allocation-free enumeration of the remaining steam_api candidates for
    /// the cold path where the first match cannot be bound or is inactive.
    /// Each MoveNext result is a fresh +1 reference that the consumer must
    /// transfer into a binding or release; candidates that were never yielded
    /// were never pinned. Combining the standard names and the module
    /// snapshot into one enumerator avoids the array/list that would break
    /// the idle-poll allocation contract ( R2-O-03/R2-O-05 ).
    /// </summary>
    internal struct AlternativeModuleEnumerator : ISteamApiModuleAlternatives, IDisposable
    {
        private readonly nint exclude;
        private int standardIndex;
        private nint snapshot;
        private bool snapshotPending;
        private bool exhausted;
        private nint yielded1;
        private nint yielded2;
        private MODULEENTRY32W entry;

        internal AlternativeModuleEnumerator(nint exclude)
        {
            this.exclude = exclude;
            standardIndex = 0;
            snapshot = 0;
            snapshotPending = false;
            exhausted = false;
            yielded1 = 0;
            yielded2 = 0;
            entry = default;
        }

        public bool MoveNext(out nint module)
        {
            module = 0;
            if (exhausted)
            {
                return false;
            }

            while (standardIndex < StandardNames.Length)
            {
                var name = StandardNames[standardIndex++];
                // flags = 0: increments the module's reference count.
                if (GetModuleHandleExW(0, name, out var handle) && handle != 0)
                {
                    if (AlreadySeen(handle))
                    {
                        FreeLibrary(handle);
                        continue;
                    }
                    Remember(handle);
                    module = handle;
                    return true;
                }
            }

            if (snapshot == 0)
            {
                snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, 0);
                if (snapshot == 0 || snapshot == -1)
                {
                    snapshot = 0;
                    exhausted = true;
                    return false;
                }
                entry = new MODULEENTRY32W { dwSize = (uint)sizeof(MODULEENTRY32W) };
                if (!Module32FirstW(snapshot, ref entry))
                {
                    CloseSnapshot();
                    return false;
                }
                snapshotPending = true;
            }

            while (snapshot != 0)
            {
                if (!snapshotPending && !Module32NextW(snapshot, ref entry))
                {
                    CloseSnapshot();
                    break;
                }
                snapshotPending = false;
                if (
                    entry.IsSteamApiModuleName()
                    && GetModuleHandleExFromAddress(FromAddress, entry.hModule, out var handle)
                )
                {
                    if (AlreadySeen(handle))
                    {
                        FreeLibrary(handle);
                        continue;
                    }
                    Remember(handle);
                    module = handle;
                    return true;
                }
            }

            return false;
        }

        public void Dispose() => CloseSnapshot();

        private readonly bool AlreadySeen(nint handle) =>
            handle == exclude || handle == yielded1 || handle == yielded2;

        private void Remember(nint handle)
        {
            if (yielded1 == 0)
            {
                yielded1 = handle;
            }
            else
            {
                yielded2 = handle;
            }
        }

        private void CloseSnapshot()
        {
            if (snapshot != 0)
            {
                CloseHandle(snapshot);
                snapshot = 0;
            }
            exhausted = true;
        }
    }

    // A caller that only probes the locator ( tests, diagnostics ) releases
    // the +1 reference through this helper.
    internal static void ReleaseModule(nint module)
    {
        if (module != 0)
        {
            FreeLibrary(module);
        }
    }

    private const uint FromAddress = 0x00000004;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetModuleHandleExW(uint flags, string moduleName, out nint module);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "GetModuleHandleExW")]
    private static extern bool GetModuleHandleExFromAddress(uint flags, nint address, out nint module);

    [DllImport("kernel32.dll")]
    private static extern int FreeLibrary(nint module);
}
