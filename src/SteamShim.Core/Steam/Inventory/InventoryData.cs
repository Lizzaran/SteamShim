using System.Text.Json;
using PropertyValues = System.Collections.Generic.SortedDictionary<string, string>;

namespace SteamShim;

public sealed partial class LocalInventory
{
    // Shared by all contexts. Result handles and their payloads stay local to each context.
    private sealed class InventoryData
    {
        internal bool Available { get; }
        internal int[] DefinitionIds { get; }
        internal int DefinitionCount { get; }
        internal string SavedPath { get; }
        internal SortedDictionary<string, JsonElement> Definitions { get; } = new(StringComparer.Ordinal);
        internal SortedDictionary<string, PropertyValues> Properties { get; } = new(StringComparer.Ordinal);

        internal InventoryData(string definitionsPath, string savedPath)
        {
            SavedPath = savedPath;
            Available = File.Exists(definitionsPath);
            if (Available)
            {
                ReadDefinitions(definitionsPath);
            }

            DefinitionIds = Definitions.TryGetValue(DefinitionIdsKey, out var ids)
                ? ids.EnumerateArray().Select(element => element.GetInt32()).ToArray()
                : [];
            // A file can declare a count different from the number of IDs.
            DefinitionCount = Definitions.TryGetValue(ItemCountKey, out var count) ? count.GetInt32() : 0;
            if (File.Exists(savedPath))
            {
                ReadSavedProperties(savedPath);
            }
        }

        private void ReadDefinitions(string path)
        {
            // Each retained element keeps the same backing JSON document alive.
            var root = JsonElement.Parse(File.ReadAllText(path));
            foreach (var entry in root.EnumerateObject())
            {
                Definitions[entry.Name] = entry.Value;
            }
        }

        private void ReadSavedProperties(string path)
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var item in document.RootElement.EnumerateObject())
            {
                if (item.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                // Duplicate property keys are invalid, while a later item group replaces an earlier group.
                var values = item
                    .Value.EnumerateObject()
                    .ToDictionary(property => property.Name, property => property.Value.GetString() ?? "");
                Properties[item.Name] = new PropertyValues(values, StringComparer.Ordinal);
            }
        }
    }
}
