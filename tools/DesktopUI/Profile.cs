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

    // Steam fix ( [Main]/[Misc] in the INI ).
    public string FakeAppId { get; init; } = "480";
    public bool UnlockAllDlc { get; init; }
    public bool HideModule { get; init; }
    public bool PhotonIntegration { get; init; }
    public bool StrictInterfaces { get; init; }

    // Loader options ( [Loader] in the INI, legacy [SteamShim] honored on read ).
    public string Method { get; init; } = "auto";
    public string Dlls { get; init; } = "";
    public string Inject { get; init; } = "";
    public string Bootstrap { get; init; } = "";
    public string SpoofParent { get; init; } = "";
    public string Log { get; init; } = "";
    public string PollMs { get; init; } = "25";
    public string Linger { get; init; } = "5";
    public bool Verify { get; init; } = true;
    public bool Debug { get; init; }
    public bool Hidden { get; init; }
    public bool Minimize { get; init; }
    public bool NoWait { get; init; }
    public bool Verbose { get; init; }
    public bool Quiet { get; init; }
    public bool RemoveSteamAppId { get; init; }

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
            || FakeAppId == null
            || Method == null
            || Dlls == null
            || Inject == null
            || Bootstrap == null
            || SpoofParent == null
            || Log == null
            || PollMs == null
            || Linger == null
            || Interfaces == null
            || Dlc == null
            || Dlc.Any(x => x == null || x.Name == null || x.Id == null)
        )
            throw new InvalidDataException("This profile is missing values.");
        if (BuildError(BuildId) is { } buildError)
            throw new InvalidDataException(buildError);
        if (AppError(AppId) is { } appError)
            throw new InvalidDataException(appError);
        if (FakeAppError(FakeAppId) is { } fakeAppError)
            throw new InvalidDataException(fakeAppError);
        if (MethodError(Method) is { } methodError)
            throw new InvalidDataException(methodError);
        if (PollError(PollMs) is { } pollError)
            throw new InvalidDataException(pollError);
        if (LingerError(Linger) is { } lingerError)
            throw new InvalidDataException(lingerError);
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

    // A blank FakeAppId cannot round-trip: a missing key reads back as the
    // default 480, so the export consistency check would reject it.
    internal static string? FakeAppError(string value) =>
        Number(value, out var id) && id > 0 ? null : "Enter a positive Fake App ID. The default is 480.";

    internal static readonly string[] LoaderMethods = ["auto", "loadlib", "nt", "apc", "hijack"];

    internal static string? MethodError(string value) =>
        LoaderMethods.Contains(value, StringComparer.OrdinalIgnoreCase)
            ? null
            : "Choose one of: " + string.Join(", ", LoaderMethods) + ".";

    internal static string? PollError(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var poll)
        && poll >= 10
        && poll <= 5000
            ? null
            : "Enter a whole number from 10 to 5000.";

    internal static string? LingerError(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var linger) && linger >= 0
            ? null
            : "Enter a whole number of seconds ( 0 or more ).";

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
