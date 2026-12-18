using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SteamShim;

unsafe partial class Program
{
    static void TestNativeR4Findings()
    {
        TestR4AbiGateMatrix();
        TestR4GetQuotaGateOldPins();
        TestR4UserStatsAndFriendsGates();
        TestR4InitializePreservesPublishedClientHandle();
        TestR4InitializeRaceWithLoadSteamClient();
        TestR4LoaderLockAttachDeferral();
        TestR4LiveRegistryScanWaitAndLoaderLock();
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

    static string CreateR4FixtureDirectory()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "steamshim-native-r4-" + Guid.NewGuid().ToString("N")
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
            $"[Main]\nRealAppId=5472080\nFakeAppId=480\n[Storage]\nSchemaCache=schema.json\nDataDirectory={Path.Combine(directory, "data")}\n"
        );
        return directory;
    }

    static void DeleteR4FixtureDirectory(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Saves and restores every Native global the R4 concurrency/ABI tests
    /// touch. Production never uses this helper.
    /// </summary>
    sealed class R4NativeScope : IDisposable
    {
        readonly FixRuntime runtime;
        readonly bool attached;
        readonly nint moduleHandle;
        readonly string moduleFilePath;
        readonly nint savedClientHandle;
        readonly object? slots;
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
        readonly string? clientPathEnvironment;

        public R4NativeScope(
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
            clientPathEnvironment = Environment.GetEnvironmentVariable(
                Native.SteamClientPathEnvironmentVariable
            );

            Native.LoaderLockProbe = null;
            Native.AttachLoaderStepOverride = null;
            Native.AttachLoaderStepFilter = null;
            Native.InitializeBeforePublishTestHook = null;
            Native.LoaderLockDetectionTestHook = null;
            if (isolateWrapState)
            {
                NativePrivateField("liveSlots").SetValue(null, null);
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
            Environment.SetEnvironmentVariable(
                Native.SteamClientPathEnvironmentVariable,
                clientPathEnvironment
            );
            Native.LiveRegistryModuleOverrideEnabled = overrideEnabled;
            Native.LiveRegistryModuleOverride = overrideModule;
            NativePrivateField("liveSlots").SetValue(null, slots);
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

    // ---- R4-N-01: ABI gate metadata and adapter mounting ----

    static void TestR4AbiGateMatrix()
    {
        var gates = new (string Interface, int Slot, int Minimum)[]
        {
            ("ISteamRemoteStorage016", 20, 14),
            ("ISteamUser023", 3, 10),
            ("ISteamUser023", 10, 13),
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

    static void TestR4GetQuotaGateOldPins()
    {
        // R4-N-01: old RemoteStorage pins map GetQuota to their own slot and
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

    static void TestR4UserStatsAndFriendsGates()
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
                setStat(wrapper, Utf8("r4_setstat"), 2.5f) == 0x55,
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

    // ---- R4-N-02: attach publication and steamClientHandle ownership ----

    static void TestR4InitializePreservesPublishedClientHandle()
    {
        var directory = CreateR4FixtureDirectory();
        var iniPath = Path.Combine(directory, "SteamShim.ini");
        var dataPath = Path.Combine(directory, "data");
        try
        {
            using var scope = new R4NativeScope(forceClientHandle: true, newClientHandle: 0x1234);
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
            DeleteR4FixtureDirectory(directory);
        }
    }

    static void TestR4InitializeRaceWithLoadSteamClient()
    {
        var directory = CreateR4FixtureDirectory();
        var iniPath = Path.Combine(directory, "SteamShim.ini");
        var dataPath = Path.Combine(directory, "data");
        nint loadedClientHandle = 0;
        try
        {
            using (var scope = new R4NativeScope(forceClientHandle: true, newClientHandle: 0))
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
            DeleteR4FixtureDirectory(directory);
        }
    }

    static void TestR4LoaderLockAttachDeferral()
    {
        var directory = CreateR4FixtureDirectory();
        try
        {
            using var scope = new R4NativeScope(isolateWrapState: true);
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
            DeleteR4FixtureDirectory(directory);
        }
    }

    // ---- R4-N-03: live scan publication without a loader-lock inversion ----

    static void TestR4LiveRegistryScanWaitAndLoaderLock()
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

        // R5-N-02: the deferred loader-lock caller can retry after publication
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
