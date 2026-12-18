using System.Diagnostics;
using System.Text.Json;
using SteamShim;

partial class Program
{
    static void TestStorageInventoryRegressions(string root)
    {
        CheckSharedStreamQuota(root);
        CheckExternalGrowthQuota(root);
        CheckSubmitDestroyBaseline(root);
        CheckLegacyInventoryMigration(root);
        CheckPropertyTokenListing(root);
        if (OperatingSystem.IsWindows())
        {
            CheckStorageVerification(root);
            CheckDirectoryRaceCleanup(root);
        }
    }

    private static void CheckSharedStreamQuota(string root)
    {
        const int chunkSize = 1024 * 1024;
        var path = Path.Combine(root, "storage-shared-streams");
        var first = new LocalStorage(path);
        var second = new LocalStorage(path + Path.DirectorySeparatorChar);
        using (var fill = File.Create(Path.Combine(first.Root, "fill.bin")))
            fill.SetLength((long)LocalStorage.QuotaBytes - 2L * chunkSize);

        var streamA = first.OpenStream("a.bin");
        var streamB = second.OpenStream("b.bin");
        try
        {
            using var start = new Barrier(2);
            int Run(LocalStorage storage, ulong stream)
            {
                if (!start.SignalAndWait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("Timed out waiting for the second stream.");
                var chunk = new byte[chunkSize];
                int accepted = 0;
                for (int round = 0; round < 4; round++)
                    if (storage.WriteStream(stream, chunk))
                        accepted++;
                return accepted;
            }
            var a = Task.Factory.StartNew(
                () => Run(first, streamA),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            );
            var b = Task.Factory.StartNew(
                () => Run(second, streamB),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            );
            Task.WaitAll(a, b);
            Check(
                a.Result + b.Result == 2,
                "two instances streaming concurrently share one incremental quota"
            );
            Check(
                first.Size("a.bin") + first.Size("b.bin") == 2L * chunkSize,
                "shared quota accounting prevents over-allocation"
            );
        }
        finally
        {
            first.CloseStream(streamA);
            second.CloseStream(streamB);
        }
    }

    private static void CheckExternalGrowthQuota(string root)
    {
        var storage = new LocalStorage(Path.Combine(root, "storage-external-growth"));
        var stream = storage.OpenStream("target.bin");
        try
        {
            Check(storage.WriteStream(stream, new byte[16]), "initial incremental stream write succeeds");
            using (var external = File.Create(Path.Combine(storage.Root, "external.bin")))
                external.SetLength((long)LocalStorage.QuotaBytes - 8);
            Thread.Sleep(LocalStorage.OccupancyRefreshMilliseconds + 150);
            Check(
                !storage.WriteStream(stream, new byte[16]),
                "external growth is detected after the occupancy record goes stale"
            );
            Check(
                storage.AvailableBytes() == 0,
                "a fresh enumeration agrees with the quota after external growth"
            );
        }
        finally
        {
            storage.CloseStream(stream);
        }
    }

    private static void CheckSubmitDestroyBaseline(string root)
    {
        var definitions = Path.Combine(root, "storage-submit-definitions.json");
        File.WriteAllText(
            definitions,
            """{"item_definition_ids":[10],"items_count":1,"10":{"name":"FromDefinition"}}"""
        );

        var saved = Path.Combine(root, "storage-submit-baseline.json");
        var inventory = new LocalInventory(definitions, saved);
        var callbacks = new CallbackDispatcher();
        int handle = inventory.Create(callbacks);
        ulong id = (ulong)handle;
        Check(
            inventory.SetProperty(id, 10, "Name", "first") && inventory.Submit(callbacks, id),
            "submit establishes a saved baseline"
        );
        while (callbacks.TryDequeue(out _)) { }
        Check(inventory.SetProperty(id, 10, "Name", "second"), "second edit is pending");
        inventory.AfterSaveForTests = () => inventory.Destroy(callbacks, handle);
        bool savedDuringDestroy = inventory.Submit(callbacks, id);
        inventory.AfterSaveForTests = null;
        Check(
            !savedDuringDestroy
                && File.ReadAllText(saved).Contains("\"second\"", StringComparison.Ordinal)
                && !callbacks.TryDequeue(out _),
            "destroy during save keeps the bytes, reports no completion and advances the baseline"
        );
        int next = inventory.Create(callbacks);
        Check(
            inventory.SetProperty((ulong)next, 10, "Name", "third")
                && inventory.Submit(callbacks, (ulong)next),
            "a later save uses the advanced baseline after the destroyed submit"
        );

        var freshPath = Path.Combine(root, "storage-submit-first.json");
        var fresh = new LocalInventory(definitions, freshPath);
        var freshCallbacks = new CallbackDispatcher();
        int freshHandle = fresh.Create(freshCallbacks);
        fresh.SetProperty((ulong)freshHandle, 10, "Name", "created");
        fresh.AfterSaveForTests = () => fresh.Destroy(freshCallbacks, freshHandle);
        bool firstSave = fresh.Submit(freshCallbacks, (ulong)freshHandle);
        fresh.AfterSaveForTests = null;
        Check(
            !firstSave
                && File.Exists(freshPath)
                && File.ReadAllText(freshPath).Contains("\"created\"", StringComparison.Ordinal),
            "a first save that loses its result still creates and records the file"
        );
        int freshNext = fresh.Create(freshCallbacks);
        Check(
            fresh.SetProperty((ulong)freshNext, 10, "Name", "next")
                && fresh.Submit(freshCallbacks, (ulong)freshNext),
            "a later save succeeds after the first-save baseline advanced"
        );
    }

    private static void CheckLegacyInventoryMigration(string root)
    {
        var definitions = Path.Combine(root, "storage-legacy-definitions.json");
        File.WriteAllText(
            definitions,
            """
            {"item_definition_ids":[10,20,30,40],"items_count":4,"10":{"name":"DefinitionTen"},"20":{"name":"DefinitionTwenty"},"30":{"name":"DefinitionThirty"},"40":{"name":"DefinitionForty"}}
            """
        );
        var saved = Path.Combine(root, "storage-legacy-properties.json");
        File.WriteAllText(
            saved,
            """
            {
              "10": {"available_properties": "stale,name"},
              "20": {"name": "Kept", "available_properties": "stale,name"},
              "30": {"name": "Kept", "available_properties": "stale,older"},
              "40": {"other": "Value", "available_properties": "other,missing"}
            }
            """
        );
        var inventory = new LocalInventory(definitions, saved);
        var callbacks = new CallbackDispatcher();
        int handle = inventory.Create(callbacks, [10, 20, 30, 40]);
        var serialized = inventory.Serialize(handle)!;
        using (var document = JsonDocument.Parse(serialized.AsMemory(8, serialized.Length - 9)))
        {
            var items = document.RootElement;
            Check(
                items.GetProperty("10").GetProperty("name").GetString() == "DefinitionTen",
                "an orphaned legacy group no longer shadows the definition after loading"
            );
            Check(
                items.GetProperty("20").GetProperty("available_properties").GetString() == "name"
                    && items.GetProperty("40").GetProperty("available_properties").GetString() == "other",
                "legacy availability tokens are reconciled against real property keys"
            );
            Check(
                !items.GetProperty("30").TryGetProperty("available_properties", out _),
                "an availability list with only stale tokens is removed"
            );
        }
        Check(inventory.Submit(callbacks, (ulong)handle), "the migrated legacy inventory saves");
        using (var persisted = JsonDocument.Parse(File.ReadAllBytes(saved)))
        {
            Check(
                !persisted.RootElement.TryGetProperty("10", out _)
                    && persisted.RootElement.GetProperty("20").GetProperty("available_properties").GetString()
                        == "name"
                    && !persisted.RootElement.GetProperty("30").TryGetProperty("available_properties", out _),
                "the legacy migration is persisted in the saved document"
            );
        }
        var reloaded = new LocalInventory(definitions, saved);
        int reloadedHandle = reloaded.Create(callbacks, [10, 20, 30, 40]);
        Check(
            reloaded
                .Serialize(reloadedHandle)!
                .AsSpan(8)
                .SequenceEqual(inventory.Serialize(handle)!.AsSpan(8)),
            "the migrated inventory round-trips identically"
        );

        var damagedPath = Path.Combine(root, "storage-damaged-properties.json");
        const string damagedText = """{"10":{"available_properties":"stale"},"10":{"name":"old"}}""";
        File.WriteAllText(damagedPath, damagedText);
        var damaged = new LocalInventory(definitions, damagedPath);
        int damagedHandle = damaged.Create(callbacks, [10]);
        damaged.SetProperty((ulong)damagedHandle, 10, "name", "new");
        Check(
            !damaged.Submit(callbacks, (ulong)damagedHandle) && File.ReadAllText(damagedPath) == damagedText,
            "damaged legacy documents are never migrated or rewritten"
        );
    }

    private static void CheckPropertyTokenListing(string root)
    {
        var definitions = Path.Combine(root, "storage-token-definitions.json");
        File.WriteAllText(
            definitions,
            """{"item_definition_ids":[10],"items_count":1,"10":{"name":"FromDefinition"}}"""
        );
        var saved = Path.Combine(root, "storage-token-properties.json");
        var inventory = new LocalInventory(definitions, saved);
        var callbacks = new CallbackDispatcher();
        ulong id = (ulong)inventory.Create(callbacks);
        Check(
            inventory.SetProperty(id, 10, "DisplayName", "one")
                && inventory.SetProperty(id, 10, "Name", "two")
                && inventory.Submit(callbacks, id),
            "longer and shorter property names can both be saved"
        );
        using (var document = JsonDocument.Parse(File.ReadAllBytes(saved)))
            Check(
                document.RootElement.GetProperty("10").GetProperty("available_properties").GetString()
                    == "\"displayname\",name",
                "both distinct names are listed in the availability metadata"
            );
        Check(
            inventory.RemoveProperty(id, 10, "displayname") && inventory.Submit(callbacks, id),
            "removing the longer property succeeds"
        );
        using (var document = JsonDocument.Parse(File.ReadAllBytes(saved)))
        {
            var item = document.RootElement.GetProperty("10");
            Check(
                item.GetProperty("available_properties").GetString() == "name"
                    && item.GetProperty("name").GetString() == "two",
                "the shorter name stays listed after removing its longer neighbour"
            );
        }
    }

    private static void CheckStorageVerification(string root)
    {
        var target = Directory.CreateDirectory(Path.Combine(root, "storage-junction-target")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(target, "saves")).FullName;
        File.WriteAllText(Path.Combine(target, "existing.txt"), "secret");
        File.WriteAllText(Path.Combine(nested, "slot.txt"), "slot");
        var link = Path.Combine(root, "storage-junction-root");
        if (TryCreateJunction(link, target))
        {
            var ancestor = Path.Combine(root, "storage-junction-ancestor");
            bool ancestorCreated = false;
            try
            {
                var storage = new LocalStorage(link);
                var buffer = new byte[6];
                Check(
                    storage.Read("existing.txt", buffer) == 6
                        && System.Text.Encoding.UTF8.GetString(buffer) == "secret",
                    "a junction at the configured root remains readable"
                );
                Check(
                    storage.Exists("existing.txt")
                        && storage.Size("existing.txt") == 6
                        && storage.Timestamp("existing.txt") > 0,
                    "a junction at the configured root supports metadata operations"
                );
                Check(
                    storage.Write("new.txt", [1, 2, 3])
                        && storage.Read("new.txt", new byte[3]) == 3
                        && storage.Delete("new.txt"),
                    "a junction at the configured root supports write, read and delete"
                );
                var stream = storage.OpenStream("stream.bin");
                Check(
                    storage.WriteStream(stream, [4, 5])
                        && storage.CloseStream(stream)
                        && storage.Size("stream.bin") == 2,
                    "a junction at the configured root supports streams"
                );
                Check(
                    storage.Files().Contains("existing.txt")
                        && storage.AvailableBytes() < LocalStorage.QuotaBytes,
                    "enumeration and quota work through a junctioned root"
                );
                ancestorCreated = TryCreateJunction(ancestor, target);
                if (ancestorCreated)
                {
                    var fromAncestor = new LocalStorage(Path.Combine(ancestor, "saves"));
                    var slot = new byte[4];
                    Check(
                        fromAncestor.Read("slot.txt", slot) == 4
                            && System.Text.Encoding.UTF8.GetString(slot) == "slot",
                        "a junction above the configured root remains usable"
                    );
                }
                var shortRoot = TryGetShortPath(link);
                if (shortRoot is not null && !shortRoot.Equals(link, StringComparison.OrdinalIgnoreCase))
                {
                    var fromShort = new LocalStorage(shortRoot);
                    Check(
                        fromShort.Exists("existing.txt"),
                        "an 8.3 short root spelling resolves to the same storage"
                    );
                }
                var extendedRoot = @"\\?\" + link;
                if (Path.GetFullPath(extendedRoot) == extendedRoot)
                {
                    var fromExtended = new LocalStorage(extendedRoot);
                    Check(
                        fromExtended.Exists("existing.txt"),
                        "an extended-length root spelling resolves to the same storage"
                    );
                }
            }
            finally
            {
                if (ancestorCreated)
                    RemoveJunction(ancestor);
                RemoveJunction(link);
            }
        }

        var storageRoot = Path.Combine(root, "storage-error-kinds");
        var errorStorage = new LocalStorage(storageRoot);
        Directory.CreateDirectory(Path.Combine(errorStorage.Root, "folder"));
        Check(
            !errorStorage.Delete("folder") && Directory.Exists(Path.Combine(errorStorage.Root, "folder")),
            "deleting a directory is reported as a missing file without throwing"
        );
        var outside = Directory.CreateDirectory(Path.Combine(root, "storage-error-target")).FullName;
        File.WriteAllText(Path.Combine(outside, "inside.txt"), "secret");
        var escape = Path.Combine(errorStorage.Root, "escape");
        if (TryCreateJunction(escape, outside))
        {
            try
            {
                Check(
                    ThrowsStoragePath(
                        () => errorStorage.Exists("escape/inside.txt"),
                        StoragePathFailure.ReparsePoint
                    ),
                    "exists rethrows typed verification failures without matching message text"
                );
                Check(
                    ThrowsStoragePath(
                        () => errorStorage.Read("escape/inside.txt", new byte[6]),
                        StoragePathFailure.ReparsePoint
                    ),
                    "read reports a typed link rejection"
                );
                Check(
                    ThrowsStoragePath(
                        () => errorStorage.Write("escape/deep/new.txt", [1]),
                        StoragePathFailure.ReparsePoint
                    )
                        && !Directory.Exists(Path.Combine(outside, "deep"))
                        && !File.Exists(Path.Combine(outside, "deep", "new.txt")),
                    "rejected paths create no directories or files outside the root"
                );
            }
            finally
            {
                RemoveJunction(escape);
            }
        }
    }

    private static bool ThrowsStoragePath(Action action, StoragePathFailure failure)
    {
        try
        {
            action();
            return false;
        }
        catch (StoragePathException error)
        {
            return error.Failure == failure;
        }
    }

    private static void CheckDirectoryRaceCleanup(string root)
    {
        var storage = new LocalStorage(Path.Combine(root, "storage-directory-race"));
        var parent = Path.Combine(storage.Root, "parent");
        Directory.CreateDirectory(parent);
        var outside = Directory
            .CreateDirectory(Path.Combine(root, "storage-directory-race-outside"))
            .FullName;
        bool rejected = false;
        LocalStorage.BeforeDirectoryCreateForTests = path =>
        {
            if (!path.Equals(Path.Combine(parent, "deep"), StringComparison.OrdinalIgnoreCase))
                return;
            Directory.Delete(parent);
            if (!TryCreateJunction(parent, outside))
                throw new IOException("Could not prepare the directory race.");
        };
        try
        {
            try
            {
                storage.Write("parent/deep/new.txt", [1]);
            }
            catch (StoragePathException error)
            {
                rejected = error.Failure == StoragePathFailure.OutsideRoot;
            }
        }
        finally
        {
            LocalStorage.BeforeDirectoryCreateForTests = null;
        }
        try
        {
            Check(
                rejected && !Directory.Exists(Path.Combine(outside, "deep")),
                "a directory created after a parent swap is removed through its verified handle"
            );
        }
        finally
        {
            RemoveJunction(parent);
        }
    }

    private static bool TryCreateJunction(string link, string target)
    {
        try
        {
            using var create = Process.Start(
                new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                }
            );
            if (create is null)
                return false;
            create.WaitForExit();
            return create.ExitCode == 0 && Directory.Exists(link);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void RemoveJunction(string link)
    {
        try
        {
            using var remove = Process.Start(
                new ProcessStartInfo("cmd.exe", $"/c rmdir \"{link}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                }
            );
            remove?.WaitForExit();
        }
        catch (Exception)
        {
            // The fixture directory cleanup removes any remaining junction.
        }
    }

    private static string? TryGetShortPath(string path)
    {
        try
        {
            using var process = Process.Start(
                new ProcessStartInfo("cmd.exe", $"/c for %I in (\"{path}\") do @echo %~sI")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                }
            );
            if (process is null)
                return null;
            string output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            if (process.ExitCode != 0 || output.Length == 0 || !Directory.Exists(output))
                return null;
            return output;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
