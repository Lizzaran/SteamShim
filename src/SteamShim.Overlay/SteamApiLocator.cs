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

    // Scanning every loaded module through Toolhelp costs a snapshot plus one
    // query per module. Idle status polls must not pay that on every call, so
    // the additional candidates discovered by a scan are reused for a bounded
    // window. Standard names are still probed on every call: a newly loaded
    // standard SDK is therefore always seen immediately. Renamed candidates
    // loaded after a scan become visible when the window expires ( R3-O-03 ).
    internal static long SnapshotRefreshMilliseconds = 250;
    private static readonly Lock SnapshotGate = new();
    private static string[] renamedModules = [];
    private static long snapshotValidUntil;
    private static int snapshotCount;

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

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetModuleFileNameW(nint module, char* buffer, uint size);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string moduleName);

    internal static int SnapshotCount => Volatile.Read(ref snapshotCount);

    internal static void ResetDiscoveryCache()
    {
        lock (SnapshotGate)
        {
            renamedModules = [];
            snapshotValidUntil = 0;
        }
    }

    internal static void ResetSnapshotCount() => Volatile.Write(ref snapshotCount, 0);

    private static string[] GetRenamedModules()
    {
        var names = Volatile.Read(ref renamedModules);
        if (Environment.TickCount64 < Volatile.Read(ref snapshotValidUntil))
        {
            return names;
        }

        lock (SnapshotGate)
        {
            if (Environment.TickCount64 < snapshotValidUntil)
            {
                return renamedModules;
            }

            var scanned = ScanRenamedModules(renamedModules);
            if (!ReferenceEquals(scanned, renamedModules))
            {
                Volatile.Write(ref renamedModules, scanned);
            }
            var window = SnapshotRefreshMilliseconds;
            Volatile.Write(ref snapshotValidUntil, Environment.TickCount64 + (window > 0 ? window : 0));
            return scanned;
        }
    }

    private static string[] ScanRenamedModules(string[] existing)
    {
        var snapshot = OpenDiscoverySnapshot();
        if (snapshot == 0 || snapshot == -1)
        {
            return existing;
        }

        try
        {
            var entry = new MODULEENTRY32W { dwSize = (uint)sizeof(MODULEENTRY32W) };
            if (!Module32FirstW(snapshot, ref entry))
            {
                return existing;
            }

            // The standard-name probes resolve this module on every poll. Cache
            // every other steam_api module, including additional modules that
            // happen to use a standard name.
            var primary64 = GetModuleHandleW(StandardNames[0]);
            var primary32 = GetModuleHandleW(StandardNames[1]);
            char* buffer = stackalloc char[1024];
            int count = 0;
            bool same = true;
            do
            {
                if (!entry.IsSteamApiModuleName() || IsPrimary(in entry, primary64, primary32))
                {
                    continue;
                }
                var length = (int)GetModuleFileNameW(entry.hModule, buffer, 1024);
                if (length <= 0)
                {
                    continue;
                }
                if (
                    same
                    && (
                        count >= existing.Length
                        || length >= 1024
                        || !PathEquals(existing[count], buffer, length)
                    )
                )
                {
                    same = false;
                }
                count++;
            } while (Module32NextW(snapshot, ref entry));

            if (same && count == existing.Length)
            {
                return existing;
            }
            if (count == 0)
            {
                return [];
            }

            // The set changed. Use a fresh snapshot for the build pass so the
            // enumeration never depends on resetting the first one.
            var second = OpenDiscoverySnapshot();
            if (second == 0 || second == -1)
            {
                return existing;
            }
            try
            {
                primary64 = GetModuleHandleW(StandardNames[0]);
                primary32 = GetModuleHandleW(StandardNames[1]);
                entry = new MODULEENTRY32W { dwSize = (uint)sizeof(MODULEENTRY32W) };
                if (!Module32FirstW(second, ref entry))
                {
                    return existing;
                }

                var discovered = new string[count];
                int index = 0;
                do
                {
                    if (!entry.IsSteamApiModuleName() || IsPrimary(in entry, primary64, primary32))
                    {
                        continue;
                    }
                    var path = GetModulePath(entry.hModule);
                    if (path is null)
                    {
                        continue;
                    }
                    if (index == discovered.Length)
                    {
                        break;
                    }
                    discovered[index++] = path;
                } while (Module32NextW(second, ref entry));

                if (index != discovered.Length)
                {
                    Array.Resize(ref discovered, index);
                }
                return discovered;
            }
            finally
            {
                CloseHandle(second);
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    private static nint OpenDiscoverySnapshot()
    {
        var snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, 0);
        Interlocked.Increment(ref snapshotCount);
        return snapshot;
    }

    private static bool IsPrimary(in MODULEENTRY32W entry, nint primary64, nint primary32) =>
        entry.hModule == primary64 || entry.hModule == primary32;

    private static bool PathEquals(string? existing, char* path, int length) =>
        existing is not null
        && existing.Length == length
        && new ReadOnlySpan<char>(path, length).SequenceEqual(existing.AsSpan());

    private static string? GetModulePath(nint module)
    {
        var buffer = new char[260];
        while (true)
        {
            uint length;
            fixed (char* path = buffer)
            {
                length = GetModuleFileNameW(module, path, (uint)buffer.Length);
            }
            if (length == 0)
            {
                return null;
            }
            if (length < buffer.Length)
            {
                return new string(buffer, 0, (int)length);
            }
            buffer = new char[length + 1];
        }
    }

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

        foreach (var path in GetRenamedModules())
        {
            if (GetModuleHandleExW(0, path, out var handle) && handle != 0)
            {
                return handle;
            }
        }

        return 0;
    }

    /// <summary>
    /// Allocation-free enumeration of the remaining steam_api candidates for
    /// the cold path where the first match cannot be bound or is inactive.
    /// Each MoveNext result is a fresh +1 reference that the consumer must
    /// transfer into a binding or release; candidates that were never yielded
    /// were never pinned. Combining the standard names and the cached
    /// additional modules avoids the array/list that would break the idle-poll
    /// allocation contract ( R2-O-03/R2-O-05 ).
    /// </summary>
    internal struct AlternativeModuleEnumerator : ISteamApiModuleAlternatives, IDisposable
    {
        private readonly nint exclude;
        private int standardIndex;
        private string[]? renamed;
        private int renamedIndex;
        private bool exhausted;
        private nint yielded1;
        private nint yielded2;

        internal AlternativeModuleEnumerator(nint exclude)
        {
            this.exclude = exclude;
            standardIndex = 0;
            renamed = null;
            renamedIndex = 0;
            exhausted = false;
            yielded1 = 0;
            yielded2 = 0;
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

            renamed ??= GetRenamedModules();
            while (renamedIndex < renamed.Length)
            {
                var path = renamed[renamedIndex++];
                if (GetModuleHandleExW(0, path, out var handle) && handle != 0)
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

            exhausted = true;
            return false;
        }

        public void Dispose() => exhausted = true;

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

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetModuleHandleExW(uint flags, string moduleName, out nint module);

    [DllImport("kernel32.dll")]
    private static extern int FreeLibrary(nint module);
}
