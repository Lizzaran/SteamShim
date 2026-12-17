using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim;
using SteamShim.Launcher.Library;
using SteamShim.Shell.Profiles;

public sealed partial class LauncherTests
{
    [TestMethod]
    public void CheckCachedLibrary()
    {
        var dir = root.CreateSubdirectory("cache-views").FullName;
        using var library = new GameLibrary(dir);
        var game = new GameRecord
        {
            Folder = dir,
            Title = "Original",
            FileHashes = new() { ["sample"] = "kept" },
            Extra = new() { ["custom"] = JsonSerializer.SerializeToElement("safe") },
        };
        library.Insert(
            game,
            [
                new DlcRecord
                {
                    AppId = 99,
                    Name = "Note",
                    Extra = new() { ["extra"] = JsonSerializer.SerializeToElement(true) },
                },
            ]
        );
        var read = library.LoadGames().Single();
        read.Title = "changed";
        read.FileHashes!.Clear();
        read.Extra!.Clear();
        var child = library.LoadDlc(game.Id).Single();
        child.Name = "lost";
        child.Extra!.Clear();
        var fresh = library.FindByFolder(dir)!;
        var detached = JsonSerializer.Deserialize<GameRecord>(JsonSerializer.Serialize(fresh))!;
        Check(
            fresh.Title == "Original" && fresh.FileHashes!.Count == 1 && fresh.Extra!.Count == 1,
            "cache protects nested metadata"
        );
        Check(library.LoadDlc(game.Id).Single() is { Name: "Note", Extra.Count: 1 }, "DLC cache detached");
        Throws<InvalidDataException>(
            () => library.SaveDlc(game.Id, [new() { AppId = 7 }, new() { AppId = 7 }]),
            "duplicate data rejected"
        );
        Check(library.LoadDlc(game.Id).Single().Name == "Note", "failed edit does not poison cache");
        using var competing = new GameLibrary(dir);
        var changed = competing.LoadGames().Single();
        changed.Title = "New";
        competing.Update(changed);
        Check(library.LoadGames().Single().Title == "New", "fresh bytes invalidate the cache");
        Check(library.FindByFolder(dir)?.Title == "New", "the folder index follows refreshed data");
        Throws<IOException>(
            () => library.Update(detached),
            "deserialized records cannot overwrite newer edits"
        );
        Throws<IOException>(() => library.Update(fresh), "old editor remains stale after cache refresh");
        var relocated = library.FindByFolder(dir)!;
        relocated.Folder = root.CreateSubdirectory("relocated").FullName;
        library.Update(relocated);
        Check(
            library.FindByFolder(dir) == null && library.FindByFolder(relocated.Folder)?.Id == game.Id,
            "relocating a record invalidates both folder lookups"
        );
        library.Delete(game.Id);
        Check(library.FindByFolder(relocated.Folder) == null, "removed folders leave the index");
    }

    [TestMethod]
    public void CheckInterruptedMoves()
    {
        var directory = root.CreateSubdirectory("move-journal").FullName;
        var folder = root.CreateSubdirectory("move-folder").FullName;
        var path = Path.Combine(folder, "SteamShim.ini");
        using var library = new GameLibrary(directory);
        library.Insert(new GameRecord { Folder = folder, Title = "Recovery" });
        GameRecord Current() => library.LoadGames().Single();
        var values = GameProfiles.ForGame(Current(), library).Saved;
        var original = Encoding.UTF8.GetBytes("; previous\n[Main]\nLanguage=italian\n");
        var exported = Encoding.UTF8.GetBytes("[Main]\nLanguage=english\n");
        string journal = library.LibraryPath + ".profile-move";
        void Restart()
        {
            using var next = new GameLibrary(directory);
            GameProfiles.RecoverInterruptedMove(next);
            GameProfiles.RecoverInterruptedMove(next);
        }
        foreach (var withFile in new[] { false, true })
        {
            if (withFile)
                File.WriteAllBytes(path, original);
            using (
                GameProfiles.BeginMove(
                    library,
                    Current(),
                    values,
                    withFile ? original : null,
                    exported,
                    out var held
                )
            )
            {
                if (withFile)
                    File.Move(path, held);
                File.WriteAllBytes(path, exported);
            }
            Restart();
            Check(
                (withFile ? File.ReadAllBytes(path).SequenceEqual(original) : !File.Exists(path))
                    && !File.Exists(journal),
                "interrupted export is reversed before the library commit"
            );
        }

        string stage;
        using (var move = GameProfiles.BeginMove(library, Current(), values, original, exported, out stage))
        {
            File.Move(path, stage);
            File.WriteAllBytes(path, exported);
            var active = Current();
            active.ProfileMode = "Standalone";
            library.UpdateDesktopProfile(active, move);
        }
        Restart();
        Check(
            !File.Exists(stage) && File.ReadAllBytes(path).SequenceEqual(exported),
            "committed export completed"
        );
        var activeValues = GameProfiles.ForGame(Current(), library).Saved;
        using (var move = GameProfiles.BeginMove(library, Current(), activeValues, exported, null, out stage))
        {
            var active = Current();
            active.ProfileMode = "Managed";
            active.GuiSettings = JsonSerializer.SerializeToElement(
                activeValues,
                ProfileJsonContext.Default.Preferences
            );
            library.UpdateDesktopProfile(active, move);
        }
        File.WriteAllText(path, "changed by user");
        Throws<IOException>(Restart, "recovery refuses a file edited after interruption");
        Check(
            File.ReadAllText(path) == "changed by user" && File.Exists(journal),
            "unrecognized content is left intact"
        );
        File.WriteAllBytes(path, exported);
        Restart();
        Check(
            !File.Exists(path) && !File.Exists(journal) && !File.Exists(stage),
            "committed import completed exactly once"
        );
    }

    [TestMethod]
    public void CheckIncompleteMove()
    {
        var directory = root.CreateSubdirectory("incomplete-move").FullName;
        var folder = root.CreateSubdirectory("incomplete-folder").FullName;
        var path = Path.Combine(folder, "SteamShim.ini");
        using var library = new GameLibrary(directory);
        library.Insert(new GameRecord { Folder = folder, Title = "Interrupted export" });
        var game = library.LoadGames().Single();
        var values = GameProfiles.ForGame(game, library).Saved;
        var original = Encoding.UTF8.GetBytes("[Main]\nLanguage=italian\n");
        var exported = Encoding.UTF8.GetBytes("[Main]\nLanguage=english\n");
        var journal = library.LibraryPath + ".profile-move";
        File.WriteAllBytes(path, original);
        var before = File.ReadAllBytes(library.LibraryPath);
        GameProfiles.BeginMove(library, game, values, original, exported, out var held).Dispose();
        var complete = File.ReadAllText(journal);
        var incomplete = System.Text.Json.Nodes.JsonNode.Parse(complete)!.AsObject();
        Check(incomplete.Remove("Exported"), "simulate missing export field");
        File.WriteAllText(journal, incomplete.ToJsonString());
        Throws<IOException>(
            () => GameProfiles.RecoverInterruptedMove(library),
            "a missing export field must never be treated as an import"
        );
        File.WriteAllText(journal, complete[..^1] + ",\"Exported\":null}");
        Throws<IOException>(
            () => GameProfiles.RecoverInterruptedMove(library),
            "duplicate journal fields cannot change transfer direction"
        );
        incomplete["Exported"] = "broken";
        File.WriteAllText(journal, incomplete.ToJsonString());
        Throws<IOException>(
            () => GameProfiles.RecoverInterruptedMove(library),
            "invalid fingerprints block recovery"
        );
        Check(
            File.ReadAllBytes(path).SequenceEqual(original)
                && File.ReadAllBytes(library.LibraryPath).SequenceEqual(before)
                && !File.Exists(held)
                && File.Exists(journal),
            "incomplete journal leaves the original files intact"
        );
        File.WriteAllText(journal, complete);
        GameProfiles.RecoverInterruptedMove(library);
        Check(!File.Exists(journal) && File.ReadAllBytes(path).SequenceEqual(original), "retry is safe");
    }

    [TestMethod]
    public async Task CheckMoveDuringSave()
    {
        using var library = GameLibrary.CreateTemporary();
        var folder = root.CreateSubdirectory("move-during-save").FullName;
        var path = Path.Combine(folder, "SteamShim.ini");
        library.Insert(new GameRecord { Folder = folder, Title = "Concurrent editing" });
        var game = library.LoadGames().Single();
        var values = GameProfiles.ForGame(game, library).Saved;
        var bytes = Encoding.UTF8.GetBytes("[Main]\nLanguage=italian\n");
        File.WriteAllBytes(path, bytes);
        var before = File.ReadAllBytes(library.LibraryPath);
        var journal = library.LibraryPath + ".profile-move";
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var saving = Task.Run(() =>
        {
            using var editor = AtomicFile.AcquireDocumentWriter(path);
            entered.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("Profile editor did not finish.");
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Throws<IOException>(
                () => GameProfiles.MoveSettings(library, game, true),
                "busy INI blocks mode change"
            );
            Check(!File.Exists(journal), "blocked move creates no journal");
            GameProfiles.BeginMove(library, game, values, null, bytes, out _).Dispose();
            Throws<IOException>(
                () => GameProfiles.RecoverInterruptedMove(library),
                "busy INI blocks recovery"
            );
            Check(
                File.Exists(journal)
                    && File.ReadAllBytes(path).SequenceEqual(bytes)
                    && File.ReadAllBytes(library.LibraryPath).SequenceEqual(before),
                "editor keeps both files until saving completes"
            );
        }
        finally
        {
            release.Set();
            await saving;
        }
        GameProfiles.RecoverInterruptedMove(library);
        Check(
            !File.Exists(journal) && !File.Exists(path),
            "recovery retries after the editor releases the file"
        );
        GameProfiles.MoveSettings(library, game, true);
        Check(GameProfiles.UsesGameIni(library.LoadGames().Single()), "switch succeeds after the conflict");
    }
}
