using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SteamShim.Shell.ViewModels;

public sealed record AddOn(string Id, string Name);

public sealed record Preferences
{
    public string Language { get; init; } = "english";
    public string BuildId { get; init; } = "0";
    public string InstallDir { get; init; } = "";
    public string DataDirectory { get; init; } = "";
    public string Executable { get; init; } = "";
    public string WorkingFolder { get; init; } = "";
    public string Arguments { get; init; } = "";
    public string AppId { get; init; } = "";
    public bool Overlay { get; init; }
    public string[] Interfaces { get; init; } = [];
    public AddOn[] Dlc { get; init; } = [];

    public void Validate()
    {
        if (
            Language == null
            || InstallDir == null
            || DataDirectory == null
            || Executable == null
            || WorkingFolder == null
            || Arguments == null
            || AppId == null
            || Interfaces == null
            || Dlc == null
            || Dlc.Any(x => x == null || x.Name == null || x.Id == null)
        )
            throw new InvalidDataException("This profile is missing values.");
        if (BuildError(BuildId) is { } buildError)
            throw new InvalidDataException(buildError);
        if (AppError(AppId) is { } appError)
            throw new InvalidDataException(appError);
        var ids = new HashSet<uint>();
        foreach (var item in Dlc)
        {
            if (!Number(item.Id, out var id) || id == 0 || !ids.Add(id))
                throw new InvalidDataException("Each DLC entry needs a unique positive numeric ID.");
        }
        if (
            Interfaces.Except(Profile.InterfaceNames).Any()
            || Interfaces.Distinct().Count() != Interfaces.Length
        )
            throw new InvalidDataException("This profile contains an unknown or duplicate interface.");
    }

    internal static string? BuildError(string? value) =>
        Number(value, out _) ? null : "Enter a whole number from 0 to 4294967295.";

    internal static string? AppError(string value) =>
        value.Length == 0 || Number(value, out var id) && id > 0
            ? null
            : "Enter a positive App ID or leave it blank.";

    internal static bool Number(string? text, out uint value) =>
        uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
}

[JsonSourceGenerationOptions(
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false,
    WriteIndented = true
)]
[JsonSerializable(typeof(Preferences))]
internal sealed partial class ProfileJsonContext : JsonSerializerContext;

// Keep catalog notes and UI preferences separate from runtime configuration.
internal sealed partial class Profile
{
    public static readonly string[] InterfaceNames =
    [
        "Apps",
        "User",
        "Utils",
        "Storage",
        "UserStats",
        "Friends",
        "UGC",
        "Inventory",
        "AppTicket",
    ];
    private const string Game = "Profile.Game";
    private const string Options = "Profile.Interfaces";
    private const string Catalog = "Profile.DLC";

    // The editor can reuse and edit the arrays on Saved. Keep an independent baseline
    // for deciding which parts of an existing document need to be written.
    private sealed class IniSnapshot(IniFile document, Preferences values)
    {
        public IniFile Document { get; } = document;
        public AddOn[] Dlc { get; } = [.. values.Dlc];
        public string[] Interfaces { get; } = [.. values.Interfaces];
    }

    private IniSnapshot? ini;
    private byte[]? json;
    public string? Path { get; private set; }
    public Preferences Saved { get; private set; }
    internal bool HasProfileValues => ini?.Document.AnyKey(IsProfileKey) == true;
    public bool IsStandaloneIni { get; private set; }

    public Profile(string? path = null, Preferences? initial = null)
    {
        Path = path == null ? null : System.IO.Path.GetFullPath(path);
        Saved = initial ?? new();
    }

    public static Profile Open(string path)
    {
        if (IsIni(path))
            return ReadIniSnapshot(path, File.ReadAllBytes(path));
        var profile = new Profile(path) { json = File.ReadAllBytes(path) };
        try
        {
            var text = IniFile.DecodeText(profile.json, out _, allowLegacy: false);
            profile.Saved = JsonSerializer.Deserialize(text, ProfileJsonContext.Default.Preferences)
                ?? throw new InvalidDataException("Invalid preferences file.");
        }
        catch (DecoderFallbackException error)
        {
            throw new InvalidDataException("The preferences file contains invalid Unicode text.", error);
        }
        profile.Saved.Validate();
        return profile;
    }

    internal static Profile ReadIniSnapshot(string path, byte[] bytes)
    {
        var profile = new Profile(path);
        var doc = IniFile.FromBytes(profile.Path!, bytes);
        doc.ValidateForEditing(checkSectionHeaders: true);
        profile.Saved = ReadIni(doc);
        profile.Saved.Validate();
        profile.ini = new(doc, profile.Saved);
        return profile;
    }

    private static Preferences ReadIni(IniFile doc) =>
        new Preferences
        {
            Language = doc.Get("Main", "Language") ?? "english",
            BuildId = doc.Get("Main", "BuildId") ?? "0",
            InstallDir = doc.Get("Main", "InstallDir") ?? "",
            DataDirectory = doc.Get("Reconstruction", "DataDirectory") ?? "",
            Executable = doc.Get(Game, "Executable") ?? "",
            Arguments = doc.Get(Game, "Arguments") ?? "",
            WorkingFolder = doc.Get(Game, "WorkingFolder") ?? "",
            AppId = doc.Get(Game, "AppId") ?? "",
            Overlay = Flag(doc, Game, "Overlay"),
            Interfaces = InterfaceNames.Where(name => Flag(doc, Options, name)).ToArray(),
            Dlc = doc.Section(Catalog).Select(kv => new AddOn(kv.Key, kv.Value)).ToArray(),
        };

    private static bool Flag(IniFile doc, string section, string key) =>
        doc.Get(section, key)?.ToLowerInvariant() switch
        {
            null or "false" or "0" or "no" => false,
            "true" or "1" or "yes" => true,
            _ => throw new InvalidDataException($"Invalid value for {key} in [{section}]."),
        };

    private static bool IsIni(string path)
    {
        if (path.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))
            return true;
        if (path.EndsWith(".gui.json", StringComparison.OrdinalIgnoreCase))
            return false;
        throw new InvalidDataException("Choose an .ini or .gui.json file.");
    }

    private IniFile ComposeIni(Preferences values)
    {
        var doc = ini?.Document.Copy() ?? IniFile.Parse("");
        void Put(string section, string key, string value, string old)
        {
            if (ini == null || old != value)
                doc.Set(section, key, value);
        }
        if (values.Language.Length == 0)
            doc.SetValue("Main", "Language", "");
        else
            Put("Main", "Language", values.Language, Saved.Language);
        Put("Main", "BuildId", values.BuildId, Saved.BuildId);
        Put("Main", "InstallDir", values.InstallDir, Saved.InstallDir);
        Put("Reconstruction", "DataDirectory", values.DataDirectory, Saved.DataDirectory);
        Put(Game, "Executable", values.Executable, Saved.Executable);
        Put(Game, "Arguments", values.Arguments, Saved.Arguments);
        Put(Game, "WorkingFolder", values.WorkingFolder, Saved.WorkingFolder);
        Put(Game, "AppId", values.AppId, Saved.AppId);
        if (ini == null || Saved.Overlay != values.Overlay)
            doc.Set(Game, "Overlay", values.Overlay ? "true" : null);
        foreach (var name in InterfaceNames)
        {
            var enabled = values.Interfaces.Contains(name);
            if (ini == null || enabled != ini.Interfaces.Contains(name))
                doc.Set(Options, name, enabled ? "true" : null);
        }
        if (ini == null || !values.Dlc.SequenceEqual(ini.Dlc))
            doc.ReplaceSectionValues(
                Catalog,
                values.Dlc.Select(item => KeyValuePair.Create(item.Id, item.Name))
            );

        // Resetting the last supported key must still leave an importable profile.
        // Never legitimize an unrelated INI simply by opening it for inspection.
        if ((IsStandaloneIni || HasProfileValues) && !doc.AnyKey(IsProfileKey))
            doc.SetValue("Main", "Language", values.Language);
        return doc;
    }

    public void Save(string path, Preferences values, bool requireNew = false)
    {
        values.Validate();
        path = System.IO.Path.GetFullPath(path);
        var same = string.Equals(
            Path,
            path,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal
        );
        if (same && saveManaged != null)
        {
            saveManaged(values);
            Saved = values;
            return;
        }
        var createOnly = requireNew || (same && ini == null && json == null);
        using var creation = createOnly ? AtomicFile.AcquireDocumentWriter(path) : null;
        if (createOnly && requireNew && File.Exists(path))
            throw new IOException(
                $"“{System.IO.Path.GetFileName(path)}” already exists. Select the existing file in Save as to replace it, or choose another name."
            );
        if (IsIni(path))
        {
            var doc = ComposeIni(values);
            doc.Save(path, createOnly);
            ini = new(doc, values);
            json = null;
        }
        else
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(values, ProfileJsonContext.Default.Preferences);
            if (createOnly)
                AtomicFile.Create(path, bytes);
            else
                AtomicFile.SaveDocument(path, bytes, same ? json : null);
            json = bytes;
            ini = null;
        }
        if (!same)
        {
            IsStandaloneIni = false;
            gameFolder = null;
            saveManaged = null;
        }
        Saved = values;
        Path = path;
    }
}
