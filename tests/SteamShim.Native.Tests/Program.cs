using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SteamShim;

unsafe partial class Program
{
    // Test host only: keep the native module's self-bootstrap worker from
    // waking up after its grace period while the suite is exercising attach
    // and live-registry races. The tests initialize Native explicitly.
    [ModuleInitializer]
    internal static void DisableSelfBootstrapForTests()
    {
        Environment.SetEnvironmentVariable("STEAMSHIM_DISABLE_SELF_BOOTSTRAP", "1");
        Native.SteamConnectionFailureOverride = _ => { };
    }

    sealed class FakeWelcome : IWelcomePlatform
    {
        public int Shown;

        public void ShowWelcome() => Shown++;
    }

    static nint expectedSelf;
    static nint expectedTrackSelf;
    static nint observedTrackSelf;
    static nint observedTrackGameIdPointer;
    static ulong observedTrackGameIdValue;
    static int observedTrackEventCode;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static byte OriginalBool(nint self) => self == expectedSelf ? (byte)1 : (byte)0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static nint OriginalSteamId(nint self, nint result)
    {
        *(ulong*)result = self == expectedSelf ? 0x0110000100001234UL : 0UL;
        return result;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OriginalTrackUsage(nint self, nint gameId, int eventCode, nint extraInfo)
    {
        observedTrackSelf = self;
        observedTrackGameIdPointer = gameId;
        observedTrackGameIdValue = gameId == 0 ? 0UL : *(ulong*)gameId;
        observedTrackEventCode = eventCode;
        if (gameId != 0)
        {
            *(ulong*)gameId = 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static byte OriginalFriendGame(nint self, ulong friend, nint info)
    {
        *(ulong*)info = 480;
        return self == expectedSelf ? (byte)1 : (byte)0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static byte OriginalUgcResult(nint self, ulong handle, uint index, nint details) => 42;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int OriginalAppData(nint self, uint appId, nint key, nint value, int capacity)
    {
        if (value == 0 || capacity <= 0)
        {
            return 0;
        }
        byte[] text = "steamshim"u8.ToArray();
        Marshal.Copy(text, 0, value, text.Length);
        return 64;
    }

    static nint Utf8(string text) => Marshal.StringToCoTaskMemUTF8(text);

    static int Main(string[] args)
    {
        // The native runtime initialized below would show its one-time welcome
        // dialog - automated test runs stay invisible.
        Environment.SetEnvironmentVariable("STEAMSHIM_QUIET", "1");
        var root = Path.GetFullPath(args.Length > 0 ? args[0] : "artifacts/work/tests");
        WriteLocalFixtures(root);
        var iniPath = Path.Combine(root, "SteamShim.ini");
        File.WriteAllText(
            iniPath,
            "[Main]\nRealAppId=70\nFakeAppId=480\nBuildId=42\n[DLC]\n110902=Test DLC\n[Interfaces]\nUtils=true\n[Storage]\nSchemaCache=schema.json"
        );
        var config = FixConfiguration.Load(iniPath);
        TestConfigurationAndGuard(config, iniPath);
        TestTickets();
        TestNativeInterfaces(root, iniPath, config);
        TestNativeInterfaceRegressions();
        TestNativeRuntimeRegressions();
        TestNativeAbiAndAttachChecks();
        TestSteamConnectionChecks();
        TestX86ThunkArgumentEvidence();
        TestNativeLoaderLockChecks();
        TestHideModulePolicies();
        TestCloakFailureIsolation();
        TestModuleLifetimeAndRedirectBalance();
        TestOverlayCloakBeforeExportResolution();
        TestRedirectHookRetirement();
        TestRedirectHookRetirementAcrossThreads();
        TestRedirectHookRetirementFailurePathsReleaseGate();
        TestNativeOptionEnv();
        Console.WriteLine($"PASS: {checks} checks (configuration, tickets and native ABI)");
        return 0;
    }
}
