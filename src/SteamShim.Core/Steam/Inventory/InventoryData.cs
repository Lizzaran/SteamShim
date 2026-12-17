using System.Text.Json;
using PropertyValues = System.Collections.Generic.SortedDictionary<string, string>;

namespace SteamShim;

public sealed partial class LocalInventory
{
    // Shared by all contexts. Result handles and their payloads stay local to each context.
    private sealed class InventoryData
    {
        internal bool Available { get; }
        internal int[] DefinitionIds { get; } = [];
        internal int DefinitionCount { get; }
        internal string SavedPath { get; }
        internal SortedDictionary<string, JsonElement> Definitions { get; } = new(StringComparer.Ordinal);
        internal SortedDictionary<string, PropertyValues> Properties { get; } = new(StringComparer.Ordinal);

        internal bool CanSave { get; } = true;
        internal byte[]? SavedBytes { get; set; }

        internal InventoryData(string definitionsPath, string savedPath)
        {
            SavedPath = savedPath;
            try
            {
                if (File.Exists(definitionsPath))
                {
                    ReadDefinitions(definitionsPath);
                    DefinitionIds = Definitions.TryGetValue(DefinitionIdsKey, out var ids)
                        ? ids.EnumerateArray().Select(element => element.GetInt32()).ToArray()
                        : [];
                    DefinitionCount = Definitions.TryGetValue(ItemCountKey, out var count)
                        ? count.GetInt32()
                        : 0;
                    Available = true;
                }
            }
            catch (Exception error) when (IsReadFailure(error))
            {
                Definitions.Clear();
                DefinitionIds = [];
            }

            try
            {
                // Keep later submissions anchored to the file we originally read.
                SavedPath = Path.GetFullPath(savedPath);
                CanSave = ReadSavedProperties(SavedPath);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                // A new inventory has no saved properties yet.
            }
            catch (Exception error) when (IsReadFailure(error))
            {
                Properties.Clear();
                // Do not replace an unreadable or damaged document with an empty inventory.
                CanSave = false;
            }
        }

        private static bool IsReadFailure(Exception error) =>
            error
                is IOException
                    or UnauthorizedAccessException
                    or JsonException
                    or InvalidOperationException
                    or ArgumentException
                    or FormatException
                    or OverflowException
                    or NotSupportedException;

        private void ReadDefinitions(string path)
        {
            // Each retained element keeps the same backing JSON document alive.
            var root = JsonElement.Parse(File.ReadAllText(path));
            foreach (var entry in root.EnumerateObject())
            {
                Definitions[entry.Name] = entry.Value;
            }
        }

        private bool ReadSavedProperties(string path)
        {
            SavedBytes = File.ReadAllBytes(path);
            using var document = JsonDocument.Parse(
                IniFile.DecodeText(SavedBytes, out _, allowWindows1252: false)
            );
            var lossless = true;
            foreach (var item in document.RootElement.EnumerateObject())
            {
                if (item.Value.ValueKind != JsonValueKind.Object)
                {
                    lossless = false;
                    continue;
                }

                // Allow read-only access to ambiguous data, but do not drop unknown fields,
                // duplicate groups or null values by rewriting a partial representation.
                if (
                    Properties.ContainsKey(item.Name)
                    || item.Value.EnumerateObject().Any(p => p.Value.ValueKind == JsonValueKind.Null)
                )
                    lossless = false;
                var values = item
                    .Value.EnumerateObject()
                    .ToDictionary(property => property.Name, property => property.Value.GetString() ?? "");
                Properties[item.Name] = new PropertyValues(values, StringComparer.Ordinal);
            }
            return lossless;
        }
    }
}
