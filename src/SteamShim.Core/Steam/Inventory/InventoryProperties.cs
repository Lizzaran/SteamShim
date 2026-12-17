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

        var itemKey = item.ToString(CultureInfo.InvariantCulture);
        if (!data.Properties.TryGetValue(itemKey, out var values))
        {
            return false;
        }

        var propertyName = name.ToLowerInvariant();
        if (!values.Remove(propertyName))
        {
            return false;
        }

        if (propertyName != AvailablePropertiesKey)
        {
            RemoveAvailableProperty(values, propertyName);
        }
        // A group with no real properties would shadow the item definition
        // after a reload; delete it together with its metadata.
        if (!values.Keys.Any(key => key != AvailablePropertiesKey))
        {
            data.Properties.Remove(itemKey);
        }
        return true;
    }

    private static void RemoveAvailableProperty(SortedDictionary<string, string> values, string propertyName)
    {
        if (!values.TryGetValue(AvailablePropertiesKey, out var available))
        {
            return;
        }

        var tokens = SplitPropertyList(available);
        var kept = new List<string>(tokens.Count);
        var removed = false;
        foreach (var token in tokens)
        {
            if (!removed && PropertyTokenEquals(token, propertyName))
            {
                removed = true;
                continue;
            }
            kept.Add(token);
        }
        if (!removed)
        {
            return;
        }
        if (kept.Count == 0)
        {
            values.Remove(AvailablePropertiesKey);
        }
        else
        {
            values[AvailablePropertiesKey] = string.Join(',', kept);
        }
    }

    // The list stores comma-separated names, with entries containing JSON
    // special characters quoted ( and legacy entries possibly nested ). Split
    // only on unquoted commas and keep the original token text for survivors.
    private static List<string> SplitPropertyList(string list)
    {
        var tokens = new List<string>();
        var start = 0;
        var quoted = false;
        for (int index = 0; index < list.Length; index++)
        {
            var ch = list[index];
            if (quoted && ch == '\\')
            {
                index++;
                continue;
            }
            if (ch == '"')
            {
                quoted = !quoted;
            }
            else if (ch == ',' && !quoted)
            {
                tokens.Add(list[start..index]);
                start = index + 1;
            }
        }
        tokens.Add(list[start..]);
        return tokens;
    }

    private static bool PropertyTokenEquals(string token, string propertyName)
    {
        if (string.Equals(token, propertyName, StringComparison.Ordinal))
        {
            return true;
        }
        if (token.Length < 2 || token[0] != '"')
        {
            return false;
        }
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(token);
            return string.Equals(
                document.RootElement.ValueKind == System.Text.Json.JsonValueKind.String
                    ? document.RootElement.GetString()
                    : null,
                propertyName,
                StringComparison.Ordinal
            );
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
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

        // Keep the substring check and the two-name format. Existing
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
        // Serialize saves per shared inventory document, but keep the data lock
        // free during disk I/O so property edits are not blocked by fsync.
        lock (data.SaveGate)
        {
            byte[] bytes;
            byte[]? original;
            string savedPath;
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
                bytes = SerializeSavedProperties().ToArray();
                original = data.SavedBytes;
                savedPath = data.SavedPath;
                owner = result.Owner;
            }
            try
            {
                AtomicFile.WriteIfUnchanged(savedPath, bytes, original);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Keep pending edits for a retry, but never report the save as successful.
                return false;
            }

            // Publishing the completion and checking liveness share the data
            // lock: a parallel Destroy either wins before the save completes
            // ( Submit reports failure ) or sees the posted notification owned
            // by the group it closes. No completion is lost between the locks.
            lock (data)
            {
                if (
                    !results.TryGetValue((int)handle, out var current)
                    || !ReferenceEquals(current.Owner, owner)
                    || current.Owner.Dispatcher != callbacks
                )
                    return false;
                data.SavedBytes = bytes;
                current.Value.Timestamp = Timestamp();
                Ready(callbacks, (int)handle, owner);
                return true;
            }
        }
    }
}
