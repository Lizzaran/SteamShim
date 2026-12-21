using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SteamShim.Launcher.Library;

internal sealed record RuntimeFileChange(string Name, string Receipt, bool Missing, string After);

internal sealed record RuntimeJournal(
    long GameId,
    Guid Ticket,
    string FolderHash,
    RuntimeFileChange[] Files,
    bool Ready
);

[JsonSourceGenerationOptions(
    RespectRequiredConstructorParameters = true,
    AllowDuplicateProperties = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
)]
[JsonSerializable(typeof(RuntimeJournal))]
internal sealed partial class RuntimeJsonContext : JsonSerializerContext;

internal sealed partial class RuntimeBundle
{
    private static string FolderHash(GameRecord game) =>
        Updates.UpdatePackage.Hash(Encoding.UTF8.GetBytes(Path.GetFullPath(game.Folder)));

    internal static RuntimeJournal PrepareUpdate(GameRecord game, Change[] changes) =>
        new(
            game.Id,
            Guid.NewGuid(),
            FolderHash(game),
            changes
                .Select(c => new RuntimeFileChange(
                    c.File.Name,
                    game.FileHashes![c.Target],
                    c.Before == null,
                    c.File.Hash
                ))
                .ToArray(),
            changes.All(c => c.Before != null)
        );

    private static byte[] Serialize(RuntimeJournal journal) =>
        JsonSerializer.SerializeToUtf8Bytes(journal, RuntimeJsonContext.Default.RuntimeJournal);

    internal static void SaveJournal(string path, RuntimeJournal journal)
    {
        CheckPath(path);
        AtomicFile.Create(path, Serialize(journal));
    }

    private static RuntimeJournal SetReady(string path, RuntimeJournal journal, bool ready)
    {
        var next = journal with { Ready = ready };
        AtomicFile.WriteIfUnchanged(path, Serialize(next), Serialize(journal));
        return next;
    }

    private static string StagePath(string target, Guid ticket) => target + $".{ticket:N}.repair";

    // A successful no-overwrite rename consumes the staged file. Until then
    // the destination is never ours, even if it matches the intended repair.
    internal static RuntimeJournal StageRepairs(string path, RuntimeJournal journal, Change[] changes)
    {
        if (journal.Ready)
            return journal;
        foreach (var change in changes.Where(c => c.Before == null))
        {
            var stage = StagePath(change.Target, journal.Ticket);
            CheckPath(stage);
            AtomicFile.Create(stage, ReadSource(change.File));
        }
        return SetReady(path, journal, true);
    }

    // Enumerate the local journals once, without probing every game drive. A disconnected
    // drive or an edited backup must not make unrelated games unusable.
    internal static Dictionary<long, string> RecoverAll(GameLibrary library)
    {
        var errors = new Dictionary<long, string>();
        var folder = Path.GetDirectoryName(library.LibraryPath)!;
        if (!Directory.Exists(folder))
            return errors;
        var prefix = library.LibraryPath + ".runtime-";
        foreach (var path in Directory.EnumerateFileSystemEntries(folder, Path.GetFileName(prefix) + "*"))
        {
            if (
                !long.TryParse(path.AsSpan(prefix.Length), out var id)
                || id <= 0
                || !string.Equals(path, library.RuntimeJournal(id), StringComparison.OrdinalIgnoreCase)
            )
                continue;
            try
            {
                Recover(library, id);
            }
            catch (Exception e) when (e is InvalidDataException or NotSupportedException)
            {
                // These describe the library file/format itself, not one game's
                // journal. Let LoadAsync surface the library's restore path
                // instead of misreporting every card as a per-game failure.
                throw;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                errors[id] = e.Message;
            }
        }
        return errors;
    }

    internal static void Recover(GameLibrary library, long gameId)
    {
        var path = library.RuntimeJournal(gameId);
        if (!GameLibrary.HasEntry(path))
            return;
        using var writer = library.AcquireWriter();
        if (!GameLibrary.HasEntry(path))
            return;
        CheckPath(path);
        var game = library.LoadGames().FirstOrDefault(g => g.Id == gameId);
        if (game == null || !IsDeployed(game) || !Directory.Exists(game.Folder))
            throw new IOException("The game folder is unavailable for SteamShim update recovery.");
        using var editor = AtomicFile.AcquireDocumentWriter(
            Path.GetFullPath(Path.Combine(game.Folder, "SteamShim.ini"))
        );
        var journal = ReadJournal(path, game);
        FinishUpdate(path, game.Folder, journal, game.RuntimeUpdateId == journal.Ticket);
    }

    // Forgetting an interrupted update must also reconcile the receipts for
    // files the interrupted transaction already replaced. Otherwise a later
    // update or mode switch can treat the current bundle as a manual edit.
    internal static void Discard(GameLibrary library, long gameId)
    {
        var path = library.RuntimeJournal(gameId);
        if (!GameLibrary.HasEntry(path))
            return;
        var game = library.LoadGames().FirstOrDefault(g => g.Id == gameId);
        RuntimeJournal? journal = null;
        if (game is not null && game.FileHashes is not null)
        {
            try
            {
                journal = ReadJournal(path, game);
            }
            catch (Exception e)
                when (e
                        is IOException
                            or UnauthorizedAccessException
                            or ArgumentException
                            or InvalidDataException
                            or NotSupportedException
                )
            {
                // An unreadable journal must still be discardable. Try a
                // permissive read so a moved folder can still reconcile the
                // file names and hashes it recorded.
                journal = ReadDiscardJournal(path);
            }
        }

        if (game is not null && Directory.Exists(game.Folder))
        {
            library.ReconcileRuntime(game, existing =>
            {
                var receipts = existing.FileHashes ?? new(StringComparer.OrdinalIgnoreCase);
                var folder =
                    Path.GetFullPath(game.Folder)
                        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                foreach (var key in receipts.Keys.ToList())
                {
                    if (
                        GameRunner.IsRuntimeComponent(Path.GetFileName(key))
                        && !key.StartsWith(folder, StringComparison.OrdinalIgnoreCase)
                    )
                        receipts.Remove(key);
                }
                if (journal is not null)
                {
                    foreach (var file in journal.Files)
                    {
                        var target = Path.GetFullPath(Path.Combine(game.Folder, file.Name));
                        var actual = ReadHash(target);
                        if (actual == file.After || actual == file.Receipt)
                            receipts[target] = actual;
                        else
                            receipts.Remove(target);
                    }
                }
                existing.FileHashes = receipts;
                existing.RuntimeUpdateId = Guid.Empty;
            });
        }

        File.Delete(path);
    }

    private static RuntimeJournal? ReadDiscardJournal(string path)
    {
        static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 16384)
                return null;
            var journal = JsonSerializer.Deserialize(stream, RuntimeJsonContext.Default.RuntimeJournal);
            if (journal?.Files is not { Length: > 0 })
                return null;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in journal.Files)
            {
                if (
                    file is null
                    || !GameRunner.IsRuntimeComponent(file.Name)
                    || !seen.Add(file.Name)
                    || !Hash(file.Receipt)
                    || !Hash(file.After)
                )
                    return null;
            }
            return journal;
        }
        catch (Exception e)
            when (e
                    is IOException
                        or UnauthorizedAccessException
                        or ArgumentException
                        or InvalidDataException
                        or NotSupportedException
                        or JsonException
            )
        {
            return null;
        }
    }

    private static RuntimeJournal ReadJournal(string path, GameRecord game)
    {
        static IOException Invalid() =>
            new("Cannot verify the interrupted SteamShim update. Check the journal and game folder.");
        static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
        using var stream = File.OpenRead(path);
        if (stream.Length > 16384)
            throw Invalid();
        RuntimeJournal? journal;
        try
        {
            journal = JsonSerializer.Deserialize(stream, RuntimeJsonContext.Default.RuntimeJournal);
        }
        catch (JsonException)
        {
            throw Invalid();
        }
        if (
            journal == null
            || journal.GameId != game.Id
            || journal.Ticket == Guid.Empty
            || journal.FolderHash != FolderHash(game)
            || journal.Files is not { Length: > 0 }
            || (
                !journal.Ready
                && (game.RuntimeUpdateId == journal.Ticket || !journal.Files.Any(f => f is { Missing: true }))
            )
        )
            throw Invalid();

        var seen = new HashSet<string>();
        var receipts = new Dictionary<string, string>(game.FileHashes!, StringComparer.OrdinalIgnoreCase);
        foreach (var file in journal.Files)
        {
            if (
                file == null
                || !GameRunner.IsRuntimeComponent(file.Name)
                || !seen.Add(file.Name)
                || !Hash(file.Receipt)
                || !Hash(file.After)
                || (!file.Missing && file.Receipt == file.After)
            )
                throw Invalid();
            var target = Path.GetFullPath(Path.Combine(game.Folder, file.Name));
            var expected = game.RuntimeUpdateId == journal.Ticket ? file.After : file.Receipt;
            if (!receipts.TryGetValue(target, out var saved) || saved != expected)
                throw Invalid();
        }
        return journal;
    }

    private static string? ReadHash(string path)
    {
        CheckPath(path);
        try
        {
            return FileOwnership.Fingerprint(path);
        }
        catch (IOException e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    // A restart may itself be interrupted. Already restored files and already
    // removed backups are valid states. Never infer ownership from a matching DLL alone.
    private static void FinishUpdate(string path, string folder, RuntimeJournal journal, bool committed)
    {
        if (journal.Ready)
            foreach (var file in journal.Files.Reverse())
                FinishFile(
                    Path.GetFullPath(Path.Combine(folder, file.Name)),
                    file,
                    journal.Ticket,
                    committed
                );

        if (!committed && journal.Files.Any(f => f.Missing))
        {
            // After this point a restart may only remove staged files. It must
            // never interpret a removed stage as a successful installation.
            if (journal.Ready)
                SetReady(path, journal, false);
            foreach (var file in journal.Files.Where(f => f.Missing))
            {
                var stage = StagePath(Path.GetFullPath(Path.Combine(folder, file.Name)), journal.Ticket);
                if (ReadHash(stage) is not { } hash)
                    continue;
                if (hash != file.After)
                    throw new IOException(
                        $"The staged repair for {file.Name} was edited. Check the game folder."
                    );
                File.Delete(stage);
            }
        }
        File.Delete(path);
    }

    private static void FinishFile(string target, RuntimeFileChange file, Guid ticket, bool committed)
    {
        var backup = BackupPath(target, ticket);
        var stage = StagePath(target, ticket);
        if (!committed && file.Missing && ReadHash(stage) != null)
            return;
        var before = file.Missing ? null : file.Receipt;
        var actual = ReadHash(target);
        var saved = ReadHash(backup);
        if (!committed && actual == before && saved == null)
            return;
        if (actual != file.After || (saved != before && !(committed && saved == null)))
            throw new IOException(
                $"Cannot safely recover {file.Name}. Check the file and its backup, then refresh."
            );
        if (committed)
        {
            if (saved != null)
            {
                try
                {
                    File.Delete(backup);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // The library and all target files are already committed.
                    // A leftover backup must not block launching the game or
                    // turning this journal into a permanent recovery lock.
                }
            }
        }
        else if (file.Missing)
            File.Move(target, stage);
        else
            File.Move(backup, target, overwrite: true);
    }
}
