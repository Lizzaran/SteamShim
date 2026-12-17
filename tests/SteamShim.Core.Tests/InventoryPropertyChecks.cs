using System.Text.Json;
using SteamShim;

partial class Program
{
    static void CheckPropertyPersistence(
        LocalInventory inventory,
        CallbackDispatcher callbacks,
        int handle,
        string file,
        string saved
    )
    {
        var id = (ulong)handle;
        Check(
            inventory.SetProperty(id, 10, "Rarity", "Rare ★")
                && inventory.SetProperty(id, 10, "Other", "line\n")
                && inventory.Submit(callbacks, id),
            "property update persistence"
        );
        using var properties = JsonDocument.Parse(File.ReadAllBytes(saved));
        var item = properties.RootElement.GetProperty("10");
        Check(
            item.GetProperty("available_properties").GetString() == "\"rarity\",other"
                && item.GetProperty("rarity").GetString() == "Rare ★"
                && item.GetProperty("other").GetString() == "line\n",
            "quoted property list and UTF-8 data"
        );
        var reloaded = new LocalInventory(file, saved);
        var reloadedHandle = reloaded.Create(callbacks);
        Check(
            inventory
                .Serialize(handle)!
                .AsSpan(8)
                .SequenceEqual(reloaded.Serialize(reloadedHandle)!.AsSpan(8)),
            "saved properties override definitions identically after reload"
        );
        const string external = """{"10":{"name":"changed outside"}}""";
        File.WriteAllText(saved, external);
        Check(
            !reloaded.Submit(callbacks, (ulong)reloadedHandle),
            "external changes prevent a successful submit"
        );
        Check(File.ReadAllText(saved) == external, "inventory save never replaces external changes");
    }

    static void CheckUpdateHandles(string root, string definitionsPath)
    {
        CheckPropertyListGrowth(root, definitionsPath);
        var originalDirectory = Environment.CurrentDirectory;
        var source = Directory.CreateDirectory(Path.Combine(root, "inventory-source")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(root, "inventory-other")).FullName;
        try
        {
            Directory.SetCurrentDirectory(source);
            var relative = new LocalInventory(definitionsPath, "properties.json");
            var dispatcher = new CallbackDispatcher();
            var active = relative.Create(dispatcher);
            Directory.SetCurrentDirectory(other);
            Check(
                relative.Submit(dispatcher, (ulong)active)
                    && File.Exists(Path.Combine(source, "properties.json"))
                    && !File.Exists(Path.Combine(other, "properties.json")),
                "relative inventory saves remain anchored across a working directory change"
            );
        }
        finally
        {
            Directory.SetCurrentDirectory(originalDirectory);
        }
        var savedPath = Path.Combine(root, "handle-properties.json");
        var inventory = new LocalInventory(definitionsPath, savedPath);
        var callbacks = new CallbackDispatcher();
        var handle = inventory.Create(callbacks);
        var wideHandle = (1UL << 32) | (uint)handle;
        var before = inventory.Find(handle)!.Items.ToArray();
        foreach (var item in new[] { (ulong)int.MaxValue + 1, (1UL << 32) + 10, ulong.MaxValue })
            Check(
                !inventory.SetProperty((ulong)handle, item, "Name", "ignored")
                    && !inventory.RemoveProperty((ulong)handle, item, "Name")
                    && before.SequenceEqual(inventory.Find(handle)!.Items),
                "out-of-range item IDs cannot alias a different local item"
            );
        Check(
            !inventory.SetProperty(0, 10, "x", "a")
                && !inventory.RemoveProperty(0, 10, "x")
                && !inventory.Submit(callbacks, 0)
                && !File.Exists(savedPath),
            "zero handles never write to disk"
        );
        Check(
            !inventory.SetProperty(wideHandle, 10, "Name", "ignored")
                && !inventory.RemoveProperty(wideHandle, 10, "Name")
                && !inventory.Submit(callbacks, wideHandle)
                && !inventory.Submit(new CallbackDispatcher(), (ulong)handle)
                && !File.Exists(savedPath),
            "wide aliases and foreign dispatchers cannot save an unrelated result"
        );
        Check(
            inventory.SetProperty((ulong)handle, 10, "DisplayName", "α")
                && inventory.SetProperty((ulong)handle, 10, "Name", "β")
                && inventory.Submit(callbacks, (ulong)handle),
            "valid property handle can persist"
        );
        using var saved = JsonDocument.Parse(File.ReadAllBytes(savedPath));
        var properties = saved.RootElement.GetProperty("10");
        Check(
            properties.GetProperty("name").GetString() == "β"
                && properties.GetProperty("available_properties").GetString() == "\"displayname\",name",
            "distinct property names stay listed even when one contains the other"
        );
        Check(
            inventory.RemoveProperty((ulong)handle, 10, "NAME")
                && !inventory.RemoveProperty((ulong)handle, 10, "name"),
            "property removal normalizes the name and reports a missing second removal"
        );
        inventory.Destroy(handle);
        Check(!callbacks.TryDequeue(out _), "destroy cancels all pending notifications for the result");
        Check(
            !inventory.Submit(callbacks, wideHandle) && !inventory.SetProperty(wideHandle, 10, "name", "a"),
            "destroyed handles cannot be reused through a wider value"
        );
    }

    static void CheckPropertyListGrowth(string root, string definitionsPath)
    {
        var path = Path.Combine(root, "property-list.json");
        var callbacks = new CallbackDispatcher();
        var inventory = new LocalInventory(definitionsPath, path);
        var handle = (ulong)inventory.Create(callbacks);
        for (int i = 0; i < 16; i++)
            Check(inventory.SetProperty(handle, 10, $"note{i:D2}", "x"), "add short property");
        Check(
            inventory.Submit(callbacks, handle) && new FileInfo(path).Length < 2048,
            "sixteen short names stay compact"
        );
        using (var compact = JsonDocument.Parse(File.ReadAllBytes(path)))
        {
            var names = compact.RootElement.GetProperty("10").GetProperty("available_properties").GetString();
            Check(
                names == "\"note00\"," + string.Join(',', Enumerable.Range(1, 15).Select(i => $"note{i:D2}")),
                "every short name appears once without nested quoting"
            );
        }
        const string special = "a,\"b";
        Check(
            inventory.SetProperty(handle, 10, special, "x") && inventory.Submit(callbacks, handle),
            "a name containing delimiters can be added"
        );
        var once = File.ReadAllBytes(path);
        Check(
            inventory.SetProperty(handle, 10, special, "x")
                && inventory.Submit(callbacks, handle)
                && once.SequenceEqual(File.ReadAllBytes(path)),
            "updating a quoted name does not append another copy"
        );

        // Read a list written by the older recursive quoting algorithm and append without changing its prefix.
        const string legacy = "\"\\\"one\\\",two\",three";
        File.WriteAllText(
            path,
            "{\"10\":{"
                + JsonSerializer.Serialize("\"one\",two")
                + ":\"a\",\"three\":\"b\",\"available_properties\":"
                + JsonSerializer.Serialize(legacy)
                + "}}"
        );
        var reopened = new LocalInventory(definitionsPath, path);
        var next = (ulong)reopened.Create(callbacks);
        Check(
            reopened.SetProperty(next, 10, "four", "x") && reopened.Submit(callbacks, next),
            "legacy properties remain editable"
        );
        using var saved = JsonDocument.Parse(File.ReadAllBytes(path));
        Check(
            saved.RootElement.GetProperty("10").GetProperty("available_properties").GetString()
                == legacy + ",four",
            "a backed legacy list keeps its prefix without recursive quoting"
        );
    }

    static void CheckSharedInventoryData(string root, string definitionsPath)
    {
        var first = new LocalInventory(definitionsPath, Path.Combine(root, "shared-properties.json"));
        var second = first.NewContext();
        var callbacks = new CallbackDispatcher();
        var firstHandle = first.Create(callbacks);
        var secondHandle = second.Create(callbacks);
        Check(ReferenceEquals(first.DefinitionIds, second.DefinitionIds), "contexts share definition IDs");
        Check(
            second.Find(firstHandle) == null && first.Find(secondHandle) == null,
            "contexts do not share result handles"
        );
        Check(
            first.SetProperty((ulong)firstHandle, 10, "Name", "shared")
                && first.SetProperty((ulong)firstHandle, 100, "Name", "new"),
            "edit an existing and a new item in one context"
        );
        Check(
            first.Find(firstHandle)!.Items.Contains(100) && !second.Find(secondHandle)!.Items.Contains(100),
            "adding a result item does not affect a second result"
        );
        var bytes = second.Serialize(secondHandle)!;
        using var shared = JsonDocument.Parse(bytes.AsMemory(8, bytes.Length - 9));
        Check(
            shared.RootElement.GetProperty("10").GetProperty("name").GetString() == "shared",
            "other contexts see property changes before Submit"
        );
        first.Destroy(firstHandle);
        Check(
            first.Serialize(firstHandle) == null && second.Find(secondHandle) != null,
            "destroy only removes the owning result"
        );

        var empty = second.Create(callbacks, []);
        var encoded = second.Serialize(empty)!;
        Check(
            encoded.AsSpan(8).SequenceEqual("{\"item_definition_ids\":[],\"items_count\":0}\0"u8),
            "an empty result still contains both metadata keys and a terminator"
        );
    }

    static void TestInventorySaveFailure(string root, string definitionsPath)
    {
        var blocked = Path.Combine(root, "blocked");
        var inventory = new LocalInventory(definitionsPath, blocked);
        var callbacks = new CallbackDispatcher();
        var handle = inventory.Create(callbacks, timestamp: 42);
        Directory.CreateDirectory(blocked);
        Check(
            callbacks.TryDequeue(out var initial)
                && initial is not null
                && inventory.SetProperty((ulong)handle, 10, "Example", "pending")
                && !inventory.Submit(callbacks, (ulong)handle)
                && inventory.Find(handle)?.Timestamp == 42
                && !callbacks.TryDequeue(out _),
            "failed save retains the old timestamp and posts no success"
        );
        Directory.Delete(blocked);
        Check(
            inventory.Submit(callbacks, (ulong)handle)
                && callbacks.TryDequeue(out var ready)
                && ready?.CallbackId == initial!.CallbackId
                && ready!.Payload.SequenceEqual(initial.Payload)
                && !callbacks.TryDequeue(out _)
                && File.ReadAllText(blocked).Contains("pending"),
            "retry persists the pending edit and posts one notification"
        );
        Check(
            !Directory.EnumerateFiles(root, "blocked.*.tmp").Any(),
            "failed save removes its temporary file"
        );
    }
}
