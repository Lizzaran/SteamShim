using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SteamShim;

public static unsafe partial class Native
{
    // Pinned ordinal of SteamShim_Initialize in the final x64 image
    // ( tools/internal/finalize_pe.py ). The x86 image keeps the export names; the
    // handle/path comparison and the name check still cover it.
    private const uint ShimInitializeOrdinal = 52;

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "GetProcAddress")]
    private static extern nint GetProcAddressByOrdinal(nint module, nint ordinal);

    /// <summary>
    /// True when <paramref name="module"/> is this shim: the already loaded
    /// module, or a copy of the same image loaded under another path. The
    /// historical <c>TryGetExport("SteamShim_Initialize")</c> guard no longer
    /// works for the final x64 image because the contract names are hidden;
    /// ordinal 52 ( pinned by finalize_pe ) points at this module's own
    /// Initialize body, which preserves the "Original steamclient required"
    /// protection without a marker name.
    /// </summary>
    private static bool IsOwnShimModule(nint module)
    {
        if (module == 0)
        {
            return false;
        }
        try
        {
            EnsureModule();
        }
        catch (Exception)
        {
            // Hosts that load this assembly as managed code ( the native test
            // host ) have no native shim module; the name/ordinal checks below
            // simply cannot identify one.
        }
        if (moduleHandle != 0 && module == moduleHandle)
        {
            return true;
        }
        // x86 ( names kept ) and any older image still expose the name.
        if (NativeLibrary.TryGetExport(module, "SteamShim_Initialize", out _))
        {
            return true;
        }
        if (moduleHandle == 0)
        {
            return false;
        }
        nint initialize = GetProcAddressByOrdinal(module, (nint)ShimInitializeOrdinal);
        if (initialize == 0)
        {
            return false;
        }
        nint ownInitialize = (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)&Initialize;
        return (long)(initialize - module) == (long)(ownInitialize - moduleHandle);
    }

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
        if (Volatile.Read(ref steamClientHandle) != 0)
        {
            return;
        }

        // LoadLibraryExW ( and the renderer preload below ) take the Windows
        // loader lock. SynchronizationRoot must never be held across them: a
        // DllMain thread that holds the loader lock may call Wrap/CreateInterface
        // and wait for this lock (  ABBA deadlock ). There is therefore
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
                if (IsOwnShimModule(clientModule))
                {
                    throw new IOException("Original steamclient required");
                }
            }
            catch
            {
                NativeLibrary.Free(clientModule);
                throw;
            }

            // Publish the loaded module's full path for the Overlay's client
            // witness check BEFORE the handle becomes visible. If another
            // loader wins the publication race, its
            // module is the authoritative client and its path replaces this
            // candidate below.
            PublishSteamClientPath(clientModule);

            // Publish the handle with one atomic exchange. Initialize uses the
            // same operation, so neither writer can erase a handle the other
            // published. The loser drops its own module reference
            // outside every lock.
            if (Interlocked.CompareExchange(ref steamClientHandle, clientModule, 0) != 0)
            {
                // Another thread won the race: release our extra reference and
                // make sure the channel names the module that was published.
                NativeLibrary.Free(clientModule);
                var publishedHandle = Volatile.Read(ref steamClientHandle);
                if (publishedHandle != 0)
                {
                    PublishSteamClientPath(publishedHandle);
                }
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

        if (Volatile.Read(ref steamClientHandle) != 0 && Runtime != null)
        {
            return;
        }

        // "attached" must mean Runtime/attach publication completed.
        // A loader-lock-constrained caller ( DllMain-time CreateInterface ) may
        // not wait for an attacher that needs the loader lock it holds; it
        // fails conservatively instead of receiving an unwrapped interface.
        // Every other caller waits for the publication barrier.
        var loaderLockSafe = !IsLoaderLockHeldByCurrentThread();
        if (!WaitForAttachSettlement(loaderLockSafe))
        {
            throw new IOException(
                "SteamShim attach is in progress on another thread; a loader-lock-constrained caller cannot wait for it."
            );
        }

        // The waited-for Initialize/attach may have published both values.
        if (Volatile.Read(ref steamClientHandle) != 0 && Runtime != null)
        {
            return;
        }

        var attach = EnsureAttachedInternal(loaderLockSafe);
        if (attach != AttachResult.Completed)
        {
            throw new IOException(
                attach == AttachResult.Deferred
                    ? "SteamShim attach is in progress on another thread; a loader-lock-constrained caller cannot wait for it."
                    : ReadLastError()
            );
        }

        if (Runtime == null)
        {
            throw new IOException("SteamShim attach did not publish the runtime.");
        }

        // The attach path may have loaded the client itself ( or a concurrent
        // loader may have published it while this caller waited ).
        if (Volatile.Read(ref steamClientHandle) != 0)
        {
            return;
        }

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
