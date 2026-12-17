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

        return Build(IniDocument.Load(path), Path.GetDirectoryName(Path.GetFullPath(path))!);
    }

    internal static FixConfiguration LoadText(string text, string sourceDirectory) =>
        Build(IniDocument.Parse(text), Path.GetFullPath(sourceDirectory));

    // Managed launcher launches pass the runtime INI through a named memory
    // mapping instead of writing it next to the loader. Standalone/direct
    // launches have no mapping in the environment and keep reading the file.
    internal static FixConfiguration LoadConfigured(string path)
    {
        var sourceDirectory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var mapName = Environment.GetEnvironmentVariable(IniMap.EnvironmentVariable);
        if (string.IsNullOrEmpty(mapName))
        {
            // HideModule transport: the loader creates a per-process mapping and
            // the shim derives its name from its own PID. Nothing advertises it
            // through the environment or with a product-prefixed object name.
            string? processText = IniMap.ReadForProcess(Environment.ProcessId);
            return processText is not null ? LoadText(processText, sourceDirectory) : Load(path);
        }
        string text;
        try
        {
            text = IniMap.Read(mapName);
        }
        catch (Exception error)
            when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new InvalidDataException(
                $"The in-memory runtime configuration '{mapName}' could not be read.",
                error
            );
        }
        return LoadText(text, sourceDirectory);
    }

    private static FixConfiguration Build(IniDocument ini, string sourceDirectory)
    {
        // Strict by design: invalid values abort with a precise error message.
        bool ReadBoolean(string section, string key, bool fallback = false)
        {
            var raw = ini.Get(section, key, fallback ? "true" : "false");
            if (!IniSchema.IsValidBool(raw))
                throw new FormatException(
                    $"[{section}] {key}: invalid boolean value '{raw}' "
                        + "(allowed: true, false, 1, 0, yes, no, on, off)"
                );
            return IniSchema.FromIni(raw);
        }

        if (!ProfileNumbers.TryId(ini.Get("Main", "RealAppId"), out var realAppId))
            throw new FormatException("RealAppId must be a positive decimal ID.");
        if (!ProfileNumbers.TryId(ini.Get("Main", "FakeAppId", "480"), out var fakeAppId))
            throw new FormatException("FakeAppId must be a positive decimal ID.");
        if (!ProfileNumbers.TryNonNegativeInt(ini.Get("Main", "BuildId", "0"), out var buildId))
            throw new FormatException("BuildId must be a decimal number from 0 to 2147483647.");

        var installDirectory = ini.Get("Main", "InstallDir");
        var dlcs = new List<Dlc>();
        foreach (var entry in ini.Section("DLC"))
        {
            // Same unsigned grammar as RealAppId/FakeAppId: a malformed DLC
            // key must not abort the initialization with a raw parser error.
            if (!ProfileNumbers.TryId(entry.Key, out var dlcId))
                throw new FormatException(
                    $"[DLC] invalid app id '{entry.Key}': must be a positive decimal ID."
                );
            dlcs.Add(new Dlc(dlcId, entry.Value));
        }

        return new()
        {
            RealAppId = realAppId,
            FakeAppId = fakeAppId,
            SourceIni = ini,
            Language = ini.Get("Main", "Language", "english"),
            BuildId = buildId,
            InstallDir = string.IsNullOrWhiteSpace(installDirectory)
                ? sourceDirectory
                : Path.GetFullPath(installDirectory, sourceDirectory),
            SourceDirectory = sourceDirectory,
            UnlockAllDlc = ReadBoolean("Main", "UnlockAllDLC"),
            PhotonIntegration = ReadBoolean("Misc", "PhotonIntegration"),
            HideModule = ReadBoolean("Misc", "HideModule"),
            Overlay = ReadBoolean("Misc", "Overlay"),
            Dlcs = dlcs,
            Interfaces = IniSchema.SupportedInterfaces.ToDictionary(
                key => key,
                key => ReadBoolean("Interfaces", key, true),
                StringComparer.OrdinalIgnoreCase
            ),
        };
    }

    internal string ResolveDataDirectory()
    {
        var value = DataDirectoryPath.Select(
            SourceIni.Get("Storage", "DataDirectory"),
            SourceIni.Get("Reconstruction", "DataDirectory")
        );
        return DataDirectoryPath.Resolve(
            value.Length == 0 ? DataDirectoryPath.Default(RealAppId) : value,
            SourceDirectory
        );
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
    // CGameID packs the app id into its low 24 bits: mask the id into that
    // field instead of letting a raw (ulong)(long)(int) cast spill app ids
    // beyond 2^24 into the type/mod bits ( every real Steam app id fits -
    // the conversion is unchanged for all of them, but can no longer produce
    // a sign-extended garbage game id ).
    public ulong RewriteFriendGame(ulong gameId) =>
        (gameId & 0xFFFFFF) == FakeAppId ? RealAppId & 0xFFFFFF : gameId;
}
