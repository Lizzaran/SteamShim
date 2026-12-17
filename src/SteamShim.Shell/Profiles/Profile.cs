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
    public static readonly string[] InterfaceNames = [.. IniSchema.SupportedInterfaces];

    // The profile format uses ONLY the runtime sections of the documented
    // template: the game start data lives in [Loader] ( Exe/Args/WorkDir ),
    // the identity in [Main] RealAppId, the overlay switch in [Misc],
    // interface switches in [Interfaces] and DLC notes in [DLC]. There are no
    // GUI-private sections.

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
        "Exe",
        "Args",
        "WorkDir",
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
        "ShowConsole",
        "Minimize",
        "NoWait",
        "Verbose",
        "Quiet",
        "RemoveSteamAppId",
    ];

    private static readonly Dictionary<string, string[]> ProfileFields = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Main"] = ["Language", "BuildId", "InstallDir", "FakeAppId", "UnlockAllDLC", "RealAppId"],
        ["Misc"] = ["HideModule", "Overlay"],
        ["Loader"] = LoaderKeys,
        // Profiles written by earlier builds keep their loader options under
        // the legacy section name.
        ["SteamShim"] = LoaderKeys,
        ["Storage"] = ["DataDirectory"],
        // ... and their data directory under the legacy [Reconstruction] name.
        ["Reconstruction"] = ["DataDirectory"],
    };

    internal static bool IsProfileKey(string section, string key)
    {
        if (section.Equals("Interfaces", StringComparison.OrdinalIgnoreCase))
            return InterfaceNames.Contains(key, StringComparer.OrdinalIgnoreCase);
        if (section.Equals("DLC", StringComparison.OrdinalIgnoreCase))
            return ProfileNumbers.TryId(key, out _);
        return ProfileFields.TryGetValue(section, out var fields)
            && fields.Contains(key, StringComparer.OrdinalIgnoreCase);
    }

    private Action<Preferences>? saveManaged;
    public bool IsManaged => saveManaged != null;
    internal string? GameTitle { get; private set; }
    private string? gameFolder;

    internal string ResolveDataPath(string value)
    {
        var folder = IsManaged || Path == null ? gameFolder : System.IO.Path.GetDirectoryName(Path);
        return DataDirectoryPath.Resolve(value, folder);
    }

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
        Saved = (initial ?? new()).Normalized();
    }

    public static Profile Open(string path)
    {
        if (IsIni(path))
            return ReadIniSnapshot(path, File.ReadAllBytes(path));
        var profile = new Profile(path) { json = File.ReadAllBytes(path) };
        try
        {
            var text = IniFile.DecodeText(profile.json, out _, allowLegacy: false);
            profile.Saved = (
                JsonSerializer.Deserialize(text, ProfileJsonContext.Default.Preferences)
                ?? throw new InvalidDataException("Invalid preferences file.")
            ).Normalized();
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
        doc.ValidateForEditing();
        profile.Saved = ReadIni(doc);
        profile.Saved.Validate();
        profile.ini = new(doc, profile.Saved);
        return profile;
    }

    // Build a profile over an existing runtime INI without touching a file.
    // Managed launches update only the values this editor owns and keep
    // unrelated runtime keys from the embedded document.
    internal static Profile FromIniText(string text)
    {
        var profile = new Profile();
        var doc = IniFile.Parse(text);
        doc.ValidateForEditing();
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
            // [Storage] since the debrand; the legacy [Reconstruction] name
            // is honored for profiles written by earlier builds.
            DataDirectory = DataDirectoryPath.Select(
                doc.Get("Storage", "DataDirectory"),
                doc.Get("Reconstruction", "DataDirectory")
            ),
            Executable = Loader(doc, "Exe") ?? "",
            Arguments = Loader(doc, "Args") ?? "",
            WorkingFolder = Loader(doc, "WorkDir") ?? "",
            AppId = doc.Get("Main", "RealAppId") ?? "",
            Overlay = Flag(doc, "Misc", "Overlay", fallback: true),
            FakeAppId = doc.Get("Main", "FakeAppId") ?? "480",
            UnlockAllDlc = Flag(doc, "Main", "UnlockAllDLC"),
            HideModule = Flag(doc, "Misc", "HideModule"),
            Method = Loader(doc, "Method") ?? "auto",
            Dlls = Loader(doc, "Dll") ?? "",
            Inject = Loader(doc, "Inject") ?? "",
            Bootstrap = Loader(doc, "Bootstrap") ?? "",
            SpoofParent = Loader(doc, "SpoofParent") ?? "",
            Log = Loader(doc, "Log") ?? "",
            PollMs = Loader(doc, "PollMs") ?? "",
            Linger = Loader(doc, "Linger") ?? "",
            Verify = LoaderFlag(doc, "Verify", true),
            Debug = LoaderFlag(doc, "Debug", false),
            ShowConsole = LoaderFlag(doc, "ShowConsole", false),
            Minimize = LoaderFlag(doc, "Minimize", false),
            NoWait = LoaderFlag(doc, "NoWait", false),
            Verbose = LoaderFlag(doc, "Verbose", false),
            Quiet = LoaderFlag(doc, "Quiet", false),
            RemoveSteamAppId = LoaderFlag(doc, "RemoveSteamAppId", false),
            Interfaces = InterfaceNames.Where(name => InterfaceEnabled(doc, name)).ToArray(),
            Dlc = doc.Section("DLC").Select(kv => new AddOn(kv.Key, kv.Value)).ToArray(),
        }.Normalized();

    private static bool InterfaceEnabled(IniFile doc, string name) =>
        Flag(doc, "Interfaces", name, fallback: true);

    // Loader keys live in [Loader]; profiles written by earlier builds carry
    // the legacy section name instead - read whichever exists.
    private static string? Loader(IniFile doc, string key) =>
        doc.Get("Loader", key) ?? doc.Get("SteamShim", key);

    private static bool LoaderFlag(IniFile doc, string key, bool fallback) =>
        Loader(doc, key) is { } raw ? Truthy(raw, key) : fallback;

    private static bool Truthy(string raw, string key) =>
        IniSchema.IsValidBool(raw)
            ? IniSchema.FromIni(raw)
            : throw new InvalidDataException($"Invalid value for {key} in the loader section.");

    private static bool Flag(IniFile doc, string section, string key, bool fallback = false)
    {
        var raw = doc.Get(section, key);
        if (raw is null)
            return fallback;
        return IniSchema.IsValidBool(raw)
            ? IniSchema.FromIni(raw)
            : throw new InvalidDataException($"Invalid value for {key} in [{section}].");
    }

    private static bool IsIni(string path)
    {
        if (path.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))
            return true;
        // ".json" is the managed profile name; profiles written by earlier
        // builds keep their ".gui.json" name - both end in .json and stay
        // readable.
        if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return false;
        throw new InvalidDataException("Choose an .ini or .json file.");
    }

    internal IniFile ComposeIni(Preferences values)
    {
        values = values.Normalized();
        var doc = ini?.Document.Copy() ?? IniFile.Parse("");
        void Put(string section, string key, string value, string old)
        {
            if (ini != null && old == value)
                return;
            doc.Set(section, key, value);
            if (key is "Exe" or "Args" or "WorkDir")
            {
                // Check the effective text using the same fallback rules as reopening the profile.
                if (section == "Loader" && value.Length == 0)
                    doc.Remove("SteamShim", key);
                if ((Loader(doc, key) ?? "") != value)
                    throw new InvalidDataException(
                        $"The profile cannot preserve {key}. No changes were saved."
                    );
            }
        }
        if (values.Language.Length == 0)
            doc.SetValue("Main", "Language", "");
        else
            Put("Main", "Language", values.Language, Saved.Language);
        Put("Main", "BuildId", values.BuildId, Saved.BuildId);
        Put("Main", "InstallDir", values.InstallDir, Saved.InstallDir);
        Put("Main", "FakeAppId", values.FakeAppId, Saved.FakeAppId);
        // Blank AppId round-trips as an empty RealAppId value ( the launch
        // translation substitutes the fallback when a game folder needs one ).
        Put("Main", "RealAppId", values.AppId, Saved.AppId);
        PutFlag(doc, "Main", "UnlockAllDLC", values.UnlockAllDlc, Saved.UnlockAllDlc);
        PutFlag(doc, "Misc", "HideModule", values.HideModule, Saved.HideModule);
        PutFlag(doc, "Misc", "Overlay", values.Overlay, Saved.Overlay, fallback: true);
        // The ticket rewrite is unconditional now; drop the retired switch
        // from older profiles when they are saved.
        doc.Remove("Misc", "PhotonIntegration");
        // Data directory: write into the section the document already uses
        // ( legacy [Reconstruction] ), or [Storage] for fresh and migrated files.
        var storage =
            doc.HasSection("Reconstruction") && !doc.HasSection("Storage") ? "Reconstruction" : "Storage";
        Put(storage, "DataDirectory", values.DataDirectory, Saved.DataDirectory);
        if (values.DataDirectory.Length == 0 && Saved.DataDirectory.Length > 0 && storage == "Storage")
            doc.Remove("Reconstruction", "DataDirectory");
        // Loader options: write into the section the document already uses
        // ( legacy [SteamShim] ), or [Loader] for fresh and migrated files.
        // The game start data ( Exe/Args/WorkDir ) uses the same keys the
        // loader reads for the zero-argument INI start.
        var loader = doc.HasSection("SteamShim") && !doc.HasSection("Loader") ? "SteamShim" : "Loader";
        Put(loader, "Exe", values.Executable, Saved.Executable);
        Put(loader, "Args", values.Arguments, Saved.Arguments);
        Put(loader, "WorkDir", values.WorkingFolder, Saved.WorkingFolder);
        Put(loader, "Method", values.Method, Saved.Method);
        Put(loader, "Dll", values.Dlls, Saved.Dlls);
        Put(loader, "Inject", values.Inject, Saved.Inject);
        Put(loader, "Bootstrap", values.Bootstrap, Saved.Bootstrap);
        Put(loader, "SpoofParent", values.SpoofParent, Saved.SpoofParent);
        Put(loader, "Log", values.Log, Saved.Log);
        PutOptionalLoader(doc, loader, "PollMs", values.PollMs, Saved.PollMs);
        PutOptionalLoader(doc, loader, "Linger", values.Linger, Saved.Linger);
        // Verify defaults to TRUE when the key is absent: false must be
        // written explicitly, or the INI round-trip would read it back as true.
        if (ini == null || Saved.Verify != values.Verify)
            doc.Set(loader, "Verify", values.Verify ? "true" : "false");
        PutFlag(doc, loader, "Debug", values.Debug, Saved.Debug);
        PutFlag(doc, loader, "ShowConsole", values.ShowConsole, Saved.ShowConsole);
        // Migrate the old inverted key away when the profile is saved.
        doc.Remove("Loader", "Hidden");
        doc.Remove("SteamShim", "Hidden");
        PutFlag(doc, loader, "Minimize", values.Minimize, Saved.Minimize);
        PutFlag(doc, loader, "NoWait", values.NoWait, Saved.NoWait);
        PutFlag(doc, loader, "Verbose", values.Verbose, Saved.Verbose);
        PutFlag(doc, loader, "Quiet", values.Quiet, Saved.Quiet);
        PutFlag(doc, loader, "RemoveSteamAppId", values.RemoveSteamAppId, Saved.RemoveSteamAppId);

        void PutFlag(
            IniFile document,
            string section,
            string key,
            bool value,
            bool old,
            bool fallback = false
        )
        {
            if (ini != null && old == value)
                return;
            if (value == fallback)
                document.Remove(section, key);
            else
                document.Set(section, key, value ? "true" : "false");
        }
        // A blank timing means "loader default", so drop the key from both the
        // current and the legacy loader section instead of leaving an older
        // explicit value behind.
        void PutOptionalLoader(IniFile document, string section, string key, string value, string old)
        {
            if (value.Length == 0)
            {
                document.Remove(section, key);
                document.Remove(
                    section.Equals("Loader", StringComparison.OrdinalIgnoreCase) ? "SteamShim" : "Loader",
                    key
                );
                return;
            }
            Put(section, key, value, old);
        }
        // Interface switches use the runtime [Interfaces] semantics: a missing
        // key counts as true, so only disabled families are written as false.
        foreach (var name in InterfaceNames)
        {
            var enabled = values.Interfaces.Contains(name);
            if (ini == null || enabled != ini.Interfaces.Contains(name))
                doc.Set("Interfaces", name, enabled ? null : "false");
        }
        if (ini == null || !values.Dlc.SequenceEqual(ini.Dlc))
            doc.ReplaceSectionValues(
                "DLC",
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
        values = values.Normalized();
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
