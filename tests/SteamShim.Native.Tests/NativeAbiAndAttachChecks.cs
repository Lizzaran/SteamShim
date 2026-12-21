using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SteamShim;

unsafe partial class Program
{
    static void TestNativeAbiAndAttachChecks()
    {
        TestAbiGateMatrix();
        TestGetQuotaGateOldPins();
        TestUserStatsAndFriendsGates();
        TestNewerVersionAnchorProof();
        TestInitializePreservesPublishedClientHandle();
        TestInitializeRaceWithLoadSteamClient();
        TestLoaderLockAttachDeferral();
        TestLiveRegistryScanWaitAndLoaderLock();
    }

    [DllImport("ntdll.dll")]
    static extern int LdrLockLoaderLock(uint flags, out uint state, out nint cookie);

    [DllImport("ntdll.dll")]
    static extern int LdrUnlockLoaderLock(uint flags, nint cookie);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static byte OriginalGetQuotaUInt32(nint self, nint total, nint available)
    {
        if (total != 0)
        {
            *(uint*)total = 0x11111111;
        }

        if (available != 0)
        {
            *(uint*)available = 0x22222222;
        }

        return 77;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static byte OriginalSetStatFloatSentinel(nint self, nint name, float value) => 0x55;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static byte OriginalFriendGamePlayedSeparate(
        nint self,
        ulong friend,
        nint gameInfo,
        nint ip,
        nint port,
        nint queryPort
    ) => 0x66;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static byte OriginalFriendGamePlayedTwoArg(nint self, ulong friend, nint gameInfo) => 0x77;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static byte OriginalGetAchievementSentinel(nint self, nint name, nint achieved)
    {
        if (achieved != 0)
        {
            *(byte*)achieved = 0x5A;
        }
        return 0x77;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static byte OriginalAppsOwnedSentinel(nint self, uint appId) => 0x66;

    sealed class StrictAbiEnvironmentScope : IDisposable
    {
        readonly string? previous;

        public StrictAbiEnvironmentScope(string? value)
        {
            previous = Environment.GetEnvironmentVariable("SHIM_STRICT_ABI");
            Environment.SetEnvironmentVariable("SHIM_STRICT_ABI", value);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("SHIM_STRICT_ABI", previous);
        }
    }

    static string CreateAbiFixtureDirectory()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "steamshim-native-abi-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(directory);
        Directory.CreateDirectory(Path.Combine(directory, "data"));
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
        File.WriteAllText(
            Path.Combine(directory, "SteamShim.ini"),
            $"[Main]\nRealAppId=70\nFakeAppId=480\n[Storage]\nSchemaCache=schema.json\nDataDirectory={Path.Combine(directory, "data")}\n"
        );
        return directory;
    }

    static void DeleteAbiFixtureDirectory(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Saves and restores every Native global the concurrency/ABI tests
    /// touch. Production never uses this helper.
    /// </summary>
    sealed class NativeIsolationScope : IDisposable
    {
        readonly FixRuntime runtime;
        readonly bool attached;
        readonly nint moduleHandle;
        readonly string moduleFilePath;
        readonly nint savedClientHandle;
        readonly object? slots;
        readonly object? argumentSlots;
        readonly object? pins;
        readonly bool scanAttempted;
        readonly int scanInProgress;
        readonly long epoch;
        readonly nint lastWrappedClient;
        readonly int lastSteamPipe;
        readonly int lastSteamUser;
        readonly bool overrideEnabled;
        readonly nint overrideModule;
        readonly Action<string>? probe;
        readonly Action<string>? attachOverride;
        readonly Func<string, bool>? attachFilter;
        readonly Action? initializeHook;
        readonly Func<bool?>? loaderLockDetectionHook;
        readonly string? publishedClientPath;

        public NativeIsolationScope(
            bool isolateWrapState = false,
            bool forceClientHandle = false,
            nint newClientHandle = 0
        )
        {
            runtime = Native.Runtime;
            attached = (bool)NativePrivateField("attached").GetValue(null)!;
            moduleHandle = (nint)NativePrivateField("moduleHandle").GetValue(null)!;
            moduleFilePath = (string)NativePrivateField("moduleFilePath").GetValue(null)!;
            savedClientHandle = (nint)NativePrivateField("steamClientHandle").GetValue(null)!;
            slots = NativePrivateField("liveSlots").GetValue(null);
            argumentSlots = NativePrivateField("liveArgumentSlots").GetValue(null);
            pins = NativePrivateField("livePins").GetValue(null);
            scanAttempted = (bool)NativePrivateField("liveScanAttempted").GetValue(null)!;
            scanInProgress = (int)NativePrivateField("liveScanInProgress").GetValue(null)!;
            epoch = (long)NativePrivateField("liveRegistryEpoch").GetValue(null)!;
            lastWrappedClient = Native.LastWrappedClient;
            lastSteamPipe = Native.LastSteamPipe;
            lastSteamUser = Native.LastSteamUser;
            overrideEnabled = Native.LiveRegistryModuleOverrideEnabled;
            overrideModule = Native.LiveRegistryModuleOverride;
            probe = Native.LoaderLockProbe;
            attachOverride = Native.AttachLoaderStepOverride;
            attachFilter = Native.AttachLoaderStepFilter;
            initializeHook = Native.InitializeBeforePublishTestHook;
            loaderLockDetectionHook = Native.LoaderLockDetectionTestHook;
            publishedClientPath = Native.PublishedSteamClientPath;

            Native.LoaderLockProbe = null;
            Native.AttachLoaderStepOverride = null;
            Native.AttachLoaderStepFilter = null;
            Native.InitializeBeforePublishTestHook = null;
            Native.LoaderLockDetectionTestHook = null;
            if (isolateWrapState)
            {
                NativePrivateField("liveSlots").SetValue(null, null);
                NativePrivateField("liveArgumentSlots").SetValue(null, null);
                NativePrivateField("livePins").SetValue(null, null);
                NativePrivateField("liveScanAttempted").SetValue(null, true);
                NativePrivateField("liveScanInProgress").SetValue(null, 0);
                NativePrivateField("liveRegistryEpoch").SetValue(null, epoch + 1);
                Native.LastWrappedClient = 0;
                Native.LastSteamPipe = 0;
                Native.LastSteamUser = 0;
                NativePrivateField("steamClientHandle").SetValue(null, (nint)1);
            }
            else if (forceClientHandle)
            {
                NativePrivateField("steamClientHandle").SetValue(null, newClientHandle);
            }
        }

        public void Dispose()
        {
            Native.LoaderLockProbe = probe;
            Native.AttachLoaderStepOverride = attachOverride;
            Native.AttachLoaderStepFilter = attachFilter;
            Native.InitializeBeforePublishTestHook = initializeHook;
            Native.LoaderLockDetectionTestHook = loaderLockDetectionHook;
            NativePrivateField("publishedSteamClientPath").SetValue(null, publishedClientPath ?? "");
            Native.LiveRegistryModuleOverrideEnabled = overrideEnabled;
            Native.LiveRegistryModuleOverride = overrideModule;
            NativePrivateField("liveSlots").SetValue(null, slots);
            NativePrivateField("liveArgumentSlots").SetValue(null, argumentSlots);
            NativePrivateField("livePins").SetValue(null, pins);
            NativePrivateField("liveScanAttempted").SetValue(null, scanAttempted);
            NativePrivateField("liveScanInProgress").SetValue(null, scanInProgress);
            NativePrivateField("liveRegistryEpoch").SetValue(null, epoch);
            NativePrivateField("steamClientHandle").SetValue(null, savedClientHandle);
            Native.LastWrappedClient = lastWrappedClient;
            Native.LastSteamPipe = lastSteamPipe;
            Native.LastSteamUser = lastSteamUser;
            NativePrivateField("moduleFilePath").SetValue(null, moduleFilePath);
            NativePrivateField("moduleHandle").SetValue(null, moduleHandle);
            NativePrivateField("attached").SetValue(null, attached);
            Native.Runtime = runtime;
        }
    }

    // ---- ABI gate metadata and adapter mounting ----

    static void TestAbiGateMatrix()
    {
        var gates = new (string Interface, int Slot, int Minimum)[]
        {
            ("ISteamApps009", 31, 9),
            ("ISteamRemoteStorage016", 20, 14),
            ("ISteamUser023", 3, 11),
            ("ISteamUser023", 10, 15),
            ("ISteamUser023", 13, 23),
            ("ISteamFriends018", 7, 5),
            ("ISteamInventory003", 28, 3),
            ("ISteamInventory003", 29, 3),
            ("ISteamUserStats013", 0, 3),
            ("ISteamUserStats013", 1, 3),
            ("ISteamUserStats013", 2, 3),
            ("ISteamUserStats013", 3, 3),
            ("ISteamUserStats013", 4, 3),
            ("ISteamUserStats013", 5, 3),
            ("ISteamUserStats013", 6, 3),
            ("ISteamUserStats013", 7, 3),
            ("ISteamUserStats013", 8, 7),
            ("ISteamUserStats013", 11, 3),
            ("ISteamUserStats013", 12, 3),
            ("ISteamUserStats013", 13, 11),
            ("ISteamUserStats013", 14, 11),
            ("ISteamUserStats013", 30, 6),
            ("ISteamUGC021", 2, 12),
            ("ISteamUGC021", 5, 21),
            ("ISteamUGC021", 67, 4),
            ("ISteamUGC021", 74, 21),
            ("ISteamUGC021", 75, 21),
            ("ISteamUGC021", 77, 4),
        };
        foreach (var (interfaceName, slot, minimum) in gates)
        {
            Check(
                Native.GetEmulatedSlotMinimumVersion(interfaceName, slot) == minimum,
                $"ABI gate {interfaceName}/{slot} is {minimum}"
            );
        }

        Check(
            Native.GetEmulatedSlotMinimumVersion("ISteamUserStats013", 9) == 0
                && Native.GetEmulatedSlotMinimumVersion("ISteamUser023", 4) == 0,
            "audited ABI-compatible adapters keep no version gate"
        );
        Check(
            Native.GetEmulatedSlotMinimumVersion("ISteamUser023", 14) == 0,
            "history-derived gates stay off direct forwarders"
        );

        var additiveFallback = typeof(Native).GetMethod(
            "ResolveAdditiveFallbackTable",
            BindingFlags.Static | BindingFlags.NonPublic
        ) ?? throw new MissingMethodException("ResolveAdditiveFallbackTable");
        Check(
            (nint)additiveFallback.Invoke(null, new object[] { "STEAMREMOTESTORAGE_INTERFACE_VERSION013" })!
                == 0,
            "the additive fallback refuses the 016 table for RemoteStorage013 ( GetQuota gate 14 )"
        );
        Check(
            (nint)additiveFallback.Invoke(null, new object[] { "STEAMREMOTESTORAGE_INTERFACE_VERSION014" })!
                != 0,
            "the additive fallback allows the 016 table from RemoteStorage014 on"
        );
    }

    static void TestGetQuotaGateOldPins()
    {
        // old RemoteStorage pins map GetQuota to their own slot and
        // pass uint32*; the 64-bit 016 adapter must not be mounted there, from
        // either the same catalog slot ( 013 -> 20 ) or a remount position
        // ( 001 -> 7 ). The original still runs and writes only 32 bits.
        foreach (
            var (versionNumber, slot, pin) in new[]
            {
                ("001", 7, "SteamRemoteStorage001"),
                ("013", 20, "SteamRemoteStorage013"),
            }
        )
        {
            var slots = new Dictionary<string, Dictionary<string, int>>
            {
                ["ISteamRemoteStorage"] = new() { ["GetQuota"] = slot },
            };
            var pins = new Dictionary<string, string> { ["ISteamRemoteStorage"] = pin };
            using var scope = new NativeRegistryScope(slots, pins);
            var vtable = AllocateTestVtable(128);
            *(nint*)(vtable + slot * sizeof(nint)) = (nint)
                (delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)&OriginalGetQuotaUInt32;
            var wrapper = Native.Wrap(
                AllocateTestInstance(vtable),
                "STEAMREMOTESTORAGE_INTERFACE_VERSION" + versionNumber
            );
            var table = *(nint**)wrapper;
            ulong total = 0xAAAAAAAABBBBBBBB;
            ulong available = 0xCCCCCCCCDDDDDDDD;
            var quota = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)table[slot];
            var result = quota(wrapper, (nint)(&total), (nint)(&available));
            Check(
                result == 77 && total == 0xAAAAAAAA11111111 && available == 0xCCCCCCCC22222222,
                $"old RemoteStorage {versionNumber} GetQuota at slot {slot} stays 32-bit pass-through"
            );
        }

        // The minimum is 014, not the catalog 016: a 014 pin keeps the
        // 64-bit adapter ( it uses the same catalog function since 014 ).
        var allowedSlots = new Dictionary<string, Dictionary<string, int>>
        {
            ["ISteamRemoteStorage"] = new() { ["GetQuota"] = 20 },
        };
        var allowedPins = new Dictionary<string, string>
        {
            ["ISteamRemoteStorage"] = "SteamRemoteStorage014",
        };
        using (var scope = new NativeRegistryScope(allowedSlots, allowedPins))
        {
            var vtable = AllocateTestVtable(128);
            *(nint*)(vtable + 20 * sizeof(nint)) = (nint)
                (delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)&OriginalGetQuotaUInt32;
            var wrapper = Native.Wrap(
                AllocateTestInstance(vtable),
                "STEAMREMOTESTORAGE_INTERFACE_VERSION014"
            );
            var table = *(nint**)wrapper;
            ulong total = 0;
            ulong available = 0;
            var quota = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)table[20];
            var availableBytes = (ulong)
                typeof(LocalStorage)
                    .GetMethod("AvailableBytes", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(Native.Runtime!.Storage, null)!;
            Check(
                quota(wrapper, (nint)(&total), (nint)(&available)) == 1
                    && total == LocalStorage.QuotaBytes
                    && available == availableBytes,
                "RemoteStorage014 keeps the 64-bit GetQuota adapter"
            );
        }

        // Anchor-mount path: the catalog slot 20 function matches the requested
        // version's slot 20 function pointer, which would normally let the
        // pointer anchor mount the adapter. The gate must reject it first.
        var anchorSlots = new Dictionary<string, Dictionary<string, int>> { ["ISteamRemoteStorage"] = new() };
        var anchorPins = new Dictionary<string, string> { ["ISteamRemoteStorage"] = "SteamRemoteStorage001" };
        using (var scope = new NativeRegistryScope(anchorSlots, anchorPins))
        {
            var previousAnchor = fakeAnchorInstance;
            try
            {
                var anchorTable = AllocateTestVtable(128);
                *(nint*)(anchorTable + 20 * sizeof(nint)) = (nint)
                    (delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)&OriginalGetQuotaUInt32;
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
                *(nint*)(vtable + 20 * sizeof(nint)) = (nint)
                    (delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)&OriginalGetQuotaUInt32;
                var wrapper = Native.Wrap(
                    AllocateTestInstance(vtable),
                    "STEAMREMOTESTORAGE_INTERFACE_VERSION001"
                );
                var table = *(nint**)wrapper;
                ulong total = 0xAAAAAAAABBBBBBBB;
                ulong available = 0xCCCCCCCCDDDDDDDD;
                var quota = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)table[20];
                Check(
                    quota(wrapper, (nint)(&total), (nint)(&available)) == 77
                        && total == 0xAAAAAAAA11111111
                        && available == 0xCCCCCCCC22222222,
                    "the pointer-anchor mount path also refuses the 64-bit GetQuota adapter for RemoteStorage001"
                );
            }
            finally
            {
                fakeAnchorInstance = previousAnchor;
            }
        }
    }

    static void TestUserStatsAndFriendsGates()
    {
        // UserStats001 still has the CGameID-era stat setters. A live pin
        // reporting SetStatFloat at the catalog slot must not let the
        // no-CGameID catalog adapter remount there.
        var statsSlots = new Dictionary<string, Dictionary<string, int>>
        {
            ["ISteamUserStats"] = new() { ["SetStatFloat"] = 3 },
        };
        var statsPins = new Dictionary<string, string> { ["ISteamUserStats"] = "SteamUserStats001" };
        using (var scope = new NativeRegistryScope(statsSlots, statsPins))
        {
            var vtable = AllocateTestVtable(128);
            *(nint*)(vtable + 3 * sizeof(nint)) = (nint)
                (delegate* unmanaged[Cdecl]<nint, nint, float, byte>)&OriginalSetStatFloatSentinel;
            var wrapper = Native.Wrap(AllocateTestInstance(vtable), "STEAMUSERSTATS_INTERFACE_VERSION001");
            var table = *(nint**)wrapper;
            var setStat = (delegate* unmanaged[Cdecl]<nint, nint, float, byte>)table[3];
            Check(
                setStat(wrapper, Utf8("setstat"), 2.5f) == 0x55,
                "UserStats001 SetStat keeps the legacy original ( catalog adapter gated to 003 )"
            );
        }

        // Friends003/004 used separate ip/port/query-port outputs. The
        // two-argument catalog adapter must not reach those pins ( gate 005 ).
        var friendSlots = new Dictionary<string, Dictionary<string, int>>
        {
            ["ISteamFriends"] = new() { ["GetFriendGamePlayed"] = 9 },
        };
        var friendPins = new Dictionary<string, string> { ["ISteamFriends"] = "SteamFriends004" };
        using (var scope = new NativeRegistryScope(friendSlots, friendPins))
        {
            var vtable = AllocateTestVtable(128);
            *(nint*)(vtable + 9 * sizeof(nint)) = (nint)
                (delegate* unmanaged[Cdecl]<nint, ulong, nint, nint, nint, nint, byte>)
                    &OriginalFriendGamePlayedSeparate;
            *(nint*)(vtable + 7 * sizeof(nint)) = (nint)
                (delegate* unmanaged[Cdecl]<nint, ulong, nint, byte>)&OriginalFriendGamePlayedTwoArg;
            var wrapper = Native.Wrap(AllocateTestInstance(vtable), "SteamFriends004");
            var table = *(nint**)wrapper;
            var played = (delegate* unmanaged[Cdecl]<nint, ulong, nint, nint, nint, nint, byte>)table[9];
            Check(
                played(wrapper, 1, 0, 0, 0, 0) == 0x66,
                "Friends004 GetFriendGamePlayed keeps its separate-output original ( gate 005 )"
            );
        }
    }

    static void TestNewerVersionAnchorProof()
    {
        Check(
            Native.IsEmulatedSlotNewVersionAbiStable("ISteamUserStats013", 13)
                && !Native.IsEmulatedSlotNewVersionAbiStable("ISteamUserStats013", 5)
                && !Native.IsEmulatedSlotNewVersionAbiStable("ISteamUserStats013", 3)
                && !Native.IsEmulatedSlotNewVersionAbiStable("ISteamUserStats013", 2)
                && !Native.IsEmulatedSlotNewVersionAbiStable("ISteamApps009", 6)
                && Native.IsEmulatedSlotNewVersionAbiStable("ISteamUtils011", 8),
            "only argument-independent recovered locals are ABI-stable for newer versions"
        );
        Check(
            Native.IsEmulatedSlotTolerantForwarder("ISteamUser023", 10)
                && Native.IsEmulatedSlotTolerantForwarder("ISteamApps009", 20)
                && !Native.IsEmulatedSlotTolerantForwarder("ISteamUser023", 2)
                && !Native.IsEmulatedSlotTolerantForwarder("ISteamUser023", 13)
                && !Native.IsEmulatedSlotTolerantForwarder("ISteamFriends018", 7)
                && Native.GetTolerantEmulatedSlot("ISteamUser023", 10) != 0
                && Native.GetTolerantEmulatedSlot("ISteamUser023", 2) == 0
                && Native.GetTolerantEmulatedSlot("ISteamUser023", 13) == 0,
            "only generic forwarders keep a tolerant adapter for newer versions"
        );

        var stableSlots = new Dictionary<string, Dictionary<string, int>>
        {
            ["ISteamUserStats"] = new() { ["GetNumAchievements"] = 13 },
        };
        var stablePins = new Dictionary<string, string> { ["ISteamUserStats"] = "SteamUserStats014" };

        // Default strict policy: a version above the evidence ceiling stays on
        // pass-through even for an argument-independent local.
        using (new StrictAbiEnvironmentScope(null))
        using (var scope = new NativeRegistryScope(stableSlots, stablePins))
        {
            var vtable = AllocateTestVtable(128);
            *(nint*)(vtable + 13 * sizeof(nint)) = (nint)
                (delegate* unmanaged[Cdecl]<nint, nint>)&OriginalSentinel7777;
            var wrapper = Native.Wrap(AllocateTestInstance(vtable), "STEAMUSERSTATS_INTERFACE_VERSION014");
            var table = *(nint**)wrapper;
            var achievements = ((delegate* unmanaged[Cdecl]<nint, uint>)table[13])(wrapper);
            Check(
                achievements == 0x7777,
                "default strict ABI policy keeps a newer version on pass-through until evidence is imported"
            );
        }

        // Explicit opt-out: the argument-independent local is safe to mount
        // without an anchor proof.
        using (new StrictAbiEnvironmentScope("0"))
        using (var scope = new NativeRegistryScope(stableSlots, stablePins))
        {
            var vtable = AllocateTestVtable(128);
            *(nint*)(vtable + 13 * sizeof(nint)) = (nint)
                (delegate* unmanaged[Cdecl]<nint, nint>)&OriginalSentinel7777;
            var wrapper = Native.Wrap(AllocateTestInstance(vtable), "STEAMUSERSTATS_INTERFACE_VERSION014");
            var table = *(nint**)wrapper;
            var achievements = ((delegate* unmanaged[Cdecl]<nint, uint>)table[13])(wrapper);
            Check(
                achievements == (uint)Native.Runtime!.Schema.Achievements.Count,
                "an argument-independent recovered local mounts without an anchor after explicit opt-out"
            );
        }

        // Explicit opt-out still does not make argument-reading handlers safe:
        // BIsSubscribedApp reads its AppID argument and stays pass-through
        // without a runtime slot proof.
        using (new StrictAbiEnvironmentScope("0"))
        using (
            var scope = new NativeRegistryScope(
                new Dictionary<string, Dictionary<string, int>>
                {
                    ["ISteamApps"] = new() { ["BIsSubscribedApp"] = 6 },
                },
                new Dictionary<string, string> { ["ISteamApps"] = "SteamApps010" }
            )
        )
        {
            var vtable = AllocateTestVtable(128);
            *(nint*)(vtable + 6 * sizeof(nint)) = (nint)
                (delegate* unmanaged[Cdecl]<nint, uint, byte>)&OriginalAppsOwnedSentinel;
            var wrapper = Native.Wrap(AllocateTestInstance(vtable), "STEAMAPPS_INTERFACE_VERSION010");
            var table = *(nint**)wrapper;
            var owns = ((delegate* unmanaged[Cdecl]<nint, uint, byte>)table[6])(
                wrapper,
                Native.Runtime!.Configuration.RealAppId
            );
            Check(owns == 0x66, "an argument-reading local stays pass-through without a runtime slot proof");
        }

        var slots = new Dictionary<string, Dictionary<string, int>>
        {
            ["ISteamUserStats"] = new() { ["GetAchievement"] = 5 },
        };
        var pins = new Dictionary<string, string> { ["ISteamUserStats"] = "SteamUserStats014" };
        var name = Utf8("newer_check");

        static byte CallGetAchievement(nint wrapper, nint name, nint achieved)
        {
            var table = *(nint**)wrapper;
            return ((delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)table[5])(wrapper, name, achieved);
        }

        // An argument-reading pointer local requires the runtime slot proof;
        // without one the original runs and the adapter never dereferences.
        using (new StrictAbiEnvironmentScope("0"))
        using (var scope = new NativeRegistryScope(slots, pins))
        {
            var vtable = AllocateTestVtable(128);
            *(nint*)(vtable + 5 * sizeof(nint)) = (nint)
                (delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)&OriginalGetAchievementSentinel;
            var wrapper = Native.Wrap(AllocateTestInstance(vtable), "STEAMUSERSTATS_INTERFACE_VERSION014");
            byte achieved = 0;
            var result = CallGetAchievement(wrapper, name, (nint)(&achieved));
            Check(
                result == 0x77 && achieved == 0x5A,
                "a newer pointer-argument local requires a runtime slot proof"
            );
        }

        // A different anchor implementation is not a proof either.
        using (new StrictAbiEnvironmentScope("0"))
        using (var scope = new NativeRegistryScope(slots, pins))
        {
            var previousAnchor = fakeAnchorInstance;
            try
            {
                var anchorTable = AllocateTestVtable(128);
                *(nint*)(anchorTable + 5 * sizeof(nint)) = (nint)
                    (delegate* unmanaged[Cdecl]<nint, nint>)&OriginalSentinel5A5A;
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
                *(nint*)(vtable + 5 * sizeof(nint)) = (nint)
                    (delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)&OriginalGetAchievementSentinel;
                var wrapper = Native.Wrap(
                    AllocateTestInstance(vtable),
                    "STEAMUSERSTATS_INTERFACE_VERSION014"
                );
                byte achieved = 0;
                var result = CallGetAchievement(wrapper, name, (nint)(&achieved));
                Check(
                    result == 0x77 && achieved == 0x5A,
                    "a different anchor never proves a newer pointer-argument local"
                );
            }
            finally
            {
                fakeAnchorInstance = previousAnchor;
                Native.InvalidateCatalogAnchors();
            }
        }

        // Same implementation pointer: the catalog adapter mounts as well.
        using (new StrictAbiEnvironmentScope("0"))
        using (var scope = new NativeRegistryScope(slots, pins))
        {
            var previousAnchor = fakeAnchorInstance;
            try
            {
                var anchorTable = AllocateTestVtable(128);
                *(nint*)(anchorTable + 5 * sizeof(nint)) = (nint)
                    (delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)&OriginalGetAchievementSentinel;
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
                *(nint*)(vtable + 5 * sizeof(nint)) = (nint)
                    (delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)&OriginalGetAchievementSentinel;
                var wrapper = Native.Wrap(
                    AllocateTestInstance(vtable),
                    "STEAMUSERSTATS_INTERFACE_VERSION014"
                );
                byte achieved = 0;
                var result = CallGetAchievement(wrapper, name, (nint)(&achieved));
                Check(
                    result == 1 && achieved == 0,
                    "a newer pointer-argument local adapter with the same implementation mounts after explicit opt-out"
                );
            }
            finally
            {
                fakeAnchorInstance = previousAnchor;
                Native.InvalidateCatalogAnchors();
            }
        }

        // The strict default still blocks the proven adapter above the
        // evidence ceiling.
        using (new StrictAbiEnvironmentScope(null))
        using (var scope = new NativeRegistryScope(slots, pins))
        {
            var previousAnchor = fakeAnchorInstance;
            try
            {
                var anchorTable = AllocateTestVtable(128);
                *(nint*)(anchorTable + 5 * sizeof(nint)) = (nint)
                    (delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)&OriginalGetAchievementSentinel;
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
                *(nint*)(vtable + 5 * sizeof(nint)) = (nint)
                    (delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)&OriginalGetAchievementSentinel;
                var wrapper = Native.Wrap(
                    AllocateTestInstance(vtable),
                    "STEAMUSERSTATS_INTERFACE_VERSION014"
                );
                byte achieved = 0;
                var result = CallGetAchievement(wrapper, name, (nint)(&achieved));
                Check(
                    result == 0x77 && achieved == 0x5A,
                    "the strict default blocks even a proven adapter above the evidence ceiling"
                );
            }
            finally
            {
                fakeAnchorInstance = previousAnchor;
                Native.InvalidateCatalogAnchors();
            }
        }
    }

    static void TestX86ThunkArgumentEvidence()
    {
        byte[] noArguments =
        [
            0x55,
            0x8B,
            0xEC,
            0x8B,
            0x4D,
            0x08,
            0x8B,
            0x01,
            0x8B,
            0x40,
            0x08,
            0x5D,
            0xFF,
            0xE0,
        ];
        byte[] pushesAfterSlotLoad =
        [
            0x55,
            0x8B,
            0xEC,
            0x8B,
            0x4D,
            0x08,
            0xFF,
            0x75,
            0x14,
            0x8B,
            0x01,
            0x8B,
            0x40,
            0x7C,
            0xFF,
            0x75,
            0x10,
            0xFF,
            0x75,
            0x0C,
            0xFF,
            0xD0,
            0x5D,
            0xC3,
        ];
        byte[] sretArgument =
        [
            0x55,
            0x8B,
            0xEC,
            0x8B,
            0x4D,
            0x08,
            0x8D,
            0x55,
            0xF8,
            0x83,
            0xEC,
            0x08,
            0x8B,
            0x01,
            0x52,
            0xFF,
            0x50,
            0x08,
        ];
        byte[] trackAppUsageEvent =
        [
            0x55,
            0x8B,
            0xEC,
            0x8B,
            0x4D,
            0x08,
            0x8B,
            0x55,
            0x10,
            0x56,
            0x57,
            0xFF,
            0x75,
            0x18,
            0x8B,
            0x01,
            0xFF,
            0x75,
            0x14,
            0x83,
            0xEC,
            0x08,
            0x8B,
            0x78,
            0x14,
            0x8B,
            0xF4,
            0x8B,
            0x45,
            0x0C,
            0x89,
            0x06,
            0x89,
            0x56,
            0x04,
            0xFF,
            0xD7,
            0x5F,
            0x5E,
            0x5D,
            0xC3,
        ];
        byte[] registerSaveAfterArguments = [0x55, 0x8B, 0xEC, 0xFF, 0x75, 0x14, 0x56];
        byte[] c7LocalStore =
        [
            0x55,
            0x8B,
            0xEC,
            0xC7,
            0x45,
            0xFC,
            0x00,
            0x00,
            0x00,
            0x00,
            0xFF,
            0x75,
            0x08,
            0xFF,
            0x50,
            0x08,
        ];
        byte[] c7StackStore =
        [
            0x55,
            0x8B,
            0xEC,
            0xC7,
            0x44,
            0x24,
            0x08,
            0x00,
            0x00,
            0x00,
            0x00,
            0xFF,
            0x75,
            0x0C,
            0xFF,
            0x50,
            0x08,
        ];
        byte[] c7RegisterStore =
        [
            0x55,
            0x8B,
            0xEC,
            0xC7,
            0xC0,
            0x00,
            0x00,
            0x00,
            0x00,
            0xFF,
            0x75,
            0x08,
            0xFF,
            0x50,
            0x08,
        ];
        byte[] c7ThreeArguments =
        [
            0x55,
            0x8B,
            0xEC,
            0xC7,
            0x45,
            0xFC,
            0x00,
            0x00,
            0x00,
            0x00,
            0xFF,
            0x75,
            0x08,
            0xFF,
            0x75,
            0x0C,
            0xFF,
            0x75,
            0x10,
            0xFF,
            0x50,
            0x08,
        ];
        // The trailing immediate byte is 0x68: a decoder one byte short would
        // read it as push imm32 and report two argument words instead of one.
        byte[] c7WrongVariantTrap =
        [
            0x55,
            0x8B,
            0xEC,
            0xC7,
            0x45,
            0xFC,
            0x00,
            0x00,
            0x00,
            0x68,
            0xFF,
            0x75,
            0x08,
            0xFF,
            0x50,
            0xFF,
            0x50,
        ];

        fixed (byte* function = noArguments)
        {
            Check(
                Native.ReadThunkArgumentSlots32(function) == 0,
                "x86 argument evidence counts a zero-argument tail thunk"
            );
            Check(
                Native.ReadThunkArgumentSlots32Bounded(function, noArguments.Length) == 0
                    && Native.ReadThunkArgumentSlots32Bounded(function, 8) is null,
                "x86 argument decoding stops at the readable section boundary"
            );
        }
        byte[] x86SlotThunk = [0x55, 0x8B, 0xEC, 0x8B, 0x4D, 0x08, 0x8B, 0x01, 0xFF, 0x60, 0x10];
        fixed (byte* function = x86SlotThunk)
        {
            Check(
                Native.ReadThunkSlot32Bounded(function, x86SlotThunk.Length) == 4
                    && Native.ReadThunkSlot32Bounded(function, 8) is null,
                "x86 slot decoding stops at the readable section boundary"
            );
        }
        byte[] x86NegativeDisp8 = [.. x86SlotThunk];
        x86NegativeDisp8[^1] = 0xF8;
        fixed (byte* function = x86NegativeDisp8)
        {
            Check(
                Native.ReadThunkSlot32Bounded(function, x86NegativeDisp8.Length) is null,
                "x86 slot decoding rejects a negative disp8"
            );
        }
        fixed (byte* function = pushesAfterSlotLoad)
        {
            Check(
                Native.ReadThunkArgumentSlots32(function) == 3,
                "x86 argument evidence sees pushes emitted after the slot load"
            );
        }
        fixed (byte* function = sretArgument)
        {
            Check(
                Native.ReadThunkArgumentSlots32(function) == 1,
                "x86 argument evidence counts the hidden sret pointer as one stack word"
            );
        }
        fixed (byte* function = trackAppUsageEvent)
        {
            Check(
                Native.ReadThunkArgumentSlots32(function) == 4,
                "x86 argument evidence counts the register-saving TrackAppUsageEvent thunk"
            );
        }
        fixed (byte* function = registerSaveAfterArguments)
        {
            Check(
                Native.ReadThunkArgumentSlots32(function) is null,
                "x86 argument evidence refuses register saves after argument preparation"
            );
        }
        fixed (byte* function = c7LocalStore)
        {
            Check(
                Native.ReadThunkArgumentSlots32(function) == 1,
                "x86 argument evidence skips C7 [ebp+disp8],imm32 and counts the tail push"
            );
        }
        fixed (byte* function = c7StackStore)
        {
            Check(
                Native.ReadThunkArgumentSlots32(function) == 1,
                "x86 argument evidence skips C7 [esp+disp8],imm32 through the SIB byte"
            );
        }
        fixed (byte* function = c7RegisterStore)
        {
            Check(
                Native.ReadThunkArgumentSlots32(function) == 1,
                "x86 argument evidence skips C7 reg,imm32 with its full immediate"
            );
        }
        fixed (byte* function = c7ThreeArguments)
        {
            Check(
                Native.ReadThunkArgumentSlots32(function) == 3,
                "x86 argument evidence counts three pushes after a C7 local store"
            );
        }
        fixed (byte* function = c7WrongVariantTrap)
        {
            Check(
                Native.ReadThunkArgumentSlots32(function) == 1,
                "C7 immediate decoding never rolls into the next instruction and selects a wider variant"
            );
        }
        Check(
            Native.GetEmulatedSlotX86ArgumentSlots("ISteamUser023", 13) == 4
                && Native.GetEmulatedSlotX86ArgumentSlots("ISteamUserStats013", 5) == 2
                && Native.GetEmulatedSlotX86ArgumentSlots("ISteamUserStats013", 2) == -1,
            "generated x86 stack shapes cover pointer/scalar methods and reject floats"
        );
        Check(
            Native.GetX86TolerantEmulatedSlot("ISteamUser023", 13, 1) == 0,
            "the x64 build keeps the x86-only variant lookup disabled"
        );
    }

    // ---- attach publication and steamClientHandle ownership ----

    static void TestInitializePreservesPublishedClientHandle()
    {
        var directory = CreateAbiFixtureDirectory();
        var iniPath = Path.Combine(directory, "SteamShim.ini");
        var dataPath = Path.Combine(directory, "data");
        try
        {
            using var scope = new NativeIsolationScope(forceClientHandle: true, newClientHandle: 0x1234);
            Native.Runtime = null!;
            var init = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)&Native.Initialize;
            Check(init(Utf8(iniPath), Utf8(dataPath), 0) == 1, "Initialize publishes a fresh runtime");
            Check(
                Native.Runtime != null
                    && (nint)NativePrivateField("steamClientHandle").GetValue(null)! == 0x1234,
                "Initialize never clears an already published non-zero steamClientHandle"
            );
        }
        finally
        {
            DeleteAbiFixtureDirectory(directory);
        }
    }

    static void TestInitializeRaceWithLoadSteamClient()
    {
        var directory = CreateAbiFixtureDirectory();
        var iniPath = Path.Combine(directory, "SteamShim.ini");
        var dataPath = Path.Combine(directory, "data");
        nint loadedClientHandle = 0;
        try
        {
            using (var scope = new NativeIsolationScope(forceClientHandle: true, newClientHandle: 0))
            {
                Native.Runtime = null!;
                using var entered = new ManualResetEventSlim(false);
                using var release = new ManualResetEventSlim(false);
                Native.InitializeBeforePublishTestHook = () =>
                {
                    entered.Set();
                    release.Wait(5000);
                };
                byte initResult = 0;
                var init = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)&Native.Initialize;
                var initializing = new Thread(() => initResult = init(Utf8(iniPath), Utf8(dataPath), 0));
                initializing.Start();
                Check(entered.Wait(2000), "Initialize reached its publication point");
                try
                {
                    var loadSteamClient = typeof(Native).GetMethod(
                        "LoadSteamClient",
                        BindingFlags.Static | BindingFlags.NonPublic
                    ) ?? throw new MissingMethodException("LoadSteamClient");
                    loadSteamClient.Invoke(
                        null,
                        new object[] { Path.Combine(Environment.SystemDirectory, "ntdll.dll") }
                    );
                    loadedClientHandle = (nint)NativePrivateField("steamClientHandle").GetValue(null)!;
                    Check(
                        loadedClientHandle != 0,
                        "concurrent LoadSteamClient publishes a real module handle"
                    );
                }
                finally
                {
                    release.Set();
                }
                Check(
                    initializing.Join(5000) && initResult == 1,
                    "Initialize completes after the concurrent handle publication"
                );
                Check(
                    Native.Runtime != null
                        && (nint)NativePrivateField("steamClientHandle").GetValue(null)!
                            == loadedClientHandle,
                    "Initialize keeps the handle published by the concurrent LoadSteamClient"
                );
            }
        }
        finally
        {
            if (loadedClientHandle != 0)
            {
                NativeLibrary.Free(loadedClientHandle);
            }
            DeleteAbiFixtureDirectory(directory);
        }
    }

    static void TestLoaderLockAttachDeferral()
    {
        var directory = CreateAbiFixtureDirectory();
        try
        {
            using var scope = new NativeIsolationScope(isolateWrapState: true);
            Native.Runtime = null!;
            NativePrivateField("attached").SetValue(null, false);
            NativePrivateField("moduleHandle").SetValue(null, (nint)1);
            NativePrivateField("moduleFilePath").SetValue(null, Path.Combine(directory, "SteamShim.dll"));
            using var entered = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            Native.InitializeBeforePublishTestHook = () =>
            {
                entered.Set();
                release.Wait(5000);
            };
            Native.AttachLoaderStepFilter = step => step == "initialize";

            byte attachResult = 0;
            var attaching = new Thread(() =>
                attachResult = ((delegate* unmanaged[Cdecl]<nint, byte>)&Native.Attach)(0)
            );
            attaching.Start();
            Check(entered.Wait(3000), "blocked attach reached Initialize publication");
            Check(
                !(bool)NativePrivateField("attached").GetValue(null)!,
                "attach is not published while Initialize is blocked"
            );

            var original = AllocateTestInstance(AllocateTestVtable(128));
            Exception? loaderLockEnsureError = null;
            bool loaderLockHeld = false;
            bool loaderLockAcquired = false;
            nint loaderLockWrap = 0;
            var loaderLockCaller = new Thread(() =>
            {
                var status = LdrLockLoaderLock(0, out _, out var cookie);
                loaderLockAcquired = status == 0;
                try
                {
                    loaderLockHeld = Native.IsLoaderLockHeldByCurrentThread();
                    var ensureSteamClient = typeof(Native).GetMethod(
                        "EnsureSteamClient",
                        BindingFlags.Static | BindingFlags.NonPublic
                    ) ?? throw new MissingMethodException("EnsureSteamClient");
                    try
                    {
                        ensureSteamClient.Invoke(null, null);
                    }
                    catch (TargetInvocationException error)
                    {
                        loaderLockEnsureError = error.InnerException;
                    }
                    loaderLockWrap = Native.Wrap(original, "SteamUser021");
                }
                finally
                {
                    if (status == 0)
                    {
                        LdrUnlockLoaderLock(0, cookie);
                    }
                }
            });
            loaderLockCaller.Start();
            Check(loaderLockCaller.Join(3000), "loader-lock caller returns without waiting for attach");
            Check(loaderLockAcquired && loaderLockHeld, "loader-lock test caller really held the lock");
            Check(
                loaderLockEnsureError is IOException,
                "EnsureSteamClient on a loader-lock thread fails conservatively while attach is pending"
            );
            Check(
                loaderLockWrap == 0,
                "Wrap on a loader-lock thread never hands out a raw interface while attach is pending"
            );

            using var wrapStarted = new ManualResetEventSlim(false);
            nint wrapResult = 0;
            var normalWrap = new Thread(() =>
            {
                wrapStarted.Set();
                wrapResult = Native.Wrap(original, "SteamUser021");
            });
            normalWrap.Start();
            wrapStarted.Wait(2000);
            Check(
                !normalWrap.Join(150),
                "a normal Wrap caller waits while another thread is publishing Runtime"
            );
            release.Set();
            Check(
                attaching.Join(5000) && attachResult == 1,
                "the blocked attach completes after publication is released"
            );
            Check(
                normalWrap.Join(5000) && wrapResult != 0 && wrapResult != original,
                "the waiting Wrap caller receives a wrapper after attachment"
            );
            Check(
                Native.Runtime != null && (bool)NativePrivateField("attached").GetValue(null)!,
                "Runtime and attached are published before the waiting Wrap returns"
            );
        }
        finally
        {
            DeleteAbiFixtureDirectory(directory);
        }
    }

    // ---- live scan publication without a loader-lock inversion ----

    static void TestLiveRegistryScanWaitAndLoaderLock()
    {
        var synthetic = AllocateSyntheticSteamApiModule();
        using var scope = new LiveRegistryTestScope(enableModuleOverride: true, overrideModule: synthetic);
        using var scanEntered = new ManualResetEventSlim(false);
        using var releaseScan = new ManualResetEventSlim(false);
        Native.LoaderLockProbe = step =>
        {
            if (step == "live-registry-scan")
            {
                scanEntered.Set();
                releaseScan.Wait(5000);
            }
        };

        var vtable = AllocateTestVtable(128);
        *(nint*)(vtable + 2 * sizeof(nint)) = (nint)
            (delegate* unmanaged[Cdecl]<nint, nint, nint>)&OriginalGetSteamId;
        var original = AllocateTestInstance(vtable);

        nint scannerResult = 0;
        var scanner = new Thread(() => scannerResult = Native.Wrap(original, "SteamUser021"));
        scanner.Start();
        Check(scanEntered.Wait(3000), "the first Wrap entered the live-registry scan");

        nint loaderLockWrap = 0;
        bool loaderLockHeld = false;
        bool loaderLockAcquired = false;
        var loaderLockCaller = new Thread(() =>
        {
            var status = LdrLockLoaderLock(0, out _, out var cookie);
            loaderLockAcquired = status == 0;
            try
            {
                loaderLockHeld = Native.IsLoaderLockHeldByCurrentThread();
                loaderLockWrap = Native.Wrap(original, "SteamUser021");
            }
            finally
            {
                if (status == 0)
                {
                    LdrUnlockLoaderLock(0, cookie);
                }
            }
        });
        loaderLockCaller.Start();
        Check(
            loaderLockCaller.Join(3000),
            "a loader-lock Wrap returns without waiting for the in-flight registry scan"
        );
        Check(loaderLockAcquired && loaderLockHeld, "the scan-contention caller really held the loader lock");
        Check(
            loaderLockWrap == 0,
            "the loader-lock caller defers ( 0 ) instead of receiving a stale conservative dynamic wrapper"
        );

        using var wrapStarted = new ManualResetEventSlim(false);
        nint normalResult = 0;
        var normalWrap = new Thread(() =>
        {
            wrapStarted.Set();
            normalResult = Native.Wrap(original, "SteamUser021");
        });
        normalWrap.Start();
        wrapStarted.Wait(2000);
        try
        {
            Check(!normalWrap.Join(150), "a normal Wrap waits for the in-flight registry scan to publish");
        }
        finally
        {
            releaseScan.Set();
        }
        Check(scanner.Join(5000) && scannerResult != 0, "the scanning Wrap completes after the scan");
        Check(
            normalWrap.Join(5000) && normalResult != 0 && normalResult != original,
            "the waiting Wrap completes after scan publication"
        );
        Check(Native.GetLivePinnedVersion("ISteamUser") == "SteamUser021", "the scan publishes the live pin");

        // the deferred loader-lock caller can retry after publication
        // and must then receive the verified table ( not a permanently
        // unemulated wrapper ).
        nint retryWrap = 0;
        bool retryHeld = false;
        var retryCaller = new Thread(() =>
        {
            var status = LdrLockLoaderLock(0, out _, out var cookie);
            try
            {
                retryHeld = Native.IsLoaderLockHeldByCurrentThread();
                retryWrap = Native.Wrap(original, "SteamUser021");
            }
            finally
            {
                if (status == 0)
                {
                    LdrUnlockLoaderLock(0, cookie);
                }
            }
        });
        retryCaller.Start();
        Check(
            retryCaller.Join(3000) && retryHeld,
            "a loader-lock caller can wrap again after the scan published"
        );
        Check(
            retryWrap != 0 && retryWrap != original,
            "the deferred loader-lock caller gets a real wrapper after scan publication"
        );

        var previousSteamId = Native.Runtime!.SteamId;
        try
        {
            Native.Runtime.SteamId = 0;
            var table = *(nint**)normalResult;
            ulong steamId = 0;
            var getSteamId = (delegate* unmanaged[Cdecl]<nint, nint, nint>)table[2];
            Check(
                getSteamId(normalResult, (nint)(&steamId)) != 0
                    && steamId == 0x1122334455667788
                    && Native.Runtime.SteamId == 0x1122334455667788,
                "the wrapper delivered after waiting mounts the newly published adapter"
            );

            Native.Runtime.SteamId = 0;
            var retryTable = *(nint**)retryWrap;
            var retryGetSteamId = (delegate* unmanaged[Cdecl]<nint, nint, nint>)retryTable[2];
            ulong retrySteamId = 0;
            Check(
                retryGetSteamId(retryWrap, (nint)(&retrySteamId)) != 0
                    && retrySteamId == 0x1122334455667788
                    && Native.Runtime.SteamId == 0x1122334455667788,
                "the loader-lock retry after publication mounts the verified adapter"
            );
        }
        finally
        {
            Native.Runtime.SteamId = previousSteamId;
        }
    }
}
