using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SteamShim;

public static unsafe partial class Native
{
    /// <summary>
    /// Resolves the original steamclient robustly across all installation
    /// styles:
    /// 1. queried path or registry value ( name follows the process
    ///    bitness: SteamClientDll64 / SteamClientDll ),
    /// 2. SteamPath from HKCU,
    /// 3. InstallPath from HKLM ( both views - only HKLM is redirected
    ///    under WOW64; the HKCU\Software view switch is a no-op kept for
    ///    symmetry ),
    /// 4. default path ProgramFiles(x86)\Steam.
    /// Machines with a half-registered or entirely unregistered Steam keep
    /// working this way.
    /// </summary>
    private static string ResolveSteamClientPath(string? queried)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows required");
        }

        if (!string.IsNullOrEmpty(queried) && File.Exists(queried))
        {
            return queried;
        }

        string? steamPath = null;
        var previousRegistryBypass = bypassRegistryHooks;
        bypassRegistryHooks = true;
        try
        {
            steamPath = ReadSteamPathFromRegistry();
        }
        finally
        {
            bypassRegistryHooks = previousRegistryBypass;
        }

        foreach (string candidate in SteamClientCandidates(steamPath))
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new IOException("Steam installation not found (registry and default paths checked)");
    }

    private static string? ReadSteamPathFromRegistry()
    {
        // The shim is a pure Windows module; the guard keeps CA1416 quiet.
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        // Prefer HKCU ( regular installation ), then HKLM ( per-machine /
        // service ), in both registry views each, because Steam knows 32/64-bit
        // installation patterns.
        foreach (RegistryHive hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var steam = baseKey.OpenSubKey(@"Software\Valve\Steam");
                    var value =
                        steam?.GetValue(hive == RegistryHive.CurrentUser ? "SteamPath" : "InstallPath")
                        as string;
                    if (!string.IsNullOrEmpty(value))
                    {
                        return value;
                    }
                }
                catch
                {
                    // A missing or locked view must not abort the search.
                }
            }
        }

        return null;
    }

    private static IEnumerable<string> SteamClientCandidates(string? steamPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            yield break;
        }

        // A steamclient of the wrong bitness can never load ( ERROR_BAD_EXE_FORMAT ):
        // order the pair by the PROCESS bitness so the fallback prefers the
        // loadable file even on machines that only carry one of them.
        var preferred = Environment.Is64BitProcess ? "steamclient64.dll" : "steamclient.dll";
        var secondary = Environment.Is64BitProcess ? "steamclient.dll" : "steamclient64.dll";
        if (!string.IsNullOrEmpty(steamPath))
        {
            yield return Path.Combine(steamPath.Replace('/', '\\'), preferred);
            yield return Path.Combine(steamPath.Replace('/', '\\'), secondary);
        }

        // Default installation without any registry hint.
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrEmpty(programFilesX86))
        {
            yield return Path.Combine(programFilesX86, "Steam", preferred);
            yield return Path.Combine(programFilesX86, "Steam", secondary);
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrEmpty(programFiles))
        {
            yield return Path.Combine(programFiles, "Steam", preferred);
            yield return Path.Combine(programFiles, "Steam", secondary);
        }
    }

    private static void LoadSteamClient(string steamClientPath)
    {
        if (steamClientHandle != 0)
        {
            return;
        }

        // LoadLibraryExW ( and the renderer preload below ) take the Windows
        // loader lock. SynchronizationRoot must never be held across them: a
        // DllMain thread that holds the loader lock may call Wrap/CreateInterface
        // and wait for this lock ( R3-N-02 ABBA deadlock ). There is therefore
        // no lock around the load itself. Concurrent callers may both load the
        // same module ( the loader reference-counts it ); only the first
        // publisher keeps its handle, the others drop their extra reference.
        LoaderLockProbe?.Invoke("load-steamclient");
        DebugLog($"LoadSteamClient: '{steamClientPath}'");
        var previousRegistryBypass = bypassRegistryHooks;
        bypassRegistryHooks = true;
        try
        {
            var clientModule = LoadLibraryExW(steamClientPath, 0, LoadWithAlteredSearchPath);
            if (clientModule == 0)
            {
                throw new IOException(
                    "Failed to load original steamclient",
                    Marshal.GetExceptionForHR(Marshal.GetHRForLastWin32Error())
                );
            }

            try
            {
                if (NativeLibrary.TryGetExport(clientModule, "SteamShim_Initialize", out _))
                {
                    throw new IOException("Original steamclient required");
                }
            }
            catch
            {
                NativeLibrary.Free(clientModule);
                throw;
            }

            var published = false;
            lock (SynchronizationRoot)
            {
                if (steamClientHandle == 0)
                {
                    steamClientHandle = clientModule;
                    published = true;
                }
            }

            if (!published)
            {
                // Another thread won the race: release our extra reference.
                NativeLibrary.Free(clientModule);
                return;
            }

            DebugLog("LoadSteamClient: original steamclient loaded.");
            // Steam ships the overlay renderer per architecture side by
            // side; a 32-bit process must preload the 32-bit renderer.
            var rendererName = Environment.Is64BitProcess
                ? "GameOverlayRenderer64.dll"
                : "GameOverlayRenderer.dll";
            if (GetModuleHandleW(rendererName) == 0)
            {
                LoaderLockProbe?.Invoke("load-overlay-renderer");
                LoadLibraryExW(
                    Path.Combine(Path.GetDirectoryName(steamClientPath)!, rendererName),
                    0,
                    LoadWithAlteredSearchPath
                );
            }
        }
        finally
        {
            bypassRegistryHooks = previousRegistryBypass;
        }
    }

    private static void EnsureSteamClient()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows (x64 or x86) required");
        }

        if (steamClientHandle != 0)
        {
            return;
        }

        EnsureModule();
        EnsureAttached();
        var previousRegistryBypass = bypassRegistryHooks;
        bypassRegistryHooks = true;
        try
        {
            string? queried;
            // The VALUE NAME follows the process bitness - that is the
            // effective part: an x86 process asks for the 32-bit client.
            // ( HKCU\Software is not redirected under WOW64, so the view
            // switch here is a no-op; kept for symmetry with the HKLM
            // resolution below. )
            using (
                var registry = RegistryKey.OpenBaseKey(
                    RegistryHive.CurrentUser,
                    Environment.Is64BitProcess ? RegistryView.Registry64 : RegistryView.Registry32
                )
            )
            using (var steam = registry.OpenSubKey(@"Software\Valve\Steam"))
            {
                queried =
                    steam?.GetValue(Environment.Is64BitProcess ? "SteamClientDll64" : "SteamClientDll")
                    as string;
            }

            // EnsureAttached may have skipped waiting for another thread's
            // in-progress attach ( a DllMain-time caller must not block on the
            // loader lock ). The runtime can therefore still be null for a
            // moment; load the client regardless and skip the environment
            // rewrite, which only the published runtime can describe.
            if (Runtime is { } runtime)
            {
                FixConfiguration.ApplyEnvironment(runtime.Configuration.ConnectedEnvironment());
            }
            LoadSteamClient(ResolveSteamClientPath(queried));
        }
        finally
        {
            bypassRegistryHooks = previousRegistryBypass;
        }
    }
}
