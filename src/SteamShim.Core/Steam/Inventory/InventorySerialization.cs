using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;

namespace SteamShim;

public sealed partial class LocalInventory
{
    // The four-byte signature is followed by a little-endian timestamp and null-terminated JSON.
    // SteamShim's own envelope magic ( rebranded; purely a LOCAL round trip -
    // serialize -> deserialize inside the same process - so no external
    // consumer exists ).
    private static ReadOnlySpan<byte> Signature => "SSHM"u8;
    private const int TimestampOffset = 4;
    private const int JsonOffset = TimestampOffset + sizeof(uint);
    private const int EnvelopeOverhead = JsonOffset + 1;

    public byte[]? Serialize(int handle)
    {
        ReadOnlyMemory<byte> json;
        lock (data)
        {
            if (!results.TryGetValue(handle, out var result))
                return null;
            json = SerializeResultJson(result.Value);
        }
        var bytes = new byte[json.Length + EnvelopeOverhead];
        Signature.CopyTo(bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(TimestampOffset), Timestamp());
        json.Span.CopyTo(bytes.AsSpan(JsonOffset));
        return bytes;
    }

    private ReadOnlyMemory<byte> SerializeResultJson(Result result)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = CreateJsonWriter(buffer))
        {
            writer.WriteStartObject();
            // In ordinal order, all decimal IDs (including negatives) precede the two metadata keys.
            var itemKeys = result
                .Items.Select(id => id.ToString(CultureInfo.InvariantCulture))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal);
            foreach (var key in itemKeys)
            {
                writer.WritePropertyName(key);
                WriteItem(writer, key);
            }

            // Unlike object keys, the ID list preserves duplicates and insertion order.
            writer.WriteStartArray(DefinitionIdsKey);
            foreach (var id in result.Items)
            {
                writer.WriteNumberValue(unchecked((uint)id));
            }

            writer.WriteEndArray();
            writer.WriteNumber(ItemCountKey, result.Items.Length);
            writer.WriteEndObject();
        }

        return buffer.WrittenMemory;
    }

    private void WriteItem(Utf8JsonWriter writer, string key)
    {
        if (data.Properties.TryGetValue(key, out var values))
        {
            WritePropertyValues(writer, values);
        }
        else if (data.Definitions.TryGetValue(key, out var definition))
        {
            WriteSortedDefinition(writer, definition);
        }
        else
        {
            writer.WriteNullValue();
        }
    }

    public int Deserialize(CallbackDispatcher callbacks, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < EnvelopeOverhead || !bytes.StartsWith(Signature))
        {
            return 0;
        }

        var ids = ReadItemIds(bytes[JsonOffset..]);
        var timestamp = BinaryPrimitives.ReadUInt32LittleEndian(bytes[TimestampOffset..]);
        return Create(callbacks, ids, timestamp);
    }

    private static int[] ReadItemIds(ReadOnlySpan<byte> json)
    {
        // A missing terminator is accepted. Any data past the first null byte is ignored.
        var terminator = json.IndexOf((byte)0);
        if (terminator >= 0)
        {
            json = json[..terminator];
        }

        using var document = JsonDocument.Parse(json.ToArray());
        var root = document.RootElement;
        return root.GetProperty(DefinitionIdsKey)
            .EnumerateArray()
            .Take(root.GetProperty(ItemCountKey).GetInt32())
            .Select(element => unchecked((int)element.GetUInt32()))
            .ToArray();
    }
}
