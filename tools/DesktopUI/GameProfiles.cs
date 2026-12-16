using System.Globalization;
using System.Text;
using System.Text.Json;
using SteamShim.Shell.Library;
using FilePath = System.IO.Path;

namespace SteamShim.Shell.ViewModels;

// Only move the settings that this editor owns. The installation record is separate.
internal sealed partial class Profile
{
    private Action<Preferences>? saveManaged;
    public bool IsManaged => saveManaged != null;
    internal string? GameTitle { get; private set; }
    private string? gameFolder;

    internal string ExplorerPath(string value, string installDir)
    {
        if (value.Length == 0 || FilePath.IsPathRooted(value))
            return value;
        var folder = FilePath.IsPathFullyQualified(installDir) ? installDir : gameFolder;
        if (folder == null || !FilePath.IsPathFullyQualified(folder))
            return value;
        return FilePath.Combine(folder, value);
    }

    internal static bool UsesGameIni(GameRecord game) =>
        game.ProfileMode switch
        {
            "Standalone" => true,
            "Managed" => false,
            null => game.Standalone,
            _ => throw new InvalidDataException("This library uses an unknown settings mode."),
        };

    private static string GameIni(GameRecord game)
    {
        if (!FilePath.IsPathFullyQualified(game.Folder))
            throw new InvalidDataException("The game needs an absolute folder path.");
        return FilePath.Combine(FilePath.GetFullPath(game.Folder), "SteamShim.ini");
    }

    private static string LibraryFolder(GameLibrary library) =>
        FilePath.GetDirectoryName(library.LibraryPath)!;

    internal static Profile ForGame(GameRecord game, GameLibrary library)
    {
        if (UsesGameIni(game))
        {
            var path = GameIni(game);
            try
            {
                var profile = Open(path);
                profile.IsStandaloneIni = true;
                profile.GameTitle = game.Title;
                profile.gameFolder = game.Folder;
                return profile;
            }
            catch (IOException e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                throw new FileNotFoundException(
                    $"The standalone settings file is missing. Check the game folder.\n\n{path}",
                    path,
                    e
                );
            }
        }

        var legacyPath = LegacyProfilePath(library, game);
        var values = ReadManaged(game, library, out var original);
        values.Validate();
        var current = game.Copy();
        return new Profile(library.LibraryPath, values)
        {
            GameTitle = game.Title,
            gameFolder = game.Folder,
            saveManaged = edited =>
            {
                // A first JSON save also changes which file is authoritative. Protect
                // both a legacy file and its absence until the library commit finishes.
                using var guard = LockLegacySource(library, current);
                if (guard != null)
                {
                    var now = ReadExisting(legacyPath);
                    if ((original == null) != (now == null) || !original.AsSpan().SequenceEqual(now))
                        throw new AtomicFile.DocumentChangedException();
                }
                var next = WithSettings(current, edited);
                library.UpdateDesktopProfile(next);
                current = next;
                original = null;
            },
        };
    }

    internal static string LegacyProfilePath(GameLibrary library, GameRecord game) =>
        FilePath.Combine(LibraryFolder(library), "Profiles", $"{game.Id}.ini");

    // Keep an older editor from publishing new values while this operation is
    // transferring the managed profile to another location.
    private static IDisposable? LockLegacySource(GameLibrary library, GameRecord game) =>
        game.GuiSettings == null && !UsesGameIni(game)
            ? AtomicFile.AcquireDocumentWriter(LegacyProfilePath(library, game))
            : null;

    private static Preferences ReadManaged(GameRecord game, GameLibrary library) =>
        ReadManaged(game, library, out _);

    private static Preferences ReadManaged(GameRecord game, GameLibrary library, out byte[]? original)
    {
        // Before library storage, the GUI saved a separate INI per entry.
        var path = LegacyProfilePath(library, game);
        original = game.GuiSettings == null ? ReadExisting(path) : null;
        return original == null ? ReadLibraryValues(game) : ReadIniSnapshot(path, original).Saved;
    }

    internal static Preferences ReadLibraryValues(GameRecord game)
    {
        if (game.GuiSettings is { } stored)
            return stored.Deserialize(ProfileJsonContext.Default.Preferences)
                ?? throw new InvalidDataException("Invalid library profile.");

        var fallbackId = game.AppId > 0 ? game.AppId.ToString(CultureInfo.InvariantCulture) : "";
        if (game.IniText.Length == 0)
            return new Preferences
            {
                InstallDir = game.Folder,
                Executable = game.Exe,
                AppId = fallbackId,
            };
        var doc = IniFile.Parse(game.IniText);
        doc.ValidateForEditing(checkSectionHeaders: true);
        var settings = ReadIni(doc);
        return settings with
        {
            InstallDir = doc.Get("Main", "InstallDir") ?? game.Folder,
            Executable = doc.Get(Game, "Executable") ?? game.Exe,
            AppId = doc.Get(Game, "AppId") ?? fallbackId,
        };
    }

    private static GameRecord WithSettings(GameRecord game, Preferences? settings)
    {
        var next = game.Copy();
        next.PreferredMode = null;
        next.ProfileMode = settings == null ? "Standalone" : "Managed";
        next.GuiSettings =
            settings == null
                ? null
                : JsonSerializer.SerializeToElement(settings, ProfileJsonContext.Default.Preferences);
        return next;
    }

    private static bool EqualSettings(Preferences a, Preferences b) =>
        (a with { Interfaces = b.Interfaces, Dlc = b.Dlc }) == b
        && a.Interfaces.ToHashSet().SetEquals(b.Interfaces)
        && a.Dlc.SequenceEqual(b.Dlc);

    private static byte[] Export(Preferences values)
    {
        values.Validate();
        var text = new Profile().ComposeIni(values).ToString();
        var check = IniFile.Parse(text);
        check.ValidateForEditing();
        if (!EqualSettings(values, ReadIni(check)))
            throw new InvalidDataException("Some profile values cannot be saved in an INI without changes.");
        return new UTF8Encoding(false, true).GetBytes(text);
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

    private static bool IsProfileKey(string section, string key)
    {
        if (section.Equals(Options, StringComparison.OrdinalIgnoreCase))
            return InterfaceNames.Contains(key, StringComparer.OrdinalIgnoreCase);
        if (section.Equals(Catalog, StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0;
        return ProfileFields.TryGetValue(section, out var fields)
            && fields.Contains(key, StringComparer.OrdinalIgnoreCase);
    }

    private static string WithoutExportedValues(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;
        var original = IniFile.Parse(text);
        original.ValidateForEditing(checkSectionHeaders: true);
        original.RemoveKeys(IsProfileKey);
        var remaining = original.ToString();
        return remaining
            .Split('\n')
            .All(line =>
                string.IsNullOrWhiteSpace(line)
                || line.Trim()
                    is "[Main]"
                        or "[Misc]"
                        or "[Loader]"
                        or "[SteamShim]"
                        or "[Reconstruction]"
                        or "[Profile.Game]"
                        or "[Profile.Interfaces]"
                        or "[Profile.DLC]"
            )
            ? ""
            : remaining;
    }

    private static byte[]? ReadExisting(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Cannot move settings through a file link.");
            return File.ReadAllBytes(path);
        }
        catch (IOException e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static void VerifyFile(string path, byte[] expected)
    {
        if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(expected))
            throw new IOException("The settings file changed during the move. Check the file and try again.");
    }

    private static void VerifyLibrary(GameLibrary library, GameRecord next, Preferences? settings)
    {
        using var check = new GameLibrary(LibraryFolder(library));
        var entry = check.LoadGames().Single(g => g.Id == next.Id);
        if (
            entry.ProfileMode != next.ProfileMode
            || (
                settings == null
                    ? entry.GuiSettings != null
                    : entry.GuiSettings == null || !EqualSettings(settings, ReadManaged(entry, check))
            )
        )
            throw new IOException("Could not verify the saved library settings.");
    }

    internal static void EditEntry(GameLibrary library, GameRecord game, string title, string folder)
    {
        if (string.IsNullOrWhiteSpace(title) || title.AsSpan().ContainsAny('\n', '\r'))
            throw new InvalidDataException("Enter a game name.");
        var edited = game.Copy();
        edited.Title = title.Trim();
        var relocating = !string.Equals(folder, game.Folder, StringComparison.OrdinalIgnoreCase);
        using var legacy = relocating ? LockLegacySource(library, game) : null;
        if (relocating)
        {
            if (!FilePath.IsPathFullyQualified(folder) || !Directory.Exists(folder))
                throw new DirectoryNotFoundException("Choose an existing folder.");
            var next = FilePath.TrimEndingDirectorySeparator(FilePath.GetFullPath(folder));
            var old = FilePath.IsPathFullyQualified(game.Folder)
                ? GameLibrary.ExistingFolderKey(game.Folder)
                : null;
            string Relocate(string value)
            {
                if (old == null)
                    return value.Equals(game.Folder, StringComparison.OrdinalIgnoreCase) ? next : value;
                if (!FilePath.IsPathFullyQualified(value))
                    return value;
                var relative = FilePath.GetRelativePath(old, value);
                if (relative == ".")
                    return next;
                if (
                    relative == ".."
                    || relative.StartsWith(".." + FilePath.DirectorySeparatorChar, StringComparison.Ordinal)
                    || FilePath.IsPathFullyQualified(relative)
                )
                    return value;
                return FilePath.GetFullPath(relative, next);
            }
            // Legacy profiles may still store absolute paths in embedded INI text or Profiles/<id>.ini.
            // Save the relocated settings in the library without modifying either source.
            if (
                !UsesGameIni(game)
                && (
                    game.GuiSettings != null
                    || game.IniText.Length > 0
                    || File.Exists(LegacyProfilePath(library, game))
                )
            )
            {
                var values = ReadManaged(game, library);
                values.Validate();
                var relocated = values with
                {
                    InstallDir = Relocate(values.InstallDir),
                    Executable = Relocate(values.Executable),
                    WorkingFolder = Relocate(values.WorkingFolder),
                    DataDirectory = Relocate(values.DataDirectory),
                };
                if (values != relocated)
                    edited = WithSettings(edited, relocated);
            }
            edited.Exe = Relocate(game.Exe);
            edited.Folder = next;
        }
        library.Update(edited);
    }

    public static void MoveSettings(GameLibrary library, GameRecord game, bool toStandalone)
    {
        if (UsesGameIni(game) == toStandalone)
            return;
        var current = library.LoadGames().FirstOrDefault(entry => entry.Id == game.Id);
        if (game.EditStamp == null || !ReferenceEquals(game.EditStamp, current?.EditStamp))
            throw new IOException("The library changed. Review the current settings before switching modes.");
        var path = GameIni(game);
        if (!Directory.Exists(game.Folder))
            throw new DirectoryNotFoundException($"The game folder is missing.\n\n{game.Folder}");

        using var legacy = LockLegacySource(library, game);
        using var editor = AtomicFile.AcquireDocumentWriter(path);
        var old = ReadExisting(path);
        if (!toStandalone && old == null)
            throw new FileNotFoundException($"No settings file to import.\n\n{path}", path);
        var source = ForGame(game, library);
        if (!toStandalone)
        {
            VerifyFile(path, old!);
            if (!source.HasProfileValues)
                throw new InvalidDataException(
                    "This INI contains no supported profile settings. The file was left unchanged."
                );
        }
        var values = source.Saved;
        var exported = toStandalone ? Export(values) : null;
        var next = WithSettings(game, toStandalone ? null : values);
        if (exported != null)
            next.IniText = WithoutExportedValues(game.IniText);

        // A byte-for-byte recovery copy also keeps comments and non-profile fields.
        if (old != null)
        {
            var backup = FilePath.Combine(
                LibraryFolder(library),
                "ProfileBackups",
                $"{game.Id}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.ini"
            );
            AtomicFile.Create(backup, old);
            VerifyFile(backup, old);
        }

        using var journal = BeginMove(library, game, values, old, exported, out var heldPath);
        bool held = false;
        bool created = false;
        bool committed = false;
        void HoldOriginal()
        {
            File.Move(path, heldPath);
            held = true;
            VerifyFile(heldPath, old!);
        }
        try
        {
            if (exported != null)
            {
                if (old != null)
                    HoldOriginal();
                AtomicFile.Create(path, exported);
                created = true;
                VerifyFile(path, exported);
            }
            library.UpdateDesktopProfile(next);
            committed = true;
            VerifyLibrary(library, next, toStandalone ? null : values);
            if (!toStandalone)
                HoldOriginal();
            if (created)
                VerifyFile(path, exported!);
            if (held)
            {
                VerifyFile(heldPath, old!);
                File.Delete(heldPath);
            }
        }
        catch (Exception error)
        {
            try
            {
                if (committed)
                {
                    var previous = game.Copy();
                    previous.EditStamp = next.EditStamp;
                    library.UpdateDesktopProfile(previous);
                }
                if (created)
                {
                    VerifyFile(path, exported!);
                    File.Delete(path);
                }
                if (held)
                    File.Move(heldPath, path);
                File.Delete(journal.Name);
            }
            catch (Exception rollback)
            {
                throw new IOException(
                    $"Could not fully restore the previous settings. Check the library and game folder.\n\n{error.Message}\n{rollback.Message}",
                    rollback
                );
            }
            throw;
        }
        File.Delete(journal.Name);
    }
}
