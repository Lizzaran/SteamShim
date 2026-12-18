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

    [ModuleInitializer]
    internal static void PrepareProcess()
    {
        Environment.SetEnvironmentVariable("STEAMSHIM_DISABLE_SELF_BOOTSTRAP", "1");
        Environment.SetEnvironmentVariable("STEAMSHIM_QUIET", "1");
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
            "[Main]\nRealAppId=5472080\nFakeAppId=480\nBuildId=42\n[DLC]\n5473560=Supporter Pack\n[Interfaces]\nUtils=true\n[Storage]\nSchemaCache=schema.json"
        );
        var config = FixConfiguration.Load(iniPath);
        Native.Runtime = new FixRuntime(config, Path.Combine(root, "native"));
    }

    static FieldInfo NativePrivateField(string name) =>
        typeof(Native).GetField(name, BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(nameof(Native), name);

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
        using var registry = new RegistryScope(
            new() { ["ISteamApps"] = new() { ["BIsSubscribed"] = 0 } },
            new() { ["ISteamApps"] = new() { ["BIsSubscribed"] = 1 } },
            new() { ["ISteamApps"] = "SteamApps010" }
        );
        var original = CreateInterface();
        (*(nint**)original)[0] = (nint)
            (delegate* unmanaged[Thiscall]<nint, nint, byte>)&OriginalSubscribedWithExtra;
        var wrapped = Native.Wrap(original, "STEAMAPPS_INTERFACE_VERSION010");
        Check(wrapped != 0 && wrapped != original, "newer Apps version mounts an adapter");
        var table = *(nint**)wrapped;
        var result = ((delegate* unmanaged[Thiscall]<nint, nint, byte>)table[0])(wrapped, (nint)0x4142);
        Check(result == 1, "recovered constant variant ignores the appended stack word");
    }

    static void TestRecoveredLocalWithExtraArgument()
    {
        using var registry = new RegistryScope(
            new() { ["ISteamUserStats"] = new() { ["GetAchievement"] = 5 } },
            new() { ["ISteamUserStats"] = new() { ["GetAchievement"] = 3 } },
            new() { ["ISteamUserStats"] = "SteamUserStats014" }
        );
        var original = CreateInterface();
        (*(nint**)original)[5] = (nint)
            (delegate* unmanaged[Thiscall]<nint, nint, nint, nint, byte>)&OriginalAchievementWithExtra;
        var wrapped = Native.Wrap(original, "STEAMUSERSTATS_INTERFACE_VERSION014");
        Check(wrapped != 0 && wrapped != original, "newer UserStats version mounts an adapter");
        var table = *(nint**)wrapped;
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
            Check(result == 1, "recovered local variant returns the local result");
            Check(achieved == 0, "recovered local variant writes the local achievement state");
        }
        finally
        {
            Marshal.FreeCoTaskMem(name);
        }
    }

    static void TestAdaptedSretWithExtraArgument()
    {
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
            Check(wrapped != 0 && wrapped != original, "newer User version mounts an adapter");
            var table = *(nint**)wrapped;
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
            Check(Native.Runtime.SteamId == steamId, "adapted variant keeps the post-call runtime update");
        }
        finally
        {
            Native.Runtime.SteamId = previousSteamId;
        }
    }

    static void TestTrackAppUsageEventWithExtraArgument()
    {
        using var registry = new RegistryScope(
            new() { ["ISteamUser"] = new() { ["TrackAppUsageEvent"] = 5 } },
            new() { ["ISteamUser"] = new() { ["TrackAppUsageEvent"] = 5 } },
            new() { ["ISteamUser"] = "SteamUser024" }
        );
        var original = CreateInterface();
        (*(nint**)original)[5] = (nint)
            (delegate* unmanaged[Thiscall]<nint, ulong, int, nint, nint, void>)&OriginalTrackWithExtra;
        var wrapped = Native.Wrap(original, "SteamUser024");
        Check(wrapped != 0 && wrapped != original, "newer User version mounts TrackAppUsageEvent");
        var table = *(nint**)wrapped;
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
}
