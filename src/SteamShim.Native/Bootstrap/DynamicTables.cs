using System.Globalization;
using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    // Cache key: the requested version is only one input. The requested
    // vtable, the live client/session ( anchors are resolved through it ) and
    // the live-registry epoch all affect the intercept decisions, so a table
    // built before a registry scan or for another client must never be
    // reused afterwards.
    private readonly record struct DynamicTableKey(
        string Version,
        nint OriginalTable,
        nint Client,
        int Pipe,
        int User,
        long RegistryEpoch
    );

    private static readonly Dictionary<DynamicTableKey, nint> DynamicVtables = new();
    private static readonly Dictionary<string, nint> CatalogAnchors = new(StringComparer.Ordinal);
    private static (long, nint, int, int) dynamicCacheContext;
    private static bool dynamicCacheContextSet;

    // The widest catalog interface today is ISteamUGC021 with 99 slots; 128
    // covers catalog growth. A SHORTER table would make calls past its end
    // read behind the allocation for any uncatalogued version.
    private const int DynamicTableSlots = 128;
    private const int GetISteamGenericInterfaceSlot = 12;

    /// <summary>
    /// Obtains the REAL instance of the catalog version for a family ( e.g.
    /// "ISteamUser023" -> "SteamUser023" ) by calling the original client's
    /// generic interface getter directly - never through our own stubs, so
    /// no wrap recursion and no re-entry into this lock. The raw instance's
    /// vtable is the comparison anchor for pointer-verified mounting.
    /// </summary>
    private static nint GetCatalogAnchor(string interfaceName)
    {
        if (CatalogAnchors.TryGetValue(interfaceName, out var cached))
        {
            return cached;
        }

        if (LastWrappedClient == 0 || LastSteamPipe == 0 || LastSteamUser == 0)
        {
            return 0;
        }

        var realClient = ((InterfaceWrapper*)LastWrappedClient)->Original;
        if (realClient == 0)
        {
            return 0;
        }

        var catalogVersion = interfaceName.StartsWith('I') ? interfaceName[1..] : interfaceName;
        var getter = (*(nint**)realClient)[GetISteamGenericInterfaceSlot];
        if (getter == 0)
        {
            return 0;
        }

        nint anchor;
#if STEAMSHIM_X86
        var resolve = (delegate* unmanaged[Thiscall]<nint, int, int, nint, nint>)getter;
#else
        var resolve = (delegate* unmanaged[Cdecl]<nint, int, int, nint, nint>)getter;
#endif
        anchor = resolve(realClient, LastSteamUser, LastSteamPipe, GetUtf8Pointer(catalogVersion));
        if (anchor != 0)
        {
            CatalogAnchors[interfaceName] = anchor;
        }

        return anchor;
    }

    /// <summary>
    /// Drops the cached catalog anchors after Steam_Shutdown: they are REAL
    /// client interfaces that may have been released with the original's
    /// shutdown, and a later anchor comparison must never dereference them.
    /// New resolutions simply find no anchor and fall back to the registry
    /// or a pass-through thunk.
    /// </summary>
    internal static void InvalidateCatalogAnchors()
    {
        lock (SynchronizationRoot)
        {
            CatalogAnchors.Clear();
            DynamicVtables.Clear();
            dynamicCacheContextSet = false;
        }
    }

    /// <summary>
    /// Dynamic vtable: the base table is derived slot by slot from the REAL
    /// vtable of the original client - every slot gets a pass-through thunk at
    /// the same slot position ( x64 and x86: the thunk in LegacyForwarding.cs
    /// carries both branches; on x86 self stays in ECX ). That way EVERY
    /// version is served ABI-correctly without maintaining slot tables.
    /// Afterwards the intercept directory ( Generated/InterfaceIndex.g.cs )
    /// layers the emulated and adapted slots of the static catalog on top -
    /// the "thin filter": everything runs for real, only ownership, AppID,
    /// DLC, PersonaName, pipe tracking and the GetISteam* wrap chain pass
    /// through us. Only invoked for versions without a proven static table
    /// ( Wrap prefers static ).
    /// </summary>
    private static nint ResolveDynamicTable(string version, nint original)
    {
        lock (SynchronizationRoot)
        {
            if (steamClientHandle == 0 || original == 0)
            {
                return 0;
            }

            var originalTable = *(nint**)original;
            var epoch = LiveRegistryEpoch;
            var context = (epoch, LastWrappedClient, LastSteamPipe, LastSteamUser);
            if (!dynamicCacheContextSet || dynamicCacheContext != context)
            {
                // Registry scan completed/retried, client changed or a new
                // pipe/user was connected: every previous intercept decision
                // may be stale ( including anchor comparisons ).
                DynamicVtables.Clear();
                CatalogAnchors.Clear();
                dynamicCacheContext = context;
                dynamicCacheContextSet = true;
            }

            var cacheKey = new DynamicTableKey(
                version,
                (nint)originalTable,
                LastWrappedClient,
                LastSteamPipe,
                LastSteamUser,
                epoch
            );
            if (DynamicVtables.TryGetValue(cacheKey, out var cached))
            {
                return cached;
            }

            var table = (nint*)NativeMemory.Alloc((nuint)(DynamicTableSlots * sizeof(nint)));
            for (int slot = 0; slot < DynamicTableSlots; slot++)
            {
                table[slot] = GetLegacyForwardingThunk(slot);
            }

            // Intercept overlay: exact catalog version first, otherwise family
            // proximity. An emulated slot N is only adopted when a verification
            // source confirms that N means the same method in the requested
            // version. Two sources, strongest available wins:
            //   1. Slot registry ( live from the game's steam_api, else the
            //      checked-in one ) - name-level truth for flat-exposed methods.
            //   2. Pointer anchoring for registry gaps ( e.g. auth/session
            //      methods the flat API never exports ): if the requested
            //      version's slot N points to the EXACT same function as the
            //      catalog version's slot N, mounting the catalog stub is
            //      provably identity-preserving - no hand-recovered data.
            // Catalog adapters carry the ABI of the catalog version. They are
            // only mounted when the requested version's layout is verified:
            // the exact catalog version, an explicitly mapped equivalent, or a
            // pin table of exactly the requested version. The single documented
            // exception is the ISteamClient core whitelist ( see
            // IsCrossVersionReuseAllowed ) required by older SteamClient020
            // games whose live steam_api pins SteamClient017.
            var exactInterface = GetInterfaceName(version);
            var interfaceName = exactInterface ?? GetInterfaceFamilyName(version);
            var requestedVersionNumber = TrailingVersionNumber(version);
            var catalogVersionNumber = TrailingVersionNumber(interfaceName);
            var versionMatchesCatalog =
                requestedVersionNumber is int requested
                && catalogVersionNumber is int catalog
                && requested == catalog;
            var interceptCount = 0;
            var anchoredCount = 0;
            var skippedCount = 0;
            if (interfaceName != null)
            {
                // The family pin is the best available truth: a pin table is
                // only consulted when the pinned version is exactly the
                // requested version. The live registry ( extracted from the
                // GAME'S steam_api ) takes precedence over the checked-in one.
                var digitStart = interfaceName.Length;
                while (digitStart > 0 && char.IsAsciiDigit(interfaceName[digitStart - 1]))
                {
                    digitStart--;
                }

                var family = interfaceName[..digitStart];
                // The live registry is primed by Wrap() BEFORE SynchronizationRoot
                // is taken ( the scan may call GetModuleHandleW and must never
                // wait for the loader lock while this lock is held ). Refreshing
                // it here as well would reintroduce that inversion and is
                // unnecessary: every resolve starts from a Wrap().
                var livePin = GetLivePinnedVersion(family);
                string? usablePin = null;
                var useLiveSlots = false;
                var liveCrossVersion = false;
                if (livePin != null && TrailingVersionNumber(livePin) == requestedVersionNumber)
                {
                    usablePin = livePin;
                    useLiveSlots = true;
                }
                else if (
                    requestedVersionNumber is int requestedPinNumber
                    && GetFlatPinnedVersion(family, requestedPinNumber) is { } flatPin
                )
                {
                    usablePin = flatPin;
                }
                else if (
                    livePin != null
                    && IsCrossVersionReuseAllowed(family, requestedVersionNumber, livePin)
                )
                {
                    // Documented narrow exception: older SteamClient games
                    // ( e.g. Half-Life requesting SteamClient020 while the
                    // game's own steam_api pins SteamClient017 ) need the
                    // stable core GetISteam*/pipe/user methods to be wrapped
                    // ( without them sub-interfaces are never wrapped and
                    // CreateInterface's fallback cannot resolve them ). Only
                    // the checked whitelist of ISteamClient slots 0-15 is
                    // eligible, only when the live registry confirms the exact
                    // catalog slot, and never with a flat-registry fallback.
                    // UGC and every other family/version combination stays
                    // pass-through.
                    usablePin = livePin;
                    useLiveSlots = true;
                    liveCrossVersion = true;
                }
                var pinMatchesRequested =
                    usablePin != null && TrailingVersionNumber(usablePin) == requestedVersionNumber;

                // UGC is excluded from pin-based mounting ( its caller-owned
                // SteamUGCDetails_t layout changed in the catalog version );
                // cross-version reuse is limited to the client whitelist.
                var adaptersAllowed =
                    exactInterface != null
                    || versionMatchesCatalog
                    || (
                        usablePin != null
                        && !family.EndsWith("UGC", StringComparison.Ordinal)
                        && (pinMatchesRequested || liveCrossVersion)
                    );
                if (!adaptersAllowed)
                {
                    DebugLog(
                        $"Dynamic table '{version}' (catalog '{interfaceName}'): version mismatch "
                            + $"(requested {requestedVersionNumber?.ToString() ?? "?"}, catalog "
                            + $"{catalogVersionNumber?.ToString() ?? "?"}, pin "
                            + $"{usablePin ?? "none"}) - adapters not mounted "
                            + "(conservative pass-through)."
                    );
                }
                else
                {
                    for (int slot = 0; slot < DynamicTableSlots; slot++)
                    {
                        var emulated = ResolveEmulatedSlot(interfaceName, slot);
                        if (emulated == 0)
                        {
                            continue;
                        }

                        var methodName = GetEmulatedSlotName(interfaceName, slot);
                        if (liveCrossVersion && !IsCrossVersionStableMethod(family, methodName))
                        {
                            skippedCount++;
                            continue;
                        }
                        if (!IsEmulatedSlotAbiCompatible(interfaceName, slot, requestedVersionNumber))
                        {
                            // The catalog stub's argument list is newer than the
                            // requested version's ABI ( R3-N-03: the 4-argument
                            // GetAuthSessionTicket adapter must never be mounted
                            // for an older 3-argument SteamUser, at any slot and
                            // from any verification source ). Pass-through keeps
                            // the caller's own ABI intact.
                            skippedCount++;
                            continue;
                        }
                        int? verifiedSlot = null;
                        if (usablePin != null)
                        {
                            if (useLiveSlots)
                            {
                                verifiedSlot = GetLiveSlotForFamily(family, methodName ?? "");
                                // Some flat exports keep the undecorated
                                // overload name ( e.g. UGC key-value-tag
                                // variants ). Only the live registry may be
                                // queried under that raw SDK name; the flat
                                // table stays strictly overload-aware.
                                if (verifiedSlot == null)
                                {
                                    var baseName = GetEmulatedSlotBaseName(interfaceName, slot);
                                    if (!string.IsNullOrEmpty(baseName) && baseName != methodName)
                                    {
                                        verifiedSlot = GetLiveSlotForFamily(family, baseName);
                                    }
                                }
                            }
                            else
                            {
                                verifiedSlot = GetFlatSlot(usablePin, methodName ?? "");
                            }
                            // The live registry may omit a flat-exposed method;
                            // fall back to the checked-in table of the SAME
                            // pinned version ( never of another version ).
                            // In cross-version mode the pin is NOT the requested
                            // version, so no checked-in fallback is permissible.
                            if (verifiedSlot == null && !liveCrossVersion)
                            {
                                verifiedSlot = GetFlatSlot(usablePin, methodName ?? "");
                            }
                        }
                        if (verifiedSlot == null)
                        {
                            // Registry gap ( typically auth/session methods the
                            // flat API never exports ): pointer anchoring decides.
                            // Allowed for the exact catalog version and for
                            // non-UGC pinned/older versions; the UGC exception
                            // stays. Both vtable slot reads are guarded by
                            // VirtualQuery because older vtables may be shorter.
                            var anchorAllowed =
                                versionMatchesCatalog
                                || (!liveCrossVersion && !family.EndsWith("UGC", StringComparison.Ordinal));
                            var anchor = anchorAllowed ? GetCatalogAnchor(interfaceName) : 0;
                            var anchorTable = GetVtableOf(anchor);
                            if (
                                anchorTable != 0
                                && TryReadVtableSlot(anchorTable, slot, out var anchoredMethod)
                                && anchoredMethod != 0
                                && TryReadVtableSlot((nint)originalTable, slot, out var originalMethod)
                                && originalMethod == anchoredMethod
                                && table[slot] == GetLegacyForwardingThunk(slot)
                            )
                            {
                                table[slot] = emulated;
                                interceptCount++;
                                anchoredCount++;
                            }
                            else
                            {
                                // Neither source verifies this position: pass
                                // through conservatively ( the thunk is guaranteed
                                // to hit the real slot semantics ).
                                skippedCount++;
                            }

                            continue;
                        }

                        if (verifiedSlot == slot)
                        {
                            if (table[slot] != GetLegacyForwardingThunk(slot))
                            {
                                // Another catalog method already remounted an
                                // adapter onto this slot. Never overwrite an
                                // already-mounted slot: two different methods
                                // cannot share one vtable position.
                                skippedCount++;
                                DebugLog(
                                    $"Dynamic table '{version}': slot collision at {slot} "
                                        + $"({methodName ?? "?"}) - keeping the already mounted method."
                                );
                                continue;
                            }
                            table[slot] = emulated;
                            interceptCount++;
                        }
                        else
                        {
                            // Layout divergence between the catalog and the
                            // requested version. Position-INDEPENDENT emulations
                            // ( constants and locals never call the original )
                            // may mount at the registry-verified slot of the
                            // requested version instead - that is what the legacy
                            // RVA tables used to provide ( e.g. SteamUtils010
                            // GetAppID vs catalog 011 position ). Adapted stubs
                            // call the original at the catalog slot and stay
                            // position-locked: skip.
                            var slotClass = GetEmulatedSlotClass(interfaceName, slot);
                            var remounted =
                                slotClass is "recovered_constant" or "recovered_local"
                                && !liveCrossVersion
                                && verifiedSlot is >= 0 and < DynamicTableSlots;
                            if (
                                remounted
                                && table[verifiedSlot!.Value] == GetLegacyForwardingThunk(verifiedSlot.Value)
                            )
                            {
                                table[verifiedSlot.Value] = emulated;
                                interceptCount++;
                            }
                            else
                            {
                                skippedCount++;
                            }
                        }
                    }
                }
            }

            DebugLog(
                $"Dynamic table '{version}' (catalog '{interfaceName ?? "-"}'): "
                    + $"{interceptCount} verified intercepts ({anchoredCount} pointer-anchored), "
                    + $"{skippedCount} divergent/unverified, "
                    + $"{DynamicTableSlots - interceptCount - skippedCount} pass-through."
            );
            var result = (nint)table;
            DynamicVtables[cacheKey] = result;
            return result;
        }
    }

    // SteamClient's core layout ( slots 0-15 ) has been append-only since at
    // least SteamClient017. The live steam_api of older games ( e.g. Half-Life
    // ) pins SteamClient017 while the game requests SteamClient020. Only the
    // EMULATED core methods below may inherit verification from such a
    // cross-version live pin, and only at the exact catalog slot ( never via
    // remount, never via the checked-in flat table ). The remaining core
    // methods ( CreateLocalUser, ReleaseUser, BReleaseSteamPipe, the direct
    // GetISteam* getters, ... ) are direct pass-throughs and are never
    // mounted, so they need no whitelist entry. Everything else - newer
    // getters such as GetISteamUGC/GetISteamRemoteStorage/GetISteamInventory,
    // the UGC family and every non-Client family - stays pass-through.
    private static readonly HashSet<string> CrossVersionStableClientMethods = new(StringComparer.Ordinal)
    {
        "CreateSteamPipe",
        "ConnectToGlobalUser",
        "GetISteamUser",
        "GetISteamFriends",
        "GetISteamUtils",
        "GetISteamGenericInterface",
        "GetISteamUserStats",
        "GetISteamApps",
    };

    private static bool IsCrossVersionReuseAllowed(string family, int? requestedVersionNumber, string livePin)
    {
        var liveVersionNumber = TrailingVersionNumber(livePin);
        return family == "ISteamClient" && requestedVersionNumber is >= 17 && liveVersionNumber is >= 17;
    }

    /// <summary>
    /// A catalog adapter carries the argument list and calling convention of
    /// the CATALOG version it was recovered from. Adapters whose ABI only
    /// exists from a certain family interface version on ( generated
    /// GetEmulatedSlotMinimumVersion ) must not be mounted for an older
    /// requested version, no matter which source verified the slot: the
    /// caller would pass fewer arguments than the stub reads and forwards
    /// ( x86 stack imbalance, x64 wrong argument semantics ). A version
    /// string without a numeric suffix is treated conservatively.
    /// </summary>
    private static bool IsEmulatedSlotAbiCompatible(
        string interfaceName,
        int slot,
        int? requestedVersionNumber
    )
    {
        var minimumVersion = GetEmulatedSlotMinimumVersion(interfaceName, slot);
        if (minimumVersion <= 0)
        {
            return true;
        }

        return requestedVersionNumber is int requested && requested >= minimumVersion;
    }

    private static bool IsCrossVersionStableMethod(string family, string? methodName) =>
        family == "ISteamClient"
        && methodName != null
        && CrossVersionStableClientMethods.Contains(methodName);

    /// <summary>
    /// Reads one vtable slot only when the address is committed and readable.
    /// Older interface versions may have shorter vtables than the catalog; a
    /// raw originalTable[slot] read could cross into an unmapped page.
    /// </summary>
    internal static bool TryReadVtableSlot(nint vtable, int slot, out nint method)
    {
        method = 0;
        if (vtable == 0 || slot < 0)
        {
            return false;
        }

        var address = vtable + (nint)slot * sizeof(nint);
        if (!IsReadableRange(address, (nuint)sizeof(nint)))
        {
            return false;
        }

        method = *(nint*)address;
        return true;
    }

    private static nint GetVtableOf(nint instance)
    {
        if (instance == 0 || !IsReadableRange(instance, (nuint)sizeof(nint)))
        {
            return 0;
        }

        return *(nint*)instance;
    }

    // Numeric suffix of an interface version string ("STEAMUGC_INTERFACE_VERSION016"
    // -> 16, "ISteamUGC021" -> 21). Null when the name carries no digits.
    private static int? TrailingVersionNumber(string? version)
    {
        if (string.IsNullOrEmpty(version))
        {
            return null;
        }
        var start = version.Length;
        while (start > 0 && char.IsAsciiDigit(version[start - 1]))
        {
            start--;
        }
        if (start == version.Length)
        {
            return null;
        }
        return int.TryParse(
            version.AsSpan(start),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out var number
        )
            ? number
            : null;
    }
}
