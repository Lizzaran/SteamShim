using System.Globalization;

namespace SteamShim;

public sealed partial class LocalInventory
{
    private Result? FindUpdateResult(ulong handle) =>
        CallbackDispatcher.IsLocal(handle) ? Find((int)handle) : null;

    public bool RemoveProperty(ulong handle, ulong item, string name)
    {
        lock (data)
            return RemovePropertyCore(handle, item, name);
    }

    private bool RemovePropertyCore(ulong handle, ulong item, string name)
    {
        if (item is 0 or > int.MaxValue || FindUpdateResult(handle) is null)
        {
            return false;
        }

        return data.Properties.TryGetValue(item.ToString(CultureInfo.InvariantCulture), out var values)
            && values.Remove(name.ToLowerInvariant());
    }

    public bool SetProperty(ulong handle, ulong item, string name, string value)
    {
        lock (data)
            return SetPropertyCore(handle, item, name, value);
    }

    private bool SetPropertyCore(ulong handle, ulong item, string name, string value)
    {
        var result = FindUpdateResult(handle);
        // Saved property keys and the result's signed item list must refer to
        // the same ID. Reject a lossy conversion before mutating either.
        if (item is 0 or > int.MaxValue || result is null)
        {
            return false;
        }

        var definitionId = (int)item;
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
        var entry = name.AsSpan().ContainsAny(',', '"', '\\') ? QuoteJsonString(name) : name;
        if (!values.TryGetValue(AvailablePropertiesKey, out var available))
        {
            values[AvailablePropertiesKey] = entry;
            return;
        }

        // Keep the historical substring check and the two-name format. Existing
        // lists are already encoded, so never re-escape the entire prefix.
        if (
            available.Contains(name, StringComparison.Ordinal)
            || (entry != name && available.Contains(entry, StringComparison.Ordinal))
        )
        {
            return;
        }

        var prefix =
            available.Contains(',') || available.StartsWith('"') ? available : QuoteJsonString(available);
        values[AvailablePropertiesKey] = $"{prefix},{entry}";
    }

    public bool Submit(CallbackDispatcher callbacks, ulong handle)
    {
        CallbackDispatcher.Group owner;
        lock (data)
        {
            if (
                !data.CanSave
                || !CallbackDispatcher.IsLocal(handle)
                || !results.TryGetValue((int)handle, out var result)
                || result.Owner.Dispatcher != callbacks
            )
                return false;
            try
            {
                var bytes = SerializeSavedProperties().ToArray();
                AtomicFile.WriteIfUnchanged(data.SavedPath, bytes, data.SavedBytes);
                data.SavedBytes = bytes;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Keep pending edits for a retry, but never report the save as successful.
                return false;
            }
            result.Value.Timestamp = Timestamp();
            owner = result.Owner;
        }

        Ready(callbacks, (int)handle, owner);
        return true;
    }
}
