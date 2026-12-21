using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SteamShim;

unsafe partial class Program
{
    static void TestNativeRuntimeRegressions()
    {
        TestLiveRegistryRetryReachesCachedDynamicTable();
        TestLiveRegistryScanDoesNotNeedSynchronizationRoot();
        TestAbiGatedAuthSessionTicketAdapter();
        TestNewerVersionTolerantSteamId();
        TestNewerVersionAdaptedSlotMap();
        TestNewerVersionAppendOnlyGenericForwarder();
        TestNewerVersionNonAppendChangesStayUnmounted();
        TestLiveRegistryRenamedModuleFallback();
        TestModernAccessorPin();
        TestLoaderLockRenamedModuleDefers();
        TestDynamicTableKeepsSlotsBeyondOldLimit();
        TestCompatibilityReport();
        TestAchievementStringsSurviveSiblingApi();
        TestAttachLoaderOperationsOutsideSynchronizationRoot();
        TestFlatThunkDecoderAndClientPin();
        TestFlatThunkStopsAtSectionEnd();
        TestFlatThunkStopsAtNextExport();
        TestMalformedExportDirectoryDoesNotFault();
    }

    static void TestFlatThunkDecoderAndClientPin()
    {
        Check(
            Native.DecodeFlatThunk(new byte[] { 0x48, 0x8B, 0x01, 0x48, 0xFF, 0x60, 0x10 }) == 2,
            "disp8 rax thunk decodes"
        );
        Check(
            Native.DecodeFlatThunk(new byte[] { 0x48, 0x8B, 0x01, 0x48, 0xFF, 0xA0, 0x98, 0x00, 0x00, 0x00 })
                == 19,
            "disp32 rax thunk decodes"
        );
        Check(
            Native.DecodeFlatThunk(new byte[] { 0x4C, 0x8B, 0x11, 0x49, 0xFF, 0x62, 0x68 }) == 13,
            "r10-based thunk decodes"
        );
        Check(
            Native.DecodeFlatThunk(
                new byte[]
                {
                    0x48,
                    0x83,
                    0xEC,
                    0x28,
                    0x48,
                    0x8B,
                    0x01,
                    0x4C,
                    0x8B,
                    0xC2,
                    0x48,
                    0x8D,
                    0x54,
                    0x24,
                    0x30,
                    0xFF,
                    0x90,
                    0x30,
                    0x01,
                    0x00,
                    0x00,
                    0x48,
                    0x8B,
                    0x00,
                    0x48,
                    0x83,
                    0xC4,
                    0x28,
                    0xC3,
                }
            ) == 38,
            "stack-prologue call wrapper decodes"
        );
        Check(
            Native.DecodeFlatThunk(
                new byte[]
                {
                    0x48,
                    0x8B,
                    0x01,
                    0x4C,
                    0x8B,
                    0x90,
                    0x10,
                    0x01,
                    0x00,
                    0x00,
                    0x0F,
                    0xB7,
                    0x44,
                    0x24,
                    0x28,
                    0x66,
                    0x89,
                    0x44,
                    0x24,
                    0x28,
                    0x49,
                    0xFF,
                    0xE2,
                }
            ) == 34,
            "register-tail dispatch decodes"
        );
        Check(
            Native.DecodeFlatThunk(new byte[] { 0x48, 0x8B, 0x01, 0x4C, 0x8B, 0x10, 0x49, 0xFF, 0xE2 }) == 0,
            "register-tail slot zero decodes"
        );
        Check(
            Native.DecodeFlatThunk(new byte[] { 0xFF, 0x60, 0x10 }) is null,
            "a dispatch without a vtable load stays unmapped"
        );
        Check(
            Native.DecodeFlatThunk(new byte[] { 0x48, 0x8B, 0x01, 0x48, 0xFF, 0xA0, 0xF8, 0xFF, 0xFF, 0xFF })
                is null,
            "a negative disp32 is not a valid vtable slot"
        );
        Check(
            Native.DecodeFlatThunk(new byte[] { 0x48, 0x8B, 0x01, 0x48, 0xFF, 0x60, 0xF8 }) is null,
            "a negative disp8 is not a valid vtable slot"
        );
        var synthetic = AllocateSyntheticSteamApiModule(
            "SteamUser021",
            ["SteamClient017", "SteamClient020"],
            new byte[]
            {
                0x48,
                0x8B,
                0x01,
                0x4C,
                0x8B,
                0x90,
                0x10,
                0x01,
                0x00,
                0x00,
                0x0F,
                0xB7,
                0x44,
                0x24,
                0x28,
                0x66,
                0x89,
                0x44,
                0x24,
                0x28,
                0x49,
                0xFF,
                0xE2,
            }
        );
        using var scope = new LiveRegistryTestScope(true, synthetic);
        var original = AllocateTestInstance(AllocateTestVtable(128));
        var wrapper = Native.Wrap(original, "SteamUser021");
        Check(wrapper != 0 && wrapper != original, "synthetic module scans for its live pin");
        Check(
            Native.GetLivePinnedVersion("ISteamUser") == "SteamUser021",
            "the versioned accessor pin is published"
        );
        Check(
            Native.GetLivePinnedVersion("ISteamClient") == "SteamClient020",
            "the newest client pin wins over the compatibility string"
        );
        Check(
            Native.GetLiveSlotForFamily("ISteamUser", "GetSteamID") == 34,
            "the live scanner uses the register-tail thunk slot"
        );
    }

    // ---- live-registry retry reaches an already cached table ----

    static void WriteAscii(nint module, int offset, string text)
    {
        var bytes = Encoding.ASCII.GetBytes(text + "\0");
        Marshal.Copy(bytes, 0, module + offset, bytes.Length);
    }

    /// <summary>
    /// Builds a minimal in-memory PE image with a STEAM_API-shaped export
    /// directory: one versioned accessor pin ( SteamAPI_SteamUser_v021 ) and
    /// one flat thunk export ( SteamAPI_ISteamUser_GetSteamID -> slot 2 ). The
    /// real ScanSteamApiModule parses this image; only module discovery is
    /// redirected through the internal test seam ( no steam_api64.dll is
    /// loaded into the test host ). The image is process-lifetime scratch,
    /// like every other Native memory allocation.
    /// </summary>
    static nint AllocateSyntheticSteamApiModule(
        string pinVersion = "SteamUser021",
        string[]? clientPins = null,
        byte[]? flatThunk = null,
        bool modernAccessor = false,
        uint sectionVirtualSize = 0x600,
        byte[]? followingFlatThunk = null
    )
    {
        const int NtOffset = 0x80;
        const int OptionalHeaderSize = 0xF0;
        const int ExportOffset = 0x200;
        const int NamesRva = 0x300;
        const int OrdinalsRva = 0x320;
        const int FunctionsRva = 0x340;
        const int PinNameRva = 0x380;
        // Leave enough room for the modern _SteamAPI_ accessor spelling.
        const int FlatNameRva = 0x3B0;
        const int FlatThunkRva = 0x3D0;

        var module = (byte*)NativeMemory.AllocZeroed(0x600);
        module[0] = (byte)'M';
        module[1] = (byte)'Z';
        *(int*)(module + 0x3C) = NtOffset;
        var nt = module + NtOffset;
        nt[0] = (byte)'P';
        nt[1] = (byte)'E';
        *(ushort*)(nt + 6) = 0;
        *(ushort*)(nt + 20) = OptionalHeaderSize;
        var optional = nt + 24;
        *(ushort*)optional = 0x20B; // PE32+
        *(uint*)(optional + 112) = ExportOffset;
        *(ushort*)(nt + 6) = 1;
        var moduleSection = nt + 24 + OptionalHeaderSize;
        *(uint*)(moduleSection + 8) = sectionVirtualSize;
        *(uint*)(moduleSection + 12) = 0;
        *(uint*)(moduleSection + 16) = 0x600;
        *(uint*)(moduleSection + 36) = 0x60000020; // code, execute, read

        var export = module + ExportOffset;
        *(uint*)(export + 0x14) = 2; // NumberOfFunctions
        *(uint*)(export + 0x18) = 2; // NumberOfNames
        *(uint*)(export + 0x1C) = FunctionsRva;
        *(uint*)(export + 0x20) = NamesRva;
        *(uint*)(export + 0x24) = OrdinalsRva;
        *(uint*)(module + NamesRva) = PinNameRva;
        *(uint*)(module + NamesRva + 4) = FlatNameRva;
        *(ushort*)(module + OrdinalsRva + 2) = 1;
        *(uint*)(module + FunctionsRva + 4) = FlatThunkRva;
        var pinNumber = pinVersion.StartsWith("SteamUser", StringComparison.Ordinal)
            ? pinVersion["SteamUser".Length..]
            : throw new ArgumentException("expected SteamUser pin", nameof(pinVersion));
        WriteAscii(
            (nint)module,
            PinNameRva,
            modernAccessor ? "SteamAPI_SteamUser_SteamAPI_v" + pinNumber : "SteamAPI_SteamUser_v" + pinNumber
        );
        WriteAscii((nint)module, FlatNameRva, "SteamAPI_ISteamUser_GetSteamID");
        // x64 flat thunk: mov rax,[rcx]; jmp qword ptr [rax+0x10] -> slot 2.
        byte[] thunk = flatThunk ?? [0x48, 0x8B, 0x01, 0x48, 0xFF, 0x60, 0x10];
        Marshal.Copy(thunk, 0, (nint)module + FlatThunkRva, thunk.Length);
        if (followingFlatThunk is { Length: > 0 })
        {
            *(uint*)(export + 0x14) = 3;
            *(uint*)(module + FunctionsRva + 8) = (uint)(FlatThunkRva + thunk.Length);
            Marshal.Copy(
                followingFlatThunk,
                0,
                (nint)module + FlatThunkRva + thunk.Length,
                followingFlatThunk.Length
            );
        }
        if (clientPins is { Length: > 0 })
        {
            var cursor = 0x500;
            foreach (var pin in clientPins)
            {
                WriteAscii((nint)module, cursor, pin);
                cursor += pin.Length + 1;
            }
        }
        return (nint)module;
    }

    static void TestFlatThunkStopsAtSectionEnd()
    {
        const uint ThunkRva = 0x3D0;
        var synthetic = AllocateSyntheticSteamApiModule(sectionVirtualSize: ThunkRva + 4);
        using var scope = new LiveRegistryTestScope(true, synthetic);
        var original = AllocateTestInstance(AllocateTestVtable(128));
        var wrapper = Native.Wrap(original, "SteamUser021");
        Check(wrapper != 0 && wrapper != original, "a truncated thunk still publishes the pin");
        Check(
            Native.GetLiveSlotForFamily("ISteamUser", "GetSteamID") is null,
            "a thunk ending at the section boundary is not decoded past the image"
        );
    }

    static void TestFlatThunkStopsAtNextExport()
    {
        var synthetic = AllocateSyntheticSteamApiModule(
            flatThunk: [0xC3, 0xCC, 0xCC, 0xCC, 0xCC, 0xCC, 0xCC],
            followingFlatThunk: [0x48, 0x8B, 0x01, 0x48, 0xFF, 0x60, 0x10]
        );
        using var scope = new LiveRegistryTestScope(true, synthetic);
        var original = AllocateTestInstance(AllocateTestVtable(128));
        var wrapper = Native.Wrap(original, "SteamUser021");
        Check(wrapper != 0 && wrapper != original, "a return-only export still publishes the pin");
        Check(
            Native.GetLiveSlotForFamily("ISteamUser", "GetSteamID") is null,
            "the next export RVA bounds the thunk scan"
        );
    }

    static void TestMalformedExportDirectoryDoesNotFault()
    {
        var synthetic = AllocateSyntheticSteamApiModule(sectionVirtualSize: 0x204);
        using var scope = new LiveRegistryTestScope(true, synthetic);
        var original = AllocateTestInstance(AllocateTestVtable(128));
        Check(
            Native.Wrap(original, "SteamUser021") != 0
                && Native.GetLiveSlotForFamily("ISteamUser", "GetSteamID") is null
                && Native.GetLivePinnedVersion("ISteamUser") is null,
            "an export directory truncated by its section is rejected without faulting"
        );
    }

    static nint ForwardingThunk(int slot)
    {
        var method = typeof(Native).GetMethod(
            "GetLegacyForwardingThunk",
            BindingFlags.Static | BindingFlags.NonPublic
        ) ?? throw new MissingMethodException("GetLegacyForwardingThunk");
        return (nint)method.Invoke(null, new object[] { slot, false })!;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int OriginalVoiceAppended(
        nint self,
        nint wantCompressed,
        nint destBuffer,
        nint size,
        nint written,
        nint appended
    ) => wantCompressed == 1 && size == 64 && appended == 0x6162 ? 0x1234 : 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static byte OriginalAchievementPrepended(nint self, nint extra, nint name, nint achieved)
    {
        if (achieved != 0)
        {
            *(byte*)achieved = 0x5A;
        }
        return 0x66;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static byte OriginalFriendGamePlayedChangedLayout(nint self, ulong friend, nint info)
    {
        if (info != 0)
        {
            *(ulong*)info = 0x1122334455667788UL;
        }
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static byte OriginalFriendGamePlayedMovedPointer(nint self, ulong friend, nint extra, nint info) =>
        friend == 1 ? (byte)0x77 : (byte)0;

    /// <summary>
    /// Saves and restores the live-registry / dynamic-context state plus the
    /// module-discovery seam. The epoch is bumped on entry ( as the existing
    /// NativeRegistryScope does ) so no earlier table can be reused, and the
    /// cached context is restored on dispose.
    /// </summary>
    sealed class LiveRegistryTestScope : IDisposable
    {
        readonly object? slots;
        readonly object? argumentSlots;
        readonly object? pins;
        readonly bool scanAttempted;
        readonly int scanInProgress;
        readonly long epoch;
        readonly nint clientHandle;
        readonly nint lastWrappedClient;
        readonly int lastSteamPipe;
        readonly int lastSteamUser;
        readonly bool overrideEnabled;
        readonly nint overrideModule;
        readonly nint renamedOverride;
        readonly bool liveScanFoundModule;
        readonly nint liveScanModule;
        readonly string liveScanDiscoverySource;
        readonly Action<string>? probe;

        public LiveRegistryTestScope(bool enableModuleOverride, nint overrideModule)
        {
            slots = NativePrivateField("liveSlots").GetValue(null);
            argumentSlots = NativePrivateField("liveArgumentSlots").GetValue(null);
            pins = NativePrivateField("livePins").GetValue(null);
            scanAttempted = (bool)NativePrivateField("liveScanAttempted").GetValue(null)!;
            scanInProgress = (int)NativePrivateField("liveScanInProgress").GetValue(null)!;
            epoch = (long)NativePrivateField("liveRegistryEpoch").GetValue(null)!;
            clientHandle = (nint)NativePrivateField("steamClientHandle").GetValue(null)!;
            lastWrappedClient = Native.LastWrappedClient;
            lastSteamPipe = Native.LastSteamPipe;
            lastSteamUser = Native.LastSteamUser;
            overrideEnabled = Native.LiveRegistryModuleOverrideEnabled;
            this.overrideModule = Native.LiveRegistryModuleOverride;
            renamedOverride = Native.LiveRegistryRenamedModuleOverride;
            liveScanFoundModule = (bool)NativePrivateField("liveScanFoundModule").GetValue(null)!;
            liveScanModule = (nint)NativePrivateField("liveScanModule").GetValue(null)!;
            liveScanDiscoverySource = (string)NativePrivateField("liveScanDiscoverySource").GetValue(null)!;
            probe = Native.LoaderLockProbe;

            NativePrivateField("liveSlots").SetValue(null, null);
            NativePrivateField("liveArgumentSlots").SetValue(null, null);
            NativePrivateField("livePins").SetValue(null, null);
            NativePrivateField("liveScanAttempted").SetValue(null, false);
            NativePrivateField("liveScanInProgress").SetValue(null, 0);
            NativePrivateField("liveRegistryEpoch").SetValue(null, epoch + 1);
            NativePrivateField("steamClientHandle").SetValue(null, (nint)1);
            Native.LastWrappedClient = 0;
            Native.LastSteamPipe = 0;
            Native.LastSteamUser = 0;
            Native.LiveRegistryModuleOverrideEnabled = enableModuleOverride;
            Native.LiveRegistryModuleOverride = overrideModule;
            Native.LiveRegistryRenamedModuleOverride = 0;
            NativePrivateField("liveScanFoundModule").SetValue(null, false);
            NativePrivateField("liveScanModule").SetValue(null, (nint)0);
            NativePrivateField("liveScanDiscoverySource").SetValue(null, "none");
        }

        public void Dispose()
        {
            Native.LiveRegistryModuleOverrideEnabled = overrideEnabled;
            Native.LiveRegistryModuleOverride = overrideModule;
            Native.LiveRegistryRenamedModuleOverride = renamedOverride;
            NativePrivateField("liveScanFoundModule").SetValue(null, liveScanFoundModule);
            NativePrivateField("liveScanModule").SetValue(null, liveScanModule);
            NativePrivateField("liveScanDiscoverySource").SetValue(null, liveScanDiscoverySource);
            Native.LoaderLockProbe = probe;
            NativePrivateField("liveSlots").SetValue(null, slots);
            NativePrivateField("liveArgumentSlots").SetValue(null, argumentSlots);
            NativePrivateField("livePins").SetValue(null, pins);
            NativePrivateField("liveScanAttempted").SetValue(null, scanAttempted);
            NativePrivateField("liveScanInProgress").SetValue(null, scanInProgress);
            NativePrivateField("liveRegistryEpoch").SetValue(null, epoch);
            NativePrivateField("steamClientHandle").SetValue(null, clientHandle);
            Native.LastWrappedClient = lastWrappedClient;
            Native.LastSteamPipe = lastSteamPipe;
            Native.LastSteamUser = lastSteamUser;
        }
    }

    static void TestLiveRegistryRetryReachesCachedDynamicTable()
    {
        // No steam_api is visible on the first Wrap: the dynamic table is
        // built conservatively and cached. When the module later appears
        // ( discovered by the REAL scan of a synthetic PE image ), the next
        // Wrap must rescan and rebuild the cached table instead of returning
        // the stale pass-through table forever.
        // Use an unlisted version so this test keeps exercising the dynamic
        // table path now that header-derived User021 is a static catalog table.
        var synthetic = AllocateSyntheticSteamApiModule("SteamUser099");
        using var scope = new LiveRegistryTestScope(enableModuleOverride: true, overrideModule: 0);
        var root = NativePrivateField("SynchronizationRoot").GetValue(null)!;
        var probes = new List<string>();
        Native.LoaderLockProbe = step =>
        {
            probes.Add(step);
            Check(!Monitor.IsEntered(root), $"live-registry scan '{step}' runs outside SynchronizationRoot");
        };

        var vtable = AllocateTestVtable(128);
        *(nint*)(vtable + 2 * sizeof(nint)) = (nint)
            (delegate* unmanaged[Cdecl]<nint, nint, nint>)&OriginalGetSteamId;
        var original = AllocateTestInstance(vtable);

        var firstWrapper = Native.Wrap(original, "SteamUser099");
        var firstTable = *(nint**)firstWrapper;
        Check(
            Native.GetLivePinnedVersion("ISteamUser") == null,
            "no live pin is published before the scan finds steam_api"
        );
        var secondWrapper = Native.Wrap(original, "SteamUser099");
        Check(*(nint**)secondWrapper == firstTable, "unchanged missing registry keeps the cached table");

        // First table ( no live pin, no flat pin for 021 ): conservative
        // pass-through at slot 2; the original runs but the GetSteamID
        // adapter ( which records Runtime.SteamId ) is not mounted.
        var previousSteamId = Native.Runtime!.SteamId;
        try
        {
            Native.Runtime.SteamId = 0;
            ulong steamId = 0;
            var firstGetSteamId = (delegate* unmanaged[Cdecl]<nint, nint, nint>)firstTable[2];
            Check(
                firstGetSteamId(firstWrapper, (nint)(&steamId)) != 0
                    && steamId == 0x1122334455667788
                    && Native.Runtime.SteamId == 0,
                "conservative table passes the pre-scan call through without the adapter side effect"
            );

            // The game's steam_api appears only now.
            Native.LiveRegistryModuleOverride = synthetic;
            var thirdWrapper = Native.Wrap(original, "SteamUser099");
            var thirdTable = *(nint**)thirdWrapper;
            Check(
                Native.GetLivePinnedVersion("ISteamUser") == "SteamUser099"
                    && probes.Contains("live-registry-scan"),
                "cache hit still triggers the real live-registry scan"
            );
            Check(thirdTable != firstTable, "the completed scan invalidates the cached conservative table");

            // The rebuilt table still needs a catalog anchor before it can
            // apply a newer-version handler. This fixture has no real client
            // to create that anchor, so the call must stay conservative.
            steamId = 0;
            Native.Runtime.SteamId = 0;
            var rebuiltGetSteamId = (delegate* unmanaged[Cdecl]<nint, nint, nint>)thirdTable[2];
            Check(
                rebuiltGetSteamId(thirdWrapper, (nint)(&steamId)) != 0
                    && steamId == 0x1122334455667788
                    && Native.Runtime.SteamId == 0,
                "the retried table stays conservative without a catalog anchor"
            );

            var fourthWrapper = Native.Wrap(original, "SteamUser099");
            Check(
                *(nint**)fourthWrapper == thirdTable,
                "a stable live registry keeps the rebuilt table cached"
            );
        }
        finally
        {
            Native.Runtime.SteamId = previousSteamId;
        }
    }

    static void TestModernAccessorPin()
    {
        var synthetic = AllocateSyntheticSteamApiModule("SteamUser099", modernAccessor: true);
        using var scope = new LiveRegistryTestScope(enableModuleOverride: true, overrideModule: synthetic);
        var original = AllocateTestInstance(AllocateTestVtable(128));
        _ = Native.Wrap(original, "SteamUser099");
        Check(
            Native.GetLivePinnedVersion("ISteamUser") == "SteamUser099",
            "modern _SteamAPI_ accessor pins the live family"
        );
    }

    static void TestLiveRegistryScanDoesNotNeedSynchronizationRoot()
    {
        // A DllMain-time Wrap must not deadlock with a thread that holds
        // SynchronizationRoot: the scan ( GetModuleHandleW -> loader lock )
        // runs BEFORE and independently of that lock. Hold the
        // root on another thread and prove the scan probe fires while it is
        // still held.
        var synthetic = AllocateSyntheticSteamApiModule();
        using var scope = new LiveRegistryTestScope(enableModuleOverride: true, overrideModule: synthetic);
        var root = NativePrivateField("SynchronizationRoot").GetValue(null)!;
        using var lockHeld = new ManualResetEventSlim(false);
        using var releaseLock = new ManualResetEventSlim(false);
        using var scanned = new ManualResetEventSlim(false);
        Native.LoaderLockProbe = step =>
        {
            if (step == "live-registry-scan")
            {
                scanned.Set();
            }
        };

        var locker = new Thread(() =>
        {
            Monitor.Enter(root);
            try
            {
                lockHeld.Set();
                releaseLock.Wait(5000);
            }
            finally
            {
                Monitor.Exit(root);
            }
        });
        locker.Start();
        Check(lockHeld.Wait(2000), "contending thread holds SynchronizationRoot");

        var vtable = AllocateTestVtable(128);
        var original = AllocateTestInstance(vtable);
        nint wrapped = 0;
        var wrapper = new Thread(() => wrapped = Native.Wrap(original, "SteamUser020"));
        wrapper.Start();
        try
        {
            Check(
                scanned.Wait(2000),
                "live-registry scan starts while SynchronizationRoot is held elsewhere"
            );
        }
        finally
        {
            releaseLock.Set();
        }
        Check(wrapper.Join(5000) && wrapped != 0, "Wrap completes once the contending lock is released");
        locker.Join(5000);
    }

    // ---- ABI-version-gated catalog adapters ----

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static uint OriginalTicketAt13ThreeArgs(nint self, nint ticket, int cbMaxTicket, nint pcbTicket)
    {
        if (ticket != 0 && cbMaxTicket >= 0x4c)
        {
            new Span<byte>((void*)ticket, 0x4c).Clear();
            *(uint*)ticket = 0x31415926;
        }
        if (pcbTicket != 0)
        {
            *(uint*)pcbTicket = 128;
        }
        return 13;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static uint OriginalTicketAt13FourArgs(
        nint self,
        nint ticket,
        int cbMaxTicket,
        nint pcbTicket,
        nint identity
    )
    {
        if (ticket != 0 && cbMaxTicket >= 0x4c)
        {
            new Span<byte>((void*)ticket, 0x4c).Clear();
        }
        if (pcbTicket != 0)
        {
            *(uint*)pcbTicket = 128;
        }
        return 13;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static uint OriginalTicketAt13FiveArgs(
        nint self,
        nint ticket,
        int cbMaxTicket,
        nint pcbTicket,
        nint identity,
        int extra
    )
    {
        if (extra != 0x51A7)
        {
            return 0;
        }
        if (ticket != 0 && cbMaxTicket >= 0x4c)
        {
            new Span<byte>((void*)ticket, 0x4c).Clear();
            *(uint*)ticket = 0x51515151;
        }
        if (pcbTicket != 0)
        {
            *(uint*)pcbTicket = 0x80;
        }
        return 14;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static nint OriginalGetSteamIdWithExtraArg(nint self, nint resultBuffer, int extra)
    {
        if (extra != 0x51D)
        {
            return 0;
        }
        *(ulong*)resultBuffer = 0x1122334455667788;
        return resultBuffer;
    }

    static void TestNewerVersionAdaptedSlotMap()
    {
        var previousSteamId = Native.Runtime!.SteamId;
        try
        {
            var slots = new Dictionary<string, Dictionary<string, int>>
            {
                ["ISteamUser"] = new() { ["GetSteamID"] = 7 },
            };
            var pins = new Dictionary<string, string> { ["ISteamUser"] = "SteamUser024" };
            using (new StrictAbiEnvironmentScope("0"))
            using (var scope = new NativeRegistryScope(slots, pins))
            {
                var vtable = AllocateTestVtable(128);
                *(nint*)(vtable + 7 * sizeof(nint)) = (nint)
                    (delegate* unmanaged[Cdecl]<nint, nint, nint>)&OriginalGetSteamId;
                var wrapper = Native.Wrap(AllocateTestInstance(vtable), "SteamUser024");
                var table = *(nint**)wrapper;
                Native.Runtime.SteamId = 0;
                ulong result = 0;
                var returned = ((delegate* unmanaged[Cdecl]<nint, nint, nint>)table[7])(
                    wrapper,
                    (nint)(&result)
                );
                Check(
                    returned == (nint)(&result)
                        && result == 0x1122334455667788
                        && Native.Runtime.SteamId == 0,
                    "a moved adapted method without a slot proof stays pass-through"
                );
            }

            using (new StrictAbiEnvironmentScope("0"))
            using (var scope = new NativeRegistryScope(slots, pins))
            {
                var previousAnchor = fakeAnchorInstance;
                try
                {
                    var anchorTable = AllocateTestVtable(128);
                    *(nint*)(anchorTable + 2 * sizeof(nint)) = (nint)
                        (delegate* unmanaged[Cdecl]<nint, nint, nint>)&OriginalGetSteamId;
                    fakeAnchorInstance = AllocateTestInstance(anchorTable);
                    var clientTable = AllocateTestVtable(16);
                    *(nint*)(clientTable + 12 * sizeof(nint)) = (nint)
                        (delegate* unmanaged[Cdecl]<nint, int, int, nint, nint>)&ResolveFakeCatalogAnchor;
                    var realClient = AllocateTestInstance(clientTable);
                    var clientWrapper = (nint*)NativeMemory.AllocZeroed(3, (nuint)sizeof(nint));
                    clientWrapper[1] = realClient;
                    Native.LastWrappedClient = (nint)clientWrapper;
                    Native.LastSteamPipe = 7;
                    Native.LastSteamUser = 8;

                    var vtable = AllocateTestVtable(128);
                    *(nint*)(vtable + 7 * sizeof(nint)) = (nint)
                        (delegate* unmanaged[Cdecl]<nint, nint, nint>)&OriginalGetSteamId;
                    var wrapper = Native.Wrap(AllocateTestInstance(vtable), "SteamUser024");
                    var table = *(nint**)wrapper;
                    Native.Runtime.SteamId = 0;
                    ulong result = 0;
                    var returned = ((delegate* unmanaged[Cdecl]<nint, nint, nint>)table[7])(
                        wrapper,
                        (nint)(&result)
                    );
                    Check(
                        returned == (nint)(&result)
                            && result == 0x1122334455667788
                            && Native.Runtime.SteamId == 0x1122334455667788,
                        "a proven moved adapted method remounts at the verified slot and maps its original lookup"
                    );
                }
                finally
                {
                    fakeAnchorInstance = previousAnchor;
                    Native.InvalidateCatalogAnchors();
                }
            }
        }
        finally
        {
            Native.Runtime!.SteamId = previousSteamId;
        }
    }

    static void TestNewerVersionAppendOnlyGenericForwarder()
    {
        var slots = new Dictionary<string, Dictionary<string, int>>
        {
            ["ISteamUser"] = new() { ["GetVoice"] = 10 },
        };
        var pins = new Dictionary<string, string> { ["ISteamUser"] = "SteamUser024" };
        using (new StrictAbiEnvironmentScope(null))
        using (var scope = new NativeRegistryScope(slots, pins))
        {
            var vtable = AllocateTestVtable(128);
            *(nint*)(vtable + 10 * sizeof(nint)) = (nint)
                (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, int>)&OriginalVoiceAppended;
            var wrapper = Native.Wrap(AllocateTestInstance(vtable), "SteamUser024");
            var table = *(nint**)wrapper;
            Check(
                table[10] == ForwardingThunk(10),
                "the strict default keeps a generic forwarder on pass-through above the evidence ceiling"
            );
        }

        using (new StrictAbiEnvironmentScope("0"))
        using (var scope = new NativeRegistryScope(slots, pins))
        {
            var vtable = AllocateTestVtable(128);
            *(nint*)(vtable + 10 * sizeof(nint)) = (nint)
                (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, int>)&OriginalVoiceAppended;
            var wrapper = Native.Wrap(AllocateTestInstance(vtable), "SteamUser024");
            var table = *(nint**)wrapper;
            Check(
                table[10] != ForwardingThunk(10),
                "a generic forwarder mounts its tolerant adapter for appended arguments after explicit opt-out"
            );
            var returned = (
                (delegate* unmanaged[Cdecl]<
                    nint,
                    nint,
                    nint,
                    nint,
                    nint,
                    nint,
                    nint,
                    nint,
                    nint,
                    nint,
                    nint,
                    nint,
                    nint,
                    int>)
                    table[10]
            )(wrapper, 1, 0, 64, 0, 0x6162, 0, 0, 0, 0, 0, 0, 0);
            Check(
                returned == 0x1234,
                "the generic forwarder adapter forwards catalog and appended arguments unchanged"
            );
        }
    }

    static void TestNewerVersionNonAppendChangesStayUnmounted()
    {
        using var strict = new StrictAbiEnvironmentScope("0");

        // A newer version that prepends an argument shifts every catalog
        // position. A pointer-reading local must not mount or dereference the
        // shifted argument; the pass-through original runs instead.
        var statsSlots = new Dictionary<string, Dictionary<string, int>>
        {
            ["ISteamUserStats"] = new() { ["GetAchievement"] = 5 },
        };
        var statsPins = new Dictionary<string, string> { ["ISteamUserStats"] = "SteamUserStats014" };
        using (var scope = new NativeRegistryScope(statsSlots, statsPins))
        {
            var vtable = AllocateTestVtable(128);
            *(nint*)(vtable + 5 * sizeof(nint)) = (nint)
                (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, byte>)&OriginalAchievementPrepended;
            var wrapper = Native.Wrap(AllocateTestInstance(vtable), "STEAMUSERSTATS_INTERFACE_VERSION014");
            var table = *(nint**)wrapper;
            Check(
                table[5] == ForwardingThunk(5),
                "a prepended argument does not mount the pointer-reading local"
            );
            var extra = Utf8("extra_probe");
            var name = Utf8("newer_check");
            byte achieved = 0;
            var returned = ((delegate* unmanaged[Cdecl]<nint, nint, nint, nint, byte>)table[5])(
                wrapper,
                extra,
                name,
                (nint)(&achieved)
            );
            Check(
                returned == 0x66 && achieved == 0x5A,
                "the prepended-argument call reaches the original with all raw arguments"
            );
            Check(
                Marshal.PtrToStringUTF8(name) == "newer_check",
                "the unmounted pointer-reading local never dereferences the shifted name argument"
            );
        }

        // Changed struct layout: the old adapter would rewrite the caller's
        // struct at the catalog field offset. Without a slot proof it must not
        // mount, so the original's new-layout value survives.
        var friendSlots = new Dictionary<string, Dictionary<string, int>>
        {
            ["ISteamFriends"] = new() { ["GetFriendGamePlayed"] = 7 },
        };
        var friendPins = new Dictionary<string, string> { ["ISteamFriends"] = "SteamFriends019" };
        using (var scope = new NativeRegistryScope(friendSlots, friendPins))
        {
            var vtable = AllocateTestVtable(128);
            *(nint*)(vtable + 7 * sizeof(nint)) = (nint)
                (delegate* unmanaged[Cdecl]<nint, ulong, nint, byte>)&OriginalFriendGamePlayedChangedLayout;
            var wrapper = Native.Wrap(AllocateTestInstance(vtable), "SteamFriends019");
            var table = *(nint**)wrapper;
            Check(
                table[7] == ForwardingThunk(7),
                "a changed struct layout does not mount the friend-game adapter"
            );
            ulong info = 0xAAAAAAAAAAAAAAAAUL;
            var returned = ((delegate* unmanaged[Cdecl]<nint, ulong, nint, byte>)table[7])(
                wrapper,
                1,
                (nint)(&info)
            );
            Check(
                returned == 1 && info == 0x1122334455667788UL,
                "the changed-layout struct keeps the original value without an old-layout rewrite"
            );
        }

        // Moved pointer position: an extra argument before the struct pointer
        // means the catalog handler would rewrite the wrong argument. The
        // original receives all raw arguments and the old position stays
        // untouched.
        using (var scope = new NativeRegistryScope(friendSlots, friendPins))
        {
            var vtable = AllocateTestVtable(128);
            *(nint*)(vtable + 7 * sizeof(nint)) = (nint)
                (delegate* unmanaged[Cdecl]<nint, ulong, nint, nint, byte>)
                    &OriginalFriendGamePlayedMovedPointer;
            var wrapper = Native.Wrap(AllocateTestInstance(vtable), "SteamFriends019");
            var table = *(nint**)wrapper;
            Check(
                table[7] == ForwardingThunk(7),
                "a moved pointer position does not mount the friend-game adapter"
            );
            ulong oldPosition = 0xBBBBBBBBBBBBBBBBUL;
            ulong newPosition = 0xCCCCCCCCCCCCCCCCUL;
            var returned = ((delegate* unmanaged[Cdecl]<nint, ulong, nint, nint, byte>)table[7])(
                wrapper,
                1,
                (nint)(&oldPosition),
                (nint)(&newPosition)
            );
            Check(
                returned == 0x77
                    && oldPosition == 0xBBBBBBBBBBBBBBBBUL
                    && newPosition == 0xCCCCCCCCCCCCCCCCUL,
                "the moved-pointer call reaches the original without rewriting the old position"
            );
        }
    }

    static void TestLoaderLockRenamedModuleDefers()
    {
        var synthetic = AllocateSyntheticSteamApiModule();
        using var scope = new LiveRegistryTestScope(enableModuleOverride: false, overrideModule: 0);
        Native.LiveRegistryRenamedModuleOverride = synthetic;
        var vtable = AllocateTestVtable(128);
        *(nint*)(vtable + 2 * sizeof(nint)) = (nint)
            (delegate* unmanaged[Cdecl]<nint, nint, nint>)&OriginalGetSteamId;
        var original = AllocateTestInstance(vtable);

        nint deferredWrap = -1;
        bool held = false;
        bool acquired = false;
        var caller = new Thread(() =>
        {
            var status = LdrLockLoaderLock(0, out _, out var cookie);
            acquired = status == 0;
            try
            {
                held = Native.IsLoaderLockHeldByCurrentThread();
                deferredWrap = Native.Wrap(original, "SteamUser021");
            }
            finally
            {
                if (status == 0)
                {
                    LdrUnlockLoaderLock(0, cookie);
                }
            }
        });
        caller.Start();
        Check(caller.Join(3000) && acquired && held, "the loader-lock caller really held the lock");
        Check(
            deferredWrap == 0,
            "a loader-lock scan without a standard steam_api defers instead of publishing a conservative wrapper"
        );
        Check(
            Native.GetLivePinnedVersion("ISteamUser") == null
                && NativePrivateField("liveScanAttempted").GetValue(null) is false,
            "the deferred scan leaves no conservative table latched and stays retryable"
        );

        var previousSteamId = Native.Runtime!.SteamId;
        try
        {
            Native.Runtime.SteamId = 0;
            var wrapped = Native.Wrap(original, "SteamUser021");
            Check(
                wrapped != 0 && wrapped != original,
                "a normal caller after the deferred scan enumerates and wraps the renamed module"
            );
            Check(
                Native.GetLivePinnedVersion("ISteamUser") == "SteamUser021",
                "the later enumerating scan discovers the renamed steam_api"
            );
            var table = *(nint**)wrapped;
            ulong steamId = 0;
            var returned = ((delegate* unmanaged[Cdecl]<nint, nint, nint>)table[2])(
                wrapped,
                (nint)(&steamId)
            );
            Check(
                returned != 0
                    && steamId == 0x1122334455667788
                    && Native.Runtime.SteamId == 0x1122334455667788,
                "the wrapper built after the later scan mounts the verified adapter"
            );
        }
        finally
        {
            Native.Runtime.SteamId = previousSteamId;
        }
    }

    static void TestLiveRegistryRenamedModuleFallback()
    {
        var synthetic = AllocateSyntheticSteamApiModule();
        using var scope = new LiveRegistryTestScope(enableModuleOverride: false, overrideModule: 0);
        Native.LiveRegistryRenamedModuleOverride = synthetic;
        var vtable = AllocateTestVtable(128);
        *(nint*)(vtable + 2 * sizeof(nint)) = (nint)
            (delegate* unmanaged[Cdecl]<nint, nint, nint>)&OriginalGetSteamId;
        var original = AllocateTestInstance(vtable);

        _ = Native.Wrap(original, "SteamUser021");

        Check(
            Native.GetLivePinnedVersion("ISteamUser") == "SteamUser021",
            "renamed steam_api fallback discovers the synthetic SDK image"
        );
    }

    static void TestDynamicTableKeepsSlotsBeyondOldLimit()
    {
        using var scope = new NativeRegistryScope(
            new Dictionary<string, Dictionary<string, int>>(),
            new Dictionary<string, string>()
        );
        var vtable = AllocateTestVtable(256);
        *(nint*)(vtable + 200 * sizeof(nint)) = (nint)
            (delegate* unmanaged[Cdecl]<nint, nint>)&OriginalSentinel5A5A;
        var wrapper = Native.Wrap(AllocateTestInstance(vtable), "SteamFutureInterface001");
        var table = *(nint**)wrapper;
        var result = ((delegate* unmanaged[Cdecl]<nint, nint>)table[200])(wrapper);
        Check(result == 0x5A5A, "dynamic tables still forward slots beyond the old 128-slot cap");
    }

    static void TestCompatibilityReport()
    {
        using var strict = new StrictAbiEnvironmentScope("0");
        var directory = Path.Combine(Path.GetTempPath(), "steamshim-compat-" + Guid.NewGuid().ToString("N"));
        var previous = Environment.GetEnvironmentVariable("SHIM_COMPAT_REPORT_DIR");
        Environment.SetEnvironmentVariable("SHIM_COMPAT_REPORT_DIR", directory);
        Native.ResetCompatibilityReportForTests();
        try
        {
            using (
                var scope = new NativeRegistryScope(
                    new Dictionary<string, Dictionary<string, int>>
                    {
                        ["ISteamUserStats"] = new()
                        {
                            ["GetNumAchievements"] = 13,
                            ["GetAchievement"] = 5,
                            ["SetStatFloat"] = 2,
                            ["SomeFutureMethod"] = 99,
                        },
                        ["ISteamFutureInterface"] = new() { ["MysteryMethod"] = 0 },
                    },
                    new Dictionary<string, string> { ["ISteamUserStats"] = "SteamUserStats014" }
                )
            )
            {
                var statsVtable = AllocateTestVtable(128);
                _ = Native.Wrap(AllocateTestInstance(statsVtable), "STEAMUSERSTATS_INTERFACE_VERSION014");
                var futureVtable = AllocateTestVtable(128);
                _ = Native.Wrap(AllocateTestInstance(futureVtable), "SteamFutureInterface001");
            }

            var reportPath = Path.Combine(directory, $"steamshim-compat-{Environment.ProcessId}.json");
            using var document = JsonDocument.Parse(File.ReadAllBytes(reportPath));
            var root = document.RootElement;
            Check(
                root.GetProperty("schema").GetString() == "steamshim.compatibility/1",
                "compatibility report has a versioned schema"
            );

            static JsonElement? FindInterface(JsonElement root, string version)
            {
                foreach (var item in root.GetProperty("interfaces").EnumerateArray())
                {
                    if (item.GetProperty("version").GetString() == version)
                    {
                        return item;
                    }
                }
                return null;
            }

            static JsonElement? FindSlot(JsonElement item, string method)
            {
                foreach (var slot in item.GetProperty("slots").EnumerateArray())
                {
                    if (slot.GetProperty("method").GetString() == method)
                    {
                        return slot;
                    }
                }
                return null;
            }

            var stats = FindInterface(root, "STEAMUSERSTATS_INTERFACE_VERSION014");
            Check(
                stats is { } statsEntry && statsEntry.GetProperty("newerThanCatalog").GetBoolean(),
                "compatibility report records newer interface versions"
            );
            if (stats is { } reportStats)
            {
                Check(
                    reportStats.GetProperty("abiEvidenceUpperBound").GetInt32() == 13,
                    "compatibility report exposes the evidence upper bound for the family"
                );
                var stableSlot = FindSlot(reportStats, "GetNumAchievements");
                Check(
                    stableSlot is { } mounted
                        && mounted.GetProperty("outcome").GetString() == "mounted"
                        && mounted.GetProperty("destinationSlot").GetInt32() == 13,
                    "compatibility report records mounted ABI-stable adapters"
                );
                var pointerSlot = FindSlot(reportStats, "GetAchievement");
                Check(
                    pointerSlot is { } pointerMounted
                        && pointerMounted.GetProperty("outcome").GetString() == "skipped"
                        && pointerMounted.GetProperty("reason").GetString()
                            == "runtime_proof_anchor_missing_or_mismatch",
                    "pointer-argument locals need a runtime proof on newer versions"
                );
                var floatSlot = FindSlot(reportStats, "SetStatFloat");
                Check(
                    floatSlot is { } skipped
                        && skipped.GetProperty("outcome").GetString() == "skipped"
                        && skipped.GetProperty("reason").GetString()
                            == "runtime_proof_anchor_missing_or_mismatch",
                    "compatibility report still records why a float-gated adapter was not mounted"
                );
                Check(
                    reportStats
                        .GetProperty("unrecognizedLiveMethods")
                        .EnumerateArray()
                        .Any(item => item.GetString() == "SomeFutureMethod"),
                    "compatibility report lists live methods unknown to the catalog"
                );
            }

            var unknown = FindInterface(root, "SteamFutureInterface001");
            Check(
                unknown is { } unknownEntry
                    && unknownEntry.GetProperty("mode").GetString() == "unknown-family"
                    && unknownEntry.GetProperty("adapterBlockReason").GetString() == "unknown_family",
                "compatibility report exposes unknown interface families"
            );
            if (unknown is { } reportUnknown)
            {
                Check(
                    reportUnknown
                        .GetProperty("unrecognizedLiveMethods")
                        .EnumerateArray()
                        .Any(item => item.GetString() == "MysteryMethod"),
                    "compatibility report lists live methods of an unknown family"
                );
            }
        }
        finally
        {
            Native.ResetCompatibilityReportForTests();
            Environment.SetEnvironmentVariable("SHIM_COMPAT_REPORT_DIR", previous);
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // Test cleanup is best-effort.
            }
        }
    }

    static void TestNewerVersionTolerantSteamId()
    {
        var previousSteamId = Native.Runtime!.SteamId;
        try
        {
            var slots = new Dictionary<string, Dictionary<string, int>>
            {
                ["ISteamUser"] = new() { ["GetSteamID"] = 2 },
            };
            var pins = new Dictionary<string, string> { ["ISteamUser"] = "SteamUser024" };
            using var strict = new StrictAbiEnvironmentScope("0");
            using var scope = new NativeRegistryScope(slots, pins);
            var vtable = AllocateTestVtable(128);
            *(nint*)(vtable + 2 * sizeof(nint)) = (nint)
                (delegate* unmanaged[Cdecl]<nint, nint, int, nint>)&OriginalGetSteamIdWithExtraArg;
            var wrapper = Native.Wrap(AllocateTestInstance(vtable), "SteamUser024");
            var table = *(nint**)wrapper;
            Native.Runtime.SteamId = 0;
            ulong result = 0;
            var returned = ((delegate* unmanaged[Cdecl]<nint, nint, int, nint>)table[2])(
                wrapper,
                (nint)(&result),
                0x51D
            );
            Check(
                returned == (nint)(&result) && result == 0x1122334455667788 && Native.Runtime.SteamId == 0,
                "a newer dereferencing sret method stays pass-through without a slot proof"
            );
            Check(
                Native.GetTolerantEmulatedSlot("ISteamUser023", 2) == 0
                    && Native.GetTolerantEmulatedSlot("ISteamUser023", 13) == 0,
                "dereferencing handlers no longer expose a tolerant fast-path adapter"
            );
        }
        finally
        {
            Native.Runtime!.SteamId = previousSteamId;
        }
    }

    static void TestAbiGatedAuthSessionTicketAdapter()
    {
        Check(
            Native.GetEmulatedSlotMinimumVersion("ISteamUser023", 13) == 23
                && Native.GetEmulatedSlotMinimumVersion("ISteamUser023", 4) == 0,
            "the generator marks GetAuthSessionTicket as ABI-compatible from SteamUser023 only"
        );
        // The last-resort additive table fallback must not hand the 023
        // catalog table to an older version either; an ordinary append-only
        // fallback ( Friends017 -> 018, no gated adapter ) keeps working.
        var additiveFallback = typeof(Native).GetMethod(
            "ResolveAdditiveFallbackTable",
            BindingFlags.Static | BindingFlags.NonPublic
        ) ?? throw new MissingMethodException("ResolveAdditiveFallbackTable");
        Check(
            (nint)additiveFallback.Invoke(null, new object[] { "SteamUser008" })! == 0,
            "the additive fallback refuses a catalog table whose adapter ABI is newer than the request"
        );
        Check(
            (nint)additiveFallback.Invoke(null, new object[] { "SteamFriends017" })! != 0,
            "the additive fallback still serves ABI-compatible catalog tables"
        );

        // Older pin ( SteamUser021 ) whose live registry reports
        // GetAuthSessionTicket at the CATALOG slot 13. The 4-argument 023
        // adapter must not be mounted: the 3-argument original would see a
        // stray identity argument and the adapter's ticket rewrite would run.
        var oldSlots = new Dictionary<string, Dictionary<string, int>>
        {
            ["ISteamUser"] = new() { ["GetAuthSessionTicket"] = 13 },
        };
        var oldPins = new Dictionary<string, string> { ["ISteamUser"] = "SteamUser021" };
        using (var scope = new NativeRegistryScope(oldSlots, oldPins))
        {
            var vtable = AllocateTestVtable(128);
            *(nint*)(vtable + 13 * sizeof(nint)) = (nint)
                (delegate* unmanaged[Cdecl]<nint, nint, int, nint, uint>)&OriginalTicketAt13ThreeArgs;
            var wrapper = Native.Wrap(AllocateTestInstance(vtable), "SteamUser021");
            var table = *(nint**)wrapper;
            var ticket = stackalloc byte[128];
            uint length = 0;
            var handle = ((delegate* unmanaged[Cdecl]<nint, nint, int, nint, uint>)table[13])(
                wrapper,
                (nint)ticket,
                128,
                (nint)(&length)
            );
            Check(
                handle == 13 && length == 128 && *(uint*)ticket == 0x31415926,
                "older 3-argument GetAuthSessionTicket reaches the original at slot 13"
            );
            Check(
                *(uint*)(ticket + 0x48) == 0,
                "the 4-argument 023 adapter is not mounted for the older 3-argument pin"
            );
        }

        // Exact 023 keeps the catalog adapter: the ticket AppID is rewritten.
        var newSlots = new Dictionary<string, Dictionary<string, int>>
        {
            ["ISteamUser"] = new() { ["GetAuthSessionTicket"] = 13 },
        };
        var newPins = new Dictionary<string, string> { ["ISteamUser"] = "SteamUser023" };
        using (var scope = new NativeRegistryScope(newSlots, newPins))
        {
            var vtable = AllocateTestVtable(128);
            *(nint*)(vtable + 13 * sizeof(nint)) = (nint)
                (delegate* unmanaged[Cdecl]<nint, nint, int, nint, nint, uint>)&OriginalTicketAt13FourArgs;
            var wrapper = Native.Wrap(AllocateTestInstance(vtable), "SteamUser023");
            var table = *(nint**)wrapper;
            var ticket = stackalloc byte[128];
            uint length = 0;
            var handle = ((delegate* unmanaged[Cdecl]<nint, nint, int, nint, nint, uint>)table[13])(
                wrapper,
                (nint)ticket,
                128,
                (nint)(&length),
                0
            );
            Check(
                handle == 13
                    && length == 128
                    && *(uint*)(ticket + 0x48) == Native.Runtime!.Configuration.RealAppId,
                "exact SteamUser023 still mounts the 4-argument ticket adapter"
            );
        }

        // A newer pinned version ( dynamic table, no static catalog entry )
        // whose live registry reports the catalog slot 13 is allowed: the ABI
        // gate is a minimum version, not an exact-version check.
        using var strict = new StrictAbiEnvironmentScope("0");
        var newerSlots = new Dictionary<string, Dictionary<string, int>>
        {
            ["ISteamUser"] = new() { ["GetAuthSessionTicket"] = 13 },
        };
        var newerPins = new Dictionary<string, string> { ["ISteamUser"] = "SteamUser024" };
        using (var scope = new NativeRegistryScope(newerSlots, newerPins))
        {
            var vtable = AllocateTestVtable(128);
            *(nint*)(vtable + 13 * sizeof(nint)) = (nint)
                (delegate* unmanaged[Cdecl]<nint, nint, int, nint, nint, uint>)&OriginalTicketAt13FourArgs;
            var wrapper = Native.Wrap(AllocateTestInstance(vtable), "SteamUser024");
            var table = *(nint**)wrapper;
            var ticket = stackalloc byte[128];
            uint length = 0;
            var handle = ((delegate* unmanaged[Cdecl]<nint, nint, int, nint, nint, uint>)table[13])(
                wrapper,
                (nint)ticket,
                128,
                (nint)(&length),
                0
            );
            Check(
                handle == 13 && length == 128 && *(uint*)ticket == 0 && *(uint*)(ticket + 0x48) == 0,
                "a newer pinned version keeps the argument-reading ticket handler pass-through"
            );
        }

        // A newer version may append arguments to an adapted method. The
        // argument-reading handler has no tolerant fast path, so the
        // pass-through original receives the appended tail argument unchanged.
        using (var scope = new NativeRegistryScope(newerSlots, newerPins))
        {
            var vtable = AllocateTestVtable(128);
            *(nint*)(vtable + 13 * sizeof(nint)) = (nint)
                (delegate* unmanaged[Cdecl]<nint, nint, int, nint, nint, int, uint>)
                    &OriginalTicketAt13FiveArgs;
            var wrapper = Native.Wrap(AllocateTestInstance(vtable), "SteamUser024");
            var table = *(nint**)wrapper;
            var ticket = stackalloc byte[128];
            uint length = 0;
            var handle = ((delegate* unmanaged[Cdecl]<nint, nint, int, nint, nint, int, uint>)table[13])(
                wrapper,
                (nint)ticket,
                128,
                (nint)(&length),
                0,
                0x51A7
            );
            Check(
                handle == 14
                    && length == 0x80
                    && *(uint*)ticket == 0x51515151
                    && *(uint*)(ticket + 0x48) == 0,
                "a newer version forwards appended arguments through the pass-through original"
            );
        }
    }

    // ---- sibling achievement APIs must not share a scratch buffer ----

    static void TestAchievementStringsSurviveSiblingApi()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "steamshim-native-runtime-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(directory);
        var previousRuntime = Native.Runtime;
        try
        {
            File.WriteAllText(
                Path.Combine(directory, "schema.json"),
                """
                {"game":{"availableGameStats":{"achievements":[
                    {"name":"ACH_ONE","displayName":"Achievement One","description":"First","hidden":0}
                ]}}}
                """
            );
            File.WriteAllText(
                Path.Combine(directory, "inventory.json"),
                """{"item_definition_ids":[],"items_count":0}"""
            );
            var ini = Path.Combine(directory, "SteamShim.ini");
            File.WriteAllText(
                ini,
                $"[Main]\nRealAppId=70\nFakeAppId=480\n[Storage]\nSchemaCache=schema.json\nDataDirectory={Path.Combine(directory, "data")}\n"
            );
            var runtime = new FixRuntime(FixConfiguration.Load(ini), Path.Combine(directory, "data"));
            Native.Runtime = runtime;

            var original = AllocateTestInstance(AllocateTestVtable(128));
            var stats = Native.Wrap(original, "STEAMUSERSTATS_INTERFACE_VERSION013");
            var table = *(nint**)stats;
            Check(
                runtime.Schema.Achievements.Count == 1 && runtime.Schema.Achievements[0].Name == "ACH_ONE",
                "the scratch-channel test schema provides one achievement"
            );

            var getName = (delegate* unmanaged[Cdecl]<nint, uint, nint>)table[14];
            var getDisplay = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint>)table[11];
            var achievementKey = Utf8("ACH_ONE");
            var nameKey = Utf8("name");

            var namePointer = getName(stats, 0);
            var displayPointer = getDisplay(stats, achievementKey, nameKey);
            Check(
                Marshal.PtrToStringUTF8(namePointer) == "ACH_ONE"
                    && Marshal.PtrToStringUTF8(displayPointer) == "Achievement One",
                "achievement name and display attribute return their own strings"
            );

            // Alternate the two APIs repeatedly: both previously returned
            // pointers must keep their content.
            namePointer = getName(stats, 0);
            Check(
                Marshal.PtrToStringUTF8(namePointer) == "ACH_ONE"
                    && Marshal.PtrToStringUTF8(displayPointer) == "Achievement One",
                "the display attribute pointer survives a GetAchievementName call"
            );
            displayPointer = getDisplay(stats, achievementKey, nameKey);
            Check(
                Marshal.PtrToStringUTF8(namePointer) == "ACH_ONE"
                    && Marshal.PtrToStringUTF8(displayPointer) == "Achievement One",
                "the achievement name pointer survives a GetAchievementDisplayAttribute call"
            );
            Check(
                namePointer != displayPointer,
                "achievement name and display attribute use distinct scratch buffers"
            );
        }
        finally
        {
            Native.Runtime = previousRuntime;
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // ---- no loader-lock operation under SynchronizationRoot ----

    static void TestAttachLoaderOperationsOutsideSynchronizationRoot()
    {
        var root = NativePrivateField("SynchronizationRoot").GetValue(null)!;
        var attachedField = NativePrivateField("attached");
        var handleField = NativePrivateField("moduleHandle");
        var pathField = NativePrivateField("moduleFilePath");
        var overlayStartedField = NativePrivateField("overlayHostStarted");
        var previousAttached = (bool)attachedField.GetValue(null)!;
        var previousHandle = (nint)handleField.GetValue(null)!;
        var previousPath = (string)pathField.GetValue(null)!;
        var previousOverlayStarted = (bool)overlayStartedField.GetValue(null)!;
        var previousRuntime = Native.Runtime;
        var previousOverride = Native.AttachLoaderStepOverride;
        var previousProbe = Native.LoaderLockProbe;
        var attach = (delegate* unmanaged[Cdecl]<nint, byte>)&Native.Attach;
        try
        {
            // EnsureModule becomes a no-op: the module data is already set.
            handleField.SetValue(null, (nint)1);
            pathField.SetValue(null, "C:\\steamshim-attach-test\\SteamShim.dll");
            overlayStartedField.SetValue(null, true);
            var steps = new List<string>();
            Native.AttachLoaderStepOverride = step =>
            {
                steps.Add(step);
                Check(!Monitor.IsEntered(root), $"attach step '{step}' runs without SynchronizationRoot");
            };

            // First attach ( no runtime yet ): initialize, registry hooks,
            // overlay start and cloak are all invoked outside the lock.
            Native.Runtime = null!;
            attachedField.SetValue(null, false);
            steps.Clear();
            Check(attach(0) == 1, "the overridden attach completes");
            Check(
                steps.SequenceEqual(["initialize", "pin", "registry-hooks", "overlay", "cloak"]),
                "the attach performs initialize/pin/registry-hooks/overlay/cloak in order"
            );

            // Attach after an explicit Initialize: only the registry hooks
            // and the cloak run.
            Native.Runtime = previousRuntime;
            attachedField.SetValue(null, false);
            steps.Clear();
            Check(attach(0) == 1, "attach after Initialize completes");
            Check(
                steps.SequenceEqual(["pin", "registry-hooks", "cloak"]),
                "a pre-initialized runtime attaches with pin, registry hooks and cloak only"
            );

            // A caller that may hold the loader lock ( EnsureAttached ) must
            // not block on an attach in progress on another thread.
            Native.Runtime = null!;
            attachedField.SetValue(null, false);
            using var entered = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            Native.AttachLoaderStepOverride = step =>
            {
                Check(
                    !Monitor.IsEntered(root),
                    $"concurrent attach step '{step}' outside SynchronizationRoot"
                );
                if (step == "initialize")
                {
                    entered.Set();
                    release.Wait(5000);
                }
            };
            byte attachResult = 0;
            var attaching = new Thread(() => attachResult = attach(0));
            attaching.Start();
            try
            {
                Check(entered.Wait(2000), "the blocking attach reached its initialize step");
                var ensureAttached = typeof(Native).GetMethod(
                    "EnsureAttached",
                    BindingFlags.Static | BindingFlags.NonPublic
                ) ?? throw new MissingMethodException("EnsureAttached");
                Exception? ensureError = null;
                var loaderLockCaller = new Thread(() =>
                {
                    try
                    {
                        ensureAttached.Invoke(null, null);
                    }
                    catch (Exception error)
                    {
                        ensureError = error;
                    }
                });
                loaderLockCaller.Start();
                var completed = loaderLockCaller.Join(2000);
                Check(
                    completed && ensureError is null,
                    "a loader-lock-prone caller does not wait for the attach in progress"
                );
                Check(
                    attachedField.GetValue(null) is false,
                    "the attach is still in progress when it returns"
                );
            }
            finally
            {
                release.Set();
            }
            Check(attaching.Join(5000) && attachResult == 1, "the blocked attach completes after release");
            Check((bool)attachedField.GetValue(null)!, "the attach commits attached after its loader steps");
        }
        finally
        {
            Native.AttachLoaderStepOverride = previousOverride;
            Native.LoaderLockProbe = previousProbe;
            overlayStartedField.SetValue(null, previousOverlayStarted);
            pathField.SetValue(null, previousPath);
            handleField.SetValue(null, previousHandle);
            attachedField.SetValue(null, previousAttached);
            Native.Runtime = previousRuntime;
        }
    }
}
