using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SteamShim;

unsafe partial class Program
{
    [StructLayout(LayoutKind.Sequential)]
    struct TestMemoryBasicInformation
    {
        public nint BaseAddress;
        public nint AllocationBase;
        public uint AllocationProtect;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct TestModuleRange
    {
        public nint Start;
        public nint End;
        public uint Protection;
        public uint Reserved;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern nint VirtualAlloc(nint address, nuint size, uint allocationType, uint protection);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool VirtualFree(nint address, nuint size, uint freeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool VirtualProtect(nint address, nuint size, uint newProtect, out uint oldProtect);

    [DllImport("kernel32.dll")]
    static extern bool VirtualQuery(nint address, out TestMemoryBasicInformation information, nuint length);

    static FieldInfo NativePrivateField(string name) =>
        typeof(Native).GetField(name, BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(nameof(Native), name);

    /// <summary>
    /// Installs a synthetic live registry ( and client handle ) for one test
    /// and restores the real state afterwards. Bumping the registry epoch also
    /// guarantees the dynamic-table cache cannot leak into the next test.
    /// </summary>
    sealed class NativeRegistryScope : IDisposable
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

        public NativeRegistryScope(
            Dictionary<string, Dictionary<string, int>>? liveSlots,
            Dictionary<string, string>? livePins,
            Dictionary<string, Dictionary<string, int>>? liveArgumentSlots = null
        )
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

            NativePrivateField("liveSlots").SetValue(null, liveSlots);
            NativePrivateField("liveArgumentSlots").SetValue(null, liveArgumentSlots);
            NativePrivateField("livePins").SetValue(null, livePins);
            NativePrivateField("liveScanAttempted").SetValue(null, true);
            NativePrivateField("liveScanInProgress").SetValue(null, 0);
            NativePrivateField("liveRegistryEpoch").SetValue(null, epoch + 1);
            NativePrivateField("steamClientHandle").SetValue(null, (nint)1);
            Native.LastWrappedClient = 0;
            Native.LastSteamPipe = 0;
            Native.LastSteamUser = 0;
        }

        public void Dispose()
        {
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

    static nint AllocateTestVtable(int slots)
    {
        var table = (nint*)NativeMemory.AllocZeroed((nuint)slots, (nuint)sizeof(nint));
        return (nint)table;
    }

    static nint AllocateTestInstance(nint vtable)
    {
        var instance = (nint*)NativeMemory.Alloc((nuint)sizeof(nint));
        *instance = vtable;
        return (nint)instance;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static nint OriginalSentinel5A5A(nint self) => 0x5A5A;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static nint OriginalSentinel7777(nint self) => 0x7777;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static uint OriginalTicketAt11(nint self, nint ticket, int cbMaxTicket, nint pcbTicket, nint identity) =>
        11;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static uint OriginalTicketAt13(nint self, nint ticket, int cbMaxTicket, nint pcbTicket, nint identity) =>
        13;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static nint OriginalGetSteamId(nint self, nint result)
    {
        *(ulong*)result = 0x1122334455667788;
        return result;
    }

    static nint fakeAnchorInstance;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static nint ResolveFakeCatalogAnchor(nint self, int user, int pipe, nint version) => fakeAnchorInstance;

    static void TestNativeInterfaceRegressions()
    {
        TestFlatRegistryPinSeparation();
        TestUserStats012HasNoCrossPinCollision();
        TestNoCrossVersionLiveReuse();
        TestAuthSessionTicketIsPositionLocked();
        TestOlderPinnedNonUgcAnchor();
        TestScratchChannelsAndSaturation();
        TestScratchThreadExitCleanup();
        TestDynamicTableCacheInvalidation();
        TestCloakElection();
        TestProtectWriteExecutablePages();
        TestCoopInterfacePassThrough();
    }

    static void TestFlatRegistryPinSeparation()
    {
        Check(
            Native.GetFlatPinnedVersion("ISteamUserStats", 12) == "SteamUserStats012",
            "flat registry resolves the exact requested pin 012"
        );
        Check(
            Native.GetFlatPinnedVersion("ISteamUserStats", 13) == "SteamUserStats013",
            "flat registry resolves the exact requested pin 013"
        );
        Check(
            Native.GetFlatPinnedVersion("ISteamUserStats") == null,
            "multi-pin families cannot be resolved without a requested version"
        );
        Check(
            Native.GetFlatSlot("SteamUserStats012", "GetAchievementName") == 15
                && Native.GetFlatSlot("SteamUserStats012", "RequestUserStats") == 16,
            "pin 012 keeps GetAchievementName at slot 15 and RequestUserStats at 16"
        );
        Check(
            Native.GetFlatSlot("SteamUserStats013", "GetAchievementName") == 14
                && Native.GetFlatSlot("SteamUserStats013", "RequestUserStats") == 15,
            "pin 013 keeps GetAchievementName at 14 and RequestUserStats at 15"
        );
        Check(
            Native.GetFlatSlot("SteamUserStats012", "GetStatFloat") == 1
                && Native.GetFlatSlot("SteamUserStats012", "GetStatInt32") == 2
                && Native.GetFlatSlot("SteamUserStats013", "GetStatFloat") == 0,
            "overload flat keys resolve to the exact pin's slots"
        );
        Check(
            Native.GetEmulatedSlotName("ISteamUserStats013", 0) == "GetStatFloat"
                && Native.GetEmulatedSlotName("ISteamUserStats013", 1) == "GetStatInt32"
                && Native.GetEmulatedSlotName("ISteamUserStats013", 2) == "SetStatFloat"
                && Native.GetEmulatedSlotName("ISteamUserStats013", 16) == "GetUserStatFloat",
            "emulated slot names match the overload-aware flat registry keys"
        );
    }

    static void TestUserStats012HasNoCrossPinCollision()
    {
        // The game requests 012 while its live steam_api pins the newer 013
        // ( the colliding pin case ). The exact flat pin 012 must win.
        var slots = new Dictionary<string, Dictionary<string, int>>
        {
            ["ISteamUserStats"] = new() { ["GetAchievementName"] = 14, ["RequestUserStats"] = 15 },
        };
        var pins = new Dictionary<string, string> { ["ISteamUserStats"] = "SteamUserStats013" };
        using var scope = new NativeRegistryScope(slots, pins);
        var vtable = AllocateTestVtable(128);
        *(nint*)(vtable + 15 * sizeof(nint)) = (nint)
            (delegate* unmanaged[Cdecl]<nint, nint>)&OriginalSentinel5A5A;
        var wrapper = Native.Wrap(AllocateTestInstance(vtable), "STEAMUSERSTATS_INTERFACE_VERSION012");
        Check(wrapper != 0, "pin 012 dynamic table is built");
        var table = *(nint**)wrapper;
        var getNameByIndex = (delegate* unmanaged[Cdecl]<nint, uint, nint>)table[15];
        var namePointer = getNameByIndex(wrapper, 0);
        Check(
            namePointer != 0x5A5A,
            "pin 012 slot 15 is GetAchievementName, not the 013 RequestUserStats adapter"
        );
        Check(
            Marshal.PtrToStringUTF8(namePointer) == "",
            "pin 012 slot 15 returns a readable string pointer"
        );
        var setName = Utf8("pin012_float");
        float floatValue = 0f;
        Check(
            ((delegate* unmanaged[Cdecl]<nint, nint, float, byte>)table[3])(wrapper, setName, 4.5f) == 1
                && ((delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)table[1])(
                    wrapper,
                    setName,
                    (nint)(&floatValue)
                ) == 1
                && floatValue == 4.5f,
            "pin 012 overloaded stats adapters mount at the registry-verified slots"
        );
    }

    static void TestNoCrossVersionLiveReuse()
    {
        // Live steam_api pins UserStats013 while the game requests 008. No
        // header ever defined 008, so this still exercises the dynamic path.
        var slots = new Dictionary<string, Dictionary<string, int>>
        {
            ["ISteamUserStats"] = new() { ["GetAchievementName"] = 14, ["RequestUserStats"] = 15 },
        };
        var pins = new Dictionary<string, string> { ["ISteamUserStats"] = "SteamUserStats013" };
        using (var scope = new NativeRegistryScope(slots, pins))
        {
            var vtable = AllocateTestVtable(128);
            *(nint*)(vtable + 14 * sizeof(nint)) = (nint)
                (delegate* unmanaged[Cdecl]<nint, nint>)&OriginalSentinel7777;
            var wrapper = Native.Wrap(AllocateTestInstance(vtable), "STEAMUSERSTATS_INTERFACE_VERSION008");
            var table = *(nint**)wrapper;
            var getNameByIndex = (delegate* unmanaged[Cdecl]<nint, uint, nint>)table[14];
            Check(
                getNameByIndex(wrapper, 0) == 0x7777,
                "older UserStats request never borrows another live pin's slots"
            );
        }

        // Reverse direction: live steam_api pins UserStats013 while the game
        // requests the newer 014. No flat pin exists for 014, so nothing may
        // be borrowed from the live 013 layout ( old code mounted it at 14 ).
        var reverseSlots = new Dictionary<string, Dictionary<string, int>>
        {
            ["ISteamUserStats"] = new() { ["GetAchievementName"] = 14 },
        };
        var reversePins = new Dictionary<string, string> { ["ISteamUserStats"] = "SteamUserStats013" };
        using (var scope = new NativeRegistryScope(reverseSlots, reversePins))
        {
            var vtable = AllocateTestVtable(128);
            *(nint*)(vtable + 14 * sizeof(nint)) = (nint)
                (delegate* unmanaged[Cdecl]<nint, nint>)&OriginalSentinel7777;
            var wrapper = Native.Wrap(AllocateTestInstance(vtable), "STEAMUSERSTATS_INTERFACE_VERSION014");
            var table = *(nint**)wrapper;
            var getNameByIndex = (delegate* unmanaged[Cdecl]<nint, uint, nint>)table[14];
            var namePointer = getNameByIndex(wrapper, 0);
            Check(namePointer == 0x7777, "newer UserStats request never borrows an older live pin's layout");
        }

        // Live registry pins UserStats013 but exposes no flat slots. The old
        // code fell back to the checked-in 013 table for an unlisted 008 request.
        var emptySlots = new Dictionary<string, Dictionary<string, int>> { ["ISteamUserStats"] = new() };
        using (var scope = new NativeRegistryScope(emptySlots, pins))
        {
            var vtable = AllocateTestVtable(128);
            *(nint*)(vtable + 14 * sizeof(nint)) = (nint)
                (delegate* unmanaged[Cdecl]<nint, nint>)&OriginalSentinel7777;
            var wrapper = Native.Wrap(AllocateTestInstance(vtable), "STEAMUSERSTATS_INTERFACE_VERSION008");
            var table = *(nint**)wrapper;
            var getNameByIndex = (delegate* unmanaged[Cdecl]<nint, uint, nint>)table[14];
            Check(
                getNameByIndex(wrapper, 0) == 0x7777,
                "live-registry slot gaps never fall back to another pin's checked-in table"
            );
        }
    }

    static void TestAuthSessionTicketIsPositionLocked()
    {
        var slots = new Dictionary<string, Dictionary<string, int>>
        {
            ["ISteamUser"] = new() { ["GetAuthSessionTicket"] = 11 },
        };
        var pins = new Dictionary<string, string> { ["ISteamUser"] = "SteamUser021" };
        using var scope = new NativeRegistryScope(slots, pins);
        var vtable = AllocateTestVtable(128);
        *(nint*)(vtable + 11 * sizeof(nint)) = (nint)
            (delegate* unmanaged[Cdecl]<nint, nint, int, nint, nint, uint>)&OriginalTicketAt11;
        *(nint*)(vtable + 13 * sizeof(nint)) = (nint)
            (delegate* unmanaged[Cdecl]<nint, nint, int, nint, nint, uint>)&OriginalTicketAt13;
        var wrapper = Native.Wrap(AllocateTestInstance(vtable), "SteamUser021");
        var table = *(nint**)wrapper;
        var ticket = ((delegate* unmanaged[Cdecl]<nint, nint, int, nint, nint, uint>)table[11])(
            wrapper,
            0,
            0,
            0,
            0
        );
        Check(ticket == 11, "GetAuthSessionTicket at a shifted slot falls through to the original slot 11");
        Check(
            Native.GetEmulatedSlotClass("ISteamUser023", 13) == "adapted_forward"
                && Native.GetEmulatedSlotName("ISteamUser023", 13) == "GetAuthSessionTicket",
            "GetAuthSessionTicket is generated as a position-locked adapted forward"
        );
    }

    static void TestOlderPinnedNonUgcAnchor()
    {
        var slots = new Dictionary<string, Dictionary<string, int>> { ["ISteamUser"] = new() };
        var pins = new Dictionary<string, string> { ["ISteamUser"] = "SteamUser021" };
        using var scope = new NativeRegistryScope(slots, pins);

        // Put a three-slot vtable at the end of a committed page and leave the
        // following page decommitted: slots >= 3 would fault if read raw.
        var reservation = VirtualAlloc(0, 8192, 0x3000, 0x04);
        Check(reservation != 0, "short-vtable test reservation");
        try
        {
            VirtualFree(reservation + 4096, 4096, 0x4000);
            var vtable = reservation + 4096 - 3 * sizeof(nint);
            *(nint*)(vtable + 2 * sizeof(nint)) = (nint)
                (delegate* unmanaged[Cdecl]<nint, nint, nint>)&OriginalGetSteamId;

            var anchorTable = AllocateTestVtable(128);
            *(nint*)(anchorTable + 2 * sizeof(nint)) = (nint)
                (delegate* unmanaged[Cdecl]<nint, nint, nint>)&OriginalGetSteamId;
            // Nonzero anchor slot 3 makes the requested-vtable readability
            // guard actually run for a slot beyond the short old vtable.
            *(nint*)(anchorTable + 3 * sizeof(nint)) = (nint)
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

            Check(
                Native.TryReadVtableSlot(vtable, 2, out var readable)
                    && readable != 0
                    && !Native.TryReadVtableSlot(vtable, 3, out _),
                "vtable slot reads are bounded by readable pages"
            );

            var previousSteamId = Native.Runtime!.SteamId;
            try
            {
                Native.Runtime.SteamId = 0;
                var wrapper = Native.Wrap(AllocateTestInstance(vtable), "SteamUser021");
                var table = *(nint**)wrapper;
                ulong steamId = 0;
                var getSteamId = (delegate* unmanaged[Cdecl]<nint, nint, nint>)table[2];
                Check(
                    getSteamId(wrapper, (nint)(&steamId)) != 0
                        && steamId == 0x1122334455667788
                        && Native.Runtime.SteamId == 0x1122334455667788,
                    "older pinned non-UGC version mounts the pointer-anchored GetSteamID adapter"
                );
            }
            finally
            {
                Native.Runtime.SteamId = previousSteamId;
            }
        }
        finally
        {
            VirtualFree(reservation, 0, 0x8000);
        }
    }

    static void TestScratchChannelsAndSaturation()
    {
        var file = Native.GetScratchUtf8Pointer("file-one", Native.ScratchChannel.FileName);
        var leader = Native.GetScratchUtf8Pointer("leader-one", Native.ScratchChannel.LeaderboardName);
        var persona = Native.GetScratchUtf8Pointer("persona-one", Native.ScratchChannel.PersonaName);
        var stats = Native.GetScratchUtf8Pointer("stats-one", Native.ScratchChannel.StatsSchema);
        var error = Native.GetScratchUtf8Pointer("error-one", Native.ScratchChannel.LastError);
        var generic = Native.GetScratchUtf8Pointer("generic-one");
        Check(
            file != leader && leader != persona && persona != stats && stats != error && error != generic,
            "each scratch purpose has its own buffer"
        );
        var secondFile = Native.GetScratchUtf8Pointer("file-two", Native.ScratchChannel.FileName);
        Check(
            Marshal.PtrToStringUTF8(secondFile) == "file-two"
                && Marshal.PtrToStringUTF8(leader) == "leader-one"
                && Marshal.PtrToStringUTF8(persona) == "persona-one"
                && Marshal.PtrToStringUTF8(stats) == "stats-one"
                && Marshal.PtrToStringUTF8(error) == "error-one"
                && Marshal.PtrToStringUTF8(generic) == "generic-one",
            "a file-name call does not overwrite the other API channels"
        );

        var filler = 0;
        while (Native.InternedStringCount < Native.MaximumInternedStrings)
        {
            Native.GetUtf8Pointer("saturate-" + filler++);
        }
        Check(
            Native.InternedStringCount == Native.MaximumInternedStrings,
            "intern table is saturated for the overflow checks"
        );
        var first = Native.GetUtf8Pointer("overflow-alpha");
        var second = Native.GetUtf8Pointer("overflow-beta");
        Check(first != 0 && second != 0 && first != second, "two fresh values after saturation never alias");
        Check(
            Marshal.PtrToStringUTF8(first) == "overflow-alpha"
                && Marshal.PtrToStringUTF8(second) == "overflow-beta",
            "saturated static overflow values keep their content"
        );
        Check(
            Native.GetUtf8Pointer("overflow-alpha") == first,
            "a repeated saturated static value returns the same pointer"
        );
        _ = Native.GetScratchUtf8Pointer("scratch-after-overflow");
        Check(
            Marshal.PtrToStringUTF8(first) == "overflow-alpha"
                && Marshal.PtrToStringUTF8(second) == "overflow-beta",
            "saturated static pointers survive later scratch calls"
        );
    }

    static void TestScratchThreadExitCleanup()
    {
        var baseline = Native.LiveScratchAllocationCount;
        var peak = 0;
        Thread? worker = new Thread(() =>
        {
            Native.GetScratchUtf8Pointer("thread-file", Native.ScratchChannel.FileName);
            Native.GetScratchUtf8Pointer("thread-leader", Native.ScratchChannel.LeaderboardName);
            peak = Native.LiveScratchAllocationCount;
        });
        worker.Start();
        worker.Join();
        worker = null;
        Check(peak > baseline, "worker thread allocated scratch buffers");
        var drained = false;
        for (var attempt = 0; attempt < 200 && !drained; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Thread.Sleep(10);
            drained = Native.LiveScratchAllocationCount <= baseline;
        }
        Check(drained, "scratch buffers are freed when the creator thread exits");
    }

    static void TestDynamicTableCacheInvalidation()
    {
        using var scope = new NativeRegistryScope(null, null);
        var vtable = AllocateTestVtable(128);
        var original = AllocateTestInstance(vtable);
        // 008 has no SDK header version, so it always takes the dynamic-table path.
        var version = "STEAMUSERSTATS_INTERFACE_VERSION008";
        var first = *(nint**)Native.Wrap(original, version);
        var second = *(nint**)Native.Wrap(original, version);
        Check(first == second, "unchanged registry and client reuse the dynamic table");

        var epochField = NativePrivateField("liveRegistryEpoch");
        var epoch = (long)epochField.GetValue(null)!;
        epochField.SetValue(null, epoch + 1);
        var third = *(nint**)Native.Wrap(original, version);
        Check(third != first, "a completed live-registry scan rebuilds the dynamic table");

        var otherVtable = AllocateTestVtable(128);
        var fourth = *(nint**)Native.Wrap(AllocateTestInstance(otherVtable), version);
        Check(fourth != third, "a different original vtable gets its own dynamic table");

        Native.LastSteamPipe = 3;
        Native.LastSteamUser = 4;
        var fifth = *(nint**)Native.Wrap(original, version);
        Check(fifth != third, "a changed client/session context rebuilds the dynamic table");
    }

    static void TestCloakElection()
    {
        var stateField = NativePrivateField("cloakState");
        var saved = (int)stateField.GetValue(null)!;
        stateField.SetValue(null, 0);
        try
        {
            Check(Native.TryBeginCloak(), "first cloak claim succeeds");
            Check(!Native.TryBeginCloak(), "second cloak claim is rejected");
            Native.CompleteCloak();
            Check(!Native.TryBeginCloak(), "a completed cloak is never reclaimed");
            Native.AbandonCloak();

            var successes = 0;
            using var gate = new ManualResetEventSlim(false);
            var threads = Enumerable
                .Range(0, 8)
                .Select(_ => new Thread(() =>
                {
                    gate.Wait();
                    if (Native.TryBeginCloak())
                    {
                        Interlocked.Increment(ref successes);
                    }
                }))
                .ToArray();
            foreach (var thread in threads)
            {
                thread.Start();
            }
            gate.Set();
            foreach (var thread in threads)
            {
                thread.Join();
            }
            Check(successes == 1, "exactly one concurrent thread wins the cloak election");
            Native.AbandonCloak();
        }
        finally
        {
            stateField.SetValue(null, saved);
        }
    }

    static void TestProtectWriteExecutablePages()
    {
        // Initialize while RWX, then narrow to PAGE_EXECUTE_READ: that is the
        // original protection ProtectWrite must restore.
        var executable = VirtualAlloc(0, 4096, 0x3000, 0x40); // PAGE_EXECUTE_READWRITE
        Check(executable != 0, "executable page allocation");
        try
        {
            var range = new TestModuleRange { Start = executable, End = executable + 4096 };
            *(byte*)executable = 0x90;
            Check(
                VirtualProtect(executable, 4096, 0x20, out _),
                "executable page narrowed to PAGE_EXECUTE_READ"
            );
            uint during = 0;
            var wrote = Native.ProtectWrite((nint)(&range), executable, 1, () =>
            {
                VirtualQuery(executable, out var information, (nuint)sizeof(TestMemoryBasicInformation));
                during = information.Protect;
                *(byte*)executable = 0xCC;
            });
            Check(
                wrote && (during & 0xFF) == 0x40,
                "executable pages are writable as PAGE_EXECUTE_READWRITE during ProtectWrite"
            );
            VirtualQuery(executable, out var restored, (nuint)sizeof(TestMemoryBasicInformation));
            Check(
                (restored.Protect & 0xFF) == 0x20 && *(byte*)executable == 0xCC,
                "executable page protection is restored per page after ProtectWrite"
            );
        }
        finally
        {
            VirtualFree(executable, 0, 0x8000);
        }

        var data = VirtualAlloc(0, 4096, 0x3000, 0x02); // PAGE_READONLY
        Check(data != 0, "data page allocation");
        try
        {
            var range = new TestModuleRange { Start = data, End = data + 4096 };
            uint during = 0;
            var wrote = Native.ProtectWrite((nint)(&range), data, 1, () =>
            {
                VirtualQuery(data, out var information, (nuint)sizeof(TestMemoryBasicInformation));
                during = information.Protect;
                *(byte*)data = 0x5A;
            });
            Check(
                wrote && (during & 0xFF) == 0x04 && *(byte*)data == 0x5A,
                "non-executable pages stay PAGE_READWRITE during ProtectWrite"
            );
        }
        finally
        {
            VirtualFree(data, 0, 0x8000);
        }
    }
}
