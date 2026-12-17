using System.Text.Json;
using PropertyValues = System.Collections.Generic.SortedDictionary<string, string>;

namespace SteamShim;

public sealed partial class LocalInventory
{
    // Shared by all contexts. Result handles and their payloads stay local to each context.
    private sealed class InventoryData
    {
        // Definitions and saved properties are local JSON documents. Bound the
        // largest document read so a damaged or replaced file cannot exhaust
        // memory during startup; larger files are treated as unreadable.
        private const long MaximumDocumentBytes = 16L * 1024 * 1024;

        internal bool Available { get; }
        internal int[] DefinitionIds { get; } = [];
        internal int DefinitionCount { get; }
        internal string SavedPath { get; }
        internal SortedDictionary<string, JsonElement> Definitions { get; } = new(StringComparer.Ordinal);
        internal SortedDictionary<string, PropertyValues> Properties { get; } = new(StringComparer.Ordinal);

        internal bool CanSave { get; } = true;
        internal byte[]? SavedBytes { get; set; }
        internal object SaveGate { get; } = new();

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
                    // items_count is only a hint written by an editor: validate
                    // its type for compatibility, but derive the count from the
                    // ID list native adapters iterate. This prevents a declared
                    // count from walking past the array and keeps both public
                    // values consistent.
                    if (Definitions.TryGetValue(ItemCountKey, out var declared))
                        _ = declared.GetInt32();
                    DefinitionCount = DefinitionIds.Length;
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
            if (new FileInfo(path).Length > MaximumDocumentBytes)
                throw new IOException("Inventory definitions exceed the supported size.");
            // Each retained element keeps the same backing JSON document alive.
            var root = JsonElement.Parse(File.ReadAllText(path));
            foreach (var entry in root.EnumerateObject())
            {
                Definitions[entry.Name] = entry.Value;
            }
        }

        private bool ReadSavedProperties(string path)
        {
            if (new FileInfo(path).Length > MaximumDocumentBytes)
                throw new IOException("Saved inventory properties exceed the supported size.");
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
            // Only documents that can be represented without loss may be
            // migrated; ambiguous documents stay untouched and unsaveable.
            if (lossless)
                NormalizeSavedProperties(Properties);
            return lossless;
        }
    }
}
