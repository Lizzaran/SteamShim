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
            return Inspect(load, FindRunningClient, ReadActiveProcessPaths, InstallPath, File.Exists);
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
    // AFTER those reads. Trust it when its directory matches a registry
    // resolution, or when the HKLM views are missing, stale or inconsistent
    // and the loaded client carries its own renderer ( R3-O-01, R4-O-01 ).
    // A denied ActiveProcess read still samples and validates the witness
    // ( R4-O-02 ).
    internal static OverlayResult Inspect(
        Func<string, bool>? load,
        Func<string?> findRunningClient,
        Func<(bool Found, string? Active64, string? Active32)> readActiveProcess,
        Func<RegistryView, string?> installPath,
        Func<string, bool> exists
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
            // hide a client that is already loaded ( R4-O-02 ).
            found = false;
            denied = true;
        }
        var running = findRunningClient();
        if (denied)
        {
            return InspectLoadedWitnessOnly(installPath, exists, load, running);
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
            var witness = InspectRegistered(null, null, installPath, exists, load, running);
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
            return InspectInstallDirectory(installPath, exists, load, running);
        }
        return InspectRegistered(active64, active32, installPath, exists, load, running);
    }

    // R4-O-02: when HKCU cannot be read, a loaded client is the only usable
    // source. Validate it against the HKLM views, but never start an
    // installation that the witness does not back.
    private static OverlayResult InspectLoadedWitnessOnly(
        Func<RegistryView, string?> installPath,
        Func<string, bool> exists,
        Func<string, bool>? load,
        string? runningClient
    )
    {
        if (string.IsNullOrWhiteSpace(runningClient))
        {
            return OverlayResult.RegistryAccessDenied;
        }
        var (directories, _) = ReadInstallDirectories(installPath);
        return TryInspectLoadedClient(runningClient, exists, load, null, directories)
            ?? OverlayResult.RegistryAccessDenied;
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

    private static unsafe string? FindRunningClient()
    {
        var name = Environment.Is64BitProcess ? ClientFileName64 : ClientFileName;
        var module = GetModuleHandleW(name);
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
            return module != 0 && NativeLibrary.TryGetExport(module, ShimMarkerExport, out _);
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
    // module. A steamclient module that is already loaded is the authoritative
    // witness when its directory matches a validated installation. An
    // unmatched loaded client may stand on its own when the HKLM views are
    // missing, stale or disagree ( R4-O-01 ). Otherwise both HKLM views are
    // considered ( never aborting at the first stale view ) and the same
    // local-path, existence and renderer checks apply.
    internal static OverlayResult InspectInstallDirectory(
        Func<RegistryView, string?> installPath,
        Func<string, bool> exists,
        Func<string, bool>? load = null,
        string? runningClient = null,
        Func<string, string?>? canonicalize = null
    )
    {
        var (directories, denied) = ReadInstallDirectories(installPath);
        var failure = denied ? OverlayResult.RegistryAccessDenied : OverlayResult.ClientPathMissing;
        // A loaded client that belongs to a registry view wins over every
        // other candidate and is never mixed with an older installation. A
        // loaded client with its own renderer may also stand on its own when
        // the HKLM views are missing, stale or disagree ( R4-O-01 ).
        if (TryInspectLoadedClient(runningClient, exists, load, canonicalize, directories) is { } running)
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
                // complete installation in the other ( R3-O-02 ).
                loadFailure = error;
                result = OverlayResult.InitializationFailed;
            }
            // Both registry views can be stale or point at different
            // installations. A missing renderer in one view must not hide a
            // complete installation in the other ( R2-O-04 ).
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
    // the other ( R2-O-04 / R4-O-01 ).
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

    // R4-O-01: a real loaded client is evidence for its own installation even
    // when the HKLM views do not validate it. The registry keeps precedence
    // while both views agree on a complete installation, so a foreign module
    // cannot displace a valid registry resolution ( R3-O-01 ).
    private static OverlayResult? TryInspectLoadedClient(
        string? runningClient,
        Func<string, bool> exists,
        Func<string, bool>? load,
        Func<string, string?>? canonicalize,
        IReadOnlyList<string?> directories
    )
    {
        if (TryInspectRunningClient(runningClient, exists, load, canonicalize, directories) is { } registered)
        {
            return registered;
        }
        if (
            string.IsNullOrWhiteSpace(runningClient)
            || ViewsAgreeOnCompleteInstallation(directories, exists, canonicalize)
        )
        {
            return null;
        }
        return TryInspectUnmatchedRunningClient(runningClient, exists, load, canonicalize);
    }

    // A loaded client outside every registry view is only a witness when its
    // own directory contains a renderer that can be loaded. Otherwise the
    // regular registry candidates still get their chance.
    private static OverlayResult? TryInspectUnmatchedRunningClient(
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
            return null;
        }
        if (directory.Length == 0)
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
            // The verified client still wins; a failing renderer becomes a
            // result instead of aborting the public call.
            return OverlayResult.InitializationFailed;
        }
        return
            result
                is OverlayResult.ClientPathMissing
                    or OverlayResult.ClientPathInvalid
                    or OverlayResult.RendererMissing
            ? null
            : result;
    }

    // R4-O-01: the registry remains authoritative while its usable views agree
    // on the same complete installation for this process architecture.
    // Missing, denied or malformed views do not invalidate a complete view;
    // disagreeing or incomplete views yield to the loaded witness.
    private static bool ViewsAgreeOnCompleteInstallation(
        IReadOnlyList<string?> directories,
        Func<string, bool> exists,
        Func<string, string?>? canonicalize
    )
    {
        string? shared = null;
        foreach (var directory in directories)
        {
            if (string.IsNullOrWhiteSpace(directory) || !IsLocalPath(directory))
            {
                continue;
            }
            string full;
            try
            {
                full = Path.TrimEndingDirectorySeparator(CanonicalPath(directory, canonicalize));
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
            if (shared is null)
            {
                shared = full;
            }
            else if (!string.Equals(shared, full, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        if (shared is null)
        {
            return false;
        }
        var clientName = Environment.Is64BitProcess ? ClientFileName64 : ClientFileName;
        var active = Path.Combine(shared, clientName);
        return InspectInstallation(active, shared, exists, null, canonicalize) == OverlayResult.Ok;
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
        Func<string, string?>? canonicalize = null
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
        if (TryInspectRunningClient(runningClient, exists, load, canonicalize, candidates) is { } running)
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
                    // only surface the exception when none succeeds ( R3-O-02 ).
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
