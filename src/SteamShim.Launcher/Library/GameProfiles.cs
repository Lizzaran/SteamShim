using System.Globalization;
using System.Text;
using System.Text.Json;
using SteamShim.Shell.Profiles;
using FilePath = System.IO.Path;

namespace SteamShim.Launcher.Library;

// Only move the settings that this editor owns. The installation record is separate.
internal static partial class GameProfiles
{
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
                var profile = Profile.Open(path);
                profile.AttachGame(game.Title, game.Folder);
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
        var managed = new Profile(library.LibraryPath, values);
        managed.AttachGame(game.Title, game.Folder, edited =>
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
        });
        return managed;
    }

    internal static void SaveQuick(
        GameLibrary library,
        GameRecord game,
        QuickValues before,
        QuickValues after
    )
    {
        if (before == after)
            return;
        // A standalone profile is independent of library.json. Check the entry still
        // points to the same file before editing, even if the INI hasn't changed.
        if (UsesGameIni(game))
        {
            var current = library.LoadGames().FirstOrDefault(entry => entry.Id == game.Id);
            if (game.EditStamp == null || !ReferenceEquals(current?.EditStamp, game.EditStamp))
                throw new AtomicFile.DocumentChangedException();
        }
        var profile = ForGame(game, library);
        if (
            (profile.IsStandaloneIni && !profile.HasProfileValues)
            || CardDetails.From(profile.Saved).Quick != before
        )
            throw new AtomicFile.DocumentChangedException();
        profile.Save(
            profile.Path!,
            profile.Saved with
            {
                Language = after.Language,
                Overlay = after.Overlay,
                Arguments = after.Arguments,
            }
        );
    }

    /// <summary>
    /// Builds the record a launch should use. Managed profiles keep their
    /// authoritative values in library.json, so the runtime INI is rendered
    /// from the current profile instead of the possibly stale embedded text.
    /// Standalone profiles already live in the game folder and only supply a
    /// current executable name for the loader section.
    /// </summary>
    internal static GameRecord ForLaunch(GameRecord game, GameLibrary library)
    {
        var values = ForGame(game, library).Saved;
        values.Validate();
        var launch = game.Copy();
        if (UsesGameIni(game))
        {
            if (!string.IsNullOrWhiteSpace(values.Executable))
                launch.Exe = values.Executable;
            return launch;
        }

        var executable = values.Executable;
        if (string.IsNullOrWhiteSpace(executable))
            executable = game.Exe;
        if (string.IsNullOrWhiteSpace(executable))
        {
            var best = GameScanner.ScanExecutables(game.Folder).FirstOrDefault();
            if (best != null)
            {
                executable = best.Path;
                launch.Arch = best.Arch;
            }
        }
        if (string.IsNullOrWhiteSpace(launch.Arch))
        {
            var arch = GameScanner.ReadArchitecture(
                string.IsNullOrWhiteSpace(executable) || Path.IsPathRooted(executable)
                    ? executable
                    : Path.Combine(game.Folder, executable)
            );
            if (arch.Length > 0)
                launch.Arch = arch;
        }

        Profile document;
        try
        {
            document =
                game.IniText.Length == 0
                    ? Profile.FromIniText(GameRunner.DefaultIni(game))
                    : Profile.FromIniText(game.IniText);
        }
        catch (Exception error) when (error is InvalidDataException or FormatException or ArgumentException)
        {
            // The library profile is authoritative for managed games. A
            // damaged legacy seed must not prevent a launch with valid settings.
            document = Profile.FromIniText(GameRunner.DefaultIni(game));
        }
        var appId = values.AppId;
        if (string.IsNullOrWhiteSpace(appId) && game.AppId > 0)
            appId = game.AppId.ToString(CultureInfo.InvariantCulture);
        if (string.IsNullOrWhiteSpace(appId))
            appId = document.Saved.AppId;
        if (string.IsNullOrWhiteSpace(appId))
            appId = "480";
        var effective = values with
        {
            Executable = executable,
            AppId = appId,
            InstallDir = string.IsNullOrWhiteSpace(values.InstallDir) ? game.Folder : values.InstallDir,
        };
        launch.IniText = document.ComposeIni(effective).ToString();
        launch.Exe = executable;
        if (ProfileNumbers.TryId(appId, out var parsedId))
            launch.AppId = parsedId;
        return launch;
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
        return original == null ? ReadLibraryValues(game) : Profile.ReadIniSnapshot(path, original).Saved;
    }

    internal static Preferences ReadLibraryValues(GameRecord game)
    {
        if (game.GuiSettings is { } stored)
            return (
                stored.Deserialize(ProfileJsonContext.Default.Preferences)
                ?? throw new InvalidDataException("Invalid library profile.")
            ).Normalized();

        var fallbackId = game.AppId > 0 ? game.AppId.ToString(CultureInfo.InvariantCulture) : "";
        if (game.IniText.Length == 0)
            return new Preferences
            {
                InstallDir = game.Folder,
                Executable = game.Exe,
                AppId = fallbackId,
                // A missing [Interfaces] section enables every family in the
                // runtime. The editor model represents that as all names.
                Interfaces = [.. Profile.InterfaceNames],
            };
        var doc = IniFile.Parse(game.IniText);
        doc.ValidateForEditing();
        // The profile INI carries the start data in the runtime keys
        // ( [Loader] Exe, [Main] RealAppId ); the library record fills the
        // gaps when a game folder ships a plain shim INI without them.
        var settings = Profile.ReadIni(doc);
        return settings with
        {
            InstallDir = doc.Get("Main", "InstallDir") ?? game.Folder,
            Executable = settings.Executable.Length > 0 ? settings.Executable : game.Exe,
            AppId = settings.AppId.Length > 0 ? settings.AppId : fallbackId,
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
        values = values.Normalized();
        values.Validate();
        var text = new Profile().ComposeIni(values).ToString();
        var check = IniFile.Parse(text);
        check.ValidateForEditing();
        if (!EqualSettings(values, Profile.ReadIni(check)))
            throw new InvalidDataException("Some profile values cannot be saved in an INI without changes.");
        return new UTF8Encoding(false, true).GetBytes(text);
    }

    private static string WithoutExportedValues(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;
        var original = IniFile.Parse(text);
        original.ValidateForEditing();
        original.RemoveKeys(Profile.IsProfileKey);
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
                        or "[Storage]"
                        or "[Reconstruction]"
                        or "[Interfaces]"
                        or "[DLC]"
            )
            ? ""
            : remaining;
    }

    private static byte[]? ReadExisting(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.Directory) != 0)
                throw new IOException("A directory occupies the expected settings file.");
            if ((attributes & FileAttributes.ReparsePoint) != 0)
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
            || entry.Standalone != next.Standalone
            || !SameReceipts(entry.FileHashes, next.FileHashes)
            || (
                settings == null
                    ? entry.GuiSettings != null
                    : entry.GuiSettings == null || !EqualSettings(settings, ReadManaged(entry, check))
            )
        )
            throw new IOException("Could not verify the saved library settings.");
    }

    internal static bool SameReceipts(Dictionary<string, string>? left, Dictionary<string, string>? right) =>
        left is null
            ? right is null
            : right is not null
                && left.Count == right.Count
                && left.All(pair => right.TryGetValue(pair.Key, out var hash) && hash == pair.Value);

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

    private sealed record MoveFiles(string? GameIniHash, string? LegacyHash);

    private static MoveFiles ObserveMoveFiles(GameLibrary library, GameRecord game, byte[]? gameIni) =>
        new(
            Digest(gameIni),
            game.GuiSettings == null && !UsesGameIni(game)
                ? Digest(ReadExisting(LegacyProfilePath(library, game)))
                : null
        );

    // A native confirmation dialog must not hold any file locks. Save only
    // fingerprints and verify them under the normal document locks afterwards.
    internal static Action PrepareMove(
        GameLibrary library,
        GameRecord game,
        bool toStandalone,
        string? bundleFolder = null
    )
    {
        var entry = game.Copy();
        var files = ObserveMoveFiles(library, entry, ReadExisting(GameIni(entry)));
        return () => MoveSettingsConfirmed(library, entry, toStandalone, files, bundleFolder);
    }

    public static void MoveSettings(GameLibrary library, GameRecord game, bool toStandalone) =>
        MoveSettingsConfirmed(library, game, toStandalone, null, null);

    public static void MoveSettings(
        GameLibrary library,
        GameRecord game,
        bool toStandalone,
        string bundleFolder
    ) => MoveSettingsConfirmed(library, game, toStandalone, null, bundleFolder);

    private static void MoveSettingsConfirmed(
        GameLibrary library,
        GameRecord game,
        bool toStandalone,
        MoveFiles? confirmed,
        string? bundleFolder
    )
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
        if (confirmed != null && confirmed != ObserveMoveFiles(library, game, old))
            throw new IOException(
                "The profile files changed. Check the current files before switching modes."
            );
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

        // A mode switch also installs or removes our runtime files. A fresh
        // standalone deployment owns exactly the files it creates right now.
        GameRecord? deployedRuntime = null;
        if (toStandalone && bundleFolder != null)
        {
            // Clear leftovers from an earlier deployment ( or an older launcher
            // that removed only the INI ). Only receipts authorize a removal;
            // modified or foreign files still block the deployment below.
            if (game.FileHashes is { } oldReceipts)
            {
                var stale = game.Copy();
                stale.FileHashes = new Dictionary<string, string>(
                    oldReceipts,
                    StringComparer.OrdinalIgnoreCase
                );
                stale.FileHashes.Remove(Path.GetFullPath(path));
                if (stale.FileHashes.Count > 0)
                    GameRunner.RevertStandalone(stale);
            }
            next.FileHashes = null;
            var runtime = next.Copy();
            GameRunner.DeployRuntime(runtime, bundleFolder);
            deployedRuntime = runtime;
            next.FileHashes = runtime.FileHashes;
            next.Standalone = true;
        }
        else if (!toStandalone && bundleFolder != null)
        {
            next.Standalone = false;
        }

        bool completed = false;
        try
        {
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
                    if (toStandalone && bundleFolder != null)
                    {
                        next.FileHashes ??= new(StringComparer.OrdinalIgnoreCase);
                        next.FileHashes[Path.GetFullPath(path)] = Fingerprint(exported);
                    }
                }
                library.UpdateDesktopProfile(next, journal);
                committed = true;
                VerifyLibrary(library, next, toStandalone ? null : values);
                if (!toStandalone)
                    HoldOriginal();
                if (created)
                    VerifyFile(path, exported!);
                if (held)
                {
                    EnsureBackup(journal.BackupPath, old!);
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
                        library.UpdateDesktopProfile(previous, journal);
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
            completed = true;
            File.Delete(journal.Name);
        }
        catch
        {
            if (deployedRuntime != null && !completed)
            {
                try
                {
                    GameRunner.RevertStandalone(deployedRuntime);
                }
                catch (Exception) { }
            }
            throw;
        }

        // The managed profile is committed before the runtime files are
        // retired, so a locked deployment file can be retried without
        // reverting the imported settings.
        if (!toStandalone && bundleFolder != null)
            RemoveRuntimeAfterMove(library, game.Id);
    }

    private static void RemoveRuntimeAfterMove(GameLibrary library, long gameId)
    {
        var current = library.LoadGames().FirstOrDefault(game => game.Id == gameId);
        if (current?.FileHashes is null)
            return;
        Exception? failure = null;
        try
        {
            GameRunner.RevertStandalone(current);
        }
        catch (Exception error)
        {
            failure = error;
        }
        try
        {
            var fresh = library.LoadGames().FirstOrDefault(game => game.Id == gameId);
            if (fresh != null)
            {
                fresh.FileHashes = current.FileHashes is null
                    ? null
                    : new Dictionary<string, string>(current.FileHashes, StringComparer.OrdinalIgnoreCase);
                fresh.Standalone = false;
                library.Update(fresh);
            }
        }
        catch (Exception error)
        {
            failure ??= error;
        }
        if (failure != null)
            throw failure;
    }
}
