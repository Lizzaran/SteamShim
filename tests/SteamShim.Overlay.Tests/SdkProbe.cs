using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SteamShim.Overlay;

internal static partial class Program
{
    // One previously verified Valve SDK per fresh test process. Run in an empty
    // directory or an isolated Steamworks sample directory. The DLL remains loaded until process exit.
    private static void ProbeSdk(string path, string expectedHash, bool sample)
    {
        if (
            !Path.IsPathFullyQualified(path)
            || !string.Equals(Path.GetFileName(path), "steam_api64.dll", StringComparison.OrdinalIgnoreCase)
            || SteamClient.FromLoadedApi() != null
            || (sample ? File.ReadAllText("steam_appid.txt").Trim() != "480" : File.Exists("steam_appid.txt"))
            || Environment.GetEnvironmentVariable("SteamAppId") != null
            || Environment.GetEnvironmentVariable("SteamGameId") != null
        )
        {
            throw new InvalidOperationException(
                "Use a fresh non-game process and an absolute steam_api64.dll path."
            );
        }

        using var locked = File.OpenRead(path);
        if (!SHA256.HashData(locked).AsSpan().SequenceEqual(Convert.FromHexString(expectedHash)))
        {
            throw new InvalidDataException("Unexpected API file digest.");
        }

        NativeLibrary.Load(path, typeof(Program).Assembly, DllImportSearchPath.System32);
        var client = SteamClient.FromLoadedApi() ?? throw new InvalidOperationException("SDK not found");
        Expect(client.CurrentPipe, 0);
        Expect(SteamClient.FromActiveApi(), null);
        var session = new OverlaySession();
        Expect(session.CheckOverlay(SteamClient.FromActiveApi), OverlayResult.NotInitialized);
        var result = session.Start(client);
        try
        {
            if (
                result
                is not (
                    OverlayResult.InitializationFailed
                    or OverlayResult.SteamNotRunning
                    or OverlayResult.Ok
                )
            )
            {
                throw new InvalidOperationException($"Unexpected SDK result {result}");
            }

            if (sample)
            {
                Expect(result, OverlayResult.Ok);
                var pipe = client.CurrentPipe;
                Expect(pipe != 0, true);
                var borrowed = new OverlaySession();
                Expect(
                    borrowed.CheckOverlay(SteamClient.FromActiveApi)
                        is OverlayResult.Ok
                            or OverlayResult.Enabled,
                    true
                );
                Expect(borrowed.Stop(), OverlayResult.Ok);
                Expect(client.CurrentPipe, pipe);
            }
            else
            {
                Expect(result != OverlayResult.Ok, true);
            }

            var status = session.CheckOverlay();
            if (result != OverlayResult.Ok)
            {
                Expect(status, OverlayResult.NotInitialized);
            }
            else if (status is not (OverlayResult.Enabled or OverlayResult.Ok))
            {
                throw new InvalidOperationException($"Unexpected overlay result {status}");
            }

            Console.WriteLine($"SDK: bound, init={result}, status={status}, borrowed={sample}");
        }
        finally
        {
            Expect(session.Stop(), OverlayResult.Ok);
            Expect(client.CurrentPipe, 0);
            Expect(SteamClient.FromActiveApi(), null);
        }
    }
}
