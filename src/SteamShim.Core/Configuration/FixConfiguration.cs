using System.Globalization;

namespace SteamShim;

public sealed record Dlc(uint Id, string Name);

public sealed class FixConfiguration
{
    public uint RealAppId { get; init; }
    public uint FakeAppId { get; init; } = 480;
    public string Language { get; init; } = "english";
    public int BuildId { get; init; }
    public string InstallDir { get; init; } = AppContext.BaseDirectory;
    public string SourceDirectory { get; init; } = AppContext.BaseDirectory;
    public IniDocument SourceIni { get; init; } = new();
    public bool UnlockAllDlc { get; init; }
    public bool PhotonIntegration { get; init; }
    public bool HideModule { get; init; }
    public bool Overlay { get; init; }
    public bool StrictInterfaces { get; init; }
    public IReadOnlyList<Dlc> Dlcs { get; init; } = [];
    public Dictionary<string, bool> Interfaces { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public bool Enabled(string name) => !Interfaces.TryGetValue(name, out var enabled) || enabled;

    public bool Owns(uint id) => id == RealAppId || UnlockAllDlc || Dlcs.Any(dlc => dlc.Id == id);

    public static FixConfiguration Load(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("SteamShim.ini not found", path);
        }

        var ini = IniDocument.Load(path);
        // Configuration flags use this grammar; saved achievement flags also accept "on".
        // Strict by design: invalid values abort with a precise error message.
        bool ReadBoolean(string section, string key, bool fallback = false)
        {
            var raw = ini.Get(section, key, fallback ? "true" : "false");
            return raw.ToLowerInvariant() switch
            {
                "true" or "1" or "yes" => true,
                "false" or "0" or "no" => false,
                _ => throw new FormatException(
                    $"[{section}] {key}: invalid boolean value '{raw}' "
                        + "(allowed: true, false, 1, 0, yes, no)"
                ),
            };
        }

        uint ReadMainUInt32(string key, uint fallback = 0) =>
            uint.Parse(
                ini.Get("Main", key, fallback.ToString(CultureInfo.InvariantCulture)),
                CultureInfo.InvariantCulture
            );

        var realAppId = ReadMainUInt32("RealAppId");
        if (realAppId == 0)
        {
            throw new FormatException("RealAppId must be greater than zero");
        }

        var installDirectory = ini.Get("Main", "InstallDir");
        var sourceDirectory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        return new()
        {
            RealAppId = realAppId,
            FakeAppId = ReadMainUInt32("FakeAppId", 480),
            SourceIni = ini,
            Language = ini.Get("Main", "Language", "english"),
            BuildId = int.Parse(ini.Get("Main", "BuildId", "0"), CultureInfo.InvariantCulture),
            InstallDir = string.IsNullOrWhiteSpace(installDirectory)
                ? sourceDirectory
                : Path.GetFullPath(installDirectory, sourceDirectory),
            SourceDirectory = sourceDirectory,
            UnlockAllDlc = ReadBoolean("Main", "UnlockAllDLC"),
            PhotonIntegration = ReadBoolean("Misc", "PhotonIntegration"),
            HideModule = ReadBoolean("Misc", "HideModule"),
            Overlay = ReadBoolean("Misc", "Overlay"),
            // StrictInterfaces=true disables the append-only fallback: unknown
            // interface versions are then forwarded directly, as in earlier builds.
            StrictInterfaces = ReadBoolean("Misc", "StrictInterfaces"),
            Dlcs = ini.Section("DLC")
                .Select(entry => new Dlc(uint.Parse(entry.Key, CultureInfo.InvariantCulture), entry.Value))
                .ToArray(),
            Interfaces = new[]
            {
                "Apps",
                "User",
                "Utils",
                "Storage",
                "UserStats",
                "Friends",
                "UGC",
                "Inventory",
                "AppTicket",
            }.ToDictionary(
                key => key,
                key => ReadBoolean("Interfaces", key, true),
                StringComparer.OrdinalIgnoreCase
            ),
        };
    }

    public IReadOnlyDictionary<string, string> InitialEnvironment() =>
        new Dictionary<string, string>
        {
            ["SteamAppId"] = RealAppId.ToString(CultureInfo.InvariantCulture),
            ["SteamGameId"] = RealAppId.ToString(CultureInfo.InvariantCulture),
            ["SteamOverlayGameId"] = FakeAppId.ToString(CultureInfo.InvariantCulture),
        };

    public IReadOnlyDictionary<string, string> ConnectedEnvironment() =>
        new Dictionary<string, string>
        {
            ["SteamAppId"] = FakeAppId.ToString(CultureInfo.InvariantCulture),
            ["SteamGameId"] = RealAppId.ToString(CultureInfo.InvariantCulture),
        };

    public static void ApplyEnvironment(IReadOnlyDictionary<string, string> values)
    {
        foreach (var (name, value) in values)
        {
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    // The sample compares the app bits, then replaces the complete CGameID.
    public ulong RewriteFriendGame(ulong gameId) =>
        (gameId & 0xFFFFFF) == FakeAppId ? unchecked((ulong)(long)(int)RealAppId) : gameId;
}
