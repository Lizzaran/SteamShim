using System.Runtime.InteropServices;

namespace SteamShim;

public static unsafe partial class Native
{
    private static bool overlayHostStarted;

    /// <summary>
    /// [Misc] Overlay=true: loads SteamShim.Overlay.dll from our own directory and
    /// starts the overlay session as soon as the game's steam_api is ready.
    /// The winmm proxy used to do this; the DLL's bootstrap contract expects a
    /// Windows thread outside DllMain, hence a background thread with a retry
    /// loop. Failure-tolerant: every problem is only logged.
    /// </summary>
    internal static void EnsureOverlayStarted()
    {
        lock (SynchronizationRoot)
        {
            if (overlayHostStarted || Runtime?.Configuration.Overlay != true)
            {
                return;
            }

            overlayHostStarted = true;
        }

        var thread = new Thread(OverlayWorker) { IsBackground = true, Name = "SteamShim overlay host" };
        thread.Start();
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
                return;
            }

            var previousRegistryBypass = bypassRegistryHooks;
            bypassRegistryHooks = true;
            nint overlayModule;
            try
            {
                overlayModule = LoadLibraryExW(overlayPath, 0, LoadWithAlteredSearchPath);
            }
            finally
            {
                bypassRegistryHooks = previousRegistryBypass;
            }

            if (overlayModule == 0)
            {
                DebugLog("Overlay: SteamShim.Overlay.dll could not be loaded - skipped.");
                return;
            }

            var startRenderer = (delegate* unmanaged[Cdecl]<int>)
                NativeLibrary.GetExport(overlayModule, "SteamShimOverlay_StartRenderer");
            var initialize = (delegate* unmanaged[Cdecl]<int>)
                NativeLibrary.GetExport(overlayModule, "SteamShimOverlay_Initialize");

            // Load the renderer IMMEDIATELY: GameOverlayRenderer64.dll must be
            // in the process before the game creates its D3D/Vulkan device,
            // otherwise it misses the Present hooks. Failure ( e.g. no Steam
            // installed ) is not fatal.
            var renderer = startRenderer();
            DebugLog($"Overlay: StartRenderer -> {renderer}.");

            // Initialize attaches to the game's ACTIVE steam_api; during
            // startup it is not ready yet, hence the short retry loop.
            for (int attempt = 0; attempt < 60; attempt++)
            {
                var result = initialize();
                if (result >= 0)
                {
                    DebugLog($"Overlay: session active (Initialize -> {result}).");
                    return;
                }

                Thread.Sleep(2000);
            }

            DebugLog("Overlay: steam_api did not become active within 2 minutes - giving up.");
        }
        catch (Exception error)
        {
            // The overlay is an add-on feature: never endanger the emulation.
            DebugLog($"Overlay: failed ({error.Message}) - continuing without overlay.");
        }
    }
}
