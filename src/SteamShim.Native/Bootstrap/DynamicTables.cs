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
        long RegistryEpoch,
        bool StrictAbi
    );

    private readonly record struct DynamicTableResolution(nint Table, nint SlotMap);

    private static readonly Dictionary<DynamicTableKey, DynamicTableResolution> DynamicVtables = new();
    private static readonly Dictionary<string, nint> CatalogAnchors = new(StringComparer.Ordinal);
    private static (long, nint, int, int, bool) dynamicCacheContext;
    private static bool dynamicCacheContextSet;

    // The widest catalog interface today is ISteamUGC021 with 99 slots; 256
    // leaves headroom for several Valve interface generations ( one slot per
    // appended method ). A SHORTER table would make calls past its end read
    // behind the allocation for any uncatalogued version.
    private const int DynamicTableSlots = 256;
    private const int GetISteamGenericInterfaceSlot = 12;
    private const string StrictAbiEnvironmentVariable = "SHIM_STRICT_ABI";

    /// <summary>
    /// Strict policy ( the default ): do not mount catalog adapters for
    /// interface versions beyond the highest version covered by header/catalog
    /// evidence. Unknown newer versions stay on the pass-through table until
    /// evidence for them has been imported. SHIM_STRICT_ABI=0 ( or false )
    /// is the explicit opt-out; even then only handlers that never read
    /// catalog-positional arguments ( constants and generic forwarders ) may
    /// mount without a runtime slot proof.
    /// </summary>
    private static bool StrictAbiPolicyEnabled()
    {
        var value = Environment.GetEnvironmentVariable(StrictAbiEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        var normalized = value.Trim();
        return !(
            normalized.Equals("0", StringComparison.Ordinal)
            || normalized.Equals("false", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("no", StringComparison.OrdinalIgnoreCase)
        );
    }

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
    private static DynamicTableResolution ResolveDynamicTable(string version, nint original)
    {
        lock (SynchronizationRoot)
        {
            if (steamClientHandle == 0 || original == 0)
            {
                return default;
            }

            var originalTable = *(nint**)original;
            var epoch = LiveRegistryEpoch;
            var strictAbi = StrictAbiPolicyEnabled();
            var context = (epoch, LastWrappedClient, LastSteamPipe, LastSteamUser, strictAbi);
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
                epoch,
                strictAbi
            );
            if (DynamicVtables.TryGetValue(cacheKey, out var cached))
            {
                return cached;
            }

            var table = (nint*)NativeMemory.Alloc((nuint)(DynamicTableSlots * sizeof(nint)));
            var slotMap = (int*)NativeMemory.Alloc((nuint)(DynamicTableSlots * sizeof(int)));
            for (int slot = 0; slot < DynamicTableSlots; slot++)
            {
                table[slot] = GetLegacyForwardingThunk(slot);
                slotMap[slot] = -1;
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
            var newerThanCatalog =
                requestedVersionNumber is int newerRequested
                && catalogVersionNumber is int catalogNumber
                && newerRequested > catalogNumber;
            var report = BeginCompatibilityInterface(
                version,
                interfaceName,
                requestedVersionNumber,
                catalogVersionNumber,
                versionMatchesCatalog,
                newerThanCatalog
            );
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

                var evidenceUpperBound = GetAbiEvidenceUpperBound(family);
                var strictUpperBoundExceeded =
                    strictAbi
                    && evidenceUpperBound > 0
                    && requestedVersionNumber is int requestedForUpperBound
                    && requestedForUpperBound > evidenceUpperBound;
                report?.SetEvidenceUpperBound(evidenceUpperBound > 0 ? evidenceUpperBound : null);

                // UGC is excluded from pin-based mounting ( its caller-owned
                // SteamUGCDetails_t layout changed in the catalog version );
                // cross-version reuse is limited to the client whitelist.
                var adaptersAllowed =
                    !strictUpperBoundExceeded
                    && (
                        exactInterface != null
                        || versionMatchesCatalog
                        || (
                            usablePin != null
                            && !family.EndsWith("UGC", StringComparison.Ordinal)
                            && (pinMatchesRequested || liveCrossVersion)
                        )
                    );
                report?.SetRegistry(
                    family,
                    livePin,
                    usablePin,
                    useLiveSlots,
                    liveCrossVersion,
                    pinMatchesRequested
                );
                if (!adaptersAllowed)
                {
                    var adapterBlockReason =
                        strictUpperBoundExceeded ? "strict_abi_upper_bound"
                        : usablePin is null ? "no_pin"
                        : family.EndsWith("UGC", StringComparison.Ordinal) ? "ugc_pin_excluded"
                        : "pin_mismatch";
                    report?.BlockAdapters(adapterBlockReason);
                    if (strictUpperBoundExceeded)
                    {
                        DebugLog(
                            $"Dynamic table '{version}' (catalog '{interfaceName}'): strict ABI "
                                + $"policy requested {requestedVersionNumber?.ToString() ?? "?"} "
                                + $"exceeds evidence upper bound {evidenceUpperBound} - adapters "
                                + "not mounted (conservative pass-through)."
                        );
                    }
                    else
                    {
                        DebugLog(
                            $"Dynamic table '{version}' (catalog '{interfaceName}'): version mismatch "
                                + $"(requested {requestedVersionNumber?.ToString() ?? "?"}, catalog "
                                + $"{catalogVersionNumber?.ToString() ?? "?"}, pin "
                                + $"{usablePin ?? "none"}) - adapters not mounted "
                                + "(conservative pass-through)."
                        );
                    }
                }
                else
                {
                    report?.AllowAdapters();
                    for (int slot = 0; slot < DynamicTableSlots; slot++)
                    {
                        var emulated = ResolveEmulatedSlot(interfaceName, slot);
                        if (emulated == 0)
                        {
                            continue;
                        }
                        var slotClass = GetEmulatedSlotClass(interfaceName, slot);
                        var tolerant = newerThanCatalog ? GetTolerantEmulatedSlot(interfaceName, slot) : 0;
                        var mount = tolerant != 0 ? tolerant : emulated;
                        var reportTolerant = tolerant != 0;

                        var methodName = GetEmulatedSlotName(interfaceName, slot);
                        var baseName = GetEmulatedSlotBaseName(interfaceName, slot);
                        if (liveCrossVersion && !IsCrossVersionStableMethod(family, methodName))
                        {
                            skippedCount++;
                            report?.RecordSlot(
                                slot,
                                null,
                                methodName,
                                slotClass,
                                "skipped",
                                "cross_version_not_whitelisted",
                                reportTolerant
                            );
                            continue;
                        }
                        if (!IsEmulatedSlotAbiCompatible(interfaceName, slot, requestedVersionNumber))
                        {
                            // The catalog stub's argument list is newer than the
                            // requested version's ABI ( the 4-argument
                            // GetAuthSessionTicket adapter must never be mounted
                            // for an older 3-argument SteamUser, at any slot and
                            // from any verification source ). Pass-through keeps
                            // the caller's own ABI intact.
                            skippedCount++;
                            report?.RecordSlot(
                                slot,
                                null,
                                methodName,
                                slotClass,
                                "skipped",
                                "abi_gate_older",
                                reportTolerant
                            );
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
                                    baseName = GetEmulatedSlotBaseName(interfaceName, slot);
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
#if STEAMSHIM_X86
                        // x86 thiscall methods pop their own arguments. A fixed
                        // catalog stub would leave extra tail arguments on the
                        // stack of a newer version. The live flat thunk gives
                        // the real stack-argument width; select a variant with
                        // that many raw words instead of requiring an anchor
                        // proof. Methods whose FP shape cannot be read reliably
                        // ( K = -1 ) deliberately fall back to the proof path.
                        var x86ArgumentSlotsKnown = false;
                        if (newerThanCatalog && useLiveSlots && verifiedSlot is int && methodName != null)
                        {
                            var actualArgumentSlots = GetLiveArgumentSlotsForFamily(family, methodName);
                            if (
                                actualArgumentSlots is null
                                && !string.IsNullOrEmpty(baseName)
                                && baseName != methodName
                            )
                            {
                                actualArgumentSlots = GetLiveArgumentSlotsForFamily(family, baseName);
                            }

                            var catalogArgumentSlots = GetEmulatedSlotX86ArgumentSlots(interfaceName, slot);
                            if (actualArgumentSlots is int actual && catalogArgumentSlots >= 0)
                            {
                                var extraArgumentSlots = actual - catalogArgumentSlots;
                                if (extraArgumentSlots == 0)
                                {
                                    x86ArgumentSlotsKnown = true;
                                }
                                else if (extraArgumentSlots > 0)
                                {
                                    var x86Mount = GetX86TolerantEmulatedSlot(
                                        interfaceName,
                                        slot,
                                        extraArgumentSlots
                                    );
                                    if (x86Mount != 0)
                                    {
                                        mount = x86Mount;
                                        reportTolerant = true;
                                        x86ArgumentSlotsKnown = true;
                                    }
                                }
                            }
                        }
#endif
                        // A newer version may prepend arguments or change a
                        // pointer/struct/output position. Only handlers that
                        // never read catalog-positional arguments ( constants,
                        // argument-independent locals and generic forwarders )
                        // may skip the slot-function proof. Everything else
                        // must prove the live slot points at the catalog
                        // implementation before its adapter can be mounted.
                        var handlerArgumentIndependent =
                            slotClass == "recovered_constant"
                            || IsEmulatedSlotNewVersionAbiStable(interfaceName, slot)
                            || IsEmulatedSlotTolerantForwarder(interfaceName, slot);
                        var requiresRuntimeProof =
                            newerThanCatalog
                            && slotClass is ("recovered_constant" or "recovered_local" or "adapted_forward")
                            && (!handlerArgumentIndependent
#if STEAMSHIM_X86
                                || !x86ArgumentSlotsKnown
#endif
                            );
                        if (
                            requiresRuntimeProof
                            && (
                                verifiedSlot is not int proofSlot
                                || !SlotFunctionMatchesCatalog(
                                    interfaceName,
                                    slot,
                                    proofSlot,
                                    (nint)originalTable
                                )
                            )
                        )
                        {
                            skippedCount++;
                            DebugLog(
                                $"Dynamic table '{version}': slot {slot} ({methodName ?? "?"}) "
                                    + "has no runtime ABI proof for the newer layout - pass-through."
                            );
                            report?.RecordSlot(
                                slot,
                                null,
                                methodName,
                                slotClass,
                                "skipped",
                                verifiedSlot is null
                                    ? "runtime_proof_slot_missing"
                                    : "runtime_proof_anchor_missing_or_mismatch",
                                reportTolerant
                            );
                            continue;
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
                            var anchorMatches =
                                anchorAllowed
                                && SlotFunctionMatchesCatalog(interfaceName, slot, slot, (nint)originalTable);
                            if (anchorMatches && table[slot] == GetLegacyForwardingThunk(slot))
                            {
                                table[slot] = mount;
                                interceptCount++;
                                anchoredCount++;
                                report?.RecordSlot(
                                    slot,
                                    slot,
                                    methodName,
                                    slotClass,
                                    "mounted",
                                    "pointer_anchored",
                                    reportTolerant
                                );
                            }
                            else
                            {
                                // Neither source verifies this position: pass
                                // through conservatively ( the thunk is guaranteed
                                // to hit the real slot semantics ).
                                skippedCount++;
                                report?.RecordSlot(
                                    slot,
                                    null,
                                    methodName,
                                    slotClass,
                                    "skipped",
                                    !anchorAllowed ? "registry_gap_anchor_disallowed"
                                        : anchorMatches ? "slot_collision"
                                        : "registry_gap_pointer_mismatch",
                                    reportTolerant
                                );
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
                                report?.RecordSlot(
                                    slot,
                                    null,
                                    methodName,
                                    slotClass,
                                    "skipped",
                                    "slot_collision",
                                    reportTolerant
                                );
                                continue;
                            }
                            table[slot] = mount;
                            interceptCount++;
                            report?.RecordSlot(
                                slot,
                                slot,
                                methodName,
                                slotClass,
                                "mounted",
                                reportTolerant ? "flat_verified_tolerant" : "flat_verified",
                                reportTolerant
                            );
                        }
                        else
                        {
                            // Layout divergence between the catalog and the
                            // requested version. Constants and locals never call
                            // the original and can move freely. Adapted stubs of
                            // NEWER versions can move as well: their generated
                            // body resolves the original through the wrapper
                            // slot map. Older versions keep the catalog position
                            // ( conservative curatorial compatibility ).
                            var positionIndependentClass =
                                slotClass is "recovered_constant" or "recovered_local";
                            var remounted =
                                (
                                    positionIndependentClass
                                    || (slotClass == "adapted_forward" && newerThanCatalog)
                                )
                                && !liveCrossVersion
                                && verifiedSlot is >= 0 and < DynamicTableSlots;
                            if (
                                remounted
                                && table[verifiedSlot!.Value] == GetLegacyForwardingThunk(verifiedSlot.Value)
                            )
                            {
                                table[verifiedSlot.Value] = mount;
                                if (slotClass == "adapted_forward")
                                {
                                    slotMap[slot] = verifiedSlot.Value;
                                }
                                interceptCount++;
                                report?.RecordSlot(
                                    slot,
                                    verifiedSlot,
                                    methodName,
                                    slotClass,
                                    "mounted",
                                    slotClass == "adapted_forward" ? "remounted_adapted" : "remounted_local",
                                    reportTolerant
                                );
                            }
                            else
                            {
                                skippedCount++;
                                var remountSkipReason =
                                    liveCrossVersion ? "cross_version_remount_disallowed"
                                    : slotClass == "adapted_forward" && !newerThanCatalog ? "position_locked"
                                    : (verifiedSlot is < 0 or >= DynamicTableSlots)
                                        ? "remount_slot_out_of_range"
                                    : "remount_collision";
                                report?.RecordSlot(
                                    slot,
                                    null,
                                    methodName,
                                    slotClass,
                                    "skipped",
                                    remountSkipReason,
                                    reportTolerant
                                );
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
            report?.Complete(interceptCount, anchoredCount, skippedCount, DynamicTableSlots);
            var result = new DynamicTableResolution((nint)table, (nint)slotMap);
            DynamicVtables[cacheKey] = result;
            return result;
        }
    }

    /// <summary>
    /// Runtime ABI proof: the requested version's slot points at the exact
    /// implementation the audited catalog version uses for the same method.
    /// The caller must have established the method identity through the live
    /// flat registry before relying on this comparison.
    /// </summary>
    private static bool SlotFunctionMatchesCatalog(
        string interfaceName,
        int catalogSlot,
        int requestedSlot,
        nint requestedTable
    )
    {
        var anchorTable = GetVtableOf(GetCatalogAnchor(interfaceName));
        return anchorTable != 0
            && TryReadVtableSlot(anchorTable, catalogSlot, out var catalogMethod)
            && catalogMethod != 0
            && TryReadVtableSlot(requestedTable, requestedSlot, out var requestedMethod)
            && requestedMethod == catalogMethod;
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
