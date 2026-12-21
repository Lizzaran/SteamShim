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
        var moduleSize = GetModuleImageSize(module);
        if (!InModuleRange(baseAddress, moduleSize, 0, 0x40))
        {
            return;
        }

        var peOffsetValue = *(int*)(baseAddress + 0x3C);
        if (peOffsetValue < 0 || !InModuleRange(baseAddress, moduleSize, (ulong)peOffsetValue, 24))
        {
            return;
        }
        var peOffset = (uint)peOffsetValue;
        var ntHeaders = baseAddress + peOffset;
        if (ntHeaders[0] != 0x50 || ntHeaders[1] != 0x45)
        {
            return;
        }
        if (!InModuleRange(baseAddress, moduleSize, peOffset + 24, 2))
        {
            return;
        }
        var optionalHeader = ntHeaders + 24;
        // The export directory sits at OptionalHeader+112 for PE32+ but at
        // +96 for PE32 - reading the fixed PE32+ offset parsed the resource
        // directory as exports on 32-bit modules.
        var magic = *(ushort*)optionalHeader;
        var dataDirectoryOffset = magic == 0x20B ? 112 : 96;
        var optionalHeaderSize = *(ushort*)(ntHeaders + 20);
        if (
            optionalHeaderSize < dataDirectoryOffset + 8
            || !InModuleRange(baseAddress, moduleSize, peOffset + 24, (ulong)dataDirectoryOffset + 8)
        )
        {
            return;
        }
        var exportRva = *(uint*)(optionalHeader + dataDirectoryOffset);
        if (exportRva == 0)
        {
            return;
        }

        var exportDir = baseAddress + exportRva;
        if (ThunkReadableBytes(baseAddress, ntHeaders, exportDir, 0x28, moduleSize) < 0x28)
        {
            return;
        }
        var numberOfNames = *(uint*)(exportDir + 0x18);
        var numberOfFunctions = *(uint*)(exportDir + 0x14);
        var namesRva = *(uint*)(exportDir + 0x20);
        var ordinalsRva = *(uint*)(exportDir + 0x24);
        var functionsRva = *(uint*)(exportDir + 0x1C);
        var names = (uint*)(baseAddress + namesRva);
        var ordinals = (ushort*)(baseAddress + ordinalsRva);
        var functions = (uint*)(baseAddress + functionsRva);
        var requestedNameCount = Math.Min(numberOfNames, 4096u);
        var namesTableBytes = ThunkReadableBytes(
            baseAddress,
            ntHeaders,
            baseAddress + namesRva,
            (int)(requestedNameCount * 4),
            moduleSize
        );
        var ordinalsTableBytes = ThunkReadableBytes(
            baseAddress,
            ntHeaders,
            baseAddress + ordinalsRva,
            (int)(requestedNameCount * 2),
            moduleSize
        );
        var exportNameCount = Math.Min(
            Math.Min(requestedNameCount, (uint)(namesTableBytes / 4)),
            (uint)(ordinalsTableBytes / 2)
        );
        var functionCount = Math.Min(numberOfFunctions, 16384u);
        var functionTableBytes = ThunkReadableBytes(
            baseAddress,
            ntHeaders,
            baseAddress + functionsRva,
            (int)(functionCount * 4),
            moduleSize
        );
        var readableFunctionCount = Math.Min(functionCount, (uint)(functionTableBytes / 4));
        var functionRvas = new uint[(int)readableFunctionCount];
        for (var index = 0; index < functionRvas.Length; index++)
            functionRvas[index] = functions[index];
        Array.Sort(functionRvas);
        var nextFunctionRvas = new List<uint>();
        foreach (var functionRva in functionRvas)
        {
            if (
                functionRva != 0
                && ThunkReadableBytes(
                    baseAddress,
                    ntHeaders,
                    baseAddress + functionRva,
                    1,
                    moduleSize,
                    requireExecutable: true
                ) > 0
            )
            {
                nextFunctionRvas.Add(functionRva);
            }
        }
        var executableFunctionRvas = nextFunctionRvas.ToArray();
        var slotsFound = 0;

        for (uint i = 0; i < exportNameCount; i++)
        {
            var nameAddress = baseAddress + names[i];
            var nameBytes = ThunkReadableBytes(baseAddress, ntHeaders, nameAddress, 512, moduleSize);
            var name = nameBytes > 0 ? ReadAnsi(nameAddress, nameBytes) : "";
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
                if (ordinal >= readableFunctionCount)
                {
                    continue;
                }
                var functionRva = functions[ordinal];
                var functionAddress = baseAddress + functionRva;
                var nextRva = NextExportRva(executableFunctionRvas, functionRva);
                var scanLimit = sizeof(nint) == 4 ? X86ThunkScanBytes : FlatThunkScanBytes;
                if (nextRva > functionRva)
                    scanLimit = (int)Math.Min((uint)scanLimit, nextRva - functionRva);
                var readable = ThunkReadableBytes(
                    baseAddress,
                    ntHeaders,
                    functionAddress,
                    scanLimit,
                    moduleSize,
                    requireExecutable: true
                );
                var slot = ReadThunkSlot(functionAddress, readable);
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

                if (ReadThunkArgumentSlots(functionAddress, readable) is int argumentSlotCount)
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
                    var stem = rest[..separator];
                    const string apiSuffix = "_SteamAPI";
                    if (stem.EndsWith(apiSuffix, StringComparison.Ordinal))
                        stem = stem[..^apiSuffix.Length];
                    var family = "I" + stem;
                    var digits = rest[(separator + 2)..];
                    if (
                        digits.Length == 3
                        && char.IsAsciiDigit(digits[0])
                        && char.IsAsciiDigit(digits[1])
                        && char.IsAsciiDigit(digits[2])
                    )
                    {
                        pins.TryAdd(family, stem + digits);
                    }
                }
            }
        }

        // ISteamClient has no versioned accessor - the pin sits as an ASCII
        // string in the DLL's data section ( e.g. "SteamClient017" ).
        if (!pins.ContainsKey("ISteamClient"))
        {
            var clientPin = FindAsciiPattern(baseAddress, ntHeaders, moduleSize);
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

    private static string ReadAnsi(byte* address, int maxBytes = int.MaxValue)
    {
        var length = 0;
        while (length < maxBytes && address[length] != 0)
        {
            length++;
        }

        return System.Text.Encoding.ASCII.GetString(address, length);
    }

    private const int FlatThunkScanBytes = 64;

    // 256 decoder steps can advance 11 bytes each (0x81 with SIB+disp32+imm32).
    private const int X86ThunkScanBytes = 4096;
    private const int X86SlotBufferBytes = 512;

    private static uint NextExportRva(uint[] sortedRvas, uint current)
    {
        var index = Array.BinarySearch(sortedRvas, current);
        if (index < 0)
            index = ~index;
        while (index < sortedRvas.Length && sortedRvas[index] <= current)
            index++;
        return index < sortedRvas.Length ? sortedRvas[index] : 0;
    }

    /// <summary>
    /// Flat export decoder. The terse form is mov (%rcx),%rax plus
    /// jmp *(%rax) / *0xXX(%rax) / *0xXXXXXXXX(%rax), but Valve also emits
    /// wrappers with a stack prologue, argument setup or a register-tail
    /// dispatch (mov r10,[rax+slot]; jmp r10). Track the vtable register and
    /// the method-pointer register through the first dispatch.
    /// </summary>
    private static int? ReadThunkArgumentSlots(byte* function, int readableBytes)
    {
        if (sizeof(nint) != 4)
        {
            return null;
        }

        return ReadThunkArgumentSlots32Bounded(function, readableBytes);
    }

    internal static int? ReadThunkArgumentSlots32Bounded(byte* function, int readableBytes)
    {
        if (readableBytes <= 0)
        {
            return null;
        }

        Span<byte> bounded = stackalloc byte[X86ThunkScanBytes];
        bounded.Fill(0xCC);
        new ReadOnlySpan<byte>(function, Math.Min(readableBytes, X86ThunkScanBytes)).CopyTo(bounded);
        fixed (byte* pointer = bounded)
            return ReadThunkArgumentSlots32(pointer);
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

    private static int? ReadThunkSlot(byte* function, int readableBytes)
    {
        if (sizeof(nint) == 4)
        {
            return ReadThunkSlot32Bounded(function, readableBytes);
        }

        if (readableBytes <= 0)
        {
            return null;
        }

        return DecodeFlatThunk(new ReadOnlySpan<byte>(function, Math.Min(readableBytes, FlatThunkScanBytes)));
    }

    internal static int? ReadThunkSlot32Bounded(byte* function, int readableBytes)
    {
        if (readableBytes <= 0)
        {
            return null;
        }

        Span<byte> bounded = stackalloc byte[X86SlotBufferBytes];
        bounded.Fill(0xCC);
        new ReadOnlySpan<byte>(function, Math.Min(readableBytes, X86SlotBufferBytes)).CopyTo(bounded);
        fixed (byte* pointer = bounded)
            return ReadThunkSlot32(pointer);
    }

    private static ulong GetModuleImageSize(nint module)
    {
        if (
            K32GetModuleInformation(-1, module, out var information, (uint)sizeof(ModuleInformation))
            && information.Base == module
            && information.Size != 0
        )
        {
            return information.Size;
        }

        if (VirtualQuery(module, out var region, (nuint)sizeof(MemoryBasicInformation)) != 0)
        {
            return (ulong)region.RegionSize;
        }

        return 0;
    }

    private static bool InModuleRange(byte* baseAddress, ulong moduleSize, ulong offset, ulong length) =>
        moduleSize != 0 && offset <= moduleSize && length <= moduleSize - offset;

    private static bool InModuleRange(byte* baseAddress, ulong moduleSize, byte* address, ulong length) =>
        address >= baseAddress
        && InModuleRange(baseAddress, moduleSize, (ulong)(address - baseAddress), length);

    /// <summary>
    /// Return how many thunk bytes are backed by the containing PE section.
    /// Export tables are untrusted input: a malformed or truncated image must
    /// not make the decoder read past a mapped section.
    /// </summary>
    private static int ThunkReadableBytes(
        byte* baseAddress,
        byte* ntHeaders,
        byte* function,
        int limit,
        ulong moduleSize,
        bool requireExecutable = false
    )
    {
        if (
            limit <= 0
            || !InModuleRange(baseAddress, moduleSize, function, 1)
            || !InModuleRange(baseAddress, moduleSize, ntHeaders, 24)
        )
        {
            return 0;
        }

        var rva = (ulong)(function - baseAddress);
        var sectionCount = Math.Min((int)*(ushort*)(ntHeaders + 6), 96);
        var optionalHeaderSize = *(ushort*)(ntHeaders + 20);
        var sectionTableOffset = (ulong)(ntHeaders - baseAddress) + 24 + optionalHeaderSize;
        if (
            sectionCount <= 0
            || !InModuleRange(baseAddress, moduleSize, sectionTableOffset, (ulong)sectionCount * 40)
        )
        {
            return 0;
        }

        var sectionTable = ntHeaders + 24 + optionalHeaderSize;
        for (int i = 0; i < sectionCount; i++)
        {
            var section = sectionTable + i * 40;
            var virtualSize = *(uint*)(section + 8);
            var virtualAddress = *(uint*)(section + 12);
            var rawSize = *(uint*)(section + 16);
            var mapped = virtualSize != 0 ? virtualSize : rawSize;
            if (mapped == 0)
            {
                continue;
            }
            if (requireExecutable && (*(uint*)(section + 36) & 0x20000000u) == 0)
            {
                continue;
            }

            var start = (ulong)virtualAddress;
            if (start >= moduleSize)
            {
                continue;
            }
            var end = Math.Min(start + mapped, moduleSize);
            if (rva >= start && rva < end)
            {
                return (int)Math.Min((ulong)limit, end - rva);
            }
        }

        return 0;
    }

    internal static int? DecodeFlatThunk(ReadOnlySpan<byte> code)
    {
        var vtableRegisters = 0;
        Span<int> slotRegisters = stackalloc int[16];
        for (var register = 0; register < slotRegisters.Length; register++)
        {
            slotRegisters[register] = -1;
        }
        for (var index = 0; index + 2 < code.Length; index++)
        {
            var hasRex = code[index] >= 0x40 && code[index] <= 0x4F;
            var rex = hasRex ? code[index] : (byte)0;
            var opIndex = hasRex ? index + 1 : index;
            if (opIndex + 1 >= code.Length)
            {
                break;
            }
            var opcode = code[opIndex];
            if (opcode == 0x8B && (rex & 0x08) != 0)
            {
                var modrm = code[opIndex + 1];
                var mod = modrm >> 6;
                var register = ((modrm >> 3) & 7) | ((rex & 0x04) << 1);
                var baseRegister = (modrm & 7) | ((rex & 0x01) << 3);
                if (mod == 0)
                {
                    if (baseRegister is 1 or 2)
                    {
                        vtableRegisters |= 1 << register;
                    }
                    else if ((vtableRegisters & (1 << baseRegister)) != 0)
                    {
                        // mov reg, [vtable]: slot 0, then usually jmp reg.
                        slotRegisters[register] = 0;
                    }
                    continue;
                }
                if (mod is not (1 or 2) || (vtableRegisters & (1 << baseRegister)) == 0)
                {
                    continue;
                }
                if ((mod == 1 && opIndex + 2 >= code.Length) || (mod == 2 && opIndex + 6 > code.Length))
                {
                    continue;
                }
                var displacement = mod == 1 ? (sbyte)code[opIndex + 2] : ReadUInt32(code, opIndex + 2);
                if (displacement >= 0 && displacement % 8 == 0 && displacement < 0x800)
                {
                    slotRegisters[register] = displacement / 8;
                }
                continue;
            }
            if (opcode != 0xFF)
            {
                continue;
            }
            var callModrm = code[opIndex + 1];
            var callMod = callModrm >> 6;
            var extension = (callModrm >> 3) & 7;
            if (extension is not (2 or 4))
            {
                continue;
            }
            if (callMod == 3)
            {
                var register = (callModrm & 7) | ((rex & 0x01) << 3);
                if (slotRegisters[register] >= 0)
                {
                    return slotRegisters[register];
                }
                continue;
            }
            var callBase = (callModrm & 7) | ((rex & 0x01) << 3);
            if ((vtableRegisters & (1 << callBase)) == 0)
            {
                continue;
            }
            int slotDisplacement;
            if (callMod == 0)
            {
                if (callBase is 4 or 5)
                {
                    continue;
                }
                slotDisplacement = 0;
            }
            else if (callMod == 1)
            {
                if (opIndex + 2 >= code.Length)
                {
                    continue;
                }
                slotDisplacement = (sbyte)code[opIndex + 2];
            }
            else
            {
                if (opIndex + 6 > code.Length)
                {
                    continue;
                }
                slotDisplacement = ReadUInt32(code, opIndex + 2);
            }
            if (slotDisplacement >= 0 && slotDisplacement % 8 == 0 && slotDisplacement < 0x800)
            {
                return slotDisplacement / 8;
            }
        }

        return null;
    }

    private static int ReadUInt32(ReadOnlySpan<byte> code, int offset) =>
        code[offset] | (code[offset + 1] << 8) | (code[offset + 2] << 16) | (code[offset + 3] << 24);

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
                    return Slot32(unchecked((uint)(sbyte)function[i + 2]));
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
                    return EndsThunkWithRegisterTail32(function, i + 3)
                        ? Slot32(unchecked((uint)(sbyte)function[i + 2]))
                        : null;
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
    private static string? FindAsciiPattern(byte* baseAddress, byte* ntHeaders, ulong moduleSize)
    {
        if (!InModuleRange(baseAddress, moduleSize, ntHeaders, 24))
        {
            return null;
        }
        var sectionCount = *(ushort*)(ntHeaders + 6);
        var optionalHeaderSize = *(ushort*)(ntHeaders + 20);
        var sectionCountToScan = Math.Min((int)sectionCount, 16);
        var sectionTableOffset = (ulong)(ntHeaders - baseAddress) + 24 + optionalHeaderSize;
        if (
            sectionCountToScan <= 0
            || !InModuleRange(baseAddress, moduleSize, sectionTableOffset, (ulong)sectionCountToScan * 40)
        )
        {
            return null;
        }
        var sectionTable = ntHeaders + 24 + optionalHeaderSize;
        string? best = null;
        var bestNumber = -1;
        for (int i = 0; i < sectionCountToScan; i++)
        {
            var section = sectionTable + i * 40;
            var virtualSize = *(uint*)(section + 8);
            var virtualAddress = *(uint*)(section + 12);
            if (virtualSize == 0 || virtualSize > 0x200000)
            {
                continue;
            }
            if (virtualAddress >= moduleSize || (ulong)virtualSize > moduleSize - virtualAddress)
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

                var candidate = ReadAnsi(region + offset, (int)Math.Min(64u, virtualSize - offset));
                if (
                    candidate.Length == 14
                    && candidate.StartsWith("SteamClient", StringComparison.Ordinal)
                    && char.IsAsciiDigit(candidate[11])
                    && char.IsAsciiDigit(candidate[12])
                    && char.IsAsciiDigit(candidate[13])
                )
                {
                    var number =
                        (candidate[11] - '0') * 100 + (candidate[12] - '0') * 10 + (candidate[13] - '0');
                    if (number > bestNumber)
                    {
                        bestNumber = number;
                        best = candidate;
                    }
                }
            }
        }

        return best;
    }
}
