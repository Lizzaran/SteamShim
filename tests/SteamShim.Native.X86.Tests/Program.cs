using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SteamShim;

unsafe partial class Program
{
    static int checks;
    static nint observedSteamIdExtra;
    static ulong observedTrackGameId;
    static int observedTrackEvent;
    static nint observedTrackExtraInfo;
    static nint observedTrackAppended;
    static int observedFloatingKeyboardMode;
    static int observedFloatingHeight;
    static nint observedFloatingExtra;

    [ModuleInitializer]
    internal static void PrepareProcess()
    {
        Environment.SetEnvironmentVariable("STEAMSHIM_DISABLE_SELF_BOOTSTRAP", "1");
        Environment.SetEnvironmentVariable("STEAMSHIM_QUIET", "1");
        Native.SteamConnectionFailureOverride = _ => { };
        Environment.SetEnvironmentVariable("SHIM_STRICT_ABI", null);
    }

    static int Main()
    {
        try
        {
            Console.WriteLine($"Test process architecture {RuntimeInformation.ProcessArchitecture}");
            if (Environment.Is64BitProcess || sizeof(nint) != 4)
            {
                throw new Exception("Native x86 tests must run in a 32-bit process.");
            }

            InitializeRuntime();
            TestThunkDecoder();
            TestRecoveredConstantWithExtraArgument();
            TestRecoveredLocalWithExtraArgument();
            TestAdaptedSretWithExtraArgument();
            TestTrackAppUsageEventWithExtraArgument();
            TestGenericForwarderWithExtraArgument();
            TestCoopInterfacePassThrough();
            TestOlderUtilsFailureReason();
            Console.WriteLine($"PASS: {checks} Native x86 runtime checks");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    static void Check(bool condition, string name)
    {
        if (!condition)
        {
            throw new Exception("FAILED: " + name);
        }

        checks++;
    }

    static void InitializeRuntime()
    {
        var root = Directory.CreateTempSubdirectory("SteamShim.Native.X86.Tests-").FullName;
        File.WriteAllText(
            Path.Combine(root, "schema.json"),
            """{"game":{"availableGameStats":{"achievements":[]}}}"""
        );
        File.WriteAllText(
            Path.Combine(root, "inventory.json"),
            """{"item_definition_ids":[100,200],"items_count":2,"100":{"name":"Alpha","available_properties":"name"},"200":{"name":"Beta","available_properties":"name"}}"""
        );
        Directory.CreateDirectory(Path.Combine(root, "Workshop", "42"));
        File.WriteAllBytes(Path.Combine(root, "Workshop", "42", "content.bin"), new byte[] { 1, 2, 3 });
        var iniPath = Path.Combine(root, "SteamShim.ini");
        File.WriteAllText(
            iniPath,
            "[Main]\nRealAppId=70\nFakeAppId=480\nBuildId=42\n[DLC]\n110902=Test DLC\n[Interfaces]\nUtils=true\n[Storage]\nSchemaCache=schema.json"
        );
        var config = FixConfiguration.Load(iniPath);
        Native.Runtime = new FixRuntime(config, Path.Combine(root, "native"));
    }

    static FieldInfo NativePrivateField(string name) =>
        typeof(Native).GetField(name, BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(nameof(Native), name);

    static nint ForwardingThunk(int slot)
    {
        var method = typeof(Native).GetMethod(
            "GetLegacyForwardingThunk",
            BindingFlags.Static | BindingFlags.NonPublic
        ) ?? throw new MissingMethodException("GetLegacyForwardingThunk");
        return (nint)method.Invoke(null, new object[] { slot, false })!;
    }

    sealed class StrictAbiScope : IDisposable
    {
        readonly string? previous;

        public StrictAbiScope(string? value)
        {
            previous = Environment.GetEnvironmentVariable("SHIM_STRICT_ABI");
            Environment.SetEnvironmentVariable("SHIM_STRICT_ABI", value);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("SHIM_STRICT_ABI", previous);
        }
    }

    sealed class RegistryScope : IDisposable
    {
        readonly object? slots;
        readonly object? argumentSlots;
        readonly object? pins;
        readonly object? scanAttempted;
        readonly object? scanInProgress;
        readonly object? epoch;
        readonly object? clientHandle;
        readonly nint lastWrappedClient;
        readonly int lastSteamPipe;
        readonly int lastSteamUser;

        public RegistryScope(
            Dictionary<string, Dictionary<string, int>> liveSlots,
            Dictionary<string, Dictionary<string, int>> liveArgumentSlots,
            Dictionary<string, string> livePins
        )
        {
            slots = NativePrivateField("liveSlots").GetValue(null);
            argumentSlots = NativePrivateField("liveArgumentSlots").GetValue(null);
            pins = NativePrivateField("livePins").GetValue(null);
            scanAttempted = NativePrivateField("liveScanAttempted").GetValue(null);
            scanInProgress = NativePrivateField("liveScanInProgress").GetValue(null);
            epoch = NativePrivateField("liveRegistryEpoch").GetValue(null);
            clientHandle = NativePrivateField("steamClientHandle").GetValue(null);
            lastWrappedClient = Native.LastWrappedClient;
            lastSteamPipe = Native.LastSteamPipe;
            lastSteamUser = Native.LastSteamUser;

            NativePrivateField("liveSlots").SetValue(null, liveSlots);
            NativePrivateField("liveArgumentSlots").SetValue(null, liveArgumentSlots);
            NativePrivateField("livePins").SetValue(null, livePins);
            NativePrivateField("liveScanAttempted").SetValue(null, true);
            NativePrivateField("liveScanInProgress").SetValue(null, 0);
            NativePrivateField("liveRegistryEpoch").SetValue(null, (long)epoch! + 1);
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

    static nint CreateInterface()
    {
        var vtable = (nint*)NativeMemory.AllocZeroed(128, (nuint)sizeof(nint));
        var instance = (nint*)NativeMemory.Alloc((nuint)sizeof(nint));
        *instance = (nint)vtable;
        return (nint)instance;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
    static nint OriginalCoopPassThrough(nint self) => 0x5A5A;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
    static int OriginalFailureReasonProbe(nint self, ulong handle) => 57;

    static void TestCoopInterfacePassThrough()
    {
        using var registry = new RegistryScope(new(), new(), new());
        string[] versions = ["SteamMatchMaking009", "SteamNetworkingSockets013"];
        foreach (var version in versions)
        {
            var original = CreateInterface();
            var originalTable = *(nint**)original;
            for (var slot = 0; slot < 64; ++slot)
            {
                originalTable[slot] = (nint)
                    (delegate* unmanaged[Thiscall]<nint, nint>)&OriginalCoopPassThrough;
            }

            var wrapped = Native.Wrap(original, version);
            Check(wrapped != 0 && wrapped != original, version + " is wrapped for pass-through");
            var table = *(nint**)wrapped;
            for (var slot = 0; slot < 64; ++slot)
            {
                Check(
                    ((delegate* unmanaged[Thiscall]<nint, nint>)table[slot])(wrapped) == 0x5A5A,
                    version + " slot " + slot + " forwards to the original"
                );
            }
        }
    }

    static void TestOlderUtilsFailureReason()
    {
        using var registry = new RegistryScope(new(), new(), new());
        (string Version, int Slot)[] versions =
        [
            ("SteamUtils002", 12),
            ("SteamUtils004", 12),
            ("SteamUtils005", 12),
            ("SteamUtils006", 12),
            ("SteamUtils007", 12),
            ("SteamUtils008", 12),
            ("SteamUtils009", 12),
            ("SteamUtils010", 12),
            ("SteamUtils011", 11),
        ];
        var localCall = Native.Runtime.Callbacks.Complete(123, [1]);
        try
        {
            foreach (var (version, slot) in versions)
            {
                var original = CreateInterface();
                (*(nint**)original)[slot] = (nint)
                    (delegate* unmanaged[Thiscall]<nint, ulong, int>)&OriginalFailureReasonProbe;
                var wrapped = Native.Wrap(original, version);
                Check(wrapped != 0 && wrapped != original, version + " is wrapped");
                var table = *(nint**)wrapped;
                Check(
                    ((delegate* unmanaged[Thiscall]<nint, ulong, int>)table[slot])(wrapped, localCall) == -1,
                    version + " local API call reports no API-call failure"
                );
                Check(
                    ((delegate* unmanaged[Thiscall]<nint, ulong, int>)table[slot])(
                        wrapped,
                        CallbackDispatcher.FirstOpaqueHandle
                    ) == 57,
                    version + " real-looking compact handle forwards to the original client"
                );
            }
        }
        finally
        {
            Native.Runtime.Callbacks.Forget(localCall);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
    static byte OriginalSubscribedWithExtra(nint self, nint extra) => 0x77;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
    static byte OriginalAchievementWithExtra(nint self, nint name, nint achieved, nint extra)
    {
        if (achieved != 0)
        {
            *(byte*)achieved = 0x5A;
        }

        return 0x66;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
    static nint OriginalSteamIdWithExtra(nint self, nint result, nint extra)
    {
        observedSteamIdExtra = extra;
        if (result != 0)
        {
            *(ulong*)result = 0x1122334455667788UL;
        }

        return result;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
    static void OriginalTrackWithExtra(nint self, ulong gameID, int eventCode, nint extraInfo, nint appended)
    {
        observedTrackGameId = gameID;
        observedTrackEvent = eventCode;
        observedTrackExtraInfo = extraInfo;
        observedTrackAppended = appended;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvThiscall)])]
    static byte OriginalFloatingGamepadWithExtra(
        nint self,
        int keyboardMode,
        int xPosition,
        int yPosition,
        int width,
        int height,
        nint appended
    )
    {
        observedFloatingKeyboardMode = keyboardMode;
        observedFloatingHeight = height;
        observedFloatingExtra = appended;
        return appended == (nint)0x6162 ? (byte)1 : (byte)0;
    }

    static void TestThunkDecoder()
    {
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
        fixed (byte* function = trackAppUsageEvent)
        {
            Check(
                Native.ReadThunkArgumentSlots32(function) == 4,
                "TrackAppUsageEvent thunk stack shape decodes to four words"
            );
        }
        fixed (byte* function = registerSaveAfterArguments)
        {
            Check(
                Native.ReadThunkArgumentSlots32(function) is null,
                "register save after argument preparation stays undecodable"
            );
        }
        fixed (byte* function = c7ThreeArguments)
        {
            var argumentWords = Native.ReadThunkArgumentSlots32(function) ?? -1;
            Check(
                argumentWords == 3,
                "C7 local store skips its full immediate and counts the three tail pushes"
            );
            var catalogWords = Native.GetEmulatedSlotX86ArgumentSlots("ISteamUserStats013", 5);
            var extraWords = argumentWords - catalogWords;
            var chosen = Native.GetX86TolerantEmulatedSlot("ISteamUserStats013", 5, extraWords);
            var wider = Native.GetX86TolerantEmulatedSlot("ISteamUserStats013", 5, extraWords + 1);
            Check(
                catalogWords == 2 && extraWords == 1 && chosen != 0 && wider != 0 && chosen != wider,
                "C7 argument count selects the matching x86 variant, not a wider one"
            );
        }
        fixed (byte* function = c7StackStore)
        {
            Check(
                Native.ReadThunkArgumentSlots32(function) == 1,
                "C7 stack store skips the SIB and displacement before its immediate"
            );
        }
        fixed (byte* function = c7WrongVariantTrap)
        {
            Check(
                Native.ReadThunkArgumentSlots32(function) == 1,
                "C7 decoding never treats the trailing immediate byte as another push"
            );
        }
        Check(
            Native.GetEmulatedSlotX86ArgumentSlots("ISteamUser023", 13) == 4
                && Native.GetEmulatedSlotX86ArgumentSlots("ISteamUser023", 2) == 1
                && Native.GetEmulatedSlotX86ArgumentSlots("ISteamUser023", 5) == 4
                && Native.GetEmulatedSlotX86ArgumentSlots("ISteamUGC021", 5) == 4,
            "generated x86 stack shapes include 64-bit and sret stack words"
        );
        Check(
            Native.GetX86TolerantEmulatedSlot("ISteamUser023", 2, 1) != 0
                && Native.GetX86TolerantEmulatedSlot("ISteamUser023", 5, 1) != 0,
            "the x86 build exposes a generated thiscall variant"
        );
    }

    static void TestRecoveredConstantWithExtraArgument()
    {
        using (new StrictAbiScope(null))
        using (
            var registry = new RegistryScope(
                new() { ["ISteamApps"] = new() { ["BIsSubscribed"] = 0 } },
                new() { ["ISteamApps"] = new() { ["BIsSubscribed"] = 1 } },
                new() { ["ISteamApps"] = "SteamApps010" }
            )
        )
        {
            var original = CreateInterface();
            (*(nint**)original)[0] = (nint)
                (delegate* unmanaged[Thiscall]<nint, nint, byte>)&OriginalSubscribedWithExtra;
            var wrapped = Native.Wrap(original, "STEAMAPPS_INTERFACE_VERSION010");
            Check(wrapped != 0 && wrapped != original, "newer Apps version wraps conservatively");
            var table = *(nint**)wrapped;
            Check(
                table[0] == ForwardingThunk(0),
                "default strict policy keeps the newer interface on pass-through"
            );
            var result = ((delegate* unmanaged[Thiscall]<nint, nint, byte>)table[0])(wrapped, (nint)0x4142);
            Check(result == 0x77, "pass-through reaches the original with its appended stack word");
        }

        using (new StrictAbiScope("0"))
        using (
            var registry = new RegistryScope(
                new() { ["ISteamApps"] = new() { ["BIsSubscribed"] = 0 } },
                new() { ["ISteamApps"] = new() { ["BIsSubscribed"] = 1 } },
                new() { ["ISteamApps"] = "SteamApps010" }
            )
        )
        {
            var original = CreateInterface();
            (*(nint**)original)[0] = (nint)
                (delegate* unmanaged[Thiscall]<nint, nint, byte>)&OriginalSubscribedWithExtra;
            var wrapped = Native.Wrap(original, "STEAMAPPS_INTERFACE_VERSION010");
            var table = *(nint**)wrapped;
            Check(
                table[0] != ForwardingThunk(0),
                "explicit opt-out mounts the argument-independent constant variant"
            );
            var result = ((delegate* unmanaged[Thiscall]<nint, nint, byte>)table[0])(wrapped, (nint)0x4142);
            Check(result == 1, "recovered constant variant ignores the appended stack word");
        }
    }

    static void TestRecoveredLocalWithExtraArgument()
    {
        using var strict = new StrictAbiScope("0");
        using var registry = new RegistryScope(
            new() { ["ISteamUserStats"] = new() { ["GetAchievement"] = 5 } },
            new() { ["ISteamUserStats"] = new() { ["GetAchievement"] = 3 } },
            new() { ["ISteamUserStats"] = "SteamUserStats014" }
        );
        var original = CreateInterface();
        (*(nint**)original)[5] = (nint)
            (delegate* unmanaged[Thiscall]<nint, nint, nint, nint, byte>)&OriginalAchievementWithExtra;
        var wrapped = Native.Wrap(original, "STEAMUSERSTATS_INTERFACE_VERSION014");
        Check(wrapped != 0 && wrapped != original, "newer UserStats version wraps conservatively");
        var table = *(nint**)wrapped;
        Check(
            table[5] == ForwardingThunk(5),
            "a pointer-reading local stays pass-through without a runtime slot proof"
        );
        var name = Marshal.StringToCoTaskMemUTF8("x86_runtime_probe");
        try
        {
            byte achieved = 1;
            var result = ((delegate* unmanaged[Thiscall]<nint, nint, nint, nint, byte>)table[5])(
                wrapped,
                name,
                (nint)(&achieved),
                (nint)0x5152
            );
            Check(result == 0x66, "the pointer-reading local never mounts and the original runs instead");
            Check(achieved == 0x5A, "the pass-through original receives the appended stack word unchanged");
        }
        finally
        {
            Marshal.FreeCoTaskMem(name);
        }
    }

    static void TestAdaptedSretWithExtraArgument()
    {
        using var strict = new StrictAbiScope("0");
        using var registry = new RegistryScope(
            new() { ["ISteamUser"] = new() { ["GetSteamID"] = 2 } },
            new() { ["ISteamUser"] = new() { ["GetSteamID"] = 2 } },
            new() { ["ISteamUser"] = "SteamUser024" }
        );
        var previousSteamId = Native.Runtime.SteamId;
        try
        {
            var original = CreateInterface();
            (*(nint**)original)[2] = (nint)
                (delegate* unmanaged[Thiscall]<nint, nint, nint, nint>)&OriginalSteamIdWithExtra;
            var wrapped = Native.Wrap(original, "SteamUser024");
            Check(wrapped != 0 && wrapped != original, "newer User version wraps conservatively");
            var table = *(nint**)wrapped;
            Check(
                table[2] == ForwardingThunk(2),
                "the sret adapted handler stays pass-through without a runtime slot proof"
            );
            Native.Runtime!.SteamId = 0;
            ulong steamId = 0;
            var extra = (nint)0x51525354;
            var returned = ((delegate* unmanaged[Thiscall]<nint, nint, nint, nint>)table[2])(
                wrapped,
                (nint)(&steamId),
                extra
            );
            Check(returned == (nint)(&steamId), "adapted sret variant returns the sret pointer");
            Check(steamId == 0x1122334455667788UL, "adapted sret variant forwards the original call");
            Check(observedSteamIdExtra == extra, "adapted variant forwards the appended stack word");
            Check(
                Native.Runtime.SteamId == 0,
                "the unmounted adapted handler does not write the runtime Steam ID"
            );
        }
        finally
        {
            Native.Runtime.SteamId = previousSteamId;
        }
    }

    static void TestTrackAppUsageEventWithExtraArgument()
    {
        using var strict = new StrictAbiScope("0");
        using var registry = new RegistryScope(
            new() { ["ISteamUser"] = new() { ["TrackAppUsageEvent"] = 5 } },
            new() { ["ISteamUser"] = new() { ["TrackAppUsageEvent"] = 5 } },
            new() { ["ISteamUser"] = "SteamUser024" }
        );
        var original = CreateInterface();
        (*(nint**)original)[5] = (nint)
            (delegate* unmanaged[Thiscall]<nint, ulong, int, nint, nint, void>)&OriginalTrackWithExtra;
        var wrapped = Native.Wrap(original, "SteamUser024");
        Check(wrapped != 0 && wrapped != original, "newer User version wraps conservatively");
        var table = *(nint**)wrapped;
        Check(
            Native.GetX86TolerantEmulatedSlot("ISteamUser023", 5, 1) != 0 && table[5] == ForwardingThunk(5),
            "the argument-reading TrackAppUsageEvent handler stays pass-through"
        );
        var extraInfo = Marshal.StringToCoTaskMemUTF8("x86_track_probe");
        try
        {
            const ulong gameId = 0x0123456789ABCDEFUL;
            var appended = (nint)0x6162;
            ((delegate* unmanaged[Thiscall]<nint, ulong, int, nint, nint, void>)table[5])(
                wrapped,
                gameId,
                7,
                extraInfo,
                appended
            );
            Check(observedTrackGameId == gameId, "TrackAppUsageEvent forwards CGameID by value");
            Check(observedTrackEvent == 7, "TrackAppUsageEvent forwards the event code");
            Check(observedTrackExtraInfo == extraInfo, "TrackAppUsageEvent forwards the extra info");
            Check(observedTrackAppended == appended, "TrackAppUsageEvent forwards the appended word");
        }
        finally
        {
            Marshal.FreeCoTaskMem(extraInfo);
        }
    }

    static void TestGenericForwarderWithExtraArgument()
    {
        using var strict = new StrictAbiScope("0");
        using var registry = new RegistryScope(
            new() { ["ISteamUtils"] = new() { ["ShowFloatingGamepadTextInput"] = 33 } },
            new() { ["ISteamUtils"] = new() { ["ShowFloatingGamepadTextInput"] = 6 } },
            new() { ["ISteamUtils"] = "SteamUtils012" }
        );
        var original = CreateInterface();
        (*(nint**)original)[33] = (nint)
            (delegate* unmanaged[Thiscall]<nint, int, int, int, int, int, nint, byte>)
                &OriginalFloatingGamepadWithExtra;
        var wrapped = Native.Wrap(original, "SteamUtils012");
        Check(wrapped != 0 && wrapped != original, "newer Utils version wraps with the live stack width");
        var table = *(nint**)wrapped;
        Check(
            Native.GetEmulatedSlotX86ArgumentSlots("ISteamUtils011", 33) == 5
                && Native.GetX86TolerantEmulatedSlot("ISteamUtils011", 33, 1) != 0,
            "the generic forwarder exposes its generated x86 variant for one appended word"
        );
        Check(
            table[33] != ForwardingThunk(33),
            "a generic forwarder mounts its generated x86 variant for appended arguments"
        );
        var appended = (nint)0x6162;
        var result = ((delegate* unmanaged[Thiscall]<nint, int, int, int, int, int, nint, byte>)table[33])(
            wrapped,
            7,
            1,
            2,
            3,
            4,
            appended
        );
        Check(result == 1, "the generic forwarder returns the original result");
        Check(
            observedFloatingKeyboardMode == 7 && observedFloatingHeight == 4,
            "the generic forwarder forwards catalog arguments"
        );
        Check(observedFloatingExtra == appended, "the generic forwarder forwards the appended stack word");
    }
}
