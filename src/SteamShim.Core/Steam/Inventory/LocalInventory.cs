using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SteamShim;

/// <summary>
/// Inventory contexts share definitions and saved properties. Each context owns its result handles.
/// </summary>
public sealed partial class LocalInventory
{
    private const string DefinitionIdsKey = "item_definition_ids";
    private const string ItemCountKey = "items_count";
    private const string AvailablePropertiesKey = "available_properties";
    private const int TimestampOffsetSeconds = 1337;

    public sealed class Result(int id, uint timestamp, int[] items)
    {
        public int Id = id;
        public uint Timestamp = timestamp;
        public int[] Items = items;
    }

    private readonly InventoryData data;
    private readonly Dictionary<int, (Result Value, CallbackDispatcher.Group Owner)> results = [];

    // Deterministic test seam: runs after a successful atomic save and before
    // the liveness recheck, so a concurrent Destroy can be interleaved without
    // timing-dependent disk I/O.
    internal Action? AfterSaveForTests;

    public bool Available => data.Available;
    public int[] DefinitionIds => data.DefinitionIds;
    public int DefinitionCount => data.DefinitionCount;

    public LocalInventory(string definitionsPath, string savedPath)
        : this(new InventoryData(definitionsPath, savedPath)) { }

    private LocalInventory(InventoryData data)
    {
        this.data = data;
    }

    public LocalInventory NewContext() => new(data);

    public static uint Timestamp() =>
        unchecked((uint)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - TimestampOffsetSeconds));

    public Result? Find(int handle)
    {
        lock (data)
            return results.TryGetValue(handle, out var result) ? result.Value : null;
    }

    public void Destroy(int handle) => DestroyOwned(null, handle);

    public void Destroy(CallbackDispatcher callbacks, int handle) => DestroyOwned(callbacks, handle);

    private void DestroyOwned(CallbackDispatcher? callbacks, int handle)
    {
        CallbackDispatcher.Group owner;
        lock (data)
        {
            if (
                !results.TryGetValue(handle, out var result)
                || (callbacks != null && callbacks != result.Owner.Dispatcher)
            )
                return;
            owner = result.Owner;
            results.Remove(handle);
        }
        owner.Close();
    }

    public static void Ready(CallbackDispatcher callbacks, int handle) => Ready(callbacks, handle, null);

    private static void Ready(CallbackDispatcher callbacks, int handle, CallbackDispatcher.Group? owner)
    {
        Span<byte> payload = stackalloc byte[2 * sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(payload, handle);
        BinaryPrimitives.WriteInt32LittleEndian(payload[sizeof(int)..], 1);
        if (owner == null)
            callbacks.AddEvent(SteamCallbackIds.InventoryResultReady, payload);
        else
            owner.Post(SteamCallbackIds.InventoryResultReady, payload);
    }

    public int Create(CallbackDispatcher callbacks, int[]? ids = null, uint? timestamp = null)
    {
        var owner = new CallbackDispatcher.Group(callbacks);
        var id = checked((int)owner.Reserve());
        try
        {
            lock (data)
                results.Add(
                    id,
                    (new(id, timestamp ?? Timestamp(), ids?.ToArray() ?? DefinitionIds.ToArray()), owner)
                );
        }
        catch
        {
            owner.Close();
            throw;
        }
        Ready(callbacks, id, owner);
        return id;
    }

    public string DefinitionProperty(int id, string? property)
    {
        lock (data)
            return ReadProperty(id, property, includeSaved: false);
    }

    // GetResultItemProperty reads only the dynamic property set of the item
    // instance; definitions have their own DefinitionProperty lookup.
    internal string ResultItemProperty(int id, string? property)
    {
        lock (data)
            return ReadProperty(id, property, includeSaved: true);
    }

    private string ReadProperty(int id, string? property, bool includeSaved)
    {
        var itemKey = id.ToString(CultureInfo.InvariantCulture);
        var key = property?.ToLowerInvariant() ?? AvailablePropertiesKey;
        if (includeSaved)
        {
            if (key == "dynamic_props")
            {
                var builder = new StringBuilder("{");
                var first = true;
                if (data.Properties.TryGetValue(itemKey, out var dynamicValues))
                {
                    foreach (var pair in dynamicValues)
                    {
                        if (pair.Key is AvailablePropertiesKey or "dynamic_props")
                            continue;
                        if (!first)
                            builder.Append(',');
                        first = false;
                        builder
                            .Append('"')
                            .Append(JsonEncodedText.Encode(pair.Key))
                            .Append("\":\"")
                            .Append(JsonEncodedText.Encode(pair.Value))
                            .Append('"');
                    }
                }
                return builder.Append('}').ToString();
            }
            return
                data.Properties.TryGetValue(itemKey, out var values) && values.TryGetValue(key, out var saved)
                ? saved
                : "";
        }

        if (!data.Definitions.TryGetValue(itemKey, out var item) || item.ValueKind != JsonValueKind.Object)
        {
            return "";
        }

        return item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
    }
}
