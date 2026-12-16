using System.Buffers.Binary;
using System.Globalization;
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
    private readonly Dictionary<int, Result> results = [];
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

    public Result? Find(int handle) => results.GetValueOrDefault(handle);

    public void Destroy(int handle) => results.Remove(handle);

    /// <summary>
    /// Destroy plus dispatcher release: the completed result's handle slot
    /// becomes reusable instead of leaking one of the 18.664 fixed handles
    /// per inventory result in long-running sessions.
    /// </summary>
    public void Destroy(CallbackDispatcher callbacks, int handle)
    {
        results.Remove(handle);
        callbacks.Forget((ulong)handle);
    }

    public static void Ready(CallbackDispatcher callbacks, int handle)
    {
        Span<byte> payload = stackalloc byte[2 * sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(payload, handle);
        BinaryPrimitives.WriteInt32LittleEndian(payload[sizeof(int)..], 1);
        callbacks.AddEvent(SteamCallbackIds.InventoryResultReady, payload);
    }

    public int Create(CallbackDispatcher callbacks, int[]? ids = null, uint? timestamp = null)
    {
        var id = checked((int)callbacks.AllocateOpaque());
        results[id] = new(id, timestamp ?? Timestamp(), ids ?? DefinitionIds.ToArray());
        Ready(callbacks, id);
        return id;
    }

    public string DefinitionProperty(int id, string? property)
    {
        if (
            !data.Definitions.TryGetValue(id.ToString(CultureInfo.InvariantCulture), out var item)
            || item.ValueKind != JsonValueKind.Object
        )
        {
            return "";
        }

        var key = property?.ToLowerInvariant() ?? AvailablePropertiesKey;
        return item.TryGetProperty(key, out var value) ? value.GetString() ?? "" : "";
    }
}
