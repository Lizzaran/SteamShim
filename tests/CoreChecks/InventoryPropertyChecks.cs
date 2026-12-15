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
            inventory.SetProperty(id, 10, "Rarity", "Grüße")
                && inventory.SetProperty(id, 10, "Other", "line\n")
                && inventory.Submit(callbacks, id),
            "property update persistence"
        );
        using var properties = JsonDocument.Parse(File.ReadAllBytes(saved));
        var item = properties.RootElement.GetProperty("10");
        Check(
            item.GetProperty("available_properties").GetString() == "\"rarity\",other"
                && item.GetProperty("rarity").GetString() == "Grüße"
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
    }

    static void CheckUpdateHandles(string root, string definitionsPath)
    {
        var savedPath = Path.Combine(root, "handle-properties.json");
        var inventory = new LocalInventory(definitionsPath, savedPath);
        var callbacks = new CallbackDispatcher();
        var handle = inventory.Create(callbacks);
        var wideHandle = (1UL << 32) | (uint)handle;
        Check(
            !inventory.SetProperty(0, 10, "x", "a")
                && !inventory.RemoveProperty(0, 10, "x")
                && !inventory.Submit(callbacks, 0)
                && !File.Exists(savedPath),
            "zero handles never write to disk"
        );
        Check(
            inventory.SetProperty(wideHandle, 10, "DisplayName", "α")
                && inventory.SetProperty(wideHandle, 10, "Name", "β")
                && inventory.Submit(callbacks, wideHandle),
            "property operations use the low 32 bits of nonzero handles"
        );
        using var saved = JsonDocument.Parse(File.ReadAllBytes(savedPath));
        var properties = saved.RootElement.GetProperty("10");
        Check(
            properties.GetProperty("name").GetString() == "β"
                && properties.GetProperty("available_properties").GetString() == "displayname",
            "substring matches do not append another property name"
        );
        Check(
            inventory.RemoveProperty(wideHandle, 10, "NAME")
                && !inventory.RemoveProperty(wideHandle, 10, "name"),
            "property removal normalizes the name and reports a missing second removal"
        );
        inventory.Destroy(handle);
        Check(
            !inventory.Submit(callbacks, wideHandle) && !inventory.SetProperty(wideHandle, 10, "name", "a"),
            "destroyed handles cannot be reused through a wider value"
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
        // A directory in place of the destination file forces a local write failure.
        var blocked = Directory.CreateDirectory(Path.Combine(root, "blocked")).FullName;
        var inventory = new LocalInventory(definitionsPath, blocked);
        var callbacks = new CallbackDispatcher();
        var handle = inventory.Create(callbacks);
        Check(
            callbacks.TryDequeue(out var initial)
                && initial is not null
                && inventory.Submit(callbacks, (ulong)handle)
                && callbacks.TryDequeue(out var ready)
                && ready is not null
                && ready.CallbackId == initial.CallbackId
                && ready.Payload.SequenceEqual(initial.Payload)
                && !callbacks.TryDequeue(out _),
            "a failed save still publishes one result-ready notification"
        );
        Check(
            !Directory.EnumerateFiles(root, "blocked.*.tmp").Any(),
            "failed save removes its temporary file"
        );
    }
}
