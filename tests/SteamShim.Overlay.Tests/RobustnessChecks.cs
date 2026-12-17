using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32;
using SteamShim.Overlay;

[assembly: DoNotParallelize]

[TestClass]
public sealed class OverlayTests
{
    public static IEnumerable<object[]> Scenarios() => Program.Cases.Keys.Select(key => new object[] { key });

    [TestMethod]
    [DynamicData(nameof(Scenarios))]
    public void Scenario(string name) => Program.Cases[name]();
}

internal static partial class Program
{
    private static void AddCompatibilityCases(Dictionary<string, Action> cases)
    {
        (string Label, string Root)[] roots =
        [
            ("DriveRoot", @"E:\"),
            ("Spaces", @"C:\Program Files (x86)\Steam"),
            ("Unicode", @"F:\Café\City 東\Games Ж"),
            ("TrailingSeparator", @"S:\Steam\"),
            ("LongPath", @"G:\" + string.Concat(Enumerable.Repeat(@"Games and Apps\", 21)) + "Steam"),
            ("Normalized", @"C:\Games\Old\..\Steam"),
        ];
        foreach (var (label, root) in roots)
        {
            foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
            {
                foreach (var x64 in new[] { false, true })
                {
                    cases.Add($"Install_{label}_{view}_Client{(x64 ? 64 : 32)}", () =>
                    {
                        var client = Path.GetFullPath(
                            Path.Combine(root, x64 ? "steamclient64.dll" : "steamclient.dll")
                        );
                        var renderer = Path.Combine(
                            Path.GetDirectoryName(client)!,
                            "GameOverlayRenderer64.dll"
                        );
                        int loads = 0;
                        bool Exists(string path) => path == client || path == renderer;
                        bool Load(string path)
                        {
                            loads++;
                            return path == renderer;
                        }

                        var result = OverlayInstallation.InspectRegistered(
                            x64 ? client : null,
                            x64 ? null : client,
                            current => current == view ? root : @"Z:\Other",
                            Exists,
                            Load
                        );
                        Expect(result, OverlayResult.Ok);
                        Expect(loads, 1);
                    });
                }
            }
        }

        foreach (
            var failure in new[]
            {
                OverlayResult.SteamNotRunning,
                OverlayResult.ClientPathMissing,
                OverlayResult.ClientPathInvalid,
                OverlayResult.RendererMissing,
                OverlayResult.RegistryAccessDenied,
            }
        )
        {
            foreach (
                var state in new[]
                {
                    "NoClient",
                    "Idle",
                    "Starting",
                    "Unavailable",
                    "Active",
                    "MissingExport",
                }
            )
            {
                cases.Add($"Host_{failure}_{state}", () =>
                {
                    var host = new TestClient
                    {
                        CurrentPipe = state == "Idle" ? 0 : 7,
                        Enabled = state != "Starting",
                        UtilitiesAvailable = state != "Unavailable",
                    };
                    ISteamClient? Discover() =>
                        state switch
                        {
                            "NoClient" => null,
                            "MissingExport" => throw new EntryPointNotFoundException(),
                            _ => host,
                        };
                    Expect(
                        OverlayInstallation.WithHostStatus(failure, Discover),
                        state == "Active" ? OverlayResult.Ok : failure
                    );
                    Expect(host.Starts + host.Stops, 0);
                });
            }
        }

        foreach (var owned in new[] { true, false })
        {
            foreach (
                var change in new[]
                {
                    "Reconnect",
                    "Disabled",
                    "Utilities",
                    "Disconnect",
                    "Standby",
                    "Restart",
                    "Repeat",
                    "Offline",
                }
            )
            {
                cases.Add($"Lifecycle_{(owned ? "Local" : "Host")}_{change}", () =>
                {
                    var s = new OverlaySession();
                    var steam = new TestClient { CurrentPipe = owned ? 0 : 17, Enabled = true };
                    Expect(s.Start(steam), OverlayResult.Ok);
                    var pipe = steam.CurrentPipe;
                    switch (change)
                    {
                        case "Reconnect":
                            steam.CurrentPipe = 19;
                            Expect(s.CheckOverlay(), OverlayResult.NotInitialized);
                            Expect(s.CheckOverlay(() => steam), OverlayResult.Enabled);
                            break;
                        case "Disabled":
                            steam.Enabled = false;
                            Expect(s.CheckOverlay(), OverlayResult.Ok);
                            steam.Enabled = true;
                            break;
                        case "Utilities":
                            steam.UtilitiesAvailable = false;
                            Expect(s.CheckOverlay(), OverlayResult.UtilitiesUnavailable);
                            steam.UtilitiesAvailable = true;
                            break;
                        case "Disconnect":
                            steam.CurrentPipe = 0;
                            Expect(s.CheckOverlay(), OverlayResult.NotInitialized);
                            steam.CurrentPipe = 23;
                            Expect(s.Start(steam), OverlayResult.Ok);
                            break;
                        case "Standby":
                            steam.CurrentPipe = 0;
                            Expect(s.CheckOverlay(() => steam), OverlayResult.NotInitialized);
                            steam.CurrentPipe = pipe;
                            Expect(s.CheckOverlay(() => steam), OverlayResult.Enabled);
                            break;
                        case "Restart":
                            Expect(s.Stop(), OverlayResult.Ok);
                            Expect(s.CheckOverlay(() => steam), OverlayResult.NotInitialized);
                            Expect(s.Start(steam), OverlayResult.Ok);
                            break;
                        case "Repeat":
                            for (var n = 0; n < 100; n++)
                            {
                                Expect(s.Start(steam), OverlayResult.Ok);
                            }

                            break;
                        case "Offline":
                            steam.CurrentPipe = 0;
                            steam.StartupResult = OverlayResult.SteamNotRunning;
                            Expect(s.Start(steam), OverlayResult.SteamNotRunning);
                            Expect(s.CheckOverlay(), OverlayResult.NotInitialized);
                            steam.StartupResult = OverlayResult.Ok;
                            Expect(s.Start(steam), OverlayResult.Ok);
                            break;
                    }

                    Expect(s.CheckOverlay(), OverlayResult.Enabled);
                    Expect(s.Stop(), OverlayResult.Ok);
                    Expect(s.CheckOverlay(() => steam), OverlayResult.NotInitialized);
                    int stops = change switch
                    {
                        "Reconnect" or "Disconnect" or "Standby" => 0,
                        "Offline" => 1,
                        "Restart" when owned => 2,
                        _ => owned ? 1 : 0,
                    };
                    Expect(steam.Stops, stops);
                });
            }
        }
    }

    private static void CheckMixedCalls()
    {
        var session = new OverlaySession();
        var client = new TestClient { Enabled = true };
        Parallel.For(0, 10000, new ParallelOptions { MaxDegreeOfParallelism = 8 }, index =>
        {
            switch (index % 3)
            {
                case 0:
                    Expect(session.Start(client), OverlayResult.Ok);
                    break;
                case 1:
                    Expect(
                        session.CheckOverlay() is OverlayResult.Enabled or OverlayResult.NotInitialized,
                        true
                    );
                    break;
                default:
                    Expect(session.Stop(), OverlayResult.Ok);
                    break;
            }
        });
        Expect(session.Stop(), OverlayResult.Ok);
        Expect(client.Starts > 0, true);
        Expect(client.Stops, client.Starts);
        Expect(client.CurrentPipe, 0);
    }

    private static void CheckTenThousandStarts()
    {
        var client = new TestClient();
        var session = new OverlaySession();
        for (int i = 1; i <= 10000; i++)
        {
            client.NewPipe = i;
            Expect(session.Start(client), OverlayResult.Ok);
            Expect(session.CheckOverlay(), OverlayResult.Ok);
            Expect(session.Stop(), OverlayResult.Ok);
        }

        Expect(client.Starts, 10000);
        Expect(client.Stops, client.Starts);
    }

    private static long MeasurePolling(OverlaySession session, int calls)
    {
        for (int i = 0; i < 2048; i++)
        {
            Expect(session.CheckOverlay(), OverlayResult.Enabled);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < calls; i++)
        {
            if (session.CheckOverlay() != OverlayResult.Enabled)
            {
                throw new InvalidOperationException("Status lost.");
            }
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static void CheckPollingAllocations()
    {
        var session = new OverlaySession();
        var client = new TestClient { Enabled = true };
        Expect(session.Start(client), OverlayResult.Ok);
        Expect(MeasurePolling(session, 100000), 0L);
        Expect(session.Stop(), OverlayResult.Ok);
    }

    private static long MeasureExportPolling(int calls)
    {
        for (int i = 0; i < 2048; i++)
        {
            _ = CallExportIsEnabled();
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < calls; i++)
        {
            _ = CallExportIsEnabled();
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static unsafe int CallExportIsEnabled() =>
        ((delegate* unmanaged[Cdecl]<int>)&OverlayExports.IsEnabled)();

    private static void CheckExportPollingAllocations()
    {
        // The public native export ( not just the internal session API ) must
        // stay allocation-free on repeated idle status polls ( OV-04 ).
        // Same guard as the idle check in DiagnosticsChecks: if the host has
        // an SDK loaded, this test must not bind/attach a real session.
        var module = SteamApiLocator.FindSteamApiModule();
        if (module != 0)
        {
            SteamApiLocator.ReleaseModule(module);
            return;
        }
        // The locator caches the Toolhelp discovery window; 20,000 idle polls
        // still prove the zero-allocation contract without a test that can
        // outlive the hang timeout ( R3-O-03 ).
        Expect(MeasureExportPolling(20000), 0L);
    }

    private static void CheckFailedPipeAfterStart()
    {
        var session = new OverlaySession();
        var client = new TestClient { ReadPipe = v => v == 0 ? 0 : throw new IOException("status") };
        try
        {
            session.Start(client);
            throw new InvalidOperationException("Expected read error");
        }
        catch (IOException) { }

        Expect(client.Stops, 1);
        Expect(client.Disposals, 1);
        Expect(session.CheckOverlay(), OverlayResult.NotInitialized);
    }

    private static void CheckFailedPipeOnStop()
    {
        var session = new OverlaySession();
        bool fail = false;
        var client = new TestClient { ReadPipe = v => fail ? throw new IOException("status") : v };
        Expect(session.Start(client), OverlayResult.Ok);
        fail = true;
        // A status read failure must not skip Shutdown of our own session.
        Expect(session.Stop(), OverlayResult.Ok);
        Expect(client.Stops, 1);
        Expect(client.Disposals, 1);

        fail = false;
        Expect(session.CheckOverlay(() => client), OverlayResult.NotInitialized);
        Expect(session.Stop(), OverlayResult.Ok);
        Expect(client.Stops, 1);
    }

    private static void CheckReentrantShutdown()
    {
        var session = new OverlaySession();
        var client = new TestClient { OnShutdown = () => Expect(session.Stop(), OverlayResult.Ok) };
        Expect(session.Start(client), OverlayResult.Ok);
        Expect(session.Stop(), OverlayResult.Ok);
        Expect(client.Stops, 1);
    }

    private static int RunBenchmark()
    {
        const int rounds = 7,
            calls = 100000;
        var session = new OverlaySession();
        var client = new TestClient { Enabled = true };
        Expect(session.Start(client), OverlayResult.Ok);
        var ns = new double[rounds];
        long bytes = 0;
        // Stabilize the JIT and exclude initialization and array creation from the measured loop.
        MeasurePolling(session, calls);
        long exportBytes = MeasureExportPolling(calls);
        var before = GC.CollectionCount(0);
        for (int i = 0; i < rounds; i++)
        {
            long start = Stopwatch.GetTimestamp();
            bytes += MeasurePolling(session, calls);
            ns[i] = Math.Round(Stopwatch.GetElapsedTime(start).TotalNanoseconds / (calls + 2048), 2);
        }

        var collections = GC.CollectionCount(0) - before;
        Expect(session.Stop(), OverlayResult.Ok);
        var results = new
        {
            mode = "offline-mock",
            calls,
            rounds,
            warmupPerRound = 2048,
            allocatedBytes = bytes,
            allocatedExportBytes = exportBytes,
            gen0Collections = collections,
            nanosecondsPerCall = ns,
            medianNanoseconds = ns.Order().ElementAt(rounds / 2),
        };
        Console.WriteLine(JsonSerializer.Serialize(results));
        return bytes == 0 && exportBytes == 0 ? 0 : 1;
    }
}
