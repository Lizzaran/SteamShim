using Microsoft.VisualStudio.TestTools.UnitTesting;
using SteamShim.Launcher.Library;

public sealed partial class LauncherTests
{
    private GameRecord DeployGame(GameLibrary library, string bundle, string name)
    {
        var game = new GameRecord
        {
            Title = name,
            Folder = root.CreateSubdirectory(name).FullName,
            Exe = "Game.exe",
            AppId = 70,
            IniText = "[Main]\nRealAppId=70\n[Loader]\nExe=Game.exe\n",
        };
        library.Insert(game);
        GameProfiles.MoveSettings(library, game, true, bundle);
        return library.LoadGames().Single(g => g.Id == game.Id);
    }

    [TestMethod]
    public void RuntimeUpdateOnlyChangesTheSelectedGameAndRefreshesOwnership()
    {
        var folder = CreateReleaseLayoutBundle("release");
        using var library = GameLibrary.CreateTemporary();
        var first = DeployGame(library, folder, "Solar Run");
        var second = DeployGame(library, folder, "Other");
        var ini = Path.Combine(first.Folder, "SteamShim.ini");
        File.AppendAllText(ini, "\n; custom values\n");
        var original = File.ReadAllBytes(ini);
        Check(!new RuntimeBundle(folder).NeedsUpdate(first), "matching files need no warning");
        foreach (var file in GameRunner.RuntimeFiles(folder))
            File.WriteAllText(file.Source, "updated " + file.Name);
        File.WriteAllText(Path.Combine(folder, "SteamShim.Updater.exe"), "central only");
        File.WriteAllText(Path.Combine(folder, "SteamShim.Launcher.exe"), "central only");
        var bundle = new RuntimeBundle(folder);
        Check(bundle.NeedsUpdate(first) && bundle.NeedsUpdate(second), "flag both previous deployments");
        var changes = bundle.Check(first);
        Check(
            changes.Length == 7 && bundle.Update(library, first, changes) == 7,
            "update all runtime components"
        );
        using var reopened = new GameLibrary(Path.GetDirectoryName(library.LibraryPath)!);
        var updated = reopened.LoadGames().Single(game => game.Id == first.Id);
        Check(!bundle.NeedsUpdate(updated) && bundle.Check(updated).Length == 0, "persist refreshed hashes");
        foreach (var file in GameRunner.RuntimeFiles(folder))
        {
            var path = Path.Combine(first.Folder, file.Name);
            Check(
                File.ReadAllText(path) == "updated " + file.Name && FileOwnership.IsUnchanged(updated, path),
                "use standalone file names and track the new content"
            );
            Check(
                File.ReadAllText(Path.Combine(second.Folder, file.Name)) == "placeholder",
                "second game left alone"
            );
        }
        Check(
            File.ReadAllBytes(ini).AsSpan().SequenceEqual(original)
                && !File.Exists(Path.Combine(first.Folder, "SteamShim.Updater.exe"))
                && !File.Exists(Path.Combine(first.Folder, "SteamShim.Launcher.exe")),
            "preserve settings and exclude desktop tools"
        );
        GameProfiles.MoveSettings(reopened, updated, false, folder);
        Check(
            !File.Exists(Path.Combine(first.Folder, "SteamShim.dll")),
            "switching back removes updated files"
        );
        Check(
            !bundle.NeedsUpdate(reopened.LoadGames().Single(g => g.Id == first.Id)),
            "managed games have no warning"
        );
    }

    [TestMethod]
    public void RuntimeUpdateProtectsForeignLockedAndEditedFiles()
    {
        var folder = CreateRuntimeBundle("central");
        using var library = GameLibrary.CreateTemporary();
        var game = DeployGame(library, folder, "Game");
        var file = Path.Combine(game.Folder, "SteamShim.dll");
        var loader = Path.Combine(game.Folder, "SteamShim.Loader.exe");
        File.WriteAllText(Path.Combine(folder, "SteamShim.Loader.exe"), "new");
        File.WriteAllText(Path.Combine(folder, "SteamShim.dll"), "new");
        var bundle = new RuntimeBundle(folder);
        var changes = bundle.Check(game);
        File.WriteAllText(file, "edited");
        Throws<IOException>(() => bundle.Update(library, game, changes), "modified user file");
        Check(
            File.ReadAllText(file) == "edited" && File.ReadAllText(loader) == "placeholder",
            "no partial writes"
        );
        File.WriteAllText(file, "placeholder");
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            Throws<IOException>(() => bundle.Update(library, game, changes), "locked game files");
        Check(File.ReadAllText(loader) == "placeholder", "preflight detects locks");
        game.FileHashes = null;
        library.Update(game);
        Check(!bundle.NeedsUpdate(game), "no automatic claim on untracked installations");
        Throws<IOException>(() => bundle.Update(library, game, changes), "no deployment receipts");
        Check(File.ReadAllText(file) == "placeholder", "never overwrite an untracked file");
    }

    [TestMethod]
    public void RuntimeUpdateRecognizesCurrentCopiesWithoutClaimingManualEdits()
    {
        var folder = CreateRuntimeBundle("central");
        using var library = GameLibrary.CreateTemporary();
        var game = DeployGame(library, folder, "Game");
        var file = Path.Combine(game.Folder, "SteamShim.dll");
        File.WriteAllText(Path.Combine(folder, "SteamShim.dll"), "new");
        File.WriteAllText(file, "new");
        var bundle = new RuntimeBundle(folder);
        Check(!bundle.NeedsUpdate(game), "already copied the latest version");
        Check(bundle.Check(game).Length == 0, "manual check finds no changes");
        Check(!FileOwnership.IsUnchanged(game, file), "manual copy stays outside launcher ownership");
        File.WriteAllText(file, "custom");
        Throws<IOException>(() => bundle.Check(game), "manual changes remain protected");
    }

    [TestMethod]
    public void RuntimeUpdateDoesNotAdvertiseBlockedRepairs()
    {
        var folder = CreateRuntimeBundle("central");
        using var library = GameLibrary.CreateTemporary();
        var game = DeployGame(library, folder, "Game");
        var file = Path.Combine(game.Folder, "SteamShim.dll");
        File.Delete(file);
        Directory.CreateDirectory(file);
        var bundle = new RuntimeBundle(folder);
        Check(!bundle.NeedsUpdate(game), "a directory cannot be replaced with a file");
        Throws<IOException>(() => bundle.Check(game), "directory occupies a required location");
        Directory.Delete(file);
        game.FileHashes![file] = "";
        Check(!bundle.NeedsUpdate(game), "missing file with an invalid receipt");
        Throws<IOException>(() => bundle.Check(game), "invalid receipt cannot authorize a repair");
        Directory.Move(game.Folder, game.Folder + "-moved");
        Check(!bundle.NeedsUpdate(game), "no update offered for a missing folder");
        Throws<IOException>(() => bundle.Check(game), "unavailable folder");
    }

    [TestMethod]
    public void RuntimeUpdateRejectsMixedDeploymentsWithANewerFile()
    {
        var folder = CreateRuntimeBundle("central");
        File.Copy(typeof(LauncherTests).Assembly.Location, Path.Combine(folder, "SteamShim.dll"), true);
        using var library = GameLibrary.CreateTemporary();
        var game = DeployGame(library, folder, "Game");
        File.WriteAllText(Path.Combine(folder, "SteamShim.Loader.exe"), "new");
        File.WriteAllText(Path.Combine(folder, "SteamShim.dll"), "older");
        var bundle = new RuntimeBundle(folder);
        Check(!bundle.NeedsUpdate(game), "don't offer an update that requires a downgrade");
        Throws<IOException>(() => bundle.Check(game), "newer component blocks the entire update");
    }

    [TestMethod]
    public void RuntimeUpdateRequiresTheSameFilesAtConfirmation()
    {
        var folder = CreateRuntimeBundle("central");
        using var library = GameLibrary.CreateTemporary();
        var game = DeployGame(library, folder, "Game");
        var file = Path.Combine(game.Folder, "SteamShim.dll");
        var loader = Path.Combine(game.Folder, "SteamShim.Loader.exe");
        File.Delete(file);
        var bundle = new RuntimeBundle(folder);
        var changes = bundle.Check(game);
        Check(changes.Length == 1, "approve a single missing file");
        File.Delete(loader);
        Throws<IOException>(() => bundle.Update(library, game, changes), "unexpected extra file");
        Check(!File.Exists(file) && !File.Exists(loader), "do not partially apply the update");
        File.WriteAllText(file, "placeholder");
        Throws<IOException>(() => bundle.Update(library, game, changes), "same count, different file");
        Check(!File.Exists(loader), "must confirm the replacement file");
        Check(bundle.Update(library, game, bundle.Check(game)) == 1, "accept after another review");
    }

    [TestMethod]
    public void RuntimeRecoveryReversesEachUncommittedStepAndAllowsLaterReleases()
    {
        var folder = CreateRuntimeBundle("central");
        using var library = GameLibrary.CreateTemporary();
        var game = DeployGame(library, folder, "Game");
        var missing = Path.Combine(game.Folder, "SteamShim.Loader.exe");
        File.Delete(missing);
        foreach (var name in new[] { "SteamShim.dll", "SteamShim.Overlay.dll" })
            File.WriteAllText(Path.Combine(folder, name), "version2");
        var bundle = new RuntimeBundle(folder);
        var changes = bundle.Check(game);
        Check(changes.Length == 3 && changes[0].Before == null, "two replacements and one repair");
        var path = library.RuntimeJournal(game.Id);
        for (int count = 0; count <= changes.Length; count++)
        {
            var journal = RuntimeBundle.PrepareUpdate(game, changes);
            RuntimeBundle.SaveJournal(path, journal);
            journal = RuntimeBundle.StageRepairs(path, journal, changes);
            foreach (var change in changes.Take(count))
                RuntimeBundle.ApplyFile(change, journal.Ticket);
            using var next = new GameLibrary(Path.GetDirectoryName(library.LibraryPath)!);
            Check(RuntimeBundle.RecoverAll(next).Count == 0, "restart resolves the pending files");
            RuntimeBundle.Recover(next, game.Id);
            Check(!File.Exists(path) && !File.Exists(missing), "new file rolled back and journal removed");
            Check(
                changes
                    .Skip(1)
                    .All(c =>
                        FileOwnership.IsUnchanged(game, c.Target) && !File.Exists(c.Backup(journal.Ticket))
                    ),
                "old files and ownership agree after restart"
            );
        }
        Check(bundle.Update(library, game, changes) == 3, "retry the complete update");
        game = library.LoadGames().Single();
        File.WriteAllText(Path.Combine(folder, "SteamShim.dll"), "version3");
        var later = new RuntimeBundle(folder);
        Check(
            later.NeedsUpdate(game) && later.Update(library, game, later.Check(game)) == 1,
            "the next release still owns the original interrupted component"
        );
    }

    [TestMethod]
    public void RuntimeRecoveryKeepsManualCopiesMadeBeforeARepair()
    {
        var folder = CreateRuntimeBundle("central");
        using var library = GameLibrary.CreateTemporary();
        var game = DeployGame(library, folder, "Game");
        var file = Path.Combine(game.Folder, "SteamShim.dll");
        File.Delete(file);
        File.WriteAllText(Path.Combine(folder, "SteamShim.dll"), "updated");
        var changes = new RuntimeBundle(folder).Check(game);
        var journal = RuntimeBundle.PrepareUpdate(game, changes);
        var path = library.RuntimeJournal(game.Id);
        RuntimeBundle.SaveJournal(path, journal);
        // The launcher has not copied anything yet. Someone else filled the gap.
        File.Copy(changes.Single().File.Source, file);
        RuntimeBundle.Recover(library, game.Id);
        Check(File.Exists(file) && File.ReadAllText(file) == "updated", "keep identical manual copy");
        Check(!FileOwnership.IsUnchanged(game, file) && !File.Exists(path), "do not claim the copy");

        File.Delete(file);
        RuntimeBundle.SaveJournal(path, journal);
        journal = RuntimeBundle.StageRepairs(path, journal, changes);
        File.Copy(changes.Single().File.Source, file);
        Throws<IOException>(
            () => RuntimeBundle.ApplyFile(changes.Single(), journal.Ticket),
            "concurrent copy wins"
        );
        RuntimeBundle.Recover(library, game.Id);
        Check(
            File.Exists(file) && File.ReadAllText(file) == "updated",
            "keep a manual copy made after staging"
        );
        Check(!Directory.EnumerateFiles(game.Folder, "*.repair").Any(), "clean the unused stage");
    }

    [TestMethod]
    public void RuntimeRecoveryResumesAnInterruptedRollbackAndCleanup()
    {
        var folder = CreateRuntimeBundle("central");
        using var library = GameLibrary.CreateTemporary();
        var game = DeployGame(library, folder, "Game");
        File.WriteAllText(Path.Combine(folder, "SteamShim.Loader.exe"), "new loader");
        var dll = Path.Combine(game.Folder, "SteamShim.dll");
        File.Delete(dll);
        var changes = new RuntimeBundle(folder).Check(game);
        var journal = RuntimeBundle.PrepareUpdate(game, changes);
        var path = library.RuntimeJournal(game.Id);
        RuntimeBundle.SaveJournal(path, journal);
        journal = RuntimeBundle.StageRepairs(path, journal, changes);
        foreach (var change in changes)
            RuntimeBundle.ApplyFile(change, journal.Ticket);

        // Recovery works in reverse order. Stop after the DLL has been moved back.
        using (File.Open(changes[0].Target, FileMode.Open, FileAccess.Read, FileShare.None))
            Check(RuntimeBundle.RecoverAll(library).ContainsKey(game.Id), "locked loader pauses rollback");
        Check(File.Exists(path) && !File.Exists(dll), "repair reversed before interruption");
        var stage = Directory.EnumerateFiles(game.Folder, "*.repair").Single();
        File.Copy(changes[1].File.Source, dll);
        using (File.Open(stage, FileMode.Open, FileAccess.Read, FileShare.Read))
            Check(RuntimeBundle.RecoverAll(library).ContainsKey(game.Id), "cleanup can resume later");
        Check(FileOwnership.IsUnchanged(game, changes[0].Target), "the old loader was restored");
        File.Delete(stage);
        using var reopened = new GameLibrary(Path.GetDirectoryName(library.LibraryPath)!);
        RuntimeBundle.Recover(reopened, game.Id);
        Check(File.Exists(dll) && !File.Exists(path), "cleanup leaves the manual copy alone across restarts");
    }

    [TestMethod]
    public void RuntimeRecoveryFinishesCommittedUpdatesAndRepairs()
    {
        var folder = CreateRuntimeBundle("central");
        using var library = GameLibrary.CreateTemporary();
        var game = DeployGame(library, folder, "Game");
        foreach (var repair in new[] { false, true })
        {
            if (repair)
                File.Delete(Path.Combine(game.Folder, "SteamShim.dll"));
            else
                foreach (var file in GameRunner.RuntimeFiles(folder))
                    File.WriteAllText(file.Source, "updated");
            var bundle = new RuntimeBundle(folder);
            var changes = bundle.Check(game);
            var journal = RuntimeBundle.PrepareUpdate(game, changes);
            var path = library.RuntimeJournal(game.Id);
            library.UpdateRuntime(game, journal.Ticket, () =>
            {
                RuntimeBundle.SaveJournal(path, journal);
                journal = RuntimeBundle.StageRepairs(path, journal, changes);
                foreach (var change in changes)
                {
                    RuntimeBundle.ApplyFile(change, journal.Ticket);
                    game.FileHashes![change.Target] = change.File.Hash;
                }
            });
            if (!repair)
                File.Delete(changes[0].Backup(journal.Ticket));
            using var next = new GameLibrary(Path.GetDirectoryName(library.LibraryPath)!);
            RuntimeBundle.Recover(next, game.Id);
            game = library.LoadGames().Single();
            Check(bundle.Check(game).Length == 0 && !File.Exists(path), "keep the committed files");
            Check(
                changes.All(c =>
                    FileOwnership.IsUnchanged(game, c.Target) && !File.Exists(c.Backup(journal.Ticket))
                ),
                "complete interrupted cleanup"
            );
        }
    }

    [TestMethod]
    public void RuntimeRecoveryProtectsEditsAndRejectsForeignTargets()
    {
        var folder = CreateRuntimeBundle("central");
        using var library = GameLibrary.CreateTemporary();
        var game = DeployGame(library, folder, "Game");
        var other = DeployGame(library, folder, "Other");
        File.WriteAllText(Path.Combine(folder, "SteamShim.dll"), "updated");
        var bundle = new RuntimeBundle(folder);
        var changes = bundle.Check(game);
        var change = changes.Single();
        var journal = RuntimeBundle.PrepareUpdate(game, changes);
        var path = library.RuntimeJournal(game.Id);
        RuntimeBundle.SaveJournal(path, journal);
        RuntimeBundle.ApplyFile(change, journal.Ticket);
        var backup = change.Backup(journal.Ticket);
        File.WriteAllText(change.Target, "manual");
        var errors = RuntimeBundle.RecoverAll(library);
        Check(
            errors.Count == 1
                && errors.ContainsKey(game.Id)
                && File.Exists(backup)
                && File.ReadAllText(change.Target) == "manual",
            "a manual edit stops only that game's recovery"
        );
        Throws<IOException>(() => library.Delete(game.Id), "keep the recovery record");
        Check(bundle.Update(library, other, bundle.Check(other)) == 1, "other games remain usable");
        File.WriteAllText(change.Target, "updated");
        File.WriteAllText(backup, "manual");
        Throws<IOException>(() => RuntimeBundle.Recover(library, game.Id), "changed backup");
        File.WriteAllText(backup, "placeholder");
        File.Delete(path);
        RuntimeBundle.SaveJournal(
            path,
            journal with
            {
                Files = [journal.Files[0] with { Name = "../SteamShim.ini" }],
            }
        );
        Throws<IOException>(() => RuntimeBundle.Recover(library, game.Id), "invalid target");
        File.WriteAllText(path, "{");
        Throws<IOException>(() => RuntimeBundle.Recover(library, game.Id), "broken journal");
        Check(
            File.Exists(backup) && File.ReadAllText(change.Target) == "updated",
            "preserve recovery evidence"
        );
        File.Delete(path);
        RuntimeBundle.SaveJournal(path, journal);
        RuntimeBundle.Recover(library, game.Id);
        Check(FileOwnership.IsUnchanged(game, change.Target), "retry after restoring valid files");
    }

    [TestMethod]
    public void RuntimeRecoveryToleratesBackupCleanupFailureAfterCommit()
    {
        var folder = CreateRuntimeBundle("central");
        using var library = GameLibrary.CreateTemporary();
        var game = DeployGame(library, folder, "Game");
        foreach (var file in GameRunner.RuntimeFiles(folder))
            File.WriteAllText(file.Source, "updated");
        var bundle = new RuntimeBundle(folder);
        var changes = bundle.Check(game);
        var journal = RuntimeBundle.PrepareUpdate(game, changes);
        var path = library.RuntimeJournal(game.Id);
        library.UpdateRuntime(game, journal.Ticket, () =>
        {
            RuntimeBundle.SaveJournal(path, journal);
            journal = RuntimeBundle.StageRepairs(path, journal, changes);
            foreach (var change in changes)
            {
                RuntimeBundle.ApplyFile(change, journal.Ticket);
                game.FileHashes![change.Target] = change.File.Hash;
            }
        });
        var backup = changes[0].Backup(journal.Ticket);
        File.SetAttributes(backup, FileAttributes.ReadOnly);
        try
        {
            RuntimeBundle.Recover(library, game.Id);
            Check(
                !File.Exists(path) && bundle.Check(game).Length == 0,
                "a leftover backup does not block the committed installation"
            );
        }
        finally
        {
            File.SetAttributes(backup, FileAttributes.Normal);
            File.Delete(backup);
        }
    }

    [TestMethod]
    public void RuntimeRecoveryCanBeDiscardedWhileKeepingEvidence()
    {
        var folder = CreateRuntimeBundle("central");
        using var library = GameLibrary.CreateTemporary();
        var game = DeployGame(library, folder, "Game");
        File.WriteAllText(Path.Combine(folder, "SteamShim.dll"), "updated");
        var bundle = new RuntimeBundle(folder);
        var changes = bundle.Check(game);
        var change = changes.Single();
        var journal = RuntimeBundle.PrepareUpdate(game, changes);
        var path = library.RuntimeJournal(game.Id);
        RuntimeBundle.SaveJournal(path, journal);
        RuntimeBundle.ApplyFile(change, journal.Ticket);
        var backup = change.Backup(journal.Ticket);
        File.WriteAllText(change.Target, "manual");
        Check(RuntimeBundle.RecoverAll(library).ContainsKey(game.Id), "manual edit blocks recovery");
        library.DiscardRuntimeUpdate(game.Id);
        Check(
            !File.Exists(path) && File.Exists(backup) && File.ReadAllText(change.Target) == "manual",
            "discarding the record preserves game and backup files"
        );
        var refreshed = library.LoadGames().Single(entry => entry.Id == game.Id);
        Check(
            !new RuntimeBundle(folder).NeedsUpdate(refreshed)
                && new RuntimeBundle(folder).Check(refreshed).Length == 0,
            "discarding the record untracks a manual replacement instead of leaving stale receipts"
        );
        Check(
            !RuntimeBundle.RecoverAll(library).ContainsKey(game.Id),
            "discarding the record clears the recovery block"
        );
        library.Delete(game.Id);
    }

    [TestMethod]
    public void RuntimeRecoveryDiscardAdoptsAppliedReplacementWithoutBackup()
    {
        var folder = CreateRuntimeBundle("central");
        using var library = GameLibrary.CreateTemporary();
        var game = DeployGame(library, folder, "Game");
        File.WriteAllText(Path.Combine(folder, "SteamShim.dll"), "updated");
        var bundle = new RuntimeBundle(folder);
        var changes = bundle.Check(game);
        var change = changes.Single();
        var journal = RuntimeBundle.PrepareUpdate(game, changes);
        var path = library.RuntimeJournal(game.Id);
        RuntimeBundle.SaveJournal(path, journal);
        RuntimeBundle.ApplyFile(change, journal.Ticket);
        File.Delete(change.Backup(journal.Ticket));
        Check(
            RuntimeBundle.RecoverAll(library).ContainsKey(game.Id),
            "a missing backup blocks automatic recovery"
        );

        library.DiscardRuntimeUpdate(game.Id);
        var refreshed = library.LoadGames().Single(entry => entry.Id == game.Id);
        Check(
            !File.Exists(path)
                && File.Exists(change.Target)
                && new RuntimeBundle(folder).Check(refreshed).Length == 0
                && !new RuntimeBundle(folder).NeedsUpdate(refreshed),
            "discarding the record adopts an already applied replacement"
        );
        library.Delete(game.Id);
    }

    [TestMethod]
    public void RuntimeRecoveryDiscardRestoresCommittedReceiptAfterManualRevert()
    {
        var folder = CreateRuntimeBundle("central");
        using var library = GameLibrary.CreateTemporary();
        var game = DeployGame(library, folder, "Game");
        var source = Path.Combine(folder, "SteamShim.dll");
        var target = Path.Combine(game.Folder, "SteamShim.dll");
        var oldBytes = File.ReadAllBytes(target);
        File.WriteAllText(source, "updated");
        var bundle = new RuntimeBundle(folder);
        var changes = bundle.Check(game);
        var change = changes.Single();
        var journal = RuntimeBundle.PrepareUpdate(game, changes);
        var path = library.RuntimeJournal(game.Id);
        library.UpdateRuntime(game, journal.Ticket, () =>
        {
            RuntimeBundle.SaveJournal(path, journal);
            journal = RuntimeBundle.StageRepairs(path, journal, changes);
            RuntimeBundle.ApplyFile(change, journal.Ticket);
            game.FileHashes![change.Target] = change.File.Hash;
        });
        var committed = library.LoadGames().Single(entry => entry.Id == game.Id);
        Check(
            committed.RuntimeUpdateId == journal.Ticket && File.Exists(path),
            "fixture has a committed update journal"
        );
        File.WriteAllBytes(target, oldBytes);
        Check(
            FileOwnership.Fingerprint(target) == change.Before,
            "fixture revert restores the original receipt bytes"
        );
        library.DiscardRuntimeUpdate(game.Id);
        var refreshed = library.LoadGames().Single(entry => entry.Id == game.Id);
        Check(!File.Exists(path), "discarding a committed update removes its journal");
        Check(
            File.ReadAllBytes(target).SequenceEqual(oldBytes),
            "discarding a committed update keeps the reverted file"
        );
        var remaining = new RuntimeBundle(folder).Check(refreshed);
        Check(
            remaining.Length == 1
                && remaining[0].Before == change.Before
                && refreshed.FileHashes![target] == change.Before,
            "discarding a committed update restores the receipt for the reverted file"
        );
        Check(
            new RuntimeBundle(folder).NeedsUpdate(refreshed),
            "a reverted committed file can be updated again after discard"
        );
        library.Delete(game.Id);
    }

    [TestMethod]
    public void RuntimeRecoveryDiscardPrunesReceiptsOutsideTheCurrentFolder()
    {
        using var library = GameLibrary.CreateTemporary();
        var folder = CreateRuntimeBundle("central");
        var game = DeployGame(library, folder, "Game");
        var stale = Path.Combine(root.FullName, "moved", "SteamShim.dll");
        library.ReconcileRuntime(game, existing =>
        {
            existing.FileHashes![stale] = new string('A', 64);
            existing.RuntimeUpdateId = Guid.NewGuid();
        });
        var path = library.RuntimeJournal(game.Id);
        File.WriteAllText(path, "{");
        library.DiscardRuntimeUpdate(game.Id);
        var refreshed = library.LoadGames().Single(entry => entry.Id == game.Id);
        Check(
            !File.Exists(path)
                && !refreshed.FileHashes!.ContainsKey(stale)
                && refreshed.RuntimeUpdateId == Guid.Empty,
            "discarding an invalid journal drops stale receipts from a moved folder"
        );
        library.Delete(game.Id);
    }

    [TestMethod]
    public void RuntimeUpdateRevertsFilesIfReceiptsCannotBeSaved()
    {
        var folder = CreateRuntimeBundle("central");
        using var library = GameLibrary.CreateTemporary();
        var game = DeployGame(library, folder, "Game");
        var missing = Path.Combine(game.Folder, "x86", "SteamShim.dll");
        File.Delete(missing);
        Check(new RuntimeBundle(folder).NeedsUpdate(game), "missing tracked file");
        File.WriteAllText(Path.Combine(folder, "SteamShim.Loader.exe"), "new");
        var bundle = new RuntimeBundle(folder);
        var changes = bundle.Check(game);
        using (File.Open(library.LibraryPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Throws<IOException>(() => bundle.Update(library, game, changes), "blocked library save");
        Check(
            !File.Exists(library.RuntimeJournal(game.Id))
                && !File.Exists(missing)
                && File.ReadAllText(Path.Combine(game.Folder, "SteamShim.Loader.exe")) == "placeholder",
            "rollback creations and replacements"
        );
        Check(bundle.Update(library, game, changes) == 2 && File.Exists(missing), "retry after failure");
        Throws<IOException>(() => bundle.Update(library, game, changes), "stale library record");
        Check(
            !Directory.EnumerateFiles(game.Folder, "*.bak", SearchOption.AllDirectories).Any(),
            "clean temporary backups"
        );
    }
}
