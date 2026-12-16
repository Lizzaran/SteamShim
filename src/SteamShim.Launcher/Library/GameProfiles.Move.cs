using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SteamShim.Shell.Profiles;

namespace SteamShim.Launcher.Library;

// Only IDs and fingerprints go into the journal. Resolve the real location from the library.
internal sealed record PendingProfileMove(
    long GameId,
    Guid Ticket,
    string Folder,
    string Settings,
    string? Original,
    string? Exported
);

// A null Exported value means an import. An absent field has no such meaning.
[JsonSourceGenerationOptions(
    RespectRequiredConstructorParameters = true,
    AllowDuplicateProperties = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
)]
[JsonSerializable(typeof(PendingProfileMove))]
internal sealed partial class MoveJsonContext : JsonSerializerContext;

internal sealed class ActiveProfileMove(FileStream journal, long gameId, string backupPath) : IDisposable
{
    internal string Name => journal.Name;
    internal string BackupPath => backupPath;

    internal bool Owns(GameLibrary library, long id) =>
        journal.CanRead && gameId == id && Name == library.ProfileMovePath;

    public void Dispose() => journal.Dispose();
}

internal static partial class GameProfiles
{
    private static string Fingerprint(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static string? Digest(byte[]? bytes) => bytes == null ? null : Fingerprint(bytes);

    private static string SettingsHash(Preferences settings) =>
        Fingerprint(JsonSerializer.SerializeToUtf8Bytes(settings, ProfileJsonContext.Default.Preferences));

    private static string FolderHash(GameRecord game) => Fingerprint(Encoding.UTF8.GetBytes(GameIni(game)));

    private static string BackupPath(GameLibrary library, PendingProfileMove move) =>
        Path.Combine(LibraryFolder(library), "ProfileBackups", $"{move.GameId}-{move.Ticket:N}.ini");

    private static void EnsureBackup(string path, byte[] original)
    {
        var existing = ReadExisting(path);
        if (existing == null)
        {
            AtomicFile.Create(path, original);
            VerifyFile(path, original);
        }
        else if (!existing.AsSpan().SequenceEqual(original))
            throw new IOException("The settings backup has changed. Check the backup and retry the move.");
    }

    internal static ActiveProfileMove BeginMove(
        GameLibrary library,
        GameRecord game,
        Preferences settings,
        byte[]? original,
        byte[]? exported,
        out string heldPath
    )
    {
        var entry = new PendingProfileMove(
            game.Id,
            Guid.NewGuid(),
            FolderHash(game),
            SettingsHash(settings),
            Digest(original),
            Digest(exported)
        );
        heldPath = GameIni(game) + $".{entry.Ticket:N}.pending";
        var journal = library.ProfileMovePath;
        using var writer = library.AcquireWriter();
        library.RequireNoPendingMove();
        var current = library.LoadGames().FirstOrDefault(entry => entry.Id == game.Id);
        if (game.EditStamp == null || !ReferenceEquals(game.EditStamp, current?.EditStamp))
            throw new AtomicFile.DocumentChangedException();
        var backup = BackupPath(library, entry);
        if (original != null)
            EnsureBackup(backup, original);
        AtomicFile.Create(
            journal,
            JsonSerializer.SerializeToUtf8Bytes(entry, MoveJsonContext.Default.PendingProfileMove)
        );
        // Recovery can only read this file after the active writer has closed it.
        return new ActiveProfileMove(
            File.Open(journal, FileMode.Open, FileAccess.Read, FileShare.Delete),
            game.Id,
            backup
        );
    }

    internal static void RecoverInterruptedMove(GameLibrary library)
    {
        var journal = library.ProfileMovePath;
        if (!library.HasPendingMove)
            return;
        using var writer = library.AcquireWriter();
        if (!library.HasPendingMove)
            return;
        PendingProfileMove? move;
        try
        {
            move = JsonSerializer.Deserialize(
                File.ReadAllBytes(journal),
                MoveJsonContext.Default.PendingProfileMove
            );
        }
        catch (JsonException error)
        {
            // A damaged journal is not a damaged library. Never offer library restore for it.
            throw new IOException(
                "The pending settings change is unreadable. Check library.json.profile-move before retrying. No files were moved.",
                error
            );
        }
        static IOException Conflict() =>
            new(
                "An interrupted settings change could not be resolved. Check the game folder and library before retrying."
            );
        static bool ValidHash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
        if (
            move == null
            || move.GameId <= 0
            || move.Ticket == Guid.Empty
            || !ValidHash(move.Folder)
            || !ValidHash(move.Settings)
            || (move.Original == null && move.Exported == null)
            || (move.Original != null && !ValidHash(move.Original))
            || (move.Exported != null && !ValidHash(move.Exported))
        )
            throw Conflict();
        var game = library.LoadGames().FirstOrDefault(item => item.Id == move.GameId);
        if (game == null || FolderHash(game) != move.Folder || !Directory.Exists(game.Folder))
            throw Conflict();

        var path = GameIni(game);
        using var editor = AtomicFile.AcquireDocumentWriter(path);
        var heldPath = path + $".{move.Ticket:N}.pending";
        var currentBytes = ReadExisting(path);
        var current = Digest(currentBytes);
        var held = Digest(ReadExisting(heldPath));
        if (held != null && held != move.Original)
            throw Conflict();

        // The atomic library commit decides whether to complete the operation or undo it.
        var standalone = UsesGameIni(game);
        if (!standalone && SettingsHash(ReadManaged(game, library)) != move.Settings)
            throw Conflict();

        if (standalone && move.Exported != null)
        {
            if (current != move.Exported)
                throw Conflict();
        }
        else if (!standalone && move.Exported == null)
        {
            if (current != null)
            {
                if (held != null || current != move.Original)
                    throw Conflict();
                EnsureBackup(BackupPath(library, move), currentBytes!);
                File.Move(path, heldPath);
                held = Digest(ReadExisting(heldPath));
                if (held != move.Original)
                    throw Conflict();
            }
        }
        else if (held != null)
        {
            if (current != null && current != move.Exported)
                throw Conflict();
            File.Move(heldPath, path, overwrite: current != null);
            held = null;
        }
        else if (current != move.Original)
        {
            if (move.Original != null || current != move.Exported)
                throw Conflict();
            File.Delete(path);
        }

        if (held != null)
        {
            // Comments and unknown fields may exist only in the held original.
            // A legacy journal may not yet have a backup named after its ticket.
            var original = ReadExisting(heldPath);
            if (original == null || Fingerprint(original) != move.Original)
                throw Conflict();
            EnsureBackup(BackupPath(library, move), original);
            VerifyFile(heldPath, original);
            File.Delete(heldPath);
        }
        File.Delete(journal);
    }
}
