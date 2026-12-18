using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    // Live slot registry: extracts ( family, method ) -> vtable slot at RUNTIME
    // from the GAME'S OWN steam_api64.dll - the same thunk analysis as
    // tools/internal/generate_flat_registry.py, just inside the target process. Even
    // brand-new interface versions are handled correctly right away: the
    // authoritative source ( the flat thunks of the DLL the game links
    // against ) travels along in the game process. If it is missing, the
    // checked-in registry remains in force.

    private static Dictionary<string, Dictionary<string, int>>? liveSlots;
    private static Dictionary<string, Dictionary<string, int>>? liveArgumentSlots;
    private static Dictionary<string, string>? livePins;
    private static bool liveScanAttempted;
    private static bool liveScanMissingLogged;
    private static long liveRegistryEpoch;

    // scans are claimed with an atomic state transition, NOT a monitor
    // held across the scan. The scan calls GetModuleHandleW ( Windows loader
    // lock ); holding any lock other threads can block on across that call
    // reintroduces the monitor inversion: a DllMain-time Wrap would wait on
    // the monitor while the scanner waits on the loader lock the DllMain
    // thread holds. LiveScanSync is therefore only taken for the tiny
    // completion handshake, never around the loader-lock-using scan.
    private static readonly object LiveScanSync = new();
    private static int liveScanInProgress;

    // Test seam: NativeRuntimeRegressionChecks exercises the real PE scan of slots
    // and pins on a synthetic steam_api image when no steam_api module is
    // loaded into the test host. Product code never sets these.
    internal static bool LiveRegistryModuleOverrideEnabled { get; set; }
    internal static nint LiveRegistryModuleOverride { get; set; }
    internal static nint LiveRegistryRenamedModuleOverride { get; set; }
    private static bool liveScanFoundModule;
    private static nint liveScanModule;
    private static string liveScanDiscoverySource = "none";

    private static nint FindSteamApiModuleForScan(bool allowEnumeration, out string source)
    {
        if (LiveRegistryModuleOverrideEnabled)
        {
            source = "override";
            return LiveRegistryModuleOverride;
        }

        var module = GetModuleHandleW("steam_api64.dll");
        if (module != 0)
        {
            source = "standard64";
            return module;
        }

        module = GetModuleHandleW("steam_api.dll");
        if (module != 0)
        {
            source = "standard32";
            return module;
        }

        // Toolhelp enumerates the loader list and is therefore restricted to
        // callers that do not own the Windows loader lock. A DllMain-time Wrap
        // still probes the two standard names above; if only a renamed module
        // is present, the next non-loader-lock Wrap retries and finds it.
        if (!allowEnumeration)
        {
            source = "standard-only";
            return 0;
        }

        module = FindRenamedSteamApiModule();
        source = module != 0 ? "renamed" : "none";
        return module;
    }

    private static nint FindRenamedSteamApiModule()
    {
        if (LiveRegistryRenamedModuleOverride != 0)
        {
            return LiveRegistryRenamedModuleOverride;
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
                    return entry.modBaseAddr;
                }
            } while (Module32NextW(snapshot, ref entry));

            return 0;
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    private const uint TH32CS_SNAPMODULE = 0x00000008;
    private const uint TH32CS_SNAPMODULE32 = 0x00000010;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct MODULEENTRY32W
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
        public fixed char szModule[256];
        public fixed char szExePath[260];

        public readonly bool IsSteamApiModuleName()
        {
            fixed (char* module = szModule)
            {
                var name = new ReadOnlySpan<char>(module, 256);
                var length = name.IndexOf('\0');
                if (length < 0)
                {
                    length = name.Length;
                }

                return length > 0
                    && name[..length].StartsWith("steam_api", StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Module32FirstW(nint snapshot, ref MODULEENTRY32W entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Module32NextW(nint snapshot, ref MODULEENTRY32W entry);

    /// <summary>
    /// Monotonic state marker for the live registry. Dynamic tables cache
    /// intercept decisions that depend on it and must rebuild when a later
    /// scan succeeds ( e.g. steam_api became visible after the first Wrap ).
    /// </summary>
    internal static long LiveRegistryEpoch => Interlocked.Read(ref liveRegistryEpoch);

    /// <summary>Family pin from the live registry ( e.g. "ISteamFriends" -> "SteamFriends017" ).</summary>
    internal static string? GetLivePinnedVersion(string familyName)
    {
        var pins = Volatile.Read(ref livePins);
        return pins != null && pins.TryGetValue(familyName, out var pin) ? pin : null;
    }

    /// <summary>Slot verification against the family's live registry.</summary>
    internal static int? GetLiveSlotForFamily(string familyName, string method)
    {
        var slots = Volatile.Read(ref liveSlots);
        if (
            slots != null
            && slots.TryGetValue(familyName, out var methods)
            && methods.TryGetValue(method, out var slot)
        )
        {
            return slot;
        }

        return null;
    }

    /// <summary>
    /// Method names discovered in the game's own steam_api for one family.
    /// The returned array is sorted and detached; the live dictionaries are
    /// published once per scan and never mutated after publication.
    /// </summary>
    internal static string[] GetLiveMethodNames(string familyName)
    {
        var slots = Volatile.Read(ref liveSlots);
        if (slots == null || !slots.TryGetValue(familyName, out var methods))
        {
            return [];
        }

        var names = new string[methods.Count];
        var index = 0;
        foreach (var method in methods.Keys)
        {
            names[index++] = method;
        }

        Array.Sort(names, StringComparer.Ordinal);
        return names;
    }

    /// <summary>
    /// Number of 4-byte stack argument slots used by the game's x86 flat
    /// thunk for ( family, method ). This is the stack cleanup width the real
    /// thiscall method expects. Null for x64 or when the thunk could not be
    /// decoded; callers must then require an anchor proof.
    /// </summary>
    internal static int? GetLiveArgumentSlotsForFamily(string familyName, string method)
    {
        var argumentSlots = Volatile.Read(ref liveArgumentSlots);
        if (
            argumentSlots != null
            && argumentSlots.TryGetValue(familyName, out var methods)
            && methods.TryGetValue(method, out var slots)
        )
        {
            return slots;
        }

        return null;
    }

    /// <summary>
    /// Runs the live scan once at most until it succeeds. Called by Wrap()
    /// BEFORE any dynamic-table cache lookup ( and before SynchronizationRoot
    /// is taken ), so a table cached while no steam_api was visible is rebuilt
    /// as soon as the game's steam_api appears later ( the scan bumps the
    /// registry epoch, which invalidates the dynamic-table cache ). A missing
    /// steam_api is not latched forever; a module that was present but
    /// unextractable ( e.g. x86 thunks ) is not rescanned.
    ///
    /// Returns false when the caller owns the Windows loader lock and either
    /// another thread's scan is in flight or this caller's own scan cannot
    /// enumerate modules ( a renamed steam_api would otherwise be missed and
    /// the caller would receive an un-upgradable conservative wrapper ). The
    /// caller must then defer ( Wrap returns 0 ) instead of waiting or
    /// building a table from the pre-scan state: games cache interface
    /// pointers for the process lifetime, so a conservative wrapper handed
    /// out here can never be upgraded. Normal callers still wait for the
    /// in-flight scan to publish and enumerate renamed modules themselves.
    /// </summary>
    internal static bool EnsureLiveRegistry()
    {
        while (true)
        {
            if (Volatile.Read(ref liveSlots) != null)
            {
                return true;
            }

            if (Volatile.Read(ref liveScanInProgress) == 0 && Volatile.Read(ref liveScanAttempted))
            {
                // A previous scan finished ( or found a module without
                // extractable slots ): the checked-in registry stays active.
                return true;
            }

            // A loader-lock owner must never wait for a scanner: the scanner
            // may be blocked on that very loader lock. It can still perform
            // the scan itself when nobody else claimed it ( GetModuleHandleW
            // is recursive for the owning thread ); if another thread's scan
            // is already in flight it returns false so Wrap defers instead of
            // blocking. Probed only after the fast paths keep the common
            // published-registry Wrap off the PEB validation.
            var loaderLockSafe = !IsLoaderLockHeldByCurrentThread();

            if (Interlocked.CompareExchange(ref liveScanInProgress, 1, 0) == 0)
            {
                var deferForEnumerationUnavailable = false;
                try
                {
                    Volatile.Write(ref liveScanAttempted, true);
                    Volatile.Write(ref liveScanFoundModule, false);
                    var scanErrored = false;
                    try
                    {
                        LoaderLockProbe?.Invoke("live-registry-scan");
                        ScanSteamApiModule(loaderLockSafe);
                    }
                    catch (Exception error)
                    {
                        scanErrored = true;
                        RecordLiveRegistryError(liveScanModule, liveScanDiscoverySource, error.Message);
                        DebugLog(
                            $"Live slot registry: scan failed ({error.Message}) - keeping the checked-in registry."
                        );
                    }
                    if (
                        !scanErrored
                        && Volatile.Read(ref liveSlots) == null
                        && Volatile.Read(ref liveScanFoundModule)
                    )
                    {
                        RecordLiveRegistryNoThunks(liveScanModule, liveScanDiscoverySource);
                    }
                    if (Volatile.Read(ref liveSlots) == null && !Volatile.Read(ref liveScanFoundModule))
                    {
                        // Allow a later retry as soon as the game's steam_api is loaded.
                        Volatile.Write(ref liveScanAttempted, false);
                        if (!loaderLockSafe)
                        {
                            // A loader-lock owner cannot enumerate modules, so
                            // a missing standard-name module might still be a
                            // renamed steam_api. Report the registry as
                            // unavailable so Wrap defers ( 0 ) instead of
                            // publishing a table that can never be upgraded;
                            // a later normal caller can enumerate and scan.
                            deferForEnumerationUnavailable = true;
                        }
                    }
                }
                finally
                {
                    lock (LiveScanSync)
                    {
                        Volatile.Write(ref liveScanInProgress, 0);
                        Monitor.PulseAll(LiveScanSync);
                    }
                }

                return !deferForEnumerationUnavailable;
            }

            if (!loaderLockSafe)
            {
                // A loader-lock-constrained caller cannot wait for the in-flight
                // scan. Do not build a conservative
                // wrapper from the pre-scan state - tell Wrap to defer ( 0 )
                // so a later call after publication gets the verified table.
                return false;
            }

            // Normal Wrap callers wait for the in-flight scan to publish so the
            // table they build ( and hand out for the wrapper's lifetime ) is
            // not stale. The waiter does not hold any attach lock
            // the scanner could need.
            lock (LiveScanSync)
            {
                while (Volatile.Read(ref liveScanInProgress) != 0)
                {
                    Monitor.Wait(LiveScanSync);
                }
            }
        }
    }

    private static void ScanSteamApiModule(bool allowEnumeration)
    {
        var module = FindSteamApiModuleForScan(allowEnumeration, out var discoverySource);
        liveScanModule = module;
        liveScanDiscoverySource = discoverySource;
        Volatile.Write(ref liveScanFoundModule, module != 0);

        if (module == 0)
        {
            if (!liveScanMissingLogged)
            {
                liveScanMissingLogged = true;
                DebugLog("Live-Slot-Registry: no steam_api loaded - staying with the checked-in registry.");
            }
            RecordLiveRegistryNoModule(discoverySource);
            return;
        }

        var slots = new Dictionary<string, Dictionary<string, int>>();
        var argumentSlots = new Dictionary<string, Dictionary<string, int>>();
        var pins = new Dictionary<string, string>();
        var baseAddress = (byte*)module;
        if (baseAddress[0] != 0x4D || baseAddress[1] != 0x5A)
        {
            return;
        }

        var peOffset = *(int*)(baseAddress + 0x3C);
        var ntHeaders = baseAddress + peOffset;
        if (ntHeaders[0] != 0x50 || ntHeaders[1] != 0x45)
        {
            return;
        }

        var optionalHeader = ntHeaders + 24;
        // The export directory sits at OptionalHeader+112 for PE32+ but at
        // +96 for PE32 - reading the fixed PE32+ offset parsed the resource
        // directory as exports on 32-bit modules.
        var magic = *(ushort*)optionalHeader;
        var exportRva = *(uint*)(optionalHeader + (magic == 0x20B ? 112 : 96));
        if (exportRva == 0)
        {
            return;
        }

        var exportDir = baseAddress + exportRva;
        var numberOfNames = *(uint*)(exportDir + 0x18);
        var namesRva = *(uint*)(exportDir + 0x20);
        var ordinalsRva = *(uint*)(exportDir + 0x24);
        var functionsRva = *(uint*)(exportDir + 0x1C);
        var names = (uint*)(baseAddress + namesRva);
        var ordinals = (ushort*)(baseAddress + ordinalsRva);
        var functions = (uint*)(baseAddress + functionsRva);
        var slotsFound = 0;

        for (uint i = 0; i < numberOfNames && i < 4096; i++)
        {
            var name = ReadAnsi(baseAddress + names[i]);
            if (name.Length == 0)
            {
                continue;
            }

            if (name.StartsWith("SteamAPI_I", StringComparison.Ordinal))
            {
                // Flat thunk: SteamAPI_<IFamily>_<Method> - the family ends at
                // the next underscore, the remainder is the method name.
                var familyStart = "SteamAPI_".Length;
                var familyEnd = name.IndexOf('_', familyStart);
                if (familyEnd <= familyStart)
                {
                    continue;
                }

                var family = name[familyStart..familyEnd];
                if (!family.StartsWith("ISteam", StringComparison.Ordinal))
                {
                    continue;
                }

                var method = name[(familyEnd + 1)..];
                if (method.Length == 0 || method.StartsWith("v", StringComparison.Ordinal))
                {
                    // vNNN suffixes ( overloads of a method ) are not target
                    // slots - the real thunk has no suffix.
                    continue;
                }

                var ordinal = ordinals[i];
                var functionAddress = baseAddress + functions[ordinal];
                var slot = ReadThunkSlot(functionAddress);
                if (slot is null)
                {
                    continue;
                }

                if (!slots.TryGetValue(family, out var familySlots))
                {
                    familySlots = slots[family] = new Dictionary<string, int>();
                }

                // First entry wins ( consistent with the offline merge logic;
                // overloads can carry different slots ).
                if (!familySlots.ContainsKey(method))
                {
                    familySlots[method] = slot.Value;
                    slotsFound++;
                }

                if (ReadThunkArgumentSlots(functionAddress) is int argumentSlotCount)
                {
                    if (!argumentSlots.TryGetValue(family, out var familyArguments))
                    {
                        familyArguments = argumentSlots[family] = new Dictionary<string, int>();
                    }

                    familyArguments.TryAdd(method, argumentSlotCount);
                }

                continue;
            }

            if (
                name.StartsWith("SteamAPI_Steam", StringComparison.Ordinal)
                && name.EndsWith("v", StringComparison.Ordinal) is false
            )
            {
                // Versioned accessor: SteamAPI_Steam<Family>_vNNN pins the
                // version of this DLL for the family.
                var rest = name["SteamAPI_".Length..];
                var separator = rest.IndexOf("_v", StringComparison.Ordinal);
                if (separator > 0 && rest.Length == separator + 5)
                {
                    var family = "I" + rest[..separator];
                    var digits = rest[(separator + 2)..];
                    if (
                        digits.Length == 3
                        && char.IsAsciiDigit(digits[0])
                        && char.IsAsciiDigit(digits[1])
                        && char.IsAsciiDigit(digits[2])
                    )
                    {
                        pins.TryAdd(family, rest[..separator] + digits);
                    }
                }
            }
        }

        // ISteamClient has no versioned accessor - the pin sits as an ASCII
        // string in the DLL's data section ( e.g. "SteamClient017" ).
        if (!pins.ContainsKey("ISteamClient"))
        {
            var clientPin = FindAsciiPattern(baseAddress, ntHeaders);
            if (clientPin is { Length: > 0 })
            {
                pins.TryAdd("ISteamClient", clientPin);
            }
        }

        if (slotsFound > 0 || pins.Count > 0)
        {
            // Publish under SynchronizationRoot so a concurrent dynamic-table
            // resolve ( which holds it ) can never observe the new pins/slots
            // with the old epoch: either it sees the complete old state, or
            // the new tables plus the bumped epoch that invalidates its cache.
            lock (SynchronizationRoot)
            {
                Volatile.Write(ref liveSlots, slots);
                Volatile.Write(ref liveArgumentSlots, argumentSlots);
                Volatile.Write(ref livePins, pins);
                Interlocked.Increment(ref liveRegistryEpoch);
            }
            DebugLog(
                $"Live-Slot-Registry from steam_api: {slots.Count} families, "
                    + $"{slotsFound} slots, {pins.Count} pins ({pins.GetValueOrDefault("ISteamClient")})."
            );
            RecordLiveRegistryReady(module, discoverySource, slots.Count, slotsFound, pins);
        }
        else
        {
            DebugLog(
                "Live-Slot-Registry: no thunks extractable ( e.g. 32-bit API ) - the checked-in registry stays active."
            );
        }
    }

    private static string ReadAnsi(byte* address)
    {
        var end = address;
        while (*end != 0)
        {
            end++;
        }

        return System.Text.Encoding.ASCII.GetString(address, (int)(end - address));
    }

    /// <summary>
    /// Flat thunk pattern ( x64 ): mov (%rcx),%rax; jmp *(%rax) / *0xXX(%rax) /
    /// *0xXXXXXXXX(%rax). The slot sits in the jump displacement.
    /// </summary>
    private static int? ReadThunkArgumentSlots(byte* function)
    {
        if (sizeof(nint) != 4)
        {
            return null;
        }

        return ReadThunkArgumentSlots32(function);
    }

    /// <summary>
    /// Count the 32-bit stack argument words a flat wrapper pushes before its
    /// vtable call. The flat wrapper receives its arguments cdecl and converts
    /// them to the thiscall shape ( self in ECX ). Every argument push is one
    /// 4-byte slot; the vtable callee therefore cleans exactly that many
    /// bytes. Only the small instruction subset emitted by the SDK thunks is
    /// accepted. Anything else returns null so the caller requires an anchor
    /// proof instead of guessing at stack cleanup.
    /// </summary>
    internal static int? ReadThunkArgumentSlots32(byte* function)
    {
        var cursor = 0;
        if (function[0] == 0x55 && function[1] == 0x8B && function[2] == 0xEC)
        {
            cursor = 3;
        }

        var argumentSlots = 0;
        for (var step = 0; step < 256; step++)
        {
            var opcode = function[cursor];
            if (opcode is 0xCC or 0xC3 or 0xC2)
            {
                return null;
            }

            if (opcode is >= 0x50 and <= 0x57)
            {
                if (opcode is 0x54 or 0x55)
                {
                    return null;
                }

                // EBX/ESI/EDI pushes before any argument work save local
                // state, not call arguments. Once argument preparation has
                // started, a callee-saved push is ambiguous and is refused.
                if (opcode is 0x53 or 0x56 or 0x57)
                {
                    if (argumentSlots != 0)
                    {
                        return null;
                    }

                    cursor++;
                    continue;
                }

                argumentSlots++;
                cursor++;
                continue;
            }

            if (opcode == 0x68)
            {
                argumentSlots++;
                cursor += 5;
                continue;
            }

            if (opcode == 0x6A)
            {
                argumentSlots++;
                cursor += 2;
                continue;
            }

            // pop ebp is part of the tail-jump epilogue; other pops before
            // the call could be local stack manipulation.
            if (opcode == 0x5D)
            {
                cursor++;
                continue;
            }

            if (opcode is >= 0x58 and <= 0x5F || opcode == 0x8F)
            {
                return null;
            }

            if (opcode == 0xFF)
            {
                var modrm = function[cursor + 1];
                var group = (modrm >> 3) & 7;
                if (group == 6)
                {
                    argumentSlots++;
                    cursor += 1 + ThunkModRmLength32(function, cursor + 1);
                    continue;
                }

                if (group is 2 or 4)
                {
                    return argumentSlots;
                }

                return null;
            }

            if (opcode is 0x80 or 0x81 or 0x82 or 0x83)
            {
                var modrm = function[cursor + 1];
                var immediateBytes = opcode == 0x81 ? 4 : 1;
                if ((opcode == 0x81 || opcode == 0x83) && modrm == 0xEC && argumentSlots != 0)
                {
                    // The compiler reserved part of the outgoing argument
                    // block with SUB ESP after some explicit pushes ( the
                    // TrackAppUsageEvent pattern ). Once argument pushes have
                    // started, those bytes belong to the thiscall argument
                    // area and must be popped by the callee. Before argument
                    // pushes ( sret scratch buffers ) they remain locals.
                    var amount = opcode == 0x81 ? *(uint*)(function + cursor + 2) : function[cursor + 2];
                    if (amount % 4 != 0)
                    {
                        return null;
                    }

                    argumentSlots += (int)(amount / 4);
                }

                cursor += 1 + ThunkModRmLength32(function, cursor + 1) + immediateBytes;
                continue;
            }

            if (opcode is 0x88 or 0x89 or 0x8A or 0x8B or 0x8C or 0x8D)
            {
                cursor += 1 + ThunkModRmLength32(function, cursor + 1);
                continue;
            }

            if (opcode == 0xC7)
            {
                // C7 /0 id: opcode + ModRM/SIB/displacement + imm32.
                cursor += 5 + ThunkModRmLength32(function, cursor + 1);
                continue;
            }

            if (opcode is >= 0xB8 and <= 0xBF)
            {
                cursor += 5;
                continue;
            }

            return null;
        }

        return null;
    }

    private static int ThunkModRmLength32(byte* function, int offset)
    {
        var modrm = function[offset];
        var mod = modrm >> 6;
        var rm = modrm & 7;
        var length = 1;
        if (mod != 3 && rm == 4)
        {
            var sib = function[offset + length];
            length++;
            if (mod == 0 && (sib & 7) == 5)
            {
                length += 4;
            }
        }

        if (mod == 0 && rm == 5)
        {
            length += 4;
        }
        else if (mod == 1)
        {
            length += 1;
        }
        else if (mod == 2)
        {
            length += 4;
        }

        return length;
    }

    private static int? ReadThunkSlot(byte* function)
    {
        if (sizeof(nint) == 4)
        {
            return ReadThunkSlot32(function);
        }

        if (function[0] != 0x48 || function[1] != 0x8B || function[2] != 0x01)
        {
            return null;
        }

        if (function[3] == 0x48 && function[4] == 0xFF && function[5] == 0x20)
        {
            return 0;
        }

        if (function[3] == 0x48 && function[4] == 0xFF && function[5] == 0x60)
        {
            var displacement = function[6];
            if (displacement % 8 == 0)
            {
                return displacement / 8;
            }

            return null;
        }

        if (function[3] == 0x48 && function[4] == 0xFF && function[5] == 0xA0)
        {
            var displacement = *(uint*)(function + 7);
            if (displacement % 8 == 0 && displacement < 0x800)
            {
                return (int)(displacement / 8);
            }
        }

        return null;
    }

    /// <summary>
    /// Flat thunk patterns ( x86, verified against a shipped 32-bit
    /// steam_api.dll - 856 of its 915 flat exports match ): the cdecl flat
    /// export moves self into ECX ( thiscall ), loads the vtable and jumps
    /// or calls the slot. Frame and frameless prologues both exist, argument
    /// pushes and small stack scratch frames may sit between the stages, and
    /// the slot reference is one of:
    ///   55 8b ec 8b 4d 08 ...   push ebp; mov ebp,esp; mov ecx,[ebp+8]
    ///   8b 4c 24 04 ...          mov ecx,[esp+4]
    /// followed by the vtable load ( mov eax,[ecx] ) and
    ///   jmp/call [eax] / [eax+disp8] / [eax+disp32]
    ///   mov eax,[eax(+disp)]; jmp/call eax  ( register tail, incl. pop ebp )
    /// Anything else ( x87 shuffles, real stack frames ) is not a plain
    /// thunk: it stays unverified and passes through, the safe default.
    /// </summary>
    private static int? ReadThunkSlot32(byte* function)
    {
        int cursor = 0;
        if (function[0] == 0x55 && function[1] == 0x8B && function[2] == 0xEC)
        {
            cursor = 3;
        }

        // self -> ECX: the cdecl flat argument becomes the thiscall this.
        int i = cursor;
        bool found = false;
        for (int step = 0; step < 32; step++)
        {
            if (EndsThunk32(function[i]))
            {
                return null;
            }

            var skip = SkipsThunkStage32(function, i);
            if (skip > 0)
            {
                i += skip;
                continue;
            }

            if (function[i] == 0x8B && function[i + 1] == 0x4D && function[i + 2] == 0x08)
            {
                i += 3;
                found = true;
                break;
            }

            if (function[i] == 0x8B && function[i + 1] == 0x4C && function[i + 2] == 0x24)
            {
                i += 4;
                found = true;
                break;
            }

            return null;
        }

        if (!found)
        {
            return null;
        }

        // vtable load ( mov eax,[ecx] ).
        found = false;
        for (int step = 0; step < 32; step++)
        {
            if (EndsThunk32(function[i]))
            {
                return null;
            }

            var skip = SkipsThunkStage32(function, i);
            if (skip > 0)
            {
                i += skip;
                continue;
            }

            if (function[i] == 0x8B && function[i + 1] == 0x01)
            {
                i += 2;
                found = true;
                break;
            }

            return null;
        }

        if (!found)
        {
            return null;
        }

        // Slot reference behind the vtable load.
        while (i + 5 < 64)
        {
            if (EndsThunk32(function[i]))
            {
                return null;
            }

            var skip = SkipsThunkStage32(function, i);
            if (skip > 0)
            {
                i += skip;
                continue;
            }

            if (function[i] == 0xFF)
            {
                var mode = function[i + 1];
                if (mode == 0x20 || mode == 0x10)
                {
                    return 0;
                }

                if (mode == 0x60 || mode == 0x50)
                {
                    return Slot32(function[i + 2]);
                }

                if (mode == 0xA0 || mode == 0x90)
                {
                    return Slot32(*(uint*)(function + i + 2));
                }

                return null;
            }

            if (function[i] == 0x8B)
            {
                var mode = function[i + 1];
                if (mode == 0x00)
                {
                    return EndsThunkWithRegisterTail32(function, i + 2) ? 0 : null;
                }

                if (mode == 0x40)
                {
                    return EndsThunkWithRegisterTail32(function, i + 3) ? Slot32(function[i + 2]) : null;
                }

                if (mode == 0x80)
                {
                    return EndsThunkWithRegisterTail32(function, i + 6)
                        ? Slot32(*(uint*)(function + i + 2))
                        : null;
                }

                return null;
            }

            return null;
        }

        return null;

        static int? Slot32(uint displacement) =>
            displacement % 4 == 0 && displacement < 0x200 ? (int)(displacement / 4) : null;

        static bool EndsThunk32(byte opcode) => opcode is 0xC3 or 0xC2 or 0xCC;

        /// <summary>
        /// Byte lengths of the inter-stage filler the compiler emits between
        /// the prologue, the vtable load and the slot reference: argument and
        /// register pushes, pop ebp before a register tail jump, pops, and
        /// the small lea/sub/add esp scratch frames. 0 = no filler matched.
        /// </summary>
        static int SkipsThunkStage32(byte* function, int i)
        {
            if (function[i] == 0xFF && function[i + 1] == 0x75)
            {
                return 3; // push [ebp+x]
            }

            if (function[i] is >= 0x50 and <= 0x57 or 0x5d)
            {
                return 1; // push reg / pop ebp ( tail sequences )
            }

            if (function[i] is 0x58 or 0x59 or 0x5a or 0x5b or 0x5e or 0x5f)
            {
                return 1; // pop reg
            }

            if (function[i] == 0x8D && function[i + 1] == 0x55)
            {
                return 3; // lea edx,[ebp-x]
            }

            if (function[i] == 0x83 && (function[i + 1] == 0xEC || function[i + 1] == 0xC4))
            {
                return 3; // sub/add esp,imm8
            }

            return 0;
        }

        static bool EndsThunkWithRegisterTail32(byte* function, int i)
        {
            // The register jump/call follows within a few bytes; only the
            // pop ebp of the tail sequence may sit in between.
            for (int k = i; k < i + 6; k++)
            {
                if (function[k] == 0x5d)
                {
                    continue;
                }

                return function[k] == 0xFF && (function[k + 1] == 0xE0 || function[k + 1] == 0xD0);
            }

            return false;
        }
    }

    /// <summary>Bounded search for an ASCII string in the loaded module's data sections.</summary>
    private static string? FindAsciiPattern(byte* baseAddress, byte* ntHeaders)
    {
        var sectionCount = *(ushort*)(ntHeaders + 6);
        var optionalHeaderSize = *(ushort*)(ntHeaders + 20);
        var sectionTable = ntHeaders + 24 + optionalHeaderSize;
        for (int i = 0; i < sectionCount && i < 16; i++)
        {
            var section = sectionTable + i * 40;
            var virtualSize = *(uint*)(section + 8);
            var virtualAddress = *(uint*)(section + 12);
            if (virtualSize == 0 || virtualSize > 0x200000)
            {
                continue;
            }

            var region = baseAddress + virtualAddress;
            for (uint offset = 0; offset + 14 < virtualSize; offset++)
            {
                if (region[offset] != (byte)'S')
                {
                    continue;
                }

                var candidate = ReadAnsi(region + offset);
                if (
                    candidate.Length == 14
                    && candidate.StartsWith("SteamClient0", StringComparison.Ordinal)
                    && char.IsAsciiDigit(candidate[11])
                    && char.IsAsciiDigit(candidate[12])
                    && char.IsAsciiDigit(candidate[13])
                )
                {
                    return candidate;
                }
            }
        }

        return null;
    }
}
