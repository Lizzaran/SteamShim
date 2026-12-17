using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;

namespace SteamShim.Overlay;

internal static partial class OverlayInstallation
{
    private const string ActiveProcessKey = @"Software\Valve\Steam\ActiveProcess";
    private const string ClientPathValue = "SteamClientDll";
    private const string ClientFileName = "steamclient.dll";
    private const string ClientFileName64 = "steamclient64.dll";

    // Steam ships the overlay renderer per architecture side by side
    // ( GameOverlayRenderer64.dll / GameOverlayRenderer.dll ). A 32-bit
    // process must load the 32-bit renderer - requesting the 64-bit one
    // fails at load time and leaves the x86 overlay unusable.
    private static string RendererName =>
        Environment.Is64BitProcess ? "GameOverlayRenderer64.dll" : "GameOverlayRenderer.dll";

    private const string InstallKey = @"SOFTWARE\Valve\Steam";
    private const uint SearchDllLoadDir = 0x100;
    private const uint SearchSystem32 = 0x800;
    private static readonly Lock Gate = new();
    private static nint renderer;

    [LibraryImport(
        "kernel32.dll",
        EntryPoint = "LoadLibraryExW",
        SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16
    )]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint LoadLibrary(string path, nint file, uint flags);

    internal static OverlayResult Check() => WithHostStatus(Inspect(start: false), SteamClient.FromActiveApi);

    // Steam can provide its own overlay from a different layout. A positive
    // Steamworks status is sufficient for diagnostics. Never start Steam here.
    internal static OverlayResult WithHostStatus(OverlayResult location, Func<ISteamClient?> findHost)
    {
        if (location == OverlayResult.Ok)
        {
            return location;
        }

        try
        {
            var host = findHost();
            if (host == null)
            {
                return location;
            }
            try
            {
                return host.CurrentPipe != 0 && host.CheckOverlay() == OverlayResult.Enabled
                    ? OverlayResult.Ok
                    : location;
            }
            finally
            {
                host.Dispose();
            }
        }
        catch (EntryPointNotFoundException)
        {
            return location;
        }
    }

    internal static OverlayResult StartRenderer()
    {
        lock (Gate)
        {
            return renderer != 0 ? OverlayResult.Ok : Inspect(start: true);
        }
    }

    private static OverlayResult Inspect(bool start)
    {
        try
        {
            using var activeProcess = Registry.CurrentUser.OpenSubKey(ActiveProcessKey, writable: false);
            if (activeProcess is null)
            {
                return OverlayResult.SteamNotRunning;
            }

            var active64 = ReadPath(activeProcess, "SteamClientDll64");
            var active32 = ReadPath(activeProcess, ClientPathValue);
            // The native registry hooks answer SteamClientDll* with the shim's
            // own module path. Do not depend on a thread-static hook bypass:
            // derive the client from the (unredirected) install directory and
            // keep all path validation rules in place.
            var redirected = IsShimRedirect(active64) || IsShimRedirect(active32);
            if (IsShimRedirect(active64))
            {
                active64 = null;
            }
            if (IsShimRedirect(active32))
            {
                active32 = null;
            }
            if (redirected && active64 is null && active32 is null)
            {
                return InspectInstallDirectory(InstallPath, File.Exists, start ? LoadRenderer : null);
            }
            return InspectRegistered(
                active64,
                active32,
                InstallPath,
                File.Exists,
                start ? LoadRenderer : null
            );
        }
        catch (Exception error) when (error is UnauthorizedAccessException or SecurityException)
        {
            return OverlayResult.RegistryAccessDenied;
        }
    }

    private static string? ReadPath(RegistryKey key, string name)
    {
        var path = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        return string.IsNullOrWhiteSpace(path) ? null : path;
    }

    private static string? InstallPath(RegistryView view)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
        using var steam = machine.OpenSubKey(InstallKey, writable: false);
        return steam == null ? null : ReadPath(steam, "InstallPath");
    }

    private static bool IsShimRedirect(string? path) =>
        !string.IsNullOrWhiteSpace(path)
        && Path.GetFileName(path).Equals("SteamShim.dll", StringComparison.OrdinalIgnoreCase);

    // The redirection replaces the ActiveProcess client path with the shim
    // module, so the real installation directory is the only available source
    // for locating steamclient*.dll. The same local-path, existence and
    // renderer checks as the registry path apply.
    internal static OverlayResult InspectInstallDirectory(
        Func<RegistryView, string?> installPath,
        Func<string, bool> exists,
        Func<string, bool>? load = null
    )
    {
        bool denied = false;
        string? Read(RegistryView view)
        {
            try
            {
                return installPath(view);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or SecurityException)
            {
                denied = true;
                return null;
            }
        }

        var directories = new[] { Read(RegistryView.Registry32), Read(RegistryView.Registry64) };
        var failure = denied ? OverlayResult.RegistryAccessDenied : OverlayResult.ClientPathMissing;
        var clientName = Environment.Is64BitProcess ? ClientFileName64 : ClientFileName;
        foreach (var directory in directories)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }
            var active = Path.Combine(directory, clientName);
            var result = InspectInstallation(active, directory, exists, load);
            if (result == OverlayResult.ClientPathInvalid)
            {
                if (!denied)
                {
                    failure = result;
                }
                continue;
            }
            if (result != OverlayResult.ClientPathMissing)
            {
                return result;
            }
        }
        return failure;
    }

    // The two registry views can be stale independently after moving Steam.
    // A denied secondary view must not invalidate a matching installation.
    internal static OverlayResult InspectRegistered(
        string? active64,
        string? active32,
        Func<RegistryView, string?> installPath,
        Func<string, bool> exists,
        Func<string, bool>? load = null
    )
    {
        if (string.IsNullOrWhiteSpace(active64) && string.IsNullOrWhiteSpace(active32))
        {
            return OverlayResult.ClientPathMissing;
        }

        bool denied = false;
        string? Read(RegistryView view)
        {
            try
            {
                return installPath(view);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or SecurityException)
            {
                denied = true;
                return null;
            }
        }

        var directories = new[] { Read(RegistryView.Registry32), Read(RegistryView.Registry64) };
        var failure = denied ? OverlayResult.RegistryAccessDenied : OverlayResult.ClientPathMissing;
        foreach (var active in new[] { active64, active32 })
        {
            if (string.IsNullOrWhiteSpace(active))
            {
                continue;
            }

            foreach (var directory in directories)
            {
                var result = InspectInstallation(active, directory, exists, load);
                if (result == OverlayResult.ClientPathInvalid)
                {
                    if (!denied)
                    {
                        failure = result;
                    }
                    continue;
                }

                // Once the active client is identified, never mix it with an
                // older installation even when the renderer is missing or fails.
                if (result != OverlayResult.ClientPathMissing)
                {
                    return result;
                }
            }
        }

        return failure;
    }

    private static bool LoadRenderer(string path)
    {
        // Keep one reference for the host's lifetime, even if Steam loaded it first.
        renderer = LoadLibrary(path, 0, SearchDllLoadDir | SearchSystem32);
        if (renderer == 0)
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        }
        return true;
    }

    internal static OverlayResult InspectInstallation(
        string? activeClient,
        string? installDirectory,
        Func<string, bool> exists,
        Func<string, bool>? load = null
    )
    {
        if (string.IsNullOrWhiteSpace(activeClient) || string.IsNullOrWhiteSpace(installDirectory))
        {
            return OverlayResult.ClientPathMissing;
        }

        if (!IsClientFile(activeClient) || !IsLocalPath(installDirectory))
        {
            return OverlayResult.ClientPathInvalid;
        }

        string fullClientPath;
        string fullActivePath;
        try
        {
            fullClientPath = Path.GetFullPath(Path.Combine(installDirectory, Path.GetFileName(activeClient)));
            fullActivePath = Path.GetFullPath(activeClient);
        }
        catch (Exception error)
            when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // A malformed registry view must not hide a valid installation in
            // the other view. No file probe or renderer load has happened yet.
            return OverlayResult.ClientPathInvalid;
        }

        if (
            !fullClientPath.Equals(fullActivePath, StringComparison.OrdinalIgnoreCase)
            || !exists(fullClientPath)
        )
        {
            return OverlayResult.ClientPathInvalid;
        }

        var path = Path.Combine(Path.GetDirectoryName(fullClientPath)!, RendererName);
        if (!exists(path))
        {
            return OverlayResult.RendererMissing;
        }

        return load is null || load(path) ? OverlayResult.Ok : OverlayResult.InitializationFailed;
    }

    // Only a drive-qualified file is valid here. Do not probe a network share or a device path.
    private static bool IsLocalPath(string path) =>
        Path.IsPathFullyQualified(path)
        && char.IsAsciiLetter(path[0])
        && path[1] == ':'
        && path.AsSpan(2).IndexOfAny("<>:\"|?*") < 0
        && !path.AsSpan(2).ContainsAnyInRange('\0', '\u001f');

    private static bool IsClientFile(string path) =>
        IsLocalPath(path)
        && (
            Path.GetFileName(path).Equals(ClientFileName, StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(path).Equals(ClientFileName64, StringComparison.OrdinalIgnoreCase)
        );
}
