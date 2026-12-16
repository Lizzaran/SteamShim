using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SteamShim.Overlay;

internal static unsafe partial class Program
{
    // Match each ABI with a real unmanaged call. Assertions run after the call so
    // exceptions never cross the unmanaged boundary.
    private static int flatResult;
    private static byte legacyResult;
    private static int lastInit;
    private static bool receivedNullError;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Pipe() => 23;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Shutdown() { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Utils10() => 10;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Utils11() => 11;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Enabled(nint utils) => (byte)(utils == 11 ? 1 : 0);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Flat(byte* error)
    {
        lastInit = 3;
        receivedNullError = error == null;
        return flatResult;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Legacy()
    {
        lastInit = 1;
        return legacyResult;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Safe()
    {
        lastInit = 2;
        return legacyResult;
    }

    private static Dictionary<string, nint> Exports() =>
        new()
        {
            ["SteamAPI_GetHSteamPipe"] = (nint)(delegate* unmanaged[Cdecl]<int>)&Pipe,
            ["SteamAPI_Shutdown"] = (nint)(delegate* unmanaged[Cdecl]<void>)&Shutdown,
            ["SteamAPI_SteamUtils_v010"] = (nint)(delegate* unmanaged[Cdecl]<nint>)&Utils10,
            ["SteamAPI_ISteamUtils_IsOverlayEnabled"] = (nint)
                (delegate* unmanaged[Cdecl]<nint, byte>)&Enabled,
            ["SteamAPI_InitSafe"] = (nint)(delegate* unmanaged[Cdecl]<byte>)&Safe,
        };

    private static SteamClient Bind(Dictionary<string, nint> exports) =>
        new(name => exports.GetValueOrDefault(name));

    private static void CheckLegacySdk()
    {
        var exports = Exports();
        exports["SteamAPI_Init"] = (nint)(delegate* unmanaged[Cdecl]<byte>)&Legacy;
        var client = Bind(exports);
        Expect(client.CurrentPipe, 23);
        legacyResult = 1;
        Expect(client.Initialize(), OverlayResult.Ok);
        Expect(lastInit, 1);
        legacyResult = 0;
        Expect(client.Initialize(), OverlayResult.InitializationFailed);
        Expect(client.CheckOverlay(), OverlayResult.Ok);
    }

    private static void CheckTransitionSdk()
    {
        var client = Bind(Exports());
        legacyResult = 0;
        Expect(client.Initialize(), OverlayResult.InitializationFailed);
        legacyResult = 1;
        Expect(client.Initialize(), OverlayResult.Ok);
        Expect(lastInit, 2);
    }

    private static void CheckFlatSdk()
    {
        var exports = Exports();
        exports["SteamAPI_Init"] = (nint)(delegate* unmanaged[Cdecl]<byte>)&Legacy;
        exports["SteamAPI_InitFlat"] = (nint)(delegate* unmanaged[Cdecl]<byte*, int>)&Flat;
        Expect(Bind(exports).CheckOverlay(), OverlayResult.Ok);
        exports["SteamAPI_SteamUtils_v011"] = (nint)(delegate* unmanaged[Cdecl]<nint>)&Utils11;
        Expect(Bind(exports).CheckOverlay(), OverlayResult.Enabled);
        exports.Remove("SteamAPI_SteamUtils_v010");
        var client = Bind(exports);
        Expect(client.CheckOverlay(), OverlayResult.Enabled);
        OverlayResult[] expected =
        [
            OverlayResult.Ok,
            OverlayResult.InitializationFailed,
            OverlayResult.SteamNotRunning,
            OverlayResult.IncompatibleApi,
            OverlayResult.InitializationFailed,
        ];
        for (flatResult = 0; flatResult < expected.Length; flatResult++)
        {
            Expect(client.Initialize(), expected[flatResult]);
            Expect(lastInit, 3);
            Expect(receivedNullError, true);
        }
    }

    private static void CheckFutureSdk()
    {
        foreach (var suffix in new[] { "012", "017", "123", "999" })
        {
            var exports = Exports();
            exports.Remove("SteamAPI_SteamUtils_v010");
            exports["SteamAPI_SteamUtils_v" + suffix] = (nint)(delegate* unmanaged[Cdecl]<nint>)&Utils11;
            int lookups = 0;
            var client = new SteamClient(name =>
            {
                lookups++;
                return exports.GetValueOrDefault(name);
            });
            var bound = lookups;
            Expect(client.CheckOverlay(), OverlayResult.Enabled);
            Expect(client.CheckOverlay(), OverlayResult.Enabled);
            Expect(lookups, bound);
        }

        var mixed = Exports();
        mixed["SteamAPI_SteamUtils_v012"] = (nint)(delegate* unmanaged[Cdecl]<nint>)&Utils11;
        Expect(Bind(mixed).CheckOverlay(), OverlayResult.Ok);
    }

    private static void CheckQueryOnlySdk()
    {
        foreach (var missing in new[] { "SteamAPI_InitSafe", "SteamAPI_Shutdown" })
        {
            var exports = Exports();
            exports.Remove(missing);
            var client = Bind(exports);
            Expect(client.Initialize(), OverlayResult.IncompatibleApi);
            var session = new OverlaySession();
            Expect(session.CheckOverlay(() => client), OverlayResult.Ok);
            Expect(session.Stop(), OverlayResult.Ok);
        }
    }

    private static void CheckMissingOverlayMethod()
    {
        var exports = Exports();
        const string required = "SteamAPI_ISteamUtils_IsOverlayEnabled";
        exports.Remove(required);
        exports.Remove("SteamAPI_SteamUtils_v010");
        int getters = 0;
        try
        {
            _ = new SteamClient(name =>
            {
                if (name.StartsWith("SteamAPI_SteamUtils_v", StringComparison.Ordinal))
                {
                    getters++;
                }
                return exports.GetValueOrDefault(name);
            });
            throw new InvalidOperationException("Accepted SDK without an overlay status function.");
        }
        catch (EntryPointNotFoundException failure)
        {
            Expect(getters, 0);
            Expect(failure.Message, required);
        }
    }

    private static void CheckMissingExports()
    {
        foreach (
            var missing in new[]
            {
                "SteamAPI_GetHSteamPipe",
                "SteamAPI_SteamUtils_v010",
                "SteamAPI_ISteamUtils_IsOverlayEnabled",
            }
        )
        {
            var exports = Exports();
            exports["SteamAPI_SteamUtils_v12"] = (nint)(delegate* unmanaged[Cdecl]<nint>)&Utils11;
            exports["SteamAPI_SteamUtils_v012_extra"] = (nint)(delegate* unmanaged[Cdecl]<nint>)&Utils11;
            exports.Remove(missing);
            try
            {
                Bind(exports);
                throw new InvalidOperationException($"Unexpectedly accepted missing {missing}");
            }
            catch (EntryPointNotFoundException) { }
        }
    }
}
