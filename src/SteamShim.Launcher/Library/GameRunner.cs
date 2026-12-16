using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace SteamShim.Launcher.Library;

/// <summary>
/// Deploys the standalone bundle into a game folder ( loader, shim, overlay,
/// MinHook, per-game SteamShim.ini ) and starts
/// games either standalone ( via the deployed loader ) or managed ( the
/// launcher copies the per-game INI into its own dist bundle and starts the
/// loader from there ).
/// </summary>
public static class GameRunner
{
    /// <summary>The launcher's dist bundle ( must contain the x64 loader, both shim architectures and the overlay ).</summary>
    public static string DefaultBundleFolder() => Path.Combine(AppContext.BaseDirectory, "bundle");

    /// <summary>Files of the shared runtime set copied into a game folder for standalone mode ( MinHook is linked statically into SteamShim.dll ).</summary>
    private static readonly (string Source, string? X86Relative)[] RuntimeSet =
    [
        ("SteamShim.Loader.exe", null),
        ("SteamShim.Loader.x86.exe", null),
        ("SteamShim.dll", null),
        ("SteamShim.Overlay.dll", null),
        ("x86\\SteamShim.dll", "x86"),
        ("x86\\SteamShim.Overlay.dll", "x86"),
    ];

    /// <summary>
    /// Converts a game to standalone: copies the runtime set plus the
    /// per-game SteamShim.ini into the
    /// game folder. After this, SteamShim.Loader.exe in the folder launches
    /// the game without the launcher.
    /// </summary>
    public static void DeployStandalone(GameRecord game, string bundleFolder)
    {
        var files = new List<(string Source, string Target)>();
        foreach (var (source, x86Relative) in RuntimeSet)
        {
            var relative = x86Relative is null
                ? Path.GetFileName(source)
                : Path.Combine(x86Relative, Path.GetFileName(source));
            files.Add((Path.Combine(bundleFolder, source), Path.Combine(game.Folder, relative)));
        }

        // A conflicting destination cancels the entire operation before any write.
        var iniPath = Path.Combine(game.Folder, "SteamShim.ini");
        FileOwnership.RequireAbsent(iniPath);
        foreach (var (source, target) in files)
        {
            if (!File.Exists(source))
            {
                throw new FileNotFoundException($"Bundle file missing: '{source}'.", source);
            }

            FileOwnership.RequireAbsent(target);
        }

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

            var text = string.IsNullOrWhiteSpace(game.IniText) ? DefaultIni(game) : game.IniText;
            WriteNew(iniPath, Encoding.UTF8.GetBytes(text));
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
    /// Managed launch: mirrors the per-game INI into the launcher's bundle
    /// ( the DLL reads the INI next to itself ) and starts the loader with
    /// explicit --exe and --dll arguments. Returns the spawned process.
    /// </summary>
    public static Process LaunchManaged(GameRecord game, string bundleFolder)
    {
        WriteGameIni(game, Path.Combine(bundleFolder, "SteamShim.ini"));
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
            new ProcessStartInfo
            {
                FileName = loaderPath,
                Arguments = $"--exe=\"{game.Exe}\" --dll=\"{dllPath}\"",
                WorkingDirectory = game.Folder,
                UseShellExecute = false,
            }
        ) ?? throw new InvalidOperationException("The loader process did not start.");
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
        // a relative name is the robust standalone contract.
        WriteLoaderSection(game, Path.Combine(game.Folder, "SteamShim.ini"));
        return Process.Start(
            new ProcessStartInfo
            {
                FileName = loaderPath,
                WorkingDirectory = game.Folder,
                UseShellExecute = false,
            }
        ) ?? throw new InvalidOperationException("The loader process did not start.");
    }

    /// <summary>Removes the deployed standalone set from a game folder ( back to managed mode ).</summary>
    public static void RevertStandalone(GameRecord game)
    {
        if (game.FileHashes is not { } hashes)
            return;

        List<Exception> failures = [];
        foreach (var name in RuntimeSet.Select(file => file.Source).Append("SteamShim.ini"))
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
        if (failures.Count > 0)
            throw new IOException(
                "Some files could not be removed. Their fingerprints were retained.",
                new AggregateException(failures)
            );
    }

    /// <summary>Writes the per-game INI text to the given path ( the DLL/ loader read it there ).</summary>
    private static void WriteGameIni(GameRecord game, string path) =>
        File.WriteAllText(path, string.IsNullOrWhiteSpace(game.IniText) ? DefaultIni(game) : game.IniText);

    // Only fill a missing value in an unchanged, tracked document. Preserve
    // its original encoding, line endings and unrelated keys.
    internal static void WriteLoaderSection(GameRecord game, string iniPath)
    {
        var fullPath = Path.GetFullPath(iniPath);
        var original = File.ReadAllBytes(fullPath);
        var ini = IniFile.FromBytes(fullPath, original);
        ini.ValidateForEditing();
        var section = ini.HasSection("Loader") || !ini.HasSection("SteamShim") ? "Loader" : "SteamShim";
        if (!string.IsNullOrWhiteSpace(ini.Get(section, "Exe")))
            return;

        if (
            !FileOwnership.IsUnchanged(game, fullPath)
            || Convert.ToHexString(SHA256.HashData(original)) != game.FileHashes![fullPath]
        )
            throw new IOException("Cannot change an untracked or modified settings file.");

        ini.Set(section, "Exe", Path.GetFileName(game.Exe));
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
        Exe={Path.GetFileName(game.Exe)}
        """;
}
