using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    // Wrapper registry: every allocated InterfaceWrapper ( native memory )
    // and its GCHandle live for the process lifetime.
    // The game owns its interface pointers indefinitely - there is no
    // per-interface Release on the steamclient ABI, so Steam_Shutdown must
    // not free wrappers the game may still hold or be calling concurrently.
    // All allocation happens under SynchronizationRoot.

    internal static nint GetOriginalInterface(nint self) => ((InterfaceWrapper*)self)->Original;

    internal static nint GetOriginalMethod(nint self, int slot) =>
        (*(nint**)GetOriginalInterface(self))[slot];

    // Generated adapted_forward stubs use this lookup. A dynamic table for a
    // newer interface version may have moved a catalog method to a different
    // live-verified slot. The wrapper's slot map then redirects the catalog
    // slot used by the generated body to that verified slot, while the
    // original method still receives the real original interface pointer.
    // Static wrappers and older versions leave SlotMap zero ( identity ).
    internal static nint GetOriginalMethodMapped(nint self, int slot)
    {
        var wrapper = (InterfaceWrapper*)self;
        var slotMap = (int*)wrapper->SlotMap;
        if (slotMap != null)
        {
            var mapped = slotMap[slot];
            if (mapped >= 0)
            {
                slot = mapped;
            }
        }
        return (*(nint**)wrapper->Original)[slot];
    }

    /// <summary>
    /// Category used for emulation decisions. New interface versions inherit
    /// the category of their implemented family so the [Interfaces] switches
    /// and the Inventory availability check apply before a version-specific
    /// entry exists. Exact-only callers ( the legacy IsKnownInterface export )
    /// must keep using GetInterfaceCategory.
    /// </summary>
    internal static string? ResolveInterfaceCategory(string version)
    {
        var category = GetInterfaceCategory(version);
        if (category != null)
        {
            return category;
        }

        var family = GetInterfaceFamilyName(version);
        return family == null ? null : GetInterfaceCategory(family);
    }

    public static nint Wrap(nint original, string version)
    {
        if (original == 0)
        {
            return 0;
        }

        if (Runtime == null)
        {
            // an attach/bootstrap/Initialize may be publishing Runtime
            // on another thread. A normal caller waits for that publication
            // instead of receiving the raw original interface ( which the game
            // would cache unwrapped for the rest of the session ). A thread
            // that owns the Windows loader lock must not wait for the attacher,
            // so it fails conservatively ( 0 ) instead of handing out the raw
            // object while publication is still pending.
            var settled = WaitForAttachSettlement(!IsLoaderLockHeldByCurrentThread());
            if (Runtime == null)
            {
                return settled ? original : 0;
            }
        }

        // Refresh the live slot registry BEFORE any dynamic-table cache lookup
        // ( a table cached while no steam_api was visible used to be
        // returned forever because EnsureLiveRegistry only ran on a cache
        // miss ). A missing module leaves the registry unlatched, so the next
        // Wrap retries; a successful scan bumps the epoch and invalidates the
        // cache. This must stay outside SynchronizationRoot: the scan probes
        // loaded modules and must never wait for the Windows loader lock while
        // holding a lock a DllMain-time caller may need.
        //
        // a loader-lock-constrained caller defers ( 0 ) when another
        // thread's scan is in flight. Waiting would deadlock; building the
        // table from the pre-scan state would give the game a wrapper whose
        // table can never be upgraded ( games cache interface pointers ).
        // Callers that are not loader-lock constrained still wait for scan
        // publication, so their wrapper carries the verified adapters.
        if (!EnsureLiveRegistry())
        {
            DebugLog($"Wrap deferred: live-registry scan in flight ('{version}').");
            return 0;
        }

        var category = ResolveInterfaceCategory(version);
        if (category == null)
        {
            // Unknown family: first build a dynamic table from the real vtable
            // ( every slot position correctly forwarded to the original via a
            // thunk ), so the game receives a valid interface and later
            // emulations can dock onto it. Only when that is impossible is the
            // original passed through directly.
            lock (SynchronizationRoot)
            {
                var resolution = ResolveDynamicTable(version, original);
                if (resolution.Table == 0)
                {
                    RecordUnknownFamilyPassThrough(version);
                    DebugLog($"Interface not implemented, passing through: '{version}'.");
                    return original;
                }

                var dynamicInstance = (InterfaceWrapper*)NativeMemory.Alloc((nuint)sizeof(InterfaceWrapper));
                dynamicInstance->Vtable = resolution.Table;
                dynamicInstance->Original = original;
                dynamicInstance->SlotMap = resolution.SlotMap;
                var dynamicContext = GCHandle.Alloc(new InterfaceContext(Runtime));
                dynamicInstance->ContextHandle = GCHandle.ToIntPtr(dynamicContext);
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
            nint slotMap = 0;
            if (table == 0)
            {
                // Dynamic table ( the standard since the registry era ): exact
                // slot semantics from the real vtable, intercept overlay only on
                // registry-verified positions.
                var resolution = ResolveDynamicTable(version, original);
                table = resolution.Table;
                slotMap = resolution.SlotMap;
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
            instance->SlotMap = slotMap;
            var context = GCHandle.Alloc(new InterfaceContext(Runtime));
            instance->ContextHandle = GCHandle.ToIntPtr(context);
            return (nint)instance;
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
            var candidateVersion = family + candidate.ToString("D3");
            var table = GetInterfaceVtable(candidateVersion);
            if (table != 0)
            {
                // A catalog table contains adapters whose argument list may
                // only exist from a newer interface version on.
                // The append-only fallback must not serve such a table to an
                // older requested version: e.g. SteamUser023's 4-argument
                // GetAuthSessionTicket adapter must never reach an older
                // 3-argument caller.
                var candidateInterface = GetInterfaceName(candidateVersion);
                var abiCompatible = true;
                if (candidateInterface != null)
                {
                    for (int slot = 0; slot < DynamicTableSlots; slot++)
                    {
                        if (!IsEmulatedSlotAbiCompatible(candidateInterface, slot, requested))
                        {
                            abiCompatible = false;
                            break;
                        }
                    }
                }

                if (!abiCompatible)
                {
                    continue;
                }

                DebugLog(
                    $"Interface fallback: '{version}' not implemented - "
                        + $"serving table '{candidateVersion}' ( append-only ABI )."
                );
                return table;
            }
        }

        return 0;
    }
}
