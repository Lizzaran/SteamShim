using System.Runtime.InteropServices;
using System.Text;

namespace SteamShim;

public static unsafe partial class Native
{
    private static bool overlayHostStarted;
    private static readonly ManualResetEventSlim overlayPrepared = new(false);
    private const uint OverlayRuntimeInitializeOrdinal = 3;
    private const uint OverlayRuntimeIsEnabledOrdinal = 4;
    private const uint OverlayRuntimeSetAuthenticatedClientOrdinal = 5;
    private const uint OverlayRuntimeStartRendererOrdinal = 7;

    // Test seams: production never sets them. They let the overlay worker's
    // load/cloak/resolve ordering be exercised without a prepared overlay
    // image or touching the test host's loader lists.
    internal static Func<string, nint>? OverlayLibraryLoadOverride { get; set; }
    internal static Func<nint, uint, nint>? OverlayExportResolverOverride { get; set; }

    private static nint ResolveOverlayExport(nint module, uint ordinal)
    {
        nint address = OverlayExportResolverOverride is { } resolver
            ? resolver(module, ordinal)
            : GetProcAddressByOrdinal(module, (nint)ordinal);
        if (address == 0)
        {
            throw new EntryPointNotFoundException($"The overlay library does not expose ordinal {ordinal}.");
        }
        return address;
    }

    /// <summary>
    /// [Misc] Overlay=true: loads SteamShim.Overlay.dll from our own directory and
    /// starts the overlay session as soon as the game's steam_api is ready.
    /// The winmm proxy used to do this; the DLL's bootstrap contract expects a
    /// Windows thread outside DllMain, hence a background thread with a retry
    /// loop. Failure-tolerant: every problem is only logged.
    /// <paramref name="waitForPrepared"/> is true only for the explicit
    /// attach/bootstrap barrier ( it may wait up to 5 s for the overlay worker
    /// to load and cloak the library ). A caller that may hold the Windows
    /// loader lock ( CreateInterface from a DllMain-time thread, or an
    /// EnsureAttached path ) must pass false: the worker's LoadLibraryExW
    /// needs that lock, so waiting there would be an ABBA deadlock.
    /// </summary>
    internal static void EnsureOverlayStarted(bool waitForPrepared)
    {
        var start = false;
        lock (SynchronizationRoot)
        {
            if (!overlayHostStarted && Runtime?.Configuration.Overlay == true)
            {
                overlayHostStarted = true;
                start = true;
            }
        }

        if (start)
        {
            LoaderLockProbe?.Invoke("start-overlay");
            // Long-lived poller ( up to 2 minutes ) with its own stack: keep a
            // dedicated background thread instead of occupying a ThreadPool
            // worker. Do not give it a managed name/description.
            var thread = new Thread(OverlayWorker) { IsBackground = true };
            try
            {
                thread.Start();
            }
            catch (Exception error)
            {
                lock (SynchronizationRoot)
                {
                    overlayHostStarted = false;
                }
                DebugLog($"Overlay: host thread could not be started ({error.Message}).");
                RecordError(error);
                overlayPrepared.Set();
                return;
            }
        }

        // With HideModule the game must never see the overlay library either.
        // Wait (bounded) until it is loaded and cloaked so a direct launch
        // resumes the game only after both modules are invisible. This wait is
        // deliberately outside SynchronizationRoot and skipped by callers that
        // may hold the loader lock.
        if (
            waitForPrepared
            && overlayHostStarted
            && Runtime?.Configuration.HideModule == true
            && !WaitForOverlayPrepared()
        )
        {
            DebugLog("Overlay: library did not become ready within 5 s - continuing.");
        }
    }

    private static bool WaitForOverlayPrepared()
    {
        // The wait itself blocks for up to 5 s: only the explicit
        // attach/bootstrap barrier calls it, never a loader-lock path.
        LoaderLockProbe?.Invoke("overlay-wait");
        return overlayPrepared.Wait(5000);
    }

    /// <summary>
    /// Hides the overlay library when HideModule is active. This is its own
    /// cloak aspect: a failure is recorded ( debug log, SteamShim_LastError
    /// and the internal aspect status ) and swallowed, so the overlay session
    /// still starts and the main attach is unaffected. Only the overlay's
    /// visibility stays exposed in that case.
    /// </summary>
    internal static void CloakOverlayLibrary(nint overlayModule)
    {
        if (Runtime?.Configuration.HideModule != true)
        {
            return;
        }

        RunCloakAspect(CloakAspectOverlayPebHide, "overlay-peb-hide", () => HideModuleEntry(overlayModule));
        if ((CloakFailedAspects & CloakAspectOverlayPebHide) == 0)
        {
            DebugLog("Overlay: library cloaked (PEB unlink, headers kept for its runtime).");
        }
    }

    private static void OverlayWorker()
    {
        try
        {
            var directory = Path.GetDirectoryName(moduleFilePath);
            if (string.IsNullOrEmpty(directory))
            {
                DebugLog("Overlay: module directory could not be determined.");
                return;
            }

            var overlayPath = Path.Combine(directory, "SteamShim.Overlay.dll");
            if (!File.Exists(overlayPath))
            {
                DebugLog($"Overlay: '{overlayPath}' missing - skipped.");
                overlayPrepared.Set();
                return;
            }

            var previousRegistryBypass = bypassRegistryHooks;
            bypassRegistryHooks = true;
            nint overlayModule;
            try
            {
                LoaderLockProbe?.Invoke("overlay-load");
                overlayModule = OverlayLibraryLoadOverride is { } load
                    ? load(overlayPath)
                    : LoadLibraryExW(overlayPath, 0, LoadWithAlteredSearchPath);
            }
            finally
            {
                bypassRegistryHooks = previousRegistryBypass;
            }

            if (overlayModule == 0)
            {
                DebugLog("Overlay: SteamShim.Overlay.dll could not be loaded - skipped.");
                overlayPrepared.Set();
                return;
            }

            // Hide the overlay library immediately after load, before any
            // export is resolved: a missing mandatory ordinal fails the
            // session setup path, and the library must not stay visible in
            // the loader lists because of that later error. Only the PEB
            // entry is removed: its NativeAOT runtime ( and the game's module
            // scans ) keep the PE headers intact, while the PEB list is what
            // the game's module scan enumerates. The cloak is isolated: a
            // failed unlink is recorded per aspect and does not abort the
            // overlay session.
            CloakOverlayLibrary(overlayModule);

            var startRenderer = (delegate* unmanaged[Cdecl]<int>)ResolveOverlayExport(
                overlayModule,
                OverlayRuntimeStartRendererOrdinal
            );
            var initialize = (delegate* unmanaged[Cdecl]<int>)ResolveOverlayExport(
                overlayModule,
                OverlayRuntimeInitializeOrdinal
            );
            var isEnabled = (delegate* unmanaged[Cdecl]<int>)ResolveOverlayExport(
                overlayModule,
                OverlayRuntimeIsEnabledOrdinal
            );
            nint setAuthenticatedClient = GetProcAddressByOrdinal(
                overlayModule,
                (nint)OverlayRuntimeSetAuthenticatedClientOrdinal
            );
            if (setAuthenticatedClient == 0)
            {
                DebugLog(
                    "Overlay: library does not expose SetAuthenticatedClient (ordinal 5) - "
                        + "using the loaded-client fallback."
                );
            }

            // Native publishes the resolved original-client path in-process.
            // Push it explicitly before any Overlay export can authenticate
            // the loaded client; a direct Overlay consumer that never calls
            // the setter keeps the existing loaded-client/registry fallback.
            string pushedClientPath = "";
            void PublishAuthenticatedClientPath()
            {
                if (setAuthenticatedClient == 0)
                {
                    return;
                }

                var path = PublishedSteamClientPath;
                if (string.Equals(path, pushedClientPath, StringComparison.Ordinal))
                {
                    return;
                }

                pushedClientPath = path;
                int status;
                if (path.Length == 0)
                {
                    status = ((delegate* unmanaged[Cdecl]<nint, int, int>)setAuthenticatedClient)(0, 0);
                }
                else
                {
                    var bytes = Encoding.UTF8.GetBytes(path);
                    fixed (byte* text = bytes)
                    {
                        status = ((delegate* unmanaged[Cdecl]<nint, int, int>)setAuthenticatedClient)(
                            (nint)text,
                            bytes.Length
                        );
                    }
                }

                if (status != 0)
                {
                    DebugLog($"Overlay: authenticated client path was rejected ({status}).");
                }
            }

            // The loader waits for both modules to be hidden before it resumes
            // a directly launched game. Renderer and session setup continue
            // asynchronously; they may take as long as Steam needs.
            overlayPrepared.Set();

            // Load the renderer IMMEDIATELY: GameOverlayRenderer64.dll must be
            // in the process before the game creates its D3D/Vulkan device,
            // otherwise it misses the Present hooks. Failure ( e.g. no Steam
            // installed ) is not fatal. The overlay locates Steam through the
            // registry; let that lookup see the real client, not the shim's
            // own redirect.
            PublishAuthenticatedClientPath();
            bool previousBypass = bypassRegistryHooks;
            bypassRegistryHooks = true;
            int renderer;
            try
            {
                renderer = startRenderer();
            }
            finally
            {
                bypassRegistryHooks = previousBypass;
            }
            DebugLog($"Overlay: StartRenderer -> {renderer}.");

            // Initialize attaches to the game's ACTIVE steam_api; during
            // startup it is not ready yet, hence the retry loop. Probe first
            // and initialize only once the game owns a Steam pipe: calling
            // SteamAPI_InitFlat before that would open an overlay-owned session
            // and race the game's own initialization.
            for (int attempt = 0; attempt < 240; attempt++)
            {
                PublishAuthenticatedClientPath();
                int probe = isEnabled();
                if (probe == -9 || probe == -6)
                {
                    // NotInitialized / ApiNotLoaded: the game has not opened
                    // its Steam session yet.
                    Thread.Sleep(500);
                    continue;
                }

                PublishAuthenticatedClientPath();
                var result = initialize();
                if (result >= 0)
                {
                    DebugLog($"Overlay: session active (Initialize -> {result}).");
                    return;
                }

                Thread.Sleep(500);
            }

            DebugLog("Overlay: steam_api did not become active within 2 minutes - giving up.");
        }
        catch (Exception error)
        {
            // The overlay is an add-on feature: never endanger the emulation.
            DebugLog($"Overlay: failed ({error.Message}) - continuing without overlay.");
            overlayPrepared.Set();
        }
    }
}
