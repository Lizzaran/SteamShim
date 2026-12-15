using System.Globalization;

namespace SteamShim;

public sealed partial class LocalInventory
{
    // The property API takes a 64-bit handle, but results are keyed by its low 32 bits.
    private Result? FindUpdateResult(ulong handle) => handle == 0 ? null : Find(unchecked((int)handle));

    public bool RemoveProperty(ulong handle, ulong item, string name)
    {
        if (item == 0 || FindUpdateResult(handle) is null)
        {
            return false;
        }

        return data.Properties.TryGetValue(item.ToString(CultureInfo.InvariantCulture), out var values)
            && values.Remove(name.ToLowerInvariant());
    }

    public bool SetProperty(ulong handle, ulong item, string name, string value)
    {
        var result = FindUpdateResult(handle);
        if (item == 0 || result is null)
        {
            return false;
        }

        var definitionId = unchecked((int)item);
        if (!result.Items.Contains(definitionId))
        {
            result.Items = [.. result.Items, definitionId];
        }

        var itemKey = item.ToString(CultureInfo.InvariantCulture);
        var propertyName = name.ToLowerInvariant();
        if (!data.Properties.TryGetValue(itemKey, out var values))
        {
            values = new(StringComparer.Ordinal);
            data.Properties[itemKey] = values;
        }

        values[propertyName] = value;
        UpdateAvailableProperties(values, propertyName);
        return true;
    }

    private static void UpdateAvailableProperties(SortedDictionary<string, string> values, string name)
    {
        if (!values.TryGetValue(AvailablePropertiesKey, out var available))
        {
            values[AvailablePropertiesKey] = name;
            return;
        }

        // Compatibility requires a substring check and JSON quotes around the entire previous list.
        if (available.Contains(name, StringComparison.Ordinal))
        {
            return;
        }

        values[AvailablePropertiesKey] = $"{QuoteJsonString(available)},{name}";
    }

    public bool Submit(CallbackDispatcher callbacks, ulong handle)
    {
        var result = FindUpdateResult(handle);
        if (result is null)
        {
            return false;
        }

        result.Timestamp = Timestamp();
        try
        {
            AtomicFile.Write(data.SavedPath, SerializeSavedProperties().Span);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        // The result is published even when the file could not be written.
        Ready(callbacks, result.Id);
        return true;
    }
}
