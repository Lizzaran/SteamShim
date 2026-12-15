using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SteamShim;

public static unsafe partial class Native
{
    /// <summary>
    /// Resolves the original steamclient robustly across all installation
    /// styles:
    /// 1. queried path or registry SteamClientDll64 ( x64/x86 view ),
    /// 2. SteamPath from HKCU ( both views ),
    /// 3. InstallPath from HKLM ( both views; even without HKCU keys ),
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

        if (!string.IsNullOrEmpty(steamPath))
        {
            yield return Path.Combine(steamPath.Replace('/', '\\'), "steamclient64.dll");
            yield return Path.Combine(steamPath.Replace('/', '\\'), "steamclient.dll");
        }

        // Default installation without any registry hint.
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrEmpty(programFilesX86))
        {
            yield return Path.Combine(programFilesX86, "Steam", "steamclient64.dll");
            yield return Path.Combine(programFilesX86, "Steam", "steamclient.dll");
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrEmpty(programFiles))
        {
            yield return Path.Combine(programFiles, "Steam", "steamclient64.dll");
        }
    }

    private static void LoadSteamClient(string steamClientPath)
    {
        lock (SynchronizationRoot)
        {
            if (steamClientHandle != 0)
            {
                return;
            }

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

                if (NativeLibrary.TryGetExport(clientModule, "SteamShim_Initialize", out _))
                {
                    throw new IOException("Original steamclient required");
                }

                steamClientHandle = clientModule;
                DebugLog("LoadSteamClient: original steamclient loaded.");
                if (GetModuleHandleW("GameOverlayRenderer64.dll") == 0)
                {
                    LoadLibraryExW(
                        Path.Combine(Path.GetDirectoryName(steamClientPath)!, "GameOverlayRenderer64.dll"),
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
    }

    private static void EnsureSteamClient()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows x64 required");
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
            using (var registry = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64))
            using (var steam = registry.OpenSubKey(@"Software\Valve\Steam"))
            {
                queried = steam?.GetValue("SteamClientDll64") as string;
            }

            FixConfiguration.ApplyEnvironment(Runtime!.Configuration.ConnectedEnvironment());
            LoadSteamClient(ResolveSteamClientPath(queried));
        }
        finally
        {
            bypassRegistryHooks = previousRegistryBypass;
        }
    }
}
