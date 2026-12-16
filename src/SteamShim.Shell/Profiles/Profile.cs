using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SteamShim.Shell.Profiles;

[JsonSourceGenerationOptions(
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false,
    WriteIndented = true
)]
[JsonSerializable(typeof(Preferences))]
internal sealed partial class ProfileJsonContext : JsonSerializerContext;

// Keep catalog notes and UI preferences separate from runtime configuration.
internal sealed class Profile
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
    internal const string Game = "Profile.Game";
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

    // Use the same ownership boundary for importing and for cleaning up an old embedded INI.
    private static readonly string[] LoaderKeys =
    [
        "Method",
        "Dll",
        "Inject",
        "Bootstrap",
        "SpoofParent",
        "Log",
        "PollMs",
        "Linger",
        "Verify",
        "Debug",
        "Hidden",
        "Minimize",
        "NoWait",
        "Verbose",
        "Quiet",
        "RemoveSteamAppId",
    ];

    private static readonly Dictionary<string, string[]> ProfileFields = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Main"] = ["Language", "BuildId", "InstallDir", "FakeAppId", "UnlockAllDLC"],
        ["Misc"] = ["HideModule", "PhotonIntegration", "StrictInterfaces"],
        ["Loader"] = LoaderKeys,
        // Profiles written by earlier builds keep their loader options under
        // the legacy section name.
        ["SteamShim"] = LoaderKeys,
        ["Reconstruction"] = ["DataDirectory"],
        [Game] = ["Executable", "Arguments", "WorkingFolder", "AppId", "Overlay"],
    };

    internal static bool IsProfileKey(string section, string key)
    {
        if (section.Equals(Options, StringComparison.OrdinalIgnoreCase))
            return InterfaceNames.Contains(key, StringComparer.OrdinalIgnoreCase);
        if (section.Equals(Catalog, StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0;
        return ProfileFields.TryGetValue(section, out var fields)
            && fields.Contains(key, StringComparer.OrdinalIgnoreCase);
    }

    private Action<Preferences>? saveManaged;
    public bool IsManaged => saveManaged != null;
    internal string? GameTitle { get; private set; }
    private string? gameFolder;

    internal string ExplorerPath(string value, string installDir)
    {
        if (value.Length == 0 || System.IO.Path.IsPathRooted(value))
            return value;
        var folder = System.IO.Path.IsPathFullyQualified(installDir) ? installDir : gameFolder;
        if (folder == null || !System.IO.Path.IsPathFullyQualified(folder))
            return value;
        return System.IO.Path.Combine(folder, value);
    }

    // The launcher supplies the library save callback. The editor only sees profile data.
    internal void AttachGame(string title, string folder, Action<Preferences>? save = null)
    {
        GameTitle = title;
        gameFolder = folder;
        IsStandaloneIni = save == null;
        saveManaged = save;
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

    internal static Preferences ReadIni(IniFile doc) =>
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
            FakeAppId = doc.Get("Main", "FakeAppId") ?? "480",
            UnlockAllDlc = Flag(doc, "Main", "UnlockAllDLC"),
            HideModule = Flag(doc, "Misc", "HideModule"),
            PhotonIntegration = Flag(doc, "Misc", "PhotonIntegration"),
            StrictInterfaces = Flag(doc, "Misc", "StrictInterfaces"),
            Method = Loader(doc, "Method") ?? "auto",
            Dlls = Loader(doc, "Dll") ?? "",
            Inject = Loader(doc, "Inject") ?? "",
            Bootstrap = Loader(doc, "Bootstrap") ?? "",
            SpoofParent = Loader(doc, "SpoofParent") ?? "",
            Log = Loader(doc, "Log") ?? "",
            PollMs = Loader(doc, "PollMs") ?? "25",
            Linger = Loader(doc, "Linger") ?? "5",
            Verify = LoaderFlag(doc, "Verify", true),
            Debug = LoaderFlag(doc, "Debug", false),
            Hidden = LoaderFlag(doc, "Hidden", false),
            Minimize = LoaderFlag(doc, "Minimize", false),
            NoWait = LoaderFlag(doc, "NoWait", false),
            Verbose = LoaderFlag(doc, "Verbose", false),
            Quiet = LoaderFlag(doc, "Quiet", false),
            RemoveSteamAppId = LoaderFlag(doc, "RemoveSteamAppId", false),
            Interfaces = InterfaceNames.Where(name => Flag(doc, Options, name)).ToArray(),
            Dlc = doc.Section(Catalog).Select(kv => new AddOn(kv.Key, kv.Value)).ToArray(),
        };

    // Loader keys live in [Loader]; profiles written by earlier builds carry
    // the legacy section name instead - read whichever exists.
    private static string? Loader(IniFile doc, string key) =>
        doc.Get("Loader", key) ?? doc.Get("SteamShim", key);

    private static bool LoaderFlag(IniFile doc, string key, bool fallback) =>
        Loader(doc, key) is { } raw ? Truthy(raw, key) : fallback;

    private static bool Truthy(string raw, string key) =>
        raw.ToLowerInvariant() switch
        {
            "false" or "0" or "no" => false,
            "true" or "1" or "yes" => true,
            _ => throw new InvalidDataException($"Invalid value for {key} in the loader section."),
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

    internal IniFile ComposeIni(Preferences values)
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
        Put("Main", "FakeAppId", values.FakeAppId, Saved.FakeAppId);
        PutFlag(doc, "Main", "UnlockAllDLC", values.UnlockAllDlc, Saved.UnlockAllDlc);
        PutFlag(doc, "Misc", "HideModule", values.HideModule, Saved.HideModule);
        PutFlag(doc, "Misc", "PhotonIntegration", values.PhotonIntegration, Saved.PhotonIntegration);
        PutFlag(doc, "Misc", "StrictInterfaces", values.StrictInterfaces, Saved.StrictInterfaces);
        Put("Reconstruction", "DataDirectory", values.DataDirectory, Saved.DataDirectory);
        Put(Game, "Executable", values.Executable, Saved.Executable);
        Put(Game, "Arguments", values.Arguments, Saved.Arguments);
        Put(Game, "WorkingFolder", values.WorkingFolder, Saved.WorkingFolder);
        Put(Game, "AppId", values.AppId, Saved.AppId);
        if (ini == null || Saved.Overlay != values.Overlay)
            doc.Set(Game, "Overlay", values.Overlay ? "true" : null);
        // Loader options: write into the section the document already uses
        // ( legacy [SteamShim] ), or [Loader] for fresh and migrated files.
        var loader = doc.HasSection("SteamShim") && !doc.HasSection("Loader") ? "SteamShim" : "Loader";
        Put(loader, "Method", values.Method, Saved.Method);
        Put(loader, "Dll", values.Dlls, Saved.Dlls);
        Put(loader, "Inject", values.Inject, Saved.Inject);
        Put(loader, "Bootstrap", values.Bootstrap, Saved.Bootstrap);
        Put(loader, "SpoofParent", values.SpoofParent, Saved.SpoofParent);
        Put(loader, "Log", values.Log, Saved.Log);
        Put(loader, "PollMs", values.PollMs, Saved.PollMs);
        Put(loader, "Linger", values.Linger, Saved.Linger);
        // Verify defaults to TRUE when the key is absent: false must be
        // written explicitly, or the INI round-trip would read it back as true.
        if (ini == null || Saved.Verify != values.Verify)
            doc.Set(loader, "Verify", values.Verify ? "true" : "false");
        PutFlag(doc, loader, "Debug", values.Debug, Saved.Debug);
        PutFlag(doc, loader, "Hidden", values.Hidden, Saved.Hidden);
        PutFlag(doc, loader, "Minimize", values.Minimize, Saved.Minimize);
        PutFlag(doc, loader, "NoWait", values.NoWait, Saved.NoWait);
        PutFlag(doc, loader, "Verbose", values.Verbose, Saved.Verbose);
        PutFlag(doc, loader, "Quiet", values.Quiet, Saved.Quiet);
        PutFlag(doc, loader, "RemoveSteamAppId", values.RemoveSteamAppId, Saved.RemoveSteamAppId);

        void PutFlag(IniFile document, string section, string key, bool value, bool old)
        {
            if (ini == null || old != value)
                document.Set(section, key, value ? "true" : null);
        }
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
            GameTitle = null;
            gameFolder = null;
            saveManaged = null;
        }
        Saved = values;
        Path = path;
    }
}
