using System.Globalization;
using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    private static readonly Dictionary<string, nint> DynamicVtables = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, nint> CatalogAnchors = new(StringComparer.Ordinal);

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
            if (DynamicVtables.TryGetValue(version, out var cached))
            {
                return cached;
            }

            if (steamClientHandle == 0 || original == 0)
            {
                return 0;
            }

            var table = (nint*)NativeMemory.Alloc((nuint)(DynamicTableSlots * sizeof(nint)));
            for (int slot = 0; slot < DynamicTableSlots; slot++)
            {
                table[slot] = GetLegacyForwardingThunk(slot);
            }

            var originalTable = *(nint**)original;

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
            // only mounted for the exact catalog version ( or an explicitly
            // mapped equivalent ); unknown older versions pass through
            // conservatively instead of receiving newer layout assumptions.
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
                EnsureLiveRegistry();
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
                    GetFlatPinnedVersion(family) is { } flatPin
                    && TrailingVersionNumber(flatPin) == requestedVersionNumber
                )
                {
                    usablePin = flatPin;
                }
                else if (livePin != null)
                {
                    // A live-scanned pin from the game's OWN steam_api may
                    // serve an older requested version for slots that agree
                    // with the catalog layout ( e.g. SteamClient020 taking
                    // the verified core GetISteam* slots of the pinned
                    // SteamClient017 ). This never uses the checked-in
                    // fallback registry across versions, never remounts
                    // methods at a divergent slot and never applies to the
                    // layout-sensitive UGC family.
                    usablePin = livePin;
                    useLiveSlots = true;
                    liveCrossVersion = true;
                }
                var pinMatchesRequested =
                    usablePin != null && TrailingVersionNumber(usablePin) == requestedVersionNumber;

                // Catalog adapters carry the ABI of the catalog version. They
                // may only be mounted when the requested version is the exact
                // catalog version, an explicitly mapped alias, or a version
                // with a pin table ( matching version, or a live pin whose
                // verified slots coincide with the catalog ) - except for the
                // UGC family, whose caller-owned SteamUGCDetails_t layout
                // changed in the catalog version ( older UGC versions pass
                // through instead ).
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
                        int? verifiedSlot = null;
                        if (usablePin != null)
                        {
                            verifiedSlot = useLiveSlots
                                ? GetLiveSlotForFamily(family, methodName ?? "")
                                : GetFlatSlot(usablePin, methodName ?? "");
                            // The live registry may omit a flat-exposed method;
                            // fall back to the checked-in table of the SAME
                            // pinned version ( never of another version ).
                            if (verifiedSlot == null)
                            {
                                verifiedSlot = GetFlatSlot(usablePin, methodName ?? "");
                            }
                        }
                        if (verifiedSlot == null)
                        {
                            // Registry gap ( typically auth/session methods the
                            // flat API never exports ): pointer anchoring decides.
                            // Only used when the requested vtable has the catalog
                            // version's layout; aliases with another version are
                            // not probed ( their vtable may be shorter ).
                            var anchor = versionMatchesCatalog ? GetCatalogAnchor(interfaceName) : 0;
                            if (anchor != 0 && originalTable[slot] == (*(nint**)anchor)[slot])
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
            DynamicVtables[version] = result;
            return result;
        }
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
