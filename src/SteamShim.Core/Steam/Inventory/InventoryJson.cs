using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace SteamShim;

public sealed partial class LocalInventory
{
    private static Utf8JsonWriter CreateJsonWriter(IBufferWriter<byte> buffer, bool indented = false) =>
        new(buffer, new() { Indented = indented, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private static string QuoteJsonString(string value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = CreateJsonWriter(buffer))
        {
            writer.WriteStringValue(value);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private ReadOnlyMemory<byte> SerializeSavedProperties()
    {
        // Reconcile legacy groups even if they were added after loading; the
        // caller holds lock (data).
        NormalizeSavedProperties(data.Properties);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = CreateJsonWriter(buffer, indented: true))
        {
            writer.WriteStartObject();
            foreach (var (id, values) in data.Properties)
            {
                writer.WritePropertyName(id);
                WritePropertyValues(writer, values);
            }

            writer.WriteEndObject();
        }

        return buffer.WrittenMemory;
    }

    private static void WritePropertyValues(Utf8JsonWriter writer, SortedDictionary<string, string> values)
    {
        writer.WriteStartObject();
        foreach (var (key, value) in values)
        {
            writer.WriteString(key, value);
        }

        writer.WriteEndObject();
    }

    private static void WriteSortedDefinition(Utf8JsonWriter writer, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            var properties = value
                .EnumerateObject()
                .OrderBy(property => property.Name, StringComparer.Ordinal);
            foreach (var property in properties)
            {
                writer.WritePropertyName(property.Name);
                WriteSortedDefinition(writer, property.Value);
            }

            writer.WriteEndObject();
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var element in value.EnumerateArray())
            {
                WriteSortedDefinition(writer, element);
            }

            writer.WriteEndArray();
        }
        else
        {
            value.WriteTo(writer);
        }
    }
}
