using System.Diagnostics;
using System.Text;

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
        "unitycrashhandler",
        "launchersetup",
        "setup",
        "unins",
        "redist",
        "dxsetup",
        "vc_redist",
        "install",
    ];

    public static IList<ExeCandidate> ScanExecutables(string folder)
    {
        var candidates = new List<ExeCandidate>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.exe", SearchOption.AllDirectories).Take(200))
        {
            try
            {
                var info = new FileInfo(file);
                using var stream = File.OpenRead(file);
                var reader = new BinaryReader(stream);
                stream.Position = 0x3C;
                var peOffset = reader.ReadInt32();
                stream.Position = peOffset + 4;
                var machine = reader.ReadUInt16();
                var arch = machine switch
                {
                    0x8664 => "x64",
                    0x014C => "x86",
                    _ => null,
                };
                if (arch is null)
                {
                    continue;
                }

                var name = Path.GetFileNameWithoutExtension(file);
                var ignored = IgnoredNameParts.Any(part =>
                    name.Contains(part, StringComparison.OrdinalIgnoreCase)
                );
                var hasIcon = stream.Length > 0 && HasIcon(stream, reader);
                var score = 0;
                if (!ignored)
                {
                    score += 100;
                }

                score += hasIcon ? 30 : 0;
                score += arch == "x64" ? 5 : 0;
                score += (int)Math.Min(info.Length / (1024L * 1024L), 60);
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
            catch (IOException)
            {
                // Unreadable or locked executables are skipped silently.
            }
        }

        return candidates.OrderByDescending(c => c.Score).ToList();
    }

    /// <summary>RT_ICON presence check: an icon resource usually marks the real game executable.</summary>
    private static bool HasIcon(FileStream stream, BinaryReader reader)
    {
        try
        {
            stream.Position = 0x3C;
            var peOffset = reader.ReadInt32();
            stream.Position = peOffset + 4 + 16;
            var optionalHeaderSize = reader.ReadUInt16();
            var sectionOffset = peOffset + 4 + 20 + optionalHeaderSize;
            stream.Position = peOffset + 4 + 20 + 92;
            var directories = reader.ReadUInt32();
            stream.Position = peOffset + 4 + 20 + 96 + 8;
            var resourceRva = reader.ReadUInt32();
            if (directories < 3 || resourceRva == 0)
            {
                return false;
            }

            stream.Position = sectionOffset;
            for (int i = 0; i < directories && i < 16; i++)
            {
                stream.Position = sectionOffset + i * 40 + 12;
                var virtualAddress = reader.ReadUInt32();
                if (virtualAddress != resourceRva)
                {
                    continue;
                }

                stream.Position = sectionOffset + i * 40 + 20;
                var rawPointer = reader.ReadUInt32();
                stream.Position = rawPointer + 12 + 4;
                // Resource tree level 1 is the icon type ( ID 3 ) or cursor ( 1 ).
                var namedCount = reader.ReadUInt16();
                var idCount = reader.ReadUInt16();
                stream.Position = rawPointer + 12 + 16;
                for (int e = 0; e < idCount; e++)
                {
                    if (reader.ReadUInt16() is 3)
                    {
                        return true;
                    }

                    stream.Position += 8;
                }

                _ = namedCount;
                return false;
            }

            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>Reads the product name from the version resource, used as the default title.</summary>
    public static string SuggestTitle(string exePath)
    {
        var info = FileVersionInfo.GetVersionInfo(exePath);
        var product = info.ProductName?.Trim();
        var description = info.FileDescription?.Trim();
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
    public static long DetectAppId(string folder)
    {
        var appIdFile = Path.Combine(folder, "steam_appid.txt");
        if (File.Exists(appIdFile))
        {
            var text = File.ReadAllText(appIdFile).Trim();
            if (long.TryParse(text, out var appId) && appId > 0)
            {
                return appId;
            }
        }

        var iniPath = Path.Combine(folder, "SteamShim.ini");
        if (File.Exists(iniPath))
        {
            foreach (var line in File.ReadAllLines(iniPath))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("RealAppId", StringComparison.OrdinalIgnoreCase))
                {
                    var value = trimmed.Split('=', 2).Last().Trim();
                    if (long.TryParse(value, out var appId) && appId > 0)
                    {
                        return appId;
                    }
                }
            }
        }

        return 0;
    }

    /// <summary>Imports the game folder's existing SteamShim.ini ( lossless ), or returns null.</summary>
    public static string? ImportExistingIni(string folder)
    {
        var iniPath = Path.Combine(folder, "SteamShim.ini");
        return File.Exists(iniPath) ? File.ReadAllText(iniPath) : null;
    }
}
