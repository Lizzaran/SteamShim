using System.Diagnostics;

namespace SteamShim.Launcher.Library;

// Compare the shared installation once per library load. Only hash a game file
// on a possible manual update or when the user requests a full check.
internal sealed class RuntimeBundle
{
    internal sealed record Component(string Source, string Name, string Hash);

    internal sealed record Change(Component File, string Target, string? Before)
    {
        internal string Backup(Guid id) => Target + $".{id:N}.bak";
    }

    private readonly Component[] files;

    internal RuntimeBundle(string folder)
    {
        files = GameRunner
            .RuntimeFiles(folder)
            .Select(f => new Component(f.Source, f.Name, FileOwnership.Fingerprint(f.Source)))
            .ToArray();
    }

    internal static bool IsDeployed(GameRecord game) =>
        game.Standalone
        && GameProfiles.UsesGameIni(game)
        && game.FileHashes is { Count: > 0 }
        && Path.IsPathFullyQualified(game.Folder);

    // Only the fixed deployment list can supply destinations. Never use a path
    // from library.json as a file name or adopt a file without an ownership record.
    private Change[] Changes(GameRecord game, bool verify)
    {
        if (!IsDeployed(game))
            return [];
        if (!Directory.Exists(game.Folder))
            throw new DirectoryNotFoundException("The game folder is unavailable.");
        var changes = new List<Change>();
        var hashes = new Dictionary<string, string>(game.FileHashes!, StringComparer.OrdinalIgnoreCase);
        var tracked = false;
        foreach (var file in files)
        {
            var path = Path.GetFullPath(Path.Combine(game.Folder, file.Name));
            if (!hashes.TryGetValue(path, out var old))
                continue;
            tracked = true;
            if (old is not { Length: 64 } || !old.All(char.IsAsciiHexDigit))
                throw new IOException($"The saved hash for {file.Name} is invalid.");
            if (!verify && old == file.Hash && File.Exists(path))
                continue;
            CheckPath(path);
            if (!File.Exists(path))
            {
                FileOwnership.RequireAbsent(path);
                old = null;
            }
            else
            {
                if (old != file.Hash && VersionOf(path) > VersionOf(file.Source))
                    throw new IOException($"{file.Name} is newer than the installed SteamShim version.");
                if (verify || new FileInfo(path).Length == new FileInfo(file.Source).Length)
                {
                    var actual = FileOwnership.Fingerprint(path);
                    if (actual == file.Hash)
                        continue; // Already current. Do not claim ownership of a manual copy.
                    if (actual != old)
                        throw new IOException(
                            $"{file.Name} was modified in the game folder. The original files were kept."
                        );
                }
            }
            changes.Add(new(file, path, old));
        }
        if (verify && !tracked)
            throw new IOException("No SteamShim program files are tracked in this folder.");
        return changes.ToArray();
    }

    internal bool NeedsUpdate(GameRecord game)
    {
        try
        {
            return Changes(game, verify: false).Length != 0;
        }
        catch (Exception e)
            when (e
                    is IOException
                        or UnauthorizedAccessException
                        or ArgumentException
                        or System.ComponentModel.Win32Exception
            )
        {
            // An inaccessible folder must not prevent the rest of the library loading.
            return false;
        }
    }

    internal Change[] Check(GameRecord game) => Changes(game, verify: true);

    private static Version VersionOf(string path)
    {
        var v = FileVersionInfo.GetVersionInfo(path);
        return new Version(v.FileMajorPart, v.FileMinorPart, v.FileBuildPart, v.FilePrivatePart);
    }

    private static void CheckPath(string path)
    {
        // Check the parents even when restoring a missing file.
        for (string? part = path; part != null; part = Path.GetDirectoryName(part))
        {
            try
            {
                if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Cannot update through a link or junction: {part}");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    internal int Update(GameLibrary library, GameRecord selected, IReadOnlyList<Change> approved)
    {
        var game = library.LoadGames().FirstOrDefault(g => g.Id == selected.Id);
        if (
            game == null
            || game.EditStamp == null
            || !ReferenceEquals(selected.EditStamp, game.EditStamp)
            || !IsDeployed(game)
            || !Directory.Exists(game.Folder)
        )
            throw new IOException("The game or its location changed. Refresh the library and try again.");

        CheckPath(game.Folder);
        using var writer = AtomicFile.AcquireDocumentWriter(Path.Combine(game.Folder, "SteamShim.ini"));
        var changes = Check(game);
        if (!changes.SequenceEqual(approved))
            throw new IOException("The files changed after the check. Review the update again.");
        if (changes.Length == 0)
            return 0;
        game.FileHashes = new(game.FileHashes!, StringComparer.OrdinalIgnoreCase);
        foreach (var change in changes.Where(c => c.Before != null))
        {
            using var check = File.Open(change.Target, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }

        var id = Guid.NewGuid();
        var written = new Stack<Change>();
        try
        {
            foreach (var change in changes)
            {
                var bytes = File.ReadAllBytes(change.File.Source);
                if (Updates.UpdatePackage.Hash(bytes) != change.File.Hash)
                    throw new IOException("The SteamShim installation changed. Check for updates again.");
                CheckPath(change.Target);
                if (change.Before == null)
                    AtomicFile.Create(change.Target, bytes);
                else
                {
                    if (FileOwnership.Fingerprint(change.Target) != change.Before)
                        throw new IOException($"{change.File.Name} changed during the update.");
                    AtomicFile.ReplaceWithBackup(change.Target, bytes, change.Backup(id));
                }
                written.Push(change);
                if (
                    FileOwnership.Fingerprint(change.Target) != change.File.Hash
                    || !BackupMatches(change, id)
                )
                    throw new IOException($"Could not verify {change.File.Name} after updating.");
                game.FileHashes[change.Target] = change.File.Hash;
            }
            library.Update(game);
        }
        catch
        {
            foreach (var change in written)
            {
                CheckPath(change.Target);
                if (
                    FileOwnership.Fingerprint(change.Target) != change.File.Hash
                    || !BackupMatches(change, id)
                )
                    throw new IOException(
                        $"Cannot restore {change.Target} after another edit. Backups were kept."
                    );
                if (change.Before == null)
                    File.Delete(change.Target);
                else
                    File.Move(change.Backup(id), change.Target, overwrite: true);
            }
            throw;
        }
        foreach (var change in written.Where(c => c.Before != null))
        {
            try
            {
                if (BackupMatches(change, id))
                    File.Delete(change.Backup(id));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The files and library are already committed.
            }
        }
        return written.Count;
    }

    private static bool BackupMatches(Change change, Guid id)
    {
        if (change.Before == null)
            return true;
        var backup = change.Backup(id);
        CheckPath(backup);
        return FileOwnership.Fingerprint(backup) == change.Before;
    }
}
