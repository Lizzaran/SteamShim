using System.Diagnostics;

namespace SteamShim.Shell.Library;

/// <summary>
/// Deploys the standalone bundle into a game folder ( loader, shim, overlay,
/// MinHook, per-game SteamShim.ini, optionally the configurator ) and starts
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
        ("SteamShimLoader.exe", null),
        ("SteamShimLoader.x86.exe", null),
        ("SteamShim.dll", null),
        ("SteamOverlay.dll", null),
        ("x86\\SteamShim.dll", "x86"),
        ("x86\\SteamOverlay.dll", "x86"),
    ];

    /// <summary>
    /// Converts a game to standalone: copies the runtime set plus the
    /// per-game SteamShim.ini ( and optionally the configurator ) into the
    /// game folder. After this, SteamShimLoader.exe in the folder launches
    /// the game without the launcher.
    /// </summary>
    public static void DeployStandalone(GameRecord game, string bundleFolder, bool includeConfigurator)
    {
        var files = new List<(string Source, string Target)>();
        foreach (var (source, x86Relative) in RuntimeSet)
        {
            var relative = x86Relative is null
                ? Path.GetFileName(source)
                : Path.Combine(x86Relative, Path.GetFileName(source));
            files.Add((Path.Combine(bundleFolder, source), Path.Combine(game.Folder, relative)));
        }

        if (includeConfigurator)
        {
            files.Add(
                (
                    Path.Combine(bundleFolder, "SteamShimConfigurator.exe"),
                    Path.Combine(game.Folder, "SteamShimConfigurator.exe")
                )
            );
        }

        // The per-game INI is written from the library record below - it is
        // the authoritative configuration, never a copied bundle default.
        foreach (var (source, target) in files)
        {
            if (!File.Exists(source))
            {
                throw new FileNotFoundException($"Bundle file missing: '{source}'.", source);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target, overwrite: true);
        }

        WriteGameIni(game, Path.Combine(game.Folder, "SteamShim.ini"));
    }

    /// <summary>
    /// Managed launch: mirrors the per-game INI into the launcher's bundle
    /// ( the DLL reads the INI next to itself ) and starts the loader with
    /// explicit --exe and --dll arguments. Returns the spawned process.
    /// </summary>
    public static Process LaunchManaged(GameRecord game, string bundleFolder)
    {
        WriteGameIni(game, Path.Combine(bundleFolder, "SteamShim.ini"));
        var loaderPath = Path.Combine(bundleFolder, "SteamShimLoader.exe");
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
        var loaderPath = Path.Combine(game.Folder, "SteamShimLoader.exe");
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
    public static void RevertStandalone(GameRecord game, bool removeConfigurator)
    {
        foreach (
            var name in RuntimeSet.Select(f =>
                f.X86Relative is null ? f.Source : f.X86Relative + "\\" + Path.GetFileName(f.Source)
            )
        )
        {
            var target = Path.Combine(game.Folder, name);
            if (File.Exists(target))
            {
                File.Delete(target);
            }
        }

        if (removeConfigurator)
        {
            var configurator = Path.Combine(game.Folder, "SteamShimConfigurator.exe");
            if (File.Exists(configurator))
            {
                File.Delete(configurator);
            }
        }

        // The per-game INI is launcher-managed from now on; the game keeps
        // its own original SteamShim.ini untouched because DeployStandalone
        // never deletes - but our deployed copy is removed on revert.
        var deployedIni = Path.Combine(game.Folder, "SteamShim.ini");
        if (File.Exists(deployedIni) && IsLauncherAuthored(game, deployedIni))
        {
            File.Delete(deployedIni);
        }
    }

    private static bool IsLauncherAuthored(GameRecord game, string iniPath) =>
        File.ReadAllText(iniPath).Contains("[Loader]", StringComparison.OrdinalIgnoreCase)
        || File.ReadAllText(iniPath).Contains("[SteamShim]", StringComparison.OrdinalIgnoreCase);

    /// <summary>Writes the per-game INI text to the given path ( the DLL/ loader read it there ).</summary>
    private static void WriteGameIni(GameRecord game, string path) =>
        File.WriteAllText(path, string.IsNullOrWhiteSpace(game.IniText) ? DefaultIni(game) : game.IniText);

    /// <summary>
    /// Ensures the [SteamShim] section of an INI points at the game exe
    /// ( relative form for the standalone zero-argument mode ).
    /// </summary>
    private static void WriteLoaderSection(GameRecord game, string iniPath)
    {
        var lines = File.Exists(iniPath) ? File.ReadAllLines(iniPath).ToList() : [];
        var exeName = Path.GetFileName(game.Exe);
        var written = false;
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].Trim().Equals("Exe=", StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = "Exe=" + exeName;
                written = true;
            }
        }

        if (!written && !lines.Any(l => l.Trim().StartsWith("Exe=", StringComparison.OrdinalIgnoreCase)))
        {
            var section = lines.FindIndex(l =>
                l.Trim().Equals("[Loader]", StringComparison.OrdinalIgnoreCase)
            );
            if (section < 0)
            {
                lines.Add("");
                lines.Add("[Loader]");
                section = lines.Count - 1;
            }

            lines.Insert(section + 1, "Exe=" + exeName);
        }

        File.WriteAllLines(iniPath, lines);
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
