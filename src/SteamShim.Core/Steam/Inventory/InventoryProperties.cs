using System.Globalization;

namespace SteamShim;

public sealed partial class LocalInventory
{
    private Result? FindUpdateResult(ulong handle) =>
        CallbackDispatcher.IsLocalOpaque(handle) ? Find((int)handle) : null;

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

        // Compare whole tokens so one property name cannot be hidden by a
        // longer name that contains it ( e.g. name inside displayname ).
        // Existing lists are already encoded, so never re-escape the prefix.
        foreach (var token in SplitPropertyList(available))
            if (PropertyTokenEquals(token, name))
                return;

        var prefix =
            available.Contains(',') || available.StartsWith('"') ? available : QuoteJsonString(available);
        values[AvailablePropertiesKey] = $"{prefix},{entry}";
    }

    // Upgrade saved documents written before empty groups and availability
    // lists were cleaned up. A group that has no real properties would shadow
    // the item definition, and stale availability tokens keep advertising
    // removed properties. Damaged documents are never normalized; they already
    // refuse saving, and read-only access keeps their original bytes.
    private static void NormalizeSavedProperties(
        SortedDictionary<string, SortedDictionary<string, string>> properties
    )
    {
        List<string>? orphaned = null;
        foreach (var (itemKey, values) in properties)
        {
            bool hasRealProperty = false;
            foreach (var key in values.Keys)
            {
                if (key != AvailablePropertiesKey)
                {
                    hasRealProperty = true;
                    break;
                }
            }
            if (!hasRealProperty)
            {
                (orphaned ??= []).Add(itemKey);
                continue;
            }
            if (!values.TryGetValue(AvailablePropertiesKey, out var available))
                continue;

            var kept = new List<string>();
            foreach (var token in SplitPropertyList(available))
            {
                foreach (var key in values.Keys)
                {
                    if (key == AvailablePropertiesKey)
                        continue;
                    if (PropertyTokenEquals(token, key))
                    {
                        kept.Add(token);
                        break;
                    }
                }
            }
            if (kept.Count == 0)
                values.Remove(AvailablePropertiesKey);
            else
            {
                var reconciled = string.Join(',', kept);
                if (!string.Equals(reconciled, available, StringComparison.Ordinal))
                    values[AvailablePropertiesKey] = reconciled;
            }
        }
        if (orphaned is null)
            return;
        foreach (var itemKey in orphaned)
            properties.Remove(itemKey);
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
                    || !CallbackDispatcher.IsLocalOpaque(handle)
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

            AfterSaveForTests?.Invoke();

            // Publishing the completion and checking liveness share the data
            // lock: a parallel Destroy either wins before the save completes
            // ( Submit reports failure ) or sees the posted notification owned
            // by the group it closes. No completion is lost between the locks.
            lock (data)
            {
                // The atomic replacement already won the baseline comparison;
                // keep the new baseline even if the result no longer exists so
                // later saves do not fail against the old bytes.
                data.SavedBytes = bytes;
                if (
                    !results.TryGetValue((int)handle, out var current)
                    || !ReferenceEquals(current.Owner, owner)
                    || current.Owner.Dispatcher != callbacks
                )
                    return false;
                current.Value.Timestamp = Timestamp();
                Ready(callbacks, (int)handle, owner);
                return true;
            }
        }
    }
}
