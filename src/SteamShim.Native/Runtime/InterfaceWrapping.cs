using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    // Wrapper registry: every allocated InterfaceWrapper ( native memory )
    // and its GCHandle stay registered until Steam_Shutdown releases them.
    // The game owns its interface pointers indefinitely - there is no
    // per-interface Release on the steamclient ABI - so the registry is the
    // one release path that cannot free a wrapper the game still holds.
    // All access happens under SynchronizationRoot ( Wrap and the shutdown
    // hook below are the only users ).
    private static readonly List<(nint Instance, nint Context)> wrapperRegistry = [];

    internal static nint GetOriginalInterface(nint self) => ((InterfaceWrapper*)self)->Original;

    internal static nint GetOriginalMethod(nint self, int slot) =>
        (*(nint**)GetOriginalInterface(self))[slot];

    public static nint Wrap(nint original, string version)
    {
        if (original == 0 || Runtime == null)
        {
            return original;
        }

        var category = GetInterfaceCategory(version);
        if (category == null)
        {
            // Unknown family: first build a dynamic table from the real vtable
            // ( every slot position correctly forwarded to the original via a
            // thunk ), so the game receives a valid interface and later
            // emulations can dock onto it. Only when that is impossible is the
            // original passed through directly.
            lock (SynchronizationRoot)
            {
                var dynamicTable = ResolveDynamicTable(version, original);
                if (dynamicTable == 0)
                {
                    DebugLog($"Interface not implemented, passing through: '{version}'.");
                    return original;
                }

                var dynamicInstance = (InterfaceWrapper*)NativeMemory.Alloc((nuint)sizeof(InterfaceWrapper));
                dynamicInstance->Vtable = dynamicTable;
                dynamicInstance->Original = original;
                var dynamicContext = GCHandle.Alloc(new InterfaceContext(Runtime));
                dynamicInstance->ContextHandle = GCHandle.ToIntPtr(dynamicContext);
                RegisterWrapper((nint)dynamicInstance, dynamicContext);
                return (nint)dynamicInstance;
            }
        }

        if (!Runtime.Configuration.Enabled(category))
        {
            return original;
        }

        if (category == "Inventory" && !Runtime.Inventory.Available)
        {
            return original;
        }

        lock (SynchronizationRoot)
        {
            var table = GetInterfaceVtable(version);
            if (table == 0)
            {
                // Dynamic table ( the standard since the registry era ): exact
                // slot semantics from the real vtable, intercept overlay only on
                // registry-verified positions.
                table = ResolveDynamicTable(version, original);
            }

            if (table == 0)
            {
                // Last resort: the hand-reconstructed legacy RVA tables.
                // Practically reachable only when the dynamic build fails ( no
                // original client loaded ); deliberately AFTER dynamic, because
                // the RVA tables provably contain mis-assigned slots.
                table = GetLegacyInterfaceVtable(version);
            }

            if (table == 0)
            {
                table = ResolveAdditiveFallbackTable(version);
            }

            if (table == 0)
            {
                return original;
            }

            var originalTable = *(nint**)original;
            if (
                category == "Apps"
                && !version.EndsWith("001", StringComparison.Ordinal)
                && originalTable[3] != 0
#if STEAMSHIM_X86
                && ((delegate* unmanaged[Thiscall]<nint, byte>)originalTable[3])(original) != 0
#else
                && ((delegate* unmanaged[Cdecl]<nint, byte>)originalTable[3])(original) != 0
#endif
            )
            {
                MessageBoxW(0, "Your account has VAC ban, you cannot play the game.", "Cheater", 0x10);
                ExitProcess(0);
                return 0;
            }

            if (category == "Friends" && Runtime.PersonaName == null && originalTable[0] != 0)
            {
                var captured = ReadUtf8String(
#if STEAMSHIM_X86
                    ((delegate* unmanaged[Thiscall]<nint, nint>)originalTable[0])(original)
#else
                    ((delegate* unmanaged[Cdecl]<nint, nint>)originalTable[0])(original)
#endif
                );
                // The real client often returns NULL/empty in the fake user
                // context - fall back to the real Steam account name.
                Runtime.PersonaName = !string.IsNullOrEmpty(captured) ? captured : ResolveSteamAccountName();
            }

            var instance = (InterfaceWrapper*)NativeMemory.Alloc((nuint)sizeof(InterfaceWrapper));
            instance->Vtable = table;
            instance->Original = original;
            var context = GCHandle.Alloc(new InterfaceContext(Runtime));
            instance->ContextHandle = GCHandle.ToIntPtr(context);
            RegisterWrapper((nint)instance, context);
            return (nint)instance;
        }
    }

    private static void RegisterWrapper(nint instance, GCHandle context)
    {
        // Hot path ( every Wrap call ): deliberately silent - the release
        // below logs the final count once.
        wrapperRegistry.Add((instance, GCHandle.ToIntPtr(context)));
    }

    /// <summary>
    /// Releases every registered wrapper: frees the native InterfaceWrapper
    /// allocations and their GCHandles. Invoked by the Steam_Shutdown flat
    /// export ( LegacyFlatApi ) - the documented end-of-session point where
    /// the game has finished with the Steam interfaces. Safe to call more
    /// than once; wrappers created afterwards register again normally.
    /// </summary>
    internal static void ReleaseAllInterfaceWrappers()
    {
        lock (SynchronizationRoot)
        {
            if (wrapperRegistry.Count == 0)
            {
                return;
            }

            foreach (var (instance, context) in wrapperRegistry)
            {
                GCHandle.FromIntPtr(context).Free();
                NativeMemory.Free((void*)instance);
            }

            DebugLog($"Wrapper registry: released {wrapperRegistry.Count} wrappers (Steam_Shutdown).");
            wrapperRegistry.Clear();
        }
    }

    /// <summary>
    /// Additive slot fallback: Steam almost only ever appends new slots to
    /// interfaces ( append-only ABI ). When a game requests a version that has
    /// no table of its own, we serve the next HIGHER implemented version of the
    /// same family: the game only touches slots it knows, and those sit at the
    /// same position in every newer table. We only fall back upwards - older
    /// tables would read missing slots unprotected. The served table is logged,
    /// so an exotic version misbehaving under this fallback is attributable
    /// directly from the debug log.
    /// </summary>
    private static nint ResolveAdditiveFallbackTable(string version)
    {
        // Names without trailing digits ( e.g. legacy alternate names ) remain untouched.
        int digitStart = version.Length;
        while (digitStart > 0 && char.IsAsciiDigit(version[digitStart - 1]))
        {
            digitStart--;
        }

        if (digitStart == version.Length || digitStart == 0)
        {
            return 0;
        }

        string family = version[..digitStart];
        if (!int.TryParse(version[digitStart..], out int requested) || requested is < 0 or > 999)
        {
            return 0;
        }

        for (int candidate = requested + 1; candidate <= 999; candidate++)
        {
            var table = GetInterfaceVtable(family + candidate.ToString("D3"));
            if (table != 0)
            {
                DebugLog(
                    $"Interface fallback: '{version}' not implemented - "
                        + $"serving table '{family}{candidate:D3}' ( append-only ABI )."
                );
                return table;
            }
        }

        return 0;
    }
}
