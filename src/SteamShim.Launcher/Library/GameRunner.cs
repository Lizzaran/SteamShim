using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace SteamShim.Launcher.Library;

/// <summary>
/// Deploys the standalone bundle into a game folder ( loader, shim, overlay,
/// configurator, per-game SteamShim.ini ) and starts
/// games either standalone ( via the deployed loader ) or managed ( the
/// launcher copies the per-game INI into its own dist bundle and starts the
/// loader from there ).
/// </summary>
public static class GameRunner
{
    /// <summary>
    /// The launcher's runtime folder. Development builds keep the runtime set
    /// in a "bundle" folder beside the application, while the flat release
    /// layout places the loader and libraries directly beside the launcher.
    /// </summary>
    public static string DefaultBundleFolder()
    {
        var applicationFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        var bundleFolder = Path.Combine(applicationFolder, "bundle");
        if (File.Exists(Path.Combine(bundleFolder, "SteamShim.Loader.exe")))
            return bundleFolder;
        return File.Exists(Path.Combine(applicationFolder, "SteamShim.Loader.exe"))
            ? applicationFolder
            : bundleFolder;
    }

    /// <summary>
    /// Files of the shared runtime set copied into a game folder for standalone mode
    /// ( MinHook is linked statically into SteamShim.dll ). The configurator
    /// accompanies the binaries when the bundle supplies it.
    /// </summary>
    private static readonly (string Source, string Target, bool Required)[] RuntimeSet =
    [
        ("SteamShim.Loader.exe", "SteamShim.Loader.exe", true),
        ("SteamShim.Loader.x86.exe", "SteamShim.Loader.x86.exe", true),
        ("SteamShim.dll", "SteamShim.dll", true),
        ("SteamShim.Overlay.dll", "SteamShim.Overlay.dll", true),
        (Path.Combine("x86", "SteamShim.dll"), Path.Combine("x86", "SteamShim.dll"), true),
        (Path.Combine("x86", "SteamShim.Overlay.dll"), Path.Combine("x86", "SteamShim.Overlay.dll"), true),
        ("SteamShim.Configurator.exe", "SteamShim.Configurator.exe", false),
    ];

    private static string? ResolveRuntimeSource(string bundleFolder, string source, bool required)
    {
        var primary = Path.Combine(bundleFolder, source);
        if (File.Exists(primary))
            return primary;

        // The release layout keeps the sibling loader as x86\SteamShim.Loader.exe
        // (the launcher bundle uses SteamShim.Loader.x86.exe beside the x64
        // loader). Both locations provide the same 32-bit sibling.
        var applicationFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        if (string.Equals(source, "SteamShim.Loader.x86.exe", StringComparison.OrdinalIgnoreCase))
        {
            foreach (
                var candidate in new[]
                {
                    Path.Combine(bundleFolder, "x86", "SteamShim.Loader.exe"),
                    Path.Combine(applicationFolder, "x86", "SteamShim.Loader.exe"),
                }
            )
            {
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        if (required)
            throw new FileNotFoundException($"Bundle file missing: '{primary}'.", primary);

        // The flat release layout keeps the configurator beside the launcher,
        // while a development bundle has its own folder. Accept either place
        // for the optional companion files.
        var fallback = Path.Combine(applicationFolder, source);
        return File.Exists(fallback) ? fallback : null;
    }

    // Files deployed by earlier launcher builds. They are only removed when a
    // matching ownership receipt exists; a plain current deployment never
    // requires or copies them.
    private static readonly string[] LegacyRuntimeTargets =
    [
        "SteamShimLoader.exe",
        "SteamShimLoader.x86.exe",
        "SteamOverlay.dll",
        "SteamShimConfigurator.exe",
        "MinHook-LICENSE.txt",
        Path.Combine("x86", "SteamOverlay.dll"),
        Path.Combine("x86", "SteamShim.Loader.exe"),
    ];

    private static IEnumerable<string> RuntimeTargets() =>
        RuntimeSet.Select(file => file.Target).Concat(LegacyRuntimeTargets).Append("SteamShim.ini");

    /// <summary>
    /// Copies the runtime files ( everything except SteamShim.ini ) into the game
    /// folder and records a hash receipt for each created file. The caller owns
    /// the library commit that persists those receipts.
    /// </summary>
    internal static void DeployRuntime(GameRecord game, string bundleFolder)
    {
        var files = new List<(string Source, string Target)>();
        foreach (var (source, target, required) in RuntimeSet)
        {
            if (ResolveRuntimeSource(bundleFolder, source, required) is { } resolved)
                files.Add((resolved, Path.Combine(game.Folder, target)));
        }

        // A conflicting destination cancels the entire operation before any write.
        foreach (var (_, target) in files)
            FileOwnership.RequireAbsent(target);

        var prior = game.FileHashes;
        var created = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void WriteNew(string path, byte[] bytes)
        {
            var fullPath = Path.GetFullPath(path);
            var fingerprint = Convert.ToHexString(SHA256.HashData(bytes));
            AtomicFile.Create(fullPath, bytes);
            created.Add(fullPath, fingerprint);
        }

        try
        {
            foreach (var (source, target) in files)
                WriteNew(target, File.ReadAllBytes(source));
            if (prior != null)
            {
                foreach (var (path, hash) in prior)
                    created.TryAdd(path, hash);
            }
            game.FileHashes = created;
        }
        catch
        {
            // Roll back only content committed by this invocation. Keep receipts
            // for any files that changed or became inaccessible during the copy.
            var partial = game.Copy();
            partial.FileHashes = created;
            try
            {
                RevertStandalone(partial);
            }
            finally
            {
                game.FileHashes = prior;
                foreach (var (path, hash) in created)
                    (game.FileHashes ??= [])[path] = hash;
            }
            throw;
        }
    }

    /// <summary>
    /// Converts a game to standalone: copies the runtime set plus the
    /// per-game SteamShim.ini into the
    /// game folder. After this, SteamShim.Loader.exe in the folder launches
    /// the game without the launcher.
    /// </summary>
    public static void DeployStandalone(GameRecord game, string bundleFolder)
    {
        // A conflicting destination cancels the entire operation before any write.
        var iniPath = Path.Combine(game.Folder, "SteamShim.ini");
        FileOwnership.RequireAbsent(iniPath);
        var before = game.FileHashes;
        DeployRuntime(game, bundleFolder);
        try
        {
            var text = string.IsNullOrWhiteSpace(game.IniText) ? DefaultIni(game) : game.IniText;
            var bytes = Encoding.UTF8.GetBytes(text);
            AtomicFile.Create(iniPath, bytes);
            game.FileHashes ??= new(StringComparer.OrdinalIgnoreCase);
            game.FileHashes[Path.GetFullPath(iniPath)] = Convert.ToHexString(SHA256.HashData(bytes));
        }
        catch
        {
            var deployed = game.Copy();
            var added = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (deployed.FileHashes != null)
            {
                foreach (var (path, hash) in deployed.FileHashes)
                {
                    if (before == null || !before.ContainsKey(path))
                        added[path] = hash;
                }
            }
            deployed.FileHashes = added;
            try
            {
                RevertStandalone(deployed);
            }
            finally
            {
                game.FileHashes = before;
                if (deployed.FileHashes != null)
                {
                    foreach (var (path, hash) in deployed.FileHashes)
                        (game.FileHashes ??= [])[path] = hash;
                }
            }
            throw;
        }
    }

    /// <summary>
    /// Managed launch: mirrors the per-game INI into the launcher's bundle
    /// ( the DLL reads the INI next to itself ) and starts the loader with
    /// explicit --exe and --dll arguments. Returns the spawned process.
    /// </summary>
    public static Process LaunchManaged(GameRecord game, string bundleFolder) =>
        WithBundleIniLock(bundleFolder, () =>
        {
            var iniText = WriteGameIni(game, Path.Combine(bundleFolder, "SteamShim.ini"));
            var showConsole = ShowsLoaderConsole(iniText);
            var loaderPath = Path.Combine(bundleFolder, "SteamShim.Loader.exe");
            if (!File.Exists(loaderPath))
            {
                throw new FileNotFoundException($"Bundle loader missing: '{loaderPath}'.", loaderPath);
            }

            // The x86 sibling handles 32-bit targets via bitness delegation; the
            // DLL path is chosen by architecture so the loader does not need to.
            var dllName = game.Arch == "x86" ? "x86\\SteamShim.dll" : "SteamShim.dll";
            var dllPath = Path.Combine(bundleFolder, dllName);
            if (!File.Exists(dllPath))
            {
                throw new FileNotFoundException($"Bundle shim missing: '{dllPath}'.", dllPath);
            }

            return Process.Start(
                CreateLoaderStartInfo(
                    loaderPath,
                    $"--exe=\"{game.Exe}\" --dll=\"{dllPath}\"",
                    game.Folder,
                    showConsole
                )
            ) ?? throw new InvalidOperationException("The loader process did not start.");
        });

    /// <summary>
    /// The profile's ShowConsole option decides whether the loader gets a console
    /// window. Without it the loader runs windowless; a visible loader console
    /// would stay open while the game runs and would keep the foreground,
    /// leaving the game window behind it.
    /// </summary>
    internal static ProcessStartInfo CreateLoaderStartInfo(
        string loaderPath,
        string arguments,
        string workingDirectory,
        bool showConsole
    ) =>
        new()
        {
            FileName = loaderPath,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = !showConsole,
            WindowStyle = showConsole ? ProcessWindowStyle.Normal : ProcessWindowStyle.Hidden,
        };

    internal static bool ShowsLoaderConsole(string? iniText)
    {
        if (string.IsNullOrWhiteSpace(iniText))
            return false;
        try
        {
            return ReadsShowConsole(IniFile.Parse(iniText));
        }
        catch (Exception error) when (error is InvalidDataException or FormatException or ArgumentException)
        {
            return false;
        }
    }

    private static bool ShowsLoaderConsoleFile(string path)
    {
        try
        {
            return ReadsShowConsole(IniFile.Load(path));
        }
        catch (Exception error)
            when (error
                    is IOException
                        or UnauthorizedAccessException
                        or InvalidDataException
                        or FormatException
                        or ArgumentException
                        or System.Text.DecoderFallbackException
            )
        {
            return false;
        }
    }

    // Message the loader's key-wise precedence: flat keys < [SteamShim] < [Loader].
    private static bool ReadsShowConsole(IniFile document)
    {
        var raw = document.Get("Loader", "ShowConsole")
            ?? document.Get("SteamShim", "ShowConsole")
            ?? document.Get("", "ShowConsole");
        return raw is not null && IniSchema.IsValidBool(raw) && IniSchema.FromIni(raw);
    }

    private static readonly TimeSpan BundleIniLockTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Serializes every writer of a bundle's shared SteamShim.ini: managed
    /// launches and auto-config probes of the same installation race their
    /// per-game texts into one file. The lock spans the write and the
    /// loader start so a queued writer cannot clobber the configuration
    /// first.
    /// </summary>
    internal static T WithBundleIniLock<T>(string bundleFolder, Func<T> action)
    {
        using var mutex = new Mutex(
            false,
            @"Local\SteamShim-LaunchIni-"
                + Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeBundleFolder(bundleFolder)))
                )
        );
        try
        {
            if (!mutex.WaitOne(BundleIniLockTimeout))
            {
                throw new IOException("Another launch or probe still holds the shared bundle configuration.");
            }
        }
        catch (AbandonedMutexException)
        {
            // The previous holder crashed - the mutex is owned now.
        }

        try
        {
            return action();
        }
        finally
        {
            try
            {
                mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Ownership was never acquired - nothing to release.
            }
        }
    }

    internal static void WithBundleIniLock(string bundleFolder, Action action) =>
        WithBundleIniLock<object?>(bundleFolder, () =>
        {
            action();
            return null;
        });

    // Same normalization family as AtomicFile.AcquireWriter: on Windows the
    // case of a path never splits the lock.
    private static string NormalizeBundleFolder(string bundleFolder)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(bundleFolder));
        return OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full;
    }

    /// <summary>Standalone launch: the loader next to the game exe handles everything via its own INI.</summary>
    public static Process LaunchStandalone(GameRecord game)
    {
        var loaderPath = Path.Combine(game.Folder, "SteamShim.Loader.exe");
        if (!File.Exists(loaderPath))
        {
            throw new FileNotFoundException(
                "The standalone loader is missing - convert the game to standalone first.",
                loaderPath
            );
        }

        // The loader resolves the INI key 'Exe' relative to its own folder, so
        // a relative name is the robust standalone contract. An empty record
        // exe must not erase an Exe value that is already present in the INI.
        var iniPath = Path.Combine(game.Folder, "SteamShim.ini");
        if (!string.IsNullOrWhiteSpace(game.Exe))
            WriteLoaderSection(game, iniPath);
        var showConsole = ShowsLoaderConsoleFile(iniPath);
        return Process.Start(CreateLoaderStartInfo(loaderPath, "", game.Folder, showConsole))
            ?? throw new InvalidOperationException("The loader process did not start.");
    }

    /// <summary>Removes the deployed standalone set from a game folder ( back to managed mode ).</summary>
    public static void RevertStandalone(GameRecord game)
    {
        if (game.FileHashes is not { } hashes)
            return;

        List<Exception> failures = [];
        foreach (var name in RuntimeTargets())
        {
            var target = Path.GetFullPath(Path.Combine(game.Folder, name));
            if (!hashes.ContainsKey(target))
                continue;
            try
            {
                // Retire missing files. An identical user-created replacement must
                // never inherit an old receipt on a later cleanup attempt.
                _ = File.GetAttributes(target);
                if (!FileOwnership.IsUnchanged(game, target))
                    continue;

                File.Delete(target);
                hashes.Remove(target);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                hashes.Remove(target);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                failures.Add(error);
            }
        }
        if (hashes.Count == 0)
            game.FileHashes = null;
        if (failures.Count == 0)
        {
            foreach (var relative in RuntimeSet.Select(file => file.Target))
            {
                var directory = Path.GetDirectoryName(relative);
                if (string.IsNullOrEmpty(directory))
                    continue;
                try
                {
                    var target = Path.Combine(game.Folder, directory);
                    if (Directory.Exists(target) && !Directory.EnumerateFileSystemEntries(target).Any())
                        Directory.Delete(target);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        if (failures.Count > 0)
            throw new IOException(
                "Some files could not be removed. Their fingerprints were retained.",
                new AggregateException(failures)
            );
    }

    /// <summary>Writes the per-game INI text to the given path ( the DLL/ loader read it there ).</summary>
    private static string WriteGameIni(GameRecord game, string path)
    {
        var text = string.IsNullOrWhiteSpace(game.IniText) ? DefaultIni(game) : game.IniText;
        File.WriteAllText(path, text);
        return text;
    }

    /// <summary>
    /// The 'Exe' value the loader resolves for the record's executable. The
    /// loader resolves relative values against the working directory and
    /// its own folder ( ProgramCli.ResolveTargetExe ). Standalone INIs sit
    /// next to the loader inside the game folder, managed launches run with
    /// the game folder as CWD - so a game-folder-relative path resolves in
    /// both flows while a nested executable must never collapse into a
    /// bare file name.
    /// </summary>
    internal static string LoaderExeValue(GameRecord game)
    {
        if (string.IsNullOrWhiteSpace(game.Exe))
        {
            // Historical behavior: an empty Exe wrote an empty value, never a crash.
            return "";
        }

        if (!Path.IsPathRooted(game.Exe))
        {
            // A record-relative exe is NOT absolutized against the launcher's
            // CWD: the launch flows start with CWD = game folder, so the
            // value stays game-folder-relative - including nested subfolders
            // ( collapsing 'bin\Game.exe' to 'Game.exe' would lose the
            // subfolder; the loader resolves the relative path under CWD ).
            return game.Exe.Trim();
        }

        var exe = Path.GetFullPath(game.Exe);
        if (string.IsNullOrWhiteSpace(game.Folder))
        {
            return Path.GetFileName(exe);
        }

        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(game.Folder));
        if (string.Equals(Path.GetDirectoryName(exe), folder, StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetFileName(exe);
        }

        var relative = Path.GetRelativePath(folder, exe);
        if (!relative.StartsWith('.') && !Path.IsPathRooted(relative))
        {
            return relative;
        }

        // Outside the game folder only the absolute path resolves everywhere.
        return exe;
    }

    /// <summary>True when an existing 'Exe' value already denotes the record's exe.</summary>
    internal static bool ExeValueMatches(string? value, string baseFolder, string exe)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            var raw = value.Trim().Trim('"');
            var candidate = Path.IsPathRooted(raw) ? raw : Path.Combine(baseFolder, raw);
            return string.Equals(
                Path.GetFullPath(candidate),
                Path.GetFullPath(exe),
                StringComparison.OrdinalIgnoreCase
            );
        }
        catch
        {
            // Invalid path text never blocks a correction.
            return false;
        }
    }

    // Fill a missing or stale 'Exe' value, but only in an unchanged, tracked
    // document. Preserve its original encoding, line endings and unrelated
    // keys - a value that already denotes the record's exe stays as written.
    internal static void WriteLoaderSection(GameRecord game, string iniPath)
    {
        var fullPath = Path.GetFullPath(iniPath);
        var original = File.ReadAllBytes(fullPath);
        var ini = IniFile.FromBytes(fullPath, original);
        ini.ValidateForEditing();
        var section = ini.HasSection("Loader") || !ini.HasSection("SteamShim") ? "Loader" : "SteamShim";
        if (ExeValueMatches(ini.Get(section, "Exe"), game.Folder, game.Exe))
        {
            return;
        }

        if (
            !FileOwnership.IsUnchanged(game, fullPath)
            || Convert.ToHexString(SHA256.HashData(original)) != game.FileHashes![fullPath]
        )
            throw new IOException("Cannot change an untracked or modified settings file.");

        ini.Set(section, "Exe", LoaderExeValue(game));
        var updated = ini.ToBytes();
        AtomicFile.WriteIfUnchanged(fullPath, updated, original);
        game.FileHashes[fullPath] = Convert.ToHexString(SHA256.HashData(updated));
    }

    /// <summary>Neutral default INI for games without an existing one.</summary>
    public static string DefaultIni(GameRecord game) => $"""
        [Main]
        RealAppId={(game.AppId > 0 ? game.AppId : 480)}
        FakeAppId=480

        [Misc]
        Overlay=true
        HideModule=true

        [Interfaces]
        Apps=true
        User=true
        Utils=true
        Storage=true
        UserStats=true
        Friends=true

        [Loader]
        Exe={LoaderExeValue(game)}
        """;
}
