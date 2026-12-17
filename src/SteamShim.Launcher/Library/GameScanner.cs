using System.Diagnostics;
using System.Reflection.PortableExecutable;

namespace SteamShim.Launcher.Library;

/// <summary>
/// Scans a game folder: finds executable candidates ( PE architecture, icon
/// presence, size-based ranking ), imports an existing SteamShim.ini or
/// steam_appid.txt and reads the product name for a first title suggestion.
/// </summary>
public static class GameScanner
{
    private static readonly string[] IgnoredNameParts =
    [
        "crashhandler",
        "crashreportclient",
        "unitycrashhandler",
        "launchersetup",
        "setup",
        "unins",
        "redist",
        "dxsetup",
        "vc_redist",
        "install",
        // The launcher's own runtime may already sit in a standalone game
        // folder. It must never be mistaken for the game executable.
        "steamshim",
    ];

    // Names that usually describe a wrapper around the real game. A wrapper is
    // only penalized, not excluded: some games really do ship Launcher.exe as
    // their only executable.
    private static readonly string[] WrapperNameParts = ["launcher", "bootstrap", "updater", "reportclient"];

    // Known helper locations from redistributable/installer/fix bundles. Their
    // executables are never the game, even when their names look plausible.
    private static readonly string[] HelperDirectories =
    [
        "_commonredist",
        "_originalfix_backup",
        "redist",
        "vcredist",
        "directx",
        "fix repair",
        "support",
        "installers",
    ];

    public static IList<ExeCandidate> ScanExecutables(string folder)
    {
        var candidates = new List<ExeCandidate>();
        var fullFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        foreach (var file in Directory.EnumerateFiles(folder, "*.exe", options))
        {
            try
            {
                var info = new FileInfo(file);
                using var stream = File.OpenRead(file);
                using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
                var headers = pe.PEHeaders;
                if (headers.PEHeader == null || headers.IsDll)
                    continue;
                var arch = headers.CoffHeader.Machine switch
                {
                    Machine.Amd64 => "x64",
                    Machine.I386 => "x86",
                    _ => null,
                };
                if (arch is null)
                {
                    continue;
                }

                var name = Path.GetFileNameWithoutExtension(file);
                var relative = Path.GetRelativePath(fullFolder, file);
                var directory = Path.GetDirectoryName(relative) ?? "";
                var segments = directory.Split(
                    [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                    StringSplitOptions.RemoveEmptyEntries
                );
                var ignored = IgnoredNameParts.Any(part =>
                    name.Contains(part, StringComparison.OrdinalIgnoreCase)
                );
                var helperDirectory = segments.Any(segment =>
                    HelperDirectories.Contains(segment, StringComparer.OrdinalIgnoreCase)
                );
                var wrapper = WrapperNameParts.Any(part =>
                    name.Contains(part, StringComparison.OrdinalIgnoreCase)
                );
                var normalizedName = NormalizeName(name);
                var normalizedFolder = NormalizeName(Path.GetFileName(Path.GetDirectoryName(file)));
                var nameKind =
                    normalizedName.Length > 0
                    && normalizedFolder.Length > 0
                    && (
                        normalizedFolder.Contains(normalizedName, StringComparison.Ordinal)
                        || normalizedName.Contains(normalizedFolder, StringComparison.Ordinal)
                    );
                var executableDirectory = Path.GetDirectoryName(file)!;
                var looksLikeGameData =
                    File.Exists(Path.Combine(executableDirectory, "UnityPlayer.dll"))
                    || Directory.Exists(Path.Combine(executableDirectory, name + "_Data"))
                    || File.Exists(Path.Combine(executableDirectory, "steam_api64.dll"))
                    || File.Exists(Path.Combine(executableDirectory, "steam_api.dll"))
                    || File.Exists(Path.Combine(executableDirectory, "data.win"))
                    || Directory.EnumerateFiles(executableDirectory, "*.pck").Any();
                var hasIcon = HasIcon(stream, headers);
                var score = 0;
                if (!ignored && !helperDirectory)
                {
                    score += 100;
                }

                score += hasIcon ? 30 : 0;
                score += arch == "x64" ? 5 : 0;
                score += (int)Math.Min(info.Length / (1024L * 1024L), 60);
                score += nameKind ? 35 : 0;
                score += looksLikeGameData ? 20 : 0;
                score -= Math.Min(segments.Length * 3, 15);
                if (wrapper && !nameKind)
                {
                    score -= 60;
                }
                if (ignored || helperDirectory)
                {
                    score -= 150;
                }
                candidates.Add(
                    new ExeCandidate
                    {
                        Path = file,
                        Arch = arch,
                        SizeBytes = info.Length,
                        HasIcon = hasIcon,
                        Score = score,
                    }
                );
            }
            catch (Exception error)
                when (error is IOException or BadImageFormatException or UnauthorizedAccessException)
            {
                // Unreadable or locked executables are skipped silently.
            }
        }

        return candidates
            .OrderByDescending(c => c.Score)
            .ThenBy(c => c.Path, StringComparer.OrdinalIgnoreCase)
            .Take(200)
            .ToList();
    }

    private static string NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "";
        var builder = new System.Text.StringBuilder(name.Length);
        foreach (var character in name)
        {
            if (char.IsLetterOrDigit(character))
                builder.Append(char.ToLowerInvariant(character));
        }
        return builder.ToString();
    }

    /// <summary>PE machine architecture of one executable, or an empty string when unreadable.</summary>
    internal static string ReadArchitecture(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "";
        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            var headers = pe.PEHeaders;
            if (headers.PEHeader == null || headers.IsDll)
                return "";
            return headers.CoffHeader.Machine switch
            {
                Machine.Amd64 => "x64",
                Machine.I386 => "x86",
                _ => "",
            };
        }
        catch (Exception error)
            when (error
                    is IOException
                        or BadImageFormatException
                        or UnauthorizedAccessException
                        or ArgumentException
                        or NotSupportedException
            )
        {
            return "";
        }
    }

    /// <summary>RT_ICON presence check: an icon resource usually marks the real game executable.</summary>
    private static bool HasIcon(FileStream stream, PEHeaders headers)
    {
        var resources = headers.PEHeader!.ResourceTableDirectory;
        if (
            resources.Size < 16
            || !headers.TryGetDirectoryOffset(resources, out var start)
            || start < 0
            || start > stream.Length - resources.Size
        )
            return false;

        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        stream.Position = start + 12L;
        var namedCount = reader.ReadUInt16();
        var idCount = reader.ReadUInt16();
        if (16 + 8 * (namedCount + idCount) > resources.Size)
            return false;
        stream.Position += 8L * namedCount;
        for (int i = 0; i < idCount; i++)
        {
            var id = reader.ReadUInt32();
            var target = reader.ReadUInt32();
            if (id == 3 && (target & 0x80000000) != 0 && (target & 0x7fffffff) <= resources.Size - 16)
                return true;
        }
        return false;
    }

    /// <summary>Reads the product name from the version resource, used as the default title.</summary>
    public static string SuggestTitle(string exePath)
    {
        FileVersionInfo? info = null;
        try
        {
            info = FileVersionInfo.GetVersionInfo(exePath);
        }
        catch (Exception error)
            when (error
                    is IOException
                        or UnauthorizedAccessException
                        or ArgumentException
                        or System.ComponentModel.Win32Exception
            )
        {
            // The folder still supplies a title if the file disappears after scanning.
        }
        var product = info?.ProductName?.Trim();
        var description = info?.FileDescription?.Trim();
        // Version resources of engine runtimes often carry generic names
        // ( "Steam Half-Life Launcher", "Unity Player" ) - the folder name is
        // the better identity in those cases.
        var generic = new[] { "launcher", "player", "redist", "setup", "application" };
        var folder = Path.GetFileName(Path.GetDirectoryName(exePath));
        if (
            !string.IsNullOrWhiteSpace(product)
            && !generic.Any(g => product.Contains(g, StringComparison.OrdinalIgnoreCase))
        )
        {
            return product;
        }

        if (
            !string.IsNullOrWhiteSpace(description)
            && !generic.Any(g => description.Contains(g, StringComparison.OrdinalIgnoreCase))
        )
        {
            return description;
        }

        return string.IsNullOrWhiteSpace(folder) ? Path.GetFileNameWithoutExtension(exePath) : folder;
    }

    /// <summary>Best-effort AppID import: steam_appid.txt, then the existing INI's RealAppId.</summary>
    public static long DetectAppId(string folder) => DetectAppId(folder, null);

    /// <summary>
    /// Best-effort AppID import. The steam_appid.txt next to the selected
    /// executable wins over the game-folder root file because the loader and
    /// the game itself resolve the trap file relative to the executable.
    /// </summary>
    public static long DetectAppId(string folder, string? exePath)
    {
        if (FindSteamAppIdFile(folder, exePath) is { } file)
        {
            try
            {
                var text = File.ReadAllText(file).Trim();
                if (ProfileNumbers.TryId(text, out var appId))
                    return appId;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        try
        {
            return ReadAppId(ImportExistingIni(folder));
        }
        catch (Exception error)
            when (error is IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException)
        {
            return 0;
        }
    }

    /// <summary>
    /// The steam_appid.txt used for detection, preferring the file next to the
    /// selected executable over the one in the selected game folder.
    /// </summary>
    internal static string? FindSteamAppIdFile(string folder, string? exePath)
    {
        var files = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            try
            {
                var fullExe = Path.IsPathRooted(exePath)
                    ? Path.GetFullPath(exePath)
                    : Path.GetFullPath(Path.Combine(folder, exePath));
                files.Add(Path.Combine(Path.GetDirectoryName(fullExe)!, "steam_appid.txt"));
            }
            catch (Exception error)
                when (error is ArgumentException or NotSupportedException or PathTooLongException) { }
        }

        try
        {
            files.Add(Path.Combine(Path.GetFullPath(folder), "steam_appid.txt"));
        }
        catch (Exception error)
            when (error is ArgumentException or NotSupportedException or PathTooLongException) { }

        return files.Distinct(StringComparer.OrdinalIgnoreCase).FirstOrDefault(File.Exists);
    }

    internal static long ReadAppId(string? ini) =>
        ini != null && ProfileNumbers.TryId(IniDocument.Parse(ini).Get("Main", "RealAppId"), out var id)
            ? id
            : 0;

    /// <summary>Imports the game folder's existing SteamShim.ini ( lossless ), or returns null.</summary>
    public static string? ImportExistingIni(string folder)
    {
        var iniPath = Path.Combine(folder, "SteamShim.ini");
        return File.Exists(iniPath) ? IniFile.Load(iniPath).ToString() : null;
    }
}
