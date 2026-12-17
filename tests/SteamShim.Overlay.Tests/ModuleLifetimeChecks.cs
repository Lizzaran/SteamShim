using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SteamShim.Overlay;

internal static partial class Program
{
    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint FindLoadedModule(string name);

    private static void ProbeModuleLifetime(string path)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetFileName(path) != "steam_api64.dll")
        {
            throw new ArgumentException("Expected the absolute path of the local SDK lifetime fixture.");
        }
        Expect(FindLoadedModule("steam_api64.dll"), (nint)0);
        var binding = BindAfterHostRelease(path);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Expect(binding.IsAlive, false);
        Expect(FindLoadedModule("steam_api64.dll"), (nint)0);
        ProbeIdleBinding(path);
        ProbeFailedBinding(Path.Combine(Path.GetDirectoryName(path)!, "incomplete", "steam_api64.dll"));
        ProbeCandidateSelection(path);
        Console.WriteLine("PASS: SDK binding survives host unload and releases its module reference.");
    }

    private static string CreateFixtureDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "steamshim-overlay-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static string CopyModule(string directory, string name, string source)
    {
        var destination = Path.Combine(directory, name);
        File.Copy(source, destination);
        return destination;
    }

    private static unsafe void SetFixturePipe(nint module, int pipe)
    {
        var setPipe = (delegate* unmanaged[Cdecl]<int, void>)
            NativeLibrary.GetExport(module, "Fixture_SetPipe");
        setPipe(pipe);
    }

    private static void FreeModules(List<nint> modules)
    {
        foreach (var module in modules)
        {
            NativeLibrary.Free(module);
        }
        modules.Clear();
    }

    // R2-O-03/R2-O-05: real steam_api-shaped modules are loaded under
    // standard and renamed file names to prove that the fallback releases
    // every unhidden module reference and keeps searching past pipe 0.
    private static void ProbeCandidateSelection(string fixture)
    {
        var incomplete = Path.Combine(Path.GetDirectoryName(fixture)!, "incomplete", "steam_api64.dll");
        if (!File.Exists(incomplete))
        {
            throw new InvalidDataException($"Missing incomplete SDK fixture: {incomplete}");
        }

        // Inactive standard name, active renamed module: the renamed module
        // must win even though the first name match has pipe 0.
        {
            var directory = CreateFixtureDirectory();
            var modules = new List<nint>();
            try
            {
                var standard = NativeLibrary.Load(CopyModule(directory, "steam_api64.dll", fixture));
                modules.Add(standard);
                var renamed = NativeLibrary.Load(CopyModule(directory, "steam_api64_realm.dll", fixture));
                modules.Add(renamed);
                SetFixturePipe(standard, 0);
                SetFixturePipe(renamed, 17);
                // The locator caches Toolhelp results; a freshly loaded renamed
                // fixture must be discovered immediately after invalidation.
                SteamApiLocator.ResetDiscoveryCache();
                using (var client = SteamClient.FromActiveApi())
                {
                    Expect(client != null, true);
                    Expect(client!.CurrentPipe, 17);
                }
                // Initialize ( FromLoadedApi ) must prefer the active module
                // over an earlier inactive binding ( R2-O-02/R2-O-05 ).
                using (var loaded = SteamClient.FromLoadedApi())
                {
                    Expect(loaded != null, true);
                    Expect(loaded!.CurrentPipe, 17);
                }
            }
            finally
            {
                FreeModules(modules);
            }
            Expect(FindLoadedModule("steam_api64.dll"), (nint)0);
            Expect(FindLoadedModule("steam_api64_realm.dll"), (nint)0);
            Directory.Delete(directory, recursive: true);
        }

        // A decoy standard module plus two active alternatives: only the
        // selected module reference may be retained; the untouched renamed
        // candidate must not stay pinned.
        {
            var directory = CreateFixtureDirectory();
            var modules = new List<nint>();
            try
            {
                modules.Add(NativeLibrary.Load(CopyModule(directory, "steam_api64.dll", incomplete)));
                var active = NativeLibrary.Load(CopyModule(directory, "steam_api.dll", fixture));
                modules.Add(active);
                var renamed = NativeLibrary.Load(CopyModule(directory, "steam_api64_realm.dll", fixture));
                modules.Add(renamed);
                SetFixturePipe(active, 17);
                SetFixturePipe(renamed, 17);
                SteamApiLocator.ResetDiscoveryCache();
                using (var client = SteamClient.FromActiveApi())
                {
                    Expect(client != null, true);
                    Expect(client!.CurrentPipe, 17);
                }
            }
            finally
            {
                FreeModules(modules);
            }
            Expect(FindLoadedModule("steam_api64.dll"), (nint)0);
            Expect(FindLoadedModule("steam_api.dll"), (nint)0);
            Expect(FindLoadedModule("steam_api64_realm.dll"), (nint)0);
            Directory.Delete(directory, recursive: true);
        }

        // Incompatible first module plus a real inactive module: this is a
        // loaded SDK without a session, so the result is NotInitialized ( -9 )
        // rather than IncompatibleApi ( -7 ).
        {
            var directory = CreateFixtureDirectory();
            var modules = new List<nint>();
            try
            {
                modules.Add(NativeLibrary.Load(CopyModule(directory, "steam_api64.dll", incomplete)));
                var inactive = NativeLibrary.Load(CopyModule(directory, "steam_api64_realm.dll", fixture));
                modules.Add(inactive);
                SetFixturePipe(inactive, 0);
                SteamApiLocator.ResetDiscoveryCache();
                Expect(SteamClient.FromActiveApi(), null);
                var mapped = OverlayExports.Invoke(
                    static () =>
                    {
                        var found = SteamClient.FromActiveApi();
                        var session = new OverlaySession();
                        return session.CheckOverlay(() => found);
                    },
                    "IsEnabled"
                );
                Expect(mapped, (int)OverlayResult.NotInitialized);
            }
            finally
            {
                FreeModules(modules);
            }
            Expect(FindLoadedModule("steam_api64.dll"), (nint)0);
            Expect(FindLoadedModule("steam_api64_realm.dll"), (nint)0);
            Directory.Delete(directory, recursive: true);
        }

        // All candidates incompatible: only then is the API incompatible ( -7 ).
        {
            var directory = CreateFixtureDirectory();
            var modules = new List<nint>();
            try
            {
                modules.Add(NativeLibrary.Load(CopyModule(directory, "steam_api64.dll", incomplete)));
                modules.Add(NativeLibrary.Load(CopyModule(directory, "steam_api64_realm.dll", incomplete)));
                SteamApiLocator.ResetDiscoveryCache();
                try
                {
                    _ = SteamClient.FromActiveApi();
                    throw new InvalidOperationException("Expected incompatible candidates.");
                }
                catch (EntryPointNotFoundException) { }
                var mapped = OverlayExports.Invoke(
                    static () =>
                    {
                        _ = SteamClient.FromActiveApi();
                        return OverlayResult.Ok;
                    },
                    "IsEnabled"
                );
                Expect(mapped, (int)OverlayResult.IncompatibleApi);
            }
            finally
            {
                FreeModules(modules);
            }
            Expect(FindLoadedModule("steam_api64.dll"), (nint)0);
            Expect(FindLoadedModule("steam_api64_realm.dll"), (nint)0);
            Directory.Delete(directory, recursive: true);
        }
    }

    private static unsafe void ProbeIdleBinding(string path)
    {
        var module = NativeLibrary.Load(path);
        try
        {
            var setPipe = (delegate* unmanaged[Cdecl]<int, void>)
                NativeLibrary.GetExport(module, "Fixture_SetPipe");
            setPipe(0);
            for (int i = 0; i < 2048; i++)
            {
                Expect(SteamClient.FromActiveApi(), null);
            }
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10000; i++)
            {
                if (SteamClient.FromActiveApi() != null)
                {
                    throw new InvalidOperationException("Idle SDK must not create a client.");
                }
            }
            Expect(GC.GetAllocatedBytesForCurrentThread() - before, 0L);
            // The idle classification of a normal SDK must not build the
            // 990-name table; its versioned getter is found directly ( R3-O-03 ).
            Expect(SteamClient.UtilitiesTableBuilds, 0);
        }
        finally
        {
            NativeLibrary.Free(module);
        }
        Expect(FindLoadedModule("steam_api64.dll"), (nint)0);
    }

    private static void ProbeFailedBinding(string path)
    {
        var module = NativeLibrary.Load(path);
        try
        {
            try
            {
                SteamClient.FromLoadedApi();
                throw new InvalidOperationException("Expected missing SDK exports.");
            }
            catch (EntryPointNotFoundException) { }
        }
        finally
        {
            NativeLibrary.Free(module);
        }
        Expect(FindLoadedModule("steam_api64.dll"), (nint)0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference BindAfterHostRelease(string path)
    {
        var module = NativeLibrary.Load(path);
        SteamClient? client;
        try
        {
            client = SteamClient.FromActiveApi();
            Expect(client != null, true);
        }
        finally
        {
            NativeLibrary.Free(module);
        }

        // Check the handle before invoking any saved pointer: the old binding
        // fails this assertion without executing code from an unloaded module.
        Expect(FindLoadedModule("steam_api64.dll"), module);
        Expect(client!.CurrentPipe, 17);
        Expect(client.CheckOverlay(), OverlayResult.Enabled);
        var weak = new WeakReference(client);
        GC.KeepAlive(client);
        return weak;
    }
}
