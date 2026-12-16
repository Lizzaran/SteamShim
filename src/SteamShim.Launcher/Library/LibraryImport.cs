namespace SteamShim.Launcher.Library;

/// <summary>Reject an import if its proposed edit would change unrelated user settings.</summary>
public static class LibraryImport
{
    // The local library uses zero for games without a known App ID.
    internal static void ValidateGameId(long appId)
    {
        if (appId is < 0 or > uint.MaxValue)
            throw new InvalidDataException("App ID is outside the supported range.");
    }

    internal static void ValidateEntry(DlcRecord entry)
    {
        if (entry is null || entry.Name is null || entry.AppId is <= 0 or > uint.MaxValue)
            throw new InvalidDataException("A catalog entry needs a valid positive ID and a name field.");
    }

    // INI treats 7 and 007 as different keys. The editor and local index
    // use numeric IDs, so the proposed document must be unambiguous in both.
    internal static Dictionary<long, DlcRecord> ReadCatalog(IniFile document)
    {
        var entries = new Dictionary<long, DlcRecord>();
        foreach (var (key, name) in document.Section("DLC"))
        {
            if (!ProfileNumbers.TryId(key, out var id))
                throw new InvalidDataException($"Invalid [DLC] entry '{key}'.");
            if (!entries.TryAdd(id, new DlcRecord { AppId = id, Name = name }))
                throw new InvalidDataException($"Duplicate [DLC] entry '{id}'.");
        }
        return entries;
    }

    public static void ValidateChanges(
        string original,
        string proposed,
        long appId,
        IEnumerable<DlcRecord> entries
    )
    {
        ValidateGameId(appId);
        var before = IniFile.Parse(original);
        var after = IniFile.Parse(proposed);
        before.ValidateForEditing();
        after.ValidateForEditing();

        var proposedEntries = ReadCatalog(after);
        var names = new Dictionary<long, string>();
        foreach (var entry in entries)
        {
            ValidateEntry(entry);
            if (!names.TryAdd(entry.AppId, entry.Name))
            {
                throw new InvalidDataException("The selected entries contain duplicate IDs.");
            }
        }

        // Check both directions to catch deleted keys, prefix matches and new
        // entries accidentally appended to the last section in the document.
        var sections = before.Sections().Union(after.Sections(), StringComparer.OrdinalIgnoreCase);
        foreach (var section in sections)
        {
            var oldValues = before.Section(section).ToDictionary(StringComparer.OrdinalIgnoreCase);
            var newValues = after.Section(section).ToDictionary(StringComparer.OrdinalIgnoreCase);
            foreach (var key in oldValues.Keys.Union(newValues.Keys, StringComparer.OrdinalIgnoreCase))
            {
                if (oldValues.GetValueOrDefault(key) == newValues.GetValueOrDefault(key))
                {
                    continue;
                }
                if (
                    appId > 0
                    && section.Equals("Main", StringComparison.OrdinalIgnoreCase)
                    && key.Equals("RealAppId", StringComparison.OrdinalIgnoreCase)
                )
                {
                    continue;
                }
                if (
                    section.Equals("DLC", StringComparison.OrdinalIgnoreCase)
                    && ProfileNumbers.TryId(key, out var selectedId)
                    && names.ContainsKey(selectedId)
                )
                {
                    continue;
                }
                throw new InvalidDataException(
                    $"Import would change the unrelated key '{key}' in [{section}]. No data was saved."
                );
            }
        }
        if (
            (
                appId > 0
                && (!ProfileNumbers.TryId(after.Get("Main", "RealAppId"), out var actual) || actual != appId)
            )
            || names.Any(entry =>
                !proposedEntries.TryGetValue(entry.Key, out var record) || record.Name != entry.Value
            )
        )
        {
            throw new InvalidDataException(
                "The imported sections conflict with the form. No data was saved."
            );
        }
    }
}
