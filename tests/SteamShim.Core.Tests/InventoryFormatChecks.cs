using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using SteamShim;

partial class Program
{
    static void TestInventoryFormat(string root)
    {
        var file = Path.Combine(root, "definitions.json");
        File.WriteAllText(
            file,
            """
            {"item_definition_ids":[2,10,2,-1,9],"items_count":5,"2":{"z":[{"b":2,"a":1}],"a":"A"},"10":{"name":"ten"}}
            """
        );
        var saved = Path.Combine(root, "properties.json");
        var inventory = new LocalInventory(file, saved);
        var callbacks = new CallbackDispatcher();
        var handle = inventory.Create(callbacks);
        CheckResultEnvelope(inventory, callbacks, handle);
        CheckPropertyPersistence(inventory, callbacks, handle, file, saved);
        TestInventoryLoading(root, file);
        TestInventorySaveFailure(root, file);
        CheckSharedInventoryData(root, file);
        CheckUpdateHandles(root, file);
    }

    static void CheckResultEnvelope(LocalInventory inventory, CallbackDispatcher callbacks, int handle)
    {
        var encoded = inventory.Serialize(handle)!;
        const string expected =
            """{"-1":null,"10":{"name":"ten"},"2":{"a":"A","z":[{"a":1,"b":2}]},"9":null,"item_definition_ids":[2,10,2,4294967295,9],"items_count":5}""";
        Check(
            Encoding.UTF8.GetString(encoded, 8, encoded.Length - 9) == expected && encoded[^1] == 0,
            "nested keys are sorted while array order, duplicates and unsigned IDs are preserved"
        );
        BinaryPrimitives.WriteUInt32LittleEndian(encoded.AsSpan(4), 0x12345678);
        var restored = inventory.Deserialize(callbacks, [.. encoded, 0xff, 0x81]);
        Check(
            inventory.Find(restored) is { Timestamp: 0x12345678 } result
                && result.Items.SequenceEqual(inventory.DefinitionIds),
            "use stored timestamp and stop at first zero"
        );
        Check(
            inventory.Deserialize(callbacks, encoded.AsSpan(0, encoded.Length - 1)) != 0,
            "valid JSON without a terminator remains readable"
        );
        Check(
            inventory.Deserialize(callbacks, encoded.AsSpan(0, 8)) == 0
                && inventory.Deserialize(callbacks, new byte[9]) == 0,
            "short and unrecognized records are rejected"
        );
        ExpectException<JsonException>(
            () => inventory.Deserialize(callbacks, "SSHM1234!"u8),
            "invalid JSON inside a valid envelope raises a parse error"
        );
    }

    static void TestInventoryLoading(string root, string definitionsPath)
    {
        var path = Path.Combine(root, "overrides.json");
        File.WriteAllText(path, """{"3":false,"4":{"name":null}}""");
        var inventory = new LocalInventory(Path.Combine(root, "absent.json"), path);
        Check(
            !inventory.Available && inventory.DefinitionIds.Length == 0 && inventory.DefinitionCount == 0,
            "saved properties do not imply a definitions file"
        );
        var callbacks = new CallbackDispatcher();
        var handle = inventory.Create(callbacks, [3, 4]);
        var encoded = inventory.Serialize(handle)!;
        using var document = JsonDocument.Parse(encoded.AsMemory(8, encoded.Length - 9));
        Check(
            document.RootElement.GetProperty("3").ValueKind == JsonValueKind.Null
                && document.RootElement.GetProperty("4").GetProperty("name").GetString() == "",
            "skip scalar property groups and preserve the null-string fallback"
        );
        File.WriteAllText(path, """{"4":{"name":"one","name":"two"}}""");
        ExpectException<ArgumentException>(
            () => new LocalInventory(definitionsPath, path),
            "duplicate property keys remain invalid"
        );
        var irregular = Path.Combine(root, "irregular.json");
        File.WriteAllText(
            irregular,
            """{"item_definition_ids":[5],"items_count":3,"5":{"name":"A"},"5":{"name":"B"}}"""
        );
        var mismatch = new LocalInventory(irregular, Path.Combine(root, "absent.json"));
        Check(
            mismatch.DefinitionCount == 3
                && mismatch.DefinitionIds.Length == 1
                && mismatch.DefinitionProperty(5, "NAME") == "B",
            "declared count and last definition survive loading"
        );
    }
}
