using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using SteamShim;

partial class Program
{
    static void TestCoreRegressions(string root)
    {
        CheckEventQueueBound(root);
        CheckWorkshopQueryBound(root);
        CheckIncrementalStreamQuota(root);
        CheckTicketSpanBounds();
        CheckWebApiTicketResponse();
        CheckFakeAppIdMasking();
        CheckDocumentSizeLimits(root);
        CheckWelcomeMarkerAtomicity(root);
        CheckPropertyRemovalCleanup(root);
        CheckStorageLinkRejection(root);
    }

    private static void CheckEventQueueBound(string root)
    {
        var dispatcher = new CallbackDispatcher();
        dispatcher.AddEvent(1001, [1, 2, 3]);
        dispatcher.AddEvent(1001, [1, 2, 3]);
        Check(
            dispatcher.PendingHandlelessEvents == 2 && dispatcher.DroppedHandlelessEvents == 0,
            "identical handle-less events are queued separately"
        );
        dispatcher.AddEvent(1001, [4, 5, 6]);
        Check(dispatcher.PendingHandlelessEvents == 3, "distinct handle-less events stay queued");
        Check(
            dispatcher.TryDequeue(out var duplicateA)
                && dispatcher.TryDequeue(out var duplicateB)
                && duplicateA is { CallbackId: 1001 }
                && duplicateB is { CallbackId: 1001 }
                && duplicateA.Payload.AsSpan().SequenceEqual(duplicateB.Payload),
            "every handle-less event is delivered with its own callback count"
        );

        var bounded = new CallbackDispatcher();
        for (int index = 0; index < CallbackDispatcher.MaximumHandlelessEvents; index++)
        {
            bounded.AddEvent(2000, BitConverter.GetBytes(index));
        }
        Check(
            bounded.PendingHandlelessEvents == CallbackDispatcher.MaximumHandlelessEvents,
            "handle-less queue accepts events up to the configured bound"
        );
        bounded.AddEvent(2000, BitConverter.GetBytes(-1));
        Check(
            bounded.PendingHandlelessEvents == CallbackDispatcher.MaximumHandlelessEvents
                && bounded.DroppedHandlelessEvents == 1,
            "handle-less queue stays bounded and counts dropped events"
        );
        Check(
            bounded.TryDequeue(out var first)
                && first is { CallbackId: 2000 }
                && BitConverter.ToInt32(first.Payload) == 1,
            "oldest handle-less event is evicted when the queue is full"
        );
        int drained = 1;
        while (bounded.TryDequeue(out _))
        {
            drained++;
        }
        Check(
            drained == CallbackDispatcher.MaximumHandlelessEvents && bounded.PendingHandlelessEvents == 0,
            "dequeued handle-less events release their queue slots"
        );

        var grouped = new CallbackDispatcher();
        var group = new CallbackDispatcher.Group(grouped);
        group.Reserve();
        for (int index = 0; index < CallbackDispatcher.MaximumHandlelessEvents + 4; index++)
        {
            group.Post(3000, BitConverter.GetBytes(index));
        }
        Check(
            grouped.PendingHandlelessEvents == CallbackDispatcher.MaximumHandlelessEvents
                && grouped.DroppedHandlelessEvents == 4,
            "group-posted handle-less events share the same queue bound"
        );
        group.Close();
        Check(
            grouped.PendingHandlelessEvents == 0 && !grouped.TryDequeue(out _),
            "closing a group releases its queued events and accounting"
        );
    }

    private static void CheckWorkshopQueryBound(string root)
    {
        var workshop = new LocalWorkshop(Path.Combine(root, "workshop-bound"), new IniDocument());
        ulong first = 0;
        for (int index = 0; index < LocalWorkshop.MaximumLiveQueries; index++)
        {
            var query = workshop.Create();
            if (index == 0)
                first = query;
            if (query == ulong.MaxValue)
                break;
        }
        Check(
            workshop.LiveQueryCount == LocalWorkshop.MaximumLiveQueries
                && first != 0
                && first != ulong.MaxValue,
            "workshop accepts queries up to the configured bound"
        );
        Check(
            workshop.Create() == ulong.MaxValue
                && workshop.LiveQueryCount == LocalWorkshop.MaximumLiveQueries,
            "workshop rejects new queries beyond the bound"
        );
        Check(
            workshop.Release(first) && workshop.LiveQueryCount == LocalWorkshop.MaximumLiveQueries - 1,
            "releasing a query frees a table slot"
        );
        var reused = workshop.Create();
        Check(
            reused != ulong.MaxValue && workshop.Exists(reused),
            "workshop accepts a query again after release"
        );
    }

    private static void CheckIncrementalStreamQuota(string root)
    {
        var storage = new LocalStorage(Path.Combine(root, "stream-scans"));
        var stream = storage.OpenStream("large.bin");
        int scansAfterOpen = storage.QuotaScanCount;
        var chunk = new byte[1024];
        for (int index = 0; index < 200; index++)
        {
            if (!storage.WriteStream(stream, chunk))
                throw new InvalidOperationException("Incremental stream write failed.");
        }
        Check(
            storage.QuotaScanCount == scansAfterOpen && scansAfterOpen > 0,
            "stream chunks update the quota without re-enumerating the storage tree"
        );
        Check(storage.CloseStream(stream), "large stream closes cleanly");

        storage.Write("other.bin", new byte[16]);
        int beforeOpen = storage.QuotaScanCount;
        var second = storage.OpenStream("second.bin");
        int afterOpen = storage.QuotaScanCount;
        for (int index = 0; index < 16; index++)
        {
            if (!storage.WriteStream(second, chunk))
                throw new InvalidOperationException("Second stream write failed.");
        }
        Check(
            afterOpen == beforeOpen + 1 && storage.QuotaScanCount == afterOpen,
            "opening a stream resynchronises once, then chunks are incremental"
        );
        storage.CloseStream(second);

        var quota = new LocalStorage(Path.Combine(root, "stream-quota"));
        using (var external = File.Create(Path.Combine(quota.Root, "external")))
        {
            external.SetLength((long)LocalStorage.QuotaBytes - 2048);
        }
        var bounded = quota.OpenStream("bounded.bin");
        Check(
            quota.WriteStream(bounded, new byte[2048]) && !quota.WriteStream(bounded, [1]),
            "incremental accounting still rejects the chunk beyond the quota"
        );
        Check(quota.AvailableBytes() == 0, "actual disk usage matches the incremental quota");
        quota.CloseStream(bounded);

        var openLimit = new LocalStorage(Path.Combine(root, "stream-limit"));
        var handles = new List<ulong>();
        try
        {
            bool rejected = false;
            for (int index = 0; index < 128; index++)
            {
                try
                {
                    handles.Add(openLimit.OpenStream($"s{index}"));
                }
                catch (IOException)
                {
                    rejected = true;
                    break;
                }
            }
            Check(rejected, "open write streams are bounded");
        }
        finally
        {
            foreach (var handle in handles)
            {
                openLimit.CloseStream(handle);
            }
        }
    }

    private static void CheckTicketSpanBounds()
    {
        var tickets = new TicketService(new FixConfiguration { RealAppId = 0x12345678 });
        var shortBuffer = new byte[0x48];
        uint declared = 0x50;
        uint handle = tickets.ProcessSession(shortBuffer, ref declared, 77);
        Check(
            handle == 77 && shortBuffer.AsSpan().IndexOfAnyExcept((byte)0) < 0 && declared == 0x50,
            "ticket rewrite ignores a declared length larger than the caller buffer"
        );

        var buffer = new byte[0x50];
        declared = 0x4c;
        handle = tickets.ProcessSession(buffer, ref declared, 88);
        Check(
            handle == 88 && BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(0x48)) == 0x12345678,
            "ticket rewrite patches a buffer that really covers the AppID offset"
        );

        declared = 0x10;
        handle = tickets.ProcessSession(buffer, ref declared, 99);
        Check(handle == 99, "short tickets keep the original handle");
    }

    private static void CheckWebApiTicketResponse()
    {
        var tickets = new TicketService(new FixConfiguration { RealAppId = 0x12345678 });
        byte[] Response(int result, int length)
        {
            var response = new byte[12 + 0x60];
            BinaryPrimitives.WriteInt32LittleEndian(response.AsSpan(4), result);
            BinaryPrimitives.WriteInt32LittleEndian(response.AsSpan(8), length);
            return response;
        }

        var accepted = Response(1, 0x60);
        Check(
            tickets.ProcessWebApiResponse(accepted)
                && BinaryPrimitives.ReadUInt32LittleEndian(accepted.AsSpan(12 + 0x48)) == 0x12345678,
            "web API ticket callback patches the AppID at the ticket offset"
        );

        var failed = Response(8, 0x60);
        Check(
            !tickets.ProcessWebApiResponse(failed)
                && failed.AsSpan(12 + 0x48, 4).IndexOfAnyExcept((byte)0) < 0,
            "a failed web API ticket callback stays untouched"
        );

        var shortTicket = Response(1, 0x4b);
        var tooLong = Response(1, 0x61);
        var truncated = new byte[8];
        Check(
            !tickets.ProcessWebApiResponse(shortTicket)
                && !tickets.ProcessWebApiResponse(tooLong)
                && !tickets.ProcessWebApiResponse(truncated),
            "malformed web API ticket callbacks stay untouched"
        );
    }

    private static void CheckFakeAppIdMasking()
    {
        var configuration = FixConfiguration.LoadText(
            "[Main]\nRealAppId=70\nFakeAppId=16777696\n",
            AppContext.BaseDirectory
        );
        Check(
            (configuration.FakeAppId & 0xFFFFFF) == 480
                && configuration.RewriteFriendGame(480) == 70
                && configuration.RewriteFriendGame(0x01000000000001E0UL) == 70
                && configuration.RewriteFriendGame(481) == 481,
            "friend game comparison masks the configured fake app id to 24 bits"
        );
    }

    private static void CheckDocumentSizeLimits(string root)
    {
        var definitions = Path.Combine(root, "size-definitions.json");
        File.WriteAllText(definitions, """{"item_definition_ids":[10],"items_count":1}""");
        const long tooLarge = 16L * 1024 * 1024 + 1;

        var bigDefinitions = Path.Combine(root, "size-big-definitions.json");
        using (var file = File.Create(bigDefinitions))
        {
            file.SetLength(tooLarge);
        }
        var unavailable = new LocalInventory(bigDefinitions, Path.Combine(root, "size-absent.json"));
        Check(
            !unavailable.Available && unavailable.DefinitionIds.Length == 0,
            "oversized inventory definitions are treated as unreadable"
        );

        var bigProperties = Path.Combine(root, "size-big-properties.json");
        using (var file = File.Create(bigProperties))
        {
            file.SetLength(tooLarge);
        }
        var inventory = new LocalInventory(definitions, bigProperties);
        var callbacks = new CallbackDispatcher();
        int handle = inventory.Create(callbacks);
        Check(
            inventory.SetProperty((ulong)handle, 10, "name", "kept")
                && !inventory.Submit(callbacks, (ulong)handle),
            "oversized saved properties are never overwritten"
        );

        var statsDirectory = Path.Combine(root, "size-stats");
        Directory.CreateDirectory(statsDirectory);
        using (var file = File.Create(Path.Combine(statsDirectory, "Stats.ini")))
        {
            file.SetLength(8L * 1024 * 1024 + 1);
        }
        var stats = new LocalStats(statsDirectory);
        Check(stats.GetInt("missing") == 0, "oversized stats load as empty");
        stats.SetInt("missing", 1);
        stats.Store();
        Check(
            stats.LastSaveError is { } statsError
                && statsError.Contains("Stats.ini", StringComparison.Ordinal)
                && statsError.Contains("size limit", StringComparison.Ordinal)
                && !statsError.Contains("invalid or duplicate", StringComparison.Ordinal)
                && new FileInfo(Path.Combine(statsDirectory, "Stats.ini")).Length == 8L * 1024 * 1024 + 1,
            "oversized stats document reports the size limit and preserves its bytes"
        );
        using (var file = File.Create(Path.Combine(statsDirectory, "Achievements.ini")))
        {
            file.SetLength(8L * 1024 * 1024 + 1);
        }
        var oversizedAchievements = new LocalStats(statsDirectory);
        oversizedAchievements.SetAchievement("kept", true, 123);
        oversizedAchievements.Store();
        Check(
            oversizedAchievements.LastSaveError is { } achievementError
                && achievementError.Contains("Achievements.ini", StringComparison.Ordinal)
                && achievementError.Contains("size limit", StringComparison.Ordinal),
            "oversized achievements document also reports the size limit"
        );
    }

    private static void CheckWelcomeMarkerAtomicity(string root)
    {
        var data = Path.Combine(root, "welcome-atomic");
        var exe = Path.Combine(root, "welcome-atomic.exe");
        var platform = new WelcomeCounter();
        File.WriteAllBytes(exe, [1, 2, 3]);
        WelcomeGuard.RunOnce(data, exe, platform);
        WelcomeGuard.RunOnce(data, exe, platform);
        Check(
            platform.Calls == 1
                && File.ReadAllText(Path.Combine(data, "welcome.mark")) == WelcomeGuard.BuildFingerprint(exe)
                && !Directory.EnumerateFiles(data, ".atomic-*.tmp").Any(),
            "welcome marker is written atomically without leftover temporary files"
        );
    }

    private static void CheckPropertyRemovalCleanup(string root)
    {
        var definitions = Path.Combine(root, "remove-definitions.json");
        File.WriteAllText(
            definitions,
            """{"item_definition_ids":[10],"items_count":1,"10":{"name":"FromDefinition"}}"""
        );
        var saved = Path.Combine(root, "remove-properties.json");
        var inventory = new LocalInventory(definitions, saved);
        var callbacks = new CallbackDispatcher();
        int handle = inventory.Create(callbacks);
        ulong id = (ulong)handle;
        Check(
            inventory.ResultItemProperty(10, "Name") == ""
                && inventory.DefinitionProperty(10, "Name") == "FromDefinition",
            "result item properties do not fall back to definition defaults"
        );
        Check(
            inventory.SetProperty(id, 10, "Name", "x") && inventory.SetProperty(id, 10, "Other", "y"),
            "property edits create an item group"
        );
        Check(
            inventory.ResultItemProperty(10, "Name") == "x"
                && inventory.ResultItemProperty(10, "other") == "y"
                && inventory.ResultItemProperty(10, "missing") == ""
                && inventory.DefinitionProperty(10, "Name") == "FromDefinition",
            "result item properties expose only the dynamic saved edits"
        );
        using (var aggregate = JsonDocument.Parse(inventory.ResultItemProperty(10, "dynamic_props")))
        {
            Check(
                aggregate.RootElement.GetProperty("name").GetString() == "x"
                    && aggregate.RootElement.GetProperty("other").GetString() == "y"
                    && !aggregate.RootElement.TryGetProperty("available_properties", out _),
                "dynamic_props aggregates the saved dynamic properties as JSON"
            );
        }
        Check(inventory.RemoveProperty(id, 10, "name"), "property removal succeeds on an item group");
        Check(
            inventory.ResultItemProperty(10, "name") == ""
                && inventory.ResultItemProperty(10, "other") == "y",
            "removed dynamic properties do not reappear from definitions"
        );
        Check(inventory.Submit(callbacks, id), "edit after removal persists");
        using (var document = JsonDocument.Parse(File.ReadAllBytes(saved)))
        {
            var item = document.RootElement.GetProperty("10");
            Check(
                item.GetProperty("available_properties").GetString() == "other"
                    && !item.TryGetProperty("name", out _),
                "removing a property also removes it from available_properties"
            );
        }
        Check(
            inventory.RemoveProperty(id, 10, "other") && inventory.Submit(callbacks, id),
            "last property removal persists"
        );
        using (var document = JsonDocument.Parse(File.ReadAllBytes(saved)))
        {
            Check(
                !document.RootElement.TryGetProperty("10", out _),
                "removing the last property removes the empty item group"
            );
        }
        var reloaded = new LocalInventory(definitions, saved);
        var reloadedCallbacks = new CallbackDispatcher();
        var reloadedHandle = reloaded.Create(reloadedCallbacks);
        var serialized = reloaded.Serialize(reloadedHandle)!;
        Check(
            System
                .Text.Encoding.UTF8.GetString(serialized, 8, serialized.Length - 9)
                .Contains("\"10\":{\"name\":\"FromDefinition\"}"),
            "empty groups no longer shadow the item definition after reload"
        );

        // Quoted names in the availability list survive token-aware removal.
        Check(
            inventory.SetProperty(id, 10, "a,\"b", "x")
                && inventory.SetProperty(id, 10, "plain", "y")
                && inventory.RemoveProperty(id, 10, "A,\"B")
                && inventory.Submit(callbacks, id),
            "quoted property names can be removed"
        );
        using (var document = JsonDocument.Parse(File.ReadAllBytes(saved)))
        {
            var item = document.RootElement.GetProperty("10");
            Check(
                item.GetProperty("available_properties").GetString() == "plain",
                "quoted tokens are removed without corrupting the remaining list"
            );
        }
    }

    private static void CheckStorageLinkRejection(string root)
    {
        if (!OperatingSystem.IsWindows())
            return;
        var storage = new LocalStorage(Path.Combine(root, "handle-links"));
        Directory.CreateDirectory(storage.Root);
        string outside = Path.Combine(root, "handle-link-target");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "inside.txt"), "secret");
        string link = Path.Combine(storage.Root, "escape");
        using (
            var create = Process.Start(
                new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{outside}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                }
            )
        )
        {
            if (create is null)
                return;
            create.WaitForExit();
            if (create.ExitCode != 0)
                return;
        }
        try
        {
            bool readRejected = ThrowsLink(() => storage.Read("escape/inside.txt", new byte[6]));
            bool existsRejected = ThrowsLink(() => storage.Exists("escape/inside.txt"));
            bool writeRejected = ThrowsLink(() => storage.Write("escape/new.txt", [1, 2]));
            bool deleteRejected = ThrowsLink(() => storage.Delete("escape/inside.txt"));
            Check(
                readRejected
                    && existsRejected
                    && writeRejected
                    && deleteRejected
                    && !File.Exists(Path.Combine(outside, "new.txt"))
                    && File.ReadAllText(Path.Combine(outside, "inside.txt")) == "secret",
                "junction links are rejected by handle-verified storage operations"
            );
        }
        finally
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
    }

    private static bool ThrowsLink(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (IOException error)
        {
            return error is StoragePathException { Failure: StoragePathFailure.ReparsePoint };
        }
    }
}
