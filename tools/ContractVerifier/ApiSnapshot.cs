using System.Text;
using System.Text.Json;

internal static class ApiSnapshot
{
    private static readonly JsonSerializerOptions Formatting = new() { WriteIndented = true, NewLine = "\n" };

    internal static string Serialize(SortedDictionary<string, object> contract) =>
        JsonSerializer.Serialize(contract, Formatting);

    internal static FileChange Prepare(string path, string json)
    {
        var original = File.Exists(path) ? File.ReadAllBytes(path) : null;
        // Keep the original bytes when only the checkout's line endings differ.
        var content =
            original != null && Matches(Encoding.UTF8.GetString(original), json)
                ? original
                : Encoding.UTF8.GetBytes(json + "\n");
        return new FileChange(path, original, content);
    }

    private static bool Matches(string text, string json) =>
        text.Replace("\r\n", "\n").AsSpan().TrimEnd('\n').SequenceEqual(json);

    internal static void Verify(string path, string json)
    {
        // Most runs compare the serializer's own output. Avoid parsing two identical documents.
        var text = File.ReadAllText(path);
        if (Matches(text, json))
        {
            return;
        }

        try
        {
            using var expected = JsonDocument.Parse(
                text,
                new JsonDocumentOptions { AllowDuplicateProperties = false }
            );
            using var actual = JsonDocument.Parse(json);
            if (!JsonElement.DeepEquals(expected.RootElement, actual.RootElement))
            {
                var detail = Difference(expected.RootElement, actual.RootElement, "$");
                throw new InvalidDataException(
                    $"Public API differs from {path}{Environment.NewLine}{detail}"
                );
            }
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"Invalid API snapshot {path}: {error.Message}", error);
        }
    }

    // Follow only the first differing branch. The type and member matter more than a full JSON dump.
    private static string Difference(JsonElement expected, JsonElement actual, string path)
    {
        if (expected.ValueKind == JsonValueKind.Object && actual.ValueKind == JsonValueKind.Object)
        {
            foreach (var field in expected.EnumerateObject())
            {
                var child = $"{path}.{field.Name}";
                if (!actual.TryGetProperty(field.Name, out var value))
                {
                    return $"Removed {child}";
                }

                if (!JsonElement.DeepEquals(field.Value, value))
                {
                    return Difference(field.Value, value, child);
                }
            }

            foreach (var field in actual.EnumerateObject())
            {
                if (!expected.TryGetProperty(field.Name, out _))
                {
                    return $"Added {path}.{field.Name}";
                }
            }
        }

        if (expected.ValueKind == JsonValueKind.Array && actual.ValueKind == JsonValueKind.Array)
        {
            var count = Math.Min(expected.GetArrayLength(), actual.GetArrayLength());
            for (var index = 0; index < count; index++)
            {
                if (!JsonElement.DeepEquals(expected[index], actual[index]))
                {
                    return Difference(expected[index], actual[index], $"{path}[{index}]");
                }
            }

            return expected.GetArrayLength() > count
                ? $"Removed {path}[{count}] {Display(expected[count])}"
                : $"Added {path}[{count}] {Display(actual[count])}";
        }

        return $"{path} expected {Display(expected)}, found {Display(actual)}";
    }

    private static string Display(JsonElement element)
    {
        if (element.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
        {
            return element.ValueKind.ToString();
        }

        var value = element.GetRawText();
        return value.Length > 240 ? value[..237] + "..." : value;
    }
}
