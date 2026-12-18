using System.ComponentModel;
using System.Runtime.ExceptionServices;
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
    private const string ShimFileName = "SteamShim.dll";
    private const string ShimMarkerExport = "SteamShim_Attach";

    // Pinned ordinals of the final x64 shim ( tools/internal/finalize_pe.py ): the
    // contract names are hidden from its name table, so a renamed copy is
    // recognized by the Attach/Initialize slots instead.
    private const int PinnedAttachOrdinal = 50;
    private const int PinnedInitializeOrdinal = 52;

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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern unsafe uint GetLongPathNameW(string shortPath, char* longPath, uint bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint GetModuleHandleW(string moduleName);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, EntryPoint = "GetProcAddress")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint GetProcAddressOrdinal(nint module, nint ordinal);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern unsafe uint GetModuleFileNameW(nint module, char* path, uint size);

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
            Func<string, bool>? load = start ? LoadRenderer : null;
            return Inspect(load, FindRunningClient, ReadActiveProcessPaths, InstallPath, File.Exists, () =>
                ReadAuthenticatedClientPath()
            );
        }
        catch (Exception error) when (error is UnauthorizedAccessException or SecurityException)
        {
            return OverlayResult.RegistryAccessDenied;
        }
    }

    private static (bool Found, string? Active64, string? Active32) ReadActiveProcessPaths()
    {
        using var activeProcess = Registry.CurrentUser.OpenSubKey(ActiveProcessKey, writable: false);
        if (activeProcess is null)
        {
            return (false, null, null);
        }
        return (true, ReadPath(activeProcess, "SteamClientDll64"), ReadPath(activeProcess, ClientPathValue));
    }

    // The real steamclient module loaded in this process is the strongest
    // witness for the active installation, but the native registry hook loads
    // it as a side effect of the SteamClientDll* read. Sample the witness
    // AFTER those reads. Native also publishes the resolved original client
    // path through the explicit SteamShimOverlay_SetAuthenticatedClient
    // export; a loaded module whose full path matches that channel is
    // authentic and wins regardless of the HKLM views
    // A registry-matched witness is
    // still accepted when the channel is absent. A denied ActiveProcess read
    // still samples and validates the witness.
    internal static OverlayResult Inspect(
        Func<string, bool>? load,
        Func<string?> findRunningClient,
        Func<(bool Found, string? Active64, string? Active32)> readActiveProcess,
        Func<RegistryView, string?> installPath,
        Func<string, bool> exists,
        Func<string?>? authenticatedClient = null,
        Func<string, string?>? findLoadedClient = null
    )
    {
        bool found;
        string? active64 = null;
        string? active32 = null;
        bool denied = false;
        try
        {
            (found, active64, active32) = readActiveProcess();
        }
        catch (Exception error) when (error is UnauthorizedAccessException or SecurityException)
        {
            // A denied HKCU read removes the ActiveProcess source but must not
            // hide a client that is already loaded.
            found = false;
            denied = true;
        }
        // The Native channel names the exact module that was loaded. Resolve
        // that path first; the base-name lookup is only the fallback for when
        // no authenticated module is found.
        var running = ResolveLoadedClient(authenticatedClient?.Invoke(), findLoadedClient, null)
            ?? findRunningClient();
        if (denied)
        {
            return InspectLoadedWitnessOnly(
                installPath,
                exists,
                load,
                running,
                authenticatedClient,
                findLoadedClient
            );
        }
        if (!found)
        {
            if (string.IsNullOrWhiteSpace(running))
            {
                return OverlayResult.SteamNotRunning;
            }
            // No ActiveProcess key, but a loaded client is still the strongest
            // evidence when the HKLM InstallPath validates it. Do not fall back
            // to a plain installation lookup: Steam itself is not running.
            var witness = InspectRegistered(
                null,
                null,
                installPath,
                exists,
                load,
                running,
                null,
                authenticatedClient,
                findLoadedClient
            );
            return witness == OverlayResult.ClientPathMissing ? OverlayResult.SteamNotRunning : witness;
        }

        // The native registry hooks answer SteamClientDll* with the shim's
        // own module path. Do not depend on a thread-static hook bypass:
        // detect that path against the loaded shim module ( which also covers
        // 8.3 short names and a renamed shim ), then derive the client from
        // the unredirected sources. All path validation rules stay in place.
        var redirected64 = IsShimRedirect(active64);
        var redirected32 = IsShimRedirect(active32);
        var redirected = redirected64 || redirected32;
        if (redirected64)
        {
            active64 = null;
        }
        if (redirected32)
        {
            active32 = null;
        }
        if (redirected && active64 is null && active32 is null)
        {
            return InspectInstallDirectory(
                installPath,
                exists,
                load,
                running,
                null,
                authenticatedClient,
                findLoadedClient
            );
        }
        return InspectRegistered(
            active64,
            active32,
            installPath,
            exists,
            load,
            running,
            null,
            authenticatedClient,
            findLoadedClient
        );
    }

    // when HKCU cannot be read, a loaded client is the only usable
    // source. Accept it when the Native channel authenticates it or the HKLM
    // views validate it, but never start an installation that the witness
    // does not back.
    private static OverlayResult InspectLoadedWitnessOnly(
        Func<RegistryView, string?> installPath,
        Func<string, bool> exists,
        Func<string, bool>? load,
        string? runningClient,
        Func<string?>? authenticatedClient,
        Func<string, string?>? findLoadedClient = null
    )
    {
        if (string.IsNullOrWhiteSpace(runningClient))
        {
            return OverlayResult.RegistryAccessDenied;
        }
        var (directories, _) = ReadInstallDirectories(installPath);
        return TryInspectLoadedClient(
            runningClient,
            exists,
            load,
            null,
            directories,
            authenticatedClient,
            findLoadedClient
        ) ?? OverlayResult.RegistryAccessDenied;
    }

    // Native passes the full path of the original steamclient it resolved and
    // loaded through the explicit SetAuthenticatedClient export. The value is
    // process-local, not environment- or named-object-based. Only a loaded
    // client module whose full path matches this channel is an authentic
    // witness; a module that merely shares the base name never is.
    internal static string? ReadAuthenticatedClientPath() => OverlayClientChannel.Read();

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

    private static unsafe string? FindRunningClient()
    {
        var name = Environment.Is64BitProcess ? ClientFileName64 : ClientFileName;
        return GetModulePath(GetModuleHandleW(name));
    }

    private static unsafe string? GetModulePath(nint module)
    {
        if (module == 0)
        {
            return null;
        }
        var buffer = new char[1024];
        while (true)
        {
            uint length;
            fixed (char* path = buffer)
            {
                length = GetModuleFileNameW(module, path, (uint)buffer.Length);
            }
            if (length == 0)
            {
                return null;
            }
            if (length < buffer.Length)
            {
                return new string(buffer, 0, (int)length);
            }
            buffer = new char[(int)length + 1];
        }
    }

    // Resolve the exact module the Native channel names. A loaded module is
    // only a candidate when its own full path matches the published path, so
    // a different module with the same client file name can never stand in.
    private static string? FindLoadedClientByPath(string published)
    {
        string canonicalPublished;
        try
        {
            canonicalPublished = Path.TrimEndingDirectorySeparator(CanonicalPath(published, null));
        }
        catch (Exception error)
            when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        if (GetLoadedClientPath(published, canonicalPublished) is { } loaded)
        {
            return loaded;
        }
        return string.Equals(published, canonicalPublished, StringComparison.OrdinalIgnoreCase)
            ? null
            : GetLoadedClientPath(canonicalPublished, canonicalPublished);
    }

    private static string? GetLoadedClientPath(string moduleName, string canonicalPublished)
    {
        var module = GetModuleHandleW(moduleName);
        if (module == 0)
        {
            return null;
        }
        var loaded = GetModulePath(module);
        if (string.IsNullOrWhiteSpace(loaded) || !IsLocalPath(loaded))
        {
            return null;
        }
        try
        {
            return Path.TrimEndingDirectorySeparator(CanonicalPath(loaded, null))
                .Equals(canonicalPublished, StringComparison.OrdinalIgnoreCase)
                ? loaded
                : null;
        }
        catch (Exception error)
            when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static OverlayResult? TryInspectRunningClient(
        string? runningClient,
        Func<string, bool> exists,
        Func<string, bool>? load,
        Func<string, string?>? canonicalize,
        IReadOnlyList<string?> installations
    )
    {
        if (string.IsNullOrWhiteSpace(runningClient) || installations.Count == 0)
        {
            return null;
        }

        string directory;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(CanonicalPath(runningClient, canonicalize));
            directory = Path.GetDirectoryName(full) ?? "";
        }
        catch (Exception error)
            when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        if (directory.Length == 0)
        {
            return null;
        }

        // Only a client module whose directory is backed by one of the
        // validated registry installations is a witness. A foreign module with
        // the right base name must fall through to the registry resolution.
        if (!MatchesInstallation(directory, installations, canonicalize))
        {
            return null;
        }

        OverlayResult result;
        try
        {
            result = InspectInstallation(runningClient, directory, exists, load, canonicalize);
        }
        catch (Exception error) when (error is Win32Exception or BadImageFormatException)
        {
            // The verified running client still wins, but a failing renderer
            // must become a result instead of aborting the public call.
            return OverlayResult.InitializationFailed;
        }
        // Only missing/invalid paths are no witness at all. A verified client
        // with a missing renderer remains authoritative.
        return result is OverlayResult.ClientPathMissing or OverlayResult.ClientPathInvalid ? null : result;
    }

    // The Native channel authenticates one loaded module
    // by its full path. Directory equality alone is not enough: a module that
    // shares the base name but not the published path stays a foreign module.
    private static bool IsAuthenticatedClient(
        string? runningClient,
        string? published,
        Func<string, string?>? canonicalize
    )
    {
        if (string.IsNullOrWhiteSpace(runningClient) || string.IsNullOrWhiteSpace(published))
        {
            return false;
        }
        if (!IsLocalPath(published))
        {
            return false;
        }
        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(CanonicalPath(runningClient, canonicalize)),
                Path.TrimEndingDirectorySeparator(CanonicalPath(published, canonicalize)),
                StringComparison.OrdinalIgnoreCase
            );
        }
        catch (Exception error)
            when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    // The authenticated path is only usable when it resolves to the loaded
    // module with that exact full path. The resolver is a seam for tests; the
    // production lookup checks the loaded module's own file name.
    private static string? ResolveLoadedClient(
        string? published,
        Func<string, string?>? findLoadedClient,
        Func<string, string?>? canonicalize
    )
    {
        if (string.IsNullOrWhiteSpace(published) || !IsLocalPath(published))
        {
            return null;
        }
        string canonicalPublished;
        try
        {
            canonicalPublished = Path.TrimEndingDirectorySeparator(CanonicalPath(published, canonicalize));
        }
        catch (Exception error)
            when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        string? loaded;
        try
        {
            loaded = (findLoadedClient ?? FindLoadedClientByPath)(published);
        }
        catch (Exception error)
            when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        if (string.IsNullOrWhiteSpace(loaded) || !IsLocalPath(loaded))
        {
            return null;
        }
        try
        {
            var canonicalLoaded = Path.TrimEndingDirectorySeparator(CanonicalPath(loaded, canonicalize));
            return string.Equals(canonicalLoaded, canonicalPublished, StringComparison.OrdinalIgnoreCase)
                ? loaded
                : null;
        }
        catch (Exception error)
            when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static OverlayResult InspectAuthenticatedClient(
        string runningClient,
        Func<string, bool> exists,
        Func<string, bool>? load,
        Func<string, string?>? canonicalize
    )
    {
        string directory;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(CanonicalPath(runningClient, canonicalize));
            directory = Path.GetDirectoryName(full) ?? "";
        }
        catch (Exception error)
            when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return OverlayResult.ClientPathInvalid;
        }
        if (directory.Length == 0)
        {
            return OverlayResult.ClientPathInvalid;
        }

        try
        {
            // The authentic client owns the decision. In particular a missing
            // renderer must not let an older registry renderer win.
            return InspectInstallation(runningClient, directory, exists, load, canonicalize);
        }
        catch (Exception error) when (error is Win32Exception or BadImageFormatException)
        {
            return OverlayResult.InitializationFailed;
        }
    }

    private static bool MatchesInstallation(
        string witnessDirectory,
        IReadOnlyList<string?> installations,
        Func<string, string?>? canonicalize
    )
    {
        foreach (var installation in installations)
        {
            if (string.IsNullOrWhiteSpace(installation) || !IsLocalPath(installation))
            {
                continue;
            }
            string full;
            try
            {
                full = Path.TrimEndingDirectorySeparator(CanonicalPath(installation, canonicalize));
            }
            catch (Exception error)
                when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }
            if (!IsLocalPath(full))
            {
                continue;
            }
            if (string.Equals(full, witnessDirectory, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static void AddClientDirectory(
        List<string?> directories,
        string? clientPath,
        Func<string, string?>? canonicalize
    )
    {
        if (string.IsNullOrWhiteSpace(clientPath) || !IsLocalPath(clientPath))
        {
            return;
        }
        try
        {
            var full = CanonicalPath(clientPath, canonicalize);
            var directory = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(directory))
            {
                directories.Add(directory);
            }
        }
        catch (Exception error)
            when (error is ArgumentException or NotSupportedException or PathTooLongException) { }
    }

    // The native hook writes the shim's own module path, possibly as an 8.3
    // short name or under a renamed file. Resolve the long path and, when the
    // path is loaded, identify the shim by its export instead of its name.
    internal static bool IsShimRedirect(
        string? path,
        Func<string, string?>? canonicalize = null,
        Func<string, bool>? isLoadedShim = null
    )
    {
        if (string.IsNullOrWhiteSpace(path) || !IsLocalPath(path))
        {
            return false;
        }

        string full;
        try
        {
            // Canonicalize the original spelling first: Path.GetFullPath
            // already expands directory 8.3 components, which would hide the
            // short path from a canonicalizer ( and from GetLongPathNameW ).
            full = CanonicalPath(path, canonicalize);
        }
        catch (Exception error)
            when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (Path.GetFileName(full).Equals(ShimFileName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return isLoadedShim is not null ? isLoadedShim(full) : IsLoadedShimModule(full);
    }

    private static bool IsLoadedShimModule(string fullPath)
    {
        try
        {
            var module = GetModuleHandleW(fullPath);
            if (module == 0)
            {
                return false;
            }
            // x86 / older images keep the marker name.
            if (NativeLibrary.TryGetExport(module, ShimMarkerExport, out _))
            {
                return true;
            }
            // The final x64 image hides the names: Attach ( 50 ) and
            // Initialize ( 52 ) must both resolve inside the module.
            return GetProcAddressOrdinal(module, (nint)PinnedAttachOrdinal) != 0
                && GetProcAddressOrdinal(module, (nint)PinnedInitializeOrdinal) != 0;
        }
        catch (Exception error)
            when (error is ArgumentException or BadImageFormatException or InvalidOperationException)
        {
            return false;
        }
    }

    private static string CanonicalPath(string path, Func<string, string?>? canonicalize)
    {
        string? resolved;
        try
        {
            resolved = canonicalize is not null ? canonicalize(path) : ToLongPath(path);
        }
        catch (Exception error)
            when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            resolved = null;
        }
        if (string.IsNullOrWhiteSpace(resolved))
        {
            return Path.GetFullPath(path);
        }
        try
        {
            return Path.GetFullPath(resolved!);
        }
        catch (Exception error)
            when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Path.GetFullPath(path);
        }
    }

    private static unsafe string? ToLongPath(string fullPath)
    {
        var buffer = new char[Math.Max(fullPath.Length + 32, 260)];
        while (true)
        {
            uint length;
            fixed (char* path = buffer)
            {
                length = GetLongPathNameW(fullPath, path, (uint)buffer.Length);
            }
            if (length == 0)
            {
                // The file need not exist for the name heuristic; the loaded
                // module check below still runs against the original path.
                return null;
            }
            if (length < buffer.Length)
            {
                return new string(buffer, 0, (int)length);
            }
            buffer = new char[(int)length + 1];
        }
    }

    // The redirection replaces the ActiveProcess client path with the shim
    // module. A loaded steamclient module is the authoritative witness when
    // the Native client-path channel authenticates it or when its directory
    // matches a validated installation. An
    // unmatched module is never a witness on its own. Otherwise both HKLM
    // views are considered ( never aborting at the first stale view ) and the
    // same local-path, existence and renderer checks apply.
    internal static OverlayResult InspectInstallDirectory(
        Func<RegistryView, string?> installPath,
        Func<string, bool> exists,
        Func<string, bool>? load = null,
        string? runningClient = null,
        Func<string, string?>? canonicalize = null,
        Func<string?>? authenticatedClient = null,
        Func<string, string?>? findLoadedClient = null
    )
    {
        var (directories, denied) = ReadInstallDirectories(installPath);
        var failure = denied ? OverlayResult.RegistryAccessDenied : OverlayResult.ClientPathMissing;
        // An authentic or registry-matched loaded client wins over every other
        // candidate and is never mixed with an older installation. An
        // unmatched module is not a witness.
        if (
            TryInspectLoadedClient(
                runningClient,
                exists,
                load,
                canonicalize,
                directories,
                authenticatedClient,
                findLoadedClient
            ) is
            { } running
        )
        {
            return running;
        }

        var clientName = Environment.Is64BitProcess ? ClientFileName64 : ClientFileName;
        Exception? loadFailure = null;
        foreach (var directory in directories)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }
            var active = Path.Combine(directory, clientName);
            OverlayResult result;
            try
            {
                result = InspectInstallation(active, directory, exists, load, canonicalize);
            }
            catch (Exception error) when (error is Win32Exception or BadImageFormatException)
            {
                // A renderer load error in one stale view must not hide a
                // complete installation in the other.
                loadFailure = error;
                result = OverlayResult.InitializationFailed;
            }
            // Both registry views can be stale or point at different
            // installations. A missing renderer in one view must not hide a
            // complete installation in the other.
            if (result == OverlayResult.Ok)
            {
                return result;
            }
            failure = Prefer(failure, result);
        }
        if (loadFailure is not null && failure == OverlayResult.InitializationFailed)
        {
            ExceptionDispatchInfo.Capture(loadFailure).Throw();
        }
        return failure;
    }

    // Both registry views are read independently; a denied view must not abort
    // the other.
    private static (string?[] Directories, bool Denied) ReadInstallDirectories(
        Func<RegistryView, string?> installPath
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
        return (new[] { Read(RegistryView.Registry32), Read(RegistryView.Registry64) }, denied);
    }

    // A loaded client is a witness in exactly two cases:
    // the Native channel authenticates its full path, or its directory matches
    // a validated registry resolution. An unauthenticated module
    // never displaces the registry, even when its directory contains a
    // renderer. An authentic witness is authoritative even when both HKLM
    // views agree on a complete older installation, including a missing
    // renderer.
    private static OverlayResult? TryInspectLoadedClient(
        string? runningClient,
        Func<string, bool> exists,
        Func<string, bool>? load,
        Func<string, string?>? canonicalize,
        IReadOnlyList<string?> directories,
        Func<string?>? authenticatedClient,
        Func<string, string?>? findLoadedClient = null
    )
    {
        var published = authenticatedClient?.Invoke();
        if (
            !string.IsNullOrWhiteSpace(runningClient)
            && IsAuthenticatedClient(runningClient, published, canonicalize)
        )
        {
            return InspectAuthenticatedClient(runningClient, exists, load, canonicalize);
        }
        // The authenticated path can name the real loaded client even when the
        // base-name lookup returned another module with the same file name.
        if (ResolveLoadedClient(published, findLoadedClient, canonicalize) is { } loaded)
        {
            return InspectAuthenticatedClient(loaded, exists, load, canonicalize);
        }
        if (string.IsNullOrWhiteSpace(runningClient))
        {
            return null;
        }
        return TryInspectRunningClient(runningClient, exists, load, canonicalize, directories);
    }

    // The two registry views can be stale independently after moving Steam.
    // A denied secondary view must not invalidate a matching installation.
    internal static OverlayResult InspectRegistered(
        string? active64,
        string? active32,
        Func<RegistryView, string?> installPath,
        Func<string, bool> exists,
        Func<string, bool>? load = null,
        string? runningClient = null,
        Func<string, string?>? canonicalize = null,
        Func<string?>? authenticatedClient = null,
        Func<string, string?>? findLoadedClient = null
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
        var hasActive = !string.IsNullOrWhiteSpace(active64) || !string.IsNullOrWhiteSpace(active32);
        var candidates = new List<string?>(directories.Length + 2);
        AddClientDirectory(candidates, active64, canonicalize);
        AddClientDirectory(candidates, active32, canonicalize);
        candidates.AddRange(directories);
        if (
            TryInspectLoadedClient(
                runningClient,
                exists,
                load,
                canonicalize,
                candidates,
                authenticatedClient,
                findLoadedClient
            ) is
            { } running
        )
        {
            return running;
        }
        if (!hasActive)
        {
            return OverlayResult.ClientPathMissing;
        }

        var failure = denied ? OverlayResult.RegistryAccessDenied : OverlayResult.ClientPathMissing;
        Exception? loadFailure = null;
        bool keepSearching = false;
        foreach (var active in new[] { active64, active32 })
        {
            if (string.IsNullOrWhiteSpace(active))
            {
                continue;
            }

            foreach (var directory in directories)
            {
                OverlayResult result;
                try
                {
                    result = InspectInstallation(active, directory, exists, load, canonicalize);
                }
                catch (Exception error) when (error is Win32Exception or BadImageFormatException)
                {
                    // A loader error can be specific to one registry view or
                    // active source. Keep trying the remaining candidates and
                    // only surface the exception when none succeeds.
                    loadFailure = error;
                    keepSearching = true;
                    result = OverlayResult.InitializationFailed;
                }

                if (result == OverlayResult.Ok)
                {
                    return result;
                }
                if (result == OverlayResult.ClientPathInvalid)
                {
                    failure = Prefer(failure, result);
                    continue;
                }
                if (result == OverlayResult.ClientPathMissing)
                {
                    continue;
                }

                // Once the active client is identified, never mix it with an
                // older installation even when the renderer is missing or fails.
                // After a loader exception the remaining views still get a
                // chance; the ranking keeps the most informative failure.
                if (!keepSearching)
                {
                    return result;
                }
                failure = Prefer(failure, result);
            }
        }

        if (loadFailure is not null && failure == OverlayResult.InitializationFailed)
        {
            ExceptionDispatchInfo.Capture(loadFailure).Throw();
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
        Func<string, bool>? load = null,
        Func<string, string?>? canonicalize = null
    )
    {
        if (string.IsNullOrWhiteSpace(activeClient) || string.IsNullOrWhiteSpace(installDirectory))
        {
            return OverlayResult.ClientPathMissing;
        }

        if (!IsLocalPath(activeClient) || !IsLocalPath(installDirectory))
        {
            return OverlayResult.ClientPathInvalid;
        }

        string fullClientPath;
        string fullActivePath;
        string canonicalActivePath;
        try
        {
            canonicalActivePath = CanonicalPath(activeClient, canonicalize);
            fullActivePath = canonicalActivePath;
            if (!IsClientFile(canonicalActivePath))
            {
                return OverlayResult.ClientPathInvalid;
            }
            fullClientPath = Path.GetFullPath(
                Path.Combine(installDirectory, Path.GetFileName(canonicalActivePath))
            );
        }
        catch (Exception error)
            when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // A malformed registry view must not hide a valid installation in
            // the other view. No file probe or renderer load has happened yet.
            return OverlayResult.ClientPathInvalid;
        }

        var canonicalClientPath = CanonicalPath(fullClientPath, canonicalize);
        if (
            !canonicalClientPath.Equals(canonicalActivePath, StringComparison.OrdinalIgnoreCase)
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

    private static OverlayResult Prefer(OverlayResult current, OverlayResult candidate)
    {
        if (candidate == OverlayResult.Ok)
        {
            return candidate;
        }
        return Rank(candidate) > Rank(current) ? candidate : current;
    }

    // Only used to choose the most informative failure when every candidate
    // directory is unusable. Success is handled before ranking.
    private static int Rank(OverlayResult result) =>
        result switch
        {
            OverlayResult.InitializationFailed => 5,
            OverlayResult.RendererMissing => 4,
            OverlayResult.ClientPathInvalid => 3,
            OverlayResult.RegistryAccessDenied => 2,
            OverlayResult.ClientPathMissing => 1,
            _ => 0,
        };

    // Only a drive-qualified file is valid here. Do not probe a network share or a device path.
    internal static bool IsLocalPath(string path) =>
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
